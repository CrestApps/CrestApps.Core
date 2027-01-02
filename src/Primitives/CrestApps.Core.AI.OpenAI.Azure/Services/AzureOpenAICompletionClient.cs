using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Azure.AI.OpenAI;
using CrestApps.Core.AI.Capabilities;
using CrestApps.Core.AI.Clients;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Connections;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.OpenAI.Azure.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Services;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Extensions;
using CrestApps.Core.Infrastructure;
using CrestApps.Core.Security;
using CrestApps.Core.Templates.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenAI.Chat;

namespace CrestApps.Core.AI.OpenAI.Azure.Services;

/// <summary>
/// Represents the azure Open AI Completion Client.
/// </summary>
public sealed partial class AzureOpenAICompletionClient : AICompletionServiceBase, IAICompletionClient
{
    private readonly IServiceProvider _serviceProvider;
    // The same id the AI pipeline gives every completion it logs as failed and turns into an empty answer.
    private static readonly EventId _completionFailedEventId = new(2001, "CompletionFailed");

    private readonly ILoggerFactory _loggerFactory;
    private readonly IEnumerable<IAICompletionServiceHandler> _completionServiceHandlers;
    private readonly IEnumerable<IAIProviderConnectionHandler> _connectionHandlers;
    private readonly DefaultAIOptions _defaultOptions;
    private readonly IAIProviderConnectionStore _connectionStore;
    private readonly ICredentialReader _credentialReader;
    private readonly AzureClientOptions _azureClientOptions;
    private readonly IAIClientFactory _clientFactory;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly AIProviderClientCache _clientCache;
    private readonly ILogger<AzureOpenAICompletionClient> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureOpenAICompletionClient"/> class.
    /// </summary>
    /// <param name="serviceProvider">The service provider.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <param name="completionServiceHandlers">The completion service handlers.</param>
    /// <param name="connectionHandlers">The connection handlers.</param>
    /// <param name="defaultOptions">The default options.</param>
    /// <param name="aiTemplateService">The ai template service.</param>
    /// <param name="deploymentManager">The deployment manager.</param>
    /// <param name="connectionStore">The connection store.</param>
    /// <param name="credentialReader">The reader of the API key a deployment with its own connection uses.</param>
    /// <param name="azureClientOptions">The azure client options.</param>
    /// <param name="clientFactory">The AI client factory, used for requests that go to the Responses API.</param>
    /// <param name="httpClientFactory">The factory of the <see cref="AzureOpenAIConstants.HttpClientName"/> client the SDK client sends its requests through.</param>
    /// <param name="clientCache">The cache that holds the SDK clients this container has built.</param>
    public AzureOpenAICompletionClient(
        IServiceProvider serviceProvider,
        ILoggerFactory loggerFactory,
        IEnumerable<IAICompletionServiceHandler> completionServiceHandlers,
        IEnumerable<IAIProviderConnectionHandler> connectionHandlers,
        DefaultAIOptions defaultOptions,
        ITemplateService aiTemplateService,
        IAIDeploymentManager deploymentManager,
        IAIProviderConnectionStore connectionStore,
        ICredentialReader credentialReader,
        IOptionsSnapshot<AzureClientOptions> azureClientOptions,
        IAIClientFactory clientFactory,
        IHttpClientFactory httpClientFactory,
        AIProviderClientCache clientCache)
        : base(aiTemplateService, deploymentManager)
    {
        _serviceProvider = serviceProvider;
        _loggerFactory = loggerFactory;
        _completionServiceHandlers = completionServiceHandlers;
        _connectionHandlers = connectionHandlers;
        _defaultOptions = defaultOptions;
        _connectionStore = connectionStore;
        _credentialReader = credentialReader;
        _azureClientOptions = azureClientOptions.Value;
        _clientFactory = clientFactory;
        _httpClientFactory = httpClientFactory;
        _clientCache = clientCache;
        _logger = loggerFactory.CreateLogger<AzureOpenAICompletionClient>();
    }

    /// <summary>
    /// Gets the client Name.
    /// </summary>
    public string ClientName
    {
        get
        {
            return AzureOpenAIConstants.ClientName;
        }
    }

    /// <summary>
    /// Completes the operation.
    /// </summary>
    /// <param name="messages">The messages.</param>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<Microsoft.Extensions.AI.ChatResponse> CompleteAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, AICompletionContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(context);

        var (deployment, connectionProperties) = await ResolveChatConfigurationAsync(context.ChatDeploymentName);
        if (deployment == null || connectionProperties == null)
        {
            return null;
        }

        if (string.IsNullOrEmpty(deployment.ModelName))
        {
            _logger.LogWarning("Unable to chat. Unable to find a deployment name '{DeploymentName}' or the default deployment", context.ChatDeploymentName);

            return null;
        }

        var requestOptions = await ResolveRequestOptionsAsync(context, deployment, isStreaming: false);

        if (UseResponsesApi(connectionProperties, requestOptions))
        {
            return await CompleteWithResponsesApiAsync(messages, context, deployment, connectionProperties, requestOptions, cancellationToken);
        }

