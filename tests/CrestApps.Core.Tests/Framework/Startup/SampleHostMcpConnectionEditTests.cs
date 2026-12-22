using System.Reflection;
using System.Text.Json;
using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Handlers;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Models;
using CrestApps.Core.Mvc.Web.Areas.Mcp.Controllers;
using CrestApps.Core.Mvc.Web.Areas.Mcp.ViewModels;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using BlazorEditPage = CrestApps.Core.Blazor.Web.Components.Pages.Mcp.McpConnections.Edit;
using BlazorMcpConnectionViewModel = CrestApps.Core.Blazor.Web.ViewModels.McpConnectionViewModel;

namespace CrestApps.Core.Tests.Framework.Startup;

/// <summary>
/// The MCP connection editors of the sample hosts: a stored credential and the accepted tools stay with the server they
/// were entered or accepted for. Each test saves the same form through the MVC controller and the Blazor page.
/// </summary>
public sealed class SampleHostMcpConnectionEditTests
{
    private const string Mvc = "Mvc";
    private const string Blazor = "Blazor";

    /// <summary>
    /// Verifies that moving a connection to another server without entering its credential again is refused, and that
    /// nothing of the stored connection changes.
    /// </summary>
    [Theory]
    [InlineData(Mvc, "https://other.test/mcp")]
    [InlineData(Mvc, "http://example.test/mcp")]
    [InlineData(Mvc, "https://example.test:8443/mcp")]
    [InlineData(Blazor, "https://other.test/mcp")]
    [InlineData(Blazor, "http://example.test/mcp")]
    [InlineData(Blazor, "https://example.test:8443/mcp")]
    public async Task MovingToAnotherServer_AsksForTheCredentialAgain(string host, string endpoint)
    {
        var connection = CreateApiKeyConnection();
        var form = CreateApiKeyForm();
        form.Endpoint = endpoint;

        var (errors, saved) = await SaveAsync(host, connection, form);

        Assert.Equal(["API key is required."], errors);
        Assert.False(saved);
        var metadata = connection.GetOrCreate<SseMcpConnectionMetadata>();
        Assert.Equal(new Uri("https://example.test/mcp"), metadata.Endpoint);
        Assert.Equal("stored", metadata.ApiKey);
        Assert.True(connection.Has<McpConnectionToolPins>());
    }

    /// <summary>
    /// Verifies that a connection moved with a new credential stores that one and loses the accepted tools.
    /// </summary>
    [Theory]
    [InlineData(Mvc)]
    [InlineData(Blazor)]
    public async Task MovingToAnotherServer_WithANewCredential_RemovesTheAcceptedTools(string host)
    {
        var connection = CreateApiKeyConnection();
        var form = CreateApiKeyForm();
        form.Endpoint = "https://other.test/mcp";
        form.ApiKey = "new";

        var (errors, saved) = await SaveAsync(host, connection, form);

        Assert.Empty(errors);
        Assert.True(saved);
        var metadata = connection.GetOrCreate<SseMcpConnectionMetadata>();
        Assert.Equal(new Uri("https://other.test/mcp"), metadata.Endpoint);
        Assert.False(string.IsNullOrEmpty(metadata.ApiKey));
        Assert.NotEqual("stored", metadata.ApiKey);
        Assert.False(connection.Has<McpConnectionToolPins>());
    }

    /// <summary>
    /// Verifies that a certificate password, which the form does not require, is not kept for another server either.
    /// </summary>
    [Theory]
    [InlineData(Mvc)]
    [InlineData(Blazor)]
    public async Task MovingToAnotherServer_DropsTheStoredCertificatePassword(string host)
    {
        var connection = CreateConnection(new SseMcpConnectionMetadata
        {
            Endpoint = new Uri("https://example.test/mcp"),
            AuthenticationType = ClientAuthenticationType.OAuth2Mtls,
            OAuth2TokenEndpoint = "https://login.example.test/token",
            OAuth2ClientId = "client",
            OAuth2ClientCertificate = "stored",
            OAuth2ClientCertificatePassword = "stored",
        });
        var form = CreateForm(McpConstants.TransportTypes.Sse);
        form.Endpoint = "https://other.test/mcp";
        form.AuthenticationType = ClientAuthenticationType.OAuth2Mtls;
        form.OAuth2TokenEndpoint = "https://login.example.test/token";
        form.OAuth2ClientId = "client";
        form.OAuth2ClientCertificate = "new";

        var (errors, saved) = await SaveAsync(host, connection, form);

        Assert.Empty(errors);
        Assert.True(saved);
        Assert.Null(connection.GetOrCreate<SseMcpConnectionMetadata>().OAuth2ClientCertificatePassword);
    }

