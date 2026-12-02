using CrestApps.Core.Security;
using CrestApps.Core.Tests.Support;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace CrestApps.Core.Tests.Core.Security;

public sealed class RemoteAddressProtectorTests
{
    private const string Purpose = "CrestApps.Tests.RemoteAddress";

    private const string ApplicationName = "CrestApps.Tests";

    private readonly EphemeralDataProtectionProvider _dataProtectionProvider = new();
    private readonly KeyedHasher _keyedHasher;
    private readonly RemoteAddressProtector _protector;

    public RemoteAddressProtectorTests()
    {
        _keyedHasher = new RecordingKeyedHashKeyStore().CreateHasher(_dataProtectionProvider);
        _protector = new RemoteAddressProtector(_keyedHasher, _dataProtectionProvider, new TestHostEnvironment());
    }

    [Fact]
    public void Store_WhenDisabled_KeepsNothing()
    {
        Assert.Null(_protector.Store(Purpose, "203.0.113.5", RemoteAddressStorageMode.Disabled));
    }

    [Fact]
    public void Store_AsPlainText_KeepsTheAddress()
    {
        var stored = _protector.Store(Purpose, " 203.0.113.5 ", RemoteAddressStorageMode.PlainText);

        Assert.Equal(RemoteAddressStorageMode.PlainText, stored.Mode);
        Assert.Equal("203.0.113.5", stored.Value);
    }

    [Fact]
    public void Store_Hashed_KeepsTheKeyedHashOfTheAddressForThePurpose()
    {
        var stored = _protector.Store(Purpose, "203.0.113.5", RemoteAddressStorageMode.Hashed);

        Assert.Equal(RemoteAddressStorageMode.Hashed, stored.Mode);
        Assert.Equal(_keyedHasher.Hash(Purpose, "203.0.113.5"), stored.Value);
        Assert.Null(_protector.Reveal(Purpose, stored));
    }

    [Fact]
    public void Store_Encrypted_KeepsACipherOnlyThePurposeReveals()
    {
        var stored = _protector.Store(Purpose, "203.0.113.5", RemoteAddressStorageMode.Encrypted);

        Assert.Equal(RemoteAddressStorageMode.Encrypted, stored.Mode);
        Assert.DoesNotContain("203.0.113.5", stored.Value, StringComparison.Ordinal);
        Assert.Equal("203.0.113.5", _protector.Reveal(Purpose, stored));
        Assert.Null(_protector.Reveal("another purpose", stored));
    }

    [Fact]
    public void Reveal_ReadsACipherMadeWithTheApplicationNameAndThePurpose()
    {
        // The AI chat encrypted its visitor addresses with these purposes before the protector existed; they stay readable.
        var cipher = _dataProtectionProvider.CreateProtector(ApplicationName, Purpose).Protect("198.51.100.7");

        var address = _protector.Reveal(Purpose, new StoredRemoteAddress { Mode = RemoteAddressStorageMode.Encrypted, Value = cipher });

        Assert.Equal("198.51.100.7", address);
    }

    [Theory]
    [InlineData(RemoteAddressStorageMode.PlainText)]
    [InlineData(RemoteAddressStorageMode.Hashed)]
    [InlineData(RemoteAddressStorageMode.Encrypted)]
    public void Store_KeepsAnIPv4AddressMappedToIPv6AsIPv4(RemoteAddressStorageMode mode)
    {
        var mapped = _protector.Store(Purpose, "::ffff:203.0.113.5", mode);

        Assert.True(_protector.Matches(Purpose, mapped, "203.0.113.5"));

        if (mode != RemoteAddressStorageMode.Encrypted)
        {
            Assert.Equal(_protector.Store(Purpose, "203.0.113.5", mode).Value, mapped.Value);
        }
    }

