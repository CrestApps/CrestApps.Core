#pragma warning disable MEAI001 // The realtime API from Microsoft.Extensions.AI is for evaluation purposes only.
using CrestApps.Core.AI.Capabilities;
using CrestApps.Core.AI.Clients;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Realtime;
using CrestApps.Core.AI.Speech;
using CrestApps.Core.AI.Tooling;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Services;

/// <summary>
/// Default <see cref="IRealtimeOrchestrator"/>. Reuses the shared orchestration PREPARE pipeline to build
/// the system message, tools, and RAG guidance for a resource, then configures and opens a provider
/// realtime session whose function calls are resolved by the Microsoft.Extensions.AI function-invocation
/// middleware. The request service provider is handed to that middleware so invoked tools resolve their
/// dependencies and observe the ambient <see cref="AIInvocationScope"/> exactly as they do on the text path.
/// </summary>
public sealed class DefaultRealtimeOrchestrator : IRealtimeOrchestrator
{
    private readonly IOrchestrationContextBuilder _contextBuilder;
    private readonly IAIDeploymentCapabilityService _capabilityService;
    private readonly IAIDeploymentManager _deploymentManager;
    private readonly IAIClientFactory _clientFactory;
    private readonly IToolRegistry _toolRegistry;
    private readonly IToolMaterializer _toolMaterializer;
    private readonly IRealtimeSessionConfigurator _sessionConfigurator;
    private readonly IRealtimeTurnGrounding _turnGrounding;
    private readonly ToolRelevanceScoper _toolScoper;
    private readonly IRealtimeVoiceResolver _realtimeVoiceResolver;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<DefaultRealtimeOrchestrator> _logger;