    /// <summary>
    /// Verifies that a client secret is asked for again when only the token endpoint it is sent to moves.
    /// </summary>
    [Theory]
    [InlineData(Mvc, "https://login.example.test/v2/token", true)]
    [InlineData(Mvc, "https://login.other.test/token", false)]
    [InlineData(Blazor, "https://login.example.test/v2/token", true)]
    [InlineData(Blazor, "https://login.other.test/token", false)]
    public async Task MovingTheTokenEndpoint_AsksForTheClientSecretAgain(string host, string tokenEndpoint, bool saves)
    {
        var connection = CreateConnection(new SseMcpConnectionMetadata
        {
            Endpoint = new Uri("https://example.test/mcp"),
            AuthenticationType = ClientAuthenticationType.OAuth2ClientCredentials,
            OAuth2TokenEndpoint = "https://login.example.test/token",
            OAuth2ClientId = "client",
            OAuth2ClientSecret = "stored",
        });
        var form = CreateForm(McpConstants.TransportTypes.Sse);
        form.Endpoint = "https://example.test/mcp";
        form.AuthenticationType = ClientAuthenticationType.OAuth2ClientCredentials;
        form.OAuth2TokenEndpoint = tokenEndpoint;
        form.OAuth2ClientId = "client";
        form.HasOAuth2ClientSecret = true;

        var (errors, saved) = await SaveAsync(host, connection, form);

        string[] expectedErrors = saves ? [] : ["Client secret is required."];
        Assert.Equal(expectedErrors, errors);
        Assert.Equal(saves, saved);
        Assert.Equal("stored", connection.GetOrCreate<SseMcpConnectionMetadata>().OAuth2ClientSecret);
    }

    /// <summary>
    /// Verifies that a connection that stays on its server keeps the credential left blank and the accepted tools. The
    /// MVC form does not post whether a credential is stored, so the editor looks it up.
    /// </summary>
    [Theory]
    [InlineData(Mvc)]
    [InlineData(Blazor)]
    public async Task StayingOnTheServer_KeepsTheCredentialAndTheAcceptedTools(string host)
    {
        var connection = CreateApiKeyConnection();
        var form = CreateApiKeyForm();
        form.DisplayText = "Renamed";
        form.Endpoint = "https://example.test/v2/mcp";
        form.HasApiKey = false;

        var (errors, saved) = await SaveAsync(host, connection, form);

        Assert.Empty(errors);
        Assert.True(saved);
        Assert.Equal("Renamed", connection.DisplayText);
        var metadata = connection.GetOrCreate<SseMcpConnectionMetadata>();
        Assert.Equal(new Uri("https://example.test/v2/mcp"), metadata.Endpoint);
        Assert.Equal(ClientAuthenticationType.ApiKey, metadata.AuthenticationType);
        Assert.Equal("X-Api-Key", metadata.ApiKeyHeaderName);
        Assert.Equal("stored", metadata.ApiKey);
        Assert.True(connection.Has<McpConnectionToolPins>());
    }

    /// <summary>
    /// Verifies that the accepted tools of a local connection are kept only while it starts the same program.
    /// </summary>
    [Theory]
    [InlineData(Mvc, "server", "[\"-y\"]", true)]
    [InlineData(Mvc, "other", "[\"-y\"]", false)]
    [InlineData(Mvc, "server", "[\"-y\",\"--more\"]", false)]
    [InlineData(Mvc, "server", "", false)]
    [InlineData(Blazor, "server", "[\"-y\"]", true)]
    [InlineData(Blazor, "other", "[\"-y\"]", false)]
    [InlineData(Blazor, "server", "[\"-y\",\"--more\"]", false)]
    [InlineData(Blazor, "server", "", false)]
    public async Task ALocalConnection_KeepsTheAcceptedTools_OnlyForTheSameProgram(string host, string command, string arguments, bool keepsPins)
    {
        var connection = new McpConnection { ItemId = "c1", DisplayText = "Server", Source = McpConstants.TransportTypes.StdIo };
        connection.Put(new StdioMcpConnectionMetadata
        {
            Command = "server",
            Arguments = ["-y"],
            WorkingDirectory = "/srv/app",
            EnvironmentVariables = new Dictionary<string, string> { ["REGION"] = "west" },
        });
        connection.Put(CreatePins());
        var form = CreateForm(McpConstants.TransportTypes.StdIo);
        form.Command = command;
        form.Arguments = arguments;
        form.WorkingDirectory = "/srv/app";
        form.EnvironmentVariables = "{\"REGION\":\"west\"}";

        var (errors, saved) = await SaveAsync(host, connection, form);

        Assert.Empty(errors);
        Assert.True(saved);
        var metadata = connection.GetOrCreate<StdioMcpConnectionMetadata>();
        Assert.Equal(command, metadata.Command);
        string[] expectedArguments = arguments.Length == 0 ? [] : JsonSerializer.Deserialize<string[]>(arguments);
        Assert.Equal(expectedArguments, metadata.Arguments);
        Assert.Equal("west", metadata.EnvironmentVariables["REGION"]);
        Assert.Equal(keepsPins, connection.Has<McpConnectionToolPins>());
    }

