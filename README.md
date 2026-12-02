# EntityUpdateRequests

Queue changes to **cached columns of other entities**, such as `Product.SoldQuantity` or `Customer.LastOrderDate`, in the same transaction as the change that causes them. A background processor applies them a few seconds later.

It's the "entities update requests" pattern from InnoFramework (the `EntitiesUpdateRequests` table), packaged for any EF Core application.

| Package | Use it in | Contains |
| --- | --- | --- |
| `EntityUpdateRequests` | domain / application layers | The request model, typed builders, and interfaces (`IEntityUpdateRequestQueue`, `IEntityUpdateRequestProcessor`, `IEntityUpdateRequestStore`, `IEntityUpdatesAppliedHandler`). No dependencies. |
| `EntityUpdateRequests.EntityFrameworkCore` | infrastructure / startup | Table mapping, the processor, the background worker, and DI registration. Depends on EF Core Relational 8+. The SQL Server dialect is built in. |

Targets .NET 8 and EF Core 8, and works in apps on newer versions.

## Why

Apps often keep values that are expensive to compute on every read: counters, totals, "last ... date". Updating them inline has costs:

- **Contention.** Every order locks the product and customer rows until it commits, so popular rows become bottlenecks.
- **Coupling.** The ordering code has to know about every cached column in other modules, sometimes in other DbContexts.
- **Fragility.** If the stats update fails, the order fails.

With this library the ordering code only *records* what should change, as a row in its own transaction. So the request exists if and only if the order was saved. A background processor applies requests one short statement at a time, retries failures, and keeps the ones that keep failing for an operator.

The cost is **eventual consistency**: cached values lag by up to `PollInterval` (5 seconds by default). Use it for statistics and denormalized copies. Don't use it for values that must be exact when a decision is made, such as stock levels.

## Quick start

### 1. Install

```powershell
dotnet add package EntityUpdateRequests                       # where you create requests
dotnet add package EntityUpdateRequests.EntityFrameworkCore   # where you configure EF Core and services
```

### 2. Map the table in the DbContext that will hold the queue

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    base.OnModelCreating(modelBuilder);
    modelBuilder.AddEntityUpdateRequests();   // table "EntitiesUpdateRequests"; pass a name/schema to change it
}
```

Then add a migration (`dotnet ef migrations add AddEntityUpdateRequests`).

### 3. Register, listing exactly what requests may change

```csharp
builder.Services.AddEntityUpdateRequests<AppDbContext>(updates => updates
    .BindConfiguration("EntityUpdates")                                   // optional, see Options
    .AddTarget<Product>(p => p.SoldQuantity, p => p.LastOrderedAt)        // mapped by AppDbContext
    .AddTarget<AppUser, IdentityContext>(u => u.OrdersCount, u => u.TotalSpent)  // another context, same database
    .AddAppliedHandler<ClearCatalogCache>());                             // optional, see Handlers
```

Only the listed properties of the listed entities can be changed. A request for anything else fails permanently, without touching the database.

### 4. Queue requests next to your own change, before `SaveChanges`

```csharp
public class OrderService(AppDbContext db, IEntityUpdateRequestQueue updates)
{
    public async Task PlaceAsync(Order order)
    {
        db.Orders.Add(order);

        foreach (var line in order.Lines)
            updates.Enqueue(EntityUpdateRequest.For<Product>(line.ProductId)
                .Increment(p => p.SoldQuantity, line.Quantity)
                .Maximum(p => p.LastOrderedAt, order.PlacedAt));

        updates.Enqueue(EntityUpdateRequest.For<AppUser>(order.CustomerId)
            .Increment(u => u.OrdersCount, 1)
            .Increment(u => u.TotalSpent, order.Total));

        await db.SaveChangesAsync();   // the order and its requests are saved together
    }
}
```

`Enqueue` only adds the row to the scoped queue DbContext. Nothing is written until *your* `SaveChanges`, inside *your* transaction if you have one.

That's it. A hosted background service applies the requests.

## Update modes

| Builder method | SQL | Allowed on |
| --- | --- | --- |
| `Overwrite(p => p.X, value)` | `X = @v` | any supported type, including `null` for nullable properties |
| `Increment(p => p.X, amount)` | `X = X + @v` | numbers |
| `Decrement(p => p.X, amount)` | `X = X - @v` | numbers |
| `Maximum(p => p.X, value)` | `X = CASE WHEN X IS NULL OR X < @v THEN @v ELSE X END` | numbers, dates, times |
| `Minimum(p => p.X, value)` | `X = CASE WHEN X IS NULL OR X > @v THEN @v ELSE X END` | numbers, dates, times |

Prefer `Increment`, `Decrement`, `Maximum` and `Minimum`. Their result doesn't depend on the order requests are applied in, and requests for the same row *can* be applied out of order, for example when one fails and is retried later. `Overwrite` means "the last one applied wins". That's why a "last order date" should use `Maximum`, not `Overwrite`.

Supported property types: `string`, `bool`, `Guid`, integer and floating-point numbers, `decimal`, `DateTime`, `DateTimeOffset`, `DateOnly`, `TimeOnly`, `TimeSpan`, and enums, plus their nullable forms. EF Core value converters are applied, so an enum stored as a string gets a string parameter.

Requests don't have to come from the typed builder:

```csharp
EntityUpdateRequest.For("Product", productId,
    EntityPropertyUpdateRequest.Increment("SoldQuantity", 3),
    EntityPropertyUpdateRequest.Maximum("LastOrderedAt", DateTimeOffset.UtcNow));
