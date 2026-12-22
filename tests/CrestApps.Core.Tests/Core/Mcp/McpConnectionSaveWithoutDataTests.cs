using System.Text.Json;
using System.Text.Json.Nodes;
using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Handlers;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Models;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CrestApps.Core.Tests.Core.Mcp;

/// <summary>
/// An update that gives none of the settings of an SSE connection, such as the save of an editor that changed the
/// connection itself, keeps all of them. The handler runs through the real catalog manager, which passes an empty object
/// when it gets no data.
/// </summary>
public sealed class McpConnectionSaveWithoutDataTests
{
    [Theory]
    [InlineData(ClientAuthenticationType.Anonymous)]
    [InlineData(ClientAuthenticationType.ApiKey)]
    [InlineData(ClientAuthenticationType.Basic)]
    [InlineData(ClientAuthenticationType.OAuth2ClientCredentials)]
    [InlineData(ClientAuthenticationType.OAuth2PrivateKeyJwt)]
    [InlineData(ClientAuthenticationType.OAuth2Mtls)]
    [InlineData(ClientAuthenticationType.CustomHeaders)]
    public async Task SavingWithoutData_KeepsEverySetting(ClientAuthenticationType authenticationType)
    {
        // Arrange
        var connection = CreateConnection(authenticationType);
        var before = Serialize(connection);

        // Act
        connection.DisplayText = "Renamed";
        await CreateManager().UpdateAsync(connection, cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("Renamed", connection.DisplayText);
        Assert.Equal(before, Serialize(connection));
        Assert.True(connection.Has<McpConnectionToolPins>());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Properties\":{}}")]
    [InlineData("{\"Properties\":{\"SseMcpConnectionMetadata\":{}}}")]
    public async Task DataWithOnlyATitle_KeepsEverySetting(string json)
    {
        // Arrange
        var connection = CreateConnection(ClientAuthenticationType.OAuth2ClientCredentials);
        var before = Serialize(connection);
        var data = JsonNode.Parse(json).AsObject();
        data[nameof(McpConnection.DisplayText)] = "Renamed";

        // Act
        await CreateManager().UpdateAsync(connection, data, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal("Renamed", connection.DisplayText);
        Assert.Equal(before, Serialize(connection));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DataThatMovesTheConnection_StillDropsTheStoredCredential(bool isNested)
    {
        // Arrange
        var connection = CreateConnection(ClientAuthenticationType.Basic);
        var settings = new JsonObject { [nameof(SseMcpConnectionMetadata.Endpoint)] = "https://other.example.net/mcp" };
        var data = isNested ? new JsonObject { ["Properties"] = new JsonObject { [nameof(SseMcpConnectionMetadata)] = settings } } : settings;

        // Act
        await CreateManager().UpdateAsync(connection, data, TestContext.Current.CancellationToken);

        // Assert
        var metadata = connection.GetOrCreate<SseMcpConnectionMetadata>();
        Assert.Equal("https://other.example.net/mcp", metadata.Endpoint.ToString());
        Assert.Null(metadata.BasicPassword);
        Assert.False(connection.Has<McpConnectionToolPins>());
    }

    private static McpConnection CreateConnection(ClientAuthenticationType authenticationType)
    {
        var connection = new McpConnection { ItemId = "connection-1", DisplayText = "Server", Source = McpConstants.TransportTypes.Sse };
        connection.Put(new SseMcpConnectionMetadata
        {
            Endpoint = new Uri("https://api.example.com/mcp"),
            AuthenticationType = authenticationType,
            ApiKeyHeaderName = "X-Key",
            ApiKeyPrefix = "Token",
            ApiKey = "protected-key",
            BasicUsername = "user",
            BasicPassword = "protected-password",
            OAuth2TokenEndpoint = "https://login.example.com/token",
            OAuth2ClientId = "client",
            OAuth2ClientSecret = "protected-secret",
            OAuth2Scopes = "read write",
            OAuth2PrivateKey = "protected-private-key",
            OAuth2KeyId = "key-1",
            OAuth2ClientCertificate = "protected-certificate",
            OAuth2ClientCertificatePassword = "protected-certificate-password",
            AdditionalHeaders = new Dictionary<string, string> { ["X-Tenant"] = "one", ["Authorization"] = "Bearer stored" },
        });
        connection.Put(new McpConnectionToolPins { Tools = new Dictionary<string, string> { ["search"] = "hash" } });

        return connection;
    }

    private static string Serialize(McpConnection connection)
        => JsonSerializer.Serialize(connection.GetOrCreate<SseMcpConnectionMetadata>());

    private static SourceCatalogManager<McpConnection> CreateManager()
    {
        var dataProtectionProvider = new EphemeralDataProtectionProvider();

        return new SourceCatalogManager<McpConnection>(
            Mock.Of<ISourceCatalog<McpConnection>>(),
            [new SseMcpConnectionSettingsHandler(new HttpContextAccessor(), TimeProvider.System, dataProtectionProvider, new DataProtectionCredentialReader(dataProtectionProvider))],
            NullLogger<SourceCatalogManager<McpConnection>>.Instance);
    }
}
