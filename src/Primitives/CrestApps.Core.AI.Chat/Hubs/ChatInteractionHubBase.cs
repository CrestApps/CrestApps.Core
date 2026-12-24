using System.Diagnostics;
using System.Globalization;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using CrestApps.Core.AI.AGUI;
using CrestApps.Core.AI.Capabilities;
using CrestApps.Core.AI.Chat.AGUI;
using CrestApps.Core.AI.Chat.Models;
using CrestApps.Core.AI.Chat.Realtime;
using CrestApps.Core.AI.Clients;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Connections;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Realtime;
using CrestApps.Core.AI.ResponseHandling;
using CrestApps.Core.AI.Security;
using CrestApps.Core.AI.Services;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using Cysharp.Text;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

#pragma warning disable MEAI001 // Text-to-speech APIs from Microsoft.Extensions.AI are preview and require explicit opt-in at each usage site.
namespace CrestApps.Core.AI.Chat.Hubs;

/// <summary>
/// Base SignalR hub for AI chat interactions. Provides streaming message delivery,
/// interaction loading, settings persistence, history clearing, conversation mode,
/// audio transcription, and text-to-speech synthesis.
/// <para>
/// All public hub methods are <c>virtual</c> so that host-specific subclasses can
/// wrap each call with their own scoping or authorization logic and then call the
/// base implementation.
/// </para>
/// </summary>
public class ChatInteractionHubBase : Hub<IChatInteractionHubClient>
{
    private const string _conversationCtsKey = "ConversationCts";

    private readonly IServiceProvider _services;
    private readonly TimeProvider _timeProvider;

    private SavedSelection _savedSelection;

    // The turn this invocation streams, or null when it streams none that the user can stop (a voice turn). A hub
    // instance serves one invocation.
    private ChatTurnRun _turnRun;
    private HubCallerContext _turnContext;
    private IGroupManager _turnGroups;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChatInteractionHubBase"/> class.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="timeProvider">The time provider.</param>
    /// <param name="logger">The logger.</param>
    protected ChatInteractionHubBase(
        IServiceProvider services,
        TimeProvider timeProvider,
        ILogger logger)
    {
        _services = services;
        _timeProvider = timeProvider;
        Logger = logger;
    }

    protected ILogger Logger { get; }

    /// <summary>
    /// Gets the context of the caller. The context SignalR gives a hub cannot be read once the client is gone, and a turn
    /// goes on after that, so a turn keeps its own.
    /// </summary>
    protected new HubCallerContext Context
    {
        get => _turnContext ?? base.Context;
        set => base.Context = value;
    }

    /// <summary>
    /// Gets the groups of the hub. Like <see cref="Context"/>, they stay available to a turn whose client is gone.
    /// </summary>
    protected new IGroupManager Groups
    {
        get => _turnGroups ?? base.Groups;
        set => base.Groups = value;
    }

    /// <summary>
    /// Executes an action within a service scope. Override in a host that needs a
    /// dedicated child scope for each hub invocation.
    /// </summary>
    // ------------------------- Scoping hook -------------------------

    protected virtual Task ExecuteInScopeAsync(Func<IServiceProvider, Task> action)
    {
        return action(_services);
    }

    /// <summary>
    /// Executes an action within a service scope, assigning the caller's principal to
    /// <see cref="IUserAccessor"/> so that services can authorize the invocation.
    /// </summary>
    /// <param name="action">The action.</param>
    private async Task RunInScopeAsync(Func<IServiceProvider, Task> action)
    {
        // Capture the principal eagerly. The hub caller context is not guaranteed to remain
        // available once the invocation returns, which matters for the streaming path that does
        // not await the scope.
        var user = Context?.User;

        await ExecuteInScopeAsync(services => RunAsUserAsync(services, user, action));
    }

    /// <summary>
    /// Executes the work of a streaming invocation, which outlives the hub method that started it.
    /// SignalR disposes the invocation scope this hub was created in as soon as the client cancels the
    /// stream, yet the work goes on to save the turn after its answer has streamed. So when
    /// <see cref="ExecuteInScopeAsync"/> hands back that invocation scope, the work runs in a child scope
    /// the hub owns instead; a host override that supplies its own scope is used as is.
    /// </summary>
    /// <param name="action">The action.</param>
    private async Task RunStreamInScopeAsync(Func<IServiceProvider, Task> action)
    {
        var user = Context?.User;

        await ExecuteInScopeAsync(async services =>
        {
            if (!ReferenceEquals(services, _services))
            {
                await RunAsUserAsync(services, user, action);

                return;
            }

            await using var scope = services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();

            await RunAsUserAsync(scope.ServiceProvider, user, action);
        });
    }

    /// <summary>
    /// Executes the turn of a streaming invocation. The turn ends once its scope is gone, so what it saved is there for
    /// the turn that waited for it.
    /// </summary>
    /// <param name="action">The action.</param>
    private async Task RunTurnInScopeAsync(Func<IServiceProvider, Task> action)
    {
        using (_turnRun)
        {
            await RunStreamInScopeAsync(action);
        }
    }

    private static async Task RunAsUserAsync(IServiceProvider services, ClaimsPrincipal user, Func<IServiceProvider, Task> action)
    {
        var userAccessor = services.GetService<IUserAccessor>();

        if (userAccessor is not null)
        {
            // The accessor tracks the principal with an AsyncLocal, so the assignment is
            // scoped to this invocation and never leaks to other connections.
            userAccessor.User = user;
        }

        await action(services);
    }

    /// <summary>
    /// Gets the chat context type for this hub.
    /// </summary>
    // ------------------------- Identity hooks -------------------------

    protected virtual ChatContextType GetChatContextType()
    {
        return ChatContextType.ChatInteraction;
    }

    /// <summary>
    /// Gets the current UTC time. Override to use a framework-specific time
    /// abstraction (e.g., <c>IClock</c>).
    /// </summary>
    protected virtual DateTime GetUtcNow()
    {
        return _timeProvider.GetUtcNow().UtcDateTime;
    }

    /// <summary>
    /// Generates a unique identifier. Override to use a host-specific ID generator.
    /// </summary>
    protected virtual string GenerateId()
    {
        return UniqueId.GenerateId();
    }

    /// <summary>
    /// Checks whether the current caller is authorized to use the given interaction.
    /// Override to perform framework-specific authorization checks.
    /// The default implementation always returns <c>true</c>.
    /// </summary>
    // ------------------------- Authorization hooks -------------------------

    protected virtual Task<bool> AuthorizeAsync(IServiceProvider services, ChatInteraction interaction)
    {
        return Task.FromResult(true);
    }

    // ------------------------- Commit hook -------------------------

    /// <summary>
    /// Commits all staged writes to the underlying data store. The default implementation
    /// resolves <see cref="IStoreCommitter"/> and calls <see cref="IStoreCommitter.CommitAsync"/>.
    /// The commit also makes the store release its database connection, so the hub calls it before it
    /// waits on an AI model. Documents read before the commit are no longer tracked by the store: read
    /// them again before updating them.
    /// </summary>
    /// <param name="services">The service provider used to resolve the store committer.</param>
    /// <returns>A task that completes when the changes are committed.</returns>
    protected virtual async Task CommitChangesAsync(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);

        var committer = services.GetService<IStoreCommitter>();
        if (committer is not null)
        {
            if (Logger.IsEnabled(LogLevel.Debug))
            {
                Logger.LogDebug("ChatInteractionHubBase committing staged store changes.");
            }

            // This also runs after a streamed answer, when a Stop click has already disposed the hub and
            // its caller context, and the turn must be committed whether or not the caller is still there.
            await committer.CommitAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Saves what a handler changed on the interaction during a turn that ran with the store released. The interaction
    /// the turn read is no longer tracked by the store, so it is read again, the handler's changes to its properties are
    /// copied onto it, and that copy is saved. Updating the copy read before the commit would add a second interaction.
    /// </summary>
    /// <param name="interactionManager">The interaction manager.</param>
    /// <param name="interaction">The interaction the turn ran with.</param>
    /// <param name="invocationContext">The invocation context of the turn.</param>
    /// <returns>A task that completes when the changes are staged.</returns>
    private static async Task SaveInteractionChangesAsync(
        ICatalogManager<ChatInteraction> interactionManager,
        ChatInteraction interaction,
        AIInvocationContext invocationContext)
    {
        if (invocationContext?.Items.GetValueOrDefault(AICompletionContextKeys.SaveInteractionAfterTurn) is not true)
        {
            return;
        }

        invocationContext.Items[AICompletionContextKeys.SaveInteractionAfterTurn] = false;

        var storedInteraction = await interactionManager.FindByIdAsync(interaction.ItemId, CancellationToken.None);

        if (storedInteraction is null)
        {
            return;
        }

        if (!ReferenceEquals(storedInteraction, interaction))
        {
            foreach (var property in interaction.Properties)
            {
                storedInteraction.Properties[property.Key] = property.Value;
            }
        }

        await interactionManager.UpdateAsync(storedInteraction, cancellationToken: CancellationToken.None);
    }

    private async Task TrySaveInteractionChangesAsync(
        IServiceProvider services,
        ICatalogManager<ChatInteraction> interactionManager,
        ChatInteraction interaction,
        AIInvocationContext invocationContext)
    {
        if (interactionManager is null || interaction is null)
        {
            return;
        }

        try
        {
            if (await WasDeletedMeanwhileAsync(services, interaction.ItemId))
            {
                return;
            }

            await SaveInteractionChangesAsync(interactionManager, interaction, invocationContext);
            await CommitChangesAsync(services);
        }
        catch (Exception saveException)
        {
            Logger.LogWarning(saveException, "The changes a handler made to the chat interaction could not be saved.");
        }
    }

    /// <summary>
    /// Resolves the deployment settings for speech services. Override in another
    /// host to read from its preferred settings source.
    /// </summary>
    // ------------------------- Deployment resolution -------------------------

    protected virtual Task<DefaultAIDeploymentSettings> GetDeploymentSettingsAsync(IServiceProvider services)
    {
        var options = services.GetService<IOptionsMonitor<DefaultAIDeploymentSettings>>();

        return Task.FromResult(options?.CurrentValue ?? new DefaultAIDeploymentSettings());
    }

    /// <summary>
    /// Returns the <see cref="ChatMode"/> for the current chat interaction context.
    /// Override to read from site-level or module-specific settings.
    /// </summary>
    /// <param name="services">The service collection.</param>
    protected virtual Task<ChatMode> GetChatModeAsync(IServiceProvider services)
    {
        return Task.FromResult(ChatMode.TextInput);
    }

    /// <summary>
    /// Returns whether text-to-speech playback is enabled for the current context.
    /// Override to read from site-level or module-specific settings.
    /// </summary>
    /// <param name="services">The service collection.</param>
    protected virtual Task<bool> IsTextToSpeechPlaybackEnabledAsync(IServiceProvider services)
    {
        return Task.FromResult(false);
    }

    /// <summary>
    /// Gets required field message.
    /// </summary>
    // ------------------------- Error message hooks -------------------------

    protected virtual string GetRequiredFieldMessage(string fieldName)
    {
        return $"{fieldName} is required.";
    }

    /// <summary>
    /// Gets interaction not found message.
    /// </summary>
    protected virtual string GetInteractionNotFoundMessage()
    {
        return "Interaction not found.";
    }

    /// <summary>
    /// Gets not authorized message.
    /// </summary>
    protected virtual string GetNotAuthorizedMessage()
    {
        return "You are not authorized to access chat interactions.";
    }

    /// <summary>
    /// Gets friendly error message.
    /// </summary>
    /// <param name="ex">The ex.</param>
    protected virtual string GetFriendlyErrorMessage(Exception ex)
    {
        if (AIHubErrorMessageHelper.IsInvalidChatModelSettingsFailure(ex))
        {
            return GetInvalidChatModelSettingsMessage();
        }

        if (AIHubErrorMessageHelper.IsModelOrEndpointNotFoundFailure(ex))
        {
            return GetModelOrEndpointNotFoundMessage();
        }

        return "An error occurred while processing your message.";
    }

    /// <summary>
    /// Gets invalid chat model settings message.
    /// </summary>
    protected virtual string GetInvalidChatModelSettingsMessage()
    {
        return "The chat model settings are missing or invalid. Update the Chat model in this chat interaction, the linked AI Profile, or the global AI settings.";
    }

    /// <summary>
    /// Gets the message returned when the provider responds with a 404 (Not Found), which usually
    /// means the deployment's model name or the connection endpoint is incorrect.
    /// </summary>
    protected virtual string GetModelOrEndpointNotFoundMessage()
    {
        return "The AI provider could not find the requested model or endpoint (404). Verify that the deployment's model name exists on the provider and that the connection endpoint is correct. If you are using Ollama, make sure the model has been pulled first.";
    }

    /// <summary>
    /// Gets conversation not enabled message.
    /// </summary>
    protected virtual string GetConversationNotEnabledMessage()
    {
        return "Conversation mode is not enabled for chat interactions.";
    }

    /// <summary>
    /// Gets no stt deployment message.
    /// </summary>
    protected virtual string GetNoSttDeploymentMessage()
    {
        return "No speech-to-text deployment is configured or available.";
    }

    /// <summary>
    /// Gets no tts deployment message.
    /// </summary>
    protected virtual string GetNoTtsDeploymentMessage()
    {
        return "No text-to-speech deployment is configured or available.";
    }

    /// <summary>
    /// Gets tts not enabled message.
    /// </summary>
    protected virtual string GetTtsNotEnabledMessage()
    {
        return "Text-to-speech is not enabled for chat interactions.";
    }

    /// <summary>
    /// Gets the message sent when the text of a <see cref="SynthesizeSpeech"/> call is longer than
    /// <see cref="MaxSpeechTextLength"/>.
    /// </summary>
    protected virtual string GetSpeechTextTooLongMessage()
    {
        return "The text is too long to read aloud.";
    }

    /// <summary>
    /// Gets the most characters one <see cref="SynthesizeSpeech"/> call may carry, so one call cannot carry text up to
    /// the hub's maximum message size.
    /// </summary>
    protected virtual int MaxSpeechTextLength => 10_000;

    /// <summary>
    /// Gets conversation error message.
    /// </summary>
    protected virtual string GetConversationErrorMessage()
    {
        return "An error occurred during the conversation. Please try again.";
    }

    /// <summary>
    /// Gets notification action error message.
    /// </summary>
    protected virtual string GetNotificationActionErrorMessage()
    {
        return "An error occurred while processing your action. Please try again.";
    }

    /// <summary>
    /// Gets transcription error message.
    /// </summary>
    /// <param name="ex">The ex.</param>
    protected virtual string GetTranscriptionErrorMessage(Exception ex = null)
    {
        return IsSpeechAuthenticationFailure(ex)
            ? "Speech-to-text authentication failed. Check the configured speech deployment credentials and region."
            : "An error occurred while transcribing the audio. Please try again.";
    }

    /// <summary>
    /// Gets speech synthesis error message.
    /// </summary>
    /// <param name="ex">The ex.</param>
    protected virtual string GetSpeechSynthesisErrorMessage(Exception ex = null)
    {
        return IsSpeechAuthenticationFailure(ex)
            ? "Text-to-speech authentication failed. Check the configured speech deployment credentials and region."
            : "An error occurred while synthesizing speech. Please try again.";
    }

    /// <summary>
    /// Gets settings validation message.
    /// </summary>
    /// <param name="propertyName">The property name.</param>
    protected virtual string GetSettingsValidationMessage(string propertyName)
    {
        if (propertyName == "filter")
        {
            return "Invalid filter value. It must be a valid OData filter.";
        }

        return "One or more settings are invalid.";
    }

    /// <summary>
    /// Collects references (citations) during streaming. Called after each chunk
    /// and once after the stream ends. Override to integrate citation collection.
    /// </summary>
    // ------------------------- Post-completion hooks -------------------------

    protected virtual void CollectStreamingReferences(
    IServiceProvider services,
    ChatResponseHandlerContext handlerContext,
    Dictionary<string, AICompletionReference> references,
    HashSet<string> contentItemIds)
    {
    }

    /// <summary>
    /// Called after an assistant prompt is created and before it is saved.
    /// Override to add content metadata or perform analytics.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="prompt">The prompt.</param>
    /// <param name="contentItemIds">The content item ids.</param>
    protected virtual Task OnAssistantPromptCreatedAsync(
        IServiceProvider services,
        ChatInteractionPrompt prompt,
        HashSet<string> contentItemIds)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// Creates the interaction payload sent to the client when loading an interaction.
    /// Override to include additional properties (e.g., Appearance).
    /// </summary>
    /// <param name="interaction">The interaction.</param>
    /// <param name="prompts">The prompts.</param>
    protected virtual object CreateInteractionPayload(
        ChatInteraction interaction,
        IReadOnlyCollection<ChatInteractionPrompt> prompts)
    {
        return new
        {
            interaction.ItemId,
            interaction.Title,
            interaction.ConnectionName,
            DeploymentId = interaction.ChatDeploymentName,
            // The part of an answer before a message that joined it can have only called tools: it has nothing to show.
            Messages = prompts
                .Where(message => message.Role != ChatRole.Assistant || message.IsStopped || !string.IsNullOrEmpty(message.Text))
                .Select(message => new AIChatResponseMessageDetailed
                {
                    Id = message.ItemId,
                    Role = message.Role.Value,
                    IsGeneratedPrompt = message.IsGeneratedPrompt,
                    IsStopped = message.IsStopped,
                    Title = message.Title,
                    Content = message.Text,
                    References = message.References,
                }),
        };
    }

    /// <summary>
    /// Applies core settings from a JSON payload to a <see cref="ChatInteraction"/>.
    /// Override to apply additional module-specific settings.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="interaction">The interaction.</param>
    /// <param name="settings">The settings.</param>
    protected virtual Task ApplyCoreSettingsAsync(
        IServiceProvider services,
        ChatInteraction interaction,
        JsonElement settings)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(interaction);

        // The selection saved before the settings handlers ran, so a handler that changes it cannot widen what is kept.
        var savedSelection = _savedSelection ?? SavedSelection.From(interaction);

        return ApplyCoreSettingsInternalAsync(services, interaction, settings, savedSelection, Context?.User, Context?.ConnectionAborted ?? CancellationToken.None);
    }

