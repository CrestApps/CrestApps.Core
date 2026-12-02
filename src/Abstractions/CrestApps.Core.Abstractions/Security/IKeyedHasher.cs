namespace CrestApps.Core.Security;

/// <summary>
/// Makes keyed hashes of personal values: an HMAC-SHA256 with a random 256-bit key made once and kept, protected, in an
/// <see cref="IKeyedHashKeyStore"/>. A value can then be matched later without being kept, and nobody without the key can
/// turn a hash back into the value by trying every possible one, which a fixed salt can't prevent for a value as small as
/// an IPv4 address.
/// </summary>
/// <remarks>
/// The hash is <c>HMACSHA256(key, UTF8(purpose + "\n" + value))</c> in upper-case hexadecimal. The key is loaded once and
/// kept in memory: a hosted service loads it when the application starts, so a hash is made without waiting for the store,
/// even on a synchronous path such as a rate limiter's partition. A host that runs no hosted services calls
/// <see cref="EnsureKeyAsync"/> itself; otherwise its first hash waits for the store once.
/// </remarks>
public interface IKeyedHasher
{
    /// <summary>
    /// Returns the keyed hash of a value for a purpose; the same value gives another hash for another purpose.
    /// </summary>
    /// <param name="purpose">What the hash is for, such as <c>CrestApps.Core.AI.VisitorIdentity.RemoteAddress</c>.</param>
    /// <param name="value">The value, already normalized by the caller.</param>
    /// <returns>The hash in upper-case hexadecimal, or <see langword="null"/> for an empty value.</returns>
    string Hash(string purpose, string value);

    /// <summary>
    /// Loads the key, and makes it when the store has none yet.
    /// </summary>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>A task that completes when the key is loaded.</returns>
    Task EnsureKeyAsync(CancellationToken cancellationToken = default);
}
