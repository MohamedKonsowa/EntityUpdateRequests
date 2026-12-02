using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EntityUpdateRequests;

/// <summary>
/// A queued change to properties of another entity (for example <c>Product.SoldQuantity += 3</c>), applied later
/// by a background processor. Add it in the same transaction as the change that causes it, so it exists
/// if, and only if, that change was saved.
/// </summary>
public class EntityUpdateRequest
{
    /// <summary>Maximum length of <see cref="EntityName"/>.</summary>
    public const int EntityNameMaxLength = 200;

    /// <summary>Maximum length of <see cref="EntityRowId"/>.</summary>
    public const int EntityRowIdMaxLength = 450;

    /// <summary>Maximum length of <see cref="Notes"/>.</summary>
    public const int NotesMaxLength = 200;

    /// <summary>
    /// JSON settings for <see cref="EntityPropertiesUpdateRequestsTags"/>: enum names instead of numbers and
    /// no \uXXXX escaping, so the stored JSON is easy to read in the database.
    /// </summary>
    public static readonly JsonSerializerOptions TagsJsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() },
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Unique id.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The target entity's registered name (by default its class name, e.g. <c>Product</c>).</summary>
    public string EntityName { get; set; } = string.Empty;

    /// <summary>The target row's primary key as invariant-culture text.</summary>
    public string EntityRowId { get; set; } = string.Empty;

    /// <summary>JSON array of <see cref="EntityPropertyUpdateRequest"/>.</summary>
    public string EntityPropertiesUpdateRequestsTags { get; set; } = "[]";

    /// <summary>When the request was created (UTC). Requests are processed oldest first.</summary>
    public DateTime SystemCreationDate { get; set; } = DateTime.UtcNow;

    /// <summary>Failed attempts so far. The request is given up on when this reaches the configured maximum.</summary>
    public int RetryCount { get; set; }

    /// <summary>Set once the request has been applied.</summary>
    public bool IsCompleted { get; set; }

    /// <summary>Why the last attempt failed, or why a completed request changed nothing.</summary>
    public string? Notes { get; set; }

    /// <summary>Creates a request for the entity registered as <paramref name="entityName"/>.</summary>
    public static EntityUpdateRequest For(string entityName, object entityRowId, params EntityPropertyUpdateRequest[] propertyRequests)
        => Create(entityName, entityRowId, propertyRequests);

    /// <summary>
    /// Starts a typed request for <typeparamref name="TEntity"/>, e.g.
    /// <c>EntityUpdateRequest.For&lt;Product&gt;(id).Increment(p =&gt; p.SoldQuantity, 3)</c>.
    /// The entity name defaults to the class name, which is also the default registered name.
    /// </summary>
    public static EntityUpdateRequestBuilder<TEntity> For<TEntity>(object entityRowId, string? entityName = null)
        => new(entityName ?? typeof(TEntity).Name, entityRowId);

    /// <summary>Creates a request from property changes.</summary>
    public static EntityUpdateRequest Create(string entityName, object entityRowId, IEnumerable<EntityPropertyUpdateRequest> propertyRequests)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityName);
        ArgumentNullException.ThrowIfNull(entityRowId);

        var requests = propertyRequests.ToList();
        if (requests.Count == 0)
            throw new ArgumentException("At least one property update is required.", nameof(propertyRequests));

        var duplicate = requests.GroupBy(r => r.ToBeUpdatedPropertyName).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new ArgumentException($"{duplicate.Key} is updated more than once in one request.", nameof(propertyRequests));

        var rowId = FormatRowId(entityRowId);
        if (entityName.Length > EntityNameMaxLength)
            throw new ArgumentException($"The entity name can't be longer than {EntityNameMaxLength} characters.", nameof(entityName));
        if (rowId.Length > EntityRowIdMaxLength)
            throw new ArgumentException($"The row id can't be longer than {EntityRowIdMaxLength} characters.", nameof(entityRowId));

        return new EntityUpdateRequest
        {
            EntityName = entityName,
            EntityRowId = rowId,
            EntityPropertiesUpdateRequestsTags = JsonSerializer.Serialize(requests, TagsJsonOptions),
        };
    }

    /// <summary>Reads the property changes from <see cref="EntityPropertiesUpdateRequestsTags"/>.</summary>
    public IReadOnlyList<EntityPropertyUpdateRequest> GetPropertyRequests()
        => JsonSerializer.Deserialize<List<EntityPropertyUpdateRequest>>(EntityPropertiesUpdateRequestsTags, TagsJsonOptions) ?? [];

    private static string FormatRowId(object rowId) => rowId switch
    {
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => rowId.ToString() ?? string.Empty,
    };
}
