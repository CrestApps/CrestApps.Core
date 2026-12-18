using System.Security.Cryptography;
using System.Text.Json;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Services;
using CrestApps.Core.Infrastructure;
using CrestApps.Core.Security;
using CrestApps.Core.Tests.Support;
using Microsoft.AspNetCore.DataProtection;

namespace CrestApps.Core.Tests.Core.Services;

public sealed class AIDeploymentConnectionEntryFactoryTests
{
    private const string ConnectionProtectorName = "AIProviderConnection";

    private readonly EphemeralDataProtectionProvider _dataProtectionProvider = new();

    [Fact]
    public async Task CreateAsync_WithTheDefaultReader_MatchesTheSynchronousFactory()
    {
        var deployment = CreateStoredDeployment(new Dictionary<string, object>
        {
            ["Endpoint"] = "https://speech.example.com",
            ["ApiKey"] = Protect("key"),
            ["Fallback"] = new Dictionary<string, object> { ["apiKey"] = Protect("nested-key") },
            ["Regions"] = new[] { new Dictionary<string, object> { ["ApiKey"] = Protect("region-key") } },
        });

#pragma warning disable CS0618 // The obsolete factory is what the new one is compared with.
        var expected = AIDeploymentConnectionEntryFactory.Create(deployment, _dataProtectionProvider);
#pragma warning restore CS0618
        var actual = await AIDeploymentConnectionEntryFactory.CreateAsync(deployment, CreateDefaultReader(), TestContext.Current.CancellationToken);

        Assert.Equal("key", actual.GetApiKey());
        Assert.Contains("nested-key", JsonSerializer.Serialize(actual));
        Assert.Contains("region-key", JsonSerializer.Serialize(actual));
        Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));
    }

    [Fact]
    public async Task CreateAsync_WithTheDefaultReader_ThrowsWhenAKeyCannotBeDecrypted()
    {
        var deployment = CreateStoredDeployment(new Dictionary<string, object> { ["ApiKey"] = "stored-in-clear" });

#pragma warning disable CS0618 // The obsolete factory is what the new one is compared with.
        Assert.ThrowsAny<CryptographicException>(() => AIDeploymentConnectionEntryFactory.Create(deployment, _dataProtectionProvider));
#pragma warning restore CS0618
        await Assert.ThrowsAnyAsync<CryptographicException>(async () =>
            await AIDeploymentConnectionEntryFactory.CreateAsync(deployment, CreateDefaultReader(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CreateAsync_WithTheDefaultReader_AddsNoKeyWhenNoneIsStored()
    {
        var deployment = CreateStoredDeployment(new Dictionary<string, object> { ["AuthenticationType"] = "ManagedIdentity" });

        var entry = await AIDeploymentConnectionEntryFactory.CreateAsync(deployment, CreateDefaultReader(), TestContext.Current.CancellationToken);

        Assert.False(entry.ContainsKey("ApiKey"));
    }

    [Fact]
    public async Task CreateAsync_AsksTheHostForAKeyThatIsNotStored_AndNeverReadsItsReferenceAsOne()
    {
        var deployment = CreateStoredDeployment(new Dictionary<string, object>
        {
            [RecordingCredentialReader.ReferencePropertyName] = new Dictionary<string, object>
            {
                ["Names"] = new Dictionary<string, object> { ["ApiKey"] = "speech-secret" },
            },
        });
        var reader = new RecordingCredentialReader(_ => "key-from-host");

        var entry = await AIDeploymentConnectionEntryFactory.CreateAsync(deployment, reader, TestContext.Current.CancellationToken);

        Assert.Equal("key-from-host", entry.GetApiKey());

        var context = Assert.Single(reader.Contexts);
        Assert.Same(deployment, context.Owner);
        Assert.Equal("ApiKey", context.Name);
        Assert.Null(context.StoredValue);
        Assert.Equal(ConnectionProtectorName, context.DataProtectionPurpose);
    }

    [Theory]
    [InlineData("ManagedIdentity", false)]
    [InlineData("Default", false)]
    [InlineData("ApiKey", true)]
    [InlineData(null, true)]
    public async Task CreateAsync_OnlyFailsOnAKeyTheDeploymentSignsInWith(string authenticationType, bool expectFailure)
    {
        var deployment = CreateStoredDeployment(authenticationType is null
            ? []
            : new Dictionary<string, object> { ["AuthenticationType"] = authenticationType });
        var reader = new RecordingCredentialReader(_ => throw new CryptographicException("The secret was deleted."));

        if (expectFailure)
        {
            await Assert.ThrowsAsync<CryptographicException>(async () =>
                await AIDeploymentConnectionEntryFactory.CreateAsync(deployment, reader, TestContext.Current.CancellationToken));

            return;
        }

        var entry = await AIDeploymentConnectionEntryFactory.CreateAsync(deployment, reader, TestContext.Current.CancellationToken);

        Assert.False(entry.ContainsKey("ApiKey"));
    }

    [Fact]
    public async Task CreateAsync_UsesTheHostsKeyWhateverTheAuthenticationTypeIs()
    {
        // Some providers, such as ElevenLabs, always sign in with the key and ignore the type.
        var deployment = CreateStoredDeployment(new Dictionary<string, object> { ["AuthenticationType"] = "Default" });

        var entry = await AIDeploymentConnectionEntryFactory.CreateAsync(deployment, new RecordingCredentialReader(_ => "key-from-host"), TestContext.Current.CancellationToken);

        Assert.Equal("key-from-host", entry.GetApiKey());
    }

    [Fact]
    public async Task CreateAsync_GivesANestedKeyItsPath_SoItIsNotTakenForTheDeploymentsOwn()
    {
        var deployment = CreateStoredDeployment(new Dictionary<string, object>
        {
            ["Fallback"] = new Dictionary<string, object> { ["ApiKey"] = "nested" },
            ["Regions"] = new[] { new Dictionary<string, object> { ["ApiKey"] = "region" } },
        });
        var reader = new RecordingCredentialReader(context => context.StoredValue);

        await AIDeploymentConnectionEntryFactory.CreateAsync(deployment, reader, TestContext.Current.CancellationToken);

        Assert.Equal(
            [("ApiKey", null), ("Fallback:ApiKey", "nested"), ("Regions:0:ApiKey", "region")],
            reader.Contexts.Select(context => (context.Name, context.StoredValue)).OrderBy(credential => credential.Name, StringComparer.Ordinal));
    }

    private DataProtectionCredentialReader CreateDefaultReader()
        => new(_dataProtectionProvider);

    private string Protect(string value)
        => _dataProtectionProvider.CreateProtector(ConnectionProtectorName).Protect(value);

    // A deployment is read from its store, so its properties are JSON.
    private static AIDeployment CreateStoredDeployment(Dictionary<string, object> properties)
    {
        var deployment = new AIDeployment { Name = "speech", ClientName = "AzureSpeech" };

        foreach (var (name, value) in properties)
        {
            deployment.Put(name, JsonSerializer.SerializeToNode(value));
        }

        return deployment;
    }
}
