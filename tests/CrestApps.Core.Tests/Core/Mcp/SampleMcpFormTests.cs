using System.Text.Json.Nodes;
using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.Mvc.Web.Areas.Mcp.ViewModels;
using CrestApps.Core.Startup.Shared.Services;

namespace CrestApps.Core.Tests.Core.Mcp;

/// <summary>
/// What the sample hosts' MCP pages share.
/// </summary>
public sealed class SampleMcpFormTests
{
    /// <summary>
    /// Verifies that arguments typed before a remote transport was chosen are not used, so text that is not JSON doesn't
    /// break saving the connection.
    /// </summary>
    [Theory]
    [InlineData(McpConstants.TransportTypes.Sse, "not json", null)]
    [InlineData(McpConstants.TransportTypes.Sse, "[\"-y\"]", null)]
    [InlineData(McpConstants.TransportTypes.StdIo, "[\"-y\"]", "[\"-y\"]")]
    [InlineData(McpConstants.TransportTypes.StdIo, "", null)]
    public void Arguments_AreReadForALocalProcessOnly(string source, string arguments, string expected)
    {
        var data = McpConnectionForm.CreateData(new McpConnectionViewModel { Source = source, Arguments = arguments });

        Assert.Equal(expected, (data["Arguments"] as JsonArray)?.ToJsonString());
    }

    /// <summary>
    /// Verifies that saving the MCP server settings stores the prompt and resource switches, and keeps the settings the
    /// page has no field for.
    /// </summary>
    [Fact]
    public void SavingTheServerSettings_KeepsWhatThePageHasNoFieldFor()
    {
        var store = new SiteSettingsStore(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()));
        store.Set(new McpServerOptions { Prompts = ["summary"], Resources = ["handbook"], AllowedOrigins = ["https://app.example.com"], AllowedHosts = ["mcp.example.com"] });

        store.SetMcpServer(new McpServerOptions { ExposeAllPrompts = true, ExposeAllResources = true, Tools = ["search"] });

        var saved = store.Get<McpServerOptions>();
        Assert.True(saved.ExposeAllPrompts);
        Assert.True(saved.ExposeAllResources);
        Assert.Equal(["search"], saved.Tools);
        Assert.Equal(["summary"], saved.Prompts);
        Assert.Equal(["handbook"], saved.Resources);
        Assert.Equal(["https://app.example.com"], saved.AllowedOrigins);
        Assert.Equal(["mcp.example.com"], saved.AllowedHosts);
    }
}
