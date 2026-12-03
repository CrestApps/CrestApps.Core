namespace CrestApps.Core.Security;

/// <summary>
/// Keeps the key of the <see cref="IKeyedHasher"/>. The host supplies it, since only the host knows its database: the
/// YesSql and EntityCore stores register one with their data store, and a host without either registers its own with
/// <c>services.Replace(...)</c>.
/// </summary>
/// <remarks>
/// The store only ever sees the key protected by data protection, with the purpose
/// <c>CrestApps.Core.KeyedHashKey</c>, so a database backup alone can't undo the hashes. The key never belongs in
/// options or site settings, which are exported and copied between environments.
/// </remarks>
public interface IKeyedHashKeyStore
{
    /// <summary>
    /// Returns the protected key.
    /// </summary>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The protected key, or <see langword="null"/> when none was saved yet.</returns>
    Task<string> GetProtectedKeyAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves a newly made protected key, unless a key is already saved, as one atomic step: when two instances add a key
    /// at the same moment, the store keeps exactly one of them, so that every instance hashes with the same key.
    /// </summary>
    /// <remarks>
    /// The store returns the key it keeps, or throws when it refused this one because another key was saved first (a
    /// unique key, a deadlock or a serialization failure, depending on the database); the hasher then reads the key the
    /// store kept.
    /// </remarks>
    /// <param name="protectedKey">The protected key.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The protected key the store keeps.</returns>
    Task<string> AddProtectedKeyAsync(string protectedKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces a saved key that can't be decrypted any more with a newly made one, as one atomic step: the key is replaced
    /// only while the store still keeps the one that can't be decrypted, so when two instances replace it at the same
    /// moment, the store keeps exactly one of their keys.
    /// </summary>
    /// <remarks>
    /// When the store keeps another key, because another instance replaced it first, the store returns that key, or throws
    /// when the database refused this replacement (a deadlock or a serialization failure); the hasher then reads the key the
    /// store kept.
    /// </remarks>
    /// <param name="unreadableProtectedKey">The saved protected key that can't be decrypted.</param>
    /// <param name="protectedKey">The newly made protected key.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The protected key the store keeps, or <see langword="null"/> when it keeps none any more.</returns>
    Task<string> ReplaceProtectedKeyAsync(string unreadableProtectedKey, string protectedKey, CancellationToken cancellationToken = default);
}