```

Requests name entities by class name unless you register a custom name with `AddTarget<TEntity, TContext>("Name", ...)` and use `EntityUpdateRequest.For<TEntity>(id, entityName: "Name")`.

## How processing works

```mermaid
sequenceDiagram
    participant App as Your code
    participant DB as Database
    participant W as Background worker
    App->>DB: BEGIN; INSERT order; INSERT EntitiesUpdateRequests; COMMIT
    loop every PollInterval (straight away again after a full batch)
        W->>DB: BEGIN; SELECT TOP (1) ... WITH (UPDLOCK, READPAST, ROWLOCK)
        W->>DB: UPDATE [Products] SET [SoldQuantity] = [SoldQuantity] + @v0, ... WHERE [Id] = @key
        W->>DB: UPDATE EntitiesUpdateRequests SET IsCompleted = 1; COMMIT
    end
    W-->>App: IEntityUpdatesAppliedHandler (entities that changed)
```

Each request is handled in its own short transaction on the queue's database:

1. **Claim** the oldest pending request. `UPDLOCK` keeps it locked until the transaction ends, and `READPAST` makes other processors skip it rather than wait. So any number of app instances can process the same queue, and each request is applied exactly once. The test suite runs four processors against 40 requests to check this.
2. **Apply** it with one `UPDATE`. Table, column and key names come from the target DbContext's EF Core model, never from the request, and every value is a parameter. The statement runs on the queue's connection and transaction. That's why targets in another DbContext must use the same database; the processor checks this and refuses targets that don't.
3. **Mark it completed** and commit. The change and the "completed" flag commit together, so a crash can't leave one without the other.

If the `UPDATE` affects no rows (the target was deleted), the request is completed with a note in `Notes`.

### Failures

On any error the request's transaction rolls back, so nothing is half-applied. The error is then recorded in `Notes`:

- **Errors that can never succeed** throw `PermanentEntityUpdateException`: an unknown entity, a property that isn't allowed, a value that doesn't parse, `Increment` on a non-number. These go straight to "given up".
- **Anything else** (deadlock, timeout, the database being unavailable, an overflow) adds 1 to `RetryCount`. The request is retried in the next round, never twice in the same round. After `MaxRetries` attempts it's given up.

Given-up requests stay in the table (`IsCompleted = 0`, `RetryCount >= MaxRetries`). Use `IEntityUpdateRequestStore` to watch the queue and requeue them:

```csharp
[Authorize(Roles = "Admin")]
[Route("api/admin/entity-updates")]
public class EntityUpdatesController(IEntityUpdateRequestStore store, IEntityUpdateRequestProcessor processor) : ControllerBase
{
    [HttpGet] public Task<EntityUpdateRequestSummary> Summary() => store.GetSummaryAsync();
    [HttpGet("failed")] public Task<IReadOnlyList<EntityUpdateRequest>> Failed(int take = 50) => store.GetFailedAsync(take);
    [HttpPost("retry-failed")] public Task<int> RetryFailed() => store.RetryFailedAsync();
    [HttpPost("process")] public Task<EntityUpdateBatchResult> ProcessNow() => processor.ProcessPendingAsync();
}
```

A growing `Pending` count or an old `OldestPendingAt` means processing is behind or not running.

## Handlers

Register `IEntityUpdatesAppliedHandler` implementations with `AddAppliedHandler<T>()` (scoped) to react after a round that changed rows, for example to clear caches. A failing handler is logged; it doesn't undo or retry the updates.

```csharp
public class ClearCatalogCache(IOutputCacheStore cache) : IEntityUpdatesAppliedHandler
{
    public async Task OnEntitiesUpdatedAsync(IReadOnlyCollection<string> entityNames, CancellationToken ct)
    {
        if (entityNames.Contains(nameof(Product)))
            await cache.EvictByTagAsync("catalog", ct);
    }
}
```

## Options

Set them with `.Configure(o => ...)` or `.BindConfiguration("EntityUpdates")`:

```json
"EntityUpdates": {
  "PollInterval": "00:00:05",
  "BatchSize": 100,
  "MaxRetries": 5,
  "Retention": "7.00:00:00",
  "CleanupInterval": "01:00:00"
}
```

| Option | Default | Meaning |
| --- | --- | --- |
| `PollInterval` | 5 s | Wait when the queue is empty; the usual delay before changes show up. |
| `BatchSize` | 100 | Requests per round before checking again. |
| `MaxRetries` | 5 | Failed attempts before a request is given up. |
| `Retention` | 7 days | Completed requests older than this are deleted. |
| `CleanupInterval` | 1 hour | How often the worker deletes them. |

Invalid values stop the host from starting.

## Testing

In integration tests, call `.WithoutBackgroundWorker()` (or set a long `PollInterval`) and run the processor yourself, so tests decide when requests are applied:

```csharp
await services.GetRequiredService<IEntityUpdateRequestProcessor>().ProcessPendingAsync(maxRequests: 10_000);
```

## Other databases

SQL Server (and Azure SQL) is built in. For another database, implement `IEntityUpdateSqlDialect` (identifier quoting, parameter names, and a "claim next and skip locked rows" query) and pass it to `.UseSqlDialect(...)`. For example, PostgreSQL with Npgsql would be:

```csharp
public sealed class PostgreSqlDialect : IEntityUpdateSqlDialect
{
    public string QuoteIdentifier(string identifier) => $"\"{identifier.Replace("\"", "\"\"")}\"";
    public string ParameterPlaceholder(string name) => "@" + name;
    public string BuildClaimNextSql(EntityUpdateClaimQuery q)
    {
        var exclusion = q.ExcludedIdParameters.Count == 0 ? "" : $" AND {q.IdColumn} NOT IN ({string.Join(", ", q.ExcludedIdParameters)})";
        return $"SELECT * FROM {q.Table} WHERE {q.IsCompletedColumn} = FALSE AND {q.RetryCountColumn} < {q.MaxRetriesParameter}{exclusion} " +
               $"ORDER BY {q.CreationDateColumn} LIMIT 1 FOR UPDATE SKIP LOCKED";
    }
}
```

Only the SQL Server dialect is covered by this repository's tests.

## The table

| Column | Type (SQL Server) | Meaning |
| --- | --- | --- |
| `Id` | `uniqueidentifier`, PK | Generated in code. |
| `EntityName` | `nvarchar(200)`, indexed | Registered target name. |
| `EntityRowId` | `nvarchar(450)` | Target key as invariant text, so int, long, Guid and string keys all fit. |
| `EntityPropertiesUpdateRequestsTags` | `nvarchar(max)` | JSON array of `{ ToBeUpdatedPropertyName, NewValue, RequestUpdateValueMode }`. |
| `SystemCreationDate` | `datetime2` | UTC creation time; requests are processed oldest first. |
| `RetryCount` | `int` | Failed attempts. |
| `IsCompleted` | `bit` | Applied. |
| `Notes` | `nvarchar(200)` | Last error, or why a completed request changed nothing. |

There's also an index on `(IsCompleted, SystemCreationDate)`.

Example tags, as stored (values are always invariant-culture text, dates ISO 8601):

```json
[{"ToBeUpdatedPropertyName":"SoldQuantity","NewValue":"2","RequestUpdateValueMode":"Increment"},
 {"ToBeUpdatedPropertyName":"LastOrderedAt","NewValue":"2026-12-02T14:24:01.0342219+00:00","RequestUpdateValueMode":"Maximum"}]
