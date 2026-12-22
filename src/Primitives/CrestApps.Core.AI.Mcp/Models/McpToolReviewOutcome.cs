namespace CrestApps.Core.AI.Mcp.Models;

/// <summary>
/// What accepting the tools an administrator selected on the review page did.
/// </summary>
/// <param name="Accepted">How many tools were pinned, each by the hash the page showed.</param>
/// <param name="Forgotten">How many removed tools had their pins forgotten.</param>
/// <param name="Skipped">How many selected tools were left as they were: the connection neither lists nor pinned them, the
/// server no longer lists a tool posted with a hash, or the server did not answer for a tool posted as removed.</param>
public sealed record McpToolReviewOutcome(int Accepted, int Forgotten, int Skipped)
{
    /// <summary>
    /// Gets how many tools changed.
    /// </summary>
    public int Applied => Accepted + Forgotten;
}
