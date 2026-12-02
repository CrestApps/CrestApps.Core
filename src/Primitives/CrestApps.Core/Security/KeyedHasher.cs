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

    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly IDataProtector _keyProtector;
    private readonly SemaphoreSlim _keyLock = new(1, 1);
    private volatile byte[]? _key;

    /// <summary>
    /// Initializes a new instance of the <see cref="KeyedHasher"/> class.
    /// </summary>
    /// <param name="serviceScopeFactory">The scope factory, so the key store is read and written in a scope of its own.</param>
    /// <param name="dataProtectionProvider">The data protection provider that protects the key.</param>
    public KeyedHasher(
        IServiceScopeFactory serviceScopeFactory,
        IDataProtectionProvider dataProtectionProvider)
    {
        _serviceScopeFactory = serviceScopeFactory;
        _keyProtector = dataProtectionProvider.CreateProtector(KeyProtectionPurpose);
    }

    /// <summary>
    /// Returns the keyed hash of a value for a purpose; the same value gives another hash for another purpose.
    /// </summary>
    /// <param name="purpose">What the hash is for.</param>
    /// <param name="value">The value, already normalized by the caller.</param>
    /// <returns>The hash in upper-case hexadecimal, or <see langword="null"/> for an empty value.</returns>
    public string? Hash(string purpose, string? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(purpose);

        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        // A hosted service loads the key when the application starts. A host that runs none, such as an Orchard Core
        // tenant, waits for the store here once; callers such as a rate limiter's partition can't await.
        var key = _key ?? LoadKeyAsync(CancellationToken.None).GetAwaiter().GetResult();

        return Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(purpose + "\n" + value)));
    }

    /// <summary>
    /// Loads the key, and makes it when the store has none yet.
    /// </summary>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    /// <returns>A task that completes when the key is loaded.</returns>
    public async Task EnsureKeyAsync(CancellationToken cancellationToken = default)
    {
        await LoadKeyAsync(cancellationToken);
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

            await using var scope = _serviceScopeFactory.CreateAsyncScope();
            var keyStore = scope.ServiceProvider.GetRequiredService<IKeyedHashKeyStore>();
            var protectedKey = await keyStore.GetProtectedKeyAsync(cancellationToken);

            if (string.IsNullOrEmpty(protectedKey))
            {
                var newKey = RandomNumberGenerator.GetBytes(KeySizeInBytes);

                await keyStore.SaveProtectedKeyAsync(_keyProtector.Protect(Convert.ToBase64String(newKey)), cancellationToken);

                // Another instance starting at the same moment may have saved a key of its own: reading it back gives every
                // instance the one the store keeps.
                protectedKey = await keyStore.GetProtectedKeyAsync(cancellationToken);
            }

            try
            {
                return _key = Convert.FromBase64String(_keyProtector.Unprotect(protectedKey));
            }
            catch (CryptographicException exception)
            {
                // Making a new key would not help: the store keeps returning the first key saved.
                throw new InvalidOperationException(
                    "The key of the keyed hashes can't be decrypted, because the data protection key ring that protected it is not available. Persist the data protection keys, and share them between instances, so the key stays readable after a restart.",
                    exception);
            }
        }
        finally
        {
            _keyLock.Release();
        }
    }
}