```

### Compared with InnoFramework

The table and JSON shape are InnoFramework's, with these differences:

- `EntityRowId` is text, not `uniqueidentifier`, so non-Guid keys work.
- `SystemCreationDate` is set in code as UTC; there's no `getdate()` default.
- There's no `CurrentCulture` column: values are always invariant-culture.
- The JSON stores mode names, not numbers.
- `Increament` is spelled `Increment`, and `Decrement`, `Maximum` and `Minimum` are added.
- Changes are limited to an explicit allowlist of entities and properties.

## Limitations

- Targets need a single-column primary key and must live in the queue's database.
- One queue (one `AddEntityUpdateRequests<TContext>`) per application.
- Requests are applied at least a few milliseconds after they're saved, never immediately. Read the source data when you need exact numbers.

## Development

```powershell
dotnet test
```

The tests create (and delete) a database on SQL Server LocalDB. Set `ENTITY_UPDATE_REQUESTS_TEST_SQL` to a connection string without a database name to use another server.

To publish a new version to the local NuGet folder, bump `<Version>` in `Directory.Build.props`, then run:

```powershell
.\scripts\pack.ps1
```

It runs the tests, packs both packages and copies them to `D:\NuGet\local` (or `-Feed <folder>`, or the `ENTITY_UPDATE_REQUESTS_FEED` environment variable). The version must be new: NuGet caches packages by version, so projects wouldn't see a re-packed package with the same number.

GitHub Actions (`.github/workflows/ci.yml`) builds, tests and packs on every push. When the repository is on GitHub, pushing a tag such as `v1.0.1` also publishes the packages to GitHub Packages.
