namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Defines well-known purpose identifiers for AI tools.
/// Use these constants with <see cref="AIToolBuilder{TTool}.WithPurpose(string)"/>
/// to tag tools with their intended purpose.
/// </summary>
public static class AIToolPurposes
{
    /// <summary>
    /// Tools that process, read, search, or manage documents attached to a chat session.
    /// </summary>
    public const string DocumentProcessing = "document_processing";

    /// <summary>
    /// Tools that generate content such as images or charts.
    /// </summary>
    public const string ContentGeneration = "content_generation";

    /// <summary>
    /// Tools that search data source embeddings for RAG (Retrieval-Augmented Generation).
    /// </summary>
    public const string DataSourceSearch = "data_source_search";

    /// <summary>
    /// Tools that recall, list, or store authenticated user memory.
    /// </summary>
    public const string Memory = "memory";

    /// <summary>
    /// Tools that search the earlier part of the current conversation.
    /// </summary>
    public const string ConversationMemory = "conversation_memory";

    /// <summary>
    /// Tools that look up the signed-in user's past conversations with the same profile.
    /// </summary>
    public const string PastConversations = "past_conversations";

    /// <summary>
    /// Tools that call the tools, prompts or resources of the MCP connections selected for the current request. The
    /// orchestrator offers them only when the request has at least one MCP connection, and binds each to the
    /// completion context it is offered for (see <see cref="AIToolOfferedContextExtensions"/>).
    /// </summary>
    public const string McpInvoke = "mcp_invoke";

    /// <summary>
    /// Tools that list or search the agents and tools the current request offers. The orchestrator offers them only
    /// when the request has at least one A2A connection or names at least one agent, and binds each to the completion
    /// context it is offered for (see <see cref="AIToolOfferedContextExtensions"/>).
    /// </summary>
    public const string AgentDiscovery = "agent_discovery";
}
