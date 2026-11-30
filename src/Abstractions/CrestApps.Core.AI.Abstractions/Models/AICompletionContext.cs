using System.Text.Json.Serialization;

namespace CrestApps.Core.AI.Models;

/// <summary>
/// Carries the resolved AI settings that govern a single completion request,
/// including model parameters, tool configuration, and deployment routing.
/// </summary>
public sealed class AICompletionContext
{
    /// <summary>
    /// Gets or sets a value indicating whether all registered tools should be suppressed for this request.
    /// </summary>
    public bool DisableTools { get; set; }

    /// <summary>
    /// Gets or sets the system message prepended to the conversation.
    /// </summary>
    public string SystemMessage { get; set; }

    /// <summary>
    /// Gets or sets the sampling temperature controlling output randomness (0.0-2.0).
    /// </summary>
    public float? Temperature { get; set; }

    /// <summary>
    /// Gets or sets the nucleus-sampling probability mass (0.0-1.0).
    /// </summary>
    public float? TopP { get; set; }

    /// <summary>
    /// Gets or sets the frequency penalty that reduces repetition of already-seen tokens (0.0-2.0).
    /// </summary>
    public float? FrequencyPenalty { get; set; }

    /// <summary>
    /// Gets or sets the presence penalty that encourages the model to discuss new topics (0.0-2.0).
    /// </summary>
    public float? PresencePenalty { get; set; }

    /// <summary>
    /// Gets or sets the maximum number of tokens to generate in the completion.
    /// </summary>
    public int? MaxTokens { get; set; }

    /// <summary>
    /// Gets or sets the number of past conversation messages included as context.
    /// </summary>
    public int? PastMessagesCount { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether response caching is enabled for this request.
    /// </summary>
    public bool UseCaching { get; set; } = true;

    /// <summary>
    /// Gets or sets the names of the tools available for this completion request.
    /// </summary>
    public string[] ToolNames { get; set; }

    /// <summary>
    /// Gets or sets the names of the agent profiles that can be invoked during this completion.
    /// </summary>
    public string[] AgentNames { get; set; }

    /// <summary>
    /// Gets or sets the name of the agent profile this context was built for, or <see langword="null"/> when it was
    /// not built for an agent profile. That agent is never offered to itself, even when it is always available or its
    /// own <see cref="AgentNames"/> list it.
    /// </summary>
    /// <remarks>
    /// It is set both when an agent runs directly and for every sub-agent run, because <c>AgentProxyTool</c> builds
    /// the sub-agent's context the same way. Inside a sub-agent run, <c>AIInvocationScope.Current.CompletionContext</c>
    /// still holds the caller's context, so the running agent read from that scope is the caller.
    /// </remarks>
    public string RunningAgentName { get; set; }

    /// <summary>
    /// Gets or sets the configured tool instance names available to this request. Each name refers to an
    /// <c>AIToolInstance</c> that binds a developer-defined tool source to user-provided settings and is
    /// surfaced to the model as a distinct function.
    /// </summary>
    public string[] ToolInstanceNames { get; set; }

    /// <summary>
    /// Gets or sets the MCP (Model Context Protocol) connection identifiers available to this request.
    /// </summary>
    public string[] McpConnectionIds { get; set; }

    /// <summary>
    /// Gets or sets, per MCP connection identifier, the names of the tools this request may use from that
    /// connection. A connection absent from the map — or mapped to <see langword="null"/> — contributes every tool
    /// it exposes; one mapped to an empty array contributes none.
    /// </summary>
    public IDictionary<string, string[]> McpToolNames { get; set; }

    /// <summary>
    /// Gets or sets the Agent-to-Agent (A2A) connection identifiers available to this request.
    /// </summary>
    public string[] A2AConnectionIds { get; set; }

    /// <summary>
    /// Gets or sets the data source identifier used for retrieval-augmented generation.
    /// </summary>
    public string DataSourceId { get; set; }

    /// <summary>
    /// Gets or sets the deployment name used to resolve the chat model.
    /// </summary>
    public string ChatDeploymentName { get; set; }

    /// <summary>
    /// Gets or sets the deployment name used to resolve the utility model (e.g., for summarization).
    /// </summary>
    public string UtilityDeploymentName { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this request is a background utility completion, such as
    /// title generation, data extraction, or post-session processing. When <see langword="true"/>, the
    /// utility deployment is resolved instead of the chat deployment and the parameter values held by
    /// <see cref="UtilityModelParameters"/> are applied instead of <see cref="ModelParameters"/>.
    /// </summary>
    public bool IsUtilityCompletion { get; set; }

    [JsonInclude]
    [JsonPropertyName("DeploymentId")]
    private string _deploymentIdBackingField
    {
        set => ChatDeploymentName = value;
    }

    [JsonInclude]
    [JsonPropertyName("ChatDeploymentId")]
    private string _chatDeploymentIdBackingField
    {
        set => ChatDeploymentName = value;
    }

    [JsonInclude]
    [JsonPropertyName("UtilityDeploymentId")]
    private string _utilityDeploymentIdBackingField
    {
        set => UtilityDeploymentName = value;
    }

    /// <summary>
    /// Gets the model parameter values selected for this request, keyed by the registered
    /// parameter technical name. Values for parameters that the resolved deployment does not
    /// expose are discarded before the request is sent to the provider.
    /// </summary>
    public Dictionary<string, string> ModelParameters { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the model parameter values selected for the utility deployment, keyed by the registered
    /// parameter technical name. These values are applied only to background utility completions, and
    /// values for parameters that the resolved utility deployment does not expose are discarded before
    /// the request is sent to the provider.
    /// </summary>
    public Dictionary<string, string> UtilityModelParameters { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the additional provider-specific properties applied to the completion request.
    /// </summary>
    public Dictionary<string, object> AdditionalProperties { get; } = new(StringComparer.OrdinalIgnoreCase);
}
