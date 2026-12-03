using CrestApps.Core.Security;
using CrestApps.Core.Tests.Support;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.Tests.Core.Security;

public sealed class KeyedHasherTests
{
    private const string Purpose = "CrestApps.Tests.Purpose";

    [Fact]
    public void Hash_IsAnHmacSha256OfThePurposeAndTheValueInUpperCaseHex()
    {
        // The expected value was computed outside this code, with .NET's HMACSHA256 over "purpose\nvalue" and the key
        // 0x00..0x1F. It is the format other hosts' existing hashes use, so they keep matching once they share the hasher.
        var dataProtectionProvider = new EphemeralDataProtectionProvider();
        var keyStore = new RecordingKeyedHashKeyStore();

        keyStore.Seed(RecordingKeyedHashKeyStore.Protect(dataProtectionProvider, [.. Enumerable.Range(0, 32).Select(index => (byte)index)]));

        var hash = keyStore.CreateHasher(dataProtectionProvider).Hash(Purpose, "203.0.113.5");

        Assert.Equal("C5F41CCF8694230859410CF84085B73355E4038545DC7E29B15645DFC78B3615", hash);
    }

    [Fact]
    public void Hash_OfOnePurpose_NeverMatchesTheHashOfAnother()
    {
        var hasher = new RecordingKeyedHashKeyStore().CreateHasher(new EphemeralDataProtectionProvider());

        Assert.NotEqual(hasher.Hash("first", "203.0.113.5"), hasher.Hash("second", "203.0.113.5"));
        Assert.Equal(hasher.Hash("first", "203.0.113.5"), hasher.Hash("first", "203.0.113.5"));
    }

