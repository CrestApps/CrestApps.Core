using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace CrestApps.Core.AI.Mcp;

/// <summary>
/// Empties the collections the MCP SDK answers from by itself, so that every tool, prompt and resource is listed and used
/// through the CrestApps handlers, which check the client's access and the exposure settings.
/// </summary>
internal sealed class McpSdkCollectionsPostConfigure : IPostConfigureOptions<McpServerOptions>
{
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="McpSdkCollectionsPostConfigure"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    public McpSdkCollectionsPostConfigure(ILogger<McpSdkCollectionsPostConfigure> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc/>
    public void PostConfigure(string name, McpServerOptions options)
    {
        if (options.ToolCollection is { Count: > 0 } tools && _logger.IsEnabled(LogLevel.Warning))
        {
            _logger.LogWarning(
                "The MCP server does not expose {Count} tool(s) registered with the MCP SDK, because they do not say who may call them: {ToolNames}. Register them with AddCoreAITool<T>() instead.",
                tools.Count,
                string.Join(", ", tools.Select(tool => tool.ProtocolTool.Name)));
        }

        options.ToolCollection = null;
        options.PromptCollection = null;
        options.ResourceCollection = null;
    }
}
