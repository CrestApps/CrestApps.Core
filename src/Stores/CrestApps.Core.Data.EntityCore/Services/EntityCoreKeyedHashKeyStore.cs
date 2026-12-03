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
/// first, saving this one fails, and the hasher reads the key that was kept. A key that can't be decrypted is replaced by
/// one update that matches the content it replaces, so only one instance's replacement is kept.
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

        return ReadProtectedKey(content);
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

    /// <summary>
    /// Replaces a saved key that can't be decrypted any more with a newly made one, only while the store still keeps the
    /// key that can't be decrypted.
    /// </summary>
    /// <param name="unreadableProtectedKey">The saved protected key that can't be decrypted.</param>
    /// <param name="protectedKey">The newly made protected key.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The protected key the store keeps, or <see langword="null"/> when it keeps none any more.</returns>
    public async Task<string> ReplaceProtectedKeyAsync(string unreadableProtectedKey, string protectedKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(unreadableProtectedKey);
        ArgumentException.ThrowIfNullOrEmpty(protectedKey);

        var saved = await _dbContext.CatalogRecords
            .AsNoTracking()
            .Where(record => record.EntityType == _entityType && record.ItemId == KeyItemId)
            .Select(record => new { record.DocumentId, record.Document.Content })
            .FirstOrDefaultAsync(cancellationToken);

        var savedKey = ReadProtectedKey(saved?.Content);

        if (savedKey != unreadableProtectedKey)
        {
            return savedKey;
        }

        var content = EntityCoreStoreSerializer.Serialize(new KeyedHashKeyDocument { ProtectedKey = protectedKey });

        // The update matches the content that was read, so when two instances replace the key at the same moment, only the
        // first changes the row; the other changes none and reads the key that was kept.
        var updatedRows = await _dbContext.Documents
            .Where(document => document.Id == saved.DocumentId && document.Content == saved.Content)
            .ExecuteUpdateAsync(setters => setters.SetProperty(document => document.Content, content), cancellationToken);

        return updatedRows == 1
            ? protectedKey
            : await GetProtectedKeyAsync(cancellationToken);
    }

    private static string ReadProtectedKey(string content)
    {
        return content is null
            ? null
            : EntityCoreStoreSerializer.Deserialize<KeyedHashKeyDocument>(content)?.ProtectedKey;
    }
}
