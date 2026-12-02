using CrestApps.Core.Security;
using Microsoft.Extensions.Options;
using YesSql;

namespace CrestApps.Core.Data.YesSql.Services;

/// <summary>
/// The YesSql <see cref="IKeyedHashKeyStore"/>: one <see cref="KeyedHashKeyDocument"/> in the default collection, read
/// without an index, so the store adds no table.
/// </summary>
public sealed class YesSqlKeyedHashKeyStore : IKeyedHashKeyStore
{
    private readonly ISession _session;
    private readonly string _collectionName;

    /// <summary>
    /// Initializes a new instance of the <see cref="YesSqlKeyedHashKeyStore"/> class.
    /// </summary>
    /// <param name="session">The session of the key hasher's own scope.</param>
    /// <param name="options">The YesSql store options, whose default collection keeps the key.</param>
    public YesSqlKeyedHashKeyStore(
        ISession session,
        IOptions<YesSqlStoreOptions> options)
    {
        _session = session;
        _collectionName = options.Value.DefaultCollectionName;
    }

    /// <summary>
    /// Returns the protected key; when two were saved, the first one.
    /// </summary>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The protected key, or <see langword="null"/> when none was saved yet.</returns>
    public async Task<string> GetProtectedKeyAsync(CancellationToken cancellationToken = default)
    {
        var document = await _session.Query<KeyedHashKeyDocument>(collection: _collectionName).FirstOrDefaultAsync(cancellationToken);

        return document?.ProtectedKey;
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

        await _session.SaveAsync(new KeyedHashKeyDocument { ProtectedKey = protectedKey }, false, _collectionName, cancellationToken);
        await _session.SaveChangesAsync(cancellationToken);
    }
}
