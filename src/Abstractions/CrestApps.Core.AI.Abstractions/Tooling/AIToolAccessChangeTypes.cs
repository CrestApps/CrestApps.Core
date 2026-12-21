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

    /// <summary>
    /// A setting that decides who may use a tool was set where none was.
    /// </summary>
    public const string Added = "added";

    /// <summary>
    /// A setting that decides who may use a tool was changed.
    /// </summary>
    public const string Changed = "changed";

    /// <summary>
    /// A setting that decides who may use a tool was cleared, or the record that held it was deleted.
    /// </summary>
    public const string Removed = "removed";
}