    private static McpConnection CreateApiKeyConnection()
    {
        return CreateConnection(new SseMcpConnectionMetadata
        {
            Endpoint = new Uri("https://example.test/mcp"),
            AuthenticationType = ClientAuthenticationType.ApiKey,
            ApiKeyHeaderName = "X-Api-Key",
            ApiKey = "stored",
        });
    }

    private static McpConnection CreateConnection(SseMcpConnectionMetadata metadata)
    {
        var connection = new McpConnection { ItemId = "c1", DisplayText = "Server", Source = McpConstants.TransportTypes.Sse };
        connection.Put(metadata);
        connection.Put(CreatePins());

        return connection;
    }

    private static McpConnectionToolPins CreatePins()
    {
        return new McpConnectionToolPins { Tools = new Dictionary<string, string> { ["search"] = "hash" } };
    }

    private static McpConnectionViewModel CreateApiKeyForm()
    {
        var form = CreateForm(McpConstants.TransportTypes.Sse);
        form.Endpoint = "https://example.test/mcp";
        form.AuthenticationType = ClientAuthenticationType.ApiKey;
        form.ApiKeyHeaderName = "X-Api-Key";
        form.HasApiKey = true;

        return form;
    }

    private static McpConnectionViewModel CreateForm(string source)
    {
        return new McpConnectionViewModel { ItemId = "c1", DisplayText = "Server", Source = source };
    }

    private static async Task<(string[] Errors, bool Saved)> SaveAsync(string host, McpConnection connection, McpConnectionViewModel form)
    {
        var dataProtectionProvider = new EphemeralDataProtectionProvider();
        var catalog = new Mock<ISourceCatalog<McpConnection>>();
        catalog.Setup(store => store.FindByIdAsync(connection.ItemId, It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<McpConnection>(connection));

        // The manager and the handler are the ones the hosts run, so the test covers what is stored.
        var manager = new SourceCatalogManager<McpConnection>(
            catalog.Object,
            [new SseMcpConnectionSettingsHandler(new HttpContextAccessor(), TimeProvider.System, dataProtectionProvider, new DataProtectionCredentialReader(dataProtectionProvider))],
            NullLogger<SourceCatalogManager<McpConnection>>.Instance);

        var errors = host == Mvc
            ? await SaveWithMvcAsync(manager, dataProtectionProvider, form)
            : await SaveWithBlazorAsync(manager, dataProtectionProvider, form);

        var saved = catalog.Invocations.Any(invocation => invocation.Method.Name == nameof(ICatalog<McpConnection>.UpdateAsync));

        return (errors, saved);
    }

    private static async Task<string[]> SaveWithMvcAsync(ISourceCatalogManager<McpConnection> manager, IDataProtectionProvider dataProtectionProvider, McpConnectionViewModel form)
    {
        using var controller = new McpConnectionController(
            manager,
            dataProtectionProvider,
            TimeProvider.System,
            Mock.Of<IMcpServerMetadataCacheProvider>(),
            Mock.Of<IMcpToolPinService>());

        await controller.Edit(form);

        return controller.ModelState.Values.SelectMany(entry => entry.Errors).Select(error => error.ErrorMessage).ToArray();
    }

    // The page's save method needs no rendering, so the page is created with its services and the form it would hold.
    private static async Task<string[]> SaveWithBlazorAsync(ISourceCatalogManager<McpConnection> manager, IDataProtectionProvider dataProtectionProvider, McpConnectionViewModel form)
    {
        const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        await using var services = new ServiceCollection()
            .AddSingleton(manager)
            .AddSingleton(dataProtectionProvider)
            .AddSingleton(TimeProvider.System)
            .AddSingleton(Mock.Of<IStoreCommitter>())
            .AddSingleton<NavigationManager>(new TestNavigationManager())
            .BuildServiceProvider();
        var page = new BlazorEditPage();

        foreach (var property in typeof(BlazorEditPage).GetProperties(Members).Where(property => property.IsDefined(typeof(InjectAttribute))))
        {
            property.SetValue(page, services.GetRequiredService(property.PropertyType));
        }

        // Both hosts' view models have the same fields.
        typeof(BlazorEditPage).GetField("_model", Members).SetValue(page, JsonSerializer.Deserialize<BlazorMcpConnectionViewModel>(JsonSerializer.Serialize(form)));

        await (Task)typeof(BlazorEditPage).GetMethod("HandleSubmitAsync", Members).Invoke(page, null);

        return [.. (List<string>)typeof(BlazorEditPage).GetField("_errors", Members).GetValue(page)];
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager()
        {
            Initialize("https://localhost/", "https://localhost/mcp/connections/edit/c1");
        }

        protected override void NavigateToCore(string uri, NavigationOptions options)
        {
        }
    }
}
