namespace CrestApps.Core.AI.Mcp.Models;

/// <summary>
/// One row of the review page of an MCP connection's tools.
/// </summary>
/// <param name="Change">How the tool compares with the accepted tools.</param>
/// <param name="IsUnknown">Whether the tool is accepted but the server did not answer, so whether it still lists the tool
/// is not known. Such a tool shows as <see cref="McpToolPinState.Removed"/> in <paramref name="Change"/>; accepting it does
/// nothing, and revoking it stops offering it.</param>
/// <param name="NotOffered">Why the tool is not offered even once it is accepted, or
/// <see cref="McpToolNotOfferedReason.None"/>.</param>
public sealed record McpToolReviewItem(McpToolPinChange Change, bool IsUnknown, McpToolNotOfferedReason NotOffered)
{
    /// <summary>
    /// Gets the name of the tool on the remote server.
    /// </summary>
    public string Name => Change.Name;

    /// <summary>
    /// Gets the value of the tool's checkbox: what <see cref="McpToolReviewSelection.Parse"/> reads back.
    /// </summary>
    public string Selection => McpToolReviewSelection.Create(Change);

    /// <summary>
    /// Gets whether the tool waits for a review: it is new, changed or removed, and the server answered.
    /// </summary>
    public bool IsPending => Change.State != McpToolPinState.Accepted && !IsUnknown;
}