        // The messages may be enumerable only once: the conversion reads them, and the last two are kept for the
        // approval requests and answers a resumed run ends with.
        var previousMessage = default(Microsoft.Extensions.AI.ChatMessage);
        var lastMessage = default(Microsoft.Extensions.AI.ChatMessage);
        var azureMessages = AzureOpenAIChatMessageConverter.Convert(
            TrackLast(messages, message =>
            {
                previousMessage = lastMessage;
                lastMessage = message;
            }),
            context.PastMessagesCount);
        var prompts = GetPrompts(context, azureMessages);
        var connectionName = deployment.ConnectionName;
        var azureClient = GetChatClient(connectionProperties);
        var chatClient = azureClient.GetChatClient(deployment.ModelName);
        var functions = requestOptions.Functions;
        var chatOptions = GetOptions(context, functions, requestOptions.ResolvedOptions);
        var systemFunctions = await ConfigureOptionsAsync(chatOptions, context, prompts);
        var allFunctions = systemFunctions.Count > 0 ? functions.Concat(systemFunctions) : functions;
        try
        {
            // This loop follows the streaming one, which a streaming request falls back to when the deployment cannot
            // stream: a run that resumes after a person answered tool approvals runs the approved calls first, a call
            // to a tool that needs an approval pauses the request instead of running, and a round of tool calls can end
            // the turn. The calls and results of those rounds are returned, so the caller sees them.
            var toolMessages = new List<Microsoft.Extensions.AI.ChatMessage>();

            foreach (var resumedUpdate in await ProcessApprovalResponsesAsync(previousMessage, lastMessage, prompts, allFunctions))
            {
                toolMessages.Add(new Microsoft.Extensions.AI.ChatMessage(resumedUpdate.Role ?? Microsoft.Extensions.AI.ChatRole.Assistant, resumedUpdate.Contents));
            }

            if (AIToolLoop.ShouldEndTurn(AIInvocationScope.Current))
            {
                return new Microsoft.Extensions.AI.ChatResponse(toolMessages);
            }

            var stopwatch = Stopwatch.StartNew();
            var data = await chatClient.CompleteChatAsync(prompts, chatOptions, cancellationToken);
            if (data is null)
            {
                return null;
            }

            stopwatch.Stop();

            // Every round trip is a billed request, including the ones that only asked for tool calls, so each is
            // recorded on its own. The response reports the usage of all of them together.
            await RecordUsageAsync(context, connectionName, deployment.ModelName, data.Value.Model, data.Value.Id, AzureOpenAIUsage.ToUsageDetails(data.Value.Usage), stopwatch.Elapsed.TotalMilliseconds, false, cancellationToken);
            var usage = AzureOpenAIUsage.ToUsageDetails(data.Value.Usage);
            var iterations = 0;
            while (data.Value.FinishReason == ChatFinishReason.ToolCalls && iterations < _defaultOptions.MaximumIterationsPerRequest)
            {
                // A call to a tool that needs a person's approval pauses the request: the caller gets approval
                // requests instead of results and resumes with the answers. The tool does not run.
                // A call the gate would refuse is not shown to a person: it is refused without an approval.
                var (refusedCalls, summaries) = await CheckCallsAsync(data.Value.ToolCalls, allFunctions, cancellationToken);

                if (RequiresApproval(data.Value.ToolCalls, allFunctions, refusedCalls))
                {
                    toolMessages.Add(CreateApprovalRequestMessage(data.Value.ToolCalls, allFunctions, refusedCalls, summaries));

                    return CreateToolTurnResponse(toolMessages, data.Value, usage);
                }

                var toolResults = await ProcessToolCallsAsync(prompts, data.Value.ToolCalls, allFunctions, refusedCalls);

                // A tool can end the turn after its round, for example an agent that paused for an approval; the model
                // is not asked again.
                if (AIToolLoop.ShouldEndTurn(AIInvocationScope.Current))
                {
                    toolMessages.Add(new Microsoft.Extensions.AI.ChatMessage(
                        Microsoft.Extensions.AI.ChatRole.Assistant,
                        data.Value.ToolCalls.Select(call => (Microsoft.Extensions.AI.AIContent)ToFunctionCallContent(call)).ToList()));
                    toolMessages.Add(new Microsoft.Extensions.AI.ChatMessage(
                        Microsoft.Extensions.AI.ChatRole.Tool,
                        toolResults));

                    return CreateToolTurnResponse(toolMessages, data.Value, usage);
                }

                // Create a new chat option that excludes references to data sources to address the limitations in Azure OpenAI.
                stopwatch.Restart();
                data = await chatClient.CompleteChatAsync(prompts, GetOptions(context, allFunctions, requestOptions.ResolvedOptions), cancellationToken);
                stopwatch.Stop();
                await RecordUsageAsync(context, connectionName, deployment.ModelName, data.Value.Model, data.Value.Id, AzureOpenAIUsage.ToUsageDetails(data.Value.Usage), stopwatch.Elapsed.TotalMilliseconds, false, cancellationToken);
                usage = AzureOpenAIUsage.Add(usage, data.Value.Usage);
                iterations++;
            }

            var role = new Microsoft.Extensions.AI.ChatRole(data.Value.Role.ToString().ToLowerInvariant());

            // The calls of a resumed run come first, so the caller sees them before the answer.
            var choices = new List<Microsoft.Extensions.AI.ChatMessage>(toolMessages);
            foreach (var choice in data.Value.Content)
            {
                choices.Add(new Microsoft.Extensions.AI.ChatMessage(role, choice.Text));
            }

            // Notify the user when the maximum iteration limit was reached while the model still wanted to make tool calls.
            if (iterations >= _defaultOptions.MaximumIterationsPerRequest && data.Value.FinishReason == ChatFinishReason.ToolCalls)
            {
                choices.Add(new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.Assistant, "\n\n?? The operation reached the maximum number of tool-call iterations and may be incomplete. " + "Please try again or break the task into smaller steps."));
            }

            var result = new Microsoft.Extensions.AI.ChatResponse(choices)
            {
                ResponseId = data.Value.Id,
                CreatedAt = data.Value.CreatedAt,
                ModelId = data.Value.Model,
                FinishReason = new Microsoft.Extensions.AI.ChatFinishReason(data.Value.FinishReason.ToString()),
                Usage = usage,
            };

