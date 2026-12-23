using System.Diagnostics;
using System.Runtime.CompilerServices;
using CrestApps.Core.AI.Capabilities;
using CrestApps.Core.AI.Clients;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Handlers;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Resilience;
using CrestApps.Core.AI.Services;
using CrestApps.Core.AI.Speech;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Templates.Services;
using Cysharp.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Orchestration;

/// <summary>
/// The default orchestrator implementation that uses a planning-driven approach
/// with scoped tool injection and progressive tool expansion.
/// </summary>
/// <remarks>
/// <para>When the number of available tools exceeds the <see cref="DefaultOrchestratorOptions.PlanningThreshold"/>,
/// the orchestrator runs a lightweight planning phase to identify required capabilities,
/// then scopes the tool set to only the most relevant tools.</para>
/// <para>For small tool sets (below the threshold), all configured tools are injected directly
/// without planning overhead, matching legacy behavior.</para>
/// </remarks>
public sealed class DefaultOrchestrator : IOrchestrator
{
    public const string OrchestratorName = "default";

    private readonly IAICompletionService _completionService;
    private readonly IAIClientFactory _aiClientFactory;
    private readonly ITemplateService _aiTemplateService;
    private readonly IAIDeploymentManager _deploymentManager;
    private readonly IAIDeploymentParameterApplier _parameterApplier;
    private readonly IToolRegistry _toolRegistry;
    private readonly ITextTokenizer _tokenizer;
    private readonly DefaultOrchestratorOptions _options;
    private readonly ILogger<DefaultOrchestrator> _logger;
    private ToolRelevanceScoper _scoper;

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultOrchestrator"/> class.
    /// </summary>
    /// <param name="completionService">The completion service.</param>
    /// <param name="aiClientFactory">The ai client factory.</param>
    /// <param name="aiTemplateService">The ai template service.</param>
    /// <param name="deploymentManager">The deployment manager.</param>
    /// <param name="toolRegistry">The tool registry.</param>
    /// <param name="tokenizer">The tokenizer.</param>
    /// <param name="options">The options.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="parameterApplier">The model parameter applier.</param>
    public DefaultOrchestrator(
        IAICompletionService completionService,
        IAIClientFactory aiClientFactory,
        ITemplateService aiTemplateService,
        IAIDeploymentManager deploymentManager,
        IToolRegistry toolRegistry,
        ITextTokenizer tokenizer,
        IOptions<DefaultOrchestratorOptions> options,
        ILogger<DefaultOrchestrator> logger,
        IAIDeploymentParameterApplier parameterApplier = null)
    {
        _completionService = completionService;
        _aiClientFactory = aiClientFactory;
        _aiTemplateService = aiTemplateService;
        _deploymentManager = deploymentManager;
        _parameterApplier = parameterApplier;
        _toolRegistry = toolRegistry;
        _tokenizer = tokenizer;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// Gets the name.
    /// </summary>
    public string Name => OrchestratorName;

    /// <summary>
    /// Executes streaming.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async IAsyncEnumerable<ChatResponseUpdate> ExecuteStreamingAsync(
        OrchestrationContext context,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(context.CompletionContext);

        // Get the full tool registry for this context.
        var allTools = await _toolRegistry.GetAllAsync(context.CompletionContext, cancellationToken);
        MergeDependencyToolNames(context);

        // Determine the total configured tool count.
        var profileToolCount = allTools.Count;

        IReadOnlyList<ToolRegistryEntry> scopedEntries;
        string toolsMode;

        if (profileToolCount <= _options.ScopingThreshold)
        {
            // Few tools: inject all directly (no scoping or planning overhead).
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    "Tool count ({ToolCount}) is within scoping threshold ({Threshold}). Passing all tools.",
                    profileToolCount, _options.ScopingThreshold);
            }