    [Fact]
    public void Hash_RefusesAPurposeWithALineBreak()
    {
        // The line break separates the purpose from the value: ("a\nb", "c") and ("a", "b\nc") would hash the same.
        var keyStore = new RecordingKeyedHashKeyStore();

        Assert.Throws<ArgumentException>(() => keyStore.CreateHasher(new EphemeralDataProtectionProvider()).Hash("a\nb", "c"));
        Assert.Empty(keyStore.AddedKeys);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Hash_OfAnEmptyValue_IsNull(string value)
    {
        var keyStore = new RecordingKeyedHashKeyStore();

        Assert.Null(keyStore.CreateHasher(new EphemeralDataProtectionProvider()).Hash(Purpose, value));
        Assert.Empty(keyStore.AddedKeys);
    }

    [Fact]
    public async Task EnsureKeyAsync_MakesARandomKeyOnceAndKeepsItOnlyProtected()
    {
        var dataProtectionProvider = new EphemeralDataProtectionProvider();
        var keyStore = new RecordingKeyedHashKeyStore();
        var hasher = keyStore.CreateHasher(dataProtectionProvider);

        await hasher.EnsureKeyAsync(TestContext.Current.CancellationToken);
        await hasher.EnsureKeyAsync(TestContext.Current.CancellationToken);
        hasher.Hash(Purpose, "203.0.113.5");

        var protectedKey = Assert.Single(keyStore.AddedKeys);
        var key = Convert.FromBase64String(dataProtectionProvider.CreateProtector(KeyedHasher.KeyProtectionPurpose).Unprotect(protectedKey));

        Assert.Equal(32, key.Length);
        Assert.DoesNotContain(Convert.ToBase64String(key), protectedKey, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHasherOfALaterUnitOfWork_FindsTheSameKey()
    {
        var dataProtectionProvider = new EphemeralDataProtectionProvider();
        var keyStore = new RecordingKeyedHashKeyStore();

        var first = keyStore.CreateHasher(dataProtectionProvider).Hash(Purpose, "203.0.113.5");

        var later = keyStore.CreateHasher(dataProtectionProvider);
        await later.EnsureKeyAsync(TestContext.Current.CancellationToken);

        Assert.Equal(first, later.Hash(Purpose, "203.0.113.5"));
        Assert.Single(keyStore.AddedKeys);
    }

    [Fact]
    public void Hash_WithAnotherKey_GivesAnotherHash()
    {
        // No fixed salt: two installations hash the same address differently, so a hash can't be undone by anybody who
        // knows the code.
        var one = new RecordingKeyedHashKeyStore().CreateHasher(new EphemeralDataProtectionProvider());
        var other = new RecordingKeyedHashKeyStore().CreateHasher(new EphemeralDataProtectionProvider());

        Assert.NotEqual(one.Hash(Purpose, "203.0.113.5"), other.Hash(Purpose, "203.0.113.5"));
    }

    [Fact]
    public async Task EnsureKeyAsync_WhenAnotherInstanceSavedAKeyAtTheSameMoment_UsesTheKeyTheStoreKept()
    {
        var dataProtectionProvider = new EphemeralDataProtectionProvider();
        var otherInstanceKey = new byte[32];
        otherInstanceKey.AsSpan().Fill(7);

        var keyStore = new RecordingKeyedHashKeyStore
        {
            KeySavedByAnotherInstance = RecordingKeyedHashKeyStore.Protect(dataProtectionProvider, otherInstanceKey),
        };
        var hasher = keyStore.CreateHasher(dataProtectionProvider);

        await hasher.EnsureKeyAsync(TestContext.Current.CancellationToken);

        var otherInstanceStore = new RecordingKeyedHashKeyStore();
        otherInstanceStore.Seed(RecordingKeyedHashKeyStore.Protect(dataProtectionProvider, otherInstanceKey));

        Assert.Equal(otherInstanceStore.CreateHasher(dataProtectionProvider).Hash(Purpose, "203.0.113.5"), hasher.Hash(Purpose, "203.0.113.5"));
    }

    [Fact]
    public async Task EnsureKeyAsync_WhenTheDataProtectionKeyRingWasLost_ReplacesTheKeyInTheStore()
    {
        var dataProtectionProvider = new EphemeralDataProtectionProvider();
        var keyStore = new RecordingKeyedHashKeyStore();
        keyStore.Seed(RecordingKeyedHashKeyStore.Protect(new EphemeralDataProtectionProvider(), new byte[32]));

        var hasher = keyStore.CreateHasher(dataProtectionProvider);

        await hasher.EnsureKeyAsync(TestContext.Current.CancellationToken);

        var hash = hasher.Hash(Purpose, "203.0.113.5");

        Assert.Single(keyStore.ReplacementKeys);
        Assert.Empty(keyStore.AddedKeys);

        // The new key is the one the store keeps, so a restarted instance hashes the same way.
        Assert.Equal(hash, keyStore.CreateHasher(dataProtectionProvider).Hash(Purpose, "203.0.113.5"));
    }

    [Fact]
    public async Task EnsureKeyAsync_WhenAnotherInstanceReplacedTheUnreadableKeyFirst_UsesTheKeyItKept()
    {
        var dataProtectionProvider = new EphemeralDataProtectionProvider();
        var otherInstanceKey = new byte[32];
        otherInstanceKey.AsSpan().Fill(7);

        var keyStore = new RecordingKeyedHashKeyStore
        {
            KeyReplacedByAnotherInstance = RecordingKeyedHashKeyStore.Protect(dataProtectionProvider, otherInstanceKey),
        };
        keyStore.Seed(RecordingKeyedHashKeyStore.Protect(new EphemeralDataProtectionProvider(), new byte[32]));

        var hasher = keyStore.CreateHasher(dataProtectionProvider);

        await hasher.EnsureKeyAsync(TestContext.Current.CancellationToken);

        var otherInstanceStore = new RecordingKeyedHashKeyStore();
        otherInstanceStore.Seed(RecordingKeyedHashKeyStore.Protect(dataProtectionProvider, otherInstanceKey));

        Assert.Equal(otherInstanceStore.CreateHasher(dataProtectionProvider).Hash(Purpose, "203.0.113.5"), hasher.Hash(Purpose, "203.0.113.5"));
    }

    [Fact]
    public async Task EnsureKeyAsync_WhenTheKeyThatReplacedItCanNotBeDecryptedEither_ExplainsIt()
    {
        // Another instance, whose data protection keys aren't shared with this one, replaced the key at the same moment.
        var keyStore = new RecordingKeyedHashKeyStore
        {
            KeyReplacedByAnotherInstance = RecordingKeyedHashKeyStore.Protect(new EphemeralDataProtectionProvider(), new byte[32]),
        };
        keyStore.Seed(RecordingKeyedHashKeyStore.Protect(new EphemeralDataProtectionProvider(), new byte[32]));

        var hasher = keyStore.CreateHasher(new EphemeralDataProtectionProvider());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => hasher.EnsureKeyAsync(TestContext.Current.CancellationToken));

        Assert.Contains("data protection", exception.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => hasher.Hash(Purpose, "203.0.113.5"));
    }

    [Fact]
    public async Task Hash_AfterAFailedLoad_WaitsBeforeTryingTheStoreAgain()
    {
        var timeProvider = new ManualTimeProvider();
        var keyStore = new RecordingKeyedHashKeyStore { ReadFailure = new TimeoutException("The database is down.") };
        var hasher = keyStore.CreateHasher(new EphemeralDataProtectionProvider(), timeProvider);

        Assert.Throws<TimeoutException>(() => hasher.Hash(Purpose, "203.0.113.5"));
        Assert.Throws<InvalidOperationException>(() => hasher.Hash(Purpose, "203.0.113.5"));
        Assert.Equal(1, keyStore.Reads);

        // An explicit load, as a host does when it activates, doesn't wait.
        await Assert.ThrowsAsync<TimeoutException>(() => hasher.EnsureKeyAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, keyStore.Reads);

        keyStore.ReadFailure = null;
        timeProvider.Advance(TimeSpan.FromMinutes(1));

        Assert.NotNull(hasher.Hash(Purpose, "203.0.113.5"));
    }

    [Fact]
    public async Task Hash_CalledFromManyThreadsBeforeTheKeyIsLoaded_MakesOneKey()
    {
        var keyStore = new RecordingKeyedHashKeyStore();
        var hasher = keyStore.CreateHasher(new EphemeralDataProtectionProvider());

        var hashes = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => hasher.Hash(Purpose, "203.0.113.5"), TestContext.Current.CancellationToken)));

