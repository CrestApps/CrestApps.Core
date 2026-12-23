using System.Diagnostics;
using System.Globalization;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Channels;
using AGUI.Abstractions;
using CrestApps.Core.AI.AGUI;
using CrestApps.Core.AI.Capabilities;
using CrestApps.Core.AI.Chat.AGUI;
using CrestApps.Core.AI.Chat.Models;
using CrestApps.Core.AI.Chat.Realtime;
using CrestApps.Core.AI.Clients;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Exceptions;
using CrestApps.Core.AI.Guardrails;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Realtime;
using CrestApps.Core.AI.ResponseHandling;
using CrestApps.Core.AI.Security;
using CrestApps.Core.AI.Services;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.AI.WebMcp;
using CrestApps.Core.Extensions;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using CrestApps.Core.Templates.Rendering;
using CrestApps.Core.Templates.Services;
using Cysharp.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

#pragma warning disable MEAI001 // Text-to-speech APIs from Microsoft.Extensions.AI are preview and require explicit opt-in at each usage site.
namespace CrestApps.Core.AI.Chat.Hubs;

/// <summary>
/// Core SignalR hub for AI chat sessions. Provides streaming message delivery,
/// session management, message rating, handler transfer, conversation mode support,
/// and notification action dispatch.
/// <para>
/// All public hub methods are <c>virtual</c> so that host-specific subclasses can
/// wrap each call with their own scoping or authorization logic and then call the
/// base implementation.
/// </para>
/// </summary>
public class AIChatHubCore<TClient> : Hub<TClient>
    where TClient : class, IAIChatHubClient
{
    private const string _conversationCtsKey = "ConversationCts";

    // The invocation item that hands the name of the turn's response handler back up to the turn.
    private const string _responseHandlerItemKey = "ResponseHandlerName";

    private readonly IServiceProvider _services;
    private readonly TimeProvider _timeProvider;

    // A hub instance serves one invocation, so the placeholder reply of a guardrail that blocked the caller's
    // message is kept here until the blocked message is sent.
    private string _guardrailReply;

    // Who the visitor is, from before the turn waited. The request that says so can be over once the wait ends.
    private string _visitorId;

    // The turn this invocation streams, or null when it streams none that the user can stop (a voice turn, a run over
    // HTTP).
    private ChatTurnRun _turnRun;
    private HubCallerContext _turnContext;
    private IGroupManager _turnGroups;

    /// <summary>
    /// Initializes a new instance of the <see cref="AIChatHubCore"/> class.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="timeProvider">The time provider.</param>
    /// <param name="logger">The logger.</param>
    protected AIChatHubCore(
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
    /// <param name="action">The action.</param>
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
        var connectionContext = GetConnectionHttpContext();

        await ExecuteInScopeAsync(services => RunAsUserAsync(services, user, connectionContext, action));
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
        var connectionContext = GetConnectionHttpContext();

        action = WithTurnTokenUsage(action);

        await ExecuteInScopeAsync(async services =>
        {
            if (!ReferenceEquals(services, _services))
            {
                await RunAsUserAsync(services, user, connectionContext, action);

                return;
            }

            await using var scope = services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();

            await RunAsUserAsync(scope.ServiceProvider, user, connectionContext, action);
        });
    }

    /// <summary>
    /// Wraps the work of a chat turn so the tokens its AI calls use for chat sessions are collected
    /// (<see cref="AIChatSessionTokenUsageCollector"/>) and added to the session metrics once, when the turn ends.
    /// </summary>
    /// <param name="action">The work of the turn.</param>
    /// <returns>The wrapped work.</returns>
    private Func<IServiceProvider, Task> WithTurnTokenUsage(Func<IServiceProvider, Task> action)
    {
        return async services =>
        {
            var tokenUsage = AIChatSessionTokenUsageCollector.Begin();

            try
            {
                await action(services);
            }
            finally
            {
                await RecordTurnTokenUsageAsync(services, tokenUsage);
            }
        };
    }

    /// <summary>
    /// Adds the tokens a chat turn's AI calls used to the metrics of their chat sessions, and commits. The turn has
    /// committed its own work, so the metrics are read again here and the update is never held across a model call.
    /// The model calls were made, so the tokens are recorded whether the turn completed, failed or was stopped.
    /// </summary>
    /// <param name="services">The service provider of the turn.</param>
    /// <param name="tokenUsage">The collector of the turn.</param>
    /// <returns>A task that completes when the tokens are recorded.</returns>
    private async Task RecordTurnTokenUsageAsync(IServiceProvider services, AIChatSessionTokenUsageCollector tokenUsage)
    {
        var usage = tokenUsage.Complete();

        if (usage.Count == 0)
        {
            return;
        }

        var chatSessionEventService = services.GetService<IAIChatSessionEventService>();

        if (chatSessionEventService is null)
        {
            return;
        }

        // Each session is recorded on its own, so one that fails does not drop the tokens of the others.
        foreach (var entry in usage)
        {
            try
            {
                await chatSessionEventService.RecordCompletionUsageAsync(entry.SessionId, entry.InputTokens, entry.OutputTokens, CancellationToken.None);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "The tokens of a chat turn could not be added to the metrics of chat session {SessionId}.", entry.SessionId);
            }
        }

        try
        {
            await CommitChangesAsync(services);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "The tokens of a chat turn could not be committed to the chat session metrics.");
        }
    }

    /// <summary>
    /// The request the connection was made with. SignalR hands it to every invocation on every transport, which is not
    /// true of <see cref="IHttpContextAccessor"/>: over long polling each invocation is answered on a request of its own,
    /// and the accessor has no context when the hub method runs.
    /// </summary>
    private HttpContext GetConnectionHttpContext()
    {
        return Context?.Features?.Get<IHttpContextFeature>()?.HttpContext;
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

    /// <summary>
    /// Starts to track the turn this invocation streams.
    /// </summary>
    /// <param name="sessionId">The session id, or <see langword="null"/> when the turn is the first of a new session.</param>
    /// <param name="streamToken">The token of the turn's stream.</param>
    /// <param name="cancellation">The cancellation of a turn that goes on for a while after its connection dropped, or
    /// <see langword="null"/>.</param>
    private void BeginTurnRun(string sessionId, CancellationToken streamToken, AGUIRunCancellation cancellation = null)
    {
        _turnContext = Context;
        _turnGroups = Groups;
        _turnRun = new ChatTurnRun(sessionId, Context?.ConnectionId, streamToken, Context?.ConnectionAborted ?? CancellationToken.None, cancellation);
    }

    private static async Task RunAsUserAsync(IServiceProvider services, ClaimsPrincipal user, HttpContext connectionContext, Func<IServiceProvider, Task> action)
    {
        var userAccessor = services.GetService<IUserAccessor>();

        if (userAccessor is not null)
        {
            // The accessor tracks the principal with an AsyncLocal, so the assignment is
            // scoped to this invocation and never leaks to other connections.
            userAccessor.User = user;
        }

        // Services that find out who is calling from the request (the visitor identity, and with it the keys every rate
        // limiter uses) read it from the accessor. Where the transport left it empty, the connection's own request is the
        // one to use, or the caller has no identity at all and the limiters have nothing to key on. Where the transport did
        // set one (WebSockets), it is left alone. The accessor is shared and tracks its value with an AsyncLocal, so what is
        // set here is taken back when the invocation ends.
        var httpContextAccessor = services.GetService<IHttpContextAccessor>();
        var setConnectionContext = httpContextAccessor is not null && httpContextAccessor.HttpContext is null && connectionContext is not null;

        if (setConnectionContext)
        {
            httpContextAccessor.HttpContext = connectionContext;
        }

        try
        {
            await action(services);
        }
        finally
        {
            if (setConnectionContext)
            {
                httpContextAccessor.HttpContext = null;
            }
        }
    }

    /// <summary>
    /// Gets the chat context type for this hub. Override when using a different
    /// chat context type (e.g., <see cref="ChatContextType.ChatInteraction"/>).
    /// </summary>
    protected virtual ChatContextType GetChatContextType()
    {
        return ChatContextType.AIChatSession;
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
    /// Returns the default blank session title used when no title can be determined.
    /// </summary>
    protected virtual string DefaultBlankSessionTitle => "Untitled";

    /// <summary>
    /// Returns the error message used when a required field is missing.
    /// </summary>
    /// <param name="fieldName">The field name.</param>
    protected virtual string GetRequiredFieldMessage(string fieldName)
    {
        return $"{fieldName} is required.";
    }

    /// <summary>
    /// Gets profile not found message.
    /// </summary>
    protected virtual string GetProfileNotFoundMessage()
    {
        return "Profile not found.";
    }

    /// <summary>
    /// Gets session not found message.
    /// </summary>
    protected virtual string GetSessionNotFoundMessage()
    {
        return "Session not found.";
    }

    /// <summary>
    /// Gets not authorized message.
    /// </summary>
    protected virtual string GetNotAuthorizedMessage()
    {
        return "You are not authorized to interact with the given profile.";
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

        return "An error occurred processing your message.";
    }

    /// <summary>
    /// Gets invalid chat model settings message.
    /// </summary>
    protected virtual string GetInvalidChatModelSettingsMessage()
    {
        return "The chat model settings are missing or invalid. Update the Chat model in the AI Profile or the global AI settings.";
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
    /// Gets only chat profiles message.
    /// </summary>
    protected virtual string GetOnlyChatProfilesMessage()
    {
        return "Only chat profiles can start chat sessions.";
    }

    /// <summary>
    /// Gets conversation not enabled message.
    /// </summary>
    protected virtual string GetConversationNotEnabledMessage()
    {
        return "Conversation mode is not enabled for this profile.";
    }

    /// <summary>
    /// Gets no stt deployment message.
    /// </summary>
    protected virtual string GetNoSttDeploymentMessage()
    {
        return "No speech-to-text deployment is configured.";
    }

    /// <summary>
    /// Gets no tts deployment message.
    /// </summary>
    protected virtual string GetNoTtsDeploymentMessage()
    {
        return "No text-to-speech deployment is configured.";
    }

    /// <summary>
    /// Gets stt deployment not found message.
    /// </summary>
    protected virtual string GetSttDeploymentNotFoundMessage()
    {
        return "The configured speech-to-text deployment was not found.";
    }

    /// <summary>
    /// Gets tts deployment not found message.
    /// </summary>
    protected virtual string GetTtsDeploymentNotFoundMessage()
    {
        return "The configured text-to-speech deployment was not found.";
    }

    /// <summary>
    /// Gets tts not enabled message.
    /// </summary>
    protected virtual string GetTtsNotEnabledMessage()
    {
        return "Text-to-speech is not enabled for this profile.";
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
    /// Gets the most characters one <see cref="SynthesizeSpeech"/> call may carry. The message rate limit counts calls,
    /// not characters, so without a cap one call could carry text up to the hub's maximum message size.
    /// </summary>
    protected virtual int MaxSpeechTextLength => 10_000;

    /// <summary>
    /// Returns whether <see cref="SynthesizeSpeech"/> may speak for the given profile. By default a profile speaks only
    /// when it shows text-to-speech playback on its answers or runs in <see cref="ChatMode.Conversation"/>.
    /// </summary>
    /// <param name="services">The scoped service provider.</param>
    /// <param name="profile">The profile.</param>
    protected virtual Task<bool> IsSpeechSynthesisEnabledAsync(IServiceProvider services, AIProfile profile)
    {
        var isEnabled = profile.TryGetSettings<ChatModeProfileSettings>(out var chatModeSettings)
            && (chatModeSettings.EnableTextToSpeechPlayback || chatModeSettings.ChatMode == ChatMode.Conversation);

        return Task.FromResult(isEnabled);
    }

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
        return IsSpeechAuthenticationFailure(ex) ? "Speech-to-text authentication failed. Check the configured speech deployment credentials and region." : "An error occurred while transcribing the audio. Please try again.";
    }

    /// <summary>
    /// Gets speech synthesis error message.
    /// </summary>
    /// <param name="ex">The ex.</param>
    protected virtual string GetSpeechSynthesisErrorMessage(Exception ex = null)
    {
        return IsSpeechAuthenticationFailure(ex) ? "Text-to-speech authentication failed. Check the configured speech deployment credentials and region." : "An error occurred while synthesizing speech. Please try again.";
    }

    /// <summary>
    /// Gets the message returned to users when their prompt is blocked by security validation.
    /// </summary>
    protected virtual string GetPromptBlockedMessage()
    {
        return "Your message could not be processed. Please rephrase and try again.";
    }

    /// <summary>
    /// Gets the message returned to users when their message is blocked because they exceeded the
    /// message rate limit. Unlike other security blocks, this tells the caller to slow down (and how
    /// long to wait) instead of asking them to rephrase.
    /// </summary>
    /// <param name="result">The prompt security result carrying the rate-limit reason.</param>
    protected virtual string GetRateLimitedMessage(PromptSecurityResult result)
    {
        return !string.IsNullOrWhiteSpace(result?.Reason)
            ? result.Reason
            : "You're sending messages too quickly. Please slow down and try again in a moment.";
    }

    /// <summary>
    /// Resolves the user-facing message for a blocked prompt security result. Rate-limit blocks get a
    /// "slow down" message, a block by one of the profile's guardrails gets the profile's placeholder reply,
    /// and every other block gets the generic <see cref="GetPromptBlockedMessage"/> so detection details are
    /// never disclosed.
    /// </summary>
    /// <param name="result">The blocked prompt security result.</param>
    protected string GetBlockedPromptMessage(PromptSecurityResult result)
    {
        if (result is not null &&
            string.Equals(result.DetectionRule, PromptSecurityResult.RateLimitDetectionRule, StringComparison.Ordinal))
        {
            return GetRateLimitedMessage(result);
        }

        if (_guardrailReply is not null && AIGuardrailService.IsGuardrailResult(result))
        {
            return _guardrailReply;
        }

        return GetPromptBlockedMessage();
    }

    /// <summary>
    /// Gets the message returned to users when the AI-generated output is blocked by security filtering.
    /// </summary>
    protected virtual string GetOutputBlockedMessage()
    {
        return "I'm unable to provide a response to that request. Please try a different question.";
    }

    /// <summary>
    /// Validates a complete reply through the <see cref="IOutputSecurityFilter"/>, then through the profile's
    /// guardrails when <see cref="AIGuardrailService"/> is registered.
    /// </summary>
    /// <param name="services">The service provider.</param>
    /// <param name="profile">The AI profile.</param>
    /// <param name="sessionId">The session identifier.</param>
    /// <param name="prompt">The user prompt the reply answers.</param>
    /// <param name="output">The complete reply.</param>
    /// <param name="handlerContext">The response handler context, which may carry the system message.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The message to show instead of a blocked reply, or <see langword="null"/> when it may be sent.</returns>
    protected virtual async Task<string> ValidateOutputAsync(
        IServiceProvider services,
        AIProfile profile,
        string sessionId,
        string prompt,
        string output,
        ChatResponseHandlerContext handlerContext,
        CancellationToken cancellationToken)
    {
        var outputFilter = services.GetService<IOutputSecurityFilter>();

        if (outputFilter != null)
        {
            var outputContext = new OutputSecurityContext
            {
                Output = output,
                OriginalPrompt = prompt,
                SessionId = sessionId,
                SystemMessage = handlerContext?.Properties.TryGetValue("SystemMessage", out var sysMsg) == true
                    ? sysMsg as string
                    : null,
            };
            var outputResult = await outputFilter.ValidateOutputAsync(outputContext, cancellationToken);

            if (outputResult.IsBlocked)
            {
                Logger.LogWarning(
                    "Output blocked by security filter: Rule={Rule}, Session={SessionId}",
                    outputResult.DetectionRule,
                    sessionId);

                return GetOutputBlockedMessage();
            }
        }

        if (!AIGuardrailService.IsOn(profile, AIGuardrailDirection.Reply))
        {
            return null;
        }

        var guardrails = services.GetService<AIGuardrailService>();

        if (guardrails is null)
        {
            return null;
        }

        var verdict = await guardrails.CheckAsync(profile, output, AIGuardrailDirection.Reply, sessionId, cancellationToken);

        return verdict?.Reply;
    }

    /// <summary>
    /// Gets the message shown when a completion returns no content, which usually means the resolved
    /// deployment could not handle the request (for example a speech-to-speech-only model used for text).
    /// </summary>
    protected virtual string GetEmptyResponseMessage()
    {
        return "The model returned no response. The selected chat deployment may not support text conversation. Check the deployment's capabilities or choose a different chat deployment for this profile.";
    }

    /// <summary>
    /// Validates the user prompt against the security service, then against the profile's guardrails when
    /// <see cref="AIGuardrailService"/> is registered. A message a guardrail refuses is blocked like one prompt
    /// security refuses, and the caller is shown the profile's placeholder reply.
    /// </summary>
    /// <param name="services">The service provider.</param>
    /// <param name="profile">The AI profile.</param>
    /// <param name="sessionId">The session identifier.</param>
    /// <param name="prompt">The user prompt.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    protected virtual async Task<PromptSecurityResult> ValidatePromptSecurityAsync(IServiceProvider services, AIProfile profile, string sessionId, string prompt, CancellationToken cancellationToken)
    {
        var result = await ValidateWithSecurityServiceAsync(services, profile, sessionId, prompt, cancellationToken);

        if (result.IsBlocked || !AIGuardrailService.IsOn(profile, AIGuardrailDirection.Customer))
        {
            return result;
        }

        var guardrails = services.GetService<AIGuardrailService>();

        if (guardrails is null)
        {
            return result;
        }

        var verdict = await guardrails.CheckAsync(profile, prompt, AIGuardrailDirection.Customer, sessionId, cancellationToken);

        if (verdict is null)
        {
            return result;
        }

        _guardrailReply = verdict.Reply;

        return AIGuardrailService.ToSecurityResult(verdict);
    }

    private async Task<PromptSecurityResult> ValidateWithSecurityServiceAsync(IServiceProvider services, AIProfile profile, string sessionId, string prompt, CancellationToken cancellationToken)
    {
        var securityService = services.GetService<IPromptSecurityService>();

        if (securityService == null)
        {
            return PromptSecurityResult.Safe;
        }

        var visitorIdentity = ResolveVisitorIdentity(services);
        var context = new PromptSecurityContext
        {
            Prompt = prompt,
            SessionId = sessionId,
            ProfileId = profile.ItemId,
            Profile = profile,
            User = Context.User,
            ConnectionId = Context.ConnectionId,
            VisitorId = visitorIdentity.VisitorId,
            RemoteAddressHash = visitorIdentity.RemoteAddressHash,
            RemoteAddress = visitorIdentity.RemoteAddress,
        };

        return await securityService.ValidateInputAsync(context, cancellationToken);
    }

    /// <summary>
    /// Checks whether the current caller is authorized to use the given profile.
    /// Override to perform framework-specific authorization checks.
    /// The default implementation always returns <c>true</c>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="profile">The profile.</param>
    protected virtual Task<bool> AuthorizeProfileAsync(IServiceProvider services, AIProfile profile)
    {
        return Task.FromResult(true);
    }

    /// <summary>
    /// Checks whether the current caller owns an existing chat session: the signed-in user who started it, or,
    /// for a visitor's session, the same visitor. Every hub method that reads or continues a session by its id
    /// calls this, so knowing another user's session id is not enough to read or write it. Override to let
    /// others in as well, such as administrators reviewing conversations.
    /// </summary>
    /// <param name="services">The service provider.</param>
    /// <param name="chatSession">The session being accessed.</param>
    protected virtual Task<bool> AuthorizeSessionAsync(IServiceProvider services, AIChatSession chatSession)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(chatSession);

        if (!string.IsNullOrEmpty(chatSession.UserId))
        {
            return Task.FromResult(string.Equals(chatSession.UserId, GetSignedInUserId(), StringComparison.Ordinal));
        }

        if (!string.IsNullOrEmpty(chatSession.ClientId))
        {
            var visitorId = _visitorId ?? services.GetService<IAIVisitorIdentityResolver>()?.Resolve()?.VisitorId;

            return Task.FromResult(string.Equals(chatSession.ClientId, visitorId, StringComparison.Ordinal));
        }

        // A session with no owner, such as one started by another channel, belongs to nobody who can prove it.
        return Task.FromResult(false);
    }

    private string GetSignedInUserId()
    {
        var user = Context.User;

        return user?.Identity?.IsAuthenticated == true
            ? user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.Identity.Name
            : null;
    }

    /// <summary>
    /// Remembers who the visitor is while the request that says so is still there. The page of a turn can go away while the
    /// message is checked or waits for an earlier turn, and the message still belongs in the visitor's own session.
    /// </summary>
    /// <param name="services">The service provider of the turn.</param>
    private void RememberVisitor(IServiceProvider services)
    {
        _visitorId ??= services.GetService<IAIVisitorIdentityResolver>()?.ResolveVisitorId();
    }

    /// <summary>
    /// Called after a streaming response has been fully collected and saved.
    /// Override to perform analytics, citation collection, or workflow triggers.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="context">The context.</param>
    protected virtual Task OnMessageCompletedAsync(IServiceProvider services, ChatMessageCompletedContext context)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// Collects references (citations) during streaming. Called after each chunk
    /// and once after the stream ends. Override to integrate citation collection.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="handlerContext">The handler context.</param>
    /// <param name="references">The references.</param>
    /// <param name="contentItemIds">The content item ids.</param>
    protected virtual void CollectStreamingReferences(IServiceProvider services, ChatResponseHandlerContext handlerContext, Dictionary<string, AICompletionReference> references, HashSet<string> contentItemIds)
    {
        // No-op. Hosts can override to integrate citation collection.
    }

    /// <summary>
    /// Generates a title for a new session. The default implementation uses AI
    /// title generation when configured on the profile, falling back to a
    /// truncated user prompt. A failing title generation call degrades to that
    /// fallback rather than propagating, because the callers create the session.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="profile">The profile.</param>
    /// <param name="userPrompt">The user prompt.</param>
    protected virtual async Task<string> GenerateSessionTitleAsync(IServiceProvider services, AIProfile profile, string userPrompt)
    {
        var titleUserPrompt = BuildTitleUserPrompt(profile, userPrompt);
        if (profile.TitleType == AISessionTitleType.Generated)
        {
            string generated = null;

            try
            {
                generated = await GetAIGeneratedTitleAsync(services, profile, titleUserPrompt);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A title is cosmetic, but this runs inside GetOrCreateSessionAsync, so letting a
                // utility-deployment failure escape aborts whatever asked for the session. On the
                // realtime path that is the entire voice conversation: StartRealtimeWebRtc receives an
                // empty session id on the first turn, so a misconfigured utility deployment ended the
                // session before any audio flowed, while later turns - which already carry a session id
                // and generate their title through GenerateRealtimeSessionTitleAsync - were unaffected.
                Logger.LogWarning(ex, "Failed to generate a session title for profile {ProfileId}. Falling back to the user prompt.", profile.ItemId);
            }

            if (!string.IsNullOrEmpty(generated))
            {
                return generated;
            }
        }

        return ChatText.Truncate(titleUserPrompt, 255);
    }

    /// <summary>
    /// Generates the session title for a realtime conversation without blocking the audio pump. Title generation
    /// is an LLM call and the first user transcript typically arrives while the assistant is already speaking, so
    /// awaiting it inline stalls assistant audio delivery. Failures are logged and swallowed: an ungenerated title
    /// must never end a voice conversation.
    /// </summary>
    /// <param name="services">The scoped service provider for the session.</param>
    /// <param name="profile">The profile the session belongs to.</param>
    /// <param name="chatSession">The session whose title is being generated.</param>
    /// <param name="userPrompt">The first spoken utterance.</param>
    private async Task GenerateRealtimeSessionTitleAsync(
        IServiceProvider services,
        AIProfile profile,
        AIChatSession chatSession,
        string userPrompt)
    {
        // Yield first so the caller (the output pump) continues immediately rather than running the LLM call
        // synchronously up to its first await.
        await Task.Yield();

        try
        {
            chatSession.Title = await GenerateSessionTitleAsync(services, profile, userPrompt);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to generate a title for realtime chat session {SessionId}.", chatSession.SessionId);
        }
    }

    private static bool IsSpeechAuthenticationFailure(Exception ex)
    {
        var message = ex?.ToString();
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        return message.Contains("AuthenticationFailure", StringComparison.OrdinalIgnoreCase) || message.Contains("Authentication error (401)", StringComparison.OrdinalIgnoreCase) || message.Contains("check subscription information and region name", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> GetAIGeneratedTitleAsync(IServiceProvider services, AIProfile profile, string userPrompt)
    {
        var aiTemplateService = services.GetService<ITemplateService>();
        var completionContextBuilder = services.GetService<IAICompletionContextBuilder>();
        var completionService = services.GetService<IAICompletionService>();
        if (aiTemplateService is null || completionContextBuilder is null || completionService is null)
        {
            return null;
        }

        var titleSystemMessage = await aiTemplateService.RenderAsync(AITemplateIds.TitleGeneration);
        var context = await completionContextBuilder.BuildAsync(profile, c =>
        {
            c.SystemMessage = titleSystemMessage;
            c.FrequencyPenalty = 0;
            c.PresencePenalty = 0;
            c.TopP = 1;
            c.Temperature = null;
            c.MaxTokens = 64;
            c.DataSourceId = null;
            c.DisableTools = true;

            // Title generation runs on the utility deployment, so the values selected for that
            // deployment are applied instead of the chat deployment's.
            c.IsUtilityCompletion = true;
        });
        var deploymentManager = services.GetService<IAIDeploymentManager>();
        if (deploymentManager is null)
        {
            return null;
        }

        var chatDeployment = await deploymentManager.ResolveUtilityOrDefaultAsync(utilityDeploymentName: context.UtilityDeploymentName, chatDeploymentName: context.ChatDeploymentName);
        if (chatDeployment is null)
        {
            return null;
        }

        context.AdditionalProperties[AICompletionContextKeys.UsagePurpose] = AIUsagePurposes.TitleGeneration;

        var titleResponse = await completionService.CompleteAsync(chatDeployment, [new(ChatRole.User, userPrompt),], context);

        return titleResponse.Messages.Count > 0 ? ChatText.Truncate(titleResponse.Messages.First().Text, 255) : null;
    }

    /// <summary>
    /// Builds title user prompt.
    /// </summary>
    /// <param name="profile">The profile.</param>
    /// <param name="userPrompt">The user prompt.</param>
    protected static string BuildTitleUserPrompt(AIProfile profile, string userPrompt)
    {
        var trimmedUserPrompt = userPrompt?.Trim();

        if (profile.TryGet<AIProfileMetadata>(out var profileMetadata))
        {
            var initialPrompt = profileMetadata.InitialPrompt?.Trim();
            if (!string.IsNullOrWhiteSpace(initialPrompt))
            {
                return string.IsNullOrWhiteSpace(trimmedUserPrompt) ? initialPrompt : $"{initialPrompt}\n\n{trimmedUserPrompt}";
            }
        }

        return trimmedUserPrompt;
    }

    /// <summary>
    /// Gets the SignalR group name for a chat session. Clients in this group
    /// receive deferred responses delivered via webhook or external callback.
    /// </summary>
    /// <param name="sessionId">The session id.</param>
    public static string GetSessionGroupName(string sessionId)
    {
        return $"aichat-session-{sessionId}";
    }

    /// <summary>
    /// Resolves the deployment settings for speech services. Override in another
    /// host to read from its preferred settings source.
    /// </summary>
    /// <param name="services">The service collection.</param>
    protected virtual Task<DefaultAIDeploymentSettings> GetDeploymentSettingsAsync(IServiceProvider services)
    {
        var options = services.GetService<IOptionsMonitor<DefaultAIDeploymentSettings>>();

        return Task.FromResult(options?.CurrentValue ?? new DefaultAIDeploymentSettings());
    }

    /// <summary>
    /// Streams a chat response for the given prompt. Creates a new session on the
    /// fly when <paramref name = "sessionId"/> is empty.
    /// </summary>
    /// <param name="profileId">The profile id.</param>
    /// <param name="prompt">The prompt.</param>
    /// <param name="sessionId">The session id.</param>
    /// <param name="sessionProfileId">The session profile id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public virtual ChannelReader<CompletionPartialMessage> SendMessage(string profileId, string prompt, string sessionId, string sessionProfileId, CancellationToken cancellationToken)
    {
        var channel = Channel.CreateUnbounded<CompletionPartialMessage>();

        BeginTurnRun(sessionId, cancellationToken);
        _ = RunTurnInScopeAsync(services => HandleSendMessageAsync(channel.Writer, services, profileId, prompt, sessionId, sessionProfileId, cancellationToken));

        return channel.Reader;
    }

    /// <summary>
    /// Runs one AG-UI run and streams its events (the AG-UI wire format, one JSON object per event). The input is an
    /// AG-UI <c>RunAgentInput</c>: the thread id is the chat session id (empty for a new session), the newest user
    /// message is the prompt, <c>forwardedProps.profileId</c> names the AI profile, and <c>context</c>,
    /// <c>state</c> and <c>resume</c> carry the page context, the shared state and the answers to tool approvals.
    /// </summary>
    /// <remarks>
    /// The run keeps going for a while when the connection drops (for example when the page is reloaded, or a page tool
    /// opened another page), so its answer is saved; a stop the user asks for ends it at once. The page that takes over
    /// follows it with <see cref="WatchAnswer"/> and stops it with <see cref="StopAnswer"/>.
    /// </remarks>
    /// <param name="input">The AG-UI run input.</param>
    /// <param name="cancellationToken">The cancellation token of the stream.</param>
    /// <returns>The run's events.</returns>
    public virtual ChannelReader<JsonElement> RunAgent(JsonElement input, CancellationToken cancellationToken)
    {
        var output = Channel.CreateUnbounded<JsonElement>(new UnboundedChannelOptions { SingleReader = true });
        AGUIChatTurn turn;

        try
        {
            turn = CreateAGUITurn(AGUIJson.DeserializeInput(input), output.Writer);
            turn.ContinuesOnNextPage = true;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            Logger.LogWarning(ex, "The AG-UI run input could not be read.");

            output.Writer.TryWrite(AGUIJson.SerializeEvent(new RunErrorEvent
            {
                Message = GetInvalidRunInputMessage(),
                Code = "invalid_input",
            }));
            output.Writer.TryComplete();

            return output.Reader;
        }

        var runCancellation = CreateRunCancellation(cancellationToken);

        BeginTurnRun(turn.Request.ThreadId, cancellationToken, runCancellation);
        _ = RunTurnInScopeAsync(services => ExecuteAGUIRunAsync(turn, services, output.Writer, runCancellation));

        return output.Reader;
    }

    /// <summary>
    /// Runs an AG-UI run without a SignalR connection, for example for the AG-UI HTTP endpoint, and writes its events
    /// to <paramref name="output"/>. Set the hub's <see cref="Hub.Context"/> to the caller first. It is internal so
    /// SignalR does not offer it to clients.
    /// </summary>
    /// <param name="input">The AG-UI run input.</param>
    /// <param name="services">The services of the request.</param>
    /// <param name="output">Receives each event.</param>
    /// <param name="cancellationToken">The cancellation token of the request.</param>
    /// <returns>A task that completes when the run ended.</returns>
    internal async Task RunAgentWithoutConnectionAsync(RunAgentInput input, IServiceProvider services, Func<BaseEvent, CancellationToken, ValueTask> output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(output);

        var request = AGUIRunRequest.From(input);
        var events = new AGUIRunEventWriter(
            request.ThreadId,
            request.RunId,
            output,
            new HashSet<string>(request.ClientTools.Select(tool => tool.Name), StringComparer.Ordinal));
        var turn = new AGUIChatTurn(request, events);

        await RunAsUserAsync(services, Context?.User, GetConnectionHttpContext(), WithTurnTokenUsage(scopedServices => ExecuteAGUIRunAsync(turn, scopedServices, output: null, new AGUIRunCancellation(cancellationToken))));
    }

    /// <summary>
    /// Handles one AG-UI run: resumes the previous run when the input answers its approvals or client tool calls,
    /// and otherwise sends the input's newest user message through the chat pipeline.
    /// </summary>
    /// <param name="turn">The run.</param>
    /// <param name="services">The service provider.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the run is handled.</returns>
    protected virtual async Task HandleRunAgentAsync(AGUIChatTurn turn, IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(turn);

        var request = turn.Request;

        if (request.IsResume)
        {
            await ResumeAGUIRunAsync(turn, services, cancellationToken);

            return;
        }

        if (request.IsContinuation)
        {
            await ContinueAGUIRunAsync(turn, services, cancellationToken);

            return;
        }

        if (string.IsNullOrWhiteSpace(request.ProfileId))
        {
            await turn.Events.ErrorAsync(GetRequiredFieldMessage("profileId"), "invalid_input", CancellationToken.None);

            return;
        }

        await HandleSendMessageAsync(turn, services, request.ProfileId, request.Prompt, request.ThreadId, request.SessionProfileId, cancellationToken);
    }

    /// <summary>
    /// Gets the message for a run whose input could not be read.
    /// </summary>
    protected virtual string GetInvalidRunInputMessage()
    {
        return "The request could not be read.";
    }

    /// <summary>
    /// Gets the message the model reads when a run continues, on the page a page tool opened, the turn that opened it.
    /// </summary>
    /// <param name="loadedPage">The page that loaded, as the client describes it (its title and address), or
    /// <see langword="null"/>.</param>
    protected virtual string GetContinueOnNextPagePrompt(string loadedPage)
    {
        var page = string.IsNullOrWhiteSpace(loadedPage) ? "A new page" : $"The page \"{loadedPage}\"";

        return $"{page} has loaded in my browser. Continue with my last request, using this page's tools if you need them. If this is not the page the request needs, open the right one. Do not repeat what you already did.";
    }

    /// <summary>
    /// Gets the message for a continuation run that finds no turn waiting to be continued.
    /// </summary>
    protected virtual string GetNothingToContinueMessage()
    {
        return "There is nothing waiting to be continued in this chat.";
    }

    /// <summary>
    /// Gets the message for a resumed run that finds nothing waiting for an answer.
    /// </summary>
    protected virtual string GetNothingToResumeMessage()
    {
        return "There is nothing waiting for an answer in this chat.";
    }

    /// <summary>
    /// Gets the message for a resumed run that starts while another resume of the same chat is still running.
    /// </summary>
    protected virtual string GetResumeInProgressMessage()
    {
        return "Your answers to this chat are already being processed.";
    }

    private AGUIChatTurn CreateAGUITurn(RunAgentInput input, ChannelWriter<JsonElement> output)
    {
        var request = AGUIRunRequest.From(input);

        // Nobody reads the events of a run whose page is gone, so they are not kept until it ends.
        var connectionAborted = Context?.ConnectionAborted ?? CancellationToken.None;
        var events = new AGUIRunEventWriter(
            request.ThreadId,
            request.RunId,
            (evt, _) => connectionAborted.IsCancellationRequested
                ? ValueTask.CompletedTask
                : output.WriteAsync(AGUIJson.SerializeEvent(evt), CancellationToken.None),
            new HashSet<string>(request.ClientTools.Select(tool => tool.Name), StringComparer.Ordinal));

        return new AGUIChatTurn(request, events);
    }

    private AGUIRunCancellation CreateRunCancellation(CancellationToken streamToken)
    {
        var connectionAborted = Context?.ConnectionAborted ?? CancellationToken.None;
        var options = _services.GetService<IOptions<AGUIChatOptions>>()?.Value ?? new AGUIChatOptions();

        return new AGUIRunCancellation(options.DisconnectedRunTimeout, streamToken, connectionAborted);
    }

    private async Task ExecuteAGUIRunAsync(AGUIChatTurn turn, IServiceProvider services, ChannelWriter<JsonElement> output, AGUIRunCancellation cancellation)
    {
        using (cancellation)
        {
            // The caller's errors end the run instead of reaching the client separately. A run over HTTP has no
            // clients at all.
            Clients = new AGUIHubCallerClients<TClient>(output is null ? null : Clients, turn);
            turn.Events.ToolDisplayTextResolver ??= CreateToolDisplayTextResolver(services, Logger);
            turn.Events.IsClientToolOffered ??= OfferedClientTools.Contains;

            try
            {
                await HandleRunAgentAsync(turn, services, cancellation.Token);
            }
            catch (OperationCanceledException) when (cancellation.Token.IsCancellationRequested)
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug("The AG-UI run {RunId} was cancelled.", turn.Events.RunId);
                }
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "An error occurred while running the AG-UI run {RunId}.", turn.Events.RunId);

                await turn.Events.ErrorAsync(GetFriendlyErrorMessage(ex), code: null, CancellationToken.None);
            }
            finally
            {
                await turn.Events.FinishAsync(CancellationToken.None);
                output?.TryComplete();
            }

            _turnRun?.EndAnswer();

            // The page that started the run is gone (it was reloaded, or a page tool opened another page). The page that
            // took over loaded the session before the answer was saved, and joined the session's group, so it gets the
            // session again.
            if (output is not null && cancellation.ConnectionLost && !string.IsNullOrEmpty(turn.Events.ThreadId))
            {
                await SendSessionToGroupAsync(services, turn.Events.ThreadId);
            }
        }
    }

    /// <summary>
    /// Creates what finds the title of a tool call for a run's events: a call to an agent shows the agent's title
    /// (its profile's <see cref="AIProfile.DisplayText"/>), as the agent's approval requests do. The agents are read
    /// once, at the run's first tool call. Only the agents the caller is offered have a title here: a client may give its
    /// own tool the name of an agent it may not know of. A title that cannot be read leaves the tool's name.
    /// </summary>
    /// <param name="services">The services of the run.</param>
    /// <param name="logger">The logger.</param>
    /// <returns>The resolver.</returns>
    internal static Func<string, CancellationToken, ValueTask<string>> CreateToolDisplayTextResolver(IServiceProvider services, ILogger logger)
    {
        Dictionary<string, string> agentTitles = null;

        return async (toolName, cancellationToken) =>
        {
            if (agentTitles is null)
            {
                agentTitles = new Dictionary<string, string>(StringComparer.Ordinal);

                try
                {
                    var agents = await services.GetRequiredService<IAIProfileManager>().GetAsync(AIProfileType.Agent, cancellationToken);

                    foreach (var agent in agents ?? [])
                    {
                        if (!string.IsNullOrEmpty(agent?.Name) &&
                            !string.IsNullOrWhiteSpace(agent.DisplayText) &&
                            await services.IsAIAgentOfferedAsync(agent, cancellationToken))
                        {
                            agentTitles.TryAdd(agent.Name, agent.DisplayText);
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "The titles of the agents could not be read; their calls show the agents' names.");
                }
            }

            return agentTitles.GetValueOrDefault(toolName);
        };
    }

    /// <summary>
    /// Sends the newest messages of a session, as it is now, to the connections in its group, which loaded it or sent a
    /// message to it. They keep the older messages they have.
    /// </summary>
    /// <param name="services">The service provider.</param>
    /// <param name="sessionId">The session id.</param>
    /// <returns>A task that completes when the session is sent.</returns>
    private async Task SendSessionToGroupAsync(IServiceProvider services, string sessionId)
    {
        try
        {
            var chatSession = await services.GetRequiredService<IAIChatSessionManager>().FindAsync(sessionId);

            if (chatSession is null)
            {
                return;
            }

            var page = await GetRecentMessagesAsync(services, chatSession, AIChatSessionMessagePage.DefaultMessageCount);

            await Clients.Group(GetSessionGroupName(chatSession.SessionId)).LoadSession(page);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "The session {SessionId} could not be sent to its group after its run ended.", sessionId);
        }
    }

    /// <summary>
    /// Records the WebMCP page tools the caller's browser tab offers, in place of what it reported before. The
    /// completions of the messages the tab sends can then call them, when the session's profile allows page tools.
    /// Records nothing when the host has not registered page tools.
    /// </summary>
    /// <param name="tools">The tools the tab reports. Tools that fail the checks are dropped.</param>
    /// <returns>How many tools were recorded.</returns>
    public virtual async Task<int> SetPageTools(WebMcpPageToolDescriptor[] tools)
    {
        var connectionId = Context.ConnectionId;
        var count = 0;

        await ExecuteInScopeAsync(services =>
        {
            var registry = services.GetService<IWebMcpPageToolRegistry>();

            if (registry is not null)
            {
                count = registry.Register(connectionId, tools ?? []);
            }

            return Task.CompletedTask;
        });

        return count;
    }

    /// <summary>
    /// Forgets the WebMCP page tools the caller's browser tab reported.
    /// </summary>
    public virtual Task ClearPageTools()
    {
        var connectionId = Context.ConnectionId;

        return ExecuteInScopeAsync(services =>
        {
            services.GetService<IWebMcpPageToolRegistry>()?.Remove(connectionId);

            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// Forgets the WebMCP page tools of a closed connection.
    /// </summary>
    /// <param name="exception">The error that closed the connection, if any.</param>
    public override async Task OnDisconnectedAsync(Exception exception)
    {
        var connectionId = Context.ConnectionId;

        await ExecuteInScopeAsync(services =>
        {
            services.GetService<IWebMcpPageToolRegistry>()?.Remove(connectionId);

            return Task.CompletedTask;
        });

        await base.OnDisconnectedAsync(exception);
    }

    /// <summary>
    /// Loads an existing session and sends all of its messages to the caller.
    /// Also joins the caller to the session's SignalR group for deferred responses.
    /// </summary>
    /// <param name="sessionId">The session id.</param>
    public virtual async Task LoadSession(string sessionId)
    {
        await RunInScopeAsync(async services =>
        {
            var accessibleSession = await FindAccessibleSessionAsync(services, sessionId);

            if (accessibleSession is null)
            {
                return;
            }

            var (chatSession, profile) = accessibleSession.Value;

            // Joined before the messages are read, so an answer that is saved in between is either read or sent.
            await Groups.AddToGroupAsync(Context.ConnectionId, GetSessionGroupName(chatSession.SessionId));

            var prompts = await services.GetRequiredService<IAIChatSessionPromptStore>().GetPromptsAsync(chatSession.SessionId);
            await Clients.Caller.LoadSession(CreateSessionPayload(chatSession, profile, prompts));
        });
    }

    /// <summary>
    /// Joins the caller to an existing session's SignalR group, so it gets deferred responses and notifications, without
    /// loading any message. A chat that is not open yet calls this, and loads the messages when the person opens it.
    /// </summary>
    /// <param name="sessionId">The session id.</param>
    /// <returns><see langword="true"/> when the caller joined the session; otherwise, <see langword="false"/>.</returns>
    public virtual async Task<bool> JoinSession(string sessionId)
    {
        var hasJoined = false;

        await RunInScopeAsync(async services =>
        {
            var accessibleSession = await FindAccessibleSessionAsync(services, sessionId);

            if (accessibleSession is null)
            {
                return;
            }

            await Groups.AddToGroupAsync(Context.ConnectionId, GetSessionGroupName(accessibleSession.Value.ChatSession.SessionId));
            hasJoined = true;
        });

        return hasJoined;
    }

    /// <summary>
    /// Loads the newest messages of an existing session. Also joins the caller to the session's SignalR group for
    /// deferred responses. Finished tool calls come without their input and result, except for the newest turn's.
    /// </summary>
    /// <param name="sessionId">The session id.</param>
    /// <param name="messageCount">
    /// About how many messages to load, from 1 to 100. The page can hold up to twice as many, to start at a user message.
    /// </param>
    /// <returns>The messages, or <see langword="null"/> when the caller cannot load the session.</returns>
    public virtual async Task<AIChatSessionMessagePage> LoadRecentMessages(string sessionId, int messageCount)
    {
        AIChatSessionMessagePage page = null;

        await RunInScopeAsync(async services =>
        {
            var accessibleSession = await FindAccessibleSessionAsync(services, sessionId);

            if (accessibleSession is null)
            {
                return;
            }

            var chatSession = accessibleSession.Value.ChatSession;

            // Joined before the messages are read, so an answer that is saved in between is either read or sent.
            await Groups.AddToGroupAsync(Context.ConnectionId, GetSessionGroupName(chatSession.SessionId));
            page = await GetRecentMessagesAsync(services, chatSession, messageCount);
        });

        return page;
    }

    /// <summary>
    /// Loads the messages of an existing session that come right before one the caller already has.
    /// </summary>
    /// <param name="sessionId">The session id.</param>
    /// <param name="beforeMessageId">The id of the oldest message the caller has.</param>
    /// <param name="messageCount">
    /// About how many messages to load, from 1 to 100. The page can hold up to twice as many, to start at a user message.
    /// </param>
    /// <returns>The messages, or <see langword="null"/> when the caller cannot load the session.</returns>
    public virtual async Task<AIChatSessionMessagePage> LoadEarlierMessages(string sessionId, string beforeMessageId, int messageCount)
    {
        if (string.IsNullOrWhiteSpace(beforeMessageId))
        {
            await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(beforeMessageId)));

            return null;
        }

        AIChatSessionMessagePage page = null;

        await RunInScopeAsync(async services =>
        {
            var accessibleSession = await FindAccessibleSessionAsync(services, sessionId);

            if (accessibleSession is null)
            {
                return;
            }

            page = await GetMessagePageAsync(services, accessibleSession.Value.ChatSession, beforeMessageId, messageCount);
        });

        return page;
    }

    /// <summary>
    /// Gets the input and the result of a tool call, which the pages of messages leave out.
    /// </summary>
    /// <param name="sessionId">The session id.</param>
    /// <param name="messageId">The id of the message that made the call.</param>
    /// <param name="callId">The id of the call.</param>
    /// <returns>The details, or <see langword="null"/> when the caller cannot load the session or it has no such call.</returns>
    public virtual async Task<AIChatToolCallDetails> GetToolCallDetails(string sessionId, string messageId, string callId)
    {
        if (string.IsNullOrWhiteSpace(messageId) || string.IsNullOrWhiteSpace(callId))
        {
            return null;
        }

        AIChatToolCallDetails details = null;

        await RunInScopeAsync(async services =>
        {
            var accessibleSession = await FindAccessibleSessionAsync(services, sessionId);

            if (accessibleSession is null)
            {
                return;
            }

            var prompt = await services.GetRequiredService<IAIChatSessionPromptStore>().FindByIdAsync(messageId, Context.ConnectionAborted);

            // Being allowed to read this session says nothing about a message of another one.
            if (prompt is null || prompt.SessionId != accessibleSession.Value.ChatSession.SessionId)
            {
                return;
            }

            var toolCall = CreateSessionMessage(prompt).ToolCalls?.FirstOrDefault(call => call.CallId == callId);

            if (toolCall is null)
            {
                return;
            }

            details = new AIChatToolCallDetails
            {
                Arguments = toolCall.Arguments,
                Result = toolCall.Result,
            };
        });

        return details;
    }

    /// <summary>
    /// Hands a message to the answer that is being written in a session, so the assistant takes it into account at its next
    /// step without losing the work it has done. It goes through the same checks as a message that starts a turn. The turn
    /// has to run in this process, for this connection.
    /// </summary>
    /// <param name="sessionId">The session id.</param>
    /// <param name="steerId">The id the client gives the message. The run's events name the message by it.</param>
    /// <param name="text">The message.</param>
    /// <returns>Whether the turn took the message, or why it is refused. A turn takes one while the assistant works through
    /// tool calls; the client stops the turn and sends the message as the next one when it is not taken.</returns>
    public virtual async Task<SteerRunResult> SteerRun(string sessionId, string steerId, string text)
    {
        var result = new SteerRunResult();

        if (string.IsNullOrWhiteSpace(text) || !SteeredTurn.IsValidId(steerId))
        {
            return result;
        }

        text = text.Trim();

        await RunInScopeAsync(async services =>
        {
            var accessibleSession = await FindAccessibleSessionAsync(services, sessionId);

            if (accessibleSession is null)
            {
                return;
            }

            var (chatSession, profile) = accessibleSession.Value;
            var steering = ChatTurnRun.FindOpenSteering(chatSession.SessionId, Context.ConnectionId);

            // Looked up before the checks: a message that is sent as a new turn is checked, and counted, then.
            if (steering is null)
            {
                return;
            }

            var securityResult = await ValidatePromptSecurityAsync(services, profile, chatSession.SessionId, text, Context.ConnectionAborted);

            if (securityResult.IsBlocked)
            {
                result.ErrorMessage = GetBlockedPromptMessage(securityResult);

                return;
            }

            var usesDelimiters = services.GetService<IOptions<PromptSecurityOptions>>()?.Value.EnableInputDelimiters == true;

            result.IsAccepted = steering.TryAdd(new SteerMessage(steerId, text, usesDelimiters ? UserInputDelimiters.Wrap(text) : text));
        });

        return result;
    }

    /// <summary>
    /// Follows an answer that goes on although its page is gone, for the page that took over. As long as a page asks, the
    /// answer is not cut off after <see cref="AGUIChatOptions.DisconnectedRunTimeout"/>. The page gets the session with
    /// <see cref="IAIChatHubClient.LoadSession"/> once the answer ended.
    /// </summary>
    /// <param name="sessionId">The session id.</param>
    /// <returns><see langword="true"/> while such an answer is being written; otherwise, <see langword="false"/>. An answer
    /// that streams to an open page is not one.</returns>
    public virtual async Task<bool> WatchAnswer(string sessionId)
    {
        var isAnswering = false;

        if (!ChatTurnRun.HasLeftAnswer(sessionId))
        {
            return false;
        }

        await RunInScopeAsync(async services =>
        {
            // The page asks again and again, so a session that was deleted meanwhile is no error.
            if (await services.GetRequiredService<IAIChatSessionManager>().FindAsync(sessionId) is null)
            {
                return;
            }

            var accessibleSession = await FindAccessibleSessionAsync(services, sessionId);

            isAnswering = accessibleSession is not null && ChatTurnRun.KeepLeftAnswersGoing(accessibleSession.Value.ChatSession.SessionId);
        });

        return isAnswering;
    }

    /// <summary>
    /// Stops an answer that goes on although its page is gone. What it had is saved, marked as stopped.
    /// </summary>
    /// <param name="sessionId">The session id.</param>
    public virtual Task StopAnswer(string sessionId)
    {
        return RunInScopeAsync(async services =>
        {
            var accessibleSession = await FindAccessibleSessionAsync(services, sessionId);

            if (accessibleSession is not null)
            {
                ChatTurnRun.StopLeftAnswers(accessibleSession.Value.ChatSession.SessionId);
            }
        });
    }

    /// <summary>
    /// Takes back a message <see cref="SteerRun"/> accepted, when the client stops the run or lost its events.
    /// </summary>
    /// <param name="sessionId">The session id.</param>
    /// <param name="steerId">The id the client gave the message.</param>
    /// <returns><see langword="true"/> when the message is part of the conversation already; <see langword="false"/> when it
    /// is not and never will be, so the client can send it.</returns>
    public virtual async Task<bool> WithdrawSteer(string sessionId, string steerId)
    {
        var isApplied = false;

        if (!SteeredTurn.IsValidId(steerId))
        {
            return isApplied;
        }

        await RunInScopeAsync(async services =>
        {
            var accessibleSession = await FindAccessibleSessionAsync(services, sessionId);

            if (accessibleSession is null)
            {
                return;
            }

            var chatSession = accessibleSession.Value.ChatSession;
            var isWithdrawn = await ChatTurnRun.WithdrawSteerAsync(chatSession.SessionId, steerId, Context.ConnectionAborted);

            if (isWithdrawn is not null)
            {
                isApplied = !isWithdrawn.Value;

                return;
            }

            // The turn is over: the message is in the conversation, or the turn ended without it.
            var prompts = await services.GetRequiredService<IAIChatSessionPromptStore>().GetPromptsAsync(chatSession.SessionId);

            isApplied = prompts.Any(prompt => prompt.TryGet<SteerMetadata>(out var metadata) && metadata.SteerId == steerId);
        });

        return isApplied;
    }

    /// <summary>
    /// Finds a session the caller asks for by its id, and its profile, when the caller may read it. Reports the problem
    /// to the caller when they cannot. Every method that loads a session, or a part of one, goes through here.
    /// </summary>
    /// <param name="services">The service provider.</param>
    /// <param name="sessionId">The session id.</param>
    /// <returns>The session and its profile, or <see langword="null"/>.</returns>
    protected virtual async Task<(AIChatSession ChatSession, AIProfile Profile)?> FindAccessibleSessionAsync(IServiceProvider services, string sessionId)
    {
        ArgumentNullException.ThrowIfNull(services);

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(sessionId)));

            return null;
        }

        var chatSession = await services.GetRequiredService<IAIChatSessionManager>().FindAsync(sessionId);

        if (chatSession is null)
        {
            await Clients.Caller.ReceiveError(GetSessionNotFoundMessage());

            return null;
        }

        var profile = await services.GetRequiredService<IAIProfileManager>().FindByIdAsync(chatSession.ProfileId);

        if (profile is null)
        {
            await Clients.Caller.ReceiveError(GetProfileNotFoundMessage());

            return null;
        }

        if (!await AuthorizeProfileAsync(services, profile))
        {
            await Clients.Caller.ReceiveError(GetNotAuthorizedMessage());

            return null;
        }

        // Reported as not found, so a caller probing session ids cannot tell which ones exist.
        if (!await AuthorizeSessionAsync(services, chatSession))
        {
            await Clients.Caller.ReceiveError(GetSessionNotFoundMessage());

            return null;
        }

        return (chatSession, profile);
    }

    /// <summary>
    /// Gets the page with the newest messages of a session, and its documents.
    /// </summary>
    /// <param name="services">The service provider.</param>
    /// <param name="chatSession">The session.</param>
    /// <param name="messageCount">The number of messages to load.</param>
    /// <returns>The page.</returns>
    private async Task<AIChatSessionMessagePage> GetRecentMessagesAsync(IServiceProvider services, AIChatSession chatSession, int messageCount)
    {
        var page = await GetMessagePageAsync(services, chatSession, beforeMessageId: null, messageCount);

        page.Documents = chatSession.Documents;

        return page;
    }

    /// <summary>
    /// Gets a page of a session's messages.
    /// </summary>
    /// <param name="services">The service provider.</param>
    /// <param name="chatSession">The session.</param>
    /// <param name="beforeMessageId">The id of the message the page ends before, or <see langword="null"/> for the newest messages.</param>
    /// <param name="messageCount">The number of messages to load. A number out of range is brought into it.</param>
    /// <returns>The page.</returns>
    private async Task<AIChatSessionMessagePage> GetMessagePageAsync(
        IServiceProvider services,
        AIChatSession chatSession,
        string beforeMessageId,
        int messageCount)
    {
        messageCount = Math.Clamp(messageCount, 1, AIChatSessionMessagePage.MaxMessageCount);

        var prompts = await services.GetRequiredService<IAIChatSessionPromptStore>()
            .GetPromptsBeforeAsync(chatSession.SessionId, beforeMessageId, ChatHistoryPageBuilder.GetReadCount(messageCount));
        var page = ChatHistoryPageBuilder.Build(prompts, messageCount, isNewest: beforeMessageId is null, CreateSessionMessage);

        page.SessionId = chatSession.SessionId;

        return page;
    }

    /// <summary>
    /// Creates a new chat session for the given profile and returns it to the caller.
    /// </summary>
    /// <param name="profileId">The profile id.</param>
    /// <param name="initialResponseHandlerName">The initial response handler name.</param>
    public virtual async Task StartSession(string profileId, string initialResponseHandlerName = null)
    {
        if (string.IsNullOrWhiteSpace(profileId))
        {
            await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(profileId)));

            return;
        }

        await RunInScopeAsync(async services =>
        {
            var sessionManager = services.GetRequiredService<IAIChatSessionManager>();
            var profileManager = services.GetRequiredService<IAIProfileManager>();
            var promptStore = services.GetRequiredService<IAIChatSessionPromptStore>();
            var profile = await profileManager.FindByIdAsync(profileId);
            if (profile is null)
            {
                await Clients.Caller.ReceiveError(GetProfileNotFoundMessage());

                return;
            }

            if (!await AuthorizeProfileAsync(services, profile))
            {
                await Clients.Caller.ReceiveError(GetNotAuthorizedMessage());

                return;
            }

            if (profile.Type != AIProfileType.Chat)
            {
                await Clients.Caller.ReceiveError(GetOnlyChatProfilesMessage());

                return;
            }

            var sessionStartLimitResult = await EvaluateSessionStartRateLimitAsync(services, profile, Context.ConnectionAborted);

            if (sessionStartLimitResult.IsThrottled)
            {
                await Clients.Caller.ReceiveSessionStartRejected(GetSessionStartRateLimitMessage(sessionStartLimitResult));

                return;
            }

            var chatSession = await sessionManager.NewAsync(profile, new NewAIChatSessionContext());
            if (!string.IsNullOrWhiteSpace(initialResponseHandlerName))
            {
                chatSession.ResponseHandlerName = initialResponseHandlerName.Trim();
            }

            await SaveChatSessionAsync(services, sessionManager, chatSession);
            var prompts = await promptStore.GetPromptsAsync(chatSession.SessionId);
            await Groups.AddToGroupAsync(Context.ConnectionId, GetSessionGroupName(chatSession.SessionId));
            await Clients.Caller.LoadSession(CreateSessionPayload(chatSession, profile, prompts));
        });
    }

    /// <summary>
    /// Rates a message as positive or negative. Toggling the same rating clears it.
    /// </summary>
    /// <param name="sessionId">The session id.</param>
    /// <param name="messageId">The message id.</param>
    /// <param name="isPositive">The is positive.</param>
    public virtual async Task RateMessage(string sessionId, string messageId, bool isPositive)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(messageId))
        {
            return;
        }

        await RunInScopeAsync(async services =>
        {
            var sessionManager = services.GetRequiredService<IAIChatSessionManager>();
            var profileManager = services.GetRequiredService<IAIProfileManager>();
            var promptStore = services.GetRequiredService<IAIChatSessionPromptStore>();
            var chatSession = await sessionManager.FindAsync(sessionId);
            if (chatSession is null || !await AuthorizeSessionAsync(services, chatSession))
            {
                return;
            }

            var profile = await profileManager.FindByIdAsync(chatSession.ProfileId);
            if (profile is null)
            {
                return;
            }

            if (!await AuthorizeProfileAsync(services, profile))
            {
                return;
            }

            var prompt = (await promptStore.GetPromptsAsync(chatSession.SessionId)).FirstOrDefault(p => p.ItemId == messageId);
            if (prompt is null)
            {
                return;
            }

            prompt.UserRating = prompt.UserRating == isPositive ? null : isPositive;
            await promptStore.UpdateAsync(prompt);
            await OnMessageRatedAsync(services, chatSession, promptStore);
            await Clients.Caller.MessageRated(messageId, prompt.UserRating);
        });
    }

    /// <summary>
    /// Called after a message has been rated. Override to record analytics.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="chatSession">The chat session.</param>
    /// <param name="promptStore">The prompt store.</param>
    protected virtual async Task OnMessageRatedAsync(IServiceProvider services, AIChatSession chatSession, IAIChatSessionPromptStore promptStore)
    {
        var eventService = services.GetService<IAIChatSessionEventService>();

        if (eventService is null)
        {
            return;
        }

        var allPrompts = await promptStore.GetPromptsAsync(chatSession.SessionId);
        var ratings = allPrompts
            .Where(prompt => prompt.UserRating.HasValue)
            .Select(prompt => prompt.UserRating.Value)
            .ToList();

        if (ratings.Count > 0)
        {
            await eventService.RecordUserRatingAsync(
                chatSession.SessionId,
                ratings.Count(rating => rating),
                ratings.Count(rating => !rating));
        }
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
                // Authorize the caller against the target session's profile before dispatching.
                // Notification action handlers mutate the session by id (e.g. end/close, reroute),
                // so without this check any caller able to reach the hub could act on an arbitrary
                // session id. This mirrors the per-profile authorization the other hub methods use.
                var sessionManager = services.GetRequiredService<IAIChatSessionManager>();
                var profileManager = services.GetRequiredService<IAIProfileManager>();

                var chatSession = await sessionManager.FindAsync(sessionId);
                if (chatSession is null || !await AuthorizeSessionAsync(services, chatSession))
                {
                    return;
                }

                var profile = await profileManager.FindByIdAsync(chatSession.ProfileId);
                if (profile is null || !await AuthorizeProfileAsync(services, profile))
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
    /// Stops the current conversation by cancelling the conversation CTS.
    /// </summary>
    public virtual Task StopConversation()
    {
        if (Context.Items.TryGetValue(_conversationCtsKey, out var value) && value is CancellationTokenSource cts)
        {
            cts.Cancel();
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Starts a real-time conversation with speech-to-text transcription and
    /// text-to-speech synthesis. The caller streams audio chunks and receives
    /// AI responses as both text tokens and synthesized audio.
    /// </summary>
    /// <param name="profileId">The profile id.</param>
    /// <param name="sessionId">The session id.</param>
    /// <param name="audioChunks">The audio chunks.</param>
    /// <param name="audioFormat">The audio format.</param>
    /// <param name="language">The language.</param>
    public virtual async Task StartConversation(string profileId, string sessionId, IAsyncEnumerable<string> audioChunks, string audioFormat = null, string language = null)
    {
        if (string.IsNullOrWhiteSpace(profileId))
        {
            await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(profileId)));

            return;
        }

        var cancellationToken = Context.ConnectionAborted;
        try
        {
            await RunInScopeAsync(async services =>
            {
                var profileManager = services.GetRequiredService<IAIProfileManager>();
                var deploymentManager = services.GetRequiredService<IAIDeploymentManager>();
                var clientFactory = services.GetRequiredService<IAIClientFactory>();
                var profile = await profileManager.FindByIdAsync(profileId);
                if (profile is null)
                {
                    await Clients.Caller.ReceiveError(GetProfileNotFoundMessage());

                    return;
                }

                if (!await AuthorizeProfileAsync(services, profile))
                {
                    await Clients.Caller.ReceiveError(GetNotAuthorizedMessage());

                    return;
                }

                if (await IsOverMessageRateLimitAsync(services, profile, sessionId, cancellationToken))
                {
                    return;
                }

                if (!profile.TryGetSettings<ChatModeProfileSettings>(out var chatModeSettings) || chatModeSettings.ChatMode != ChatMode.Conversation)
                {
                    await Clients.Caller.ReceiveError(GetConversationNotEnabledMessage());

                    return;
                }

                var deploymentSettings = await GetDeploymentSettingsAsync(services);
                if (string.IsNullOrEmpty(deploymentSettings.DefaultSpeechToTextDeploymentName))
                {
                    await Clients.Caller.ReceiveError(GetNoSttDeploymentMessage());

                    return;
                }

                if (string.IsNullOrEmpty(deploymentSettings.DefaultTextToSpeechDeploymentName))
                {
                    await Clients.Caller.ReceiveError(GetNoTtsDeploymentMessage());

                    return;
                }

                var sttDeployment = await deploymentManager.FindByNameAsync(deploymentSettings.DefaultSpeechToTextDeploymentName);
                if (sttDeployment is null)
                {
                    await Clients.Caller.ReceiveError(GetSttDeploymentNotFoundMessage());

                    return;
                }

                var ttsDeployment = await deploymentManager.FindByNameAsync(deploymentSettings.DefaultTextToSpeechDeploymentName);
                if (ttsDeployment is null)
                {
                    await Clients.Caller.ReceiveError(GetTtsDeploymentNotFoundMessage());

                    return;
                }

                var speechSettings = ProfileSpeech.GetSettings(profile);
                using var speechToTextClient = ProfileSpeech.Decorate(await clientFactory.CreateSpeechToTextClientAsync(sttDeployment), speechSettings);
                using var textToSpeechClient = await ProfileSpeech.DecorateAsync(
                    await clientFactory.CreateTextToSpeechClientAsync(ttsDeployment),
                    speechSettings,
                    deploymentManager,
                    clientFactory,
                    Logger,
                    cancellationToken);
                var persona = await services.ResolvePersonaAsync(profile, cancellationToken);
                var effectiveVoiceName = await services.SelectPersonaVoiceAsync(persona, chatModeSettings.VoiceName, ttsDeployment.Name, deploymentSettings.DefaultTextToSpeechVoiceId, cancellationToken);
                var speechLanguage = !string.IsNullOrWhiteSpace(language)
                    ? language
                    : ProfileSpeech.FirstOrDefault(speechSettings?.RecognitionLanguages) ?? persona?.Language ?? "en-US";
                using var conversationCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Context.Items[_conversationCtsKey] = conversationCts;
                try
                {
                    await RunConversationLoopAsync(profile, sessionId, audioChunks, audioFormat, speechLanguage, speechToTextClient, textToSpeechClient, effectiveVoiceName, services, conversationCts.Token);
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
    /// Starts a speech-to-speech realtime conversation for a chat profile whose chat deployment declares
    /// the realtime capability. The caller streams PCM16 microphone audio (Base64 text frames) and
    /// receives assistant audio plus a both-ends transcript through the existing conversation client
    /// methods. Each completed turn is persisted to the chat session's history, so realtime and text turns
    /// share one transcript.
    /// </summary>
    /// <param name="profileId">The profile id.</param>
    /// <param name="sessionId">The session id (empty to create a new session).</param>
    /// <param name="audioChunks">The stream of Base64-encoded PCM16 microphone audio chunks.</param>
    /// <param name="voice">An optional voice id override.</param>
    /// <param name="language">An optional BCP-47 language hint for input-audio transcription.</param>
    public virtual async Task StartRealtimeConversation(string profileId, string sessionId, IAsyncEnumerable<string> audioChunks, string voice = null, string language = null, int? silenceDurationMs = null, float? vadThreshold = null, bool allowInterruption = true)
    {
        if (string.IsNullOrWhiteSpace(profileId))
        {
            await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(profileId)));

            return;
        }

        var connectionId = Context.ConnectionId;
        var cancellationToken = Context.ConnectionAborted;
        try
        {
            await RunInScopeAsync(async services =>
            {
                // Establish the ambient invocation scope for the whole conversation so AI tools (data
                // source search, documents) observe the correct context and their citations are captured.
                using var invocationScope = AIInvocationScope.Begin();

                var profileManager = services.GetRequiredService<IAIProfileManager>();
                var profile = await profileManager.FindByIdAsync(profileId);
                if (profile is null)
                {
                    await Clients.Caller.ReceiveError(GetProfileNotFoundMessage());

                    return;
                }

                if (!await AuthorizeProfileAsync(services, profile))
                {
                    await Clients.Caller.ReceiveError(GetNotAuthorizedMessage());

                    return;
                }

                if (await IsOverMessageRateLimitAsync(services, profile, sessionId, cancellationToken))
                {
                    return;
                }

                // Conversation mode decides that this is a voice conversation, and the conversation deployment
                // names the model that carries it. The chat deployment is only the text model the profile types
                // to, so the same thread can hold both kinds of turn.
                var chatModeSettings = profile.GetOrCreateSettings<ChatModeProfileSettings>();
                var deploymentSettings = await GetDeploymentSettingsAsync(services);
                var conversation = await ResolveProfileConversationModeAsync(services, profile, chatModeSettings, deploymentSettings, cancellationToken);

                if (!conversation.RealtimeEnabled)
                {
                    await Clients.Caller.ReceiveError(GetRealtimeUnavailableMessage(conversation));

                    return;
                }

                var realtimeDeploymentName = conversation.RealtimeDeploymentName;

                AIChatSession chatSession;
                try
                {
                    (chatSession, _) = await GetOrCreateSessionAsync(services, sessionId, profile, userPrompt: null);
                }
                catch (ChatSessionStartRateLimitedException ex)
                {
                    await Clients.Caller.ReceiveSessionStartRejected(ex.Message);

                    return;
                }

                await Groups.AddToGroupAsync(Context.ConnectionId, GetSessionGroupName(chatSession.SessionId), cancellationToken);

                // The caller's voice, then the profile's own choice, then the persona's, then the deployment default.
                var explicitVoice = !string.IsNullOrWhiteSpace(voice)
                    ? voice
                    : chatModeSettings.VoiceName;
                var effectiveVoice = await services.SelectPersonaVoiceAsync(
                    await services.ResolvePersonaAsync(profile, cancellationToken),
                    explicitVoice,
                    realtimeDeploymentName,
                    deploymentSettings.DefaultRealtimeVoiceId,
                    cancellationToken);

                var sessionManager = services.GetRequiredService<IAIChatSessionManager>();
                var promptStore = services.GetRequiredService<IAIChatSessionPromptStore>();
                var runner = services.GetRequiredService<RealtimeChatSessionRunner>();
                var sink = new SignalRRealtimeConversationSink(Clients.Caller, _timeProvider);
                var turnStore = new ChatSessionRealtimeTurnStore(promptStore);

                var titleGenerated = false;
                var titleTask = Task.CompletedTask;
                var runContext = new RealtimeChatRunContext
                {
                    Resource = profile,
                    SessionId = chatSession.SessionId,
                    RealtimeDeploymentName = realtimeDeploymentName,
                    SilenceDurationMs = silenceDurationMs,
                    VadThreshold = vadThreshold,
                    AllowInterruption = allowInterruption,
                    IdleTimeout = RealtimeTransportSettings.GetIdleTimeout(services),
                    MaxSessionDuration = RealtimeTransportSettings.GetMaxSessionDuration(services),
                    AcknowledgementDelay = RealtimeTransportSettings.GetGroundingAcknowledgementDelay(services),
                    ResponseWatchdogTimeout = RealtimeTransportSettings.GetGroundingResponseWatchdog(services),
                    PromptTitle = profile.PromptSubject,
                    ChatSession = chatSession,
                    Voice = effectiveVoice,
                    SpeechLanguage = language,
                    ReplyLanguage = RealtimeReplyLanguage.Resolve(language, Context.GetHttpContext()),
                    OnUserUtteranceAsync = (text, _) =>
                    {
                        // Generate a session title from the first spoken utterance — off the audio pump. This is an
                        // LLM call, and the utterance transcript usually arrives while the reply is already being
                        // spoken, so awaiting it here stalls the loop that forwards assistant audio and the user
                        // hears a 1-3 second gap in the first answer. The task is awaited at the end of the session
                        // so the generated title is still saved.
                        if (!titleGenerated && (string.IsNullOrWhiteSpace(chatSession.Title) || chatSession.Title == DefaultBlankSessionTitle))
                        {
                            titleGenerated = true;
                            titleTask = GenerateRealtimeSessionTitleAsync(services, profile, chatSession, text);
                        }

                        return Task.CompletedTask;
                    },
                    OnAssistantCompletedAsync = async _ =>
                    {
                        // Persist at each turn boundary so a dropped connection still records history.
                        chatSession.LastActivityUtc = GetUtcNow();
                        await SaveChatSessionAsync(services, sessionManager, chatSession);
                    },
                    // Publish the live session so UpdateRealtimeSettings — which arrives on a different hub
                    // invocation — can reach it.
                    OnSessionStarted = control => services.GetRequiredService<RealtimeSessionRegistry>().Add(connectionId, control),
                };

                try
                {
                    await runner.RunAsync(runContext, turnStore, DecodeBase64AudioAsync(audioChunks, cancellationToken), sink, cancellationToken);
                }
                finally
                {
                    services.GetRequiredService<RealtimeSessionRegistry>().Remove(connectionId);
                }

                await titleTask;
                chatSession.LastActivityUtc = GetUtcNow();
                await SaveChatSessionAsync(services, sessionManager, chatSession);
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
    /// Starts a realtime (speech-to-speech) conversation over the server-relay WebRTC transport. Mirrors
    /// <see cref="StartRealtimeConversation"/> exactly — same profile resolution, authorization, capability gate,
    /// session, voice, run context and persistence — swapping only the two audio boundaries: the browser's Opus
    /// audio arrives through the <see cref="IWebRtcRealtimePeer"/> instead of Base64 SignalR frames, and assistant
    /// audio is returned over the peer by the <see cref="WebRtcRealtimeConversationSink"/>. The orchestrator, tool
    /// loop and runner are untouched.
    /// </summary>
    public virtual async Task StartRealtimeWebRtc(string profileId, string sessionId, string offerSdp, string voice = null, string language = null, int? silenceDurationMs = null, float? vadThreshold = null, bool allowInterruption = true)
    {
        if (string.IsNullOrWhiteSpace(profileId))
        {
            await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(profileId)));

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

                var profileManager = services.GetRequiredService<IAIProfileManager>();
                var profile = await profileManager.FindByIdAsync(profileId);
                if (profile is null)
                {
                    await Clients.Caller.ReceiveError(GetProfileNotFoundMessage());

                    return;
                }

                if (!await AuthorizeProfileAsync(services, profile))
                {
                    await Clients.Caller.ReceiveError(GetNotAuthorizedMessage());

                    return;
                }

                if (await IsOverMessageRateLimitAsync(services, profile, sessionId, cancellationToken))
                {
                    return;
                }

                // Conversation mode decides that this is a voice conversation, and the conversation deployment
                // names the model that carries it. The chat deployment is only the text model the profile types
                // to, so the same thread can hold both kinds of turn.
                var chatModeSettings = profile.GetOrCreateSettings<ChatModeProfileSettings>();
                var deploymentSettings = await GetDeploymentSettingsAsync(services);
                var conversation = await ResolveProfileConversationModeAsync(services, profile, chatModeSettings, deploymentSettings, cancellationToken);

                if (!conversation.RealtimeEnabled)
                {
                    await Clients.Caller.ReceiveError(GetRealtimeUnavailableMessage(conversation));

                    return;
                }

                var realtimeDeploymentName = conversation.RealtimeDeploymentName;

                AIChatSession chatSession;
                try
                {
                    (chatSession, _) = await GetOrCreateSessionAsync(services, sessionId, profile, userPrompt: null);
                }
                catch (ChatSessionStartRateLimitedException ex)
                {
                    await Clients.Caller.ReceiveSessionStartRejected(ex.Message);

                    return;
                }

                await Groups.AddToGroupAsync(Context.ConnectionId, GetSessionGroupName(chatSession.SessionId), cancellationToken);

                // The caller's voice, then the profile's own choice, then the persona's, then the deployment default.
                var explicitVoice = !string.IsNullOrWhiteSpace(voice)
                    ? voice
                    : chatModeSettings.VoiceName;
                var effectiveVoice = await services.SelectPersonaVoiceAsync(
                    await services.ResolvePersonaAsync(profile, cancellationToken),
                    explicitVoice,
                    realtimeDeploymentName,
                    deploymentSettings.DefaultRealtimeVoiceId,
                    cancellationToken);

                var registry = services.GetRequiredService<WebRtcRealtimePeerRegistry>();
                var caller = Clients.Caller;

                await using var peer = await peerFactory.CreateAsync(offerSdp, await RealtimeWebRtcIceServers.ResolveAsync(services, cancellationToken), cancellationToken);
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

                    var sessionManager = services.GetRequiredService<IAIChatSessionManager>();
                    var promptStore = services.GetRequiredService<IAIChatSessionPromptStore>();
                    var runner = services.GetRequiredService<RealtimeChatSessionRunner>();
                    var innerSink = new SignalRRealtimeConversationSink(caller, _timeProvider);
                    var sink = new WebRtcRealtimeConversationSink(innerSink, peer);
                    var turnStore = new ChatSessionRealtimeTurnStore(promptStore);

                    var titleGenerated = false;
                    var titleTask = Task.CompletedTask;
                    var runContext = new RealtimeChatRunContext
                    {
                        Resource = profile,
                        SessionId = chatSession.SessionId,
                        RealtimeDeploymentName = realtimeDeploymentName,
                        SilenceDurationMs = silenceDurationMs,
                        VadThreshold = vadThreshold,
                        AllowInterruption = allowInterruption,
                        IdleTimeout = RealtimeTransportSettings.GetIdleTimeout(services),
                        MaxSessionDuration = RealtimeTransportSettings.GetMaxSessionDuration(services),
                        AcknowledgementDelay = RealtimeTransportSettings.GetGroundingAcknowledgementDelay(services),
                        ResponseWatchdogTimeout = RealtimeTransportSettings.GetGroundingResponseWatchdog(services),
                        PromptTitle = profile.PromptSubject,
                        ChatSession = chatSession,
                        Voice = effectiveVoice,
                        SpeechLanguage = language,
                        ReplyLanguage = RealtimeReplyLanguage.Resolve(language, Context.GetHttpContext()),
                        OnUserUtteranceAsync = (text, _) =>
                        {
                            // Off the audio pump: see the WebSocket transport above for why this must not be awaited
                            // inline (it is an LLM call on the same loop that forwards the assistant's audio).
                            if (!titleGenerated && (string.IsNullOrWhiteSpace(chatSession.Title) || chatSession.Title == DefaultBlankSessionTitle))
                            {
                                titleGenerated = true;
                                titleTask = GenerateRealtimeSessionTitleAsync(services, profile, chatSession, text);
                            }

                            return Task.CompletedTask;
                        },
                        OnAssistantCompletedAsync = async _ =>
                        {
                            chatSession.LastActivityUtc = GetUtcNow();
                            await SaveChatSessionAsync(services, sessionManager, chatSession);
                        },
                        OnSessionStarted = control => services.GetRequiredService<RealtimeSessionRegistry>().Add(connectionId, control),
                    };

                    var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

                    // Cancel the session if the peer drops. The peer can raise Closed during its own disposal
                    // (after this scope disposed the source), so guard against a disposed source on teardown.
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

                        await titleTask;
                        chatSession.LastActivityUtc = GetUtcNow();
                        await SaveChatSessionAsync(services, sessionManager, chatSession);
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
            servers = [.. (await RealtimeWebRtcIceServers.ResolveAsync(services)).Select(RealtimeIceServerModel.From)];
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
    /// Gets the message shown when the WebRTC transport is not available on the server (the peer factory is not
    /// registered), so the client can fall back to the WebSocket transport.
    /// </summary>
    protected virtual string GetWebRtcNotAvailableMessage()
        => "The realtime WebRTC transport is not available.";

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
    /// Gets the message returned when a caller attempts a realtime conversation on a non-realtime profile.
    /// </summary>
    protected virtual string GetRealtimeNotEnabledMessage()
    {
        return "This profile does not support realtime (speech-to-speech) conversations.";
    }

    /// <summary>
    /// Gets the message returned when no realtime deployment can be resolved for the profile.
    /// </summary>
    protected virtual string GetNoRealtimeDeploymentMessage()
    {
        return "No realtime deployment is available. Configure an AI deployment whose model declares the 'realtime' capability and assign it to the profile's conversation deployment.";
    }

    /// <summary>
    /// Gets the message returned when the profile names a conversation deployment that cannot run a realtime
    /// session.
    /// </summary>
    /// <param name="deploymentName">The deployment the profile named.</param>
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
    /// Gets the message explaining why a realtime conversation could not start.
    /// </summary>
    /// <param name="conversation">The resolved conversation mode.</param>
    protected string GetRealtimeUnavailableMessage(ConversationModeResolution conversation)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        return conversation.IsMisconfigured
            ? GetConversationDeploymentNotRealtimeMessage(conversation.RequestedDeploymentName)
            : GetNoRealtimeDeploymentMessage();
    }

    /// <summary>
    /// Resolves how a profile carries its conversation, so both realtime transports and the chat surfaces
    /// agree on the answer.
    /// </summary>
    /// <param name="services">The scoped service provider.</param>
    /// <param name="profile">The profile.</param>
    /// <param name="chatModeSettings">The profile's chat mode settings.</param>
    /// <param name="deploymentSettings">The site's default deployment settings.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    protected virtual ValueTask<ConversationModeResolution> ResolveProfileConversationModeAsync(
        IServiceProvider services,
        AIProfile profile,
        ChatModeProfileSettings chatModeSettings,
        DefaultAIDeploymentSettings deploymentSettings,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(chatModeSettings);
        ArgumentNullException.ThrowIfNull(deploymentSettings);

        return services.GetRequiredService<IAIDeploymentManager>().ResolveConversationModeAsync(
            chatModeSettings.ChatMode,
            chatModeSettings.ConversationDeploymentName,
            profile.ChatDeploymentName,
            !string.IsNullOrWhiteSpace(deploymentSettings.DefaultSpeechToTextDeploymentName),
            !string.IsNullOrWhiteSpace(deploymentSettings.DefaultTextToSpeechDeploymentName),
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Streams audio chunks for speech-to-text transcription. Returns partial
    /// and final transcripts to the caller as they are produced.
    /// </summary>
    /// <param name="profileId">The profile id.</param>
    /// <param name="sessionId">The session id.</param>
    /// <param name="audioChunks">The audio chunks.</param>
    /// <param name="audioFormat">The audio format.</param>
    /// <param name="language">The language.</param>
    public virtual async Task SendAudioStream(string profileId, string sessionId, IAsyncEnumerable<string> audioChunks, string audioFormat = null, string language = null)
    {
        if (string.IsNullOrWhiteSpace(profileId))
        {
            await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(profileId)));

            return;
        }

        var cancellationToken = Context.ConnectionAborted;
        try
        {
            await RunInScopeAsync(async services =>
            {
                var profileManager = services.GetRequiredService<IAIProfileManager>();
                var deploymentManager = services.GetRequiredService<IAIDeploymentManager>();
                var clientFactory = services.GetRequiredService<IAIClientFactory>();
                var profile = await profileManager.FindByIdAsync(profileId);
                if (profile is null)
                {
                    await Clients.Caller.ReceiveError(GetProfileNotFoundMessage());

                    return;
                }

                if (!await AuthorizeProfileAsync(services, profile))
                {
                    await Clients.Caller.ReceiveError(GetNotAuthorizedMessage());

                    return;
                }

                if (await IsOverMessageRateLimitAsync(services, profile, sessionId, cancellationToken))
                {
                    return;
                }

                var deploymentSettings = await GetDeploymentSettingsAsync(services);
                if (string.IsNullOrEmpty(deploymentSettings.DefaultSpeechToTextDeploymentName))
                {
                    await Clients.Caller.ReceiveError(GetNoSttDeploymentMessage());

                    return;
                }

                var deployment = await deploymentManager.FindByNameAsync(deploymentSettings.DefaultSpeechToTextDeploymentName);
                if (deployment is null)
                {
                    await Clients.Caller.ReceiveError(GetSttDeploymentNotFoundMessage());

                    return;
                }

#pragma warning disable MEAI001
                var speechSettings = ProfileSpeech.GetSettings(profile);
                using var speechToTextClient = ProfileSpeech.Decorate(await clientFactory.CreateSpeechToTextClientAsync(deployment), speechSettings);
#pragma warning restore MEAI001
                var speechLanguage = !string.IsNullOrWhiteSpace(language)
                    ? language
                    : ProfileSpeech.FirstOrDefault(speechSettings?.RecognitionLanguages) ?? "en-US";
                await StreamTranscriptionAsync(speechToTextClient, sessionId ?? string.Empty, audioChunks, audioFormat, speechLanguage, cancellationToken);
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
    /// <param name="profileId">The profile id.</param>
    /// <param name="sessionId">The session id.</param>
    /// <param name="text">The text.</param>
    /// <param name="voiceName">The voice name.</param>
    public virtual async Task SynthesizeSpeech(string profileId, string sessionId, string text, string voiceName = null)
    {
        if (string.IsNullOrWhiteSpace(profileId))
        {
            await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(profileId)));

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
                var profileManager = services.GetRequiredService<IAIProfileManager>();
                var deploymentManager = services.GetRequiredService<IAIDeploymentManager>();
                var clientFactory = services.GetRequiredService<IAIClientFactory>();
                var profile = await profileManager.FindByIdAsync(profileId);
                if (profile is null)
                {
                    await Clients.Caller.ReceiveError(GetProfileNotFoundMessage());

                    return;
                }

                if (!await AuthorizeProfileAsync(services, profile))
                {
                    await Clients.Caller.ReceiveError(GetNotAuthorizedMessage());

                    return;
                }

                // A profile that never speaks has no reason to synthesize, so the call is refused before it counts
                // against the limit or reaches a provider.
                if (!await IsSpeechSynthesisEnabledAsync(services, profile))
                {
                    await Clients.Caller.ReceiveError(GetTtsNotEnabledMessage());

                    return;
                }

                if (await IsOverMessageRateLimitAsync(services, profile, sessionId, cancellationToken))
                {
                    return;
                }

                profile.TryGetSettings<ChatModeProfileSettings>(out var chatModeSettings);

                var deploymentSettings = await GetDeploymentSettingsAsync(services);
                if (string.IsNullOrEmpty(deploymentSettings.DefaultTextToSpeechDeploymentName))
                {
                    await Clients.Caller.ReceiveError(GetNoTtsDeploymentMessage());

                    return;
                }

                var deployment = await deploymentManager.FindByNameAsync(deploymentSettings.DefaultTextToSpeechDeploymentName);
                if (deployment is null)
                {
                    await Clients.Caller.ReceiveError(GetTtsDeploymentNotFoundMessage());

                    return;
                }

                using var textToSpeechClient = await ProfileSpeech.DecorateAsync(
                    await clientFactory.CreateTextToSpeechClientAsync(deployment),
                    ProfileSpeech.GetSettings(profile),
                    deploymentManager,
                    clientFactory,
                    Logger,
                    cancellationToken);
                var explicitVoice = !string.IsNullOrWhiteSpace(voiceName)
                    ? voiceName
                    : chatModeSettings?.VoiceName;
                var effectiveVoiceName = await services.SelectPersonaVoiceAsync(
                    await services.ResolvePersonaAsync(profile, cancellationToken),
                    explicitVoice,
                    deployment.Name,
                    deploymentSettings.DefaultTextToSpeechVoiceId,
                    cancellationToken);
                await StreamSpeechAsync(textToSpeechClient, sessionId ?? string.Empty, text, effectiveVoiceName, cancellationToken);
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
    /// Top-level handler for <see cref="SendMessage"/>. Validates input, resolves
    /// the profile, and dispatches to the appropriate processor.
    /// </summary>
    /// <param name="writer">The JSON writer.</param>
    /// <param name="services">The service collection.</param>
    /// <param name="profileId">The profile id.</param>
    /// <param name="prompt">The prompt.</param>
    /// <param name="sessionId">The session id.</param>
    /// <param name="sessionProfileId">The session profile id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    protected virtual async Task HandleSendMessageAsync(ChannelWriter<CompletionPartialMessage> writer, IServiceProvider services, string profileId, string prompt, string sessionId, string sessionProfileId, CancellationToken cancellationToken)
    {
        // The turn's span is the parent of everything the message sets off: security checks, retrieval, the
        // orchestrator, completions and tool calls. The ids go on the span and the log scope, never on a metric.
        using var activity = CrestAppsTelemetry.ActivitySource.StartActivity("crestapps.chat.turn");
        activity?.SetTag(AITelemetry.SessionIdAttribute, sessionId);
        activity?.SetTag(AITelemetry.ProfileIdAttribute, profileId);

        using var logScope = Logger.BeginScope(new Dictionary<string, object>
        {
            ["SessionId"] = sessionId,
            ["ProfileId"] = profileId,
        });

        var startTimestamp = Stopwatch.GetTimestamp();
        var outcome = CrestAppsTelemetry.OutcomeOk;
        AIInvocationContext invocationContext = null;

        try
        {
            using var invocationScope = AIInvocationScope.Begin();
            invocationContext = invocationScope.Context;
            RememberVisitor(services);

            if (string.IsNullOrWhiteSpace(profileId))
            {
                await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(profileId)));

                return;
            }

            var profileManager = services.GetRequiredService<IAIProfileManager>();
            var profile = await profileManager.FindByIdAsync(profileId, cancellationToken);
            if (profile is null)
            {
                await Clients.Caller.ReceiveError(GetProfileNotFoundMessage());

                return;
            }

            if (!await AuthorizeProfileAsync(services, profile))
            {
                await Clients.Caller.ReceiveError(GetNotAuthorizedMessage());

                return;
            }

            if (profile.Type == AIProfileType.TemplatePrompt)
            {
                // A template prompt runs inside the chat session of the profile the caller is chatting with, which is
                // the session profile. Authorizing only the template profile would let a caller who may use the
                // template start sessions of, and spend the model budget of, a profile they may not.
                if (string.IsNullOrWhiteSpace(sessionProfileId))
                {
                    await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(sessionProfileId)));

                    return;
                }

                // An unknown session profile and one the caller may not use get the same answer, so a caller probing ids
                // cannot tell which exist.
                var parentProfile = await profileManager.FindByIdAsync(sessionProfileId, cancellationToken);

                if (parentProfile is null || !await AuthorizeProfileAsync(services, parentProfile))
                {
                    await Clients.Caller.ReceiveError(GetNotAuthorizedMessage());

                    return;
                }

                // Sessions are started under a chat profile, as StartSession requires, never under the template itself.
                if (parentProfile.Type != AIProfileType.Chat)
                {
                    await Clients.Caller.ReceiveError(GetOnlyChatProfilesMessage());

                    return;
                }

                var rateLimitResult = await EvaluateMessageRateLimitAsync(services, parentProfile, sessionId, cancellationToken);

                if (rateLimitResult.IsBlocked)
                {
                    outcome = CrestAppsTelemetry.OutcomeBlocked;

                    await Clients.Caller.ReceiveError(GetBlockedPromptMessage(rateLimitResult));

                    return;
                }

                await ProcessGeneratedPromptAsync(writer, services, profile, sessionId, parentProfile, cancellationToken);

                return;
            }

            if (profile.Type == AIProfileType.Utility)
            {
                if (string.IsNullOrWhiteSpace(prompt))
                {
                    await Clients.Caller.ReceiveError(GetRequiredFieldMessage(nameof(prompt)));

                    return;
                }

                // Validate prompt security before processing.
                var utilitySecurityResult = await ValidatePromptSecurityAsync(services, profile, sessionId, prompt, cancellationToken);

                if (utilitySecurityResult.IsBlocked)
                {
                    outcome = CrestAppsTelemetry.OutcomeBlocked;

                    await Clients.Caller.ReceiveError(GetBlockedPromptMessage(utilitySecurityResult));

                    return;
                }

                await ProcessUtilityAsync(writer, services, profile, prompt.Trim(), cancellationToken);

                return;
            }

            // A typed message used to be rejected here, because the profile's chat deployment was also its
            // realtime model and a speech-to-speech model cannot answer text. The chat deployment means only
            // "the text model this profile talks to" now — the conversation deployment carries the voice — so
            // there is nothing left to guard against and a typed turn flows on exactly as it does for a
            // text-only profile.

            // Validate prompt security before processing chat messages.
            if (!string.IsNullOrWhiteSpace(prompt))
            {
                var securityResult = await ValidatePromptSecurityAsync(services, profile, sessionId, prompt, cancellationToken);

                if (securityResult.IsBlocked)
                {
                    outcome = CrestAppsTelemetry.OutcomeBlocked;

                    await Clients.Caller.ReceiveError(GetBlockedPromptMessage(securityResult));

                    return;
                }
            }
            else
            {
                // A blank message skips the prompt security checks, which is where the rate limit is applied, and still
                // runs a turn. Without this a loop of blank messages is never counted.
                var blankMessageLimit = await EvaluateMessageRateLimitAsync(services, profile, sessionId, cancellationToken);

                if (blankMessageLimit.IsBlocked)
                {
                    outcome = CrestAppsTelemetry.OutcomeBlocked;

                    await Clients.Caller.ReceiveError(GetBlockedPromptMessage(blankMessageLimit));

                    return;
                }
            }

            await ProcessChatPromptAsync(writer, services, profile, sessionId, prompt?.Trim(), cancellationToken);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException || (ex is TaskCanceledException && cancellationToken.IsCancellationRequested))
            {
                outcome = CrestAppsTelemetry.OutcomeCancelled;

                Logger.LogDebug("Chat prompt processing was cancelled.");

                return;
            }

            outcome = CrestAppsTelemetry.OutcomeError;
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message).AddException(ex);

            Logger.LogError(ex, "An error occurred while processing the chat prompt.");
            try
            {
                var errorMessage = new CompletionPartialMessage
                {
                    SessionId = sessionId,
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

            if (invocationContext?.Items.GetValueOrDefault(_responseHandlerItemKey) is string responseHandler)
            {
                AITelemetry.ChatMessages.Add(1, outcomeTag, new KeyValuePair<string, object>(AITelemetry.ResponseHandlerTag, responseHandler));
            }
        }
    }

    /// <summary>
    /// Processes a chat prompt: resolves or creates a session, dispatches to the
    /// handler, streams the response, and persists results.
    /// </summary>
    /// <param name="writer">The JSON writer.</param>
    /// <param name="services">The service collection.</param>
    /// <param name="profile">The profile.</param>
    /// <param name="sessionId">The session id.</param>
    /// <param name="prompt">The prompt.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    protected virtual async Task ProcessChatPromptAsync(ChannelWriter<CompletionPartialMessage> writer, IServiceProvider services, AIProfile profile, string sessionId, string prompt, CancellationToken cancellationToken)
    {
        var promptStore = services.GetRequiredService<IAIChatSessionPromptStore>();
        AIChatSession chatSession;
        bool isNew;

        // A message sent right after a Stop must find what the stopped answer had, so that turn saves first.
        // An answer whose page is gone goes on, and is waited for as well: it is part of what this message follows.
        await ChatTurnRun.WaitForEarlierAsync(sessionId, _turnRun, _timeProvider, cancellationToken);

        try
        {
            (chatSession, isNew) = await GetOrCreateSessionAsync(services, sessionId, profile, prompt);
        }
        catch (ChatSessionStartRateLimitedException ex)
        {
            await Clients.Caller.ReceiveSessionStartRejected(ex.Message);

            return;
        }
        catch (InvalidOperationException ex)
        {
            await Clients.Caller.ReceiveError(ex.Message);

            return;
        }

        if (Logger.IsEnabled(LogLevel.Debug))
        {
            ChatLog.SessionResolved(Logger, chatSession.SessionId, isNew, Context.ConnectionId, services.GetHashCode());
        }

        // The first message of a new chat arrives before its session exists, so the turn's span gets the id here.
        Activity.Current?.SetTag(AITelemetry.SessionIdAttribute, chatSession.SessionId);
        _turnRun?.SetConversation(chatSession.SessionId);

        if (writer is AGUIChatTurn turn)
        {
            // The AG-UI run starts once its thread (the session) exists, so a new chat learns its session id.
            turn.Events.ThreadId = chatSession.SessionId;
            await turn.Events.StartAsync(CancellationToken.None);
        }

        // A connection that dropped while the turn waited for an earlier one cannot join anymore.
        if (_turnRun?.HasLostPage != true)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, GetSessionGroupName(chatSession.SessionId), cancellationToken);
        }

        var utcNow = GetUtcNow();
        if (IsEndedStatus(chatSession.Status))
        {
            chatSession.Status = ChatSessionStatus.Active;
            chatSession.ClosedAtUtc = null;
        }

        chatSession.LastActivityUtc = utcNow;

        // A session created without a title (e.g., via document upload) gets one from this message. The title can come
        // from a model, so it is generated once the store has been released below.
        var needsTitle = !isNew && !string.IsNullOrWhiteSpace(prompt) && (string.IsNullOrWhiteSpace(chatSession.Title) || chatSession.Title == DefaultBlankSessionTitle);

        await EnsureInitialPromptAsync(promptStore, profile, chatSession, cancellationToken);

        var userPromptRecord = new AIChatSessionPrompt
        {
            ItemId = GenerateId(),
            SessionId = chatSession.SessionId,
            Role = ChatRole.User,
            Content = prompt,
            CreatedUtc = utcNow,
        };
        await promptStore.CreateAsync(userPromptRecord, cancellationToken);

        var existingPrompts = await promptStore.GetPromptsAsync(chatSession.SessionId);
        if (Logger.IsEnabled(LogLevel.Debug))
        {
            ChatLog.UserPromptStaged(Logger, userPromptRecord.ItemId, chatSession.SessionId, existingPrompts.Count, promptStore.GetHashCode());
        }

        var conversationHistory = ChatConversationHistoryBuilder.Build(
            existingPrompts,
            userPromptRecord);

        // The user's message and the session are saved before any model runs, and the commit releases the store's
        // connection and the transaction the prompt query opened. A turn waits on the model for seconds, or for minutes
        // when the provider throttles, and holding a connection for that time drains the pool for every other request.
        // This also lets the page that takes over an AG-UI run that outlives its page (a page tool opened another page)
        // find a new session while the run goes on. The session managers save a session read before a commit onto the
        // stored one, so the save at the end of the turn updates it instead of adding a second one.
        await SaveChatSessionAsync(services, services.GetRequiredService<IAIChatSessionManager>(), chatSession);

        if (needsTitle)
        {
            chatSession.Title = await GenerateSessionTitleAsync(services, profile, prompt);
        }

        await RunAssistantTurnAsync(writer, services, profile, chatSession, prompt, conversationHistory, utcNow, cancellationToken);
    }

    /// <summary>
    /// Runs the assistant's side of a turn: resolves the response handler, streams the answer, checks and stores it,
    /// and saves the session. A turn of an AG-UI run (<see cref="AGUIChatTurn"/>) also streams the tool calls, the
    /// reasoning and the shared state, and stores the tool calls with the answer.
    /// </summary>
    /// <param name="writer">The channel of the turn.</param>
    /// <param name="services">The service provider.</param>
    /// <param name="profile">The profile.</param>
    /// <param name="chatSession">The chat session.</param>
    /// <param name="prompt">The user's message the turn answers.</param>
    /// <param name="conversationHistory">The conversation history, ending with what the turn answers.</param>
    /// <param name="utcNow">The time of the turn.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the turn is saved.</returns>
    private async Task RunAssistantTurnAsync(
        ChannelWriter<CompletionPartialMessage> writer,
        IServiceProvider services,
        AIProfile profile,
        AIChatSession chatSession,
        string prompt,
        List<ChatMessage> conversationHistory,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        var sessionManager = services.GetRequiredService<IAIChatSessionManager>();
        var promptStore = services.GetRequiredService<IAIChatSessionPromptStore>();
        var handlerResolver = services.GetRequiredService<IChatResponseHandlerResolver>();
        var sessionHandlers = services.GetRequiredService<IEnumerable<IAIChatSessionHandler>>();
        var turn = writer as AGUIChatTurn;

        // Resolve the chat response handler for this session.
        var chatMode = profile.TryGetSettings<ChatModeProfileSettings>(out var chatModeSettings) ? chatModeSettings.ChatMode : ChatMode.TextInput;
        var handler = handlerResolver.Resolve(chatSession.ResponseHandlerName, chatMode);
        var responseHandlerTag = new KeyValuePair<string, object>(AITelemetry.ResponseHandlerTag, handler.Name);

        Activity.Current?.SetTag(AITelemetry.ResponseHandlerTag, handler.Name);

        // The message is counted by the turn, once the turn knows how it ended.
        if (AIInvocationScope.Current is { } invocationContext)
        {
            invocationContext.Items[_responseHandlerItemKey] = handler.Name;
        }

        var sharedState = turn is null
            ? null
            : await turn.InitializeSharedStateAsync(CancellationToken.None);

        var handlerContext = new ChatResponseHandlerContext
        {
            Prompt = prompt,
            ConnectionId = Context?.ConnectionId,
            SessionId = chatSession.SessionId,
            ChatType = GetChatContextType(),
            ConversationHistory = conversationHistory,
            Services = services,
            Profile = profile,
            ChatSession = chatSession,
            ClientContext = turn?.Request.Context ?? [],
            SharedState = sharedState,
            SupportsToolApproval = turn is not null,
            ClientTools = turn?.Request.ClientTools ?? [],
            ContinuesOnNextPage = turn?.ContinuesOnNextPage == true,
        };
        var handlerResult = await handler.HandleAsync(handlerContext, cancellationToken);
        if (handlerResult.IsDeferred)
        {
            if (Groups is not null && Context is not null)
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, GetSessionGroupName(chatSession.SessionId), cancellationToken);
            }

            await SaveChatSessionAsync(services, sessionManager, chatSession);

            return;
        }

        // Building the handler's context reads the store again (profiles, deployments, data sources), which opens a new
        // connection. It is released before the answer streams, so the time the model takes is not spent holding it.
        await CommitChangesAsync(services);

        // Streaming response with reference collection.
        var assistantMessage = await StartAssistantMessageAsync(turn, profile, chatSession, handlerContext.AssistantAppearance, utcNow);

        using var builder = ZString.CreateStringBuilder();
        var contentItemIds = new HashSet<string>();
        var references = new Dictionary<string, AICompletionReference>();
        var writtenReferenceCount = 0;

        // The tool calls of the run that an earlier assistant message was saved with. A message that joins the running turn
        // ends the assistant message so far.
        var savedToolCallCount = 0;
        string blockedContent = null;
        var stopwatch = Stopwatch.StartNew();
        // Collect preemptive RAG references if available.
        CollectStreamingReferences(services, handlerContext, references, contentItemIds);

        // Only an AG-UI run on a connection can be steered: the client has to be told where the message went.
        var steering = turn is not null && _turnRun is not null
            ? new TurnSteering(ApplySteersAsync)
            : null;

        try
        {
            BeginSteering(steering, turn);

            try
            {
                await foreach (var chunk in handlerResult.ResponseStream.WithCancellation(cancellationToken))
                {
                    steering?.Observe(chunk);

                    if (turn is not null)
                    {
                        // An AG-UI run streams every part of the answer: text, reasoning, tool calls and their results.
                        await turn.Events.WriteUpdateAsync(chunk, assistantMessage.ItemId, CancellationToken.None);
                    }

                    if (string.IsNullOrEmpty(chunk.Text))
                    {
                        if (turn is not null && chunk.Contents.Any(content => content is FunctionResultContent))
                        {
                            // A tool may have added references (a search, a generated file).
                            CollectStreamingReferences(services, handlerContext, references, contentItemIds);
                            writtenReferenceCount = await WriteNewReferencesAsync(turn, assistantMessage.ItemId, references, writtenReferenceCount);
                        }

                        continue;
                    }

                    builder.Append(chunk.Text);
                    CollectStreamingReferences(services, handlerContext, references, contentItemIds);

                    if (turn is not null)
                    {
                        writtenReferenceCount = await WriteNewReferencesAsync(turn, assistantMessage.ItemId, references, writtenReferenceCount);

                        continue;
                    }

                    var partialMessage = new CompletionPartialMessage
                    {
                        SessionId = chatSession.SessionId,
                        MessageId = assistantMessage.ItemId,
                        ResponseId = chunk.ResponseId,
                        Content = chunk.Text,
                        References = references,
                        Appearance = handlerContext.AssistantAppearance,
                    };
                    await writer.WriteAsync(partialMessage, cancellationToken);
                }
            }
            finally
            {
                await EndSteeringAsync(steering, turn, cancellationToken);
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            await SaveStoppedAnswerAsync(services, profile, chatSession, assistantMessage, turn, GetToolCalls(), prompt, builder.ToString(), references, contentItemIds, handlerContext);

            throw;
        }

        if (await WasDeletedMeanwhileAsync(services, chatSession))
        {
            return;
        }

        // Final pass for any references added by the last tool call.
        CollectStreamingReferences(services, handlerContext, references, contentItemIds);
        stopwatch.Stop();

        AITelemetry.ChatResponseDuration.Record(stopwatch.Elapsed.TotalSeconds, responseHandlerTag);

        // A tool ended the turn because it opened another page: the client continues the turn there.
        var continuesOnNextPage = turn is not null &&
            AIInvocationScope.Current?.Items.Remove(AICompletionContextKeys.EndTurnAfterToolCalls) == true;

        if (turn is not null)
        {
            await WriteNewReferencesAsync(turn, assistantMessage.ItemId, references, writtenReferenceCount);

            var toolCalls = GetToolCalls();

            if (toolCalls.Count > 0)
            {
                assistantMessage.Put(new ChatTurnToolActivity
                {
                    ToolCalls = toolCalls,
                    ContinuesOnNextPage = continuesOnNextPage,

                    // The runs of agents that paused for an approval, so the resumed run continues them.
                    AgentRuns = turn.Events.AgentRuns.ToList(),
                });
            }

            if (continuesOnNextPage)
            {
                await turn.Events.WriteCustomAsync(AGUIChatTurn.ContinuesOnNextPageEventName, new Dictionary<string, object>
                {
                    ["messageId"] = assistantMessage.ItemId,
                }, CancellationToken.None);
            }
        }

        // A turn that paused for an approval or for the client's result, or that continues on the page a tool opened, is
        // kept even without text, so the run can go on from it.
        var hasPendingCalls = assistantMessage.TryGet<ChatTurnToolActivity>(out var toolActivity) &&
            (toolActivity.HasPendingCalls || toolActivity.ContinuesOnNextPage);

        // The answer has streamed. A Stop click from here on only ends the stream on the client: the turn
        // must still be completed and saved, so the remaining work ignores the caller's token. A cancelled
        // token would otherwise fail even the channel writes below, and lose the whole turn. The check of the
        // answer is the exception: it can wait on a guardrail model, which retries for minutes when the
        // provider throttles, so it stops when the caller leaves, and an answer that was not checked is not saved.
        if (builder.Length > 0)
        {
            var fullResponse = builder.ToString();

            // Validate the complete response through output security filter, then the profile's guardrails.
            // A token that is already cancelled here means the caller left as the answer finished streaming; the answer was
            // generated and billed, so it is still checked and saved. A caller that leaves while the check waits on a throttled
            // guardrail model stops the check, and the answer is then not saved.
            try
            {
                blockedContent ??= await ValidateOutputAsync(services, profile, chatSession.SessionId, prompt, fullResponse, handlerContext, cancellationToken.IsCancellationRequested ? CancellationToken.None : cancellationToken);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                await SaveStoppedAnswerAsync(services, profile, chatSession, assistantMessage, turn, GetToolCalls(), prompt, fullResponse, references, contentItemIds, handlerContext);

                throw;
            }

            if (blockedContent is not null)
            {
                // Do not persist the blocked response; notify the user with a safe message.
                var blockedMessage = new CompletionPartialMessage
                {
                    SessionId = chatSession.SessionId,
                    MessageId = assistantMessage.ItemId,
                    Content = blockedContent,
                };
                await writer.WriteAsync(blockedMessage, CancellationToken.None);
                await SaveChatSessionAsync(services, sessionManager, chatSession);

                return;
            }

            assistantMessage.Content = fullResponse;
            assistantMessage.ContentItemIds = contentItemIds.ToList();
            assistantMessage.References = references;
            await promptStore.CreateAsync(assistantMessage, CancellationToken.None);

            if (Logger.IsEnabled(LogLevel.Debug))
            {
                ChatLog.AssistantPromptStaged(Logger, assistantMessage.ItemId, chatSession.SessionId);
            }
        }
        else if (hasPendingCalls)
        {
            assistantMessage.ContentItemIds = contentItemIds.ToList();
            assistantMessage.References = references;
            await promptStore.CreateAsync(assistantMessage, CancellationToken.None);
        }
        else
        {
            // The completion produced no content. This commonly happens when the resolved deployment cannot
            // handle the request (for example a speech-to-speech-only model used for a text turn), where the
            // provider client logs the failure and returns an empty result. Surface a message so the user is
            // not left with a silent, empty reply.
            Logger.LogWarning("The chat completion for session {SessionId} produced no content.", chatSession.SessionId);

            var emptyMessage = new CompletionPartialMessage
            {
                SessionId = chatSession.SessionId,
                MessageId = assistantMessage.ItemId,
                Content = GetEmptyResponseMessage(),
                IsError = true,
            };
            await writer.WriteAsync(emptyMessage, CancellationToken.None);
        }

        var prompts = await promptStore.GetPromptsAsync(chatSession.SessionId);
        var context = new ChatMessageCompletedContext
        {
            Profile = profile,
            ChatSession = chatSession,
            Prompts = prompts,
            ResponseLatencyMs = stopwatch.Elapsed.TotalMilliseconds,
        };

        if (Logger.IsEnabled(LogLevel.Debug))
        {
            ChatLog.PromptsStagedBeforeCommit(Logger, chatSession.SessionId, prompts.Count);
        }

        _turnRun?.CompleteAnswer();

        // The answer is saved before the session handlers run. They can call a model (data extraction, post-session
        // tasks), and the prompt query above flushed the answer in a transaction that must not stay open while they wait.
        await SaveChatSessionAsync(services, sessionManager, chatSession);

        await sessionHandlers.InvokeAsync(
            async (handler, completedContext) =>
            {
                await handler.MessageCompletedAsync(completedContext);

                // What one handler wrote (the analytics) must not stay open either while the next one waits for a model.
                await CommitChangesAsync(services);
            },
            context,
            Logger);
        await OnMessageCompletedAsync(services, context);

        // What the handlers changed on the session is saved onto the stored session, which the commit above detached.
        await SaveChatSessionAsync(services, sessionManager, chatSession);

        List<ChatTurnToolCall> GetToolCalls()
        {
            return turn is null
                ? []
                : turn.Events.ToolCalls.Skip(savedToolCallCount).ToList();
        }

        // Runs right before a round of the tool-calling loop, while the loop above waits for it. What the model reads next
        // is saved first: the answer so far, checked like any answer, and then the messages that join the turn.
        async Task<bool> ApplySteersAsync(IReadOnlyList<SteerMessage> steers)
        {
            // The user stopped the turn. The messages go back to them.
            cancellationToken.ThrowIfCancellationRequested();

            if (await WasDeletedMeanwhileAsync(services, chatSession))
            {
                return false;
            }

            CollectStreamingReferences(services, handlerContext, references, contentItemIds);
            await WriteNewReferencesAsync(turn, assistantMessage.ItemId, references, writtenReferenceCount);

            var text = builder.ToString();

            if (text.Length > 0)
            {
                blockedContent = await ValidateOutputAsync(services, profile, chatSession.SessionId, prompt, text, handlerContext, cancellationToken);

                if (blockedContent is not null)
                {
                    // The turn ends here, as it does for a blocked answer.
                    return false;
                }
            }

            var toolCalls = GetToolCalls();

            if (text.Length > 0 || toolCalls.Count > 0)
            {
                if (toolCalls.Count > 0)
                {
                    assistantMessage.Put(new ChatTurnToolActivity
                    {
                        ToolCalls = toolCalls,
                    });
                }

                assistantMessage.Content = text;
                assistantMessage.ContentItemIds = contentItemIds.ToList();
                assistantMessage.References = new Dictionary<string, AICompletionReference>(references);
                await promptStore.CreateAsync(assistantMessage, CancellationToken.None);
            }

            var messageTime = assistantMessage.CreatedUtc;
            var appliedSteers = new List<AppliedSteerMessage>(steers.Count);

            foreach (var steer in steers)
            {
                messageTime = SteeredTurn.GetNextMessageTime(GetUtcNow(), messageTime);

                var userMessage = new AIChatSessionPrompt
                {
                    ItemId = GenerateId(),
                    SessionId = chatSession.SessionId,
                    Role = ChatRole.User,
                    Content = steer.Text,
                    CreatedUtc = messageTime,
                };

                userMessage.Put(new SteerMetadata
                {
                    SteerId = steer.Id,
                });

                await promptStore.CreateAsync(userMessage, CancellationToken.None);

                appliedSteers.Add(new AppliedSteerMessage
                {
                    SteerId = steer.Id,
                    MessageId = userMessage.ItemId,
                    Content = steer.Text,
                });
            }

            // The commit also releases the store while the model works on the next round.
            chatSession.LastActivityUtc = messageTime;
            await SaveChatSessionAsync(services, sessionManager, chatSession);
            await turn.WriteSteerAppliedAsync(appliedSteers, CancellationToken.None);

            // The rest of the answer is a message of its own, after the ones that joined.
            assistantMessage = await StartAssistantMessageAsync(turn, profile, chatSession, handlerContext.AssistantAppearance, SteeredTurn.GetNextMessageTime(GetUtcNow(), messageTime));
            savedToolCallCount = turn.Events.ToolCalls.Count;
            writtenReferenceCount = 0;
            builder.Clear();
            prompt = steers[^1].Text;

            return true;
        }
    }

    /// <summary>
    /// Creates the message an answer streams as, and tells the client of an AG-UI run about it.
    /// </summary>
    /// <param name="turn">The AG-UI run, or <see langword="null"/>.</param>
    /// <param name="profile">The profile.</param>
    /// <param name="chatSession">The chat session.</param>
    /// <param name="appearance">How the assistant is shown, or <see langword="null"/>.</param>
    /// <param name="createdUtc">The time of the message.</param>
    /// <returns>The message. It is saved once the answer has streamed.</returns>
    private async Task<AIChatSessionPrompt> StartAssistantMessageAsync(
        AGUIChatTurn turn,
        AIProfile profile,
        AIChatSession chatSession,
        AssistantMessageAppearance appearance,
        DateTime createdUtc)
    {
        var assistantMessage = new AIChatSessionPrompt
        {
            ItemId = GenerateId(),
            SessionId = chatSession.SessionId,
            Role = ChatRole.Assistant,
            Title = profile.PromptSubject,
            CreatedUtc = createdUtc,
        };

        if (appearance is not null)
        {
            assistantMessage.Put(appearance);
        }

        if (turn is not null)
        {
            await turn.WriteAssistantMessageAsync(assistantMessage.ItemId, assistantMessage.Title, appearance, CancellationToken.None);
        }

        return assistantMessage;
    }

    /// <summary>
    /// Lets the user steer the answer that is about to stream.
    /// </summary>
    /// <param name="steering">The steering of the turn, or <see langword="null"/> when it cannot be steered.</param>
    /// <param name="turn">The AG-UI run.</param>
    private void BeginSteering(TurnSteering steering, AGUIChatTurn turn)
    {
        if (steering is null || AIInvocationScope.Current is not { } invocationContext)
        {
            return;
        }

        if (turn.Request.IsResume)
        {
            // The run starts with the calls a person approved.
            steering.BeginToolWork();
        }

        invocationContext.Items[AICompletionContextKeys.TurnSteering] = steering;
        _turnRun.SetSteering(steering);
    }

    /// <summary>
    /// Ends the steering of an answer that has streamed, and tells the client which of its messages the turn never used.
    /// </summary>
    /// <param name="steering">The steering of the turn, or <see langword="null"/> when it cannot be steered.</param>
    /// <param name="turn">The AG-UI run.</param>
    /// <param name="cancellationToken">The cancellation token of the turn.</param>
    /// <returns>A task that completes when the client is told.</returns>
    private static async Task EndSteeringAsync(TurnSteering steering, AGUIChatTurn turn, CancellationToken cancellationToken)
    {
        if (steering is null)
        {
            return;
        }

        AIInvocationScope.Current?.Items.Remove(AICompletionContextKeys.TurnSteering);

        var unused = steering.Close();

        // The client of a stopped turn no longer reads its events. It takes its messages back itself.
        if (unused.Count > 0 && !cancellationToken.IsCancellationRequested)
        {
            await turn.WriteSteerNotAppliedAsync(unused.Select(steer => steer.Id).ToList(), CancellationToken.None);
        }
    }

    /// <summary>
    /// Checks whether the session was deleted while its answer went on without a page. Saving the answer would bring the
    /// session back.
    /// </summary>
    /// <param name="services">The service provider.</param>
    /// <param name="chatSession">The chat session.</param>
    /// <returns><see langword="true"/> when the session is gone; otherwise, <see langword="false"/>.</returns>
    private async Task<bool> WasDeletedMeanwhileAsync(IServiceProvider services, AIChatSession chatSession)
    {
        return _turnRun?.HasLostPage == true &&
            await services.GetRequiredService<IAIChatSessionManager>().FindByIdAsync(chatSession.SessionId, CancellationToken.None) is null;
    }

    /// <summary>
    /// Saves what an answer had when it was stopped, marked as stopped, so the next turn knows what was already done: when
    /// the user stopped it, or when its page was gone for too long. Does nothing for a turn that ends with its connection
    /// and lost it. Text that the output checks block, or that could not be checked, is not saved.
    /// </summary>
    /// <param name="services">The service provider.</param>
    /// <param name="profile">The profile.</param>
    /// <param name="chatSession">The chat session.</param>
    /// <param name="assistantMessage">The message the answer was streamed as.</param>
    /// <param name="turn">The AG-UI run, or <see langword="null"/>.</param>
    /// <param name="toolCalls">The tool calls the message made.</param>
    /// <param name="prompt">The user's message the turn answers.</param>
    /// <param name="text">The text that streamed.</param>
    /// <param name="references">The references collected so far.</param>
    /// <param name="contentItemIds">The content items the references are to.</param>
    /// <param name="handlerContext">The context the answer was made with.</param>
    /// <returns>A task that completes when the answer is saved.</returns>
    private async Task SaveStoppedAnswerAsync(
        IServiceProvider services,
        AIProfile profile,
        AIChatSession chatSession,
        AIChatSessionPrompt assistantMessage,
        AGUIChatTurn turn,
        IReadOnlyList<ChatTurnToolCall> toolCalls,
        string prompt,
        string text,
        Dictionary<string, AICompletionReference> references,
        HashSet<string> contentItemIds,
        ChatResponseHandlerContext handlerContext)
    {
        if (_turnRun?.WasStopped != true)
        {
            return;
        }

        try
        {
            var toolActivity = StoppedAnswer.CreateToolActivity(toolCalls);

            if (!StoppedAnswer.IsWorthSaving(text, toolActivity) || await WasDeletedMeanwhileAsync(services, chatSession))
            {
                return;
            }

            if (!string.IsNullOrEmpty(text))
            {
                using var checkTimeout = new CancellationTokenSource(StoppedAnswer.CheckTimeout);

                if (await ValidateOutputAsync(services, profile, chatSession.SessionId, prompt, text, handlerContext, checkTimeout.Token) is not null)
                {
                    return;
                }
            }

            if (toolActivity is not null)
            {
                assistantMessage.Put(toolActivity);
            }

            assistantMessage.Content = text;
            assistantMessage.IsStopped = true;
            assistantMessage.ContentItemIds = contentItemIds.ToList();
            assistantMessage.References = references;

            await services.GetRequiredService<IAIChatSessionPromptStore>().CreateAsync(assistantMessage, CancellationToken.None);
            await SaveChatSessionAsync(services, services.GetRequiredService<IAIChatSessionManager>(), chatSession);

            if (turn is not null)
            {
                turn.IsStoppedAnswerSaved = true;
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "The stopped answer of session {SessionId} could not be saved.", chatSession.SessionId);
        }
    }

    /// <summary>
    /// Writes the references of an AG-UI turn's answer when new ones were collected since the last write.
    /// </summary>
    /// <param name="turn">The run.</param>
    /// <param name="messageId">The id of the assistant message.</param>
    /// <param name="references">The references collected so far.</param>
    /// <param name="writtenCount">How many references were written before.</param>
    /// <returns>How many references are written now.</returns>
    private static async Task<int> WriteNewReferencesAsync(AGUIChatTurn turn, string messageId, Dictionary<string, AICompletionReference> references, int writtenCount)
    {
        if (references.Count == writtenCount)
        {
            return writtenCount;
        }

        await turn.WriteReferencesAsync(messageId, references, CancellationToken.None);

        return references.Count;
    }

    /// <summary>
    /// Continues, on the page a page tool opened, the turn that ended when it opened it: the model reads that the page
    /// has loaded and carries on with the user's last request, with the new page's tools.
    /// </summary>
    /// <param name="turn">The run.</param>
    /// <param name="services">The service provider.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the run is handled.</returns>
    protected virtual async Task ContinueAGUIRunAsync(AGUIChatTurn turn, IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(turn);
        ArgumentNullException.ThrowIfNull(services);

        using var invocationScope = AIInvocationScope.Begin();
        var loaded = await LoadAGUIRunSessionAsync(turn, services, cancellationToken);

        if (loaded is null)
        {
            return;
        }

        var (chatSession, profile, prompts) = loaded.Value;
        var lastPrompt = prompts.LastOrDefault(prompt => !prompt.IsGeneratedPrompt);

        if (lastPrompt is null ||
            lastPrompt.Role != ChatRole.Assistant ||
            !lastPrompt.TryGet<ChatTurnToolActivity>(out var activity) ||
            !activity.ContinuesOnNextPage)
        {
            await Clients.Caller.ReceiveError(GetNothingToContinueMessage());

            return;
        }

        // Continuing runs the model again, so it counts as a message. It is checked before the turn is consumed below, so a
        // caller who is told to wait can continue once the limit has passed.
        if (await IsOverMessageRateLimitAsync(services, profile, chatSession.SessionId, cancellationToken))
        {
            return;
        }

        // Continued once: another tab or a reload of the page does not continue it again.
        activity.ContinuesOnNextPage = false;
        lastPrompt.Put(activity);
        await services.GetRequiredService<IAIChatSessionPromptStore>().UpdateAsync(lastPrompt, CancellationToken.None);

        await StartAGUIRunInSessionAsync(turn, chatSession, cancellationToken);

        var prompt = GetContinueOnNextPagePrompt(turn.Request.ContinuePage);
        var conversationHistory = ChatConversationHistoryBuilder.Build(prompts, lastPrompt);

        conversationHistory.Add(new ChatMessage(ChatRole.User, prompt));
        chatSession.LastActivityUtc = GetUtcNow();

        // The consumed turn and the session are saved, and the store released, before the model runs.
        await SaveChatSessionAsync(services, services.GetRequiredService<IAIChatSessionManager>(), chatSession);

        await RunAssistantTurnAsync(turn, services, profile, chatSession, prompt, conversationHistory, GetUtcNow(), cancellationToken);
    }

    /// <summary>
    /// Loads and authorizes the session an AG-UI run that goes on from an earlier turn (a resume or a continuation) works
    /// in, with its profile and prompts. Reports the problem to the caller and returns <see langword="null"/> when it
    /// cannot.
    /// </summary>
    /// <param name="turn">The run.</param>
    /// <param name="services">The service provider.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The session, its profile and its prompts, or <see langword="null"/>.</returns>
    private async Task<(AIChatSession ChatSession, AIProfile Profile, IReadOnlyList<AIChatSessionPrompt> Prompts)?> LoadAGUIRunSessionAsync(
        AGUIChatTurn turn,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(turn.Request.ThreadId))
        {
            await Clients.Caller.ReceiveError(GetRequiredFieldMessage("threadId"));

            return null;
        }

        RememberVisitor(services);
        await ChatTurnRun.WaitForEarlierAsync(turn.Request.ThreadId, _turnRun, _timeProvider, cancellationToken);

        var sessionManager = services.GetRequiredService<IAIChatSessionManager>();
        var profileManager = services.GetRequiredService<IAIProfileManager>();
        var promptStore = services.GetRequiredService<IAIChatSessionPromptStore>();
        var chatSession = await sessionManager.FindAsync(turn.Request.ThreadId, cancellationToken);

        if (chatSession is null)
        {
            await Clients.Caller.ReceiveError(GetSessionNotFoundMessage());

            return null;
        }

        if (!await AuthorizeSessionAsync(services, chatSession))
        {
            await Clients.Caller.ReceiveError(GetNotAuthorizedMessage());

            return null;
        }

        var profile = await profileManager.FindByIdAsync(chatSession.ProfileId, cancellationToken);

        if (profile is null)
        {
            await Clients.Caller.ReceiveError(GetProfileNotFoundMessage());

            return null;
        }

        if (!await AuthorizeProfileAsync(services, profile))
        {
            await Clients.Caller.ReceiveError(GetNotAuthorizedMessage());

            return null;
        }

        return (chatSession, profile, await promptStore.GetPromptsAsync(chatSession.SessionId));
    }

    /// <summary>
    /// Starts an AG-UI run in an existing session, and joins the caller to the session's group.
    /// </summary>
    /// <param name="turn">The run.</param>
    /// <param name="chatSession">The session.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the run started.</returns>
    private async Task StartAGUIRunInSessionAsync(AGUIChatTurn turn, AIChatSession chatSession, CancellationToken cancellationToken)
    {
        turn.Events.ThreadId = chatSession.SessionId;
        await turn.Events.StartAsync(CancellationToken.None);

        if (Context is not null && Groups is not null && _turnRun?.HasLostPage != true)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, GetSessionGroupName(chatSession.SessionId), cancellationToken);
        }
    }

    /// <summary>
    /// Resumes an AG-UI run that paused for tool approvals or for the client's tool results: applies the client's
    /// answers to the paused assistant message, adds them to the history, and runs the assistant's side of the turn
    /// again from there.
    /// </summary>
    /// <param name="turn">The run.</param>
    /// <param name="services">The service provider.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the run is handled.</returns>
    protected virtual async Task ResumeAGUIRunAsync(AGUIChatTurn turn, IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(turn);
        ArgumentNullException.ThrowIfNull(services);

        using var invocationScope = AIInvocationScope.Begin();
        var request = turn.Request;

        // One resume of a chat at a time: two that overlap (two tabs, a client that retries after a dropped
        // connection) would both find the calls waiting and both run the approved ones. The session is claimed
        // before its messages are read, so a resume that waited never reads them before the other one saved.
        using var claim = ChatTurnResume.TryClaim(request.ThreadId);

        if (claim is null)
        {
            await Clients.Caller.ReceiveError(GetResumeInProgressMessage());

            return;
        }

        var loaded = await LoadAGUIRunSessionAsync(turn, services, cancellationToken);

        if (loaded is null)
        {
            return;
        }

        var (chatSession, profile, prompts) = loaded.Value;
        var promptStore = services.GetRequiredService<IAIChatSessionPromptStore>();
        var pausedPrompt = prompts
            .LastOrDefault(prompt => prompt.Role == ChatRole.Assistant &&
                prompt.TryGet<ChatTurnToolActivity>(out var activity) &&
                activity.HasPendingCalls);

        if (pausedPrompt is null || !pausedPrompt.TryGet<ChatTurnToolActivity>(out var pausedActivity))
        {
            await Clients.Caller.ReceiveError(GetNothingToResumeMessage());

            return;
        }

        // Resuming runs the model again with what the client answered, so it counts as a message.
        if (await IsOverMessageRateLimitAsync(services, profile, chatSession.SessionId, cancellationToken))
        {
            return;
        }

        await StartAGUIRunInSessionAsync(turn, chatSession, cancellationToken);

        var conversationHistory = ChatConversationHistoryBuilder.Build(prompts, pausedPrompt);

        // Kept so the paused message can be put back when the resume fails before anything approved ran.
        var waitingActivity = ChatTurnResume.Copy(pausedActivity);

        // The answers go to the assistant's own calls and, for an agent that paused, back to the agent: its call is
        // made again and it continues from its paused run.
        var approvalDenials = new List<AIToolApprovalDenial>();

        ChatTurnResume.Apply(pausedActivity, request, conversationHistory, turn.Events.RejectedCallIds, invocationScope.Context, approvalDenials);

        // What the person rejected, or did not answer, is audited: the caller that resumed the turn answered.
        await AIToolAuditor.RecordApprovalDenialsAsync(
            services,
            AIToolCaller.From(services.GetService<IUserAccessor>()),
            approvalDenials,
            Logger,
            CancellationToken.None);

        pausedPrompt.Put(pausedActivity);
        await promptStore.UpdateAsync(pausedPrompt, CancellationToken.None);

        await turn.Events.WriteCustomAsync("crestapps.tool_calls_resolved", new Dictionary<string, object>
        {
            ["messageId"] = pausedPrompt.ItemId,
            ["toolCalls"] = pausedActivity.ToolCalls,
        }, CancellationToken.None);

        var lastUserPrompt = prompts.LastOrDefault(prompt => prompt.Role == ChatRole.User)?.Content;

        chatSession.LastActivityUtc = GetUtcNow();

        // The answers and the session are saved, and the store released, before the model runs.
        await SaveChatSessionAsync(services, services.GetRequiredService<IAIChatSessionManager>(), chatSession);

        try
        {
            await RunAssistantTurnAsync(turn, services, profile, chatSession, lastUserPrompt, conversationHistory, GetUtcNow(), cancellationToken);
        }
        catch (Exception) when (!turn.IsStoppedAnswerSaved && !ChatTurnResume.HaveApprovedCallsStarted(pausedActivity, turn.Events.ToolCalls, invocationScope.Context))
        {
            // The resume failed (the model was unavailable, the run was stopped) before anything the person approved
            // ran, so the message waits for the answers again, with any paused agent run, and the person can retry.
            // Once an approved call has started, the answers stand: answering again could run it twice. They stand as
            // well when the user stopped the run and what it had was saved: a stopped turn does not wait. The message
            // was saved before the model ran, so it is read again: updating the copy read before that commit would
            // add a second message instead of updating it.
            var storedPausedPrompt = await promptStore.FindByIdAsync(pausedPrompt.ItemId, CancellationToken.None);

            if (storedPausedPrompt is not null)
            {
                storedPausedPrompt.Put(waitingActivity);
                await promptStore.UpdateAsync(storedPausedPrompt, CancellationToken.None);
                await CommitChangesAsync(services);
            }

            try
            {
                await turn.Events.WriteCustomAsync("crestapps.tool_calls_resolved", new Dictionary<string, object>
                {
                    ["messageId"] = pausedPrompt.ItemId,
                    ["toolCalls"] = waitingActivity.ToolCalls,
                }, CancellationToken.None);
            }
            catch (Exception writeException) when (writeException is not OperationCanceledException)
            {
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug(writeException, "The calls that wait again could not be sent to the client of the AG-UI run {RunId}.", turn.Events.RunId);
                }
            }

            throw;
        }
    }

    /// <summary>
    /// Processes a generated prompt for a profile that uses a prompt template.
    /// </summary>
    /// <param name="writer">The JSON writer.</param>
    /// <param name="services">The service collection.</param>
    /// <param name="profile">The profile.</param>
    /// <param name="sessionId">The session id.</param>
    /// <param name="parentProfile">The parent profile.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    protected virtual async Task ProcessGeneratedPromptAsync(ChannelWriter<CompletionPartialMessage> writer, IServiceProvider services, AIProfile profile, string sessionId, AIProfile parentProfile, CancellationToken cancellationToken)
    {
        var sessionManager = services.GetRequiredService<IAIChatSessionManager>();
        var promptStore = services.GetRequiredService<IAIChatSessionPromptStore>();
        var aiTemplateEngine = services.GetRequiredService<ITemplateEngine>();
        var completionContextBuilder = services.GetRequiredService<IAICompletionContextBuilder>();
        var completionService = services.GetRequiredService<IAICompletionService>();
        AIChatSession chatSession;

        try
        {
            (chatSession, _) = await GetOrCreateSessionAsync(services, sessionId, parentProfile, userPrompt: profile.Name);
        }
        catch (ChatSessionStartRateLimitedException ex)
        {
            await Clients.Caller.ReceiveSessionStartRejected(ex.Message);

            return;
        }
        catch (InvalidOperationException ex)
        {
            await Clients.Caller.ReceiveError(ex.Message);

            return;
        }

        if (writer is AGUIChatTurn turn)
        {
            // An AG-UI run starts once its thread (the session) exists, so a new chat learns its session id.
            turn.Events.ThreadId = chatSession.SessionId;
            await turn.Events.StartAsync(CancellationToken.None);
        }

        var generatedPrompt = await aiTemplateEngine.RenderAsync(profile.PromptTemplate, new Dictionary<string, object>() { ["Profile"] = profile, ["Session"] = chatSession, }, cancellationToken);
        var assistantMessage = new AIChatSessionPrompt
        {
            ItemId = GenerateId(),
            SessionId = chatSession.SessionId,
            Role = ChatRole.Assistant,
            IsGeneratedPrompt = true,
            Title = profile.PromptSubject,
            CreatedUtc = GetUtcNow(),
        };

        var completionContext = await completionContextBuilder.BuildAsync(profile, cancellationToken: cancellationToken);
        var deploymentManager = services.GetRequiredService<IAIDeploymentManager>();
        var chatDeployment = await deploymentManager.ResolveSlotAsync(AIDeploymentSlotNames.Chat, deploymentName: completionContext.ChatDeploymentName, cancellationToken: cancellationToken)
            ?? throw new AIDeploymentNotFoundException("Unable to resolve a chat deployment for the profile.");

        using var builder = ZString.CreateStringBuilder();
        var contentItemIds = new HashSet<string>();
        var references = new Dictionary<string, AICompletionReference>();

        // The session is saved, and the store released, before the model runs.
        await SaveChatSessionAsync(services, sessionManager, chatSession);

        await foreach (var chunk in completionService.CompleteStreamingAsync(chatDeployment, [new ChatMessage(ChatRole.User, generatedPrompt)], completionContext, cancellationToken))
        {
            if (string.IsNullOrEmpty(chunk.Text))
            {
                continue;
            }

            builder.Append(chunk.Text);

            if (writer is AGUIChatTurn aguiTurn)
            {
                // An AG-UI turn takes each chunk as the next piece of the message. Written as a partial message it would
                // be read as a replacement for the whole message after the first chunk, and the page would show only the
                // last chunk.
                await aguiTurn.Events.WriteTextAsync(assistantMessage.ItemId, chunk.Text, cancellationToken);

                continue;
            }

            var partialMessage = new CompletionPartialMessage
            {
                // The session the answer is saved in, which is not the one the caller sent when this made a new one.
                SessionId = chatSession.SessionId,
                MessageId = assistantMessage.ItemId,
                Content = chunk.Text,
                References = references,
            };
            await writer.WriteAsync(partialMessage, cancellationToken);
        }

        assistantMessage.Content = builder.ToString();
        assistantMessage.ContentItemIds = contentItemIds.ToList();
        assistantMessage.References = references;

        // The answer has streamed, so a Stop click from here on must not lose it.
        await promptStore.CreateAsync(assistantMessage, CancellationToken.None);
        await SaveChatSessionAsync(services, sessionManager, chatSession);
    }

    /// <summary>
    /// Processes a utility (one-shot) profile - no session or history needed.
    /// </summary>
    /// <param name="writer">The JSON writer.</param>
    /// <param name="services">The service collection.</param>
    /// <param name="profile">The profile.</param>
    /// <param name="prompt">The prompt.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    protected virtual async Task ProcessUtilityAsync(ChannelWriter<CompletionPartialMessage> writer, IServiceProvider services, AIProfile profile, string prompt, CancellationToken cancellationToken)
    {
        var completionContextBuilder = services.GetRequiredService<IAICompletionContextBuilder>();
        var completionService = services.GetRequiredService<IAICompletionService>();
        var deploymentManager = services.GetRequiredService<IAIDeploymentManager>();
        var messageId = GenerateId();
        var completionContext = await completionContextBuilder.BuildAsync(profile, cancellationToken: cancellationToken);
        var chatDeployment = await deploymentManager.ResolveSlotAsync(AIDeploymentSlotNames.Chat, deploymentName: completionContext.ChatDeploymentName, cancellationToken: cancellationToken)
            ?? throw new AIDeploymentNotFoundException("Unable to resolve a chat deployment for the profile.");
        var references = new Dictionary<string, AICompletionReference>();

        // Nothing is saved for a utility profile, but the reads above opened a connection, which is released before the
        // model runs.
        await CommitChangesAsync(services);

        await foreach (var chunk in completionService.CompleteStreamingAsync(chatDeployment, [new ChatMessage(ChatRole.User, prompt)], completionContext, cancellationToken))
        {
            if (string.IsNullOrEmpty(chunk.Text))
            {
                continue;
            }

            if (writer is AGUIChatTurn aguiTurn)
            {
                // An AG-UI turn takes each chunk as the next piece of the message. Written as a partial message it would
                // be read as a replacement for the whole message after the first chunk, and the page would show only the
                // last chunk of the reply.
                await aguiTurn.Events.WriteTextAsync(messageId, chunk.Text, cancellationToken);

                continue;
            }

            var partialMessage = new CompletionPartialMessage
            {
                MessageId = messageId,
                Content = chunk.Text,
                References = references,
            };
            await writer.WriteAsync(partialMessage, cancellationToken);
        }
    }

    /// <summary>
    /// Finds an existing session by ID or creates a new one for the given profile.
    /// </summary>
    protected virtual async Task<(AIChatSession ChatSession, bool IsNewSession)> GetOrCreateSessionAsync(IServiceProvider services, string sessionId, AIProfile profile, string userPrompt)
    {
        var sessionManager = services.GetRequiredService<IAIChatSessionManager>();
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            var existingChatSession = await sessionManager.FindAsync(sessionId);

            // Someone else's session id starts a new session of the caller's own rather than writing into theirs.
            if (existingChatSession != null &&
                existingChatSession.ProfileId == profile.ItemId &&
                await AuthorizeSessionAsync(services, existingChatSession))
            {
                return (existingChatSession, false);
            }
        }

        var sessionStartLimitResult = await EvaluateSessionStartRateLimitAsync(services, profile, Context.ConnectionAborted);

        if (sessionStartLimitResult.IsThrottled)
        {
            throw new ChatSessionStartRateLimitedException(GetSessionStartRateLimitMessage(sessionStartLimitResult));
        }

        var chatSession = await sessionManager.NewAsync(profile, new NewAIChatSessionContext());

        // The store asks the request who starts the session, and that can be over when the page went away early.
        if (string.IsNullOrEmpty(chatSession.UserId) && string.IsNullOrEmpty(chatSession.ClientId))
        {
            chatSession.UserId = GetSignedInUserId();
            chatSession.ClientId = chatSession.UserId is null ? _visitorId : null;
        }

        // The title can come from a model, so the store is released first.
        await CommitChangesAsync(services);

        chatSession.Title = await GenerateSessionTitleAsync(services, profile, userPrompt);
        if (string.IsNullOrEmpty(chatSession.Title))
        {
            chatSession.Title = ChatText.Truncate(userPrompt, 255);
        }

        return (chatSession, true);
    }

    /// <summary>
    /// Persists the profile initial prompt for a session only when the first real user prompt arrives.
    /// </summary>
    /// <param name="promptStore">The prompt store.</param>
    /// <param name="profile">The active profile.</param>
    /// <param name="chatSession">The chat session.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    protected virtual async Task EnsureInitialPromptAsync(
        IAIChatSessionPromptStore promptStore,
        AIProfile profile,
        AIChatSession chatSession,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(promptStore);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(chatSession);

        if (profile.Type != AIProfileType.Chat ||
            !profile.TryGet<AIProfileMetadata>(out var profileMetadata) ||
            string.IsNullOrWhiteSpace(profileMetadata.InitialPrompt))
        {
            return;
        }

        if (await promptStore.CountAsync(chatSession.SessionId) > 0)
        {
            return;
        }

        await promptStore.CreateAsync(new AIChatSessionPrompt
        {
            ItemId = GenerateId(),
            SessionId = chatSession.SessionId,
            Role = ChatRole.Assistant,
            Title = profile.PromptSubject,
            Content = profileMetadata.InitialPrompt,
            CreatedUtc = chatSession.CreatedUtc,
        }, cancellationToken);
    }

    /// <summary>
    /// Builds a session-start rate-limit message shown to the caller.
    /// </summary>
    /// <param name="result">The rate-limit result.</param>
    /// <remarks>
    /// The message is intentionally generic: it never discloses the configured limit, the current
    /// count, or the exact retry delay, since exposing those values helps an abuser tune around the
    /// throttle. It still tells a legitimate visitor what happened and that waiting will resolve it.
    /// </remarks>
    protected virtual string GetSessionStartRateLimitMessage(RateLimitResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        return "You've reached the limit for starting new chats. Please wait a few minutes and try again.";
    }

    /// <summary>
    /// Resolves the identity of the visitor behind the current invocation, which the rate limiters and the prompt
    /// security checks use to tell callers apart. Derived hubs call it to build the same
    /// <see cref="PromptSecurityContext"/> the base hub builds instead of keeping a copy of this logic.
    /// </summary>
    /// <param name="services">The service provider of the invocation.</param>
    /// <returns>The visitor identity, or an empty identity when no <see cref="IAIVisitorIdentityResolver"/> is registered.</returns>
    protected static AIVisitorIdentity ResolveVisitorIdentity(IServiceProvider services)
    {
        var visitorIdentityResolver = services.GetService<IAIVisitorIdentityResolver>();

        if (visitorIdentityResolver is null)
        {
            return new AIVisitorIdentity();
        }

        return visitorIdentityResolver.Resolve();
    }

    /// <summary>
    /// Applies the per-message rate limit (<see cref="IChatRateLimiter"/>) to a message that does not go through
    /// <see cref="ValidatePromptSecurityAsync"/>, such as one that only runs a profile's prompt template. Messages
    /// that carry a prompt are already limited by the prompt security service, so this is not called for them.
    /// Override to change how such a message is limited.
    /// </summary>
    /// <param name="services">The service provider.</param>
    /// <param name="profile">The profile the message is sent to.</param>
    /// <param name="sessionId">The session identifier, which may be empty for the first message of a session.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A rate-limit block when the caller sent too many messages, otherwise <see cref="PromptSecurityResult.Safe"/>.</returns>
    protected virtual async Task<PromptSecurityResult> EvaluateMessageRateLimitAsync(IServiceProvider services, AIProfile profile, string sessionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(profile);

        var rateLimiter = services.GetService<IChatRateLimiter>();

        if (rateLimiter is null)
        {
            return PromptSecurityResult.Safe;
        }

        var visitorIdentity = ResolveVisitorIdentity(services);
        var result = await rateLimiter.EvaluateAsync(new PromptSecurityContext
        {
            SessionId = sessionId,
            ProfileId = profile.ItemId,
            Profile = profile,
            User = Context.User,
            ConnectionId = Context.ConnectionId,
            VisitorId = visitorIdentity.VisitorId,
            RemoteAddressHash = visitorIdentity.RemoteAddressHash,
            RemoteAddress = visitorIdentity.RemoteAddress,
        }, cancellationToken);

        if (!result.IsThrottled)
        {
            return PromptSecurityResult.Safe;
        }

        return PromptSecurityResult.Blocked(
            $"Rate limit exceeded. Please wait {result.RetryAfterSeconds} second(s) before sending another message.",
            PromptRiskLevel.High,
            PromptSecurityResult.RateLimitDetectionRule);
    }

    /// <summary>
    /// Applies the per-message limit to a hub method that sends the caller's input to a provider without going through
    /// <see cref="ValidatePromptSecurityAsync"/>: transcribing audio, synthesizing speech, opening a voice conversation, or
    /// carrying on an AG-UI run. Reports the limit to the caller when it is exceeded.
    /// </summary>
    /// <returns><see langword="true"/> when the caller is over the limit and has been told so.</returns>
    private async Task<bool> IsOverMessageRateLimitAsync(IServiceProvider services, AIProfile profile, string sessionId, CancellationToken cancellationToken)
    {
        var result = await EvaluateMessageRateLimitAsync(services, profile, sessionId, cancellationToken);

        if (!result.IsBlocked)
        {
            return false;
        }

        await Clients.Caller.ReceiveError(GetBlockedPromptMessage(result));

        return true;
    }

    private async Task<RateLimitResult> EvaluateSessionStartRateLimitAsync(IServiceProvider services, AIProfile profile, CancellationToken cancellationToken)
    {
        var sessionStartRateLimiter = services.GetService<IChatSessionStartRateLimiter>();

        if (sessionStartRateLimiter is null)
        {
            return RateLimitResult.Allowed;
        }

        var visitorIdentity = ResolveVisitorIdentity(services);

        return await sessionStartRateLimiter.EvaluateAsync(new PromptSecurityContext
        {
            ProfileId = profile.ItemId,
            Profile = profile,
            User = Context.User,
            ConnectionId = Context.ConnectionId,
            VisitorId = visitorIdentity.VisitorId,
            RemoteAddressHash = visitorIdentity.RemoteAddressHash,
            RemoteAddress = visitorIdentity.RemoteAddress,
        }, cancellationToken);
    }

    private static bool IsEndedStatus(ChatSessionStatus status)
    {
        return status is ChatSessionStatus.Closed or ChatSessionStatus.Abandoned;
    }

    /// <summary>
    /// Creates the payload object sent to clients when a whole session is loaded. To change what is sent of a message,
    /// override <see cref="CreateSessionMessage"/>, which the pages of messages use as well.
    /// </summary>
    /// <param name="chatSession">The chat session.</param>
    /// <param name="profile">The profile.</param>
    /// <param name="prompts">The prompts.</param>
    protected virtual object CreateSessionPayload(AIChatSession chatSession, AIProfile profile, IReadOnlyList<AIChatSessionPrompt> prompts)
    {
        return new
        {
            chatSession.SessionId,
            Profile = new
            {
                Id = chatSession.ProfileId,
                Type = profile.Type.ToString(),
            },
            chatSession.Documents,
            Messages = prompts.Select(CreateSessionMessage),
        };
    }

    /// <summary>
    /// Creates the message a client is sent for a prompt of a session. A whole session, a page of messages and the details
    /// of a tool call are all made from it, so an override that leaves something out, such as the tool calls, leaves it
    /// out of each of them.
    /// </summary>
    /// <param name="prompt">The prompt.</param>
    /// <returns>The message.</returns>
    protected virtual AIChatResponseMessageDetailed CreateSessionMessage(AIChatSessionPrompt prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);

        return ChatHistoryPageBuilder.CreateMessage(prompt);
    }

    /// <summary>
    /// Saves chat session.
    /// </summary>
    /// <param name="services">The service provider used to resolve the store committer.</param>
    /// <param name="sessionManager">The session manager.</param>
    /// <param name="chatSession">The chat session.</param>
    protected virtual async Task SaveChatSessionAsync(IServiceProvider services, IAIChatSessionManager sessionManager, AIChatSession chatSession)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(sessionManager);
        ArgumentNullException.ThrowIfNull(chatSession);

        await sessionManager.SaveAsync(chatSession);

        var committer = services.GetRequiredService<IStoreCommitter>();
        var promptStore = Logger.IsEnabled(LogLevel.Debug)
            ? services.GetService<IAIChatSessionPromptStore>()
            : null;

        // Counted before the commit, which includes the staged prompts: a query after the commit would open a connection
        // that the store would then hold while the hub waits on a model.
        var promptCount = promptStore is null
            ? 0
            : await promptStore.CountAsync(chatSession.SessionId);

        if (Logger.IsEnabled(LogLevel.Debug))
        {
            ChatLog.SessionCommitting(Logger, chatSession.SessionId, committer.GetHashCode(), services.GetHashCode());
        }

        await committer.CommitAsync();

        if (promptStore is not null)
        {
            ChatLog.SessionCommitted(Logger, chatSession.SessionId, promptCount, promptStore.GetHashCode());
        }
    }

    /// <summary>
    /// Commits the changes staged in the store, which also makes the store release its database connection and the
    /// transaction a flush opened. The hub calls it before it waits on an AI model: a turn waits for seconds, or for
    /// minutes when the provider throttles, and a connection held for that time drains the connection pool. After this
    /// call, documents read before it are no longer tracked by the store: read them again before updating them.
    /// </summary>
    /// <param name="services">The service provider used to resolve the store committer.</param>
    /// <returns>A task that completes when the changes are committed.</returns>
    protected virtual async Task CommitChangesAsync(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);

        var committer = services.GetService<IStoreCommitter>();

        if (committer is not null)
        {
            // This also runs after a streamed answer, when a Stop click has already cancelled the caller's token,
            // and the turn must be committed whether or not the caller is still there.
            await committer.CommitAsync(CancellationToken.None);
        }
    }