    private static async Task ApplyCoreSettingsInternalAsync(
        IServiceProvider services,
        ChatInteraction interaction,
        JsonElement settings,
        SavedSelection savedSelection,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        interaction.Title = JsonHelper.GetString(settings, "title") ?? "Untitled";
        interaction.OrchestratorName = JsonHelper.GetString(settings, "orchestratorName");
        interaction.ConnectionName = JsonHelper.GetString(settings, "connectionName");
        interaction.ChatDeploymentName = JsonHelper.GetString(settings, "deploymentName")
            ?? JsonHelper.GetString(settings, "deploymentId");
        interaction.UtilityDeploymentName = JsonHelper.GetString(settings, "utilityDeploymentName");
        interaction.ConversationDeploymentName = JsonHelper.GetString(settings, "conversationDeploymentName");
        interaction.RealtimeVoiceName = JsonHelper.GetString(settings, "realtimeVoiceName");
        interaction.SystemMessage = JsonHelper.GetString(settings, "systemMessage");
        interaction.Temperature = JsonHelper.GetFloat(settings, "temperature");
        interaction.TopP = JsonHelper.GetFloat(settings, "topP");
        interaction.FrequencyPenalty = JsonHelper.GetFloat(settings, "frequencyPenalty");
        interaction.PresencePenalty = JsonHelper.GetFloat(settings, "presencePenalty");
        interaction.MaxTokens = JsonHelper.GetInt(settings, "maxTokens");
        interaction.PastMessagesCount = JsonHelper.GetInt(settings, "pastMessagesCount");

        // The posted tools, agents and connections replace the saved ones only for what this user may pick, as in the
        // editors (AIToolPickerSelection). What the user may not pick keeps its saved state: a choice made by someone with
        // more access stays, even though this user's picker does not show it, and the user cannot add one by posting its
        // name. The access gate still decides each offer and call when the interaction runs.
        var toolDefinitions = services
            .GetRequiredService<IOptions<AIToolDefinitionOptions>>()
            .Value;

        // Without an evaluator no tool is pickable: the saved tools are kept, none is added, and a warning is logged.
        interaction.ToolNames = [.. await AIToolPickerSelection.ApplyToolNamesAsync(
            toolDefinitions,
            services.GetService<IAIToolAccessEvaluator>(),
            user,
            savedSelection.ToolNames,
            JsonHelper.GetStringArray(settings, "toolNames"),
            services.GetService<ILoggerFactory>()?.CreateLogger<ChatInteractionHubBase>(),
            cancellationToken)];

        // An agent is pickable when it is user-selectable and the access gate offers it to the caller the hub assigned
        // to the IUserAccessor.
        var allAgents = await services.GetRequiredService<IAIProfileManager>().GetAsync(AIProfileType.Agent, cancellationToken);
        interaction.AgentNames = [.. await AIToolPickerSelection.ApplyAgentNamesAsync(
            services,
            allAgents,
            savedSelection.AgentNames,
            JsonHelper.GetStringArray(settings, "agentNames"),
            cancellationToken)];

        // Only connections that exist, that this user may use and that the host's filters let this user select can be
        // added (the MCP and A2A filters ask the access gate).
        var connectionFilters = services.GetServices<IAIConnectionSelectionFilter>();
        interaction.McpConnectionIds = [.. await AIToolPickerSelection.ApplyConnectionIdsAsync(
            connectionFilters,
            AIConnectionSelectionTypes.Mcp,
            savedSelection.McpConnectionIds,
            JsonHelper.GetStringArray(settings, "mcpConnectionIds"),
            cancellationToken)];
        interaction.A2AConnectionIds = [.. await AIToolPickerSelection.ApplyConnectionIdsAsync(
            connectionFilters,
            AIConnectionSelectionTypes.A2A,
            savedSelection.A2AConnectionIds,
            JsonHelper.GetStringArray(settings, "a2aConnectionIds"),
            cancellationToken)];

        ApplyModelParameters(interaction, settings);
    }

    /// <summary>
    /// Applies the metadata-driven model parameters (for example reasoning effort) that the settings panel
    /// posts alongside the fixed fields.
    /// </summary>
    /// <param name="interaction">The interaction being updated.</param>
    /// <param name="settings">The settings payload.</param>
    /// <remarks>
    /// The panel's client collects every input by its <c>data-setting</c> key, so a parameter arrives as a
    /// flat <c>modelParameters.&lt;name&gt;</c> or <c>utilityModelParameters.&lt;name&gt;</c> entry rather
    /// than a nested object. Reading them by prefix keeps the client generic: a module that registers a new
    /// parameter needs no change here.
    /// </remarks>
    private static void ApplyModelParameters(ChatInteraction interaction, JsonElement settings)
    {
        if (settings.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        const string ChatPrefix = "modelParameters.";
        const string UtilityPrefix = "utilityModelParameters.";

        var chatValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var utilityValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var sawAny = false;

        foreach (var property in settings.EnumerateObject())
        {
            // Utility is checked first: its prefix ends with the chat prefix's own text, so testing the
            // shorter one first would claim every utility parameter as a chat parameter.
            var target = property.Name.StartsWith(UtilityPrefix, StringComparison.OrdinalIgnoreCase)
                ? utilityValues
                : property.Name.StartsWith(ChatPrefix, StringComparison.OrdinalIgnoreCase)
                    ? chatValues
                    : null;

            if (target is null)
            {
                continue;
            }

            sawAny = true;

            var prefixLength = ReferenceEquals(target, utilityValues) ? UtilityPrefix.Length : ChatPrefix.Length;
            var name = property.Name[prefixLength..];

            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            // An empty value means "use the deployment default", which is expressed by omitting the entry.
            if (property.Value.ValueKind is JsonValueKind.String && property.Value.GetString() is { Length: > 0 } value)
            {
                target[name] = value;
            }
        }

        // Only touch the stored metadata when the panel actually rendered parameter fields. A client that
        // posts none must not be read as "the operator cleared them all".
        if (!sawAny)
        {
            return;
        }

        interaction.Alter<AIDeploymentParametersMetadata>(metadata =>
        {
            metadata.Values = chatValues;
            metadata.UtilityValues = utilityValues;
        });
    }

    /// <summary>
    /// Validates the settings payload before applying it. Return <c>null</c> if valid,
    /// or the invalid property name to trigger a validation error message.
    /// </summary>
    /// <param name="settings">The settings.</param>
    protected virtual string ValidateSettings(JsonElement settings)
    {
        return null;
    }

    /// <summary>
    /// Validates the data source filter in the settings payload with the registered <see cref="IODataValidator"/>,
    /// the same check the AI profile editor applies to its filter.
    /// </summary>
    /// <param name="services">The scoped service provider.</param>
    /// <param name="settings">The settings.</param>
    /// <returns><c>"filter"</c> when the filter is not a valid OData filter; otherwise, <see langword="null"/>.</returns>
    /// <remarks>
    /// An invalid filter rejects the whole save, so the caller gets an error and the interaction keeps the
    /// settings it had. Storing the filter anyway would let every later search fail or ignore it in silence.
    /// </remarks>
    private static string ValidateFilter(IServiceProvider services, JsonElement settings)
    {
        var filter = JsonHelper.GetString(settings, "filter");

        if (string.IsNullOrWhiteSpace(filter))
        {
            return null;
        }

        var validator = services.GetService<IODataValidator>();

        if (validator == null || validator.IsValidFilter(filter))
        {
            return null;
        }

        return "filter";
    }

    /// <summary>
    /// Stops the current conversation by cancelling the conversation CTS.
    /// </summary>
    // -------------------------------------------------------------------
    //  PUBLIC HUB METHODS - all virtual for framework-specific overrides
    // -------------------------------------------------------------------

    public virtual Task StopConversation()
    {
        if (Context.Items.TryGetValue(_conversationCtsKey, out var value) && value is CancellationTokenSource cts)
        {
            cts.Cancel();
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Streams a chat response for the given prompt.
    /// </summary>
    /// <remarks>
    /// The answer keeps going for a while when the connection drops, for example when the page is reloaded, so it is saved;
    /// a stop the user asks for ends it at once. The page that takes over follows it with <see cref="WatchAnswer"/> and
    /// stops it with <see cref="StopAnswer"/>.
    /// </remarks>
    /// <param name="itemId">The item id.</param>
    /// <param name="prompt">The prompt.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public virtual ChannelReader<CompletionPartialMessage> SendMessage(string itemId, string prompt, CancellationToken cancellationToken)
    {
        var channel = Channel.CreateUnbounded<CompletionPartialMessage>();
        var connectionAborted = Context?.ConnectionAborted ?? CancellationToken.None;
        var options = _services.GetService<IOptions<AGUIChatOptions>>()?.Value ?? new AGUIChatOptions();
        var turnCancellation = new AGUIRunCancellation(options.DisconnectedRunTimeout, cancellationToken, connectionAborted);

        // The turn can outlive the client, and with it what SignalR gave this hub. Clients is kept once it was read.
        _ = Clients;
        _turnContext = Context;
        _turnGroups = Groups;
        _turnRun = new ChatTurnRun(itemId, Context?.ConnectionId, cancellationToken, connectionAborted, turnCancellation);
        _ = RunTurnInScopeAsync(services => AnswerPromptAsync(channel.Writer, services, itemId, prompt, turnCancellation));

        return channel.Reader;
    }

    private async Task AnswerPromptAsync(
        ChannelWriter<CompletionPartialMessage> writer,
        IServiceProvider services,
        string itemId,
        string prompt,
        AGUIRunCancellation turnCancellation)
    {
        using (turnCancellation)
        {
            await HandlePromptAsync(writer, services, itemId, prompt, turnCancellation.Token);

            _turnRun.EndAnswer();

            // The page that took over loaded the interaction before the answer was saved, and joined its group.
            if (turnCancellation.ConnectionLost && !string.IsNullOrWhiteSpace(itemId))
            {
                await Clients.Group(GetInteractionGroupName(itemId)).AnswerEnded(itemId);
            }
        }
    }

    /// <summary>
    /// Follows an answer that goes on although its page is gone, for the page that took over. As long as a page asks, the
    /// answer is not cut off after <see cref="AGUIChatOptions.DisconnectedRunTimeout"/>. The page is told with
    /// <see cref="IChatInteractionHubClient.AnswerEnded"/> once the answer ended.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <returns><see langword="true"/> while such an answer is being written; otherwise, <see langword="false"/>. An answer
    /// that streams to an open page is not one.</returns>
    public virtual async Task<bool> WatchAnswer(string itemId)
    {
        var isAnswering = false;

        if (!ChatTurnRun.HasLeftAnswer(itemId))
        {
            return false;
        }

        await RunInScopeAsync(async services =>
        {
            // The page asks again and again, so an interaction that was deleted meanwhile is no error.
            if (await services.GetRequiredService<ICatalogManager<ChatInteraction>>().FindByIdAsync(itemId) is null)
            {
                return;
            }

            var interaction = await FindAccessibleInteractionAsync(services, itemId);

            isAnswering = interaction is not null && ChatTurnRun.KeepLeftAnswersGoing(interaction.ItemId);
        });

        return isAnswering;
    }

    /// <summary>
    /// Stops an answer that goes on although its page is gone. What it had is saved, marked as stopped.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    public virtual Task StopAnswer(string itemId)
    {
        return RunInScopeAsync(async services =>
        {
            var interaction = await FindAccessibleInteractionAsync(services, itemId);

            if (interaction is not null)
            {
                ChatTurnRun.StopLeftAnswers(interaction.ItemId);
            }
        });
    }

    /// <summary>
    /// Hands a message to the answer that is being written in a chat interaction, so the assistant takes it into account at
    /// its next step without losing the work it has done. The turn has to run in this process, for this connection.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="steerId">The id the client gives the message. The turn's partial messages name the message by it.</param>
    /// <param name="text">The message.</param>
    /// <returns>Whether the turn took the message. A turn takes one while the assistant works through tool calls; the client
    /// stops the turn and sends the message as the next one when it is not taken.</returns>
    public virtual async Task<SteerRunResult> SteerRun(string itemId, string steerId, string text)
    {
        var result = new SteerRunResult();

        if (string.IsNullOrWhiteSpace(text) || !SteeredTurn.IsValidId(steerId))
        {
            return result;
        }

        text = text.Trim();

        await RunInScopeAsync(async services =>
        {
            var interaction = await FindAccessibleInteractionAsync(services, itemId);

            if (interaction is null || ChatTurnRun.FindOpenSteering(interaction.ItemId, Context.ConnectionId) is not { } steering)
            {
                return;
            }

            var usesDelimiters = services.GetService<IOptions<PromptSecurityOptions>>()?.Value.EnableChatInteractionInputDelimiters == true;

            result.IsAccepted = steering.TryAdd(new SteerMessage(steerId, text, usesDelimiters ? UserInputDelimiters.Wrap(text) : text));
        });

        return result;
    }

    /// <summary>
    /// Takes back a message <see cref="SteerRun"/> accepted, when the client stops the turn or lost its answer.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="steerId">The id the client gave the message.</param>
    /// <returns><see langword="true"/> when the message is part of the conversation already; <see langword="false"/> when it
    /// is not and never will be, so the client can send it.</returns>
    public virtual async Task<bool> WithdrawSteer(string itemId, string steerId)
    {
        var isApplied = false;

        if (!SteeredTurn.IsValidId(steerId))
        {
            return isApplied;
        }

        await RunInScopeAsync(async services =>
        {
            var interaction = await FindAccessibleInteractionAsync(services, itemId);

            if (interaction is null)
            {
                return;
            }

            var isWithdrawn = await ChatTurnRun.WithdrawSteerAsync(interaction.ItemId, steerId, Context.ConnectionAborted);

            if (isWithdrawn is not null)
            {
                isApplied = !isWithdrawn.Value;

                return;
            }

            // The turn is over: the message is in the conversation, or the turn ended without it.
            var prompts = await services.GetRequiredService<IChatInteractionPromptStore>().GetPromptsAsync(interaction.ItemId);

            isApplied = prompts.Any(prompt => prompt.TryGet<SteerMetadata>(out var metadata) && metadata.SteerId == steerId);
        });

        return isApplied;
    }

    private async Task<ChatInteraction> FindAccessibleInteractionAsync(IServiceProvider services, string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(itemId)));

            return null;
        }

        var interaction = await services.GetRequiredService<ICatalogManager<ChatInteraction>>().FindByIdAsync(itemId);

        if (interaction is null)
        {
            await Clients.Caller.ReceiveError(GetInteractionNotFoundMessage());

            return null;
        }

        if (!await AuthorizeAsync(services, interaction))
        {
            await Clients.Caller.ReceiveError(GetNotAuthorizedMessage());

            return null;
        }

        return interaction;
    }