            return result;
        }
        catch (OperationCanceledException)
        {
            // Never swallow cancellation. Returning null here would make a cancelled request look like
            // an empty completion, and it would also end a suppressed streaming fallback silently
            // instead of propagating the cancellation like a normal streaming request.
            throw;
        }
        catch (Exception ex)
        {
            LogCompletionFailure(ex, deployment, connectionProperties);
        }

        return null;
    }

    /// <summary>
    /// Completes streaming.
    /// </summary>
    /// <param name="messages">The messages.</param>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async IAsyncEnumerable<Microsoft.Extensions.AI.ChatResponseUpdate> CompleteStreamingAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, AICompletionContext context, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(context);

        var (deployment, connection) = await ResolveChatConfigurationAsync(context.ChatDeploymentName);
        if (deployment == null || connection == null)
        {
            yield break;
        }

        if (string.IsNullOrEmpty(deployment.ModelName))
        {
            _logger.LogWarning("Unable to chat. Unable to find a deployment name '{DeploymentName}' or the default deployment", context.ChatDeploymentName);
            yield break;
        }

        if (ShouldSuppressStreaming(deployment))
        {
            // The deployment is not trained to stream, so complete the request without streaming and
            // replay the single response as streaming updates. This mirrors the enforcement performed
            // by CapabilityEnforcingChatClient on the client-factory path.
            _logger.LogWarning(
                "Deployment '{Deployment}' does not declare the '{Feature}' feature. The streaming request was completed as a single non-streaming response.",
                deployment.ModelName, AIDeploymentFeatureNames.Streaming);

            var bufferedResponse = await CompleteAsync(messages, context, cancellationToken);

            if (bufferedResponse is not null)
            {
                foreach (var update in bufferedResponse.ToChatResponseUpdates())
                {
                    yield return update;
                }
            }

            yield break;
        }

        var requestOptions = await ResolveRequestOptionsAsync(context, deployment, isStreaming: true);

        if (UseResponsesApi(connection, requestOptions))
        {
            await foreach (var update in CompleteStreamingWithResponsesApiAsync(messages, context, deployment, connection, requestOptions, cancellationToken))
            {
                yield return update;
            }

            yield break;
        }

        // The messages may be enumerable only once: the conversion reads them, and the last two are kept for the
        // approval requests and answers a resumed run ends with.
        var previousMessage = default(Microsoft.Extensions.AI.ChatMessage);
        var lastMessage = default(Microsoft.Extensions.AI.ChatMessage);
        var azureMessages = AzureOpenAIChatMessageConverter.Convert(
            TrackLast(messages, message =>
            {
                previousMessage = lastMessage;
                lastMessage = message;
            }),
            context.PastMessagesCount);
        var connectionName = deployment.ConnectionName;
        var azureClient = GetChatClient(connection);
        var chatClient = azureClient.GetChatClient(deployment.ModelName);
        var functions = requestOptions.Functions;
        var chatOptions = GetOptions(context, functions, requestOptions.ResolvedOptions, requestOptions.Declarations);
        ChatCompletionOptions subSequenceContext = null;
        var prompts = GetPrompts(context, azureMessages);
        var systemFunctions = await ConfigureOptionsAsync(chatOptions, context, prompts);
        var allFunctions = systemFunctions.Count > 0 ? functions.Concat(systemFunctions) : functions;

        // This loop takes the messages the user sends while it works, the way TurnSteeringChatClient does for the
        // function-invoking chat client. The prompts are its own from round to round, so a message is added once.
        var steering = allFunctions.Any() || requestOptions.Declarations.Count > 0
            ? TurnSteering.TryClaim(chatOptions)
            : null;
        var hasToolResults = false;

        // A run that resumes after a person answered tool approvals runs the approved calls (and records the
        // rejected ones) first, the way the function-invoking chat client does.
        foreach (var resumedUpdate in await ProcessApprovalResponsesAsync(previousMessage, lastMessage, prompts, allFunctions))
        {
            hasToolResults = true;

            yield return resumedUpdate;
        }

        // An approved call can end the turn: an agent that was called again with a person's answer can pause for
        // another approval, or a tool can open another page. The model is not asked again.
        if (AIToolLoop.ShouldEndTurn(AIInvocationScope.Current))
        {
            yield break;
        }

        var accumulatedToolCalls = new StreamingToolCallAccumulator();
        var iterations = 0;
        var stopwatch = Stopwatch.StartNew();
        var startTimestamp = Stopwatch.GetTimestamp();
        var receivedText = false;
        Microsoft.Extensions.AI.UsageDetails usage = null;
        string responseId = null;
        string modelId = null;

        while (iterations <= _defaultOptions.MaximumIterationsPerRequest)
        {
            var hasToolCalls = false;

            if (steering is not null && hasToolResults)
            {
                var round = await steering.StartRoundAsync();

                if (round.EndsTurn)
                {
                    yield break;
                }

                prompts.AddRange(round.Messages.Select(message => new UserChatMessage(message.ModelText)));
            }

            // Enumerated by hand rather than with `await foreach` so the call into the provider sits in a
            // try block: a yield cannot appear inside one, and without it a failed request leaves no record
            // of which deployment and endpoint produced it.
            await using var updates = chatClient
                .CompleteChatStreamingAsync(prompts, chatOptions, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);

            while (true)
            {
                try
                {
                    if (!await updates.MoveNextAsync())
                    {
                        break;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogCompletionFailure(ex, deployment, connection);

                    throw;
                }

                var update = updates.Current;

                // Accumulate tool call updates as they arrive.
                foreach (var toolCallUpdate in update.ToolCallUpdates)
                {
                    accumulatedToolCalls.Append(toolCallUpdate);
                }

                if (update.FinishReason == ChatFinishReason.ToolCalls)
                {
                    // Convert accumulated tool call data to ChatToolCall objects.
                    var toolCalls = accumulatedToolCalls.BuildToolCalls();

                    // The caller sees each call and each result, as with the function-invoking chat client.
                    yield return new Microsoft.Extensions.AI.ChatResponseUpdate(
                        Microsoft.Extensions.AI.ChatRole.Assistant,
                        toolCalls.Select(call => (Microsoft.Extensions.AI.AIContent)ToFunctionCallContent(call)).ToList())
                    {
                        ResponseId = update.CompletionId,
                        ModelId = update.Model,
                    };

                    // A call to a tool the client runs itself ends the request: the client answers it next time.
                    if (toolCalls.Any(call => requestOptions.Declarations.Any(declaration => declaration.Name == call.FunctionName)))
                    {
                        usage = AzureOpenAIUsage.Add(usage, update.Usage);
                        while (await updates.MoveNextAsync())
                        {
                            usage = AzureOpenAIUsage.Add(usage, updates.Current.Usage);
                        }

                        responseId ??= update.CompletionId;
                        modelId ??= update.Model;
                        hasToolCalls = false;
                        break;
                    }

                    // A call to a tool that needs a person's approval pauses the request: the caller gets approval
                    // requests instead of results and resumes with the answers.
                    // A call the gate would refuse is not shown to a person: it is refused without an approval.
                    var (refusedCalls, summaries) = await CheckCallsAsync(toolCalls, allFunctions, cancellationToken);

                    if (RequiresApproval(toolCalls, allFunctions, refusedCalls))
                    {
                        yield return new Microsoft.Extensions.AI.ChatResponseUpdate(
                            Microsoft.Extensions.AI.ChatRole.Assistant,
                            CreateApprovalRequests(toolCalls, allFunctions, refusedCalls, summaries))
                        {
                            ResponseId = update.CompletionId,
                            ModelId = update.Model,
                        };

                        usage = AzureOpenAIUsage.Add(usage, update.Usage);
                        while (await updates.MoveNextAsync())
                        {
                            usage = AzureOpenAIUsage.Add(usage, updates.Current.Usage);
                        }

                        responseId ??= update.CompletionId;
                        modelId ??= update.Model;
                        hasToolCalls = false;
                        break;
                    }

                    var toolResults = await ProcessToolCallsAsync(prompts, toolCalls, allFunctions, refusedCalls);

                    hasToolResults = true;

                    yield return new Microsoft.Extensions.AI.ChatResponseUpdate(
                        Microsoft.Extensions.AI.ChatRole.Tool,
                        toolResults)
                    {
                        ResponseId = update.CompletionId,
                        ModelId = update.Model,
                    };

                    // Clear accumulated tool calls for the next iteration.
                    accumulatedToolCalls.Clear();
                    // Create a new chat option that excludes references to data sources to address the limitations in Azure OpenAI.
                    chatOptions = subSequenceContext ??= GetOptions(context, allFunctions, requestOptions.ResolvedOptions, requestOptions.Declarations);

                    // A tool can end the turn after its round, for example after it opened another page, or an agent that
                    // paused because a tool call it made waits for a person's approval; the model is not asked again.
                    hasToolCalls = !AIToolLoop.ShouldEndTurn(AIInvocationScope.Current);

                    // The round trip that asked for tool calls is a billed request too, and its usage arrives in a
                    // final update after the finish reason, so read the rest of the stream and record it on its own
                    // before starting the next one.
                    usage = AzureOpenAIUsage.Add(usage, update.Usage);
                    while (await updates.MoveNextAsync())
                    {
                        usage = AzureOpenAIUsage.Add(usage, updates.Current.Usage);
                    }

                    stopwatch.Stop();
                    await RecordUsageAsync(context, connectionName, deployment.ModelName, update.Model, update.CompletionId, usage, stopwatch.Elapsed.TotalMilliseconds, true, cancellationToken);
                    usage = null;
                    responseId = null;
                    modelId = null;
                    stopwatch.Restart();

                    iterations++;
                    break;
                }
                else
                {
                    var result = CreateStreamingResponseUpdate(update);

                    if (!receivedText && !string.IsNullOrEmpty(result.Text))
                    {
                        receivedText = true;

                        AITelemetry.CompletionTimeToFirstToken.Record(
                            Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds,
                            new KeyValuePair<string, object>(AITelemetry.ClientTag, ClientName));
                    }

                    responseId ??= result.ResponseId;
                    modelId ??= result.ModelId;
                    usage = AzureOpenAIUsage.Add(usage, update.Usage);

                    yield return result;
                }
            }

            if (!hasToolCalls)
            {
                break;
            }
        }

        stopwatch.Stop();
        await RecordUsageAsync(context, connectionName, deployment.ModelName, modelId, responseId, usage, stopwatch.Elapsed.TotalMilliseconds, true, cancellationToken);
        // Notify the user when the maximum iteration limit was reached while the model still wanted to make tool calls.
        if (iterations > _defaultOptions.MaximumIterationsPerRequest)
        {
            yield return new Microsoft.Extensions.AI.ChatResponseUpdate
            {
                Contents = [new Microsoft.Extensions.AI.TextContent("""
                    The operation reached the maximum number of tool-call iterations and may be incomplete.
                    Please try again or break the task into smaller steps.
                    """)],
            };
        }
    }

    /// <summary>
    /// Converts one Azure streaming update into the framework streaming update shape.
    /// </summary>
    /// <param name="update">The Azure streaming update.</param>
    /// <returns>The framework streaming update.</returns>
    internal static Microsoft.Extensions.AI.ChatResponseUpdate CreateStreamingResponseUpdate(StreamingChatCompletionUpdate update)
    {
        var contentUpdate = update.ContentUpdate;
        var contents = new List<Microsoft.Extensions.AI.AIContent>(contentUpdate.Count);

        foreach (var content in contentUpdate)
        {
            contents.Add(new Microsoft.Extensions.AI.TextContent(content.Text));
        }

        var result = new Microsoft.Extensions.AI.ChatResponseUpdate
        {
            ResponseId = update.CompletionId,
            CreatedAt = update.CreatedAt,
            ModelId = update.Model,
            Contents = contents,
        };

        if (update.FinishReason is not null)
        {
            result.FinishReason = new Microsoft.Extensions.AI.ChatFinishReason(update.FinishReason?.ToString());
        }

        if (update.Role is not null)
        {
            result.Role = new Microsoft.Extensions.AI.ChatRole(update.Role.ToString().ToLowerInvariant());
        }

        return result;
    }

    private async Task<List<Microsoft.Extensions.AI.AIContent>> ProcessToolCallsAsync(
        List<ChatMessage> prompts,
        IEnumerable<ChatToolCall> toolCalls,
        IEnumerable<Microsoft.Extensions.AI.AIFunction> functions,
        HashSet<string> refusedCalls = null)
    {
        var results = new List<Microsoft.Extensions.AI.AIContent>();

        if (toolCalls is null || !toolCalls.Any())
        {
            return results;
        }

        prompts.Add(ChatMessage.CreateAssistantMessage(toolCalls));
        var toolMessageStart = prompts.Count;
        var failedCallIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var toolCall in toolCalls)
        {
            // A call the gate refused before anyone was asked was audited then: it is answered without running it.
            if (refusedCalls?.Contains(toolCall.Id) == true)
            {
                prompts.Add(new ToolChatMessage(toolCall.Id, ToolApprovalRequests.RefusedReason));
                failedCallIds.Add(toolCall.Id);

                continue;
            }

            if (!await InvokeToolCallAsync(prompts, toolCall, functions))
            {
                failedCallIds.Add(toolCall.Id);
            }
        }

        for (var index = toolMessageStart; index < prompts.Count; index++)
        {
            if (prompts[index] is ToolChatMessage toolMessage)
            {
                results.Add(CreateToolResult(
                    toolMessage.ToolCallId,
                    string.Concat(toolMessage.Content.Select(part => part.Text)),
                    failedCallIds.Contains(toolMessage.ToolCallId)));
            }
        }

        return results;
    }

    /// <summary>
    /// Creates the result of a tool call, marked when the call failed, so the chat shows it as failed.
    /// </summary>
    /// <param name="callId">The id of the call.</param>
    /// <param name="result">The text of the result.</param>
    /// <param name="failed">Whether the call failed.</param>
    /// <returns>The result.</returns>
    private static Microsoft.Extensions.AI.FunctionResultContent CreateToolResult(string callId, string result, bool failed)
    {
        var content = new Microsoft.Extensions.AI.FunctionResultContent(callId, result);

        return failed
            ? ToolCallFailures.Mark(content)
            : content;
    }

    /// <summary>
    /// Runs one tool call and adds its result, or the error, to the prompts as a tool message.
    /// </summary>
    /// <param name="prompts">The prompts of the request.</param>
    /// <param name="toolCall">The tool call.</param>
    /// <param name="functions">The functions the request offers.</param>
    /// <returns><see langword="true"/> when the tool ran and reported no failure.</returns>
    private async Task<bool> InvokeToolCallAsync(List<ChatMessage> prompts, ChatToolCall toolCall, IEnumerable<Microsoft.Extensions.AI.AIFunction> functions)
    {
        var function = functions.FirstOrDefault(x => x.Name == toolCall.FunctionName);
        if (function is null)
        {
            prompts.Add(new ToolChatMessage(toolCall.Id, JsonSerializer.Serialize(new { error = $"Function '{toolCall.FunctionName}' not found." })));

            return false;
        }

        Microsoft.Extensions.AI.AIFunctionArguments arguments;
        try
        {
            arguments = toolCall.FunctionArguments.ToObjectFromJson<Microsoft.Extensions.AI.AIFunctionArguments>();
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to parse arguments for tool call '{FunctionName}'. The model may have generated malformed JSON.", toolCall.FunctionName);
            // Detect truncation: "end of data" in the message indicates the model's output
            // was cut off (hit the output token limit) rather than being structurally wrong.
            var errorMessage = ex.Message.Contains("end of data", StringComparison.OrdinalIgnoreCase) ? """
The function arguments were truncated because the response exceeded the output token limit.
Please significantly reduce the size of the arguments. For content creation, use much shorter text,
omit optional fields, or split the operation into multiple smaller calls.
""" : "Invalid JSON in function arguments. Please fix the JSON structure and try again.";
            prompts.Add(new ToolChatMessage(toolCall.Id, JsonSerializer.Serialize(new { error = errorMessage })));

            return false;
        }

        arguments.Services = _serviceProvider;

        // This loop has no function invocation context, so a tool that must know which call it answers (an agent
        // that can pause for an approval) reads the id from here.
        arguments.Context = new Dictionary<object, object>
        {
            [AIToolInvocation.CallIdContextKey] = toolCall.Id,
        };

        try
        {
            var outcome = await AIToolInvocation.InvokeWithOutcomeAsync(function, arguments);
            var result = outcome.Result;
            if (result is string str)
            {
                prompts.Add(new ToolChatMessage(toolCall.Id, str));
            }
            else if (result is JsonElement element)
            {
                prompts.Add(new ToolChatMessage(toolCall.Id, element.ToString()));
            }
            else
            {
                var resultJson = JsonSerializer.Serialize(result);
                prompts.Add(new ToolChatMessage(toolCall.Id, resultJson));
            }

            return !outcome.Failed;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error invoking function '{FunctionName}'.", toolCall.FunctionName);
            prompts.Add(new ToolChatMessage(toolCall.Id, JsonSerializer.Serialize(new { error = "Error invoking function." })));

            return false;
        }
    }

    /// <summary>
    /// Runs the tool calls a person approved, and records the ones they rejected, when the messages end with the
    /// answers to tool approvals: adds the calls and their results to the prompts, and returns them as updates. An
    /// approval the run gave itself to a call that needed none when its round paused is rejected first when the call's
    /// tool requires an approval by now (see <see cref="ToolApprovalRequests.RejectApprovalsThatNowNeedAPerson"/>).
    /// </summary>
    /// <param name="previous">The framework message before the last one, which holds the approval requests.</param>
    /// <param name="last">The last framework message of the request.</param>
    /// <param name="prompts">The prompts of the request.</param>
    /// <param name="functions">The functions the request offers.</param>
    /// <returns>The updates for the calls and their results, or none.</returns>
