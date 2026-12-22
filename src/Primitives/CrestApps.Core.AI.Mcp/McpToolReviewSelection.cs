using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Mcp.Services;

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
    /// The most tools one post reviews: as many as a listing that offers tools may have
    /// (<see cref="DefaultMcpToolPinService.MaxToolsPerListing"/>), so selecting every tool of such a listing reviews
    /// them all. More are ignored and counted by <see cref="Parse(IEnumerable{string}, out int)"/>.
    /// </summary>
    public const int MaxSelected = DefaultMcpToolPinService.MaxToolsPerListing;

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
        => Parse(values, out _);

    /// <summary>
    /// Reads the tools an administrator selected, as <see cref="Parse(IEnumerable{string})"/> does, and counts the values
    /// past the first <see cref="MaxSelected"/>, which are not read.
    /// </summary>
    /// <param name="values">The values of the selected checkboxes.</param>
    /// <param name="overLimit">How many values were past <see cref="MaxSelected"/>.</param>
    /// <returns>The reviewed tools.</returns>
    public static IReadOnlyList<McpToolPinChange> Parse(IEnumerable<string> values, out int overLimit)
    {
        var changes = new List<McpToolPinChange>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var read = 0;

        overLimit = 0;

        foreach (var value in values ?? [])
        {
            if (read++ >= MaxSelected)
            {
                overLimit++;

                continue;
            }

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
