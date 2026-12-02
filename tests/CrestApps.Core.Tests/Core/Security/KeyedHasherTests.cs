using CrestApps.Core.Security;
using CrestApps.Core.Tests.Support;
using Microsoft.AspNetCore.DataProtection;

namespace CrestApps.Core.Tests.Core.Security;

public sealed class KeyedHasherTests
{
    private const string Purpose = "CrestApps.Tests.Purpose";

    [Fact]
    public async Task Hash_IsAnHmacSha256OfThePurposeAndTheValueInUpperCaseHex()
    {
        // The expected value was computed outside this code, with .NET's HMACSHA256 over "purpose\nvalue" and the key
        // 0x00..0x1F. It is the format other hosts' existing hashes use, so they keep matching once they share the hasher.
        var dataProtectionProvider = new EphemeralDataProtectionProvider();
        var keyStore = new RecordingKeyedHashKeyStore();

        await keyStore.SaveProtectedKeyAsync(RecordingKeyedHashKeyStore.Protect(dataProtectionProvider, [.. Enumerable.Range(0, 32).Select(index => (byte)index)]), TestContext.Current.CancellationToken);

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

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Hash_OfAnEmptyValue_IsNull(string value)
    {
        var keyStore = new RecordingKeyedHashKeyStore();

        Assert.Null(keyStore.CreateHasher(new EphemeralDataProtectionProvider()).Hash(Purpose, value));
        Assert.Empty(keyStore.SavedKeys);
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

        var protectedKey = Assert.Single(keyStore.SavedKeys);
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
        Assert.Single(keyStore.SavedKeys);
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
    public async Task EnsureKeyAsync_WhenAnotherInstanceSavedAKeyFirst_UsesThatOne()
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
        await otherInstanceStore.SaveProtectedKeyAsync(RecordingKeyedHashKeyStore.Protect(dataProtectionProvider, otherInstanceKey), TestContext.Current.CancellationToken);

        Assert.Equal(otherInstanceStore.CreateHasher(dataProtectionProvider).Hash(Purpose, "203.0.113.5"), hasher.Hash(Purpose, "203.0.113.5"));
    }

    [Fact]
    public async Task EnsureKeyAsync_WhenTheDataProtectionKeyRingWasLost_ExplainsItAndMakesNoNewKey()
    {
        var keyStore = new RecordingKeyedHashKeyStore();

        await keyStore.SaveProtectedKeyAsync(RecordingKeyedHashKeyStore.Protect(new EphemeralDataProtectionProvider(), new byte[32]), TestContext.Current.CancellationToken);

        var hasher = keyStore.CreateHasher(new EphemeralDataProtectionProvider());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => hasher.EnsureKeyAsync(TestContext.Current.CancellationToken));

        Assert.Contains("data protection", exception.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => hasher.Hash(Purpose, "203.0.113.5"));
        Assert.Single(keyStore.SavedKeys);
    }

    [Fact]
    public async Task Hash_CalledFromManyThreadsBeforeTheKeyIsLoaded_MakesOneKey()
    {
        var keyStore = new RecordingKeyedHashKeyStore();
        var hasher = keyStore.CreateHasher(new EphemeralDataProtectionProvider());

        var hashes = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => hasher.Hash(Purpose, "203.0.113.5"), TestContext.Current.CancellationToken)));

        Assert.Single(keyStore.SavedKeys);
        Assert.Single(hashes.Distinct());
    }
}
