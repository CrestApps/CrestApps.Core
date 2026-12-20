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
    /// the accepted ones. A connection created since tools were pinned offers none until an administrator accepts them.
    /// Only a connection stored before that (it has no <see cref="McpConnectionToolPins"/> at all) has the tools of the
    /// first successful listing this process sees kept in memory as its accepted tools, with a warning in the log, until
    /// an administrator accepts them; where nothing shared keeps that listing between requests, such a connection offers
    /// no tools. A listing with more than <see cref="Services.DefaultMcpToolPinService.MaxToolsPerListing"/> tools
    /// offers none. It never writes the connection.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="capabilities">What the remote server lists now.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The tools that may be offered.</returns>
    Task<IReadOnlyList<McpServerCapability>> GetAcceptedToolsAsync(McpConnection connection, McpServerCapabilities capabilities, CancellationToken cancellationToken = default);

    /// <summary>
    /// Compares what the remote server lists now with the accepted tools, for the administrator to review. For a
    /// connection without stored pins, a tool that matches the first listing kept in memory is
    /// <see cref="McpToolPinState.Unsaved"/>, not <see cref="McpToolPinState.Accepted"/>: nobody accepted it yet.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="capabilities">What the remote server lists now.</param>
    /// <returns>Each tool, its hash and how it compares, removed tools included.</returns>
    IReadOnlyList<McpToolPinChange> GetChanges(McpConnection connection, McpServerCapabilities capabilities);

    /// <summary>
    /// Accepts the changes an administrator reviewed, by the hashes they were shown, and saves the connection. A
    /// <see cref="McpToolPinState.Removed"/> change unpins its tool. The stored pins of tools not named are kept; the first
    /// listing kept in memory for a connection without stored pins is never stored, so only the accepted tools are.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="changes">The changes the administrator accepted, as <see cref="GetChanges"/> gave them.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the connection is saved.</returns>
    Task AcceptChangesAsync(McpConnection connection, IEnumerable<McpToolPinChange> changes, CancellationToken cancellationToken = default);

    /// <summary>
    /// Accepts the given remote tools, as they are now, and saves the connection. The stored pins of tools not named are
    /// kept; the first listing kept in memory for a connection without stored pins is never stored.
    /// An editor that shows the tools when the administrator saves a connection calls it with the tools it showed.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="tools">The tools to accept.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the connection is saved.</returns>
    Task AcceptToolsAsync(McpConnection connection, IEnumerable<McpServerCapability> tools, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the pins of the named tools, so they are not offered until they are accepted again, and saves the
    /// connection.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="toolNames">The names of the tools.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the connection is saved.</returns>
    Task RevokeToolsAsync(McpConnection connection, IEnumerable<string> toolNames, CancellationToken cancellationToken = default);
}
