using CrestApps.Core.AI.Mcp.Models;

namespace CrestApps.Core.Startup.Shared.Services;

/// <summary>
/// The messages the sample hosts' MCP tools pages show after an administrator accepts or revokes tools.
/// </summary>
public static class McpToolReviewMessages
{
    /// <summary>
    /// Describes what accepting the selected tools did.
    /// </summary>
    /// <param name="outcome">What was accepted, forgotten and skipped.</param>
    /// <returns>The message, and whether it reports that nothing changed.</returns>
    public static (string Message, bool IsError) Accepted(McpToolReviewOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);

        if (outcome.Applied == 0)
        {
            return outcome.Skipped == 0
                ? ("Select the tools first.", true)
                : ("Nothing changed: the server did not answer, or no longer lists the selected tools.", true);
        }

        var parts = new List<string>();

        if (outcome.Accepted > 0)
        {
            parts.Add($"{outcome.Accepted} tool(s) accepted");
        }

        if (outcome.Forgotten > 0)
        {
            parts.Add($"{outcome.Forgotten} removed tool(s) forgotten");
        }

        if (outcome.Skipped > 0)
        {
            parts.Add($"{outcome.Skipped} left as they were because the server did not answer or no longer lists them");
        }

        return (string.Join("; ", parts) + ".", false);
    }

    /// <summary>
    /// Describes what revoking the selected tools did.
    /// </summary>
    /// <param name="count">How many tools were revoked.</param>
    /// <returns>The message, and whether it reports that nothing changed.</returns>
    public static (string Message, bool IsError) Revoked(int count)
        => count == 0
            ? ("Select accepted tools first.", true)
            : ($"{count} tool(s) revoked. They are not offered until they are accepted again.", false);
}
