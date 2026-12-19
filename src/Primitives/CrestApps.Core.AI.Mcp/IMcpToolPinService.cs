using CrestApps.Core.AI.Mcp.Models;

namespace CrestApps.Core.AI.Mcp;

/// <summary>
/// Pins the remote tools of MCP connections: only the tools an administrator accepted, exactly as they were accepted, are
/// offered.
/// </summary>
public interface IMcpToolPinService
{
    /// <summary>
    /// Gets the remote tools of a connection that may be offered: those whose name, description and input schema match
    /// the accepted ones. A connection that has never had its tools accepted gets the tools of its first successful
    /// listing pinned.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="capabilities">What the remote server lists now.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The tools that may be offered.</returns>
    Task<IReadOnlyList<McpServerCapability>> GetAcceptedToolsAsync(McpConnection connection, McpServerCapabilities capabilities, CancellationToken cancellationToken = default);

    /// <summary>
    /// Compares what the remote server lists now with the accepted tools.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="capabilities">What the remote server lists now.</param>
    /// <returns>Each tool and how it compares, removed tools included.</returns>
    IReadOnlyList<McpToolPinChange> GetChanges(McpConnection connection, McpServerCapabilities capabilities);

    /// <summary>
    /// Accepts the given remote tools, as they are now, as the connection's tools, and saves the connection. Tools left
    /// out are no longer offered.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="tools">The tools to accept.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the connection is saved.</returns>
    Task AcceptToolsAsync(McpConnection connection, IEnumerable<McpServerCapability> tools, CancellationToken cancellationToken = default);
}