            scopedEntries = allTools;
            toolsMode = "all";
        }
        else
        {
            var hasMcpTools = allTools.Any(t => t.Source == ToolRegistryEntrySource.McpServer);

            if (hasMcpTools || profileToolCount > _options.PlanningThreshold)
            {
                // MCP tools present or very many tools: full LLM planning + scoping.
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(
                        "Tool count ({ToolCount}) with MCP={HasMcp}. Running planning phase.",
                        profileToolCount, hasMcpTools);
                }

                var plan = await PlanAsync(context, allTools, cancellationToken);
                scopedEntries = await ScopeToolsAsync(plan, context, allTools);
                toolsMode = "planned";

                // Add the plan as additional system context for the execution phase.
                if (!string.IsNullOrWhiteSpace(plan))
                {
                    var msg = context.CompletionContext.SystemMessage;

                    context.CompletionContext.SystemMessage = plan;

                    if (!string.IsNullOrWhiteSpace(msg))
                    {
                        context.CompletionContext.SystemMessage += '\n' + msg;
                    }
                }
            }
            else
            {
                // Medium tool count, no MCP: lightweight relevance scoping without LLM call.
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(
                        "Tool count ({ToolCount}) exceeds scoping threshold ({Threshold}). Scoping by relevance (no planner).",
                        profileToolCount, _options.ScopingThreshold);
                }

                scopedEntries = await ScopeToolsAsync(null, context, allTools);
                toolsMode = "relevance";
            }
        }

        // Derive ToolNames from entries (for logging/diagnostics) and store the
        // entries directly so the handler resolves tools via ToolFactory delegates.
        context.CompletionContext.ToolNames = scopedEntries.Select(e => e.Name).ToArray();
        context.CompletionContext.AdditionalProperties[FunctionInvocationAICompletionServiceHandler.ScopedEntriesKey] = scopedEntries;

        AITelemetry.ScopedTools.Record(scopedEntries.Count, new KeyValuePair<string, object>(AITelemetry.ToolsModeTag, toolsMode));
        Activity.Current?.SetTag(AITelemetry.ToolsModeTag, toolsMode);

        // Execute the completion with the scoped tool set.
        var chatDeployment = await ResolveChatDeploymentAsync(context);
        var executionMessages = GetExecutionMessages(context);
        var agentApprovals = BeginAgentApprovals(context.CompletionContext);

        await foreach (var chunk in _completionService.CompleteStreamingAsync(
            chatDeployment, executionMessages, context.CompletionContext, cancellationToken))
        {
            if (agentApprovals is null)
            {
                yield return chunk;

                continue;
            }

            // A call to an agent that paused for an approval has no result yet: the agent answers it when it resumes.
            var update = agentApprovals.RemovePausedResults(chunk);

            if (update is not null)
            {
                yield return update;
            }

            // An agent that continued has ended: the calls the person allowed that failed are shown as failed.
            foreach (var failedCall in agentApprovals.TakeFailedCalls())
            {
                yield return failedCall;
            }
        }

        if (agentApprovals is null)
        {
            yield break;
        }

        // An agent whose tool call needs a person's approval paused inside its tool call. The turn ends with the
        // approval requests, the way it does when one of the assistant's own tool calls needs an approval.
        foreach (var approvalRequest in agentApprovals.TakeApprovalRequests())
        {
            yield return approvalRequest;
        }
    }

    /// <summary>
    /// Lets the agents this turn calls ask a person to approve a tool call, when the turn can show the request: the
    /// turn is the assistant's own and not an agent's, it runs in an invocation scope, and its caller can ask.
    /// </summary>
    /// <param name="completionContext">The completion context of the turn.</param>
    /// <returns>The approvals of the invocation, or <see langword="null"/> when the turn cannot ask.</returns>
    private static AgentToolApprovals BeginAgentApprovals(AICompletionContext completionContext)
    {
        var invocation = AIInvocationScope.Current;

        if (invocation is null ||
            invocation.AgentInvocationDepth > 0 ||
            !completionContext.AdditionalProperties.TryGetValue(AICompletionContextKeys.ToolApprovalSupported, out var approvalValue) ||
            approvalValue is not true)
        {
            return null;
        }

        var approvals = AgentToolApprovals.GetOrAdd(invocation);

        approvals.AllowAsking();

        return approvals;
    }

    internal static void MergeDependencyToolNames(OrchestrationContext context)
    {
        if (!context.CompletionContext.AdditionalProperties.TryGetValue(AICompletionContextKeys.DependencyToolNames, out var dependencyToolNames) ||
            dependencyToolNames is not IEnumerable<string> names)
        {
            return;
        }

        foreach (var name in names)
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                context.MustIncludeTools.Add(name);
            }
        }
    }

    /// <summary>
    /// Whether a registry entry is a remote tool, whose name and description a remote server wrote: an MCP server's
    /// tool or an A2A agent's skill, by its source or its access subject.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <returns><see langword="true"/> for a remote tool.</returns>
    private static bool IsRemoteTool(ToolRegistryEntry entry)
    {
        return entry.Source is ToolRegistryEntrySource.McpServer or ToolRegistryEntrySource.A2AAgent ||
            entry.AccessSubject?.Type is AIToolAccessSubjectType.McpTool or AIToolAccessSubjectType.A2AAgent;
    }

    /// <summary>
    /// Runs the planning phase: a lightweight LLM call to identify required capabilities.
    /// Uses the utility model when configured, falling back to the default deployment.
    /// </summary>
    internal async Task<string> PlanAsync(
        OrchestrationContext context,
        IReadOnlyList<ToolRegistryEntry> availableTools,
        CancellationToken cancellationToken)
    {
        using var activity = CrestAppsTelemetry.ActivitySource.StartActivity("crestapps.orchestrate.plan");

        var startTimestamp = Stopwatch.GetTimestamp();
        var outcome = CrestAppsTelemetry.OutcomeOk;

        try
        {
            var arguments = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                // A remote server wrote the name and the description of its tools: they are cleaned, cut and marked as
                // untrusted data before they reach the planning prompt.
                ["tools"] = availableTools.Select(t => IsRemoteTool(t)
                    ? new
                    {
                        Name = RemoteToolText.LimitName(t.Name),
                        Description = RemoteToolText.MarkUntrusted(t.Description),
                        Source = t.Source.ToString(),
                    }
                    : new
                    {
                        t.Name,
                        t.Description,
                        Source = t.Source.ToString(),
                    }).ToList(),
            };

            var planningSystemPrompt = await _aiTemplateService.RenderAsync(AITemplateIds.TaskPlanning, arguments, cancellationToken);

            var chatClient = await GetUtilityChatClientAsync(context);

            string plan;

            if (chatClient != null)
            {
                // Use the utility model directly for the planning call.
                var messages = GetPlanningMessages(context);
                messages.Insert(0, new ChatMessage(ChatRole.System, planningSystemPrompt));

                var chatOptions = new ChatOptions
                {
                    Temperature = 0.1f,
                    MaxOutputTokens = 300,
                }.AddUsageTracking(context.CompletionContext, purpose: AIUsagePurposes.Planning);

                var response = await chatClient.GetResponseAsync(messages, chatOptions, cancellationToken);
                plan = response?.Text;
            }
            else
            {
                // Fall back to the completion service with the default model.
                var planningDeployment = await ResolveChatDeploymentAsync(context);

                var planningContext = new AICompletionContext
                {
                    ChatDeploymentName = context.CompletionContext.ChatDeploymentName,
                    DisableTools = true,
                    SystemMessage = planningSystemPrompt,
                    Temperature = 0.1f,
                    MaxTokens = 300,
                    UseCaching = false,
                };

                planningContext.AdditionalProperties[AICompletionContextKeys.UsagePurpose] = AIUsagePurposes.Planning;

                var response = await _completionService.CompleteAsync(
                    planningDeployment,
                    GetPlanningMessages(context),
                planningContext,
                cancellationToken);

                plan = response?.Messages?.FirstOrDefault(m => m.Role == ChatRole.Assistant)?.Text;
            }

            if (_logger.IsEnabled(LogLevel.Debug) && !string.IsNullOrWhiteSpace(plan))
            {
                _logger.LogDebug("Planning phase output: {Plan}", plan);
            }

            return plan;
        }
        catch (OperationCanceledException)
        {
            outcome = CrestAppsTelemetry.OutcomeCancelled;

            throw;
        }
        catch (Exception ex)
        {
            outcome = CrestAppsTelemetry.OutcomeError;
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message).AddException(ex);

            AILog.PlanningFailed(_logger, ex);

            return null;
        }
        finally
        {
            AITelemetry.PlanningDuration.Record(
                Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds,
                new KeyValuePair<string, object>(CrestAppsTelemetry.OutcomeTag, outcome));
        }
    }

    /// <summary>
    /// Scopes tools by matching a scoring text against the tool registry
    /// using the shared <see cref="ITextTokenizer"/> for consistent tokenization.
    /// Returns the actual <see cref="ToolRegistryEntry"/> instances so they flow
    /// directly to the handler without a lossy name-based round-trip.
    /// </summary>
    /// <remarks>
    /// <para>When a plan is provided (from the LLM planning phase), the plan text is used
    /// for scoring. When no plan is available (lightweight scoping mode), the user's
    /// message and recent conversation context are used instead.</para>
    /// <para>All tools (local, system, and MCP) are scored uniformly by relevance and
    /// the top-N are selected based on the configured budget. This ensures only the
    /// most relevant tools are included regardless of their source.</para>
    /// </remarks>
    internal Task<IReadOnlyList<ToolRegistryEntry>> ScopeToolsAsync(
        string plan,
        OrchestrationContext context,
        IReadOnlyList<ToolRegistryEntry> allTools)
    {
        // Score against the plan when the planner ran, otherwise against the user's message and the last reply.
        var scoringText = !string.IsNullOrWhiteSpace(plan)
            ? plan
            : BuildScoringContext(context);

        var scopedEntries = Scoper.Scope(scoringText, context.MustIncludeTools, allTools);

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Tool scoping selected {Count} tool(s) from {Total}: [{Tools}]",
                scopedEntries.Count, allTools.Count,
                string.Join(", ", scopedEntries.Select(e => e.Name)));
        }

        return Task.FromResult(scopedEntries);
    }

    // Built from the orchestrator's own tokenizer and options so the constructor stays as it is; the realtime
    // orchestrator receives the same type from DI.
    private ToolRelevanceScoper Scoper => _scoper ??= new ToolRelevanceScoper(_tokenizer, _options);

    /// <summary>
    /// Builds the message list for the planning phase by including recent conversation
    /// history (user and assistant text messages only) so the planner understands
    /// follow-up requests like "yes", "do it", or "also send a notification".
    /// </summary>
    private List<ChatMessage> GetPlanningMessages(OrchestrationContext context)
    {
        var messages = new List<ChatMessage>();

        if (context.ConversationHistory is { Count: > 0 })
        {
            // Take only user/assistant text messages from recent history.
            // Exclude tool call details to keep the planning call lightweight.
            var recentMessages = context.ConversationHistory
                .Where(m => m.Role == ChatRole.User || m.Role == ChatRole.Assistant)
                .Where(m => !string.IsNullOrEmpty(m.Text))
                .TakeLast(_options.PlanningHistoryMessageCount);

            messages.AddRange(recentMessages);
        }

        // Ensure the current user message is always included as the last message.
        if (messages.Count == 0 || messages[^1].Text != context.UserMessage)
        {
            messages.Add(new ChatMessage(ChatRole.User, context.UserMessage));
        }

        return messages;
    }

    /// <summary>
    /// Determines whether the history ends with a person's answer to a tool approval, which makes the run a resume.
    /// </summary>
    /// <param name="messages">The conversation history.</param>
    /// <returns><see langword="true"/> when the last message answers an approval.</returns>
