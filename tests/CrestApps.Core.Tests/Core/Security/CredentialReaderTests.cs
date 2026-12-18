using System.Security.Cryptography;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using CrestApps.Core.Tests.Support;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CrestApps.Core.Tests.Core.Security;

public sealed class CredentialReaderTests
{
    private const string Purpose = "TestPurpose";

    /// <summary>
    /// Gets what a host's reader can throw. A store that times out throws a <see cref="TaskCanceledException"/> although
    /// nobody cancelled.
    /// </summary>
    public static TheoryData<Exception> HostFailures => new()
    {
        new CryptographicException("The secret is missing."),
        new HttpRequestException("The secret store is down."),
        new TaskCanceledException("The secret store timed out."),
    };

    [Fact]
    public async Task DefaultReader_ReadsAValueStoredWithTheSamePurpose()
    {
        var dataProtectionProvider = new EphemeralDataProtectionProvider();
        var reader = new DataProtectionCredentialReader(dataProtectionProvider);
        var storedValue = dataProtectionProvider.CreateProtector(Purpose).Protect("secret");

        Assert.Equal("secret", await reader.ReadAsync(CreateContext(storedValue), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task DefaultReader_FindsNothingWhenNoValueIsStored(string storedValue)
    {
        var reader = new DataProtectionCredentialReader(new EphemeralDataProtectionProvider());

        Assert.Null(await reader.ReadAsync(CreateContext(storedValue), TestContext.Current.CancellationToken));
        Assert.False(await reader.HasCredentialAsync(CreateContext(storedValue), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DefaultReader_ThrowsWhenAValueCannotBeDecrypted_AndTheFallbackReturnsItAsStored()
    {
        var reader = new DataProtectionCredentialReader(new EphemeralDataProtectionProvider());
        var context = CreateContext("stored-in-clear");

        await Assert.ThrowsAnyAsync<CryptographicException>(async () => await reader.ReadAsync(context, TestContext.Current.CancellationToken));

        Assert.Equal("stored-in-clear", await reader.ReadOrStoredValueAsync(context, NullLogger.Instance, "Failed.", [], TestContext.Current.CancellationToken));
        Assert.True(await reader.HasCredentialAsync(context, TestContext.Current.CancellationToken));
    }

    [Theory]
    [MemberData(nameof(HostFailures))]
    public async Task AFailedHostRead_NeverReturnsTheStoredValue(Exception failure)
    {
        var reader = new RecordingCredentialReader(_ => throw failure);

        Assert.Null(await reader.ReadOrStoredValueAsync(CreateContext("stored-ciphertext"), NullLogger.Instance, "Failed.", [], TestContext.Current.CancellationToken));
    }

    [Theory]
    [MemberData(nameof(HostFailures))]
    public async Task HasCredential_CountsOneTheHostKnowsButCannotRead(Exception failure)
    {
        var reader = new RecordingCredentialReader(_ => throw failure);

        Assert.True(await reader.HasCredentialAsync(CreateContext(null), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ACancelledRead_StaysCancelled()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var reader = new RecordingCredentialReader(_ => throw new OperationCanceledException(cancellation.Token));

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await reader.ReadOrStoredValueAsync(CreateContext("stored"), NullLogger.Instance, "Failed.", [], cancellation.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await reader.HasCredentialAsync(CreateContext(null), cancellation.Token));
    }

    [Fact]
    public void AIServices_RegisterTheDefaultReader()
    {
        using var services = new ServiceCollection().AddLogging().AddCoreAIServices().BuildServiceProvider();
        using var scope = services.CreateScope();

        Assert.IsType<DataProtectionCredentialReader>(scope.ServiceProvider.GetRequiredService<ICredentialReader>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AIServices_UseTheHostsReaderWhicheverIsRegisteredFirst(bool hostFirst)
    {
        var hostReader = new RecordingCredentialReader(_ => "from-host");
        var collection = new ServiceCollection().AddLogging();

        if (hostFirst)
        {
            collection.AddSingleton<ICredentialReader>(hostReader).AddCoreAIServices();
        }
        else
        {
            collection.AddCoreAIServices().AddSingleton<ICredentialReader>(hostReader);
        }

        using var services = collection.BuildServiceProvider();

        Assert.Same(hostReader, services.GetRequiredService<ICredentialReader>());
    }

    private static CredentialContext CreateContext(string storedValue)
        => new(new AIToolInstance(), "ApiKey", storedValue, Purpose);
}
