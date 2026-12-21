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
    /// (settings saved before such names were refused), the strictest caller choice wins: a permission choice over
    /// <see cref="AIToolCallers.SignedInUsers"/>, which wins over <see cref="AIToolCallers.Anyone"/>. A rule left on
    /// <see cref="AIToolCallers.Default"/> takes the connection's callers and ranks as them. Between equally strict ones,
    /// one that asks for an approval wins, then the first name in ordinal order.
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

    // A tool's rule left on Default takes the connection's callers, so it is ranked as the connection's own choice:
    // ranking Default as the strictest would pick, for a connection open to anyone, the rule that lets anyone in. An
    // approval the rule asks for breaks a tie.
    private int GetStrictness(AIToolConnectionAccessSettings settings)
    {
        var callers = settings is null || settings.Callers == AIToolCallers.Default
            ? Callers
            : settings.Callers;

        var rank = callers switch
        {
            AIToolCallers.Anyone => 0,
            AIToolCallers.SignedInUsers => 1,
            _ => 2,
        };

        return (rank * 2) + (settings?.RequiresApproval == true ? 1 : 0);
    }
}
