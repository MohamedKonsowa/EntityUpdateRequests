using EntityUpdateRequests.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace EntityUpdateRequests.Tests.Infrastructure;

// A throwaway SQL Server database shared by the integration tests (which run one after another).
// Uses LocalDB; set ENTITY_UPDATE_REQUESTS_TEST_SQL to a connection string without a database to use another server.
public sealed class DatabaseFixture : IAsyncLifetime
{
    public const int MaxRetries = 3;

    public DatabaseFixture()
    {
        var server = Environment.GetEnvironmentVariable("ENTITY_UPDATE_REQUESTS_TEST_SQL")
            ?? @"Server=(localdb)\MSSQLLocalDB;Trusted_Connection=True;TrustServerCertificate=True";
        ConnectionString = $"{server.TrimEnd(';')};Database=EntityUpdateRequestsTests_{Guid.NewGuid():N}";
        Services = BuildServices(ConnectionString, ConnectionString);
    }

    public string ConnectionString { get; }

    public ServiceProvider Services { get; }

    public AppliedLog AppliedLog => Services.GetRequiredService<AppliedLog>();

    // The services an application would register. accountsConnectionString lets a test point the second
    // context at another database.
    public static ServiceProvider BuildServices(string connectionString, string accountsConnectionString, Action<EntityUpdateRequestsBuilder<ShopContext>>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<AppliedLog>();
        services.AddDbContext<ShopContext>(o => o.UseSqlServer(connectionString));
        services.AddDbContext<AccountsContext>(o => o.UseSqlServer(accountsConnectionString));
        services.AddEntityUpdateRequests<ShopContext>(updates =>
        {
            updates.Configure(o => o.MaxRetries = MaxRetries)
                   .AddTarget<Product>(p => p.SoldQuantity, p => p.Revenue, p => p.LastSoldAt, p => p.FirstSoldAt, p => p.Status, p => p.Note)
                   .AddTarget<Customer>(c => c.Visits)
                   .AddTarget<Account, AccountsContext>(a => a.Logins, a => a.Points)
                   .AddAppliedHandler<RecordingHandler>()
                   .WithoutBackgroundWorker();
            configure?.Invoke(updates);
        });
        return services.BuildServiceProvider(validateScopes: true);
    }

    public async Task InitializeAsync()
    {
        await using var scope = Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ShopContext>().Database.EnsureCreatedAsync();

        // EnsureCreated does nothing once the database exists, so create the second context's tables directly.
        var accounts = scope.ServiceProvider.GetRequiredService<AccountsContext>();
        await accounts.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
    }

    public async Task DisposeAsync()
    {
        await using (var scope = Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ShopContext>().Database.EnsureDeletedAsync();
        await Services.DisposeAsync();
    }

    public async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    public Task<T> WithShopAsync<T>(Func<ShopContext, Task<T>> action)
        => WithScopeAsync(sp => action(sp.GetRequiredService<ShopContext>()));

    public Task<EntityUpdateBatchResult> ProcessAllAsync()
        => Services.GetRequiredService<IEntityUpdateRequestProcessor>().ProcessPendingAsync(maxRequests: 100_000);

    // Queues requests the way an application does: through the queue, saved by SaveChanges.
    public Task EnqueueAsync(params EntityUpdateRequest[] requests)
        => WithScopeAsync(async sp =>
        {
            sp.GetRequiredService<IEntityUpdateRequestQueue>().Enqueue(requests);
            return await sp.GetRequiredService<ShopContext>().SaveChangesAsync();
        });

    public Task<Product> AddProductAsync(Action<Product>? configure = null)
        => WithShopAsync(async db =>
        {
            var product = new Product { Name = $"Product {Guid.NewGuid():N}", Price = 10m };
            configure?.Invoke(product);
            db.Products.Add(product);
            await db.SaveChangesAsync();
            return product;
        });

    public Task<Product> GetProductAsync(int id)
        => WithShopAsync(db => db.Products.AsNoTracking().SingleAsync(p => p.Id == id));

    public Task<EntityUpdateRequest> GetRequestAsync(Guid id)
        => WithShopAsync(db => db.Set<EntityUpdateRequest>().AsNoTracking().SingleAsync(r => r.Id == id));

    public Task RemoveRequestsAsync(params Guid[] ids)
        => WithShopAsync(db => db.Set<EntityUpdateRequest>().Where(r => ids.Contains(r.Id)).ExecuteDeleteAsync());
}

[CollectionDefinition(Name)]
public sealed class DatabaseCollection : ICollectionFixture<DatabaseFixture>
{
    public const string Name = "Database";
}
