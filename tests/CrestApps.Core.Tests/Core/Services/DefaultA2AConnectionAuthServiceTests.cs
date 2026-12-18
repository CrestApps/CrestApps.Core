using CrestApps.Core.AI.A2A;
using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.A2A.Services;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Services;
using CrestApps.Core.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CrestApps.Core.Tests.Core.Services;

public sealed class DefaultA2AConnectionAuthServiceTests
{
    [Fact]
    public async Task ConfigureHttpClientAsync_AsksTheHostForTheConnectionsApiKey()
    {
        var credentialReader = new RecordingCredentialReader(_ => "key-from-host");
        var service = new DefaultA2AConnectionAuthService(
            new DefaultConnectionAuthHeaderBuilder(credentialReader, Mock.Of<IOAuth2TokenService>(), NullLogger<DefaultConnectionAuthHeaderBuilder>.Instance));
        var connection = new A2AConnection { ItemId = "connection-1" };
        var metadata = CreateMetadata();

        using var httpClient = new HttpClient();
        await service.ConfigureHttpClientAsync(httpClient, connection, metadata, TestContext.Current.CancellationToken);

        Assert.Equal("key-from-host", Assert.Single(httpClient.DefaultRequestHeaders.GetValues("X-Api-Key")));

        var context = Assert.Single(credentialReader.Contexts);
        Assert.Same(connection, context.Owner);
        Assert.Equal(nameof(A2AConnectionMetadata.ApiKey), context.Name);
        Assert.Equal(A2AConstants.DataProtectionPurpose, context.DataProtectionPurpose);
    }

    [Fact]
    public async Task AServiceThatOnlyKnowsTheMetadata_IsStillUsed()
    {
        IA2AConnectionAuthService service = new MetadataOnlyAuthService();
        var connection = new A2AConnection { ItemId = "connection-1" };

        using var httpClient = new HttpClient();
        await service.ConfigureHttpClientAsync(httpClient, connection, CreateMetadata(), TestContext.Current.CancellationToken);
        var headers = await service.BuildHeadersAsync(connection, CreateMetadata(), TestContext.Current.CancellationToken);

        Assert.Equal("custom", Assert.Single(httpClient.DefaultRequestHeaders.GetValues("X-Custom")));
        Assert.Equal("custom", headers["X-Custom"]);
    }

    private static A2AConnectionMetadata CreateMetadata()
        => new() { AuthenticationType = ClientAuthenticationType.ApiKey, ApiKeyHeaderName = "X-Api-Key" };

    private sealed class MetadataOnlyAuthService : IA2AConnectionAuthService
    {
        public Task<Dictionary<string, string>> BuildHeadersAsync(A2AConnectionMetadata metadata, CancellationToken cancellationToken = default)
            => Task.FromResult(new Dictionary<string, string> { ["X-Custom"] = "custom" });

        public async Task ConfigureHttpClientAsync(HttpClient httpClient, A2AConnectionMetadata metadata, CancellationToken cancellationToken = default)
        {
            foreach (var header in await BuildHeadersAsync(metadata, cancellationToken))
            {
                httpClient.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
            }
        }
    }
}
