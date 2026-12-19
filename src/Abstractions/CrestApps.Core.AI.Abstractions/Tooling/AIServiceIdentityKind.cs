namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Says what kind of work without a person asks <see cref="IAIServiceIdentityProvider"/> for the identity it runs as.
/// </summary>
public enum AIServiceIdentityKind
{
    /// <summary>
    /// Work of another kind, such as one a host adds.
    /// </summary>
    Other,

    /// <summary>
    /// The post-session tasks that run on a conversation after it ended.
    /// </summary>
    PostSession,

    /// <summary>
    /// An AI task of a workflow.
    /// </summary>
    Workflow,

    /// <summary>
    /// An MCP client that signs in to the MCP server with the server's key.
    /// </summary>
    McpKey,

    /// <summary>
    /// An A2A client that signs in to the A2A host with the host's key.
    /// </summary>
    A2AKey,
}
