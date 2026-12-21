namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// The values of <see cref="AIToolAccessChangeRecord.ResourceType"/> and <see cref="AIToolAccessChangeRecord.Change"/>
/// that the framework records. An application may record its own.
/// </summary>
public static class AIToolAccessChangeTypes
{
    /// <summary>
    /// The description of a remote MCP tool an administrator accepted (pinned) for a connection.
    /// </summary>
    public const string McpToolPin = "mcp-tool-pin";

    /// <summary>
    /// A description was accepted, or accepted again after it changed.
    /// </summary>
    public const string Accepted = "accepted";

    /// <summary>
    /// An accepted description was taken back.
    /// </summary>
    public const string Revoked = "revoked";
}
