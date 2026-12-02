using System.Globalization;
using EntityUpdateRequests.EntityFrameworkCore;
using EntityUpdateRequests.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace EntityUpdateRequests.Tests;

// No database needed.
public class RequestModelTests
{
    [Fact]
    public void Typed_builder_writes_property_names_and_invariant_values()
    {
        var original = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            EntityUpdateRequest request = EntityUpdateRequest.For<Product>(7)
                .Increment(p => p.Revenue, 1234.5m)
                .Maximum(p => p.LastSoldAt, new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.FromHours(2)))
                .Overwrite(p => p.Status, ProductStatus.Retired)
                .Overwrite(p => p.Note, null);

            Assert.Equal("Product", request.EntityName);
            Assert.Equal("7", request.EntityRowId);
            Assert.Equal(
                """[{"ToBeUpdatedPropertyName":"Revenue","NewValue":"1234.5","RequestUpdateValueMode":"Increment"},""" +
                """{"ToBeUpdatedPropertyName":"LastSoldAt","NewValue":"2026-03-04T05:06:07.0000000+02:00","RequestUpdateValueMode":"Maximum"},""" +
                """{"ToBeUpdatedPropertyName":"Status","NewValue":"Retired","RequestUpdateValueMode":"Overwrite"},""" +
                """{"ToBeUpdatedPropertyName":"Note","NewValue":null,"RequestUpdateValueMode":"Overwrite"}]""",
                request.EntityPropertiesUpdateRequestsTags);

            var parsed = request.GetPropertyRequests();
            Assert.Equal(RequestUpdateValueMode.Maximum, parsed[1].RequestUpdateValueMode);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void Builder_accepts_only_direct_properties()
    {
        var builder = EntityUpdateRequest.For<Product>(1);
        Assert.Throws<ArgumentException>(() => builder.Increment(p => p.SoldQuantity + 1, 1));
        Assert.Throws<ArgumentException>(() => builder.Overwrite(p => p.Name.Length, 3));
    }

    [Fact]
    public void Requests_are_validated_when_created()
    {
        Assert.Throws<ArgumentException>(() => EntityUpdateRequest.For<Product>(1).Build());
        Assert.Throws<ArgumentException>(() => EntityUpdateRequest.For<Product>(1).Increment(p => p.SoldQuantity, 1).Increment(p => p.SoldQuantity, 2).Build());
        Assert.Throws<ArgumentException>(() => EntityUpdateRequest.For(new string('x', 201), 1, EntityPropertyUpdateRequest.Increment("A", 1)));
        Assert.Throws<ArgumentNullException>(() => EntityPropertyUpdateRequest.Increment("A", null!));
    }

    [Fact]
    public void Custom_entity_names_are_kept()
    {
        EntityUpdateRequest request = EntityUpdateRequest.For<Product>(1, entityName: "CatalogItem").Increment(p => p.SoldQuantity, 1);
        Assert.Equal("CatalogItem", request.EntityName);
    }

    private static ShopContext ModelOnlyContext()
        => new(new DbContextOptionsBuilder<ShopContext>().UseSqlServer("Server=.;Database=ModelOnly").Options);

    private static readonly EntityUpdateTarget ProductTarget =
        new("Product", typeof(Product), typeof(ShopContext), new HashSet<string> { "SoldQuantity", "Status", "FirstSoldAt" });

    private static readonly EntityUpdateTarget CustomerTarget =
        new("Customer", typeof(Customer), typeof(ShopContext), new HashSet<string> { "Visits" });

    [Fact]
    public void Sql_uses_mapped_names_and_parameters()
    {
        using var db = ModelOnlyContext();
        var id = Guid.NewGuid();
        var command = EntityUpdateSqlBuilder.Build(db.Model, CustomerTarget,
            EntityUpdateRequest.For<Customer>(id).Increment(c => c.Visits, 2), new SqlServerEntityUpdateSqlDialect());

        Assert.Equal("UPDATE [crm].[tbl_customers] SET [visit_count] = [visit_count] + @v0 WHERE [Id] = @key", command.Sql);
        Assert.Equal(id, command.Parameters.Single(p => p.Key == "@key").Value);
        Assert.Equal(2, command.Parameters.Single(p => p.Key == "@v0").Value);
    }

    [Fact]
    public void Sql_converts_values_like_the_model_does()
    {
        using var db = ModelOnlyContext();
        var command = EntityUpdateSqlBuilder.Build(db.Model, ProductTarget,
            EntityUpdateRequest.For<Product>(5).Overwrite(p => p.Status, ProductStatus.Active).Minimum(p => p.FirstSoldAt, new DateTime(2026, 1, 1)),
            new SqlServerEntityUpdateSqlDialect());

        Assert.Equal(
            "UPDATE [Products] SET [Status] = @v0, [FirstSoldAt] = CASE WHEN [FirstSoldAt] IS NULL OR [FirstSoldAt] > @v1 THEN @v1 ELSE [FirstSoldAt] END WHERE [Id] = @key",
            command.Sql);
        // The enum is stored as a string, so the parameter is the string.
        Assert.Equal("Active", command.Parameters.Single(p => p.Key == "@v0").Value);
        Assert.Equal(5, command.Parameters.Single(p => p.Key == "@key").Value);
    }

    [Theory]
    [InlineData("Price", "1", RequestUpdateValueMode.Overwrite, "can't be changed")]
    [InlineData("Status", "Retired", RequestUpdateValueMode.Increment, "isn't a number")]
    [InlineData("SoldQuantity", "1.5", RequestUpdateValueMode.Increment, "isn't a valid Int32")]
    [InlineData("Status", "Sold", RequestUpdateValueMode.Overwrite, "isn't a valid ProductStatus")]
    [InlineData("SoldQuantity", null, RequestUpdateValueMode.Overwrite, "can't be set to null")]
    public void Invalid_requests_fail_permanently(string property, string? value, RequestUpdateValueMode mode, string expected)
    {
        using var db = ModelOnlyContext();
        var request = EntityUpdateRequest.For("Product", 1, new EntityPropertyUpdateRequest { ToBeUpdatedPropertyName = property, NewValue = value, RequestUpdateValueMode = mode });

        var error = Assert.Throws<PermanentEntityUpdateException>(() =>
            EntityUpdateSqlBuilder.Build(db.Model, ProductTarget, request, new SqlServerEntityUpdateSqlDialect()));
        Assert.Contains(expected, error.Message);
    }
}