    [Theory]
    [InlineData("10.1")]
    [InlineData("010.0.0.1")]
    [InlineData("0x7f.0.0.1")]
    [InlineData("unknown")]
    public void Store_KeepsAValueThatIsNotAStandardIPv4AddressAsItCame(string value)
    {
        // IPAddress reads "10.1" as 10.0.0.1 and a leading zero as octal: such a value is not rewritten into an address
        // the client never used.
        Assert.Equal(value, _protector.Store(Purpose, value, RemoteAddressStorageMode.PlainText).Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Store_OfNoAddress_KeepsNothing(string address)
    {
        Assert.Null(_protector.Store(Purpose, address, RemoteAddressStorageMode.PlainText));
    }

    [Theory]
    [InlineData(RemoteAddressStorageMode.PlainText)]
    [InlineData(RemoteAddressStorageMode.Hashed)]
    [InlineData(RemoteAddressStorageMode.Encrypted)]
    public void Matches_TheSameAddressOnly(RemoteAddressStorageMode mode)
    {
        var stored = _protector.Store(Purpose, "2001:db8::1", mode);

        Assert.True(_protector.Matches(Purpose, stored, "2001:DB8:0::1"));
        Assert.False(_protector.Matches(Purpose, stored, "2001:db8::2"));
        Assert.False(_protector.Matches(Purpose, stored, null));
        Assert.False(_protector.Matches(Purpose, null, "2001:db8::1"));
    }

    [Theory]
    [InlineData(RemoteAddressStorageMode.Hashed)]
    [InlineData(RemoteAddressStorageMode.Encrypted)]
    public void Matches_NeverAcrossPurposes(RemoteAddressStorageMode mode)
    {
        var stored = _protector.Store(Purpose, "203.0.113.5", mode);

        Assert.False(_protector.Matches("another purpose", stored, "203.0.113.5"));
    }

    [Theory]
    [InlineData(RemoteAddressStorageMode.PlainText, RemoteAddressStorageMode.Encrypted)]
    [InlineData(RemoteAddressStorageMode.Encrypted, RemoteAddressStorageMode.PlainText)]
    [InlineData(RemoteAddressStorageMode.PlainText, RemoteAddressStorageMode.Hashed)]
    [InlineData(RemoteAddressStorageMode.Encrypted, RemoteAddressStorageMode.Hashed)]
    public void Convert_KeepsAReadableAddressTheNewWay(RemoteAddressStorageMode from, RemoteAddressStorageMode to)
    {
        var converted = _protector.Convert(Purpose, _protector.Store(Purpose, "203.0.113.5", from), to);

        Assert.Equal(to, converted.Mode);
        Assert.True(_protector.Matches(Purpose, converted, "203.0.113.5"));
    }

    [Theory]
    [InlineData(RemoteAddressStorageMode.PlainText)]
    [InlineData(RemoteAddressStorageMode.Encrypted)]
    public void Convert_LeavesAHashAHash(RemoteAddressStorageMode to)
    {
        var hashed = _protector.Store(Purpose, "203.0.113.5", RemoteAddressStorageMode.Hashed);

        Assert.Same(hashed, _protector.Convert(Purpose, hashed, to));
    }

    [Theory]
    [InlineData(RemoteAddressStorageMode.PlainText)]
    [InlineData(RemoteAddressStorageMode.Hashed)]
    [InlineData(RemoteAddressStorageMode.Encrypted)]
    public void Convert_ToDisabled_KeepsNothing(RemoteAddressStorageMode from)
    {
        Assert.Null(_protector.Convert(Purpose, _protector.Store(Purpose, "203.0.113.5", from), RemoteAddressStorageMode.Disabled));
    }

    [Fact]
    public void Convert_OfACipherThatCanNoLongerBeDecrypted_KeepsNothing()
    {
        var lostKeyRing = new EphemeralDataProtectionProvider();
        var cipher = lostKeyRing.CreateProtector(ApplicationName, Purpose).Protect("203.0.113.5");
        var stored = new StoredRemoteAddress { Mode = RemoteAddressStorageMode.Encrypted, Value = cipher };

        Assert.Null(_protector.Reveal(Purpose, stored));
        Assert.Null(_protector.Convert(Purpose, stored, RemoteAddressStorageMode.PlainText));
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;

        public string ApplicationName { get; set; } = RemoteAddressProtectorTests.ApplicationName;

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