#pragma warning disable MEAI001 // ToolApprovalResponseContent is a preview API of Microsoft.Extensions.AI.
    internal static bool IsApprovalResume(IReadOnlyList<ChatMessage> messages)
    {
        return messages.Count > 0 && messages[^1].Contents.Any(content => content is ToolApprovalResponseContent);
    }
#pragma warning restore MEAI001

    private static List<ChatMessage> GetExecutionMessages(OrchestrationContext context)
    {
        var messages = context.ConversationHistory?.ToList() ?? [];

        // A run that resumes after a person answered a tool approval ends with that answer. The history already holds
        // the user's message and the paused turn, so it goes to the model as it is.
        if (IsApprovalResume(messages))
        {
            return messages;
        }

        var currentUserMessage = new ChatMessage(ChatRole.User, context.UserMessage);

        if (messages.Count == 0)
        {
            messages.Add(currentUserMessage);

            return messages;
        }

        // Replace the last user message in history with the enriched version
        // that includes vision content. We match by position (last user message)
        // rather than text equality to avoid accidentally replacing a historical
        // message when the user sends the same text twice.
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i].Role != ChatRole.User)
            {
                continue;
            }

            messages[i] = currentUserMessage;

            return messages;
        }

        messages.Add(currentUserMessage);

        return messages;
    }

    /// <summary>
    /// Builds a scoring context from the user's current message and recent conversation
    /// history for lightweight token-based tool scoping (no LLM call).
    /// </summary>
    private static string BuildScoringContext(OrchestrationContext context)
    {
        using var sb = ZString.CreateStringBuilder();

        // Include the last assistant reply for context (e.g., "I created article X" -> "yes" makes sense).
        if (context.ConversationHistory is { Count: > 0 })
        {
            var lastAssistantMessage = context.ConversationHistory
                .LastOrDefault(m => m.Role == ChatRole.Assistant && !string.IsNullOrEmpty(m.Text));

            if (lastAssistantMessage is not null)
            {
                sb.AppendLine(lastAssistantMessage.Text);
            }
        }

        sb.Append(context.UserMessage);

        return sb.ToString();
    }

    /// <summary>
    /// Attempts to create a chat client using the utility deployment,
    /// falling back to the chat deployment if no utility deployment is configured.
    /// The client applies the model parameters selected for the utility deployment.
    /// Returns <c>null</c> if no deployment can be resolved.
    /// </summary>
    private async Task<IChatClient> GetUtilityChatClientAsync(OrchestrationContext context)
    {
        var deployment = await _deploymentManager.ResolveUtilityOrDefaultAsync(
            utilityDeploymentName: context.CompletionContext?.UtilityDeploymentName,
            chatDeploymentName: context.CompletionContext?.ChatDeploymentName);

        if (deployment == null)
        {
            return null;
        }

        var chatClient = await _aiClientFactory.CreateChatClientAsync(
            deployment,
            builder => builder
                .UseDefaultResilience()
                .UseModelParameters(_parameterApplier, deployment, context.CompletionContext, AIDeploymentParameterScope.Utility));

        if (chatClient == null)
        {
            return null;
        }

        return chatClient;
    }

    /// <summary>
    /// Resolves the chat deployment from the orchestration context.
    /// </summary>
    private async Task<AIDeployment> ResolveChatDeploymentAsync(OrchestrationContext context)
    {
        return await _deploymentManager.ResolveSlotAsync(
            AIDeploymentSlotNames.Chat,
            deploymentName: context.CompletionContext?.ChatDeploymentName)
            ?? throw new InvalidOperationException("Unable to resolve a chat deployment for the orchestration context.");
    }
}
