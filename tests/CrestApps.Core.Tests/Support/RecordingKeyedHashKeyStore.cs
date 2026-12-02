using CrestApps.Core.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.Tests.Support;

/// <summary>
/// Keeps the keyed hash key in memory and records every key saved, so a test sees how often a key was made. Like the real
/// stores, it always returns the first key saved.
/// </summary>
internal sealed class RecordingKeyedHashKeyStore : IKeyedHashKeyStore
{
    private readonly List<string> _savedKeys = [];

    /// <summary>
    /// Gets every protected key saved, in order.
    /// </summary>
    public IReadOnlyList<string> SavedKeys
    {
        get
        {
            lock (_savedKeys)
            {
                return [.. _savedKeys];
            }
        }
    }

    /// <summary>
    /// Gets or sets a key another instance saves between this instance's first read and its save.
    /// </summary>
    public string KeySavedByAnotherInstance { get; set; }

    public Task<string> GetProtectedKeyAsync(CancellationToken cancellationToken = default)
    {
        lock (_savedKeys)
        {
            return Task.FromResult(_savedKeys.Count > 0 ? _savedKeys[0] : null);
        }
    }

    public Task SaveProtectedKeyAsync(string protectedKey, CancellationToken cancellationToken = default)
    {
        lock (_savedKeys)
        {
            if (KeySavedByAnotherInstance is not null)
            {
                _savedKeys.Add(KeySavedByAnotherInstance);
                KeySavedByAnotherInstance = null;
            }

            _savedKeys.Add(protectedKey);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Creates a <see cref="KeyedHasher"/> that keeps its key in this store.
    /// </summary>
    /// <param name="dataProtectionProvider">The data protection provider that protects the key.</param>
    /// <returns>The hasher.</returns>
    public KeyedHasher CreateHasher(IDataProtectionProvider dataProtectionProvider)
    {
        var services = new ServiceCollection()
            .AddSingleton<IKeyedHashKeyStore>(this)
            .BuildServiceProvider();

        return new KeyedHasher(services.GetRequiredService<IServiceScopeFactory>(), dataProtectionProvider);
    }

    /// <summary>
    /// Protects a key the way <see cref="KeyedHasher"/> does.
    /// </summary>
    /// <param name="dataProtectionProvider">The data protection provider that protects the key.</param>
    /// <param name="key">The key.</param>
    /// <returns>The protected key.</returns>
    public static string Protect(IDataProtectionProvider dataProtectionProvider, byte[] key)
        => dataProtectionProvider.CreateProtector(KeyedHasher.KeyProtectionPurpose).Protect(Convert.ToBase64String(key));
}
