using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Tooling;

namespace CrestApps.Core.AI.Mcp.Services;

/// <summary>
/// Decides whether a caller may use an MCP connection at all, before anything is asked of its remote server: the
/// connection selection filter keeps a selected connection on it, and the tool registry lists a connection's tools only
/// on it, so a caller who may use none of a connection's tools never makes the application call its server with the
/// connection's stored credentials.
/// </summary>
internal static class McpConnectionAccess
{
    /// <summary>
    /// Determines whether the gate offers the caller the connection's own rule or the override of any of its tools. An
    /// override may open one tool wider than its connection, so a caller offered only that tool may use the connection;
    /// the tool registry then offers that caller that tool alone.
    /// </summary>
    /// <param name="gate">The access gate.</param>
    /// <param name="connection">The connection.</param>
    /// <param name="caller">The caller.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="true"/> when the caller may use the connection.</returns>
    public static async ValueTask<bool> CanUseAsync(
        IAIToolAccessGate gate,
        McpConnection connection,
        AIToolCaller caller,
        CancellationToken cancellationToken)
    {
        if (gate is null || connection is null || string.IsNullOrEmpty(connection.ItemId))
        {
            return false;
        }

        if (await gate.CanOfferAsync(connection.CreateConnectionAccessSubject(), caller, cancellationToken))
        {
            return true;
        }

        if (!connection.TryGet<McpConnectionAccessMetadata>(out var access) || access.Tools is null)
        {
            return false;
        }

        foreach (var toolName in access.Tools.Keys)
        {
            if (!string.IsNullOrEmpty(toolName) &&
                await gate.CanOfferAsync(connection.CreateToolAccessSubject(toolName), caller, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }
}
