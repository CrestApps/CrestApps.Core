using CrestApps.Core.AI.Mcp.Models;

namespace CrestApps.Core.AI.Mcp;

/// <summary>
/// The value of a tool's checkbox on the review page of an MCP connection's tools: the hash of the tool the administrator
/// was shown and its name, so accepting pins what was reviewed even when the server changed the tool since. A removed
/// tool has no hash.
/// </summary>
public static class McpToolReviewSelection
{
    /// <summary>
    /// The character between the hash and the name. A hash never has it, so the first one ends the hash.
    /// </summary>
    public const char Separator = ':';

    /// <summary>
    /// The most tools one post reviews; more are ignored.
    /// </summary>
    public const int MaxSelected = 500;

    /// <summary>
    /// The longest tool name a post may name; a longer one is ignored.
    /// </summary>
    public const int MaxNameLength = 256;

    /// <summary>
    /// Creates the value of the checkbox of a tool.
    /// </summary>
    /// <param name="change">The tool as it was shown.</param>
    /// <returns>The value.</returns>
    public static string Create(McpToolPinChange change)
    {
        ArgumentNullException.ThrowIfNull(change);

        return change.State == McpToolPinState.Removed || string.IsNullOrEmpty(change.Hash)
            ? Separator + change.Name
            : change.Hash + Separator + change.Name;
    }

    /// <summary>
    /// Reads the tools an administrator selected. A value that names no tool, names one longer than
    /// <see cref="MaxNameLength"/>, or has a hash that is not a lowercase hexadecimal SHA-256 (what
    /// <see cref="McpToolPinning.ComputeHash"/> gives) is ignored, and so is a second value for the same name.
    /// </summary>
    /// <param name="values">The values of the selected checkboxes.</param>
    /// <returns>The reviewed tools: <see cref="McpToolPinState.Accepted"/> with the hash shown, or
    /// <see cref="McpToolPinState.Removed"/> without one.</returns>
    public static IReadOnlyList<McpToolPinChange> Parse(IEnumerable<string> values)
    {
        var changes = new List<McpToolPinChange>();
        var names = new HashSet<string>(StringComparer.Ordinal);

        foreach (var value in (values ?? []).Take(MaxSelected))
        {
            var index = value?.IndexOf(Separator) ?? -1;

            if (index < 0 || index == value.Length - 1)
            {
                continue;
            }

            var hash = value[..index];
            var name = value[(index + 1)..];

            if (name.Length > MaxNameLength)
            {
                continue;
            }

            if (hash.Length > 0 && (hash.Length != 64 || !hash.All(char.IsAsciiHexDigitLower)))
            {
                continue;
            }

            if (!names.Add(name))
            {
                continue;
            }

            changes.Add(hash.Length == 0
                ? new McpToolPinChange(name, McpToolPinState.Removed, null, null)
                : new McpToolPinChange(name, McpToolPinState.Accepted, null, hash));
        }

        return changes;
    }
}