#pragma warning disable MEAI001 // Tool approvals are a preview API of Microsoft.Extensions.AI.
    private async Task<List<Microsoft.Extensions.AI.ChatResponseUpdate>> ProcessApprovalResponsesAsync(
        Microsoft.Extensions.AI.ChatMessage previous,
        Microsoft.Extensions.AI.ChatMessage last,
        List<ChatMessage> prompts,
        IEnumerable<Microsoft.Extensions.AI.AIFunction> functions)
    {
        var updates = new List<Microsoft.Extensions.AI.ChatResponseUpdate>();

        if (last is null)
        {
            return updates;
        }

        ToolApprovalRequests.RejectApprovalsThatNowNeedAPerson([previous, last], functions);

        var responses = last.Contents
            .OfType<Microsoft.Extensions.AI.ToolApprovalResponseContent>()
            .Where(response => response.ToolCall is Microsoft.Extensions.AI.FunctionCallContent)
            .ToList();

        if (responses.Count == 0)
        {
            return updates;
        }

        var toolCalls = responses
            .Select(response => (Microsoft.Extensions.AI.FunctionCallContent)response.ToolCall)
            .Select(call => ChatToolCall.CreateFunctionToolCall(
                call.CallId,
                call.Name,
                BinaryData.FromString(JsonSerializer.Serialize(call.Arguments ?? new Dictionary<string, object>(), Microsoft.Extensions.AI.AIJsonUtilities.DefaultOptions))))
            .ToList();

        prompts.Add(ChatMessage.CreateAssistantMessage(toolCalls));

        var results = new List<Microsoft.Extensions.AI.AIContent>();

        for (var index = 0; index < responses.Count; index++)
        {
            var toolCall = toolCalls[index];

            if (!responses[index].Approved)
            {
                const string rejectedByTheApprover = "Tool call invocation was rejected by the approver and must not be retried.";

                // A rejection that gives a reason (a call whose tool requires an approval by now) tells the model why.
                var rejected = string.IsNullOrWhiteSpace(responses[index].Reason)
                    ? rejectedByTheApprover
                    : responses[index].Reason;

                prompts.Add(new ToolChatMessage(toolCall.Id, rejected));
                results.Add(CreateToolResult(toolCall.Id, rejected, failed: true));

                continue;
            }

            var before = prompts.Count;
            var succeeded = await InvokeToolCallAsync(prompts, toolCall, functions);

            var result = prompts.Count > before && prompts[^1] is ToolChatMessage toolMessage
                ? string.Concat(toolMessage.Content.Select(part => part.Text))
                : string.Empty;

            results.Add(CreateToolResult(toolCall.Id, result, failed: !succeeded));
        }

        updates.Add(new Microsoft.Extensions.AI.ChatResponseUpdate(
            Microsoft.Extensions.AI.ChatRole.Assistant,
            responses.Select(response => (Microsoft.Extensions.AI.AIContent)response.ToolCall).ToList()));
        updates.Add(new Microsoft.Extensions.AI.ChatResponseUpdate(Microsoft.Extensions.AI.ChatRole.Tool, results));

        return updates;
    }

    /// <summary>
    /// Passes the messages through, telling <paramref name="onMessage"/> about each, so a sequence that can be read
    /// only once is still read once.
    /// </summary>
    /// <param name="messages">The messages.</param>
    /// <param name="onMessage">Called with each message as it is read.</param>
    /// <returns>The same messages.</returns>
    private static IEnumerable<Microsoft.Extensions.AI.ChatMessage> TrackLast(
        IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
        Action<Microsoft.Extensions.AI.ChatMessage> onMessage)
    {
        foreach (var message in messages)
        {
            onMessage(message);

            yield return message;
        }
    }

    /// <summary>
    /// Determines whether one of the tool calls is to a tool that needs a person's approval, leaving out the calls the
    /// gate refuses: those are never shown to a person.
    /// </summary>
    /// <param name="toolCalls">The tool calls.</param>
    /// <param name="functions">The functions the request offers.</param>
    /// <param name="refusedCalls">The ids of the calls the gate refuses, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when a call needs an approval.</returns>
    private static bool RequiresApproval(IEnumerable<ChatToolCall> toolCalls, IEnumerable<Microsoft.Extensions.AI.AIFunction> functions, HashSet<string> refusedCalls = null)
    {
        return toolCalls.Any(call => refusedCalls?.Contains(call.Id) != true && NeedsApproval(call, functions));
    }

    private static bool NeedsApproval(ChatToolCall call, IEnumerable<Microsoft.Extensions.AI.AIFunction> functions)
    {
        return functions.FirstOrDefault(function => function.Name == call.FunctionName)
            ?.GetService<Microsoft.Extensions.AI.ApprovalRequiredAIFunction>() is not null;
    }

    /// <summary>
    /// Checks the calls of a round that need a person's approval, as the approval check of the function-invoking chat
    /// client does (see <c>UseToolApprovalAccessCheck</c>): gets the ones the gate would refuse, so a person is never
    /// asked to allow a call that is refused after the approval, and the sentences the tools of the others write for the
    /// person. Each refusal is audited here.
    /// </summary>
    /// <param name="toolCalls">The tool calls.</param>
    /// <param name="functions">The functions the request offers.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The ids of the refused calls and the sentences by the id of their call, each <see langword="null"/> when there is none.</returns>
    private async Task<(HashSet<string> RefusedCalls, Dictionary<string, ToolApprovalSummary> Summaries)> CheckCallsAsync(
        IEnumerable<ChatToolCall> toolCalls,
        IEnumerable<Microsoft.Extensions.AI.AIFunction> functions,
        CancellationToken cancellationToken)
    {
        HashSet<string> refused = null;
        Dictionary<string, ToolApprovalSummary> summaries = null;

        foreach (var call in toolCalls)
        {
            if (!NeedsApproval(call, functions))
            {
                continue;
            }

            var (isRefused, summary) = await ToolApprovalAccessCheckChatClient.CheckAsync(_serviceProvider, ToFunctionCallContent(call), functions, cancellationToken);

            if (isRefused)
            {
                (refused ??= new HashSet<string>(StringComparer.Ordinal)).Add(call.Id);
            }
            else if (summary is not null)
            {
                (summaries ??= new Dictionary<string, ToolApprovalSummary>(StringComparer.Ordinal))[call.Id] = summary;
            }
        }

        return (refused, summaries);
    }

    /// <summary>
    /// Creates the approval requests for a round of tool calls that waits for a person: one for each call, as the
    /// function-invoking chat client asks for them, so a resumed run answers them the same way. A call to a function
    /// that requires no approval is marked (see <see cref="ToolApprovalRequests"/>), so the person is not asked about it.
    /// </summary>
    /// <param name="toolCalls">The tool calls.</param>
    /// <param name="functions">The functions the request offers.</param>
    /// <param name="refusedCalls">The ids of the calls the gate refuses, or <see langword="null"/>.</param>
    /// <param name="summaries">The sentences the tools wrote for the person, by the id of their call, or <see langword="null"/>.</param>
    /// <returns>The approval requests.</returns>
    private static List<Microsoft.Extensions.AI.AIContent> CreateApprovalRequests(
        IEnumerable<ChatToolCall> toolCalls,
        IEnumerable<Microsoft.Extensions.AI.AIFunction> functions,
        HashSet<string> refusedCalls = null,
        Dictionary<string, ToolApprovalSummary> summaries = null)
    {
        var requests = toolCalls
            .Select(call => (Microsoft.Extensions.AI.AIContent)new Microsoft.Extensions.AI.ToolApprovalRequestContent($"ficc_{call.Id}", ToFunctionCallContent(call)))
            .ToList();

        ToolApprovalRequests.MarkCallsThatNeedNoApproval(requests, functions);

        // The person is asked about the other calls only: a refused call is not shown, and the run that resumes rejects
        // it as refused.
        foreach (var request in requests.OfType<Microsoft.Extensions.AI.ToolApprovalRequestContent>())
        {
            if (request.ToolCall is not Microsoft.Extensions.AI.FunctionCallContent call)
            {
                continue;
            }

            // A person's rejection is recorded with what the tool is and does.
            if (functions.FirstOrDefault(function => string.Equals(function.Name, call.Name, StringComparison.Ordinal))?.GetService(typeof(AIToolAccessSubject)) is AIToolAccessSubject subject)
            {
                ToolApprovalRequests.SetTool(request, subject);
            }

            if (refusedCalls?.Contains(call.CallId) == true)
            {
                request.AdditionalProperties ??= new Microsoft.Extensions.AI.AdditionalPropertiesDictionary();
                request.AdditionalProperties[ToolApprovalRequests.NeedsNoApprovalProperty] = true;
                request.AdditionalProperties[ToolApprovalRequests.RefusedProperty] = true;
            }
            else if (summaries is not null && summaries.TryGetValue(call.CallId, out var summary))
            {
                ToolApprovalRequests.SetSummary(request, summary);
            }
        }

        return requests;
    }

    /// <summary>
    /// Creates the assistant message that asks for a person's approval of each call of a round of tool calls.
    /// </summary>
    /// <param name="toolCalls">The tool calls.</param>
    /// <param name="functions">The functions the request offers.</param>
    /// <param name="refusedCalls">The ids of the calls the gate refuses, or <see langword="null"/>.</param>
    /// <param name="summaries">The sentences the tools wrote for the person, by the id of their call, or <see langword="null"/>.</param>
    /// <returns>The message.</returns>
    private static Microsoft.Extensions.AI.ChatMessage CreateApprovalRequestMessage(
        IEnumerable<ChatToolCall> toolCalls,
        IEnumerable<Microsoft.Extensions.AI.AIFunction> functions,
        HashSet<string> refusedCalls = null,
        Dictionary<string, ToolApprovalSummary> summaries = null)
    {
        return new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.Assistant, CreateApprovalRequests(toolCalls, functions, refusedCalls, summaries));
    }

    /// <summary>
    /// Creates the response of a non-streaming request that ended after a round of tool calls without asking the model
    /// again: because a call waits for an approval, or because the round ended the turn.
    /// </summary>
    /// <param name="messages">The messages of the tool calls, their results and the approval requests.</param>
    /// <param name="completion">The completion that asked for the tool calls.</param>
    /// <param name="usage">The usage of the request's round trips.</param>
    /// <returns>The response.</returns>
    private static Microsoft.Extensions.AI.ChatResponse CreateToolTurnResponse(
        List<Microsoft.Extensions.AI.ChatMessage> messages,
        ChatCompletion completion,
        Microsoft.Extensions.AI.UsageDetails usage)
    {
        return new Microsoft.Extensions.AI.ChatResponse(messages)
        {
            ResponseId = completion.Id,
            CreatedAt = completion.CreatedAt,
            ModelId = completion.Model,
            FinishReason = Microsoft.Extensions.AI.ChatFinishReason.ToolCalls,
            Usage = usage,
        };
    }
