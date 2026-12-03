using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.Security;

/// <summary>
/// The <see cref="IKeyedHasher"/>: an HMAC-SHA256 of the purpose and the value with a random 256-bit key made once, kept
/// in the <see cref="IKeyedHashKeyStore"/> protected by data protection, and held in memory once loaded.
/// </summary>
/// <remarks>
/// When the data protection keys that protected the stored key are lost, the key can never be decrypted again. The hashes
/// serve rate limiting and abuse controls, which don't need them to outlive the key, so the key is then replaced with a new
/// one and an error is logged: the hashes stop matching once, as they did on upgrade, and the hashing keeps working.
/// </remarks>
public sealed class KeyedHasher : IKeyedHasher
{
    /// <summary>
    /// The data protection purpose that protects the key in the <see cref="IKeyedHashKeyStore"/>. A store that brings an
    /// existing key protected another way unprotects it and protects it again with this purpose.
    /// </summary>
    public const string KeyProtectionPurpose = "CrestApps.Core.KeyedHashKey";

    private const int KeySizeInBytes = 32;

    private static readonly TimeSpan _failedLoadRetryDelay = TimeSpan.FromSeconds(30);

    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly IDataProtector _keyProtector;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<KeyedHasher> _logger;
    private readonly SemaphoreSlim _keyLock = new(1, 1);
    private volatile byte[]? _key;
    private volatile FailedLoad? _failedLoad;

