using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Tooling;

namespace CrestApps.Core.AI.Mcp;

/// <summary>
/// Reads the access rules of an MCP connection.
/// </summary>
public static class McpConnectionAccessExtensions
{
    /// <summary>
    /// The name the connection-level subject uses, for a capability that is not one tool (a prompt or a resource).
    /// </summary>
    public const string ConnectionSubjectName = "mcp_connection";

    /// <summary>
    /// Creates the access subject of a remote tool of the connection: the connection's rule, kind and approval, with the
    /// tool's own override.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="toolName">The name of the tool on the remote server.</param>
    /// <returns>The subject.</returns>
    public static AIToolAccessSubject CreateToolAccessSubject(this McpConnection connection, string toolName)
    {
        ArgumentNullException.ThrowIfNull(connection);

        connection.TryGet<McpConnectionAccessMetadata>(out var access);

        AIToolConnectionAccessSettings toolSettings = null;
        access?.Tools?.TryGetValue(toolName, out toolSettings);

        return AIToolAccessSubject.ForMcpTool(connection.ItemId, toolName, access, toolSettings, connection.DisplayText);
    }

    /// <summary>
    /// Creates the access subject of the connection itself, for its prompts and resources: the connection-level rule.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <returns>The subject.</returns>
    public static AIToolAccessSubject CreateConnectionAccessSubject(this McpConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        connection.TryGet<McpConnectionAccessMetadata>(out var access);

        return AIToolAccessSubject.ForMcpTool(connection.ItemId, ConnectionSubjectName, access, null, connection.DisplayText);
    }
}
