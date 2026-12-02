using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.Security;

/// <summary>
/// The <see cref="IKeyedHasher"/>: an HMAC-SHA256 of the purpose and the value with a random 256-bit key made once, kept
/// in the <see cref="IKeyedHashKeyStore"/> protected by data protection, and held in memory once loaded.
/// </summary>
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
    private readonly SemaphoreSlim _keyLock = new(1, 1);
    private volatile byte[]? _key;
    private volatile FailedLoad? _failedLoad;

    /// <summary>
    /// Initializes a new instance of the <see cref="KeyedHasher"/> class.
    /// </summary>
    /// <param name="serviceScopeFactory">The scope factory, so the key store is read and written in a scope of its own.</param>
    /// <param name="dataProtectionProvider">The data protection provider that protects the key.</param>
    /// <param name="timeProvider">The time provider, which spaces out attempts after a failed load.</param>
    public KeyedHasher(
        IServiceScopeFactory serviceScopeFactory,
        IDataProtectionProvider dataProtectionProvider,
        TimeProvider timeProvider)
    {
        _serviceScopeFactory = serviceScopeFactory;
        _keyProtector = dataProtectionProvider.CreateProtector(KeyProtectionPurpose);
        _timeProvider = timeProvider;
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
    /// Loads the key, and makes it when the store has none yet, even right after a failed load.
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

            _key = Unprotect(protectedKey);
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
        var newProtectedKey = _keyProtector.Protect(Convert.ToBase64String(RandomNumberGenerator.GetBytes(KeySizeInBytes)));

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

    private byte[] Unprotect(string protectedKey)
    {
        try
        {
            return Convert.FromBase64String(_keyProtector.Unprotect(protectedKey));
        }
        catch (CryptographicException exception)
        {
            // Making a new key would not help: the store keeps the key it already has.
            throw new InvalidOperationException(
                "The key of the keyed hashes can't be decrypted, because the data protection key ring that protected it is not available. Persist the data protection keys, and share them between instances, so the key stays readable after a restart.",
                exception);
        }
    }

    private sealed record FailedLoad(Exception Exception, DateTimeOffset RetryAfter);
}
