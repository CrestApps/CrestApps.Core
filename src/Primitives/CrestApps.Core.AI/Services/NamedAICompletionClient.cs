using System.Diagnostics;
using System.Runtime.CompilerServices;
using CrestApps.Core.AI.Clients;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Exceptions;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Resilience;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Extensions;
using CrestApps.Core.Templates.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Services;

/// <summary>
/// Represents the named AI Completion Client.
/// </summary>
public abstract class NamedAICompletionClient : AICompletionServiceBase, IAICompletionClient
{
    public const string DefaultLogCategory = "AICompletionService";

    private readonly IAIClientFactory _aIClientFactory;
    private readonly IDistributedCache _distributedCache;
    private readonly IEnumerable<IAICompletionServiceHandler> _handlers;
    private readonly DefaultAIOptions _defaultOptions;
    private readonly IServiceProvider _serviceProvider;

    protected readonly ILogger Logger;
    protected readonly ILoggerFactory LoggerFactory;

    /// <summary>
    /// Initializes a new instance of the <see cref="NamedAICompletionClient"/> class.
    /// </summary>
    /// <param name="clientName">The client name.</param>
    /// <param name="aIClientFactory">The a i client factory.</param>
    /// <param name="distributedCache">The distributed cache.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <param name="serviceProvider">The service provider.</param>
    /// <param name="defaultOptions">The default options.</param>
    /// <param name="handlers">The handlers.</param>
    /// <param name="aiTemplateService">The ai template service.</param>
    /// <param name="deploymentManager">The deployment manager.</param>
    protected NamedAICompletionClient(
        string clientName,
        IAIClientFactory aIClientFactory,
        IDistributedCache distributedCache,
        ILoggerFactory loggerFactory,
        IServiceProvider serviceProvider,
        DefaultAIOptions defaultOptions,
        IEnumerable<IAICompletionServiceHandler> handlers,
        ITemplateService aiTemplateService,
        IAIDeploymentManager deploymentManager)
        : base(aiTemplateService, deploymentManager)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientName);

        ClientName = clientName;
        _aIClientFactory = aIClientFactory;
        _distributedCache = distributedCache;
        LoggerFactory = loggerFactory;
        _serviceProvider = serviceProvider;
        _defaultOptions = defaultOptions;
        Logger = loggerFactory.CreateLogger(DefaultLogCategory);
        _handlers = handlers;
    }

    /// <summary>
    /// Gets the client Name.
    /// </summary>
    public string ClientName { get; }

    /// <summary>
    /// Configures chat options.
    /// </summary>
    /// <param name="configureContext">The configure context.</param>
    protected virtual ValueTask ConfigureChatOptionsAsync(CompletionServiceConfigureContext configureContext)
    {
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Configures function invocation.
    /// </summary>
    /// <param name="client">The client.</param>
    protected virtual void ConfigureFunctionInvocation(FunctionInvokingChatClient client)
    {
        client.MaximumIterationsPerRequest = _defaultOptions.MaximumIterationsPerRequest;
        client.UseTextToolResults();
    }

    /// <summary>
    /// Supports function invocation.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="modelName">The model name.</param>
    protected virtual bool SupportFunctionInvocation(AICompletionContext context, string modelName)
    {
        return !context.DisableTools;
    }

    /// <summary>
    /// Configures logger.
    /// </summary>
    /// <param name="client">The client.</param>
    protected virtual void ConfigureLogger(LoggingChatClient client)
    {
    }

    /// <summary>
    /// Configures open telemetry.
    /// </summary>
    /// <param name="client">The client.</param>
    protected virtual void ConfigureOpenTelemetry(OpenTelemetryChatClient client)
    {
    }

    /// <summary>
    /// Processs chat response update.
    /// </summary>
    /// <param name="update">The update.</param>
    /// <param name="prompts">The prompts.</param>
    protected virtual void ProcessChatResponseUpdate(ChatResponseUpdate update, IEnumerable<ChatMessage> prompts)
    {
    }

    /// <summary>
    /// Processs chat response.
    /// </summary>
    /// <param name="response">The response.</param>
    /// <param name="prompts">The prompts.</param>
    protected virtual void ProcessChatResponse(ChatResponse response, IEnumerable<ChatMessage> prompts)
    {
    }

    /// <summary>
    /// Completes the operation.
    /// </summary>
    /// <param name="messages">The messages.</param>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<ChatResponse> CompleteAsync(IEnumerable<ChatMessage> messages, AICompletionContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(context);

        // Use the deployment resolver with fallback to legacy dictionary-based resolution. A utility
        // completion resolves the utility deployment and falls back to the chat deployment.
        var deployment = await ResolveRequestDeploymentAsync(context, ClientName);

        if (deployment == null)
        {
            Logger.LogWarning("Unable to chat. Unable to find a deployment and no fallback deployment could be resolved.");

            throw new AIDeploymentNotFoundException("Unable to resolve a chat deployment for the current request.");
        }

        if (string.IsNullOrEmpty(deployment.ModelName))
        {
            Logger.LogWarning("Unable to chat. Unable to find a deployment name '{DeploymentName}' or the default deployment", context.ChatDeploymentName);

            throw new AIDeploymentConfigurationException("The resolved chat deployment is missing a model name.");
        }

        try
        {
            var chatOptions = await GetChatOptionsAsync(context, deployment, false);

            var chatClient = await BuildClientAsync(deployment, context, chatOptions);

            var prompts = GetPrompts(messages, context);

            // A call that needed no approval when its round paused is not run unasked once its tool requires one.
            ToolApprovalRequests.RejectApprovalsThatNowNeedAPerson(prompts, chatOptions.Tools);

            var response = await chatClient.GetResponseAsync(prompts, chatOptions, cancellationToken);

            foreach (var message in response.Messages)
            {
                ToolApprovalRequests.MarkCallsThatNeedNoApproval(message.Contents, chatOptions.Tools);
            }

            ProcessChatResponse(response, prompts);

            return response;
        }
        catch (Exception ex)
        {
            AITelemetry.CompletionErrors.Add(
                1,
                new KeyValuePair<string, object>(AITelemetry.ClientTag, ClientName),
                new KeyValuePair<string, object>(CrestAppsTelemetry.ErrorTypeTag, ex.GetType().FullName));

            AILog.CompletionFailed(Logger, ex, ClientName);
        }

        return null;
    }

    /// <summary>
    /// Completes streaming.
    /// </summary>
    /// <param name="messages">The messages.</param>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async IAsyncEnumerable<ChatResponseUpdate> CompleteStreamingAsync(IEnumerable<ChatMessage> messages, AICompletionContext context, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(context);

        // Use the deployment resolver with fallback to legacy dictionary-based resolution. A utility
        // completion resolves the utility deployment and falls back to the chat deployment.
        var deployment = await ResolveRequestDeploymentAsync(context, ClientName);

        if (deployment == null)
        {
            Logger.LogWarning("Unable to chat. Unable to find a deployment and no fallback deployment could be resolved.");

            throw new AIDeploymentNotFoundException("Unable to resolve a chat deployment for the current request.");
        }

        if (string.IsNullOrEmpty(deployment.ModelName))
        {
            Logger.LogWarning("Unable to chat. Unable to find a deployment name '{DeploymentName}' or the default deployment", context.ChatDeploymentName);

            throw new AIDeploymentConfigurationException("The resolved chat deployment is missing a model name.");
        }

        var chatOptions = await GetChatOptionsAsync(context, deployment, true);

        var chatClient = await BuildClientAsync(deployment, context, chatOptions);

        var prompts = GetPrompts(messages, context);

        // A call that needed no approval when its round paused is not run unasked once its tool requires one.
        ToolApprovalRequests.RejectApprovalsThatNowNeedAPerson(prompts, chatOptions.Tools);

        var startTimestamp = Stopwatch.GetTimestamp();
        var receivedText = false;

        chatClient.ClaimTurnSteering(chatOptions);

        await foreach (var update in chatClient.GetStreamingResponseAsync(prompts, chatOptions, cancellationToken))
        {
            if (!receivedText && !string.IsNullOrEmpty(update.Text))
            {
                receivedText = true;

                AITelemetry.CompletionTimeToFirstToken.Record(
                    Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds,
                    new KeyValuePair<string, object>(AITelemetry.ClientTag, ClientName));
            }

            ToolApprovalRequests.MarkCallsThatNeedNoApproval(update.Contents, chatOptions.Tools);
            ProcessChatResponseUpdate(update, prompts);

            yield return update;
        }
    }

    /// <summary>
    /// Builds the provider prompts from the eligible conversation history.
    /// </summary>
    /// <param name="messages">The source conversation messages.</param>
    /// <param name="context">The completion context.</param>
    /// <returns>The prompts to send to the provider.</returns>
    private static List<ChatMessage> GetPrompts(
        IEnumerable<ChatMessage> messages,
        AICompletionContext context)
    {
        // A tool message is kept when it carries tool results: the answers to the tool calls an earlier answer made.
        var chatMessages = messages.Where(static x =>
            ((x.Role == ChatRole.User || x.Role == ChatRole.Assistant) &&
                (!string.IsNullOrEmpty(x.Text) || x.Contents is { Count: > 0 })) ||
            (x.Role == ChatRole.Tool && x.Contents.Any(static content => content is FunctionResultContent)));

        var prompts = new List<ChatMessage>();

        var systemMessage = context.SystemMessage;

        if (!string.IsNullOrEmpty(systemMessage))
        {
            prompts.Add(new ChatMessage(ChatRole.System, systemMessage));
        }

        if (context.PastMessagesCount > 0)
        {
            AddLastMessages(prompts, chatMessages, context.PastMessagesCount.Value);

            // A history cut to its newest messages can start with tool results whose tool calls were cut off, which
            // providers reject.
            var firstMessage = string.IsNullOrEmpty(systemMessage) ? 0 : 1;

            while (prompts.Count > firstMessage && prompts[firstMessage].Role == ChatRole.Tool)
            {
                prompts.RemoveAt(firstMessage);
            }
        }
        else
        {
            var materializedMessages = chatMessages.ToList();

            prompts.AddRange(materializedMessages);
        }

        return prompts;
    }

    /// <summary>
    /// Adds the requested number of messages from the end of a forward-only sequence.
    /// </summary>
    /// <param name="prompts">The destination prompt collection.</param>
    /// <param name="messages">The eligible messages.</param>
    /// <param name="count">The maximum number of messages to add.</param>
    private static void AddLastMessages(
        List<ChatMessage> prompts,
        IEnumerable<ChatMessage> messages,
        int count)
    {
        var buffer = new List<ChatMessage>(Math.Min(count, 4));
        var nextIndex = 0;

        foreach (var message in messages)
        {
            if (buffer.Count < count)
            {
                buffer.Add(message);

                continue;
            }

            buffer[nextIndex] = message;
            nextIndex++;

            if (nextIndex == count)
            {
                nextIndex = 0;
            }
        }

        if (nextIndex == 0)
        {
            prompts.AddRange(buffer);

            return;
        }

        var requiredCapacity = (long)prompts.Count + buffer.Count;

        if (requiredCapacity <= int.MaxValue)
        {
            prompts.EnsureCapacity((int)requiredCapacity);
        }

        for (var index = nextIndex; index < buffer.Count; index++)
        {
            prompts.Add(buffer[index]);
        }

        for (var index = 0; index < nextIndex; index++)
        {
            prompts.Add(buffer[index]);
        }
    }

    private async Task<ChatOptions> GetChatOptionsAsync(AICompletionContext context, AIDeployment deployment, bool isStreaming)
    {
        var chatOptions = new ChatOptions()
        {
            Temperature = context.Temperature,
            TopP = context.TopP,
            FrequencyPenalty = context.FrequencyPenalty,
            PresencePenalty = context.PresencePenalty,
            MaxOutputTokens = context.MaxTokens,
        };

        var supportFunctions = SupportFunctionInvocation(context, deployment.ModelName);

        var configureContext = new CompletionServiceConfigureContext(chatOptions, context, supportFunctions)
        {
            DeploymentName = deployment.ModelName,
            Deployment = deployment,
            ClientName = ClientName,
            IsStreaming = isStreaming,
        };

        await _handlers.InvokeAsync((handler, ctx) => handler.ConfigureAsync(ctx), configureContext, Logger);

        if (!supportFunctions || (chatOptions.Tools is not null && chatOptions.Tools.Count == 0))
        {
            chatOptions.Tools = null;
        }

        await ConfigureChatOptionsAsync(configureContext);

        chatOptions.AddUsageTracking(context, clientName: ClientName, defaultPurpose: AIUsagePurposes.Conversation);

        return chatOptions;
    }

    private async ValueTask<IChatClient> BuildClientAsync(AIDeployment deployment, AICompletionContext context, ChatOptions chatOptions)
    {
        var client = await _aIClientFactory.CreateChatClientAsync(deployment);

        var builder = new ChatClientBuilder(client);

        builder.UseDefaultResilience();
        builder.UseLogging(LoggerFactory, ConfigureLogger);

        if (SupportFunctionInvocation(context, deployment.ModelName))
        {
            // On top of the function invocation: a call that waits for an approval is checked before a person is
            // asked, so nobody approves a call the access gate would refuse.
            builder.UseToolApprovalAccessCheck();
            builder.UseToolInvocation(LoggerFactory, ConfigureFunctionInvocation);
            builder.UseTurnSteering();
        }

        if (_defaultOptions.EnableDistributedCaching && context.UseCaching && CanCacheResponse(chatOptions))
        {
            builder.Use(innerClient => new DeploymentResponseCachingChatClient(
                innerClient,
                _distributedCache,
                deployment,
                _defaultOptions.DistributedCacheExpiration));
        }

        // Added last, so it sits innermost: under the function-invoking client, each provider round trip gets
        // its own gen_ai span and the tool calls between them get execute_tool spans.
        if (_defaultOptions.EnableOpenTelemetry)
        {
            builder.UseOpenTelemetry(LoggerFactory, sourceName: CrestAppsTelemetry.AIClientSourceName, client =>
            {
                client.EnableSensitiveData = _defaultOptions.EnableSensitiveData;
                ConfigureOpenTelemetry(client);
            });
        }

        return builder.Build(_serviceProvider);
    }

    /// <summary>
    /// Determines whether the cache key can tell this request apart from others. The tools and the raw representation
    /// factory are not serialized with the options, so two requests that differ only in them would share one answer.
    /// </summary>
    /// <param name="chatOptions">The options of the request.</param>
    /// <returns><see langword="true"/> when the answer can be cached.</returns>
    private static bool CanCacheResponse(ChatOptions chatOptions)
    {
        return chatOptions.Tools is not { Count: > 0 } && chatOptions.RawRepresentationFactory is null;
    }
}
