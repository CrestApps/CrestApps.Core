using System.Data;
using CrestApps.Core.Security;
using Microsoft.Extensions.Options;
using YesSql;

namespace CrestApps.Core.Data.YesSql.Services;

/// <summary>
/// The YesSql <see cref="IKeyedHashKeyStore"/>: one <see cref="KeyedHashKeyDocument"/> in the default collection, read
/// without an index, so the store adds no table.
/// </summary>
/// <remarks>
/// Each call uses a session of its own, so a key is added or replaced in a serializable transaction that starts with the
/// read: two instances that both find no key, or the same key, can't both save one, because the database makes one of them
/// wait, or fails it.
/// </remarks>
public sealed class YesSqlKeyedHashKeyStore : IKeyedHashKeyStore
{
    private readonly IStore _store;
    private readonly string _collectionName;

    /// <summary>
    /// Initializes a new instance of the <see cref="YesSqlKeyedHashKeyStore"/> class.
    /// </summary>
    /// <param name="store">The YesSql store, which gives each call a session of its own.</param>
    /// <param name="options">The YesSql store options, whose default collection keeps the key.</param>
    public YesSqlKeyedHashKeyStore(
        IStore store,
        IOptions<YesSqlStoreOptions> options)
    {
        _store = store;
        _collectionName = options.Value.DefaultCollectionName;
    }

    /// <summary>
    /// Returns the protected key.
    /// </summary>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The protected key, or <see langword="null"/> when none was saved yet.</returns>
    public async Task<string> GetProtectedKeyAsync(CancellationToken cancellationToken = default)
    {
        await using var session = _store.CreateSession();

        return await ReadProtectedKeyAsync(session, cancellationToken);
    }

    /// <summary>
    /// Saves a newly made protected key unless a key is already saved, in one serializable transaction.
    /// </summary>
    /// <param name="protectedKey">The protected key.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The protected key the store keeps.</returns>
    public async Task<string> AddProtectedKeyAsync(string protectedKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(protectedKey);

        await using var session = _store.CreateSession();

        // The transaction has to be the session's first command, so the read below is part of it.
        await session.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var savedKey = await ReadProtectedKeyAsync(session, cancellationToken);

        if (!string.IsNullOrEmpty(savedKey))
        {
            return savedKey;
        }

        await session.SaveAsync(new KeyedHashKeyDocument { ProtectedKey = protectedKey }, false, _collectionName, cancellationToken);
        await session.SaveChangesAsync(cancellationToken);

        return protectedKey;
    }

    /// <summary>
    /// Replaces a saved key that can't be decrypted any more with a newly made one, in one serializable transaction, only
    /// while the store still keeps the key that can't be decrypted.
    /// </summary>
    /// <param name="unreadableProtectedKey">The saved protected key that can't be decrypted.</param>
    /// <param name="protectedKey">The newly made protected key.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The protected key the store keeps, or <see langword="null"/> when it keeps none any more.</returns>
    public async Task<string> ReplaceProtectedKeyAsync(string unreadableProtectedKey, string protectedKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(unreadableProtectedKey);
        ArgumentException.ThrowIfNullOrEmpty(protectedKey);

        await using var session = _store.CreateSession();

        await session.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var document = await session.Query<KeyedHashKeyDocument>(collection: _collectionName).FirstOrDefaultAsync(cancellationToken);

        if (document?.ProtectedKey != unreadableProtectedKey)
        {
            return document?.ProtectedKey;
        }

        document.ProtectedKey = protectedKey;

        await session.SaveAsync(document, false, _collectionName, cancellationToken);
        await session.SaveChangesAsync(cancellationToken);

        return protectedKey;
    }

    private async Task<string> ReadProtectedKeyAsync(ISession session, CancellationToken cancellationToken)
    {
        var document = await session.Query<KeyedHashKeyDocument>(collection: _collectionName).FirstOrDefaultAsync(cancellationToken);

        return document?.ProtectedKey;
    }
}
