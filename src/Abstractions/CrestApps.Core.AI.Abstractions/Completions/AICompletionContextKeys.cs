using CrestApps.Core.AI.Tooling;

namespace CrestApps.Core.AI.Completions;

/// <summary>
/// Provides well-known keys for <see cref="Models.AICompletionContext.AdditionalProperties"/>.
/// These keys are used by orchestration handlers to communicate context availability
/// to downstream consumers such as <see cref="IToolRegistryProvider"/> implementations.
/// </summary>
public static class AICompletionContextKeys
{
    public const string CompletionContext = "CompletionContext";

    public const string Session = "Session";

    public const string Interaction = "Interaction";

    public const string InteractionId = "InteractionId";

    public const string ClientName = "ClientName";

    /// <summary>
    /// Holds the SignalR connection identifier (a <see cref="string"/>) of the chat client that sent the message being
    /// answered. Tool registry providers use it to reach that browser tab, for example to run the WebMCP page tools it
    /// registered.
    /// </summary>
    public const string ChatConnectionId = "ChatConnectionId";

    /// <summary>
    /// Holds the <see cref="Models.ResolvedAIPersona"/> resolved for the request when the profile or interaction links to
    /// one, so downstream consumers can read its name, avatar or voice without resolving it again.
    /// </summary>
    public const string Persona = "Persona";

    /// <summary>
    /// When set to a string in a request's options additional properties, records that value as the usage
    /// category (<see cref="Models.AICompletionUsageRecord.ContextType"/>) for that one request, taking precedence
    /// over <see cref="AIUsageScope"/>.
    /// </summary>
    public const string UsageContextType = "UsageContextType";

    /// <summary>
    /// When set to a string in a request's options additional properties, records that value as the usage
    /// purpose (<see cref="Models.AICompletionUsageRecord.Purpose"/>) for that one request, taking precedence over
    /// <see cref="AIUsageScope"/>.
    /// </summary>
    public const string UsagePurpose = "UsagePurpose";

    /// <summary>
    /// When set to a string in a request's additional properties, records that value as the usage purpose only
    /// when neither the request (<see cref="UsagePurpose"/>) nor the current <see cref="AIUsageScope"/> names one.
    /// The framework uses it to label general-purpose requests, such as a conversation reply, without overriding a
    /// purpose the caller chose.
    /// </summary>
    public const string DefaultUsagePurpose = "DefaultUsagePurpose";

    /// <summary>
    /// When set to <see langword="true"/> in <see cref="Models.AICompletionContext.AdditionalProperties"/>,
    /// indicates that documents are available for the current session. This enables
    /// document processing system tools (e.g., <c>search_documents</c>, <c>list_documents</c>)
    /// to be included in the tool registry.
    /// </summary>
    public const string HasDocuments = "HasDocuments";

    /// <summary>
    /// When set to <see langword="true"/> in <see cref="Models.AICompletionContext.AdditionalProperties"/>,
    /// indicates that authenticated user memory is available for the current request. This enables
    /// memory-related system tools to be included in the tool registry.
    /// </summary>
    public const string HasMemory = "HasMemory";

    /// <summary>
    /// The key in <see cref="AICompletionContext.AdditionalProperties"/> whose <see langword="true"/> value
    /// indicates that the current conversation has older messages the conversation-memory tools can search.
    /// </summary>
    public const string HasConversationMemory = "HasConversationMemory";

    /// <summary>
    /// The key in <see cref="AICompletionContext.AdditionalProperties"/> whose <see langword="true"/> value
    /// indicates that the past-conversation tools are available for the signed-in user.
    /// </summary>
    public const string HasPastConversations = "HasPastConversations";

    /// <summary>
    /// Stores tool names that were included to satisfy declared tool dependencies for the current request.
    /// Orchestrators can use this to keep required helper tools available during tool scoping.
    /// </summary>
    public const string DependencyToolNames = "DependencyToolNames";

    /// <summary>
    /// The language the conversation is currently in (a <see cref="string"/> BCP-47 tag). A host sets it from a
    /// conversation variable or a detected caller language; it overrides the profile's starting language.
    /// </summary>
    public const string ConversationLanguage = "ConversationLanguage";