#pragma warning disable MEAI001
    /// <summary>
    /// Synthesizes the given text as speech and streams audio chunks to the caller.
    /// </summary>
    /// <param name="textToSpeechClient">The text to speech client.</param>
    /// <param name="identifier">The identifier.</param>
    /// <param name="text">The text.</param>
    /// <param name="voiceName">The voice name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    protected async Task StreamSpeechAsync(ITextToSpeechClient textToSpeechClient, string identifier, string text, string voiceName, CancellationToken cancellationToken)
    {
        var options = new TextToSpeechOptions
        {
            AdditionalProperties = SpeechUsageProperties.Create(nameof(AIChatSession), AIUsagePurposes.SpeechSynthesis),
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
    /// Reads sentences from a channel and synthesizes each as speech.
    /// </summary>
    /// <param name="textToSpeechClient">The text to speech client.</param>
    /// <param name="getIdentifier">The get identifier.</param>
    /// <param name="sentenceReader">The sentence reader.</param>
    /// <param name="voiceName">The voice name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    protected async Task StreamSentencesAsSpeechAsync(ITextToSpeechClient textToSpeechClient, Func<string> getIdentifier, ChannelReader<string> sentenceReader, string voiceName, CancellationToken cancellationToken)
    {
        var options = new TextToSpeechOptions
        {
            AdditionalProperties = SpeechUsageProperties.Create(nameof(AIChatSession), AIUsagePurposes.SpeechSynthesis),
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
#pragma warning restore MEAI001

#pragma warning disable MEAI001
    /// <summary>
    /// Runs the full conversation loop: transcribes speech input, sends it through
    /// the AI pipeline, and streams the synthesized speech response.
    /// </summary>
    private async Task RunConversationLoopAsync(AIProfile profile, string sessionId, IAsyncEnumerable<string> audioChunks, string audioFormat, string speechLanguage, ISpeechToTextClient speechToTextClient, ITextToSpeechClient textToSpeechClient, string voiceName, IServiceProvider services, CancellationToken cancellationToken)
    {
        var pipe = new Pipe();
        using var errorCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var transcriptionTask = TranscribeConversationAsync(pipe.Reader, profile, sessionId, audioFormat, speechLanguage, speechToTextClient, textToSpeechClient, voiceName, services, errorCts, cancellationToken);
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

    private async Task TranscribeConversationAsync(PipeReader pipeReader, AIProfile profile, string sessionId, string audioFormat, string speechLanguage, ISpeechToTextClient speechToTextClient, ITextToSpeechClient textToSpeechClient, string voiceName, IServiceProvider services, CancellationTokenSource errorCts, CancellationToken cancellationToken)
    {
        CancellationTokenSource currentResponseCts = null;
        Task<string> currentResponseTask = null;
        try
        {
            await using var readerStream = pipeReader.AsStream();
            using var committedText = ZString.CreateStringBuilder();
            var sttOptions = new SpeechToTextOptions
            {
                SpeechLanguage = speechLanguage,
                AdditionalProperties = SpeechUsageProperties.Create(nameof(AIChatSession), AIUsagePurposes.Transcription),
            };
            if (!string.IsNullOrWhiteSpace(audioFormat))
            {
                sttOptions.AdditionalProperties ??= [];
                sttOptions.AdditionalProperties["audioFormat"] = audioFormat;
            }

            var effectiveSessionId = sessionId ?? string.Empty;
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
                    var display = committedText.Length > 0 ? committedText.ToString() + update.Text : update.Text;
                    await Clients.Caller.ReceiveTranscript(effectiveSessionId, display, false);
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
                                effectiveSessionId = await currentResponseTask;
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
                    await Clients.Caller.ReceiveTranscript(effectiveSessionId, fullText, true);
                    await Clients.Caller.ReceiveConversationUserMessage(effectiveSessionId, null, fullText);
                    committedText.Clear();
                    if (Logger.IsEnabled(LogLevel.Debug))
                    {
                        Logger.LogDebug("TranscribeConversationAsync: Final utterance received: '{Text}'. Dispatching AI response.", fullText);
                    }

                    currentResponseCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    currentResponseTask = ProcessConversationPromptAsync(profile, effectiveSessionId, fullText, textToSpeechClient, voiceName, services, currentResponseCts.Token);
                }
            }

            Logger.LogDebug("TranscribeConversationAsync: STT stream ended.");
            if (currentResponseTask != null)
            {
                try
                {
                    effectiveSessionId = await currentResponseTask;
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
                await Clients.Caller.ReceiveConversationUserMessage(effectiveSessionId, null, remainingText);
                try
                {
                    await ProcessConversationPromptAsync(profile, effectiveSessionId, remainingText, textToSpeechClient, voiceName, services, cancellationToken);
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

    private async Task<string> ProcessConversationPromptAsync(AIProfile profile, string sessionId, string prompt, ITextToSpeechClient textToSpeechClient, string voiceName, IServiceProvider services, CancellationToken cancellationToken)
    {
        if (Logger.IsEnabled(LogLevel.Debug))
        {
            Logger.LogDebug("ProcessConversationPromptAsync: Starting for prompt length={PromptLength}.", prompt.Length);
        }

        var channel = Channel.CreateUnbounded<CompletionPartialMessage>();
        var handleTask = HandleSendMessageAsync(channel.Writer, services, profile.ItemId, prompt, sessionId, null, cancellationToken);
        var sentenceChannel = Channel.CreateUnbounded<string>();
        var effectiveSessionId = sessionId;
        string messageId = null;
        string responseId = null;
        var ttsTask = StreamSentencesAsSpeechAsync(textToSpeechClient, () => effectiveSessionId, sentenceChannel.Reader, voiceName, cancellationToken);
        using var sentenceBuffer = ZString.CreateStringBuilder();
        try
        {
            await foreach (var chunk in channel.Reader.ReadAllAsync(cancellationToken))
            {
                if (!string.IsNullOrEmpty(chunk.SessionId) && string.IsNullOrEmpty(effectiveSessionId))
                {
                    effectiveSessionId = chunk.SessionId;
                }

                messageId ??= chunk.MessageId;
                responseId ??= chunk.ResponseId;
                if (!string.IsNullOrEmpty(chunk.Content))
                {
                    await Clients.Caller.ReceiveConversationAssistantToken(
                        effectiveSessionId,
                        messageId ?? string.Empty,
                        chunk.Content,
                        responseId ?? string.Empty,
                        chunk.References);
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
                Logger.LogDebug("ProcessConversationPromptAsync: Completed. SessionId={SessionId}.", effectiveSessionId);
            }
        }
        finally
        {
            sentenceChannel.Writer.TryComplete();

            if (!string.IsNullOrEmpty(messageId))
            {
                try
                {
                    await Clients.Caller.ReceiveConversationAssistantComplete(
                        effectiveSessionId,
                        messageId,
                        await GetPromptReferencesAsync(services, effectiveSessionId, messageId));
                }
                catch
                {
                    // Best-effort - the client may have disconnected.
                }
            }
        }

        return effectiveSessionId;
    }

    private static async Task<Dictionary<string, AICompletionReference>> GetPromptReferencesAsync(
        IServiceProvider services,
        string sessionId,
        string messageId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(messageId))
        {
            return null;
        }

        var promptStore = services.GetRequiredService<IAIChatSessionPromptStore>();
        var prompts = await promptStore.GetPromptsAsync(sessionId);
        var prompt = prompts.FirstOrDefault(entry => string.Equals(entry.ItemId, messageId, StringComparison.Ordinal));

        return prompt?.References;
    }
#pragma warning restore MEAI001

#pragma warning disable MEAI001
    /// <summary>
    /// Streams real-time speech-to-text transcription of audio input to the caller.
    /// </summary>
    private async Task StreamTranscriptionAsync(ISpeechToTextClient speechToTextClient, string sessionId, IAsyncEnumerable<string> audioChunks, string audioFormat, string speechLanguage, CancellationToken cancellationToken)
    {
        var pipe = new Pipe();
        using var errorCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var transcriptionTask = TranscribeAudioInputAsync(sessionId, pipe, audioFormat, speechLanguage, speechToTextClient, errorCts, cancellationToken);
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

    private async Task TranscribeAudioInputAsync(string sessionId, Pipe pipe, string audioFormat, string speechLanguage, ISpeechToTextClient speechToTextClient, CancellationTokenSource errorCts, CancellationToken cancellationToken)
    {
        try
        {
            await using var readerStream = pipe.Reader.AsStream();
            using var committedText = ZString.CreateStringBuilder();
            var sttOptions = new SpeechToTextOptions
            {
                SpeechLanguage = speechLanguage,
                AdditionalProperties = SpeechUsageProperties.Create(nameof(AIChatSession), AIUsagePurposes.Transcription),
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
                    var display = committedText.Length > 0 ? committedText.ToString() + update.Text : update.Text;
                    await Clients.Caller.ReceiveTranscript(sessionId, display, false);
                }
                else
                {
                    if (committedText.Length > 0)
                    {
                        committedText.Append(' ');
                    }

                    committedText.Append(update.Text);
                    await Clients.Caller.ReceiveTranscript(sessionId, committedText.ToString(), false);
                }
            }

            var finalText = committedText.ToString().TrimEnd();
            if (!string.IsNullOrEmpty(finalText))
            {
                await Clients.Caller.ReceiveTranscript(sessionId, finalText, true);
            }
        }
        catch (Exception)
        {
            await errorCts.CancelAsync();
            throw;
        }
    }

    /// <summary>
    /// Bridges the transport-agnostic <see cref="IRealtimeConversationSink"/> onto the connected SignalR
    /// client, reusing the existing conversation client methods so realtime renders in the same chat UI.
    /// </summary>
    private sealed class SignalRRealtimeConversationSink : IRealtimeConversationSink
    {
        private readonly TClient _client;

        // Forwarding a chunk is not the user hearing it: the queue moves into the browser, which plays it at real
        // time out of its own audio graph. Without this the server believes a reply that took two seconds to send
        // was over two seconds in, and the idle watchdog ends the session while the user is still listening to it.
        private readonly ClientPlaybackEstimate _playback;

        public SignalRRealtimeConversationSink(TClient client, TimeProvider timeProvider)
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
            return _client.ReceiveConversationAssistantToken(identifier, messageId, text, responseId, references);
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
#pragma warning restore MEAI001
}