    // What each running conversation retrieves knowledge from, which a switch replaces. Static because the request
    // that switches a conversation is not always served by the orchestrator instance that started it.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IRealtimeConversation, SessionState> _sessions = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultRealtimeOrchestrator"/> class.
    /// </summary>
    public DefaultRealtimeOrchestrator(
        IOrchestrationContextBuilder contextBuilder,
        IAIDeploymentCapabilityService capabilityService,
        IAIDeploymentManager deploymentManager,
        IAIClientFactory clientFactory,
        IToolRegistry toolRegistry,
        IToolMaterializer toolMaterializer,
        IRealtimeSessionConfigurator sessionConfigurator,
        IRealtimeTurnGrounding turnGrounding,
        ToolRelevanceScoper toolScoper,
        IRealtimeVoiceResolver realtimeVoiceResolver,
        IServiceProvider serviceProvider,
        ILoggerFactory loggerFactory,
        ILogger<DefaultRealtimeOrchestrator> logger)
    {
        _contextBuilder = contextBuilder;
        _capabilityService = capabilityService;
        _deploymentManager = deploymentManager;
        _clientFactory = clientFactory;
        _toolRegistry = toolRegistry;
        _toolMaterializer = toolMaterializer;
        _sessionConfigurator = sessionConfigurator;
        _turnGrounding = turnGrounding;
        _toolScoper = toolScoper;
        _realtimeVoiceResolver = realtimeVoiceResolver;
        _serviceProvider = serviceProvider;
        _loggerFactory = loggerFactory;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<IRealtimeConversation> StartAsync(RealtimeOrchestrationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Resource);

        var (context, hasInvocationScope) = await BuildContextAsync(request, groundingOverride: null, cancellationToken);
        // Resolved through the realtime slot, so the request's own deployment name, the site default, and
        // the "first realtime-capable" fallback all come from the same ordered chain every other slot uses.
        var deployment = await _deploymentManager.ResolveSlotAsync(
                AIDeploymentSlotNames.Realtime,
                request.RealtimeDeploymentName,
                cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException(
                "Unable to resolve a realtime deployment. Create a chat AI deployment whose model declares the 'realtime' capability.");

        var tools = await MaterializeToolsAsync(context, request.Resource, cancellationToken);

        // A session that advertises tools but has no ambient scope cannot execute a single one of them: every
        // call would return "requires an active AI execution context" as ordinary text, and the model would
        // relay that to the user as "I don't have that information". Fail at the door instead, where the cause
        // is unmistakable.
        if (!hasInvocationScope && tools.Count > 0)
        {
            throw new InvalidOperationException(
                "A realtime session was started with tools but without an active AIInvocationScope. Tools such as data source search read their context from that scope and would silently return errors. Call AIInvocationScope.Begin() before StartAsync and keep the scope alive for the whole session.");
        }

        var isCascaded = deployment.TryGet<CascadedRealtimeMetadata>(out var cascade) && cascade.IsComplete();

        await WarnWhenToolsCannotBeCalledAsync(deployment, isCascaded ? cascade : null, tools, cancellationToken);

        var voice = await SelectOfferedVoiceAsync(request.Voice, deployment, isCascaded);

        var transcriptionModel = await ResolveInputTranscriptionModelAsync(request, deployment, isCascaded ? cascade : null, cancellationToken);

        // Decided during PREPARE (see above), because the guidance handlers needed to know it too.
        var isGrounded = context.Properties.TryGetValue(RealtimeOrchestrationContextKeys.GroundingEnabled, out var grounding) && grounding is true;

        // What the profile says about how it speaks and listens. An explicit request value always wins.
        var speech = ProfileSpeech.GetSettings(request.Resource);
        var sensitivity = speech?.InterruptionSensitivity;
        var speechLanguage = request.SpeechLanguage ?? ProfileSpeech.FirstOrDefault(speech?.RecognitionLanguages);
        var vadThreshold = request.VadThreshold ?? (isCascaded ? null : TurnTaking.ToVadThreshold(sensitivity));
        var allowInterruption = request.AllowInterruption && sensitivity is not <= 0;

        RealtimeSessionOptions ConfigureSession(bool grounded) => _sessionConfigurator.Configure(new RealtimeSessionConfiguratorContext
        {
            Model = deployment.ModelName,
            Instructions = context.CompletionContext?.SystemMessage,
            // No voice is assumed when none is chosen. A voice name belongs to one provider -- the previous
            // fallback, "alloy", is OpenAI's -- and means nothing to another, so an unset voice is left unset and
            // the provider speaks with its own default.
            Voice = voice,
            Tools = tools,
            MaxOutputTokens = context.CompletionContext?.MaxTokens,
            SpeechLanguage = speechLanguage,
            ReplyLanguage = request.ReplyLanguage,
            InputTranscriptionModel = transcriptionModel,
            SilenceDurationMs = request.SilenceDurationMs,
            VadThreshold = vadThreshold,
            AllowInterruption = allowInterruption,
            CreateResponseAutomatically = !grounded,
        });

        var options = ConfigureSession(isGrounded);

        // Grounding is driven by the transcript of each utterance. Without input transcription that transcript
        // never arrives, so a grounded session would hold its reply forever and appear to have hung. Fall back to
        // the provider's automatic replies (tool-driven retrieval) rather than going silent.
        if (isGrounded && options.TranscriptionOptions is null)
        {
            _logger.LogWarning(
                "Per-turn knowledge retrieval was requested for a realtime session that has no input-audio transcription configured. It has been disabled for this session; knowledge retrieval falls back to the search tool.");

            isGrounded = false;
            options = ConfigureSession(grounded: false);
        }

        var rawClient = await _clientFactory.CreateRealtimeClientAsync(deployment);

        if (isCascaded && speech is not null && rawClient.GetService(typeof(CascadedRealtimeClient)) is CascadedRealtimeClient cascaded)
        {
            var fallback = string.IsNullOrWhiteSpace(speech.FallbackTextToSpeechDeploymentName)
                ? null
                : await ProfileSpeech.CreateFallbackAsync(speech.FallbackTextToSpeechDeploymentName, _deploymentManager, _clientFactory, _logger, cancellationToken);

            cascaded.Profile = CascadedRealtimeProfileOptions.From(speech, fallback);
        }

        // Wrap the provider client with the MEAI function-invocation middleware. The request service
        // provider becomes the tools' AIFunctionArguments.Services, matching the text path; AdditionalTools
        // guarantees the middleware can resolve every advertised tool for invocation.
        FunctionInvokingRealtimeClient functionInvoker = null;

        var client = rawClient
            .AsBuilder()
            .UseFunctionInvocation(_loggerFactory, invoker =>
            {
                functionInvoker = invoker;
                invoker.UseTextToolResults();

                if (tools.Count > 0)
                {
                    invoker.AdditionalTools = [.. tools];
                }
            })
            .Build(_serviceProvider);

        // The session's usage is labeled when it starts. A caller that named its own purpose keeps it.
        using var usageScope = AIUsageScope.Begin(purpose: AIUsageScope.Current?.Purpose ?? AIUsagePurposes.VoiceConversation);
        var session = await client.CreateSessionAsync(options, cancellationToken);

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Started realtime session for resource '{ResourceType}' using deployment '{Deployment}' with {ToolCount} tool(s); per-turn knowledge retrieval enabled: {Grounded}.",
                request.Resource.GetType().Name, deployment.Name, tools.Count, isGrounded);
        }

