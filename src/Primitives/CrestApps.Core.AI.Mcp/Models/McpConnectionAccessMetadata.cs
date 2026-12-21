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
    /// server. Read them with <see cref="GetToolSettings"/>, which matches names the way accepted tools and the tool
    /// registry do: ignoring case.
    /// </summary>
    public Dictionary<string, AIToolConnectionAccessSettings> Tools { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets the settings a tool overrides the connection's with: the ones stored under its exact name, or else the ones
    /// stored under its name in other casing, the first in ordinal order when several are. A tool the server renames by
    /// case only is accepted again as the same tool, so it keeps its own rule instead of falling back to the connection's.
    /// </summary>
    /// <param name="toolName">The name of the tool on the remote server.</param>
    /// <returns>The tool's own settings, or <see langword="null"/> when it has none.</returns>
    public AIToolConnectionAccessSettings GetToolSettings(string toolName)
    {
        if (Tools is null || Tools.Count == 0 || string.IsNullOrEmpty(toolName))
        {
            return null;
        }

        if (Tools.TryGetValue(toolName, out var exact))
        {
            return exact;
        }

        string matchedName = null;
        AIToolConnectionAccessSettings matched = null;

        foreach (var (name, settings) in Tools)
        {
            if (string.Equals(name, toolName, StringComparison.OrdinalIgnoreCase) &&
                (matchedName is null || string.CompareOrdinal(name, matchedName) < 0))
            {
                matchedName = name;
                matched = settings;
            }
        }

        return matched;
    }
}