#pragma warning restore MEAI001

    /// <summary>
    /// Converts an Azure tool call to the framework's function call content.
    /// </summary>
    /// <param name="toolCall">The Azure tool call.</param>
    /// <returns>The function call content.</returns>
    internal static Microsoft.Extensions.AI.FunctionCallContent ToFunctionCallContent(ChatToolCall toolCall)
    {
        Dictionary<string, object> arguments;

        try
        {
            arguments = toolCall.FunctionArguments is null
                ? []
                : JsonSerializer.Deserialize<Dictionary<string, object>>(toolCall.FunctionArguments.ToString(), Microsoft.Extensions.AI.AIJsonUtilities.DefaultOptions) ?? [];
        }
        catch (JsonException)
        {
            arguments = [];
        }

        return new Microsoft.Extensions.AI.FunctionCallContent(toolCall.Id, toolCall.FunctionName, arguments);
    }

    private bool ShouldSuppressStreaming(AIDeployment deployment)
    {
        // Only deployments that declare capability metadata are constrained, so existing
        // configurations keep streaming exactly as before.
        if (!deployment.TryGet<AIDeploymentMetadata>(out _))
        {
            return false;
        }

        var capabilityService = _serviceProvider.GetService<IAIDeploymentCapabilityService>();

        if (capabilityService is null)
        {
            return false;
        }

        return !capabilityService.GetCapabilities(deployment).SupportsFeature(AIDeploymentFeatureNames.Streaming);
    }

    private async ValueTask<(AIDeployment deployment, AIProviderConnectionEntry connection)> ResolveChatConfigurationAsync(string deploymentName)
    {
        var deployment = await ResolveDeploymentAsync(AIDeploymentSlotNames.Chat, AzureOpenAIConstants.ClientName, deploymentName: deploymentName);

        if (deployment == null)
        {
            _logger.LogWarning("Unable to chat. Unable to find a deployment named '{DeploymentName}' or a default Azure deployment.", deploymentName);

            return (null, null);
        }

        var connection = await ResolveConnectionAsync(deployment);

        if (connection == null)
        {
            _logger.LogWarning("Unable to chat. Unable to find a valid connection for Azure deployment '{DeploymentName}'.", deployment.Name);

            return (deployment, null);
        }

        return (deployment, connection);
    }

    private async ValueTask<AIProviderConnectionEntry> ResolveConnectionAsync(AIDeployment deployment)
    {
        if (!string.IsNullOrEmpty(deployment.ConnectionName))
        {
            var connection = await _connectionStore.GetAsync(deployment.ConnectionName, deployment.ClientName);
            if (connection == null)
            {
                return null;
            }

            return AIProviderConnectionEntryFactory.Create(connection, _connectionHandlers);
        }

        return await AIDeploymentConnectionEntryFactory.CreateAsync(deployment, _credentialReader);
    }

    private AzureOpenAIClient GetChatClient(AIProviderConnectionEntry connection)
    {
        return AzureOpenAIClientFactory.Create(connection, _loggerFactory, _azureClientOptions, _httpClientFactory, _clientCache);
    }

    /// <summary>
    /// Logs a failed completion together with the deployment and endpoint that served it.
    /// </summary>
    /// <remarks>
    /// The provider's own exception names neither. A misrouted request -- a deployment bound to the wrong
    /// connection, or a model name that does not exist on the resource that connection points at -- reads
    /// as a bare <c>DeploymentNotFound</c> without them, which says nothing about where the request went.
    /// The model name is the one that forms the request URL, so it is reported even when it matches the
    /// deployment name.
    /// </remarks>
    /// <param name="exception">The exception the request failed with.</param>
    /// <param name="deployment">The deployment that served the request.</param>
    /// <param name="connection">The connection that served the request.</param>
    private void LogCompletionFailure(Exception exception, AIDeployment deployment, AIProviderConnectionEntry connection)
    {
        AITelemetry.CompletionErrors.Add(
            1,
            new KeyValuePair<string, object>(AITelemetry.ClientTag, ClientName),
            new KeyValuePair<string, object>(CrestAppsTelemetry.ErrorTypeTag, exception.GetType().FullName));

        _logger.LogError(
            _completionFailedEventId,
            exception,
            "Unable to get chat completion result from Azure OpenAI using deployment '{DeploymentName}' (model '{ModelName}') on connection '{ConnectionName}' at '{Endpoint}'.",
            deployment.Name,
            deployment.ModelName,
            deployment.ConnectionName,
            connection.GetEndpoint(throwException: false)?.Host);
    }

    private static async ValueTask<IReadOnlyList<Microsoft.Extensions.AI.AIFunction>> ConfigureOptionsAsync(ChatCompletionOptions chatOptions, AICompletionContext context, List<ChatMessage> prompts)
    {
        var optionsContext = new AzureOpenAIChatOptionsContext(chatOptions, context, prompts);

        if (optionsContext.SystemFunctions.Count > 0)
        {
            foreach (var function in optionsContext.SystemFunctions)
            {
                chatOptions.Tools.Add(function.ToChatTool());
            }

            if (chatOptions.Tools.Count > 0)
            {
                chatOptions.ToolChoice = ChatToolChoice.CreateAutoChoice();
            }
        }

        return optionsContext.SystemFunctions;
    }

    private ChatCompletionOptions GetOptions(AICompletionContext context, IEnumerable<Microsoft.Extensions.AI.AIFunction> functions, Microsoft.Extensions.AI.ChatOptions resolvedOptions = null, IEnumerable<Microsoft.Extensions.AI.AIFunctionDeclaration> declarations = null)
    {
        var chatOptions = new ChatCompletionOptions()
        {
            Temperature = context.Temperature,
            TopP = context.TopP,
            FrequencyPenalty = context.FrequencyPenalty,
            PresencePenalty = context.PresencePenalty,
            MaxOutputTokenCount = context.MaxTokens,
        };

        ApplyReasoningEffort(chatOptions, resolvedOptions);

        if (!context.DisableTools)
        {
            foreach (var function in functions)
            {
                chatOptions.Tools.Add(function.ToChatTool());
            }

            foreach (var declaration in declarations ?? [])
            {
                chatOptions.Tools.Add(declaration.ToChatTool());
            }

            if (chatOptions.Tools.Count > 0)
            {
                chatOptions.ToolChoice = ChatToolChoice.CreateAutoChoice();
            }
        }

        return chatOptions;
    }

