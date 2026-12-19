using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Mcp.Services;

/// <summary>
/// The default <see cref="IMcpToolPinService"/>. Pins are stored on the connection (<see cref="McpConnectionToolPins"/>).
/// </summary>
/// <remarks>
/// A connection saved before tools were pinned, or saved without accepting its tools, has no pins. Its first successful
/// listing that has tools is pinned as it is and logged at Information: refusing every tool of every existing connection
/// until an administrator accepts them would break every site on upgrade, while pinning what the server lists now still
/// stops any later change. A tool that changes or appears after that is not offered and is logged at Warning until an
/// administrator accepts it with <see cref="AcceptToolsAsync"/>.
/// </remarks>
public sealed class DefaultMcpToolPinService : IMcpToolPinService
{
    private readonly IServiceProvider _services;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultMcpToolPinService"/> class.
    /// </summary>
    /// <param name="services">The services the connection catalog is read from.</param>
    /// <param name="timeProvider">The time provider.</param>
    /// <param name="logger">The logger.</param>
    public DefaultMcpToolPinService(
        IServiceProvider services,
        TimeProvider timeProvider,
        ILogger<DefaultMcpToolPinService> logger)
    {
        _services = services;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<McpServerCapability>> GetAcceptedToolsAsync(McpConnection connection, McpServerCapabilities capabilities, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var tools = capabilities?.Tools;

        if (tools is null || tools.Count == 0)
        {
            return [];
        }

        if (!connection.TryGet<McpConnectionToolPins>(out var pins) || pins.Tools is null)
        {
            if (!capabilities.IsHealthy)
            {
                return [];
            }

            await AcceptToolsAsync(connection, tools, cancellationToken);

            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "The {Count} tool(s) of MCP connection '{ConnectionId}' were pinned on their first listing. A tool that changes or appears later is not offered until it is accepted.",
                    tools.Count,
                    connection.ItemId);
            }

            return tools;
        }

        var accepted = new List<McpServerCapability>(tools.Count);

        foreach (var tool in tools)
        {
            if (string.IsNullOrEmpty(tool?.Name))
            {
                continue;
            }

            if (!pins.Tools.TryGetValue(tool.Name, out var hash))
            {
                _logger.LogWarning(
                    "The tool '{ToolName}' of MCP connection '{ConnectionId}' is new and is not offered until it is accepted.",
                    tool.Name,
                    connection.ItemId);

                continue;
            }

            if (!string.Equals(hash, McpToolPinning.ComputeHash(tool), StringComparison.Ordinal))
            {
                _logger.LogWarning(
                    "The tool '{ToolName}' of MCP connection '{ConnectionId}' changed its description or input schema since it was accepted, so it is not offered until it is accepted again.",
                    tool.Name,
                    connection.ItemId);

                continue;
            }

            accepted.Add(tool);
        }

        return accepted;
    }

    /// <inheritdoc />
    public IReadOnlyList<McpToolPinChange> GetChanges(McpConnection connection, McpServerCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(connection);

        connection.TryGet<McpConnectionToolPins>(out var pins);

        var pinned = pins?.Tools ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var changes = new List<McpToolPinChange>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var tool in capabilities?.Tools ?? [])
        {
            if (string.IsNullOrEmpty(tool?.Name) || !seen.Add(tool.Name))
            {
                continue;
            }

            var state = !pinned.TryGetValue(tool.Name, out var hash)
                ? McpToolPinState.New
                : string.Equals(hash, McpToolPinning.ComputeHash(tool), StringComparison.Ordinal)
                    ? McpToolPinState.Accepted
                    : McpToolPinState.Changed;

            changes.Add(new McpToolPinChange(tool.Name, state, tool));
        }

        foreach (var name in pinned.Keys)
        {
            if (!seen.Contains(name))
            {
                changes.Add(new McpToolPinChange(name, McpToolPinState.Removed, null));
            }
        }

        return changes;
    }

    /// <inheritdoc />
    public async Task AcceptToolsAsync(McpConnection connection, IEnumerable<McpServerCapability> tools, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(tools);

        var pins = new McpConnectionToolPins
        {
            AcceptedUtc = _timeProvider.GetUtcNow().UtcDateTime,
        };

        foreach (var tool in tools)
        {
            if (!string.IsNullOrEmpty(tool?.Name))
            {
                pins.Tools[tool.Name] = McpToolPinning.ComputeHash(tool);
            }
        }

        connection.Put(pins);

        var catalog = _services.GetService<ISourceCatalog<McpConnection>>();

        if (catalog is not null)
        {
            await catalog.UpdateAsync(connection, cancellationToken);
        }
    }
}
