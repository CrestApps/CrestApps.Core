using Microsoft.Extensions.Logging;

namespace CrestApps.Core.Security;

/// <summary>
/// The <see cref="IKeyedHashKeyStore"/> of a host that registered none: the key lives as long as the process, so a host
/// without a data store still starts, but its hashes stop matching after a restart.
/// </summary>
internal sealed class InMemoryKeyedHashKeyStore : IKeyedHashKeyStore
{
    private readonly ILogger<InMemoryKeyedHashKeyStore> _logger;
    private readonly Lock _lock = new();
    private string? _protectedKey;

    /// <summary>
    /// Initializes a new instance of the <see cref="InMemoryKeyedHashKeyStore"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    public InMemoryKeyedHashKeyStore(ILogger<InMemoryKeyedHashKeyStore> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Returns the protected key.
    /// </summary>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The protected key, or <see langword="null"/> when none was saved yet.</returns>
    public Task<string?> GetProtectedKeyAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult(_protectedKey);
        }
    }

    /// <summary>
    /// Keeps a newly made protected key in memory, unless one is already kept.
    /// </summary>
    /// <param name="protectedKey">The protected key.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The protected key the store keeps.</returns>
    public Task<string> AddProtectedKeyAsync(string protectedKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(protectedKey);

        lock (_lock)
        {
            if (_protectedKey is not null)
            {
                return Task.FromResult(_protectedKey);
            }

            _protectedKey = protectedKey;
        }

        _logger.LogWarning(
            "No {KeyStore} is registered, so the key of the keyed hashes is kept in memory only, and hashes made before a restart stop matching after it. Register the YesSql or EntityCore data store, or a key store of your own.",
            nameof(IKeyedHashKeyStore));

        return Task.FromResult(protectedKey);
    }

    /// <summary>
    /// Replaces a kept key that can't be decrypted any more with a newly made one, only while it is still the key kept.
    /// </summary>
    /// <param name="unreadableProtectedKey">The kept protected key that can't be decrypted.</param>
    /// <param name="protectedKey">The newly made protected key.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>The protected key the store keeps, or <see langword="null"/> when it keeps none.</returns>
    public Task<string?> ReplaceProtectedKeyAsync(string unreadableProtectedKey, string protectedKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(unreadableProtectedKey);
        ArgumentException.ThrowIfNullOrEmpty(protectedKey);

        lock (_lock)
        {
            if (_protectedKey == unreadableProtectedKey)
            {
                _protectedKey = protectedKey;
            }

            return Task.FromResult(_protectedKey);
        }
    }
}
