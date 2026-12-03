using CrestApps.Core.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CrestApps.Core.Tests.Support;

/// <summary>
/// Keeps the keyed hash key in memory and records what the hasher asked of it, so a test sees how often a key was made or
/// read. Like the real stores, it keeps only the first key added, and replaces only the key it keeps.
/// </summary>
internal sealed class RecordingKeyedHashKeyStore : IKeyedHashKeyStore
{
    private readonly Lock _lock = new();
    private readonly List<string> _addedKeys = [];
    private readonly List<string> _replacementKeys = [];
    private string _protectedKey;
    private int _reads;

    /// <summary>
    /// Gets every protected key the hasher tried to add, in order.
    /// </summary>
    public IReadOnlyList<string> AddedKeys
    {
        get
        {
            lock (_lock)
            {
                return [.. _addedKeys];
            }
        }
    }

    /// <summary>
    /// Gets every protected key the hasher tried to replace an unreadable key with, in order.
    /// </summary>
    public IReadOnlyList<string> ReplacementKeys
    {
        get
        {
            lock (_lock)
            {
                return [.. _replacementKeys];
            }
        }
    }

    /// <summary>
    /// Gets how many times the key was read.
    /// </summary>
    public int Reads => Volatile.Read(ref _reads);

    /// <summary>
    /// Gets or sets a key another instance saves between this instance's first read and its add. The add then fails, as a
    /// database refuses the second of two keys saved at the same moment.
    /// </summary>
    public string KeySavedByAnotherInstance { get; set; }

    /// <summary>
    /// Gets or sets a key another instance saves in place of the unreadable key between this instance's read and its
    /// replacement. The replacement then fails, as a database refuses the second of two replacements saved at once.
    /// </summary>
    public string KeyReplacedByAnotherInstance { get; set; }

    /// <summary>
    /// Gets or sets an exception every read throws, as a store that can't be reached does.
    /// </summary>
    public Exception ReadFailure { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a read completes asynchronously, as a real database does.
    /// </summary>
    public bool YieldOnRead { get; set; }

    /// <summary>
    /// Keeps a key, as if it had been saved earlier.
    /// </summary>
    /// <param name="protectedKey">The protected key.</param>
    public void Seed(string protectedKey)
    {
        lock (_lock)
        {
            _protectedKey = protectedKey;
        }
    }

    public async Task<string> GetProtectedKeyAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _reads);

        if (YieldOnRead)
        {
            await Task.Yield();
        }

        if (ReadFailure is not null)
        {
            throw ReadFailure;
        }

        lock (_lock)
        {
            return _protectedKey;
        }
    }

    public Task<string> AddProtectedKeyAsync(string protectedKey, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            _addedKeys.Add(protectedKey);

            if (KeySavedByAnotherInstance is not null)
            {
                _protectedKey = KeySavedByAnotherInstance;
                KeySavedByAnotherInstance = null;

                throw new InvalidOperationException("Another instance saved its key first.");
            }

            _protectedKey ??= protectedKey;

            return Task.FromResult(_protectedKey);
        }
    }

    public Task<string> ReplaceProtectedKeyAsync(string unreadableProtectedKey, string protectedKey, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            _replacementKeys.Add(protectedKey);

            if (KeyReplacedByAnotherInstance is not null)
            {
                _protectedKey = KeyReplacedByAnotherInstance;
                KeyReplacedByAnotherInstance = null;

                throw new InvalidOperationException("Another instance replaced the key first.");
            }

            if (_protectedKey == unreadableProtectedKey)
            {
                _protectedKey = protectedKey;
            }

            return Task.FromResult(_protectedKey);
        }
    }

    /// <summary>
    /// Creates a <see cref="KeyedHasher"/> that keeps its key in this store.
    /// </summary>
    /// <param name="dataProtectionProvider">The data protection provider that protects the key.</param>
    /// <param name="timeProvider">The time provider, or the system clock.</param>
    /// <param name="logger">The logger, or none.</param>
    /// <returns>The hasher.</returns>
    public KeyedHasher CreateHasher(IDataProtectionProvider dataProtectionProvider, TimeProvider timeProvider = null, ILogger<KeyedHasher> logger = null)
    {
        var services = new ServiceCollection()
            .AddSingleton<IKeyedHashKeyStore>(this)
            .BuildServiceProvider();

        return new KeyedHasher(
            services.GetRequiredService<IServiceScopeFactory>(),
            dataProtectionProvider,
            timeProvider ?? TimeProvider.System,
            logger ?? NullLogger<KeyedHasher>.Instance);
    }

    /// <summary>
    /// Protects a key the way <see cref="KeyedHasher"/> does.
    /// </summary>
    /// <param name="dataProtectionProvider">The data protection provider that protects the key.</param>
    /// <param name="key">The key.</param>
    /// <returns>The protected key.</returns>
    public static string Protect(IDataProtectionProvider dataProtectionProvider, byte[] key)
    {
        return dataProtectionProvider.CreateProtector(KeyedHasher.KeyProtectionPurpose).Protect(Convert.ToBase64String(key));
    }
}
