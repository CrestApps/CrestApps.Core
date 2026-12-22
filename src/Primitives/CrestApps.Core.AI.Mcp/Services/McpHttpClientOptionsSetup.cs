using CrestApps.Core.AI.Services;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Mcp.Services;

/// <summary>
/// Turns off redirects and cookies on the primary handler of the <see cref="McpConstants.HttpClientName"/> client, whatever
/// handler a host sets for it. The handler is shared by every MCP connection: <see cref="McpSameServerHandler"/> decides
/// which redirects of a connection are followed, and keeps its cookies apart from those of the others.
/// </summary>
internal sealed class McpHttpClientOptionsSetup : NoRedirectHttpClientOptionsSetup
{
    /// <summary>
    /// Initializes a new instance of the <see cref="McpHttpClientOptionsSetup"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    public McpHttpClientOptionsSetup(ILogger<McpHttpClientOptionsSetup> logger)
        : base(McpConstants.HttpClientName, turnOffCookies: true, "MCP requests carry the connection's credentials", logger)
    {
    }
}