    /// <summary>
    /// Loads an existing interaction and sends its messages to the caller.
    /// Also joins the caller to the interaction's SignalR group for deferred responses.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    public virtual async Task LoadInteraction(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(itemId)));

            return;
        }

        await RunInScopeAsync(async services =>
        {
            var interactionManager = services.GetRequiredService<ICatalogManager<ChatInteraction>>();
            var promptStore = services.GetRequiredService<IChatInteractionPromptStore>();

            var interaction = await interactionManager.FindByIdAsync(itemId);
            if (interaction is null)
            {
                await Clients.Caller.ReceiveError(GetInteractionNotFoundMessage());

                return;
            }

            if (!await AuthorizeAsync(services, interaction))
            {
                await Clients.Caller.ReceiveError(GetNotAuthorizedMessage());

                return;
            }

            // Joined before the messages are read, so the end of an answer that is saved in between is not missed.
            await Groups.AddToGroupAsync(Context.ConnectionId, GetInteractionGroupName(interaction.ItemId));

            var prompts = await promptStore.GetPromptsAsync(itemId);
            await Clients.Caller.LoadInteraction(CreateInteractionPayload(interaction, prompts));
        });
    }

    /// <summary>
    /// Saves interaction settings from a JSON payload.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="settings">The settings.</param>
    public virtual async Task SaveSettings(string itemId, JsonElement settings)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(itemId)));

            return;
        }

        await RunInScopeAsync(async services =>
        {
            var interactionManager = services.GetRequiredService<ICatalogManager<ChatInteraction>>();
            var settingsHandlers = services.GetRequiredService<IEnumerable<IChatInteractionSettingsHandler>>();

            var interaction = await interactionManager.FindByIdAsync(itemId);
            if (interaction == null)
            {
                await Clients.Caller.ReceiveError(GetInteractionNotFoundMessage());

                return;
            }

            if (!await AuthorizeAsync(services, interaction))
            {
                await Clients.Caller.ReceiveError(GetNotAuthorizedMessage());

                return;
            }

            var invalidSetting = ValidateSettings(settings) ?? ValidateFilter(services, settings);
            if (invalidSetting != null)
            {
                await Clients.Caller.ReceiveError(GetSettingsValidationMessage(invalidSetting));

                return;
            }

            // The saved selection is read before any handler runs, so what a handler changes cannot decide what is kept.
            _savedSelection = SavedSelection.From(interaction);

            try
            {
                foreach (var handler in settingsHandlers)
                {
                    await handler.UpdatingAsync(interaction, settings);
                }

                await ApplyCoreSettingsAsync(services, interaction, settings);
            }
            finally
            {
                _savedSelection = null;
            }

            if (Logger.IsEnabled(LogLevel.Debug))
            {
                Logger.LogDebug(
                    "Saving chat interaction settings for '{InteractionId}' with data source '{DataSourceId}', strictness '{Strictness}', top documents '{TopNDocuments}', and in-scope '{IsInScope}'.",
                    interaction.ItemId,
                    JsonHelper.GetString(settings, "dataSourceId"),
                    JsonHelper.GetInt(settings, "strictness"),
                    JsonHelper.GetInt(settings, "topNDocuments"),
                    JsonHelper.GetBool(settings, "isInScope"));
            }

            await interactionManager.UpdateAsync(interaction);
            await CommitChangesAsync(services);

            foreach (var handler in settingsHandlers)
            {
                await handler.UpdatedAsync(interaction, settings);
            }

            await Clients.Caller.SettingsSaved(interaction.ItemId, interaction.Title);
        });
    }

    /// <summary>
    /// Clears the chat history (prompts) while keeping uploaded documents, parameters, and tools intact.
    /// AI-generated downloadable files attached to the cleared messages are removed so they do not linger
    /// in storage.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    public virtual async Task ClearHistory(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(itemId)));

            return;
        }

        await RunInScopeAsync(async services =>
        {
            var interactionManager = services.GetRequiredService<ICatalogManager<ChatInteraction>>();
            var promptStore = services.GetRequiredService<IChatInteractionPromptStore>();

            var interaction = await interactionManager.FindByIdAsync(itemId);
            if (interaction == null)
            {
                await Clients.Caller.ReceiveError(GetInteractionNotFoundMessage());

                return;
            }

            if (!await AuthorizeAsync(services, interaction))
            {
                await Clients.Caller.ReceiveError(GetNotAuthorizedMessage());

                return;
            }

            // The page stops the answer that is being written before it clears the history. One that goes on without its
            // page is stopped here. What they had is saved first, or it would come back in the cleared history.
            ChatTurnRun.StopLeftAnswers(itemId);
            await ChatTurnRun.WaitForEarlierAsync(itemId, next: null, _timeProvider, CancellationToken.None);

            var clearedPrompts = await promptStore.GetPromptsAsync(itemId);

            await promptStore.DeleteAllPromptsAsync(itemId);

            var historyHandlers = services.GetRequiredService<IEnumerable<IChatInteractionHistoryHandler>>();

            foreach (var handler in historyHandlers)
            {
                await handler.HistoryClearedAsync(interaction, clearedPrompts);
            }

            await CommitChangesAsync(services);
            await Clients.Caller.HistoryCleared(interaction.ItemId);
        });
    }

    /// <summary>
    /// Handles a user-initiated action on a chat notification system message.
    /// Dispatches to registered <see cref="IChatNotificationActionHandler"/> implementations.
    /// </summary>
    /// <param name="sessionId">The session id.</param>
    /// <param name="notificationType">The notification type.</param>
    /// <param name="actionName">The action name.</param>
    public virtual async Task HandleNotificationAction(string sessionId, string notificationType, string actionName)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(actionName))
        {
            return;
        }

        await RunInScopeAsync(async services =>
        {
            try
            {
                // The handlers change the interaction by its id (they end it, or send it to another response handler), so
                // the caller must be allowed to use it, as every other method of the hub requires.
                var interaction = await services.GetRequiredService<ICatalogManager<ChatInteraction>>().FindByIdAsync(sessionId);

                if (interaction is null || !await AuthorizeAsync(services, interaction))
                {
                    return;
                }

                var handler = services.GetKeyedService<IChatNotificationActionHandler>(actionName);
                if (handler is null)
                {
                    Logger.LogWarning("No notification action handler found for action '{ActionName}'.", actionName);

                    return;
                }

                var context = new ChatNotificationActionContext
                {
                    SessionId = sessionId,
                    NotificationType = notificationType,
                    ActionName = actionName,
                    ChatType = GetChatContextType(),
                    ConnectionId = Context.ConnectionId,
                    Services = services,
                };

                await handler.HandleAsync(context);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "An error occurred while handling notification action '{ActionName}'.", actionName);
                try
                {
                    await Clients.Caller.ReceiveError(GetNotificationActionErrorMessage());
                }
                catch
                {
                    // Best-effort error reporting.
                }
            }
        });
    }

    /// <summary>
    /// Starts a speech-to-speech realtime conversation for a chat interaction, using the site-configured
    /// realtime deployment. The caller streams PCM16 microphone audio (Base64) and receives assistant audio
    /// plus a both-ends transcript through the existing conversation client methods; each completed turn is
    /// persisted to the interaction's history.
    /// </summary>
    /// <param name="itemId">The interaction item id.</param>
    /// <param name="audioChunks">The stream of Base64-encoded PCM16 microphone audio chunks.</param>
    /// <param name="voice">An optional voice id override.</param>
    /// <param name="language">An optional BCP-47 language hint for input-audio transcription.</param>
    public virtual async Task StartRealtimeConversation(string itemId, IAsyncEnumerable<string> audioChunks, string voice = null, string language = null, int? silenceDurationMs = null, float? vadThreshold = null, bool allowInterruption = true)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(itemId)));

            return;
        }

        var connectionId = Context.ConnectionId;
        var cancellationToken = Context.ConnectionAborted;
        try
        {
            await RunInScopeAsync(async services =>
            {
                using var invocationScope = AIInvocationScope.Begin();

                var prepared = await PrepareRealtimeSessionAsync(services, itemId, cancellationToken);
                if (prepared is null)
                {
                    return;
                }

                var (interaction, interactionManager, realtimeDeploymentName) = prepared.Value;

                var promptStore = services.GetRequiredService<IChatInteractionPromptStore>();
                var runner = services.GetRequiredService<RealtimeChatSessionRunner>();
                var sink = new SignalRRealtimeConversationSink(Clients.Caller, _timeProvider);
                var turnStore = new ChatInteractionRealtimeTurnStore(promptStore);

                var runContext = await CreateRealtimeRunContextAsync(services, connectionId, interaction, interactionManager, realtimeDeploymentName, voice, language, silenceDurationMs, vadThreshold, allowInterruption, cancellationToken);

                try
                {
                    await runner.RunAsync(runContext, turnStore, DecodeBase64AudioAsync(audioChunks, cancellationToken), sink, cancellationToken);
                }
                finally
                {
                    services.GetRequiredService<RealtimeSessionRegistry>().Remove(connectionId);
                }

                await CommitChangesAsync(services);
            });
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
            {
                Logger.LogDebug("Realtime conversation was cancelled.");

                return;
            }

            Logger.LogError(ex, "An error occurred during realtime conversation mode.");
            try
            {
                await Clients.Caller.ReceiveError(GetConversationErrorMessage());
            }
            catch (Exception writeEx)
            {
                Logger.LogWarning(writeEx, "Failed to write realtime conversation error message.");
            }
        }
    }

    /// <summary>
    /// Starts a realtime (speech-to-speech) conversation over a server-relay WebRTC transport. The browser peers
    /// with the hub (Opus audio), while the hub keeps driving the provider session over WebSocket exactly as the
    /// SignalR/PCM transport does — the orchestrator, tools, and persistence are unchanged. The SDP answer and
    /// trickled ICE candidates are delivered via the client callbacks; the invocation stays open for the session.
    /// </summary>
    public virtual async Task StartRealtimeWebRtc(string itemId, string offerSdp, string voice = null, string language = null, int? silenceDurationMs = null, float? vadThreshold = null, bool allowInterruption = true)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(itemId)));

            return;
        }

        if (string.IsNullOrWhiteSpace(offerSdp))
        {
            await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(offerSdp)));

            return;
        }

        var connectionId = Context.ConnectionId;
        var cancellationToken = Context.ConnectionAborted;

        try
        {
            await RunInScopeAsync(async services =>
            {
                using var invocationScope = AIInvocationScope.Begin();

                var peerFactory = services.GetService<IWebRtcRealtimePeerFactory>();
                if (peerFactory is null || !RealtimeTransportSettings.IsWebRtcEnabled(services))
                {
                    await Clients.Caller.ReceiveError(GetWebRtcNotAvailableMessage());

                    return;
                }

                var prepared = await PrepareRealtimeSessionAsync(services, itemId, cancellationToken);
                if (prepared is null)
                {
                    return;
                }

                var (interaction, interactionManager, realtimeDeploymentName) = prepared.Value;

                var registry = services.GetRequiredService<WebRtcRealtimePeerRegistry>();
                var caller = Clients.Caller;

                await using var peer = await peerFactory.CreateAsync(offerSdp, await GetIceServersAsync(services, cancellationToken), cancellationToken);
                // A second voice session on the same connection displaces the first; dispose it rather than
                // leaving a live peer holding its sockets and pacing loop for the rest of the connection.
                var displaced = registry.Add(connectionId, peer);
                if (displaced is not null)
                {
                    Logger.LogWarning("A second realtime WebRTC session started on connection {ConnectionId}; stopping the previous peer.", connectionId);
                    await displaced.DisposeAsync();
                }

                var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                peer.IceCandidateGenerated += candidate =>
                {
                    _ = caller.ReceiveRealtimeIceCandidate(candidate.Candidate, candidate.SdpMid, candidate.SdpMLineIndex);
                };
                peer.Connected += () => connected.TrySetResult();
                peer.Closed += () => connected.TrySetException(new OperationCanceledException("The WebRTC peer closed before connecting."));

                try
                {
                    await caller.ReceiveRealtimeAnswer(peer.AnswerSdp);

                    // Wait for ICE to connect before starting the session.
                    await connected.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);

                    var promptStore = services.GetRequiredService<IChatInteractionPromptStore>();
                    var runner = services.GetRequiredService<RealtimeChatSessionRunner>();
                    var innerSink = new SignalRRealtimeConversationSink(caller, _timeProvider);
                    var sink = new WebRtcRealtimeConversationSink(innerSink, peer);
                    var turnStore = new ChatInteractionRealtimeTurnStore(promptStore);

                    var runContext = await CreateRealtimeRunContextAsync(services, connectionId, interaction, interactionManager, realtimeDeploymentName, voice, language, silenceDurationMs, vadThreshold, allowInterruption, cancellationToken);

                    var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

                    // Cancel the session promptly if the peer drops. The peer can raise Closed during its own
                    // disposal (after this scope has already torn the session down and disposed the source), so
                    // guard against a disposed source to avoid faulting the hub method on teardown.
                    void CancelSession()
                    {
                        try
                        {
                            sessionCts.Cancel();
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                    }

                    peer.Closed += CancelSession;

                    try
                    {
                        await runner.RunAsync(runContext, turnStore, peer.ReadAudioAsync(sessionCts.Token), sink, sessionCts.Token);

                        await CommitChangesAsync(services);
                    }
                    finally
                    {
                        services.GetRequiredService<RealtimeSessionRegistry>().Remove(connectionId);
                        peer.Closed -= CancelSession;
                        sessionCts.Dispose();
                    }
                }
                finally
                {
                    registry.Remove(connectionId);
                }
            });
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException or TimeoutException)
            {
                Logger.LogDebug("Realtime WebRTC conversation ended or timed out before connecting.");

                return;
            }

            Logger.LogError(ex, "An error occurred during realtime WebRTC conversation mode.");
            try
            {
                await Clients.Caller.ReceiveError(GetConversationErrorMessage());
            }
            catch (Exception writeEx)
            {
                Logger.LogWarning(writeEx, "Failed to write realtime WebRTC conversation error message.");
            }
        }
    }

    /// <summary>
    /// Gets the ICE (STUN/TURN) servers the browser should use for its side of the server-relay WebRTC peer.
    /// Called immediately before the peer is created so any ephemeral TURN credentials are freshly minted rather
    /// than baked into the page at render time — and so the browser actually uses the configured TURN relay
    /// instead of a public STUN server, which is the difference between connecting and silently falling back to
    /// the WebSocket transport on a strict NAT.
    /// </summary>
    public virtual async Task<IReadOnlyList<RealtimeIceServerModel>> GetRealtimeIceServers()
    {
        IReadOnlyList<RealtimeIceServerModel> servers = [];

        await RunInScopeAsync(async services =>
        {
            servers = [.. (await GetIceServersAsync(services)).Select(RealtimeIceServerModel.From)];
        });

        return servers;
    }

    /// <summary>
    /// Applies turn-taking settings to the caller's running realtime session. Barge-in and the voice-activity
    /// knobs are enforced by the browser's microphone gate, the server's input pump and the provider's own turn
    /// detection at the same time; without this, changing them mid-conversation moved only the browser's half and
    /// left the three disagreeing until the user started a new session.
    /// </summary>
    /// <param name="allowInterruption">Whether the user may talk over the assistant.</param>
    /// <param name="silenceDurationMs">The silence, in milliseconds, that ends a user turn, or null to keep the current value.</param>
    /// <param name="vadThreshold">The voice-activity detection threshold (0.0-1.0), or null to keep the current value.</param>
    public virtual Task UpdateRealtimeSettings(bool allowInterruption, int? silenceDurationMs = null, float? vadThreshold = null)
    {
        var connectionId = Context.ConnectionId;
        var cancellationToken = Context.ConnectionAborted;

        return RunInScopeAsync(async services =>
        {
            var registry = services.GetRequiredService<RealtimeSessionRegistry>();
            var control = registry.Get(connectionId);

            if (control is null)
            {
                return;
            }

            try
            {
                await control.ApplyTurnDetectionAsync(allowInterruption, silenceDurationMs, vadThreshold, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A settings change must never end a conversation in progress.
                Logger.LogWarning(ex, "Failed to apply realtime settings to the active session.");
            }
        });
    }

    /// <summary>
    /// Changes how fast the assistant speaks in the caller's running realtime session, from its next reply. Set by
    /// the user from the voice settings; every conversation starts at the model's normal pace.
    /// </summary>
    /// <param name="speed">The speed, as a multiple of the model's normal pace; clamped to <see cref="RealtimeSpeechSpeedRange"/>.</param>
    public virtual Task UpdateRealtimeSpeechSpeed(double speed)
    {
        var connectionId = Context.ConnectionId;
        var cancellationToken = Context.ConnectionAborted;

        return RunInScopeAsync(async services =>
        {
            var control = services.GetRequiredService<RealtimeSessionRegistry>().Get(connectionId);

            if (control is null)
            {
                return;
            }

            try
            {
                await control.ApplySpeechSpeedAsync(speed, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A settings change must never end a conversation in progress.
                Logger.LogWarning(ex, "Failed to apply the speaking speed to the active realtime session.");
            }
        });
    }

    /// <summary>
    /// Adds a trickled ICE candidate from the browser to the active server-relay WebRTC peer for this connection.
    /// </summary>
    public virtual Task AddRealtimeIceCandidate(string candidate, string sdpMid, int sdpMLineIndex)
    {
        var connectionId = Context.ConnectionId;

        return RunInScopeAsync(services =>
        {
            var registry = services.GetRequiredService<WebRtcRealtimePeerRegistry>();
            registry.AddIceCandidate(connectionId, new WebRtcIceCandidate
            {
                Candidate = candidate,
                SdpMid = sdpMid,
                SdpMLineIndex = sdpMLineIndex,
            });

            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// Validates the interaction and resolves the realtime deployment shared by both realtime transports. Sends a
    /// client error and returns null when the session cannot start.
    /// </summary>
    private async Task<(ChatInteraction Interaction, ICatalogManager<ChatInteraction> Manager, string RealtimeDeploymentName)?> PrepareRealtimeSessionAsync(
        IServiceProvider services,
        string itemId,
        CancellationToken cancellationToken)
    {
        var interactionManager = services.GetRequiredService<ICatalogManager<ChatInteraction>>();
        var interaction = await interactionManager.FindByIdAsync(itemId, cancellationToken);
        if (interaction is null)
        {
            await Clients.Caller.ReceiveError(GetInteractionNotFoundMessage());

            return null;
        }

        if (!await AuthorizeAsync(services, interaction))
        {
            await Clients.Caller.ReceiveError(GetNotAuthorizedMessage());

            return null;
        }

        // Conversation mode — a site setting for interactions — decides that this is a voice conversation, and
        // the interaction's own conversation deployment names the model that carries it. The chat deployment is
        // only the text model, so typed and spoken turns share one interaction.
        var conversation = await ResolveInteractionConversationModeAsync(services, interaction, cancellationToken);

        if (conversation.ChatMode != ChatMode.Conversation)
        {
            await Clients.Caller.ReceiveError(GetConversationNotEnabledMessage());

            return null;
        }

        if (!conversation.RealtimeEnabled)
        {
            await Clients.Caller.ReceiveError(conversation.IsMisconfigured
                ? GetConversationDeploymentNotRealtimeMessage(conversation.RequestedDeploymentName)
                : GetNoRealtimeDeploymentMessage());

            return null;
        }

        var realtimeDeploymentName = conversation.RealtimeDeploymentName;

        await Groups.AddToGroupAsync(Context.ConnectionId, GetInteractionGroupName(interaction.ItemId), cancellationToken);

        return (interaction, interactionManager, realtimeDeploymentName);
    }

    /// <summary>
    /// Builds the <see cref="RealtimeChatRunContext"/> shared by both realtime transports.
    /// </summary>
    private async Task<RealtimeChatRunContext> CreateRealtimeRunContextAsync(
        IServiceProvider services,
        string connectionId,
        ChatInteraction interaction,
        ICatalogManager<ChatInteraction> interactionManager,
        string realtimeDeploymentName,
        string voice,
        string language,
        int? silenceDurationMs,
        float? vadThreshold,
        bool allowInterruption,
        CancellationToken cancellationToken)
    {
        var deploymentSettings = await GetDeploymentSettingsAsync(services);
        // The caller's voice, then the interaction's own choice, then the persona's, then the deployment default.
        var explicitVoice = !string.IsNullOrWhiteSpace(voice)
            ? voice
            : interaction.RealtimeVoiceName;
        var effectiveVoice = await services.SelectPersonaVoiceAsync(
            await services.ResolvePersonaAsync(interaction, cancellationToken),
            explicitVoice,
            realtimeDeploymentName,
            deploymentSettings.DefaultRealtimeVoiceId,
            cancellationToken);

        var titleUpdated = false;

        return new RealtimeChatRunContext
        {
            Resource = interaction,
            SessionId = interaction.ItemId,
            Interaction = interaction,
            RealtimeDeploymentName = realtimeDeploymentName,
            SilenceDurationMs = silenceDurationMs,
            VadThreshold = vadThreshold,
            AllowInterruption = allowInterruption,
            IdleTimeout = RealtimeTransportSettings.GetIdleTimeout(services),
            MaxSessionDuration = RealtimeTransportSettings.GetMaxSessionDuration(services),
            AcknowledgementDelay = RealtimeTransportSettings.GetGroundingAcknowledgementDelay(services),
            ResponseWatchdogTimeout = RealtimeTransportSettings.GetGroundingResponseWatchdog(services),
            Voice = effectiveVoice,
            SpeechLanguage = language,
            ReplyLanguage = RealtimeReplyLanguage.Resolve(language, Context.GetHttpContext()),
            OnUserUtteranceAsync = async (text, turnCancellationToken) =>
            {
                if (!titleUpdated && string.IsNullOrEmpty(interaction.Title))
                {
                    titleUpdated = true;
                    interaction.Title = text.Length > 255 ? text[..255] : text;
                    await interactionManager.UpdateAsync(interaction, cancellationToken: turnCancellationToken);
                }
            },
            OnAssistantCompletedAsync = async _ =>
            {
                // Commit at each turn boundary so a dropped connection still records history.
                await CommitChangesAsync(services);
            },
            // Publish the live session so UpdateRealtimeSettings — which arrives on a different hub invocation —
            // can reach it.
            OnSessionStarted = control => services.GetRequiredService<RealtimeSessionRegistry>().Add(connectionId, control),
        };
    }

    /// <summary>
    /// Gets the ICE (STUN/TURN) servers offered to the browser for the server-relay WebRTC peer, and used by
    /// that peer itself so the two never disagree about which relay to use.
    /// </summary>
    /// <remarks>
    /// Asynchronous because a hosted TURN service mints its credentials over HTTP. A deployment that names its
    /// servers in configuration resolves without any I/O.
    /// </remarks>
    private static ValueTask<IReadOnlyList<WebRtcIceServer>> GetIceServersAsync(IServiceProvider services, CancellationToken cancellationToken = default)
        => RealtimeWebRtcIceServers.ResolveAsync(services, cancellationToken);

    /// <summary>
    /// Gets the message returned when the WebRTC transport is not available on the server.
    /// </summary>
    protected virtual string GetWebRtcNotAvailableMessage()
    {
        return "The WebRTC realtime transport is not available on this server.";
    }

    /// <summary>
    /// Gets the message returned when no realtime deployment can be resolved.
    /// </summary>
    protected virtual string GetNoRealtimeDeploymentMessage()
    {
        return "No realtime deployment is available. Set a default realtime deployment under Settings, or configure an AI deployment whose model declares the 'realtime' capability.";
    }

    /// <summary>
    /// Gets the message returned when the interaction names a conversation deployment that cannot run a
    /// realtime session.
    /// </summary>
    /// <param name="deploymentName">The deployment the interaction named.</param>
    /// <remarks>
    /// Naming the deployment matters. The realtime slot falls through to the site default when the name it is
    /// given does not qualify, so without this the user would get a working conversation on a model they did
    /// not choose and no indication that their choice was ignored.
    /// </remarks>
    protected virtual string GetConversationDeploymentNotRealtimeMessage(string deploymentName)
    {
        return $"The conversation deployment '{deploymentName}' is not available for realtime (speech-to-speech) conversations. Choose a deployment whose model declares the 'realtime' capability, or clear the selection to use the site default.";
    }

    /// <summary>
    /// Resolves how an interaction carries its conversation, so both realtime transports and the chat
    /// surfaces agree on the answer.
    /// </summary>
    /// <param name="services">The scoped service provider.</param>
    /// <param name="interaction">The interaction.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    protected virtual async ValueTask<ConversationModeResolution> ResolveInteractionConversationModeAsync(
        IServiceProvider services,
        ChatInteraction interaction,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(interaction);

        var chatMode = await GetChatModeAsync(services);
        var deploymentSettings = await GetDeploymentSettingsAsync(services);

        return await services.GetRequiredService<IAIDeploymentManager>().ResolveConversationModeAsync(
            chatMode,
            interaction.ConversationDeploymentName,
            interaction.ChatDeploymentName,
            !string.IsNullOrWhiteSpace(deploymentSettings.DefaultSpeechToTextDeploymentName),
            !string.IsNullOrWhiteSpace(deploymentSettings.DefaultTextToSpeechDeploymentName),
            chatModeIsSiteWide: true,
            cancellationToken);
    }

    /// <summary>
    /// Decodes a stream of Base64 text frames into raw PCM16 audio chunks, skipping any malformed frame.
    /// </summary>
    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> DecodeBase64AudioAsync(
        IAsyncEnumerable<string> chunks,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var chunk in chunks.WithCancellation(cancellationToken))
        {
            byte[] bytes;

            try
            {
                bytes = Convert.FromBase64String(chunk);
            }
            catch (FormatException)
            {
                continue;
            }

            yield return bytes;
        }
    }

    /// <summary>
    /// Starts a real-time conversation with speech-to-text transcription and
    /// text-to-speech synthesis.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="audioChunks">The audio chunks.</param>
    /// <param name="audioFormat">The audio format.</param>
    /// <param name="language">The language.</param>
    public virtual async Task StartConversation(string itemId, IAsyncEnumerable<string> audioChunks, string audioFormat = null, string language = null)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(itemId)));

            return;
        }

        var cancellationToken = Context.ConnectionAborted;
        try
        {
            await RunInScopeAsync(async services =>
            {
                var interactionManager = services.GetRequiredService<ICatalogManager<ChatInteraction>>();
                var deploymentManager = services.GetRequiredService<IAIDeploymentManager>();
                var clientFactory = services.GetRequiredService<IAIClientFactory>();

                var interaction = await interactionManager.FindByIdAsync(itemId);
                if (interaction is null)
                {
                    await Clients.Caller.ReceiveError(GetInteractionNotFoundMessage());

                    return;
                }

                if (!await AuthorizeAsync(services, interaction))
                {
                    await Clients.Caller.ReceiveError(GetNotAuthorizedMessage());

                    return;
                }

                var chatMode = await GetChatModeAsync(services);
                if (chatMode != ChatMode.Conversation)
                {
                    await Clients.Caller.ReceiveError(GetConversationNotEnabledMessage());

                    return;
                }

                var deploymentSettings = await GetDeploymentSettingsAsync(services);

                var speechToTextDeployment = await deploymentManager.ResolveSlotAsync(AIDeploymentSlotNames.SpeechToText);
                if (speechToTextDeployment is null)
                {
                    await Clients.Caller.ReceiveError(GetNoSttDeploymentMessage());

                    return;
                }

                var textToSpeechDeployment = await deploymentManager.ResolveSlotAsync(AIDeploymentSlotNames.TextToSpeech);
                if (textToSpeechDeployment is null)
                {
                    await Clients.Caller.ReceiveError(GetNoTtsDeploymentMessage());

                    return;
                }

                using var speechToTextClient = await clientFactory.CreateSpeechToTextClientAsync(speechToTextDeployment);
                using var textToSpeechClient = await clientFactory.CreateTextToSpeechClientAsync(textToSpeechDeployment);

                // The interaction's realtime voice belongs to its conversation deployment, not to this
                // text-to-speech deployment, so only the persona's voice can stand in for the default here.
                var persona = await services.ResolvePersonaAsync(interaction, cancellationToken);
                var effectiveVoiceName = await services.SelectPersonaVoiceAsync(persona, null, textToSpeechDeployment.Name, deploymentSettings.DefaultTextToSpeechVoiceId, cancellationToken);
                var speechLanguage = !string.IsNullOrWhiteSpace(language)
                    ? language
                    : persona?.Language ?? "en-US";

                using var conversationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Context.Items[_conversationCtsKey] = conversationCts;

                try
                {
                    await RunConversationLoopAsync(
                        itemId, audioChunks, audioFormat, speechLanguage,
                        speechToTextClient, textToSpeechClient, effectiveVoiceName,
                        services, conversationCts.Token);
                }
                finally
                {
                    Context.Items.Remove(_conversationCtsKey);
                }
            });
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
            {
                Logger.LogDebug("Conversation was cancelled.");

                return;
            }

            Logger.LogError(ex, "An error occurred during conversation mode.");
            try
            {
                await Clients.Caller.ReceiveError(GetConversationErrorMessage());
            }
            catch (Exception writeEx)
            {
                Logger.LogWarning(writeEx, "Failed to write conversation error message.");
            }
        }
    }

    /// <summary>
    /// Streams audio chunks for speech-to-text transcription.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="audioChunks">The audio chunks.</param>
    /// <param name="audioFormat">The audio format.</param>
    /// <param name="language">The language.</param>
    public virtual async Task SendAudioStream(string itemId, IAsyncEnumerable<string> audioChunks, string audioFormat = null, string language = null)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(itemId)));

            return;
        }

        var cancellationToken = Context.ConnectionAborted;
        try
        {
            await RunInScopeAsync(async services =>
            {
                var interactionManager = services.GetRequiredService<ICatalogManager<ChatInteraction>>();
                var deploymentManager = services.GetRequiredService<IAIDeploymentManager>();
                var clientFactory = services.GetRequiredService<IAIClientFactory>();

                var interaction = await interactionManager.FindByIdAsync(itemId);
                if (interaction is null)
                {
                    await Clients.Caller.ReceiveError(GetInteractionNotFoundMessage());

                    return;
                }

                if (!await AuthorizeAsync(services, interaction))
                {
                    await Clients.Caller.ReceiveError(GetNotAuthorizedMessage());

                    return;
                }

                var speechToTextDeployment = await deploymentManager.ResolveSlotAsync(AIDeploymentSlotNames.SpeechToText);
                if (speechToTextDeployment is null)
                {
                    await Clients.Caller.ReceiveError(GetNoSttDeploymentMessage());

                    return;
                }

                using var speechToTextClient = await clientFactory.CreateSpeechToTextClientAsync(speechToTextDeployment);
                var speechLanguage = !string.IsNullOrWhiteSpace(language) ? language : "en-US";
                await StreamTranscriptionAsync(speechToTextClient, itemId, audioChunks, audioFormat, speechLanguage, cancellationToken);
            });
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
            {
                Logger.LogDebug("Audio transcription was cancelled.");

                return;
            }

            Logger.LogError(ex, "An error occurred while transcribing audio.");
            try
            {
                await Clients.Caller.ReceiveError(GetTranscriptionErrorMessage(ex));
            }
            catch (Exception writeEx)
            {
                Logger.LogWarning(writeEx, "Failed to write transcription error message.");
            }
        }
    }

    /// <summary>
    /// Synthesizes the given text as speech and streams audio chunks to the caller.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="text">The text.</param>
    /// <param name="voiceName">The voice name.</param>
    public virtual async Task SynthesizeSpeech(string itemId, string text, string voiceName = null)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(itemId)));

            return;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(text)));

            return;
        }

        if (text.Length > MaxSpeechTextLength)
        {
            await Clients.Caller.ReceiveError(GetSpeechTextTooLongMessage());

            return;
        }

        var cancellationToken = Context.ConnectionAborted;
        try
        {
            await RunInScopeAsync(async services =>
            {
                var interactionManager = services.GetRequiredService<ICatalogManager<ChatInteraction>>();
                var deploymentManager = services.GetRequiredService<IAIDeploymentManager>();
                var clientFactory = services.GetRequiredService<IAIClientFactory>();

                var interaction = await interactionManager.FindByIdAsync(itemId);
                if (interaction is null)
                {
                    await Clients.Caller.ReceiveError(GetInteractionNotFoundMessage());

                    return;
                }

                if (!await AuthorizeAsync(services, interaction))
                {
                    await Clients.Caller.ReceiveError(GetNotAuthorizedMessage());

                    return;
                }

                var chatMode = await GetChatModeAsync(services);
                var isTtsPlaybackEnabled = await IsTextToSpeechPlaybackEnabledAsync(services);
                if (chatMode != ChatMode.Conversation && !isTtsPlaybackEnabled)
                {
                    await Clients.Caller.ReceiveError(GetTtsNotEnabledMessage());

                    return;
                }

                var deploymentSettings = await GetDeploymentSettingsAsync(services);
                var textToSpeechDeployment = await deploymentManager.ResolveSlotAsync(AIDeploymentSlotNames.TextToSpeech);
                if (textToSpeechDeployment is null)
                {
                    await Clients.Caller.ReceiveError(GetNoTtsDeploymentMessage());

                    return;
                }

                using var textToSpeechClient = await clientFactory.CreateTextToSpeechClientAsync(textToSpeechDeployment);
                var effectiveVoiceName = await services.SelectPersonaVoiceAsync(
                    await services.ResolvePersonaAsync(interaction, cancellationToken),
                    voiceName,
                    textToSpeechDeployment.Name,
                    deploymentSettings.DefaultTextToSpeechVoiceId,
                    cancellationToken);

                await StreamSpeechAsync(textToSpeechClient, itemId, text, effectiveVoiceName, cancellationToken);
            });
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
            {
                Logger.LogDebug("Speech synthesis was cancelled.");

                return;
            }

            Logger.LogError(ex, "An error occurred while synthesizing speech.");
            try
            {
                await Clients.Caller.ReceiveError(GetSpeechSynthesisErrorMessage(ex));
            }
            catch (Exception writeEx)
            {
                Logger.LogWarning(writeEx, "Failed to write speech synthesis error message.");
            }
        }
    }

    /// <summary>
    /// Gets the SignalR group name for a chat interaction.
    /// </summary>
    // -------------------------------------------------------------------
    //  PROTECTED IMPLEMENTATION - chat prompt processing pipeline
    // -------------------------------------------------------------------

    public static string GetInteractionGroupName(string itemId)
    {
        return $"chat-interaction-{itemId}";
    }

    /// <summary>
    /// Top-level handler for <see cref="SendMessage"/>. Validates input, resolves
    /// the interaction, and processes the streaming response.
    /// </summary>
    /// <param name="writer">The JSON writer.</param>
    /// <param name="services">The service collection.</param>
    /// <param name="itemId">The item id.</param>
    /// <param name="prompt">The prompt.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    protected virtual async Task HandlePromptAsync(
        ChannelWriter<CompletionPartialMessage> writer,
        IServiceProvider services,
        string itemId,
        string prompt,
        CancellationToken cancellationToken)
    {
        using var activity = CrestAppsTelemetry.ActivitySource.StartActivity("crestapps.chat.turn");
        activity?.SetTag(AITelemetry.SessionIdAttribute, itemId);

        using var logScope = Logger.BeginScope(new Dictionary<string, object>
        {
            ["InteractionId"] = itemId,
        });

        var startTimestamp = Stopwatch.GetTimestamp();
        var outcome = CrestAppsTelemetry.OutcomeOk;
        string responseHandler = null;
        ICatalogManager<ChatInteraction> turnInteractionManager = null;
        ChatInteraction turnInteraction = null;
        AIInvocationContext turnInvocationContext = null;

        try
        {
            using var invocationScope = AIInvocationScope.Begin();

            if (string.IsNullOrWhiteSpace(itemId))
            {
                await Clients.Caller.ReceiveError(GetRequiredFieldMessage("Interaction ID"));

                return;
            }

            // A message sent right after a Stop must find what the stopped answer had, so that turn saves first. An answer
            // whose page is gone goes on, and is waited for as well: it is part of what this message follows.
            await ChatTurnRun.WaitForEarlierAsync(itemId, _turnRun, _timeProvider, cancellationToken);

            var interactionManager = services.GetRequiredService<ICatalogManager<ChatInteraction>>();
            var interaction = await interactionManager.FindByIdAsync(itemId, cancellationToken);
            if (interaction == null)
            {
                await Clients.Caller.ReceiveError(GetInteractionNotFoundMessage());

                return;
            }

            turnInteractionManager = interactionManager;
            turnInteraction = interaction;
            turnInvocationContext = invocationScope.Context;

            if (!await AuthorizeAsync(services, interaction))
            {
                await Clients.Caller.ReceiveError(GetNotAuthorizedMessage());

                return;
            }

            if (string.IsNullOrWhiteSpace(prompt))
            {
                await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(prompt)));

                return;
            }

            prompt = prompt.Trim();

            // A connection that dropped while the turn waited for an earlier one cannot join anymore.
            if (_turnRun?.HasLostPage != true)
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, GetInteractionGroupName(interaction.ItemId), cancellationToken);
            }

            var promptStore = services.GetRequiredService<IChatInteractionPromptStore>();
            var handlerResolver = services.GetRequiredService<IChatResponseHandlerResolver>();

            var utcNow = GetUtcNow();
            var userPrompt = new ChatInteractionPrompt
            {
                ItemId = GenerateId(),
                ChatInteractionId = itemId,
                Role = ChatRole.User,
                Text = prompt,
                CreatedUtc = utcNow,
            };

            await promptStore.CreateAsync(userPrompt, cancellationToken);

            var needsTitleUpdate = string.IsNullOrEmpty(interaction.Title);
            if (needsTitleUpdate)
            {
                interaction.Title = prompt.Length > 255 ? prompt[..255] : prompt;
            }

            var existingPrompts = await promptStore.GetPromptsAsync(itemId);
            var conversationHistory = ChatConversationHistoryBuilder.Build(
                existingPrompts,
                userPrompt);

            var chatMode = await GetChatModeAsync(services);
            var handler = handlerResolver.Resolve(interaction.ResponseHandlerName, chatMode);

            responseHandler = handler.Name;
            Activity.Current?.SetTag(AITelemetry.ResponseHandlerTag, responseHandler);

            // The user's message and a new title are saved before any model runs, and the commit releases the store's
            // connection and the transaction the prompt query opened. A turn waits on the model for seconds, or for
            // minutes when the provider throttles, and holding a connection for that time drains the pool for every
            // other request. From here on the interaction is no longer tracked by the store, so a handler that changes
            // it leaves the save to this hub (see AICompletionContextKeys.SaveInteractionAfterTurn).
            if (needsTitleUpdate)
            {
                await interactionManager.UpdateAsync(interaction, cancellationToken: cancellationToken);
            }

            await CommitChangesAsync(services);

            invocationScope.Context.Items[AICompletionContextKeys.SaveInteractionAfterTurn] = false;

            var handlerContext = new ChatResponseHandlerContext
            {
                Prompt = prompt,
                ConnectionId = Context.ConnectionId,
                SessionId = interaction.ItemId,
                ChatType = GetChatContextType(),
                ConversationHistory = conversationHistory,
                Services = services,
                Interaction = interaction,
            };

            var handlerResult = await handler.HandleAsync(handlerContext, cancellationToken);

            if (handlerResult.IsDeferred)
            {
                await SaveInteractionChangesAsync(interactionManager, interaction, invocationScope.Context);
                await CommitChangesAsync(services);

                return;
            }

            // Building the handler's context reads the store again (deployments, data sources), which opens a new
            // connection. It is released before the answer streams, so the time the model takes is not spent holding it.
            await CommitChangesAsync(services);

            var assistantPrompt = CreateAssistantPrompt(itemId, handlerContext.AssistantAppearance, utcNow);

            using var builder = ZString.CreateStringBuilder();
            var contentItemIds = new HashSet<string>();
            var references = new Dictionary<string, AICompletionReference>();

            CollectStreamingReferences(services, handlerContext, references, contentItemIds);

            string lastResponseId = null;

            // The tool calls of the turn that an earlier assistant message was saved with, and the pictures it shows. A
            // message that joins the running turn ends the assistant message so far.
            var savedToolCallCount = 0;
            var shownReferences = new HashSet<string>();

            // Keeps the tool calls of the turn, which are saved with an answer the user stops. The page gets no AG-UI
            // events here, so none are written.
            var toolCallRecorder = new AGUIRunEventWriter(itemId, runId: null, (_, _) => ValueTask.CompletedTask);
            var steering = _turnRun is null
                ? null
                : new TurnSteering(ApplySteersAsync);

            try
            {
                BeginSteering(steering);

                try
                {
                    await foreach (var chunk in handlerResult.ResponseStream.WithCancellation(cancellationToken))
                    {
                        steering?.Observe(chunk);

                        if (chunk.Contents.Any(content => content is FunctionCallContent or FunctionResultContent))
                        {
                            await toolCallRecorder.WriteUpdateAsync(chunk, assistantPrompt.ItemId, CancellationToken.None);
                        }

                        if (string.IsNullOrEmpty(chunk.Text))
                        {
                            continue;
                        }

                        builder.Append(chunk.Text);
                        lastResponseId = chunk.ResponseId;
                        CollectStreamingReferences(services, handlerContext, references, contentItemIds);

                        var partialMessage = new CompletionPartialMessage
                        {
                            SessionId = interaction.ItemId,
                            MessageId = assistantPrompt.ItemId,
                            ResponseId = chunk.ResponseId,
                            Content = chunk.Text,
                            References = references,
                            Appearance = handlerContext.AssistantAppearance,
                        };

                        // Nobody reads the answer of a page that is gone, so its parts are not kept until it ends.
                        if (_turnRun?.HasLostPage != true)
                        {
                            await writer.WriteAsync(partialMessage, cancellationToken);
                        }
                    }
                }
                finally
                {
                    await EndSteeringAsync(steering, writer, interaction.ItemId, cancellationToken);
                }
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                await SaveStoppedAnswerAsync(services, assistantPrompt, GetToolCalls(), builder.ToString(), references, contentItemIds);

                throw;
            }

            if (await WasDeletedMeanwhileAsync(services, itemId))
            {
                return;
            }

            CollectStreamingReferences(services, handlerContext, references, contentItemIds);

            // The answer has streamed. A Stop click from here on only ends the stream on the client: the turn
            // must still be completed and committed, so the remaining work ignores the caller's token. A
            // cancelled token would otherwise fail even the channel write below, and lose the whole turn.

            // A picture the host has already drawn and stored must not depend on the model remembering to
            // write its marker. This is the rule generated downloads already follow — IsGenerated exists so
            // an exported file reaches the reader whether or not it was cited — applied to an image, which
            // is shown where its marker sits rather than listed underneath. Observed repeatedly: the answer
            // says "the previews are shown above" and writes no marker, so the reader is told about images
            // that were built, stored and served, and sees none of them.
            await WriteUncitedImagesAsync();

            if (builder.Length > 0)
            {
                assistantPrompt.Text = builder.ToString();
                assistantPrompt.References = references;
                await OnAssistantPromptCreatedAsync(services, assistantPrompt, contentItemIds);
                await promptStore.CreateAsync(assistantPrompt, CancellationToken.None);
            }

            await SaveInteractionChangesAsync(interactionManager, interaction, invocationScope.Context);
            await CommitChangesAsync(services);

            List<ChatTurnToolCall> GetToolCalls()
            {
                return toolCallRecorder.ToolCalls.Skip(savedToolCallCount).ToList();
            }

            async Task WriteUncitedImagesAsync()
            {
                var newReferences = references
                    .Where(reference => !shownReferences.Contains(reference.Key))
                    .ToDictionary(reference => reference.Key, reference => reference.Value);
                var trailingImageMarkers = BuildUncitedImageMarkers(builder.AsSpan(), newReferences);

                if (string.IsNullOrEmpty(trailingImageMarkers))
                {
                    return;
                }

                // Streamed as one more chunk rather than only appended to the stored text, so the images
                // appear in the answer being read now as well as after a reload.
                builder.Append(trailingImageMarkers);

                await writer.WriteAsync(
                    new CompletionPartialMessage
                    {
                        SessionId = interaction.ItemId,
                        MessageId = assistantPrompt.ItemId,
                        ResponseId = lastResponseId,
                        Content = trailingImageMarkers,
                        References = references,
                        Appearance = handlerContext.AssistantAppearance,
                    },
                    CancellationToken.None);
            }

            // Runs right before a round of the tool-calling loop, while the loop above waits for it. What the model reads
            // next is saved first: the answer so far, and then the messages that join the turn.
            async Task<bool> ApplySteersAsync(IReadOnlyList<SteerMessage> steers)
            {
                // The user stopped the turn. The messages go back to them.
                cancellationToken.ThrowIfCancellationRequested();

                if (await WasDeletedMeanwhileAsync(services, itemId))
                {
                    return false;
                }

                CollectStreamingReferences(services, handlerContext, references, contentItemIds);
                await WriteUncitedImagesAsync();

                var toolCalls = GetToolCalls();

                if (builder.Length > 0 || toolCalls.Count > 0)
                {
                    if (toolCalls.Count > 0)
                    {
                        assistantPrompt.Put(new ChatTurnToolActivity
                        {
                            ToolCalls = toolCalls,
                        });
                    }

                    assistantPrompt.Text = builder.ToString();
                    assistantPrompt.References = new Dictionary<string, AICompletionReference>(references);
                    await OnAssistantPromptCreatedAsync(services, assistantPrompt, contentItemIds);
                    await promptStore.CreateAsync(assistantPrompt, CancellationToken.None);
                }

                var messageTime = assistantPrompt.CreatedUtc;
                var appliedSteers = new List<AppliedSteerMessage>(steers.Count);

                foreach (var steer in steers)
                {
                    messageTime = SteeredTurn.GetNextMessageTime(GetUtcNow(), messageTime);

                    var steerPrompt = new ChatInteractionPrompt
                    {
                        ItemId = GenerateId(),
                        ChatInteractionId = itemId,
                        Role = ChatRole.User,
                        Text = steer.Text,
                        CreatedUtc = messageTime,
                    };

                    steerPrompt.Put(new SteerMetadata
                    {
                        SteerId = steer.Id,
                    });

                    await promptStore.CreateAsync(steerPrompt, CancellationToken.None);

                    appliedSteers.Add(new AppliedSteerMessage
                    {
                        SteerId = steer.Id,
                        MessageId = steerPrompt.ItemId,
                        Content = steer.Text,
                    });
                }

                // The commit also releases the store while the model works on the next round.
                await CommitChangesAsync(services);

                await writer.WriteAsync(
                    new CompletionPartialMessage
                    {
                        SessionId = interaction.ItemId,
                        MessageId = assistantPrompt.ItemId,
                        AppliedSteers = appliedSteers,
                    },
                    CancellationToken.None);

                // The rest of the answer is a message of its own, after the ones that joined.
                assistantPrompt = CreateAssistantPrompt(itemId, handlerContext.AssistantAppearance, SteeredTurn.GetNextMessageTime(GetUtcNow(), messageTime));
                savedToolCallCount = toolCallRecorder.ToolCalls.Count;
                shownReferences.UnionWith(references.Keys);
                lastResponseId = null;
                builder.Clear();

                return true;
            }
        }
        catch (Exception ex)
        {
            // A handler may have changed the interaction (for example a conversation summary that cost a model call).
            // The turn did not reach its final save, so the change is saved here instead of being lost.
            await TrySaveInteractionChangesAsync(services, turnInteractionManager, turnInteraction, turnInvocationContext);

            if (ex is OperationCanceledException || (ex is TaskCanceledException && cancellationToken.IsCancellationRequested))
            {
                outcome = CrestAppsTelemetry.OutcomeCancelled;

                Logger.LogDebug("Chat interaction processing was cancelled.");

                return;
            }

            outcome = CrestAppsTelemetry.OutcomeError;
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message).AddException(ex);

            Logger.LogError(ex, "An error occurred while processing the chat interaction.");
            try
            {
                var errorMessage = new CompletionPartialMessage
                {
                    SessionId = itemId,
                    MessageId = GenerateId(),
                    Content = GetFriendlyErrorMessage(ex),
                    IsError = true,
                };
                await writer.WriteAsync(errorMessage, CancellationToken.None);
            }
            catch (Exception writeEx)
            {
                Logger.LogWarning(writeEx, "Failed to write error message to the channel.");
            }
        }
        finally
        {
            writer.Complete();

            var outcomeTag = new KeyValuePair<string, object>(CrestAppsTelemetry.OutcomeTag, outcome);

            AITelemetry.ChatTurnDuration.Record(Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds, outcomeTag);

            if (responseHandler is not null)
            {
                AITelemetry.ChatMessages.Add(1, outcomeTag, new KeyValuePair<string, object>(AITelemetry.ResponseHandlerTag, responseHandler));
            }
        }
    }

    /// <summary>
    /// Creates the message an answer streams as. It is saved once the answer has streamed.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="appearance">How the assistant is shown, or <see langword="null"/>.</param>
    /// <param name="createdUtc">The time of the message.</param>
    /// <returns>The message.</returns>
    private ChatInteractionPrompt CreateAssistantPrompt(string itemId, AssistantMessageAppearance appearance, DateTime createdUtc)
    {
        var assistantPrompt = new ChatInteractionPrompt
        {
            ItemId = GenerateId(),
            ChatInteractionId = itemId,
            Role = ChatRole.Assistant,
            CreatedUtc = createdUtc,
        };

        if (appearance is not null)
        {
            assistantPrompt.Put(appearance);
        }

        return assistantPrompt;
    }

    /// <summary>
    /// Lets the user steer the answer that is about to stream.
    /// </summary>
    /// <param name="steering">The steering of the turn, or <see langword="null"/> when it cannot be steered.</param>
    private void BeginSteering(TurnSteering steering)
    {
        if (steering is null || AIInvocationScope.Current is not { } invocationContext)
        {
            return;
        }

        invocationContext.Items[AICompletionContextKeys.TurnSteering] = steering;
        _turnRun.SetSteering(steering);
    }

    /// <summary>
    /// Ends the steering of an answer that has streamed, and tells the client which of its messages the turn never used.
    /// </summary>
    /// <param name="steering">The steering of the turn, or <see langword="null"/> when it cannot be steered.</param>
    /// <param name="writer">The channel of the turn.</param>
    /// <param name="itemId">The item id.</param>
    /// <param name="cancellationToken">The cancellation token of the turn.</param>
    /// <returns>A task that completes when the client is told.</returns>
    private static async Task EndSteeringAsync(
        TurnSteering steering,
        ChannelWriter<CompletionPartialMessage> writer,
        string itemId,
        CancellationToken cancellationToken)
    {
        if (steering is null)
        {
            return;
        }

        AIInvocationScope.Current?.Items.Remove(AICompletionContextKeys.TurnSteering);

        var unused = steering.Close();

        // The client of a stopped turn no longer reads its answer. It takes its messages back itself.
        if (unused.Count > 0 && !cancellationToken.IsCancellationRequested)
        {
            await writer.WriteAsync(
                new CompletionPartialMessage
                {
                    SessionId = itemId,
                    NotAppliedSteerIds = unused.Select(steer => steer.Id).ToList(),
                },
                CancellationToken.None);
        }
    }

    /// <summary>
    /// Checks whether the interaction was deleted while its answer went on without a page, so the answer is not to be
    /// saved.
    /// </summary>
    /// <param name="services">The service provider.</param>
    /// <param name="itemId">The item id.</param>
    /// <returns><see langword="true"/> when the interaction is gone; otherwise, <see langword="false"/>.</returns>
    private async Task<bool> WasDeletedMeanwhileAsync(IServiceProvider services, string itemId)
    {
        return _turnRun?.HasLostPage == true &&
            await services.GetRequiredService<ICatalogManager<ChatInteraction>>().FindByIdAsync(itemId, CancellationToken.None) is null;
    }

    /// <summary>
    /// Saves what an answer had when it was stopped, marked as stopped, so the next turn knows what was already done: when
    /// the user stopped it, or when its page was gone for too long.
    /// </summary>
    /// <param name="services">The service provider.</param>
    /// <param name="assistantPrompt">The message the answer was streamed as.</param>
    /// <param name="toolCalls">The tool calls of the turn.</param>
    /// <param name="text">The text that streamed.</param>
    /// <param name="references">The references collected so far.</param>
    /// <param name="contentItemIds">The content items the references are to.</param>
    /// <returns>A task that completes when the answer is saved.</returns>
    private async Task SaveStoppedAnswerAsync(
        IServiceProvider services,
        ChatInteractionPrompt assistantPrompt,
        IReadOnlyList<ChatTurnToolCall> toolCalls,
        string text,
        Dictionary<string, AICompletionReference> references,
        HashSet<string> contentItemIds)
    {
        if (_turnRun?.WasStopped != true)
        {
            return;
        }

        try
        {
            var toolActivity = StoppedAnswer.CreateToolActivity(toolCalls);

            if (!StoppedAnswer.IsWorthSaving(text, toolActivity) || await WasDeletedMeanwhileAsync(services, assistantPrompt.ChatInteractionId))
            {
                return;
            }

            if (toolActivity is not null)
            {
                assistantPrompt.Put(toolActivity);
            }

            assistantPrompt.Text = text;
            assistantPrompt.IsStopped = true;
            assistantPrompt.References = references;

            await OnAssistantPromptCreatedAsync(services, assistantPrompt, contentItemIds);
            await services.GetRequiredService<IChatInteractionPromptStore>().CreateAsync(assistantPrompt, CancellationToken.None);
            await CommitChangesAsync(services);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "The stopped answer of chat interaction {InteractionId} could not be saved.", assistantPrompt.ChatInteractionId);
        }
    }

    /// <summary>
    /// Streams speech.
    /// </summary>
    // -------------------------------------------------------------------
    //  PROTECTED TTS / STT HELPERS - shared by conversation methods
    // -------------------------------------------------------------------

    protected async Task StreamSpeechAsync(
        ITextToSpeechClient textToSpeechClient,
        string identifier,
        string text,
        string voiceName,
        CancellationToken cancellationToken)
    {
        var options = new TextToSpeechOptions
        {
            AdditionalProperties = SpeechUsageProperties.Create(nameof(ChatInteraction), AIUsagePurposes.SpeechSynthesis),
        };

        if (!string.IsNullOrWhiteSpace(voiceName))
        {
            options.VoiceId = voiceName;
        }

        var speechText = SpeechTextSanitizer.Sanitize(text);
        if (string.IsNullOrWhiteSpace(speechText))
        {
            await Clients.Caller.ReceiveAudioComplete(identifier);

            return;
        }

        await foreach (var update in textToSpeechClient.GetStreamingAudioAsync(speechText, options, cancellationToken))
        {
            var audioContent = update.Contents.OfType<DataContent>().FirstOrDefault();

            if (audioContent?.Data is not { Length: > 0 } audioData)
            {
                continue;
            }

            var base64Audio = Convert.ToBase64String(audioData.Span);

            await Clients.Caller.ReceiveAudioChunk(identifier, base64Audio, audioContent.MediaType ?? "audio/mp3");
        }

        await Clients.Caller.ReceiveAudioComplete(identifier);
    }

    /// <summary>
    /// Streams sentences as speech.
    /// </summary>
    /// <param name="textToSpeechClient">The text to speech client.</param>
    /// <param name="getIdentifier">The get identifier.</param>
    /// <param name="sentenceReader">The sentence reader.</param>
    /// <param name="voiceName">The voice name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    protected async Task StreamSentencesAsSpeechAsync(
        ITextToSpeechClient textToSpeechClient,
        Func<string> getIdentifier,
        ChannelReader<string> sentenceReader,
        string voiceName,
        CancellationToken cancellationToken)
    {
        var options = new TextToSpeechOptions
        {
            AdditionalProperties = SpeechUsageProperties.Create(nameof(ChatInteraction), AIUsagePurposes.SpeechSynthesis),
        };

        if (!string.IsNullOrWhiteSpace(voiceName))
        {
            options.VoiceId = voiceName;
        }

        await foreach (var sentence in sentenceReader.ReadAllAsync(cancellationToken))
        {
            var identifier = getIdentifier();
            var speechText = SpeechTextSanitizer.Sanitize(sentence);
            if (string.IsNullOrWhiteSpace(speechText))
            {
                continue;
            }

            if (Logger.IsEnabled(LogLevel.Debug))
            {
                Logger.LogDebug("StreamSentencesAsSpeechAsync: Synthesizing sentence ({Length} chars).", speechText.Length);
            }

            await foreach (var update in textToSpeechClient.GetStreamingAudioAsync(speechText, options, cancellationToken))
            {
                var audioContent = update.Contents.OfType<DataContent>().FirstOrDefault();
                if (audioContent?.Data is not { Length: > 0 } audioData)
                {
                    continue;
                }

                var base64Audio = Convert.ToBase64String(audioData.Span);
                await Clients.Caller.ReceiveAudioChunk(identifier, base64Audio, audioContent.MediaType ?? "audio/mp3");
            }

            await Clients.Caller.ReceiveAudioComplete(identifier);
        }
    }

    private async Task RunConversationLoopAsync(
        string itemId,
        IAsyncEnumerable<string> audioChunks,
        string audioFormat,
        string speechLanguage,
        ISpeechToTextClient speechToTextClient,
        ITextToSpeechClient textToSpeechClient,
        string voiceName,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var pipe = new Pipe();
        using var errorCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var transcriptionTask = TranscribeConversationAsync(
            pipe.Reader, itemId, audioFormat, speechLanguage,
            speechToTextClient, textToSpeechClient, voiceName,
            services, errorCts, cancellationToken);

        try
        {
            await foreach (var base64Chunk in audioChunks.WithCancellation(errorCts.Token))
            {
                try
                {
                    var bytes = Convert.FromBase64String(base64Chunk);
                    await pipe.Writer.WriteAsync(bytes, errorCts.Token);
                }
                catch (FormatException)
                {
                    continue;
                }
            }
        }
        catch (OperationCanceledException) when (errorCts.IsCancellationRequested)
        {
            // Transcription error or connection aborted.
        }

        await pipe.Writer.CompleteAsync();
        await transcriptionTask;
    }

    private async Task TranscribeConversationAsync(
        PipeReader pipeReader,
        string itemId,
        string audioFormat,
        string speechLanguage,
        ISpeechToTextClient speechToTextClient,
        ITextToSpeechClient textToSpeechClient,
        string voiceName,
        IServiceProvider services,
        CancellationTokenSource errorCts,
        CancellationToken cancellationToken)
    {
        CancellationTokenSource currentResponseCts = null;
        Task currentResponseTask = null;

        try
        {
            await using var readerStream = pipeReader.AsStream();
            using var committedText = ZString.CreateStringBuilder();
            var sttOptions = new SpeechToTextOptions
            {
                SpeechLanguage = speechLanguage,
                AdditionalProperties = SpeechUsageProperties.Create(nameof(ChatInteraction), AIUsagePurposes.Transcription),
            };

            if (!string.IsNullOrWhiteSpace(audioFormat))
            {
                sttOptions.AdditionalProperties ??= [];
                sttOptions.AdditionalProperties["audioFormat"] = audioFormat;
            }

            if (Logger.IsEnabled(LogLevel.Debug))
            {
                Logger.LogDebug("TranscribeConversationAsync: Starting STT stream. Language={Language}, Format={Format}.", speechLanguage, audioFormat);
            }

            await foreach (var update in speechToTextClient.GetStreamingTextAsync(readerStream, sttOptions, cancellationToken))
            {
                if (string.IsNullOrEmpty(update.Text))
                {
                    continue;
                }

                var isPartial = update.AdditionalProperties?.TryGetValue("isPartial", out var p) == true && p is true;

                if (isPartial)
                {
                    var display = committedText.Length > 0
                        ? committedText.ToString() + update.Text
                        : update.Text;
                    await Clients.Caller.ReceiveTranscript(itemId, display, false);
                }
                else
                {
                    if (currentResponseCts != null)
                    {
                        Logger.LogDebug("TranscribeConversationAsync: New utterance received, cancelling previous AI response.");
                        await currentResponseCts.CancelAsync();

                        if (currentResponseTask != null)
                        {
                            try
                            {
                                await currentResponseTask;
                            }
                            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                            {
                                Logger.LogDebug("AI response was interrupted by new user speech.");
                            }
                        }

                        currentResponseCts.Dispose();
                        currentResponseCts = null;
                        currentResponseTask = null;
                    }

                    if (committedText.Length > 0)
                    {
                        committedText.Append(' ');
                    }

                    committedText.Append(update.Text);
                    var fullText = committedText.ToString().TrimEnd();

                    await Clients.Caller.ReceiveTranscript(itemId, fullText, true);
                    await Clients.Caller.ReceiveConversationUserMessage(itemId, null, fullText);

                    committedText.Clear();

                    if (Logger.IsEnabled(LogLevel.Debug))
                    {
                        Logger.LogDebug("TranscribeConversationAsync: Final utterance received: '{Text}'. Dispatching AI response.", fullText);
                    }

                    currentResponseCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    currentResponseTask = ProcessConversationPromptAsync(
                        itemId, fullText, textToSpeechClient, voiceName,
                        services, currentResponseCts.Token);
                }
            }

            Logger.LogDebug("TranscribeConversationAsync: STT stream ended.");

            if (currentResponseTask != null)
            {
                try
                {
                    await currentResponseTask;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Interrupted.
                }

                currentResponseCts?.Dispose();
                currentResponseCts = null;
                currentResponseTask = null;
            }

            var remainingText = committedText.ToString().TrimEnd();
            if (!string.IsNullOrEmpty(remainingText))
            {
                await Clients.Caller.ReceiveConversationUserMessage(itemId, null, remainingText);
                try
                {
                    await ProcessConversationPromptAsync(
                        itemId, remainingText, textToSpeechClient, voiceName,
                        services, cancellationToken);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Interrupted.
                }
            }
        }
        catch (Exception)
        {
            await errorCts.CancelAsync();
            throw;
        }
    }

    private async Task ProcessConversationPromptAsync(
        string itemId,
        string prompt,
        ITextToSpeechClient textToSpeechClient,
        string voiceName,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        if (Logger.IsEnabled(LogLevel.Debug))
        {
            Logger.LogDebug("ProcessConversationPromptAsync: Starting for prompt length={PromptLength}.", prompt.Length);
        }

        var channel = Channel.CreateUnbounded<CompletionPartialMessage>();
        var handleTask = HandlePromptAsync(channel.Writer, services, itemId, prompt, cancellationToken);

        var sentenceChannel = Channel.CreateUnbounded<string>();

        string messageId = null;
        string responseId = null;

        var ttsTask = StreamSentencesAsSpeechAsync(
            textToSpeechClient, () => itemId, sentenceChannel.Reader,
            voiceName, cancellationToken);

        using var sentenceBuffer = ZString.CreateStringBuilder();

        try
        {
            await foreach (var chunk in channel.Reader.ReadAllAsync(cancellationToken))
            {
                messageId ??= chunk.MessageId;
                responseId ??= chunk.ResponseId;

                if (string.IsNullOrEmpty(chunk.Content))
                {
                    continue;
                }

                await Clients.Caller.ReceiveConversationAssistantToken(
                    itemId,
                    messageId ?? string.Empty,
                    chunk.Content,
                    responseId ?? string.Empty,
                    chunk.References,
                    chunk.Appearance);

                sentenceBuffer.Append(chunk.Content);

                if (SentenceBoundaryDetector.EndsWithSentenceBoundary(chunk.Content))
                {
                    var sentence = sentenceBuffer.ToString().Trim();
                    if (!string.IsNullOrEmpty(sentence))
                    {
                        if (Logger.IsEnabled(LogLevel.Debug))
                        {
                            Logger.LogDebug("ProcessConversationPromptAsync: Queuing sentence for TTS ({Length} chars).", sentence.Length);
                        }

                        await sentenceChannel.Writer.WriteAsync(sentence, cancellationToken);
                        sentenceBuffer.Clear();
                    }
                }
            }

            await handleTask;

            var remaining = sentenceBuffer.ToString().Trim();
            if (!string.IsNullOrEmpty(remaining))
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug("ProcessConversationPromptAsync: Queuing final partial sentence for TTS ({Length} chars).", remaining.Length);
                }

                await sentenceChannel.Writer.WriteAsync(remaining, cancellationToken);
            }

            sentenceChannel.Writer.Complete();
            await ttsTask;

            if (Logger.IsEnabled(LogLevel.Debug))
            {
                Logger.LogDebug("ProcessConversationPromptAsync: Completed. ItemId={ItemId}.", itemId);
            }
        }
        finally
        {
            sentenceChannel.Writer.TryComplete();
            sentenceBuffer.Dispose();

            if (!string.IsNullOrEmpty(messageId))
            {
                try
                {
                    await Clients.Caller.ReceiveConversationAssistantComplete(
                        itemId,
                        messageId,
                        await GetPromptReferencesAsync(services, itemId, messageId));
                }
                catch
                {
                    // Best-effort - the client may have disconnected.
                }
            }
        }
    }

    /// <summary>
    /// Returns the markers for every servable picture the answer did not name, ready to be appended to it.
    /// </summary>
    /// <remarks>
    /// Only a reference the host can actually turn into a picture is added: one flagged as an image and
    /// carrying an address this host serves. A marker without a picture behind it would reach the reader as
    /// the few characters the host typed, which is worse than the omission it was meant to repair.
    /// <para>
    /// Ordered by the reference index so the pictures appear in the order the tool produced them rather
    /// than in whatever order the map happens to enumerate.
    /// </para>
    /// </remarks>
    /// <param name="text">The answer as written.</param>
    /// <param name="references">The references collected for the answer.</param>
    /// <returns>The text to append, or <see langword="null"/> when every picture was named.</returns>
    private static string BuildUncitedImageMarkers(
        ReadOnlySpan<char> text,
        Dictionary<string, AICompletionReference> references)
    {
        if (references is null || references.Count == 0)
        {
            return null;
        }

        List<KeyValuePair<string, AICompletionReference>> uncited = null;

        foreach (var reference in references)
        {
            if (reference.Value?.IsImage != true ||
                string.IsNullOrWhiteSpace(reference.Value.Link) ||
                string.IsNullOrEmpty(reference.Key) ||
                text.Contains(reference.Key, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            (uncited ??= []).Add(reference);
        }

        if (uncited is null)
        {
            return null;
        }

        uncited.Sort((left, right) => left.Value.Index.CompareTo(right.Value.Index));

        var builder = new StringBuilder(Environment.NewLine + Environment.NewLine);

        for (var index = 0; index < uncited.Count; index++)
        {
            if (index > 0)
            {
                builder.Append(' ');
            }

            builder.Append(uncited[index].Key);
        }

        return builder.ToString();
    }

    private static async Task<Dictionary<string, AICompletionReference>> GetPromptReferencesAsync(
        IServiceProvider services,
        string itemId,
        string messageId)
    {
        if (string.IsNullOrWhiteSpace(itemId) || string.IsNullOrWhiteSpace(messageId))
        {
            return null;
        }

        var promptStore = services.GetRequiredService<IChatInteractionPromptStore>();
        var prompts = await promptStore.GetPromptsAsync(itemId);
        var prompt = prompts.FirstOrDefault(entry => string.Equals(entry.ItemId, messageId, StringComparison.Ordinal));

        return prompt?.References;
    }

    // ----------------- STT transcription (input mode) -----------------

    private async Task StreamTranscriptionAsync(
        ISpeechToTextClient speechToTextClient,
        string itemId,
        IAsyncEnumerable<string> audioChunks,
        string audioFormat,
        string speechLanguage,
        CancellationToken cancellationToken)
    {
        var pipe = new Pipe();
        using var errorCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var transcriptionTask = TranscribeAudioInputAsync(
            itemId, pipe, audioFormat, speechLanguage,
            speechToTextClient, errorCts, cancellationToken);

        try
        {
            await foreach (var base64Chunk in audioChunks.WithCancellation(errorCts.Token))
            {
                try
                {
                    var bytes = Convert.FromBase64String(base64Chunk);
                    await pipe.Writer.WriteAsync(bytes, errorCts.Token);
                }
                catch (FormatException)
                {
                    continue;
                }
            }
        }
        catch (OperationCanceledException) when (errorCts.IsCancellationRequested)
        {
            // Transcription failed or connection aborted.
        }

        await pipe.Writer.CompleteAsync();
        await transcriptionTask;
    }

    private async Task TranscribeAudioInputAsync(
        string itemId,
        Pipe pipe,
        string audioFormat,
        string speechLanguage,
        ISpeechToTextClient speechToTextClient,
        CancellationTokenSource errorCts,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var readerStream = pipe.Reader.AsStream();
            using var committedText = ZString.CreateStringBuilder();
            var sttOptions = new SpeechToTextOptions
            {
                SpeechLanguage = speechLanguage,
                AdditionalProperties = SpeechUsageProperties.Create(nameof(ChatInteraction), AIUsagePurposes.Transcription),
            };

            if (!string.IsNullOrWhiteSpace(audioFormat))
            {
                sttOptions.AdditionalProperties ??= [];
                sttOptions.AdditionalProperties["audioFormat"] = audioFormat;
            }

            await foreach (var update in speechToTextClient.GetStreamingTextAsync(readerStream, sttOptions, cancellationToken))
            {
                if (string.IsNullOrEmpty(update.Text))
                {
                    continue;
                }

                var isPartial = update.AdditionalProperties?.TryGetValue("isPartial", out var p) == true && p is true;

                if (isPartial)
                {
                    var display = committedText.Length > 0
                        ? committedText.ToString() + update.Text
                        : update.Text;
                    await Clients.Caller.ReceiveTranscript(itemId, display, false);
                }
                else
                {
                    if (committedText.Length > 0)
                    {
                        committedText.Append(' ');
                    }

                    committedText.Append(update.Text);
                    await Clients.Caller.ReceiveTranscript(itemId, committedText.ToString(), false);
                }
            }

            var finalText = committedText.ToString().TrimEnd();
            if (!string.IsNullOrEmpty(finalText))
            {
                await Clients.Caller.ReceiveTranscript(itemId, finalText, true);
            }
        }
        catch (Exception)
        {
            await errorCts.CancelAsync();
            throw;
        }
    }

    // -------------------------------------------------------------------
    //  HELPERS
    // -------------------------------------------------------------------

    private static bool IsSpeechAuthenticationFailure(Exception ex)
    {
        var message = ex?.ToString();
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        return message.Contains("AuthenticationFailure", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Authentication error (401)", StringComparison.OrdinalIgnoreCase)
            || message.Contains("check subscription information and region name", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Bridges the transport-agnostic <see cref="IRealtimeConversationSink"/> onto the connected chat
    /// interaction client, reusing the existing conversation client methods so realtime renders in the same
    /// interaction UI.
    /// </summary>
    private sealed class SignalRRealtimeConversationSink : IRealtimeConversationSink
    {
        private readonly IChatInteractionHubClient _client;

        // Forwarding a chunk is not the user hearing it: the queue moves into the browser, which plays it at real
        // time out of its own audio graph. Without this the server believes a reply that took two seconds to send
        // was over two seconds in, and the idle watchdog ends the session while the user is still listening to it.
        private readonly ClientPlaybackEstimate _playback;

        public SignalRRealtimeConversationSink(IChatInteractionHubClient client, TimeProvider timeProvider)
        {
            _client = client;
            _playback = new ClientPlaybackEstimate(timeProvider);
        }

        /// <inheritdoc />
        public int PendingPlaybackMs => _playback.PendingMs;

        public Task AssistantAudioAsync(string identifier, ReadOnlyMemory<byte> audio, CancellationToken cancellationToken)
        {
            _playback.Append(audio.Length);

            return _client.ReceiveAudioChunk(identifier, Convert.ToBase64String(audio.Span), "audio/pcm");
        }

        public Task UserTranscriptAsync(string identifier, string turnId, string text, CancellationToken cancellationToken)
        {
            return _client.ReceiveConversationUserMessage(identifier, turnId, text);
        }

        public Task UserTurnPendingAsync(string identifier, string turnId, CancellationToken cancellationToken)
        {
            return _client.ReceiveRealtimeEvent(identifier, RealtimeClientEventTypes.UserTurnPending, turnId);
        }

        public Task UserTurnDroppedAsync(string identifier, string turnId, CancellationToken cancellationToken)
        {
            return _client.ReceiveRealtimeEvent(identifier, RealtimeClientEventTypes.UserTurnDropped, turnId);
        }

        public Task AssistantTranscriptDeltaAsync(
            string identifier,
            string messageId,
            string text,
            string responseId,
            Dictionary<string, AICompletionReference> references,
            CancellationToken cancellationToken)
        {
            return _client.ReceiveConversationAssistantToken(identifier, messageId, text, responseId, references, null);
        }

        public Task AssistantCompletedAsync(
            string identifier,
            string messageId,
            Dictionary<string, AICompletionReference> references,
            CancellationToken cancellationToken)
        {
            return _client.ReceiveConversationAssistantComplete(identifier, messageId, references);
        }

        public Task SessionReadyAsync(string identifier, CancellationToken cancellationToken)
        {
            return _client.ReceiveRealtimeEvent(identifier, RealtimeClientEventTypes.SessionReady, null);
        }

        public Task SpeechSpeedAsync(string identifier, double? speed, CancellationToken cancellationToken)
        {
            return _client.ReceiveRealtimeEvent(identifier, RealtimeClientEventTypes.SpeechSpeed, speed?.ToString(CultureInfo.InvariantCulture));
        }

        public Task SessionEndedAsync(string identifier, string reason, CancellationToken cancellationToken)
        {
            return _client.ReceiveRealtimeEvent(identifier, RealtimeClientEventTypes.SessionEnded, reason);
        }

        public Task SpeechStartedAsync(string identifier, CancellationToken cancellationToken)
        {
            // On the WebSocket transport the provider streams the reply faster than real time, so seconds of it are
            // already scheduled in the browser's Web Audio graph. The client cannot know an interruption happened
            // from its own microphone alone (the gate may be closed, or push-to-talk may be in use), so tell it:
            // without this signal the interrupted reply plays to the end and the new one is appended behind it.
            _playback.Flush();

            return _client.ReceiveRealtimeEvent(identifier, RealtimeClientEventTypes.SpeechStarted, null);
        }

        public Task FlushPlaybackAsync(string identifier, CancellationToken cancellationToken)
        {
            // WebRTC audio is flushed on the peer itself (see WebRtcRealtimeConversationSink); on the WebSocket
            // transport the buffered PCM lives in the browser, so the flush has to travel there.
            _playback.Flush();

            return _client.ReceiveRealtimeEvent(identifier, RealtimeClientEventTypes.PlaybackFlush, null);
        }

        public Task ErrorAsync(string message, CancellationToken cancellationToken)
        {
            return _client.ReceiveError(message);
        }
    }

    protected static class JsonHelper
    {
        /// <summary>
        /// Gets string.
        /// </summary>
        /// <param name="el">The el.</param>
        /// <param name="name">The name.</param>
        public static string GetString(JsonElement el, string name)
        {
            if (el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString();
            }

            return null;
        }

        /// <summary>
        /// Gets float.
        /// </summary>
        /// <param name="el">The el.</param>
        /// <param name="name">The name.</param>
        public static float? GetFloat(JsonElement el, string name)
        {
            if (el.TryGetProperty(name, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.Number)
                {
                    return prop.GetSingle();
                }

                if (prop.ValueKind == JsonValueKind.String && float.TryParse(prop.GetString(), out var f))
                {
                    return f;
                }
            }

            return null;
        }

        /// <summary>
        /// Gets int.
        /// </summary>
        /// <param name="el">The el.</param>
        /// <param name="name">The name.</param>
        public static int? GetInt(JsonElement el, string name)
        {
            if (el.TryGetProperty(name, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.Number)
                {
                    return prop.GetInt32();
                }

                if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), out var i))
                {
                    return i;
                }
            }

            return null;
        }

        /// <summary>
        /// Gets bool.
        /// </summary>
        /// <param name="el">The el.</param>
        /// <param name="name">The name.</param>
        public static bool? GetBool(JsonElement el, string name)
        {
            if (el.TryGetProperty(name, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.True)
                {
                    return true;
                }

                if (prop.ValueKind == JsonValueKind.False)
                {
                    return false;
                }

                if (prop.ValueKind == JsonValueKind.String && bool.TryParse(prop.GetString(), out var b))
                {
                    return b;
                }
            }

            return null;
        }

        /// <summary>
        /// Gets string array.
        /// </summary>
        /// <param name="el">The el.</param>
        /// <param name="name">The name.</param>
        public static List<string> GetStringArray(JsonElement el, string name)
        {
            if (el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Array)
            {
                var list = new List<string>();
                foreach (var item in prop.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var value = item.GetString();
                        if (!string.IsNullOrEmpty(value))
                        {
                            list.Add(value);
                        }
                    }
                }

                return list;
            }

            return [];
        }
    }

    /// <summary>
    /// The tools, agents and connections an interaction had saved before a save changed them.
    /// </summary>
    private sealed class SavedSelection
    {
        public string[] ToolNames { get; private init; }

        public string[] AgentNames { get; private init; }

        public string[] McpConnectionIds { get; private init; }

        public string[] A2AConnectionIds { get; private init; }

        public static SavedSelection From(ChatInteraction interaction)
        {
            return new SavedSelection
            {
                ToolNames = interaction.ToolNames?.ToArray() ?? [],
                AgentNames = interaction.AgentNames?.ToArray() ?? [],
                McpConnectionIds = interaction.McpConnectionIds?.ToArray() ?? [],
                A2AConnectionIds = interaction.A2AConnectionIds?.ToArray() ?? [],
            };
        }
    }
}
#pragma warning restore MEAI001
