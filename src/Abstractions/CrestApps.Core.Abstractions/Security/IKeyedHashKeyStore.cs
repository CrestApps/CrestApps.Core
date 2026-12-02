namespace CrestApps.Core.Security;

/// <summary>
/// Keeps the key of the <see cref="IKeyedHasher"/>. The host supplies it, since only the host knows its database: the
/// YesSql and EntityCore stores register one with their data store, and a host without either registers its own.
/// </summary>
/// <remarks>
/// The store only ever sees the key protected by data protection, with the purpose
/// <c>CrestApps.Core.KeyedHashKey</c>, so a database backup alone can't undo the hashes. The key never belongs in
/// options or site settings, which are exported and copied between environments. The hasher calls the store in a scope of
/// its own, so a store can commit its own unit of work.
/// </remarks>
public interface IKeyedHashKeyStore
{
    /// <summary>
    /// Returns the protected key. When two instances made a key at the same moment and both were saved, it always returns
    /// the same one, so that every instance hashes with the same key.
    /// </summary>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The protected key, or <see langword="null"/> when none was saved yet.</returns>
    Task<string> GetProtectedKeyAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves a newly made protected key and commits it.
    /// </summary>
    /// <param name="protectedKey">The protected key.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>A task that completes when the key is saved.</returns>
    Task SaveProtectedKeyAsync(string protectedKey, CancellationToken cancellationToken = default);
}