    /// <summary>
    /// The key whose <see langword="true"/> value tells the tool pipeline that the caller can ask a person to
    /// approve a tool call, such as an AG-UI chat run. Tools that require an approval then pause the run for one
    /// instead of running at once. When it is not set, such tools never run: each is replaced with one that does not
    /// run and tells the model why.
    /// </summary>
    public const string ToolApprovalSupported = "ToolApprovalSupported";

    /// <summary>
    /// The key of the request's approval policy (a <see cref="Tooling.ToolApprovalPolicy"/>), resolved from the
    /// profile's <see cref="Models.AIToolApprovalSettings"/>. The tools it covers run without asking, even where nobody
    /// could be asked. Each profile sets it for its own requests. An agent's request gets the stricter of the agent's
    /// policy and its caller's (see <see cref="Tooling.ToolApprovalPolicy.ForAgent"/>).
    /// </summary>
    public const string ToolApprovalPolicy = "ToolApprovalPolicy";

    /// <summary>
    /// The key of the context the client sent with the message (an <see cref="IReadOnlyList{T}"/> of
    /// <see cref="Models.ChatClientContextEntry"/>), such as the page the user is on. It reaches the model as data,
    /// never as instructions.
    /// </summary>
    public const string ClientContext = "ClientContext";

    /// <summary>
    /// The key of the state the user and the agent share during a chat run (a
    /// <see cref="Models.ChatSharedState"/>). The agent changes it with the shared state tool, and the client is
    /// told about each change.
    /// </summary>
    public const string SharedState = "SharedState";

    /// <summary>
    /// The key of the tools the client runs itself (an <see cref="IReadOnlyList{T}"/> of
    /// <see cref="Microsoft.Extensions.AI.AITool"/> declarations), such as the frontend tools of an AG-UI client. The
    /// model may call them; a call ends the request, and the client sends the result with its next request.
    /// </summary>
    public const string ClientTools = "ClientTools";

    /// <summary>
    /// The key whose <see langword="true"/> value tells the tools that the client picks a run up again on the page a page
    /// tool opens. A tool that opens another page then ends the turn (see <see cref="EndTurnAfterToolCalls"/>), and the
    /// client starts a run that continues on the new page, with its tools.
    /// </summary>
    public const string ContinuesOnNextPage = "ContinuesOnNextPage";

    /// <summary>
    /// The key of the item (in <see cref="Orchestration.AIInvocationContext.Items"/>) a tool sets to end the turn after
    /// the current round of tool calls, without asking the model again; for example after it opened another page.
    /// </summary>
    public const string EndTurnAfterToolCalls = "EndTurnAfterToolCalls";

    /// <summary>
    /// The key of the item (in <see cref="Orchestration.AIInvocationContext.Items"/>) a chat hub sets while it streams an
    /// answer the user can steer: the messages the user sent for the running turn, which the tool-calling loop adds to its
    /// next round.
    /// </summary>
    public const string TurnSteering = "TurnSteering";

    /// <summary>
    /// The key whose <see langword="true"/> value (in the additional properties of a conversation history message) says that
    /// the tool calls and results belong to an answer the user stopped. A client that leaves the tool calls of earlier
    /// answers out of the request keeps these, so the model knows what was already done.
    /// </summary>
    public const string StoppedAnswer = "StoppedAnswer";

    /// <summary>
    /// The key of the item (in <see cref="Orchestration.AIInvocationContext.Items"/>) a chat hub sets while it runs a turn
    /// of a <see cref="Models.ChatInteraction"/> with no store transaction open. The hub commits the store before the model
    /// runs, so the interaction it read is no longer tracked, and saving that copy would add a second interaction. A
    /// handler that changes the interaction then sets the item to <see langword="true"/> instead of saving it, and the hub
    /// reads the interaction again and saves the change after the answer.
    /// </summary>
    public const string SaveInteractionAfterTurn = "SaveInteractionAfterTurn";
}
