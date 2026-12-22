namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Says what kind of record a tool configured as data comes from, so the application can give it a default permission.
/// </summary>
public enum AIToolAccessResourceType
{
    /// <summary>
    /// A tool instance (<see cref="AIToolInstance"/>).
    /// </summary>
    ToolInstance,

    /// <summary>
    /// An MCP connection, for its remote tools, prompts and resources.
    /// </summary>
    McpConnection,

    /// <summary>
    /// An A2A connection, for its remote agent.
    /// </summary>
    A2AConnection,

    /// <summary>
    /// An agent profile offered as a tool.
    /// </summary>
    AgentProfile,

    /// <summary>
    /// A prompt the MCP server exposes.
    /// </summary>
    McpPrompt,

    /// <summary>
    /// A resource the MCP server exposes.
    /// </summary>
    McpResource,
}
