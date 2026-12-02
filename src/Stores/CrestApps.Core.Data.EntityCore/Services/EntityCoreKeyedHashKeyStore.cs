using CrestApps.Core.Data.EntityCore.Models;
using CrestApps.Core.Security;
using Microsoft.EntityFrameworkCore;

namespace CrestApps.Core.Data.EntityCore.Services;

/// <summary>
/// The Entity Framework Core <see cref="IKeyedHashKeyStore"/>: one <see cref="KeyedHashKeyDocument"/> kept as a catalog
/// record with a fixed id, so the store adds no table.
/// </summary>
/// <remarks>
/// The catalog's unique index on the entity type and the item id lets only one key in: when another instance saved its key
/// first, saving this one fails, and the hasher reads the key that was kept.
/// </remarks>
public sealed class EntityCoreKeyedHashKeyStore : IKeyedHashKeyStore
{
    private const string KeyItemId = "default";

    private static readonly string _entityType = CatalogRecordFactory.GetEntityType<KeyedHashKeyDocument>();

    private readonly CrestAppsEntityDbContext _dbContext;

    /// <summary>
    /// Initializes a new instance of the <see cref="EntityCoreKeyedHashKeyStore"/> class.
    /// </summary>
    /// <param name="dbContext">The database context of the key hasher's own scope.</param>
    public EntityCoreKeyedHashKeyStore(CrestAppsEntityDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    /// <summary>
    /// Returns the protected key.
    /// </summary>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The protected key, or <see langword="null"/> when none was saved yet.</returns>
    public async Task<string> GetProtectedKeyAsync(CancellationToken cancellationToken = default)
    {
        var content = await _dbContext.CatalogRecords
            .AsNoTracking()
            .Where(record => record.EntityType == _entityType && record.ItemId == KeyItemId)
            .Select(record => record.Document.Content)
            .FirstOrDefaultAsync(cancellationToken);

        return content is null
            ? null
            : EntityCoreStoreSerializer.Deserialize<KeyedHashKeyDocument>(content)?.ProtectedKey;
    }

    /// <summary>
    /// Saves a newly made protected key unless a key is already saved. When another instance saves its key at the same
    /// moment, the unique catalog index refuses one of them and saving throws.
    /// </summary>
    /// <param name="protectedKey">The protected key.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The protected key the store keeps.</returns>
    public async Task<string> AddProtectedKeyAsync(string protectedKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(protectedKey);

        var savedKey = await GetProtectedKeyAsync(cancellationToken);

        if (!string.IsNullOrEmpty(savedKey))
        {
            return savedKey;
        }

        _dbContext.CatalogRecords.Add(new CatalogRecord
        {
            EntityType = _entityType,
            ItemId = KeyItemId,
            Document = new DocumentRecord
            {
                Type = _entityType,
                Content = EntityCoreStoreSerializer.Serialize(new KeyedHashKeyDocument { ProtectedKey = protectedKey }),
            },
        });

        await _dbContext.SaveChangesAsync(cancellationToken);

        return protectedKey;
    }
}
