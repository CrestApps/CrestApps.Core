using Microsoft.Extensions.Logging;

namespace CrestApps.Core.Security;

/// <summary>
/// The <see cref="IKeyedHashKeyStore"/> of a host that registered none: the key lives as long as the process, so a host
/// without a data store still starts, but its hashes stop matching after a restart.
/// </summary>
internal sealed class InMemoryKeyedHashKeyStore : IKeyedHashKeyStore
{
    private readonly ILogger<InMemoryKeyedHashKeyStore> _logger;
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
        => Task.FromResult(_protectedKey);

    /// <summary>
    /// Keeps a newly made protected key in memory.
    /// </summary>
    /// <param name="protectedKey">The protected key.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>A completed task.</returns>
    public Task SaveProtectedKeyAsync(string protectedKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(protectedKey);

        _logger.LogWarning(
            "No {KeyStore} is registered, so the key of the keyed hashes is kept in memory only, and hashes made before a restart stop matching after it. Register the YesSql or EntityCore data store, or a key store of your own.",
            nameof(IKeyedHashKeyStore));

        Interlocked.CompareExchange(ref _protectedKey, protectedKey, null);

        return Task.CompletedTask;
    }
}