    /// <summary>
    /// Initializes a new instance of the <see cref="KeyedHasher"/> class.
    /// </summary>
    /// <param name="serviceScopeFactory">The scope factory, so the key store is read and written in a scope of its own.</param>
    /// <param name="dataProtectionProvider">The data protection provider that protects the key.</param>
    /// <param name="timeProvider">The time provider, which spaces out attempts after a failed load.</param>
    /// <param name="logger">The logger, which reports a key that had to be replaced.</param>
    public KeyedHasher(
        IServiceScopeFactory serviceScopeFactory,
        IDataProtectionProvider dataProtectionProvider,
        TimeProvider timeProvider,
        ILogger<KeyedHasher> logger)
    {
        _serviceScopeFactory = serviceScopeFactory;
        _keyProtector = dataProtectionProvider.CreateProtector(KeyProtectionPurpose);
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <summary>
    /// Returns the keyed hash of a value for a purpose; the same value gives another hash for another purpose.
    /// </summary>
    /// <param name="purpose">What the hash is for; it can't contain a line break.</param>
    /// <param name="value">The value, already normalized by the caller.</param>
    /// <returns>The hash in upper-case hexadecimal, or <see langword="null"/> for an empty value.</returns>
    public string? Hash(string purpose, string? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(purpose);

        // The line break separates the purpose from the value, so a purpose that held one could make the input of another
        // purpose and value.
        if (purpose.Contains('\n'))
        {
            throw new ArgumentException("A purpose can't contain a line break.", nameof(purpose));
        }

        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        var key = _key ?? LoadKeyForHash();

        return Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(purpose + "\n" + value)));
    }

    /// <summary>
    /// Loads the key, makes it when the store has none yet, and replaces it when it can't be decrypted, even right after a
    /// failed load.
    /// </summary>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>A task that completes when the key is loaded.</returns>
    public async Task EnsureKeyAsync(CancellationToken cancellationToken = default)
    {
        await LoadKeyAsync(cancellationToken);
    }

    // A hosted service loads the key when the application starts, so this runs only when that failed, or in a host that
    // runs none and never called EnsureKeyAsync. Callers such as a rate limiter's partition can't await, so it waits here;
    // Task.Run keeps the store's awaits off a caller's synchronization context, where they would deadlock. A load that just
    // failed isn't tried again on every request: each attempt would hold a request thread while it waits for the store.
    private byte[] LoadKeyForHash()
    {
        var failedLoad = _failedLoad;

        if (failedLoad is not null && _timeProvider.GetUtcNow() < failedLoad.RetryAfter)
        {
            throw new InvalidOperationException($"The key of the keyed hashes is not available: {failedLoad.Exception.Message}", failedLoad.Exception);
        }

        return Task.Run(() => LoadKeyAsync(CancellationToken.None)).GetAwaiter().GetResult();
    }

    private async Task<byte[]> LoadKeyAsync(CancellationToken cancellationToken)
    {
        if (_key is not null)
        {
            return _key;
        }

        await _keyLock.WaitAsync(cancellationToken);

        try
        {
            if (_key is not null)
            {
                return _key;
            }

            var protectedKey = await ReadProtectedKeyAsync(cancellationToken) ?? await AddProtectedKeyAsync(cancellationToken);

            _key = TryUnprotect(protectedKey) ?? await ReplaceUnreadableKeyAsync(protectedKey, cancellationToken);
            _failedLoad = null;

            return _key;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _failedLoad = new FailedLoad(exception, _timeProvider.GetUtcNow() + _failedLoadRetryDelay);

            throw;
        }
        finally
        {
            _keyLock.Release();
        }
    }

    private async Task<string?> ReadProtectedKeyAsync(CancellationToken cancellationToken)
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();

        var protectedKey = await scope.ServiceProvider.GetRequiredService<IKeyedHashKeyStore>().GetProtectedKeyAsync(cancellationToken);

        return string.IsNullOrEmpty(protectedKey)
            ? null
            : protectedKey;
    }

    private async Task<string> AddProtectedKeyAsync(CancellationToken cancellationToken)
    {
        var newProtectedKey = MakeProtectedKey();

        try
        {
            await using var scope = _serviceScopeFactory.CreateAsyncScope();

            return await scope.ServiceProvider.GetRequiredService<IKeyedHashKeyStore>().AddProtectedKeyAsync(newProtectedKey, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Another instance saved its key at the same moment, and the database refused this one: the key it kept is the
            // one every instance uses. Reading in a new scope leaves the failed unit of work behind.
            return await ReadProtectedKeyAsync(cancellationToken)
                ?? throw new InvalidOperationException("The key of the keyed hashes could not be saved.", exception);
        }
    }

    // The data protection keys that protected the stored key are gone, so it can never be decrypted again: waiting for them
    // would leave remote addresses unhashed, and the chat unusable in the default mode, until somebody deletes the key by
    // hand.
    private async Task<byte[]> ReplaceUnreadableKeyAsync(string unreadableProtectedKey, CancellationToken cancellationToken)
    {
        string? keptKey;

        try
        {
            await using var scope = _serviceScopeFactory.CreateAsyncScope();

            keptKey = await scope.ServiceProvider.GetRequiredService<IKeyedHashKeyStore>().ReplaceProtectedKeyAsync(unreadableProtectedKey, MakeProtectedKey(), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Another instance replaced the key at the same moment, and the database refused this replacement: the key it
            // kept is the one every instance uses.
            keptKey = await ReadProtectedKeyAsync(cancellationToken)
                ?? throw new InvalidOperationException("The key of the keyed hashes can't be decrypted, and it could not be replaced.", exception);
        }

        // The store keeps no key any more, so this is a first start again.
        keptKey ??= await AddProtectedKeyAsync(cancellationToken);

        var key = TryUnprotect(keptKey)
            ?? throw new InvalidOperationException(
                "The key of the keyed hashes can't be decrypted, and neither can the key that replaced it, because the data protection keys that protected them are not available. Persist the data protection keys, and share them between instances.");

        _logger.LogError(
            "The key of the keyed hashes can't be decrypted, because the data protection keys that protected it are not available, so it was replaced with a new key: hashes made before no longer match. If this happens after every restart, or on every instance in turn, persist the data protection keys and share them between instances.");

        return key;
    }

    private string MakeProtectedKey()
    {
        return _keyProtector.Protect(Convert.ToBase64String(RandomNumberGenerator.GetBytes(KeySizeInBytes)));
    }

    private byte[]? TryUnprotect(string protectedKey)
    {
        try
        {
            return Convert.FromBase64String(_keyProtector.Unprotect(protectedKey));
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private sealed record FailedLoad(Exception Exception, DateTimeOffset RetryAfter);
}
