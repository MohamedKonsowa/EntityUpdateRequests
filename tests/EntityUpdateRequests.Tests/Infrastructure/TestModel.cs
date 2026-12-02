using EntityUpdateRequests.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace EntityUpdateRequests.Tests.Infrastructure;

public enum ProductStatus
{
    Draft,
    Active,
    Retired,
}

public class Product
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public int SoldQuantity { get; set; }
    public decimal Revenue { get; set; }
    public DateTimeOffset? LastSoldAt { get; set; }
    public DateTime? FirstSoldAt { get; set; }
    public ProductStatus Status { get; set; }
    public string? Note { get; set; }
}

// Guid key, custom schema, table and column names.
public class Customer
{
    public Guid Id { get; set; }
    public int Visits { get; set; }
}

// Mapped by a second DbContext on the same database, with a string key.
public class Account
{
    public string Id { get; set; } = string.Empty;
    public int Logins { get; set; }
    public long Points { get; set; }
}

public class ShopContext(DbContextOptions<ShopContext> options) : DbContext(options)
{
    public DbSet<Product> Products => Set<Product>();
    public DbSet<Customer> Customers => Set<Customer>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Product>(product =>
        {
            product.Property(p => p.Price).HasPrecision(18, 2);
            product.Property(p => p.Revenue).HasPrecision(18, 2);
            product.Property(p => p.Status).HasConversion<string>().HasMaxLength(20);
        });

        modelBuilder.Entity<Customer>(customer =>
        {
            customer.ToTable("tbl_customers", "crm");
            customer.Property(c => c.Visits).HasColumnName("visit_count");
        });

        modelBuilder.AddEntityUpdateRequests();
    }
}

public class AccountsContext(DbContextOptions<AccountsContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<Account>().Property(a => a.Id).HasMaxLength(64);
}

// Records what the processor reports, for the handler tests.
public sealed class AppliedLog
{
    private readonly List<IReadOnlyCollection<string>> _calls = [];

    public IReadOnlyList<IReadOnlyCollection<string>> Calls
    {
        get { lock (_calls) return [.. _calls]; }
    }

    public void Add(IReadOnlyCollection<string> names)
    {
        lock (_calls) _calls.Add([.. names]);
    }
}

public sealed class RecordingHandler(AppliedLog log) : IEntityUpdatesAppliedHandler
{
    public Task OnEntitiesUpdatedAsync(IReadOnlyCollection<string> entityNames, CancellationToken cancellationToken)
    {
        log.Add(entityNames);
        return Task.CompletedTask;
    }
}
