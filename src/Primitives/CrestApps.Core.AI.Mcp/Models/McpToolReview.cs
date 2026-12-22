namespace CrestApps.Core.AI.Mcp.Models;

/// <summary>
/// What the review page of an MCP connection's tools shows: each tool its server lists now, or that was accepted before,
/// against the accepted tools. Built by <see cref="McpToolReviewExtensions.GetReview"/>.
/// </summary>
public sealed class McpToolReview
{
    /// <summary>
    /// Gets whether the server answered when its tools were listed. When it did not, the accepted tools show as
    /// <see cref="McpToolReviewItem.IsUnknown"/> and stay accepted.
    /// </summary>
    public bool IsHealthy { get; init; }

    /// <summary>
    /// Gets whether the server lists more than <see cref="Services.DefaultMcpToolPinService.MaxToolsPerListing"/> tools,
    /// so the connection offers none of them, accepted or not.
    /// </summary>
    public bool TooManyTools { get; init; }

    /// <summary>
    /// Gets the rows: the tools that wait for a review first, then by name.
    /// </summary>
    public IReadOnlyList<McpToolReviewItem> Items { get; init; } = [];

    /// <summary>
    /// Gets how many tools wait for a review.
    /// </summary>
    public int PendingCount => Items.Count(item => item.IsPending);
}
