using System.Security.Cryptography;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.Security;

/// <summary>
/// Loads the key of the <see cref="IKeyedHasher"/> when the application starts, before it takes requests, so a hash is
/// never the first to wait for the key store.
/// </summary>
internal sealed class KeyedHashKeyInitializer : IHostedService
{
    private readonly IKeyedHasher _keyedHasher;
    private readonly ILogger<KeyedHashKeyInitializer> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="KeyedHashKeyInitializer"/> class.
    /// </summary>
    /// <param name="keyedHasher">The keyed hasher.</param>
    /// <param name="logger">The logger.</param>
    public KeyedHashKeyInitializer(
        IKeyedHasher keyedHasher,
        ILogger<KeyedHashKeyInitializer> logger)
    {
        _keyedHasher = keyedHasher;
        _logger = logger;
    }

    /// <summary>
    /// Loads the key.
    /// </summary>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>A task that completes when the key is loaded, or could not be.</returns>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _keyedHasher.EnsureKeyAsync(cancellationToken);
        }
        catch (InvalidOperationException ex) when (ex.InnerException is CryptographicException)
        {
            // Trying again won't help until the data protection keys are back, so this is an error, not a passing failure.
            _logger.LogError(ex, "The key of the keyed hashes can't be decrypted, so remote addresses can't be hashed until the data protection keys that protected it are available again.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A store that isn't reachable yet must not stop the application from starting: a later hash loads the key.
            _logger.LogWarning(ex, "The key of the keyed hashes could not be loaded at startup; a later hash will load it.");
        }
    }

    /// <summary>
    /// Does nothing.
    /// </summary>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>A completed task.</returns>
    public Task StopAsync(CancellationToken cancellationToken)
        => Task.CompletedTask;
}
