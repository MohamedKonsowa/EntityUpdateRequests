using EntityUpdateRequests.EntityFrameworkCore;
using EntityUpdateRequests.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace EntityUpdateRequests.Tests;

[Collection(DatabaseCollection.Name)]
public class WorkerTests(DatabaseFixture db)
{
    [Fact]
    public async Task The_background_worker_applies_requests_on_its_own()
    {
        var product = await db.AddProductAsync();

        using var host = Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddDbContext<ShopContext>(o => o.UseSqlServer(db.ConnectionString));
                services.AddEntityUpdateRequests<ShopContext>(updates => updates
                    .Configure(o => o.PollInterval = TimeSpan.FromMilliseconds(100))
                    .AddTarget<Product>(p => p.SoldQuantity));
            })
            .Build();

        await host.StartAsync();
        try
        {
            await db.EnqueueAsync(EntityUpdateRequest.For<Product>(product.Id).Increment(p => p.SoldQuantity, 7));

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while ((await db.GetProductAsync(product.Id)).SoldQuantity != 7 && DateTime.UtcNow < deadline)
                await Task.Delay(100);

            Assert.Equal(7, (await db.GetProductAsync(product.Id)).SoldQuantity);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    [Fact]
    public async Task Invalid_settings_stop_the_host_from_starting()
    {
        using var host = Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddDbContext<ShopContext>(o => o.UseSqlServer(db.ConnectionString));
                services.AddEntityUpdateRequests<ShopContext>(updates => updates.Configure(o => o.BatchSize = 0));
            })
            .Build();

        await Assert.ThrowsAnyAsync<Microsoft.Extensions.Options.OptionsValidationException>(() => host.StartAsync());
    }
}