#pragma warning disable OPENAI001 // ChatCompletionOptions.ReasoningEffortLevel is an evaluation-only API in the OpenAI SDK.
    private void ApplyReasoningEffort(ChatCompletionOptions chatOptions, Microsoft.Extensions.AI.ChatOptions resolvedOptions)
    {
        var effort = resolvedOptions?.Reasoning?.Effort;

        if (!effort.HasValue)
        {
            return;
        }

        chatOptions.ReasoningEffortLevel = effort.Value switch
        {
            Microsoft.Extensions.AI.ReasoningEffort.None => ChatReasoningEffortLevel.None,
            Microsoft.Extensions.AI.ReasoningEffort.Low => ChatReasoningEffortLevel.Low,
            Microsoft.Extensions.AI.ReasoningEffort.Medium => ChatReasoningEffortLevel.Medium,
            Microsoft.Extensions.AI.ReasoningEffort.High => ChatReasoningEffortLevel.High,
            // The Azure/OpenAI SDK does not expose a level above High, so ExtraHigh (and any future
            // value) is clamped to the highest level the SDK supports. This is logged so the downgrade
            // is observable rather than silent.
            _ => ChatReasoningEffortLevel.High,
        };

        if (effort.Value is Microsoft.Extensions.AI.ReasoningEffort.ExtraHigh)
        {
            _logger.LogWarning(
                "The reasoning effort '{Effort}' is not supported by the Azure OpenAI SDK and was clamped to '{Applied}'.",
                effort.Value, ChatReasoningEffortLevel.High);
        }
    }