        Assert.Single(keyStore.AddedKeys);
        Assert.Single(hashes.Distinct());
    }

    [Fact]
    public void Hash_OnASynchronizationContextThatIsBlocked_DoesNotDeadlock()
    {
        // A Blazor Server circuit blocks its synchronization context while a component waits. Loading the key on it would
        // deadlock if the store's awaits came back to that context.
        var hasher = new RecordingKeyedHashKeyStore { YieldOnRead = true }.CreateHasher(new EphemeralDataProtectionProvider());
        string hash = null;

        var caller = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new SingleThreadBlockedContext());
            hash = hasher.Hash(Purpose, "203.0.113.5");
        });

        caller.Start();

        Assert.True(caller.Join(TimeSpan.FromSeconds(10)), "Loading the key deadlocked on the caller's synchronization context.");
        Assert.NotNull(hash);
    }

    [Fact]
    public async Task StartupLoad_WhenTheKeyCanNotBeDecrypted_ReplacesItAndLogsAnErrorThatSaysWhy()
    {
        var keyStore = new RecordingKeyedHashKeyStore();
        keyStore.Seed(RecordingKeyedHashKeyStore.Protect(new EphemeralDataProtectionProvider(), new byte[32]));

        var loggerProvider = new CapturingLoggerProvider();
        await using var services = new ServiceCollection()
            .AddLogging(logging => logging.AddProvider(loggerProvider))
            .AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
            .AddCoreKeyedHasher()
            .AddSingleton<IKeyedHashKeyStore>(keyStore)
            .BuildServiceProvider();

        foreach (var hostedService in services.GetServices<IHostedService>().Where(service => service.GetType().Name == "KeyedHashKeyInitializer"))
        {
            await hostedService.StartAsync(TestContext.Current.CancellationToken);
        }

        var entry = Assert.Single(loggerProvider.Entries);

        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Contains("data protection", entry.Message, StringComparison.Ordinal);
        Assert.Contains("replaced", entry.Message, StringComparison.Ordinal);
        Assert.Single(keyStore.ReplacementKeys);
        Assert.NotNull(services.GetRequiredService<IKeyedHasher>().Hash(Purpose, "203.0.113.5"));
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }

    // Runs nothing that is posted to it, as a context whose only thread is blocked waiting.
    private sealed class SingleThreadBlockedContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object state)
        {
        }

        public override void Send(SendOrPostCallback d, object state)
        {
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, this);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(string categoryName, CapturingLoggerProvider provider) : ILogger
        {
            public IDisposable BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                if (categoryName.StartsWith("CrestApps.Core.Security", StringComparison.Ordinal))
                {
                    lock (provider.Entries)
                    {
                        provider.Entries.Add((logLevel, formatter(state, exception)));
                    }
                }
            }
        }
    }
}
