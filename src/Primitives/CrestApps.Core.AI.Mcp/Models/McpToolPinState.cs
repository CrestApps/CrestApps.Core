namespace CrestApps.Core.AI.Mcp.Models;

/// <summary>
/// Says how a remote tool compares with the tools accepted on its MCP connection.
/// </summary>
public enum McpToolPinState
{
    /// <summary>
    /// The tool is the one that was accepted: it is offered.
    /// </summary>
    Accepted,

    /// <summary>
    /// The tool was not there when the tools were accepted: it is not offered until it is accepted.
    /// </summary>
    New,

    /// <summary>
    /// The tool's name, description or input schema changed since it was accepted: it is not offered until it is accepted again.
    /// </summary>
    Changed,

    /// <summary>
    /// The tool was accepted but the remote server no longer lists it.
    /// </summary>
    Removed,

    /// <summary>
    /// The tool matches the first listing of a connection that has no stored pins, kept in memory from that listing and
    /// not stored: it is offered, but nobody accepted it, so a review counts it as pending. Accepting it stores it.
    /// </summary>
    Unsaved,
}
