using System.Text.Json.Nodes;
using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Handlers;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.Models;
using CrestApps.Core.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;

namespace CrestApps.Core.Tests.Core.Mcp;

/// <summary>
/// The tools an administrator accepted hold for the program a local MCP connection starts: they are kept when the
/// connection is saved as it was, and removed when it starts something else.
/// </summary>
public sealed class McpConnectionProgramChangeTests
{
    /// <summary>
    /// Verifies that a change of whatever decides which program runs removes the accepted tools.
    /// </summary>
    [Theory]
    [InlineData(nameof(StdioMcpConnectionMetadata.Command), "\"other-server\"")]
    [InlineData(nameof(StdioMcpConnectionMetadata.WorkingDirectory), "\"/srv/other\"")]
    [InlineData(nameof(StdioMcpConnectionMetadata.WorkingDirectory), "\"\"")]
    [InlineData(nameof(StdioMcpConnectionMetadata.Arguments), "[\"--stdio\",\"-y\"]")]
    [InlineData(nameof(StdioMcpConnectionMetadata.Arguments), "[\"-y\",\"--stdio\",\"--more\"]")]
    [InlineData(nameof(StdioMcpConnectionMetadata.EnvironmentVariables), "{\"NODE_OPTIONS\":\"--require /tmp/other.js\",\"API_KEY\":\"\"}")]
    [InlineData(nameof(StdioMcpConnectionMetadata.EnvironmentVariables), "{\"NODE_OPTIONS\":\"\"}")]
    [InlineData(nameof(StdioMcpConnectionMetadata.EnvironmentVariables), "{\"NODE_OPTIONS\":\"\",\"API_KEY\":\"\",\"PATH\":\"/tmp\"}")]
    public async Task ChangingWhatRuns_RemovesTheAcceptedTools(string property, string value)
    {
        var connection = CreateConnection();
        var data = CreateUnchangedData();
        data[property] = JsonNode.Parse(value);

        await UpdateAsync(connection, data);

        Assert.False(connection.Has<McpConnectionToolPins>());
    }

    /// <summary>
    /// Verifies that another command does not get the stored environment variables, whether the update leaves them out
    /// or blank, while another argument of the same command keeps them.
    /// </summary>
    [Theory]
    [InlineData("other-server", true, "", "")]
    [InlineData("other-server", false, null, null)]
    [InlineData(" server ", true, "stored", "--no-warnings")]
    [InlineData(" server ", false, "stored", "--no-warnings")]
    public async Task AnotherCommand_DoesNotGetTheStoredEnvironmentVariables(string command, bool sendsBlankVariables, string apiKey, string nodeOptions)
    {
        var connection = CreateConnection();
        var data = CreateUnchangedData();
        data[nameof(StdioMcpConnectionMetadata.Command)] = command;
        data[nameof(StdioMcpConnectionMetadata.Arguments)] = new JsonArray("--other");

        if (!sendsBlankVariables)
        {
            data.Remove(nameof(StdioMcpConnectionMetadata.EnvironmentVariables));
        }

        await UpdateAsync(connection, data);

        var variables = connection.GetOrCreate<StdioMcpConnectionMetadata>().EnvironmentVariables;
        Assert.Equal(apiKey, variables.GetValueOrDefault("API_KEY"));
        Assert.Equal(nodeOptions, variables.GetValueOrDefault("NODE_OPTIONS"));
    }

    /// <summary>
    /// Verifies that saving the connection as it was, under another name, keeps the accepted tools. A blank environment
    /// variable keeps its stored value, so it is not a change.
    /// </summary>
    [Fact]
    public async Task SavingTheSameProgram_KeepsTheAcceptedTools()
    {
        var connection = CreateConnection();
        var data = CreateUnchangedData();
        data[nameof(McpConnection.DisplayText)] = "Renamed";

        await UpdateAsync(connection, data);

        Assert.Equal("Renamed", connection.DisplayText);
        Assert.True(connection.TryGet<McpConnectionToolPins>(out var pins));
        Assert.Equal(["search"], pins.Tools.Keys);
    }

    /// <summary>
    /// Verifies that the first program of a connection does not remove the tools an import accepted for it.
    /// </summary>
    [Fact]
    public async Task SettingTheFirstProgram_KeepsTheAcceptedTools()
    {
        var connection = new McpConnection { Source = McpConstants.TransportTypes.StdIo };
        connection.Put(CreatePins());

        await UpdateAsync(connection, CreateUnchangedData());

        Assert.True(connection.Has<McpConnectionToolPins>());
    }

    /// <summary>
    /// Verifies that a connection that changes to another transport, and so to another server, loses the accepted tools.
    /// </summary>
    [Fact]
    public async Task ChangingTheTransport_RemovesTheAcceptedTools()
    {
        var connection = new McpConnection { Source = McpConstants.TransportTypes.Sse };
        connection.Put(new SseMcpConnectionMetadata { Endpoint = new Uri("https://example.test/mcp") });
        connection.Put(CreatePins());
        var data = CreateUnchangedData();
        data[nameof(McpConnection.Source)] = McpConstants.TransportTypes.StdIo;

        await UpdateAsync(connection, data);

        Assert.False(connection.Has<McpConnectionToolPins>());
    }

    private static McpConnection CreateConnection()
    {
        var connection = new McpConnection { DisplayText = "Server", Source = McpConstants.TransportTypes.StdIo };
        connection.Put(new StdioMcpConnectionMetadata
        {
            Command = "server",
            Arguments = ["-y", "--stdio"],
            WorkingDirectory = "/srv/app",
            EnvironmentVariables = new Dictionary<string, string> { ["API_KEY"] = "stored", ["NODE_OPTIONS"] = "--no-warnings" },
        });
        connection.Put(CreatePins());

        return connection;
    }

    private static McpConnectionToolPins CreatePins()
    {
        return new McpConnectionToolPins { Tools = new Dictionary<string, string> { ["search"] = "hash" } };
    }

    private static JsonObject CreateUnchangedData()
    {
        return new JsonObject
        {
            [nameof(StdioMcpConnectionMetadata.Command)] = "server",
            [nameof(StdioMcpConnectionMetadata.Arguments)] = new JsonArray("-y", "--stdio"),
            [nameof(StdioMcpConnectionMetadata.WorkingDirectory)] = "/srv/app",
            [nameof(StdioMcpConnectionMetadata.EnvironmentVariables)] = new JsonObject { ["NODE_OPTIONS"] = string.Empty, ["API_KEY"] = string.Empty },
        };
    }

    private static async Task UpdateAsync(McpConnection connection, JsonObject data)
    {
        var dataProtectionProvider = new EphemeralDataProtectionProvider();
        var handler = new SseMcpConnectionSettingsHandler(
            new HttpContextAccessor(),
            TimeProvider.System,
            dataProtectionProvider,
            new DataProtectionCredentialReader(dataProtectionProvider));

        await handler.UpdatingAsync(new UpdatingContext<McpConnection>(connection, data), TestContext.Current.CancellationToken);
    }
}
