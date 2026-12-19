namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Says where a tool an <see cref="AIToolAccessSubject"/> stands for comes from.
/// </summary>
public enum AIToolAccessSubjectType
{
    /// <summary>
    /// A tool registered in code with <c>AddCoreAITool</c>. Its rule is the one its registration declares.
    /// </summary>
    CodeTool,

    /// <summary>
    /// A tool instance (<see cref="AIToolInstance"/>) configured from a tool instance source.
    /// </summary>
    ToolInstance,

    /// <summary>
    /// A tool of a remote MCP server, reached through an MCP connection.
    /// </summary>
    McpTool,

    /// <summary>
    /// A skill of a remote agent, reached through an A2A connection.
    /// </summary>
    A2AAgent,

    /// <summary>
    /// An agent profile offered as a tool.
    /// </summary>
    AgentProfile,

    /// <summary>
    /// A tool the client runs itself, such as an AG-UI frontend tool or a WebMCP page tool.
    /// </summary>
    ClientTool,

    /// <summary>
    /// A function bound to the caller's own session that the framework adds to a request, such as the one that updates
    /// the state an AG-UI client shares with the model.
    /// </summary>
    SessionFunction,

    /// <summary>
    /// A prompt the MCP server exposes.
    /// </summary>
    McpPrompt,

    /// <summary>
    /// A resource or resource template the MCP server exposes.
    /// </summary>
    McpResource,
}
