using CrestApps.Core.Data.EntityCore.Models;
using CrestApps.Core.Security;
using Microsoft.EntityFrameworkCore;

namespace CrestApps.Core.Data.EntityCore.Services;

/// <summary>
/// The Entity Framework Core <see cref="IKeyedHashKeyStore"/>: one <see cref="KeyedHashKeyDocument"/> in the shared
/// documents table, so the store adds no table.
/// </summary>
public sealed class EntityCoreKeyedHashKeyStore : IKeyedHashKeyStore
{
    private const string DocumentType = nameof(KeyedHashKeyDocument);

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
    /// Returns the protected key; when two were saved, the first one.
    /// </summary>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The protected key, or <see langword="null"/> when none was saved yet.</returns>
    public async Task<string> GetProtectedKeyAsync(CancellationToken cancellationToken = default)
    {
        var content = await _dbContext.Documents
            .AsNoTracking()
            .Where(document => document.Type == DocumentType)
            .OrderBy(document => document.Id)
            .Select(document => document.Content)
            .FirstOrDefaultAsync(cancellationToken);

        return content is null
            ? null
            : EntityCoreStoreSerializer.Deserialize<KeyedHashKeyDocument>(content)?.ProtectedKey;
    }

    /// <summary>
    /// Saves a newly made protected key and commits it.
    /// </summary>
    /// <param name="protectedKey">The protected key.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>A task that completes when the key is saved.</returns>
    public async Task SaveProtectedKeyAsync(string protectedKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(protectedKey);

        _dbContext.Documents.Add(new DocumentRecord
        {
            Type = DocumentType,
            Content = EntityCoreStoreSerializer.Serialize(new KeyedHashKeyDocument { ProtectedKey = protectedKey }),
        });

        await _dbContext.SaveChangesAsync(cancellationToken);
    }
}
