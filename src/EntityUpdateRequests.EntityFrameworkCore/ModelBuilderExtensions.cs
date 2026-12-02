using Microsoft.EntityFrameworkCore;

namespace EntityUpdateRequests.EntityFrameworkCore;

/// <summary>Maps the request table.</summary>
public static class ModelBuilderExtensions
{
    /// <summary>The default table name, the same as InnoFramework's.</summary>
    public const string DefaultTableName = "EntitiesUpdateRequests";

    /// <summary>
    /// Maps <see cref="EntityUpdateRequest"/> to <paramref name="tableName"/>. Call it in the <c>OnModelCreating</c> of
    /// the DbContext you pass to <c>AddEntityUpdateRequests&lt;TContext&gt;()</c>, then add a migration.
    /// </summary>
    public static ModelBuilder AddEntityUpdateRequests(this ModelBuilder modelBuilder, string tableName = DefaultTableName, string? schema = null)
    {
        modelBuilder.Entity<EntityUpdateRequest>(request =>
        {
            request.ToTable(tableName, schema);
            request.HasKey(r => r.Id);
            request.Property(r => r.Id).ValueGeneratedNever();

            request.Property(r => r.EntityName).IsRequired().HasMaxLength(EntityUpdateRequest.EntityNameMaxLength);
            request.HasIndex(r => r.EntityName);

            request.Property(r => r.EntityRowId).IsRequired().HasMaxLength(EntityUpdateRequest.EntityRowIdMaxLength);
            request.Property(r => r.EntityPropertiesUpdateRequestsTags).IsRequired();
            request.Property(r => r.Notes).HasMaxLength(EntityUpdateRequest.NotesMaxLength);

            // The processor's "oldest pending request" query.
            request.HasIndex(r => new { r.IsCompleted, r.SystemCreationDate });
        });

        return modelBuilder;
    }
}