        var state = new SessionState(context, request.Resource);

        var conversation = new DefaultRealtimeConversation(
            session,
            isGrounded
                ? (utterance, token) => _turnGrounding.RetrieveAsync(state.Context, state.Resource, utterance, token)
                : null,
            applyTools: updated =>
            {
                // Replaced, not edited: the middleware may be reading the list while a call is being resolved.
                if (functionInvoker is not null)
                {
                    functionInvoker.AdditionalTools = [.. updated];
                }
            });

        _sessions.Add(conversation, state);

        return conversation;
    }

    /// <summary>
    /// The voice the session opens with: the one requested, unless the deployment lists its voices and this is not one
    /// of them.
    /// </summary>
    /// <remarks>
    /// The voice reaches the provider in the same set-up message as the instructions and the tools, and a provider
    /// refuses that message whole over a single value it does not accept. Live, an OpenAI realtime call was handed an
    /// ElevenLabs voice its profile had kept: the session opened anyway, with neither instructions nor tools, and the
    /// model told the caller it had booked an appointment that nothing booked. A voice that is not the deployment's
    /// own is left out, so the provider speaks with its default and the session keeps the rest of its set-up. A
    /// cascade speaks through its text-to-speech deployment, whose voice list need not hold every voice it can speak
    /// with, so its voice is passed on as it is; so is any voice when the list is empty or cannot be read.
    /// </remarks>
    /// <param name="requested">The voice the request names, or <see langword="null"/>.</param>
    /// <param name="deployment">The realtime deployment the session opens on.</param>
    /// <param name="isCascaded">Whether the deployment chains speech-to-text, chat and text-to-speech deployments.</param>
    private async Task<string> SelectOfferedVoiceAsync(string requested, AIDeployment deployment, bool isCascaded)
    {
        if (string.IsNullOrWhiteSpace(requested))
        {
            return null;
        }

        var voice = requested.Trim();

        if (isCascaded)
        {
            return voice;
        }

        SpeechVoice[] voices;

        try
        {
            voices = await _realtimeVoiceResolver.GetVoicesAsync(deployment);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The voices of the realtime deployment '{Deployment}' could not be read, so the voice '{Voice}' is used unchecked.", deployment.Name, voice);

            return voice;
        }

        if (voices is null || voices.Length == 0 || voices.Any(offered => string.Equals(offered.Id, voice, StringComparison.Ordinal)))
        {
            return voice;
        }

        _logger.LogWarning(
            "The realtime deployment '{Deployment}' has no voice '{Voice}', so the session opens with the provider's default voice. Choose one of the deployment's voices, or none.",
            deployment.Name,
            voice);

        return null;
    }

    private async Task<(OrchestrationContext Context, bool HasInvocationScope)> BuildContextAsync(
        RealtimeOrchestrationRequest request,
        bool? groundingOverride,
        CancellationToken cancellationToken)
    {
        // PREPARE: reuse the shared orchestration pipeline. There is no up-front user message in a live audio
        // session, so the shared preemptive RAG handler self-skips and RealtimeRagGuidanceHandler adds
        // search-tool guidance. Retrieval instead runs per turn through IRealtimeTurnGrounding, once the
        // provider has transcribed what the user actually said.
        SetChatResourcesOnInvocationScope(request);

        var context = await _contextBuilder.BuildAsync(
            request.Resource,
            ctx =>
            {
                ctx.ExecutionMode = OrchestrationExecutionMode.Realtime;
                ctx.ConversationHistory = [];

                // Expose the chat session so document-aware handlers (RAG search, tabular) discover the
                // session-attached documents during PREPARE, exactly as the text path does in
                // AIChatResponseHandler. Chat interactions carry their documents on the resource itself.
                if (request.ChatSession is not null && ctx.CompletionContext is not null)
                {
                    ctx.CompletionContext.AdditionalProperties[AICompletionContextKeys.Session] = request.ChatSession;
                }

                request.ConfigureContext?.Invoke(ctx);

                // Decided here, before the BuiltAsync handlers run, because it changes what they should say:
                // a grounded session is handed its knowledge, so RealtimeRagGuidanceHandler must not also tell
                // the model to go and search for it.
                ctx.Properties[RealtimeOrchestrationContextKeys.GroundingEnabled] = groundingOverride ?? _turnGrounding.IsGroundingAvailable(ctx, request.Resource);
            },
            cancellationToken);

        var hasInvocationScope = PopulateInvocationScope(context, request);

        return (context, hasInvocationScope);
    }

    /// <inheritdoc />
    public async Task SwitchResourceAsync(IRealtimeConversation conversation, RealtimeOrchestrationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Resource);

        if (!conversation.SupportsSessionUpdate)
        {
            throw new NotSupportedException($"{conversation.GetType().Name} cannot change its instructions or tools while it runs.");
        }

        // Grounding is decided when the session opens (it defers the provider's own replies), so the new resource is
        // prepared the same way rather than as it would be on its own.
        var (context, hasInvocationScope) = await BuildContextAsync(request, groundingOverride: !conversation.RespondsAutomatically, cancellationToken);
        var tools = await MaterializeToolsAsync(context, request.Resource, cancellationToken);

        if (!hasInvocationScope && tools.Count > 0)
        {
            throw new InvalidOperationException(
                "A realtime session was switched to a resource with tools but without an active AIInvocationScope. Call SwitchResourceAsync inside the scope the conversation was started in.");
        }

        if (_sessions.TryGetValue(conversation, out var state))
        {
            state.Context = context;
            state.Resource = request.Resource;
        }

        await conversation.UpdateSessionAsync(
            new RealtimeSessionUpdate
            {
                Instructions = context.CompletionContext?.SystemMessage,
                Tools = tools,
            },
            cancellationToken);

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Switched a realtime session to resource '{ResourceType}' with {ToolCount} tool(s).",
                request.Resource.GetType().Name, tools.Count);
        }
    }

    /// <summary>
    /// Chooses the speech-to-text model that transcribes the user, or <see langword="null"/> when there is none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A speech-to-speech model hears the user's audio and never writes it down: the user's side of the transcript
    /// comes from a separate transcription model the provider runs on each turn. Nothing here names one, because a
    /// model name belongs to a provider. In order: the model the request names (an empty one turns transcription
    /// off); a cascade's own speech-to-text leg; the model of the deployment in the speech-to-text slot, when it is
    /// on the realtime deployment's provider; otherwise the first speech-to-text deployment on that provider --
    /// another provider's model would be rejected, or worse, mean something else. Without any of them the user is
    /// not transcribed, and the warning says how to fix it, because the conversation still works and only what
    /// reads it afterwards -- history, grounding, summaries -- goes quiet.
    /// </para>
    /// </remarks>
    /// <param name="request">The realtime orchestration request.</param>
    /// <param name="deployment">The resolved realtime deployment.</param>
    /// <param name="cascade">The cascade metadata when the deployment chains other deployments; otherwise <see langword="null"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async Task<string> ResolveInputTranscriptionModelAsync(
        RealtimeOrchestrationRequest request,
        AIDeployment deployment,
        CascadedRealtimeMetadata cascade,
        CancellationToken cancellationToken)
    {
        if (request.InputTranscriptionModel is not null)
        {
            return string.IsNullOrWhiteSpace(request.InputTranscriptionModel) ? null : request.InputTranscriptionModel.Trim();
        }

        // A cascade transcribes with its own speech-to-text deployment, which its client uses whatever is named here;
        // naming it keeps the session marked as transcribed, which per-turn grounding depends on.
        if (cascade is not null)
        {
            return cascade.SpeechToTextDeploymentName;
        }

        var speechToText = await _deploymentManager.ResolveSlotAsync(
            AIDeploymentSlotNames.SpeechToText,
            clientName: deployment.ClientName,
            cancellationToken: cancellationToken);

        // The slot's site-wide default is chosen before its provider scope is applied, and that default is usually
        // picked for dictation, often from a dedicated speech service. When it belongs to another provider, it must
        // not hide a speech-to-text deployment this provider does have.
        if (speechToText is not null &&
            !string.Equals(speechToText.ClientName, deployment.ClientName, StringComparison.OrdinalIgnoreCase))
        {
            var providerDeployments = await _deploymentManager.GetAllBySlotAsync(
                AIDeploymentSlotNames.SpeechToText,
                deployment.ClientName,
                cancellationToken);

            speechToText = providerDeployments.FirstOrDefault();
        }

        if (speechToText is not null)
        {
            var model = !string.IsNullOrWhiteSpace(speechToText.ModelName) ? speechToText.ModelName : speechToText.Name;

            if (!string.IsNullOrWhiteSpace(model))
            {
                return model.Trim();
            }
        }

        _logger.LogWarning(
            "The realtime session on deployment '{DeploymentName}' will not transcribe the user: provider '{ProviderName}' has no speech-to-text deployment. The conversation works, but stored history, per-turn grounding and summaries will hold only the assistant's side. Add a speech-to-text deployment on that provider (it does not need to be the site's default), or name a model on the request.",
            deployment.Name,
            deployment.ClientName);

        return null;
    }

    /// <summary>
    /// Reports a session whose tools will never reach the model because the deployment that would call them does
    /// not declare the tool-calling feature. The enforcement that removes them lives deep in the chat pipeline and
    /// says nothing about realtime, so without this the session looks healthy while every knowledge question is
    /// answered from the model's own memory.
    /// </summary>
    /// <param name="deployment">The resolved realtime deployment.</param>
    /// <param name="cascade">The cascade metadata when the deployment chains other deployments; otherwise <see langword="null"/>.</param>
    /// <param name="tools">The tools resolved for the session.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async Task WarnWhenToolsCannotBeCalledAsync(
        AIDeployment deployment,
        CascadedRealtimeMetadata cascade,
        IReadOnlyList<AITool> tools,
        CancellationToken cancellationToken)
    {
        if (tools.Count == 0)
        {
            return;
        }

        // A cascade's tools are called by its chat leg, not by the cascade itself, so that is the deployment
        // whose declared features decide whether they survive.
        var toolDeploymentName = cascade is not null ? cascade.ChatDeploymentName : deployment.Name;

        if (string.IsNullOrWhiteSpace(toolDeploymentName))
        {
            return;
        }

        AIDeploymentCapabilities capabilities;

        try
        {
            capabilities = await _capabilityService.GetCapabilitiesAsync(toolDeploymentName, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A diagnostic must never be the thing that stops a session from starting.
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Could not read the capabilities of deployment '{Deployment}' to verify tool support.", toolDeploymentName);
            }

            return;
        }

        // Only a deployment that declares capability metadata can be judged. One that declares none is
        // unconstrained, and its tools are passed through untouched.
        if (capabilities is null || capabilities.SupportsFeature(AIDeploymentFeatureNames.ToolCalling))
        {
            return;
        }

        _logger.LogError(
            "Deployment '{Deployment}' does not declare the '{Feature}' feature, so the {ToolCount} tool(s) resolved for this realtime session — including knowledge base search — will be removed before the model sees them. Enable '{Feature}' on the model behind that deployment, or the assistant will answer knowledge questions from its own training data.",
            toolDeploymentName, AIDeploymentFeatureNames.ToolCalling, tools.Count, AIDeploymentFeatureNames.ToolCalling);
    }

    private async Task<IReadOnlyList<AITool>> MaterializeToolsAsync(OrchestrationContext context, object resource, CancellationToken cancellationToken)
    {
        if (context.DisableTools || context.CompletionContext is null)
        {
            return [];
        }

        // Realtime configures its tools once, at session open, and every one of them sits in the model's context
        // for every response of the conversation. The registry and the materializer offer only the tools the caller
        // who opened the session may use, for a profile as for a chat interaction, and each call is checked again.
        var entries = await _toolRegistry.GetAllAsync(context.CompletionContext, cancellationToken);

        if (entries.Count == 0)
        {
            return [];
        }

        // A tool another tool depends on must survive scoping, exactly as on the chat path.
        DefaultOrchestrator.MergeDependencyToolNames(context);

        // Past the same threshold at which chat stops passing tools through whole, trim to the ones relevant to
        // what this assistant is for. There is no user message yet to score against, so the profile's own
        // instructions stand in for one. Chat re-scopes per request; realtime cannot without deferring every
        // reply, so this one decision has to hold for the whole session — which is why it is a warning, not a
        // debug line: the fix is to curate the profile, not to rely on the cut.
        if (_toolScoper.ShouldScope(entries.Count))
        {
            var scoped = _toolScoper.Scope(context.CompletionContext.SystemMessage, context.MustIncludeTools, entries);
            var dropped = entries.Where(entry => !scoped.Contains(entry)).Select(entry => entry.Name).ToArray();

            _logger.LogWarning(
                "Realtime session for '{ResourceType}' resolved {Total} tool(s), above the {Threshold} a session carries well. Scoped to {Kept} by relevance to the profile's instructions; the model will not see: [{Dropped}]. Curate the profile's tools — or select fewer tools from its MCP connections — so this cut is not needed.",
                resource.GetType().Name,
                entries.Count, _toolScoper.ScopingThreshold, scoped.Count, string.Join(", ", dropped));

            entries = scoped;
        }

        // A voice session cannot ask for an approval, so a tool that requires one does not run, unless the profile was
        // set to run its tools without asking.
        var approvalPolicy = context.CompletionContext.GetToolApprovalPolicy();
        var options = approvalPolicy is null ? ToolMaterializationOptions.Default : new ToolMaterializationOptions { ApprovalPolicy = approvalPolicy };

        var result = await _toolMaterializer.MaterializeAsync(entries, options, cancellationToken);

        // Tools that describe other tools to the model (findToolsForTask) name only these.
        context.CompletionContext.SetOfferedToolEntries(entries, result.Tools);

        return result.Tools;
    }

    /// <returns><see langword="true"/> when an ambient invocation scope was present and populated.</returns>
    private bool PopulateInvocationScope(OrchestrationContext context, RealtimeOrchestrationRequest request)
    {
        // AIToolExecutionContextOrchestrationHandler already set ToolExecutionContext during BuildAsync
        // (it ran under this ambient scope), and SetChatResourcesOnInvocationScope set the chat session and the
        // chat interaction before it. Fill in the remaining fields tools read, mirroring AIChatResponseHandler so
        // existing tools work unchanged.
        var invocation = AIInvocationScope.Current;

        if (invocation is null)
        {
            // A tool-less session still works without a scope, so this is only fatal when tools were resolved —
            // the caller decides once it knows how many there are.
            _logger.LogWarning(
                "No AIInvocationScope is active when starting a realtime session. AI tools that rely on the ambient context (data source search, documents) will not function. Begin a scope before calling StartAsync.");

            return false;
        }

        invocation.CompletionContext = context.CompletionContext;

        // The tools of a voice session run for as long as it lasts, so the session's scope names their path.
        invocation.Items[AIToolCallPath.ItemKey] = AIToolCallPath.Voice;
        invocation.DataSourceId = context.CompletionContext?.DataSourceId;

        return true;
    }

    /// <summary>
    /// Stores the chat session and the chat interaction of the request in the ambient invocation scope before the
    /// orchestration context is built, so profile providers and orchestration handlers that run during the build can
    /// resolve them, as they do on the text path in AIChatResponseHandler.
    /// </summary>
    private static void SetChatResourcesOnInvocationScope(RealtimeOrchestrationRequest request)
    {
        var invocation = AIInvocationScope.Current;

        if (invocation is null)
        {
            return;
        }

        if (request.ChatSession is not null)
        {
            invocation.ChatSession = request.ChatSession;
            invocation.Items[nameof(AIChatSession)] = request.ChatSession;
        }

        if (request.Interaction is not null)
        {
            invocation.ChatInteraction = request.Interaction;
        }
    }

    private sealed class SessionState(OrchestrationContext context, object resource)
    {
        public OrchestrationContext Context { get; set; } = context;

        public object Resource { get; set; } = resource;
    }
}
