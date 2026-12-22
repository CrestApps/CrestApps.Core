using CrestApps.Core.AI.Models;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Records which tool registry entries a request handed to the model, after the tool materializer left out the tools
/// the caller may not use or that declare no access rule, so a tool that tells the model about other tools (such as
/// <c>findToolsForTask</c>) names only tools the model can call.
/// </summary>
public static class OfferedToolEntriesExtensions
{
    private const string OfferedToolEntriesKey = "_offeredToolEntries";

    /// <summary>
    /// Records the entries of the tools handed to the model: the entries of <paramref name="entries"/> that
    /// <paramref name="tools"/> came from. An orchestrator calls it each time it hands tools to the model.
    /// </summary>
    /// <param name="context">The completion context of the request.</param>
    /// <param name="entries">The scoped entries the tools were materialized from.</param>
    /// <param name="tools">The tools handed to the model.</param>
    public static void SetOfferedToolEntries(this AICompletionContext context, IEnumerable<ToolRegistryEntry> entries, IEnumerable<AITool> tools)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(tools);

        var toolNames = new HashSet<string>(tools.Where(tool => tool is not null).Select(tool => tool.Name), StringComparer.OrdinalIgnoreCase);

        // The materializer keeps the first tool of a name, local and system tools ahead of MCP ones.
        context.AdditionalProperties[OfferedToolEntriesKey] = entries
            .Where(entry => entry is not null && entry.Name is not null && toolNames.Contains(entry.Name))
            .OrderBy(entry => entry.Source == ToolRegistryEntrySource.McpServer ? 1 : 0)
            .DistinctBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Gets the entries of the tools the request handed to the model.
    /// </summary>
    /// <param name="context">The completion context of the request.</param>
    /// <returns>The entries, or an empty list when the request handed no tools to the model or did not record them.</returns>
    public static IReadOnlyList<ToolRegistryEntry> GetOfferedToolEntries(this AICompletionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return context.AdditionalProperties.TryGetValue(OfferedToolEntriesKey, out var value) &&
            value is IReadOnlyList<ToolRegistryEntry> entries
                ? entries
                : [];
    }
}
