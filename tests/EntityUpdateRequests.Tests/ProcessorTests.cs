using EntityUpdateRequests.EntityFrameworkCore;
using EntityUpdateRequests.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EntityUpdateRequests.Tests;

[Collection(DatabaseCollection.Name)]
public class ProcessorTests(DatabaseFixture db)
{
    [Fact]
    public async Task Applies_every_mode_in_one_statement()
    {
        var product = await db.AddProductAsync(p =>
        {
            p.SoldQuantity = 10;
            p.Revenue = 100m;
            p.Note = "before";
            p.FirstSoldAt = new DateTime(2026, 6, 1);
        });
        var soldAt = new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);

        await db.EnqueueAsync(EntityUpdateRequest.For<Product>(product.Id)
            .Increment(p => p.SoldQuantity, 3)
            .Decrement(p => p.Revenue, 25.5m)
            .Maximum(p => p.LastSoldAt, soldAt)
            .Minimum(p => p.FirstSoldAt, new DateTime(2026, 1, 1))
            .Overwrite(p => p.Status, ProductStatus.Retired)
            .Overwrite(p => p.Note, null));

        await db.ProcessAllAsync();

        var updated = await db.GetProductAsync(product.Id);
        Assert.Equal(13, updated.SoldQuantity);
        Assert.Equal(74.5m, updated.Revenue);
        Assert.Equal(soldAt, updated.LastSoldAt);
        Assert.Equal(new DateTime(2026, 1, 1), updated.FirstSoldAt);
        Assert.Equal(ProductStatus.Retired, updated.Status);
        Assert.Null(updated.Note);
    }

    [Fact]
    public async Task Maximum_and_minimum_give_the_same_result_in_any_order()
    {
        var product = await db.AddProductAsync();
        var early = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var late = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        // The later date is applied first.
        await db.EnqueueAsync(EntityUpdateRequest.For<Product>(product.Id).Maximum(p => p.LastSoldAt, late).Minimum(p => p.FirstSoldAt, late.UtcDateTime));
        await db.ProcessAllAsync();
        await db.EnqueueAsync(EntityUpdateRequest.For<Product>(product.Id).Maximum(p => p.LastSoldAt, early).Minimum(p => p.FirstSoldAt, early.UtcDateTime));
        await db.ProcessAllAsync();

        var updated = await db.GetProductAsync(product.Id);
        Assert.Equal(late, updated.LastSoldAt);
        Assert.Equal(early.UtcDateTime, updated.FirstSoldAt);
    }

    [Fact]
    public async Task Works_with_guid_keys_and_custom_table_and_column_names()
    {
        var id = Guid.NewGuid();
        await db.WithShopAsync(async shop =>
        {
            shop.Customers.Add(new Customer { Id = id, Visits = 1 });
            return await shop.SaveChangesAsync();
        });

        await db.EnqueueAsync(EntityUpdateRequest.For<Customer>(id).Increment(c => c.Visits, 4));
        await db.ProcessAllAsync();

        Assert.Equal(5, await db.WithShopAsync(shop => shop.Customers.Where(c => c.Id == id).Select(c => c.Visits).SingleAsync()));
    }

    [Fact]
    public async Task Updates_entities_of_another_context_on_the_same_database()
    {
        var id = $"acc-{Guid.NewGuid():N}";
        await db.WithScopeAsync(async sp =>
        {
            var accounts = sp.GetRequiredService<AccountsContext>();
            accounts.Accounts.Add(new Account { Id = id, Logins = 2, Points = 10 });
            return await accounts.SaveChangesAsync();
        });

        await db.EnqueueAsync(EntityUpdateRequest.For<Account>(id).Increment(a => a.Logins, 1).Increment(a => a.Points, 5_000_000_000L));
        await db.ProcessAllAsync();

        var account = await db.WithScopeAsync(sp => sp.GetRequiredService<AccountsContext>().Accounts.AsNoTracking().SingleAsync(a => a.Id == id));
        Assert.Equal(3, account.Logins);
        Assert.Equal(5_000_000_010L, account.Points);
    }

    [Fact]
    public async Task Requests_are_only_saved_with_the_callers_changes()
    {
        var product = await db.AddProductAsync();
        Task<int> CountAsync() => db.WithShopAsync(shop =>
            shop.Set<EntityUpdateRequest>().CountAsync(r => r.EntityName == "Product" && r.EntityRowId == product.Id.ToString()));

        // Enqueued but never saved.
        await db.WithScopeAsync(sp =>
        {
            sp.GetRequiredService<IEntityUpdateRequestQueue>().Enqueue(EntityUpdateRequest.For<Product>(product.Id).Increment(p => p.SoldQuantity, 1));
            return Task.FromResult(0);
        });
        Assert.Equal(0, await CountAsync());

        // Saved inside a transaction that's rolled back.
        await db.WithScopeAsync(async sp =>
        {
            var shop = sp.GetRequiredService<ShopContext>();
            await using var transaction = await shop.Database.BeginTransactionAsync();
            sp.GetRequiredService<IEntityUpdateRequestQueue>().Enqueue(EntityUpdateRequest.For<Product>(product.Id).Increment(p => p.SoldQuantity, 1));
            await shop.SaveChangesAsync();
            await transaction.RollbackAsync();
            return 0;
        });
        Assert.Equal(0, await CountAsync());

        await db.EnqueueAsync(EntityUpdateRequest.For<Product>(product.Id).Increment(p => p.SoldQuantity, 1));
        Assert.Equal(1, await CountAsync());
    }

    [Fact]
    public async Task Requests_that_can_never_succeed_are_given_up_on_at_once()
    {
        var product = await db.AddProductAsync(p => p.Price = 99m);
        var unknownEntity = EntityUpdateRequest.For("Spaceship", 1, EntityPropertyUpdateRequest.Increment("Fuel", 1));
        var notAllowed = EntityUpdateRequest.For("Product", product.Id, EntityPropertyUpdateRequest.Overwrite("Price", 1m));
        var badValue = EntityUpdateRequest.For("Product", product.Id, EntityPropertyUpdateRequest.Overwrite("LastSoldAt", "not a date"));
        await db.EnqueueAsync(unknownEntity, notAllowed, badValue);

        var result = await db.ProcessAllAsync();
        Assert.True(result.Failed >= 3);

        foreach (var (request, expected) in new[] { (unknownEntity, "isn't a registered update target"), (notAllowed, "can't be changed"), (badValue, "isn't a valid DateTimeOffset") })
        {
            var reloaded = await db.GetRequestAsync(request.Id);
            Assert.False(reloaded.IsCompleted);
            Assert.Equal(DatabaseFixture.MaxRetries, reloaded.RetryCount);
            Assert.Contains(expected, reloaded.Notes);
        }

        // The allowlist protected the price.
        Assert.Equal(99m, (await db.GetProductAsync(product.Id)).Price);
        await db.RemoveRequestsAsync(unknownEntity.Id, notAllowed.Id, badValue.Id);
    }

    [Fact]
    public async Task Database_errors_are_retried_then_given_up_on_and_can_be_requeued()
    {
        var product = await db.AddProductAsync(p => p.SoldQuantity = 1);

        // Adding int.MaxValue to 1 overflows in SQL Server: a database error, so it's retried.
        EntityUpdateRequest overflow = EntityUpdateRequest.For<Product>(product.Id).Increment(p => p.SoldQuantity, int.MaxValue);
        await db.EnqueueAsync(overflow);

        await db.ProcessAllAsync();
        var afterFirst = await db.GetRequestAsync(overflow.Id);
        Assert.False(afterFirst.IsCompleted);
        Assert.Equal(1, afterFirst.RetryCount);
        Assert.False(string.IsNullOrEmpty(afterFirst.Notes));

        // One more attempt per round, until MaxRetries.
        for (var i = 0; i < DatabaseFixture.MaxRetries; i++)
            await db.ProcessAllAsync();
        Assert.Equal(DatabaseFixture.MaxRetries, (await db.GetRequestAsync(overflow.Id)).RetryCount);

        var summary = await db.WithScopeAsync(sp => sp.GetRequiredService<IEntityUpdateRequestStore>().GetSummaryAsync());
        Assert.True(summary.Failed >= 1);
        var failed = await db.WithScopeAsync(sp => sp.GetRequiredService<IEntityUpdateRequestStore>().GetFailedAsync(200));
        Assert.Contains(failed, r => r.Id == overflow.Id);

        var requeued = await db.WithScopeAsync(sp => sp.GetRequiredService<IEntityUpdateRequestStore>().RetryFailedAsync());
        Assert.True(requeued >= 1);
        Assert.Equal(0, (await db.GetRequestAsync(overflow.Id)).RetryCount);

        await db.RemoveRequestsAsync(overflow.Id);
        Assert.Equal(1, (await db.GetProductAsync(product.Id)).SoldQuantity);
    }

    [Fact]
    public async Task A_request_for_a_deleted_row_completes_with_a_note()
    {
        EntityUpdateRequest request = EntityUpdateRequest.For<Product>(int.MaxValue).Increment(p => p.SoldQuantity, 1);
        await db.EnqueueAsync(request);

        await db.ProcessAllAsync();

        var reloaded = await db.GetRequestAsync(request.Id);
        Assert.True(reloaded.IsCompleted);
        Assert.Contains("no longer exists", reloaded.Notes);
    }

    [Fact]
    public async Task Processors_running_at_the_same_time_apply_each_request_once()
    {
        var product = await db.AddProductAsync();
        await db.EnqueueAsync(Enumerable.Range(0, 40)
            .Select(_ => (EntityUpdateRequest)EntityUpdateRequest.For<Product>(product.Id).Increment(p => p.SoldQuantity, 1))
            .ToArray());

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(db.ProcessAllAsync)));

        Assert.True(results.Sum(r => r.Completed) >= 40);
        Assert.Equal(40, (await db.GetProductAsync(product.Id)).SoldQuantity);
    }

    [Fact]
    public async Task Handlers_hear_which_entities_changed()
    {
        await db.ProcessAllAsync();
        var before = db.AppliedLog.Calls.Count;

        // Nothing pending: no call.
        await db.ProcessAllAsync();
        Assert.Equal(before, db.AppliedLog.Calls.Count);

        var product = await db.AddProductAsync();
        await db.EnqueueAsync(EntityUpdateRequest.For<Product>(product.Id).Increment(p => p.SoldQuantity, 1));
        var result = await db.ProcessAllAsync();

        Assert.Contains("Product", result.UpdatedEntityNames);
        Assert.Equal(before + 1, db.AppliedLog.Calls.Count);
        Assert.Contains("Product", db.AppliedLog.Calls[^1]);
    }

    [Fact]
    public async Task Old_completed_requests_can_be_deleted()
    {
        var product = await db.AddProductAsync();
        EntityUpdateRequest request = EntityUpdateRequest.For<Product>(product.Id).Increment(p => p.SoldQuantity, 1);
        request.SystemCreationDate = DateTime.UtcNow.AddDays(-30);
        await db.EnqueueAsync(request);
        await db.ProcessAllAsync();

        var deleted = await db.WithScopeAsync(sp => sp.GetRequiredService<IEntityUpdateRequestStore>().DeleteCompletedBeforeAsync(DateTime.UtcNow.AddDays(-7)));

        Assert.True(deleted >= 1);
        Assert.False(await db.WithShopAsync(shop => shop.Set<EntityUpdateRequest>().AnyAsync(r => r.Id == request.Id)));
    }

    [Fact]
    public async Task A_target_on_another_database_is_refused()
    {
        // Same queue database, but the Accounts context points somewhere else.
        await using var services = DatabaseFixture.BuildServices(db.ConnectionString, db.ConnectionString.Replace("EntityUpdateRequestsTests_", "SomeOtherDatabase_"));
        EntityUpdateRequest request = EntityUpdateRequest.For<Account>("acc-x").Increment(a => a.Logins, 1);
        await db.EnqueueAsync(request);

        await services.GetRequiredService<IEntityUpdateRequestProcessor>().ProcessPendingAsync(100_000);

        var reloaded = await db.GetRequestAsync(request.Id);
        Assert.False(reloaded.IsCompleted);
        Assert.Contains("different database", reloaded.Notes);
        await db.RemoveRequestsAsync(request.Id);
    }

    [Fact]
    public async Task Enqueueing_on_a_context_without_the_mapping_explains_the_fix()
    {
        var services = new ServiceCollection();
        services.AddDbContext<AccountsContext>(o => o.UseSqlServer(db.ConnectionString));
        services.AddEntityUpdateRequests<AccountsContext>(updates => updates.WithoutBackgroundWorker());
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var error = Assert.Throws<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<IEntityUpdateRequestQueue>().Enqueue(EntityUpdateRequest.For<Account>("a").Increment(a => a.Logins, 1)));
        Assert.Contains("AddEntityUpdateRequests()", error.Message);
    }

    [Fact]
    public void Registering_the_same_target_twice_fails()
    {
        var services = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => services.AddEntityUpdateRequests<ShopContext>(updates => updates
            .AddTarget<Product>(p => p.SoldQuantity)
            .AddTarget<Product>(p => p.Revenue)));
    }
}
