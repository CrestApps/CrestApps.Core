using CrestApps.Core.AI.Mcp.Models;

namespace CrestApps.Core.Startup.Shared.Services;

/// <summary>
/// What the sample hosts' settings pages share for the MCP server.
/// </summary>
public static class McpServerSettingsForm
{
    /// <summary>
    /// Stores the posted MCP server settings, and keeps the stored values of the settings the page has no field for:
    /// the names of exposed prompts and resources, and the allowed origins and hosts.
    /// </summary>
    /// <param name="siteSettings">The settings store.</param>
    /// <param name="posted">The posted settings.</param>
    public static void SetMcpServer(this SiteSettingsStore siteSettings, McpServerOptions posted)
    {
        ArgumentNullException.ThrowIfNull(siteSettings);
        ArgumentNullException.ThrowIfNull(posted);

        var stored = siteSettings.Get<McpServerOptions>();
        posted.Prompts = stored.Prompts;
        posted.Resources = stored.Resources;
        posted.AllowedOrigins = stored.AllowedOrigins;
        posted.AllowedHosts = stored.AllowedHosts;

        siteSettings.Set(posted);
    }
}
