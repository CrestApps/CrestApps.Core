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
    /// Gets the settings a tool overrides the connection's with: the ones stored under its exact name; else the ones
    /// stored under its name in other casing. A tool the server renames by case only is accepted again as the same tool,
    /// so it keeps its own rule instead of falling back to the connection's. When several names match in other casing
    /// (settings saved before such names were refused), the strictest caller choice wins: a permission choice
    /// (<see cref="AIToolCallers.Permissions"/> or <see cref="AIToolCallers.Default"/>) over
    /// <see cref="AIToolCallers.SignedInUsers"/>, which wins over <see cref="AIToolCallers.Anyone"/>; between equally
    /// strict ones, the first name in ordinal order.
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
            if (!string.Equals(name, toolName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (matched is null)
            {
                matchedName = name;
                matched = settings;

                continue;
            }

            var strictness = GetStrictness(settings);
            var matchedStrictness = GetStrictness(matched);

            if (strictness > matchedStrictness ||
                (strictness == matchedStrictness && string.CompareOrdinal(name, matchedName) < 0))
            {
                matchedName = name;
                matched = settings;
            }
        }

        return matched;
    }

    /// <summary>
    /// Finds the names of <see cref="Tools"/> that differ from another name only by case, which a save refuses: the
    /// gate and the editor could not tell which one a tool's calls must meet.
    /// </summary>
    /// <returns>The names, in ordinal order.</returns>
    public IReadOnlyList<string> GetNamesDifferingOnlyByCase()
    {
        if (Tools is null || Tools.Count < 2)
        {
            return [];
        }

        return Tools.Keys
            .GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .SelectMany(group => group)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private static int GetStrictness(AIToolConnectionAccessSettings settings)
        => settings?.Callers switch
        {
            AIToolCallers.Anyone => 0,
            AIToolCallers.SignedInUsers => 1,
            _ => 2,
        };
}
