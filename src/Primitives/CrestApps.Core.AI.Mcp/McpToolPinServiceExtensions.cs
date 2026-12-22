using CrestApps.Core.AI.Mcp.Models;

namespace CrestApps.Core.AI.Mcp;

/// <summary>
/// Extensions of <see cref="IMcpToolPinService"/>.
/// </summary>
public static class McpToolPinServiceExtensions
{
    /// <summary>
    /// Gets a copy of what a connection lists with only the tools it may offer (the accepted ones, exactly as they were
    /// accepted), for code that describes a connection to a model, such as <see cref="IMcpMetadataPromptGenerator"/>.
    /// </summary>
    /// <param name="pinService">The pin service.</param>
    /// <param name="connection">The connection.</param>
    /// <param name="capabilities">What the remote server lists now.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The copy, or <see langword="null"/> when <paramref name="capabilities"/> is.</returns>
    public static async Task<McpServerCapabilities> GetOfferedCapabilitiesAsync(
        this IMcpToolPinService pinService,
        McpConnection connection,
        McpServerCapabilities capabilities,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pinService);
        ArgumentNullException.ThrowIfNull(connection);

        if (capabilities is null)
        {
            return null;
        }

        return new McpServerCapabilities
        {
            ConnectionId = capabilities.ConnectionId,
            ConnectionDisplayText = capabilities.ConnectionDisplayText,
            Tools = await pinService.GetAcceptedToolsAsync(connection, capabilities, cancellationToken),
            Prompts = capabilities.Prompts,
            Resources = capabilities.Resources,
            ResourceTemplates = capabilities.ResourceTemplates,
            FetchedUtc = capabilities.FetchedUtc,
            IsHealthy = capabilities.IsHealthy,
        };
    }
}
