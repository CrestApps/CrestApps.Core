using CrestApps.Core.AI.Tooling;

namespace CrestApps.Core.AI.Mcp.Models;

/// <summary>
/// Who may call the tools of an MCP connection, what they do and whether each call needs an approval, stored in the
/// connection's <see cref="ExtensibleEntity.Properties"/>. A connection saved without it needs its default permission, is
/// <see cref="AIToolKind.External"/> and needs an approval. The connection-level rule also decides who may use the
/// connection's prompts and resources through <c>mcp_invoke</c>.
/// </summary>
public sealed class McpConnectionAccessMetadata : AIToolConnectionAccessSettings
{
    /// <summary>
    /// Gets or sets the settings that override the connection's for single tools, keyed by the tool's name on the remote
    /// server (case-sensitive, as MCP tool names are).
    /// </summary>
    public Dictionary<string, AIToolConnectionAccessSettings> Tools { get; set; } = new(StringComparer.Ordinal);
}