#pragma warning restore OPENAI001

    private async Task<AzureRequestOptions> ResolveRequestOptionsAsync(AICompletionContext context, AIDeployment deployment, bool isStreaming)
    {
        // Use the same handler pipeline as NamedAICompletionClient to resolve tools and model
        // parameters. This ensures authorization checks and consistent behavior across all clients.
        var chatOptions = new Microsoft.Extensions.AI.ChatOptions();
        var configureContext = new CompletionServiceConfigureContext(chatOptions, context, isFunctionInvocationSupported: !context.DisableTools)
        {
            DeploymentName = deployment.ModelName,
            Deployment = deployment,
            ClientName = ClientName,
            IsStreaming = isStreaming,
        };

        foreach (var handler in _completionServiceHandlers)
        {
            await handler.ConfigureAsync(configureContext);
        }

        // This client projects a fixed set of options onto the Azure SDK ChatCompletionOptions
        // (temperature, penalties, token limits, tools, and reasoning effort). A model parameter that a
        // binder mapped onto a strongly-typed ChatOptions member (such as reasoning effort) is honored,
        // but a binder-less parameter that only lands in ChatOptions.AdditionalProperties has no generic
        // passthrough on this SDK path. Surface it as a warning so it is observable rather than dropped
        // silently. The built-in reasoningEffort parameter never reaches here because it binds through
        // ChatOptions.Reasoning.Effort.
        if (chatOptions.AdditionalProperties is { Count: > 0 })
        {
            _logger.LogWarning(
                "Model parameter value(s) '{Parameters}' resolved for deployment '{Deployment}' are not applied by the Azure OpenAI completion client, which does not forward ChatOptions.AdditionalProperties. Register an IAIDeploymentParameterBinder that maps the parameter onto a supported option.",
                string.Join(", ", chatOptions.AdditionalProperties.Keys), deployment.ModelName);
        }

        var functions = context.DisableTools || chatOptions.Tools is not { Count: > 0 }
            ? []
            : chatOptions.Tools.OfType<Microsoft.Extensions.AI.AIFunction>().ToList();

        // Declarations without code are the client's own tools: the model may call them, and the request ends there.
        var declarations = context.DisableTools || chatOptions.Tools is not { Count: > 0 }
            ? []
            : chatOptions.Tools.OfType<Microsoft.Extensions.AI.AIFunctionDeclaration>().Where(tool => tool is not Microsoft.Extensions.AI.AIFunction).ToList();

        return new AzureRequestOptions(functions, chatOptions, declarations);
    }

    private sealed record AzureRequestOptions(
        IReadOnlyList<Microsoft.Extensions.AI.AIFunction> Functions,
        Microsoft.Extensions.AI.ChatOptions ResolvedOptions,
        IReadOnlyList<Microsoft.Extensions.AI.AIFunctionDeclaration> Declarations);

    private static List<ChatMessage> GetPrompts(AICompletionContext context, List<ChatMessage> azureMessages)
    {
        var prompts = new List<ChatMessage>();
        var systemMessage = context.SystemMessage;
        if (!string.IsNullOrEmpty(systemMessage))
        {
            prompts.Add(new SystemChatMessage(systemMessage));
        }

        if (context.PastMessagesCount > 0)
        {
            var skip = GetTotalMessagesToSkip(azureMessages.Count, context.PastMessagesCount.Value);
            prompts.AddRange(AzureOpenAIChatMessageConverter.DropOrphanedToolResults(azureMessages.Skip(skip).Take(context.PastMessagesCount.Value).ToList()));
        }
        else
        {
            prompts.AddRange(azureMessages);
        }

        return prompts;
    }

    private async Task RecordUsageAsync(AICompletionContext context, string connectionName, string deploymentName, string modelName, string responseId, Microsoft.Extensions.AI.UsageDetails usage, double responseLatencyMs, bool isStreaming, CancellationToken cancellationToken)
    {
        IEnumerable<IAICompletionUsageObserver> observers;

        try
        {
            observers = _serviceProvider.GetServices<IAICompletionUsageObserver>();
        }
        catch (ObjectDisposedException)
        {
            // Usage recording runs as the response finishes, by which point the scope that owns the
            // provider may already be gone — the caller navigated away, or sent again before the first
            // answer completed. Accounting is not worth failing an answer the user is reading, so the
            // record is dropped instead of surfacing as "an error occurred while streaming".
            _logger.LogDebug("Skipped recording AI usage because the service provider was already disposed.");

            return;
        }

        if (!observers.Any())
        {
            return;
        }

        // This client answers a profile's conversation, so that is the purpose unless the caller named another.
        var additionalProperties = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
        {
            [AICompletionContextKeys.DefaultUsagePurpose] = AIUsagePurposes.Conversation,
        };

        if (context?.AdditionalProperties is { Count: > 0 } contextProperties)
        {
            foreach (var (key, value) in contextProperties)
            {
                additionalProperties[key] = value;
            }
        }

        var record = AICompletionUsageRecordFactory.Create(additionalProperties, AIUsageOperationTypes.Chat, ClientName, connectionName, deploymentName, modelName, responseId, usage, responseLatencyMs, isStreaming);

        await observers.InvokeAsync((observer, usageRecord) => observer.UsageRecordedAsync(usageRecord, cancellationToken), record, _logger);
    }
}
