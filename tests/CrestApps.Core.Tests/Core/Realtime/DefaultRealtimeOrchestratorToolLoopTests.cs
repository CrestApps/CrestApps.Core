#pragma warning disable MEAI001 // The realtime API from Microsoft.Extensions.AI is for evaluation purposes only.
#nullable enable
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Capabilities;
using CrestApps.Core.AI.Clients;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Realtime;
using CrestApps.Core.AI.Services;
using CrestApps.Core.AI.Speech;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using CrestApps.Core.Tests.Tooling;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CrestApps.Core.Tests.Core.Realtime;

/// <summary>
/// Verifies that <see cref="DefaultRealtimeOrchestrator"/> wires the Microsoft.Extensions.AI realtime
/// function-invocation middleware correctly: a function call raised by the (fake) provider session is
/// resolved by invoking the profile's tool, the tool observes the ambient <see cref="AIInvocationScope"/>
/// and the request service provider, and a function result is sent back to the session.
/// </summary>
public sealed class DefaultRealtimeOrchestratorToolLoopTests
{
    [Fact]
    public async Task StartAsync_WhenSessionRaisesFunctionCall_InvokesToolUnderScopeAndReturnsResult()
    {
        var profile = new AIProfile { Type = AIProfileType.Chat };
        var tool = new EchoTool();
        var fakeSession = new FakeRealtimeSession(
        [
            new ResponseOutputItemRealtimeServerMessage(RealtimeServerMessageType.ResponseOutputItemDone)
            {
                Item = new RealtimeConversationItem(
                    [new FunctionCallContent("call-1", tool.Name, new Dictionary<string, object?> { ["query"] = "hello" })],
                    id: "item-1"),
            },
        ]);
        var fakeClient = new FakeRealtimeClient(fakeSession);

        using var requestServices = new ServiceCollection().BuildServiceProvider();
        var orchestrator = CreateOrchestrator(profile, tool, fakeClient, requestServices);

        using var scope = AIInvocationScope.Begin();

        await using var conversation = await orchestrator.StartAsync(
            new RealtimeOrchestrationRequest { Resource = profile },
            TestContext.Current.CancellationToken);

        // Drain the event stream; enumerating it drives the realtime tool loop.
        await foreach (var _ in conversation.GetEventsAsync(TestContext.Current.CancellationToken))
        {
        }

        Assert.True(tool.Invoked);
        Assert.True(tool.ScopeWasPresent);
        Assert.Equal("ds-1", tool.CapturedDataSourceId);
        Assert.Same(requestServices, tool.CapturedServices);

        // The provider session advertised the tool...
        Assert.NotNull(fakeSession.Options?.Tools);
        Assert.Contains(fakeSession.Options!.Tools!, t => t is AIFunction f && f.Name == tool.Name);

        // ...and received the tool result back as a function_call_output.
        var result = fakeSession.SentMessages
            .SelectMany(ExtractContents)
            .OfType<FunctionResultContent>()
            .FirstOrDefault(r => r.CallId == "call-1");
        Assert.NotNull(result);
        Assert.Contains("TOOL_RESULT", result!.Result?.ToString());
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task StartAsync_ChecksTheAccessRuleOfTheTool_ForTheCallerOfTheConversation(bool signedIn, int runs)
    {
        var services = new ServiceCollection();

        // The real accessor: a hub assigns the caller on the current flow, and the tool loop must still see it.
        services.AddAccessRuleTestTool(signedIn);
        services.AddSingleton<IUserAccessor>(new UserAccessor(new HttpContextAccessor()));

        using var requestServices = services.BuildServiceProvider();

        requestServices.GetRequiredService<IUserAccessor>().User = new ClaimsPrincipal(signedIn ? new ClaimsIdentity("test") : new ClaimsIdentity());

        var profile = new AIProfile { Type = AIProfileType.Chat };
        var tool = Assert.IsAssignableFrom<AIFunction>(requestServices.GetRequiredKeyedService<AITool>(AccessRuleTestTool.TheName));
        var fakeSession = new FakeRealtimeSession(
        [
            new ResponseOutputItemRealtimeServerMessage(RealtimeServerMessageType.ResponseOutputItemDone)
            {
                Item = new RealtimeConversationItem([new FunctionCallContent("call-1", tool.Name)], id: "item-1"),
            },
        ]);
        var orchestrator = CreateOrchestrator(profile, tool, new FakeRealtimeClient(fakeSession), requestServices);

        using var scope = AIInvocationScope.Begin();

        await using var conversation = await orchestrator.StartAsync(
            new RealtimeOrchestrationRequest { Resource = profile },
            TestContext.Current.CancellationToken);

        await foreach (var _ in conversation.GetEventsAsync(TestContext.Current.CancellationToken))
        {
        }

        Assert.Equal(runs, requestServices.GetRequiredService<AccessRuleTestTool>().CallCount);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("Other", false)]
    [InlineData("Admin", true)]
    public async Task StartAsync_ConfiguresTheSessionWithOnlyTheToolsTheCallerMayUse(string? role, bool getsGuarded)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddAuthorizationCore();
        services.AddSingleton<IUserAccessor>(new UserAccessor(new HttpContextAccessor()));
        services.AddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>();

        using var requestServices = services.BuildServiceProvider();

        requestServices.GetRequiredService<IUserAccessor>().User = role is null
            ? null
            : new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], "test"));

        var profile = new AIProfile { Type = AIProfileType.Chat };
        var tool = new EchoTool();
        var session = new FakeRealtimeSession([]);
        var entries = new List<ToolRegistryEntry>
        {
            new() { Id = tool.Name, Name = tool.Name, Source = ToolRegistryEntrySource.System, AccessSubject = TestAccessSubjects.Open(tool.Name), CreateAsync = _ => ValueTask.FromResult<AITool>(tool) },
            new() { Id = "guarded", Name = "guarded", Source = ToolRegistryEntrySource.Local, AccessSubject = TestAccessSubjects.ForRole("guarded", "Admin"), CreateAsync = _ => ValueTask.FromResult<AITool>(new StubFunction("guarded")) },
        };
        var materializer = new DefaultToolMaterializer(
            requestServices.GetRequiredService<IAIToolAccessGate>(),
            requestServices,
            NullLogger<DefaultToolMaterializer>.Instance,
            requestServices.GetRequiredService<IUserAccessor>());
        var orchestrator = CreateOrchestrator(profile, tool, new FakeRealtimeClient(session), requestServices, registryEntries: entries, toolMaterializer: materializer);

        using var scope = AIInvocationScope.Begin();

        await using var conversation = await orchestrator.StartAsync(
            new RealtimeOrchestrationRequest { Resource = profile },
            TestContext.Current.CancellationToken);

        var sessionTools = session.Options!.Tools!.Select(t => t.Name).ToList();

        Assert.Contains(tool.Name, sessionTools);
        Assert.Equal(getsGuarded, sessionTools.Contains("guarded"));
    }

    [Fact]
    public async Task StartAsync_SetsTheChatSessionAndInteractionOnTheScopeBeforeTheBuild()
    {
        // Profile providers and orchestration handlers that run during the build read the chat from the scope, for
        // example to offer an agent only in a given chat.
        var profile = new AIProfile { Type = AIProfileType.Chat };
        var session = new AIChatSession { SessionId = "session-1" };
        var interaction = new ChatInteraction { ItemId = "interaction-1" };
        AIChatSession? sessionDuringBuild = null;
        object? sessionItemDuringBuild = null;
        ChatInteraction? interactionDuringBuild = null;

        using var requestServices = new ServiceCollection().BuildServiceProvider();
        var orchestrator = CreateOrchestrator(
            profile,
            new EchoTool(),
            new FakeRealtimeClient(new FakeRealtimeSession([])),
            requestServices,
            onBuild: () =>
            {
                var invocation = AIInvocationScope.Current!;
                sessionDuringBuild = invocation.ChatSession;
                sessionItemDuringBuild = invocation.Items.TryGetValue(nameof(AIChatSession), out var item) ? item : null;
                interactionDuringBuild = invocation.ChatInteraction;
            });

        using var scope = AIInvocationScope.Begin();

        await using var conversation = await orchestrator.StartAsync(
            new RealtimeOrchestrationRequest { Resource = profile, ChatSession = session, Interaction = interaction },
            TestContext.Current.CancellationToken);

        Assert.Same(session, sessionDuringBuild);
        Assert.Same(session, sessionItemDuringBuild);
        Assert.Same(interaction, interactionDuringBuild);
        Assert.Equal("ds-1", AIInvocationScope.Current!.DataSourceId);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData("marin", "marin")]
    public async Task StartAsync_SpeaksWithTheChosenVoice_OrLeavesTheProvidersDefault(string? requested, string? expected)
    {
        // A voice name belongs to one provider. The previous fallback, "alloy", is OpenAI's and was sent to every
        // provider when no voice was chosen.
        var profile = new AIProfile { Type = AIProfileType.Chat };
        var fakeSession = new FakeRealtimeSession([]);

        using var requestServices = new ServiceCollection().BuildServiceProvider();
        var orchestrator = CreateOrchestrator(profile, new EchoTool(), new FakeRealtimeClient(fakeSession), requestServices);

        using var scope = AIInvocationScope.Begin();

        await using var conversation = await orchestrator.StartAsync(
            new RealtimeOrchestrationRequest { Resource = profile, Voice = requested },
            TestContext.Current.CancellationToken);

        Assert.Equal(expected, fakeSession.Options?.Voice);
    }

    [Theory]
    [InlineData("test", "speech-model", "speech-model")]
    [InlineData("other-provider", "speech-model", null)]
    public async Task StartAsync_TranscribesTheUserWithTheSpeechToTextDeployment_OnlyFromTheSameProvider(
        string speechToTextProvider,
        string speechToTextModel,
        string? expected)
    {
        // No model name is assumed: the user is transcribed with the deployment the site chose for speech to text.
        // One from another provider is not used, because its model name means nothing to this provider's session.
        var transcription = await StartAndReadTranscriptionAsync(
            new AIDeployment { Name = "stt", ModelName = speechToTextModel, ClientName = speechToTextProvider },
            requestedModel: null);

        Assert.Equal(expected, transcription?.ModelId);
    }

    [Fact]
    public async Task StartAsync_WithNoSpeechToTextDeployment_LeavesTheUserUntranscribed()
        => Assert.Null(await StartAndReadTranscriptionAsync(speechToText: null, requestedModel: null));

    [Fact]
    public async Task StartAsync_TranscribesTheUserWithTheModelTheRequestNames()
    {
        // A host that knows what its sessions carry -- phone audio, say -- picks the speech-to-text model per session.
        var transcription = await StartAndReadTranscriptionAsync(
            new AIDeployment { Name = "stt", ModelName = "speech-model", ClientName = "test" },
            requestedModel: "phone-speech-model");

        Assert.Equal("phone-speech-model", transcription?.ModelId);
    }

    [Fact]
    public async Task StartAsync_WithAnEmptyRequestedModel_LeavesTheUserUntranscribed()
        => Assert.Null(await StartAndReadTranscriptionAsync(
            new AIDeployment { Name = "stt", ModelName = "speech-model", ClientName = "test" },
            requestedModel: string.Empty));

    [Fact]
    public async Task StartAsync_WhenTheSiteDefaultIsFromAnotherProvider_TranscribesWithThisProvidersSpeechToTextDeployment()
    {
        // The site's default speech-to-text deployment serves dictation and is often a dedicated speech service.
        // It must not hide the transcription deployment the realtime deployment's own provider has.
        var transcription = await StartAndReadTranscriptionAsync(
            new AIDeployment { Name = "dictation", ModelName = "dictation-model", ClientName = "other-provider" },
            requestedModel: null,
            providerSpeechToText: [new AIDeployment { Name = "stt", ModelName = "speech-model", ClientName = "test" }]);

        Assert.Equal("speech-model", transcription?.ModelId);
    }

    [Fact]
    public async Task StartAsync_WhenTheSiteDefaultIsFromThisProvider_TranscribesWithTheSiteDefault()
    {
        // The provider's other speech-to-text deployments are only a fallback; the site's choice still comes first.
        var transcription = await StartAndReadTranscriptionAsync(
            new AIDeployment { Name = "stt", ModelName = "speech-model", ClientName = "test" },
            requestedModel: null,
            providerSpeechToText: [new AIDeployment { Name = "other-stt", ModelName = "other-speech-model", ClientName = "test" }]);

        Assert.Equal("speech-model", transcription?.ModelId);
    }

    private static async Task<TranscriptionOptions?> StartAndReadTranscriptionAsync(
        AIDeployment? speechToText,
        string? requestedModel,
        IEnumerable<AIDeployment>? providerSpeechToText = null)
    {
        var profile = new AIProfile { Type = AIProfileType.Chat };
        var fakeSession = new FakeRealtimeSession([]);
        var fakeClient = new FakeRealtimeClient(fakeSession);

        using var requestServices = new ServiceCollection().BuildServiceProvider();
        var orchestrator = CreateOrchestrator(
            profile,
            new EchoTool(),
            fakeClient,
            requestServices,
            speechToText: speechToText,
            providerSpeechToText: providerSpeechToText);

        using var scope = AIInvocationScope.Begin();

        await using var conversation = await orchestrator.StartAsync(
            new RealtimeOrchestrationRequest { Resource = profile, InputTranscriptionModel = requestedModel },
            TestContext.Current.CancellationToken);

        return fakeSession.Options?.TranscriptionOptions;
    }

    [Fact]
    public async Task StartAsync_WithToolsButNoInvocationScope_Throws()
    {
        // Every tool call would come back as "requires an active AI execution context" in plain text, and the
        // model would relay that to the user as not knowing the answer. Fail where the cause is visible.
        var profile = new AIProfile { Type = AIProfileType.Chat };
        var fakeClient = new FakeRealtimeClient(new FakeRealtimeSession([]));

        using var requestServices = new ServiceCollection().BuildServiceProvider();
        var orchestrator = CreateOrchestrator(profile, new EchoTool(), fakeClient, requestServices);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.StartAsync(
            new RealtimeOrchestrationRequest { Resource = profile },
            TestContext.Current.CancellationToken));

        Assert.Contains("AIInvocationScope", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartAsync_WhenGroundingIsAvailable_DefersResponseCreationToTheHost()
    {
        var profile = new AIProfile { Type = AIProfileType.Chat };
        var session = new FakeRealtimeSession([]);
        var grounding = new FakeRealtimeTurnGrounding(available: true);

        // Grounding is driven by the user's transcript, so the site has a speech-to-text deployment on this provider.
        using var requestServices = new ServiceCollection().BuildServiceProvider();
        var orchestrator = CreateOrchestrator(
            profile,
            new EchoTool(),
            new FakeRealtimeClient(session),
            requestServices,
            grounding,
            speechToText: new AIDeployment { Name = "stt", ModelName = "speech-model", ClientName = "test" });

        using var scope = AIInvocationScope.Begin();

        await using var conversation = await orchestrator.StartAsync(
            new RealtimeOrchestrationRequest { Resource = profile },
            TestContext.Current.CancellationToken);

        // The provider must not answer on its own; the host answers once it has retrieved for the turn.
        var turnDetection = Assert.IsType<RealtimeTurnDetectionOverrides>(session.Options!.RawRepresentationFactory!());
        Assert.False(turnDetection.CreateResponse);
        Assert.False(conversation.RespondsAutomatically);

        Assert.True(await conversation.GroundTurnAsync("what is the refund policy", TestContext.Current.CancellationToken));
        Assert.Equal("what is the refund policy", Assert.Single(grounding.Utterances));
    }

    [Fact]
    public async Task StartAsync_WhenGroundingIsUnavailable_LeavesTheProviderAnswering()
    {
        var profile = new AIProfile { Type = AIProfileType.Chat };
        var session = new FakeRealtimeSession([]);

        using var requestServices = new ServiceCollection().BuildServiceProvider();
        var orchestrator = CreateOrchestrator(profile, new EchoTool(), new FakeRealtimeClient(session), requestServices);

        using var scope = AIInvocationScope.Begin();

        await using var conversation = await orchestrator.StartAsync(
            new RealtimeOrchestrationRequest { Resource = profile },
            TestContext.Current.CancellationToken);

        var turnDetection = Assert.IsType<RealtimeTurnDetectionOverrides>(session.Options!.RawRepresentationFactory!());
        Assert.True(turnDetection.CreateResponse);
        Assert.True(conversation.RespondsAutomatically);
    }

    [Fact]
    public async Task StartAsync_WithMoreToolsThanTheThreshold_ScopesThemAndKeepsTheKnowledgeSearch()
    {
        // Every tool sits in the model's context on every turn of a voice session, and selection accuracy falls
        // off as the list grows. Past chat's own threshold the set is trimmed — but never the knowledge search,
        // which the data-source handler marks as must-include.
        var profile = new AIProfile { Type = AIProfileType.Chat };
        var search = new EchoTool();
        var session = new FakeRealtimeSession([]);
        var options = new DefaultOrchestratorOptions();

        var entries = Enumerable.Range(1, options.ScopingThreshold + 10)
            .Select(i => new ToolRegistryEntry { Id = $"mcp:conn:tool_{i}", Name = $"tool_{i}", Description = $"Unrelated capability {i}", Source = ToolRegistryEntrySource.McpServer })
            .Append(new ToolRegistryEntry { Id = search.Name, Name = search.Name, Source = ToolRegistryEntrySource.System })
            .ToList();

        using var requestServices = new ServiceCollection().BuildServiceProvider();
        var orchestrator = CreateOrchestrator(profile, search, new FakeRealtimeClient(session), requestServices, registryEntries: entries);

        using var scope = AIInvocationScope.Begin();

        await using var conversation = await orchestrator.StartAsync(
            new RealtimeOrchestrationRequest
            {
                Resource = profile,
                ConfigureContext = ctx => ctx.MustIncludeTools.Add(search.Name),
            },
            TestContext.Current.CancellationToken);

        var sessionTools = session.Options!.Tools!.OfType<AIFunction>().Select(f => f.Name).ToList();

        Assert.True(sessionTools.Count <= options.InitialToolCount + 1, $"Expected at most {options.InitialToolCount + 1} tools, got {sessionTools.Count}.");
        Assert.True(sessionTools.Count < entries.Count, "The set was not trimmed.");
        Assert.Contains(search.Name, sessionTools);
    }

    [Fact]
    public async Task StartAsync_WithinTheThreshold_PassesEveryToolThrough()
    {
        var profile = new AIProfile { Type = AIProfileType.Chat };
        var tool = new EchoTool();
        var session = new FakeRealtimeSession([]);
        var options = new DefaultOrchestratorOptions();

        var entries = Enumerable.Range(1, options.ScopingThreshold - 1)
            .Select(i => new ToolRegistryEntry { Id = $"t{i}", Name = $"tool_{i}", Source = ToolRegistryEntrySource.Local })
            .Append(new ToolRegistryEntry { Id = tool.Name, Name = tool.Name, Source = ToolRegistryEntrySource.System })
            .ToList();

        using var requestServices = new ServiceCollection().BuildServiceProvider();
        var orchestrator = CreateOrchestrator(profile, tool, new FakeRealtimeClient(session), requestServices, registryEntries: entries);

        using var scope = AIInvocationScope.Begin();

        await using var conversation = await orchestrator.StartAsync(
            new RealtimeOrchestrationRequest { Resource = profile },
            TestContext.Current.CancellationToken);

        Assert.Equal(entries.Count, session.Options!.Tools!.Count);
    }

    [Fact]
    public async Task SwitchResourceAsync_ReplacesTheInstructionsAndToolsOfARunningSession()
    {
        var profile = new AIProfile { Type = AIProfileType.Chat };
        var first = new EchoTool();
        var context = new OrchestrationContext { CompletionContext = new AICompletionContext { SystemMessage = "You are the first agent." } };
        var entries = new List<ToolRegistryEntry> { new() { Id = first.Name, Name = first.Name, Source = ToolRegistryEntrySource.System } };
        var session = new FakeRealtimeSession([]);

        using var requestServices = new ServiceCollection().BuildServiceProvider();
        var orchestrator = CreateOrchestrator(profile, first, new FakeRealtimeClient(session), requestServices, registryEntries: entries, orchestrationContext: context);

        using var scope = AIInvocationScope.Begin();

        await using var conversation = await orchestrator.StartAsync(
            new RealtimeOrchestrationRequest { Resource = profile },
            TestContext.Current.CancellationToken);

        context.CompletionContext!.SystemMessage = "You are the second agent.";
        entries.Clear();
        entries.Add(new ToolRegistryEntry { Id = "second_tool", Name = "second_tool", Source = ToolRegistryEntrySource.Local });

        await orchestrator.SwitchResourceAsync(conversation, new RealtimeOrchestrationRequest { Resource = profile }, TestContext.Current.CancellationToken);

        var update = session.SentMessages.Last(m => m.RawRepresentation is string);
        using var json = JsonDocument.Parse((string)update.RawRepresentation!);
        var sessionNode = json.RootElement.GetProperty("session");
        Assert.Equal("session.update", json.RootElement.GetProperty("type").GetString());
        Assert.Contains("You are the second agent.", sessionNode.GetProperty("instructions").GetString());
        Assert.Equal(["second_tool"], sessionNode.GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        Assert.False(sessionNode.TryGetProperty("audio", out _));
    }

    [Fact]
    public async Task SwitchResourceAsync_MakesTheSessionExecuteTheNewTools()
    {
        var profile = new AIProfile { Type = AIProfileType.Chat };
        var first = new EchoTool();
        var second = new NamedTool("second_tool");
        var entries = new List<ToolRegistryEntry> { new() { Id = first.Name, Name = first.Name, Source = ToolRegistryEntrySource.System } };

        // The provider asks for the new tool, which the session was not opened with.
        var session = new FakeRealtimeSession(
        [
            new ResponseOutputItemRealtimeServerMessage(RealtimeServerMessageType.ResponseOutputItemDone)
            {
                Item = new RealtimeConversationItem(
                    [new FunctionCallContent("call-2", "second_tool", new Dictionary<string, object?>())],
                    id: "item-2"),
            },
        ]);

        using var requestServices = new ServiceCollection().BuildServiceProvider();
        var orchestrator = CreateOrchestrator(profile, first, new FakeRealtimeClient(session), requestServices, registryEntries: entries, extraTool: second);

        using var scope = AIInvocationScope.Begin();

        await using var conversation = await orchestrator.StartAsync(
            new RealtimeOrchestrationRequest { Resource = profile },
            TestContext.Current.CancellationToken);

        entries.Clear();
        entries.Add(new ToolRegistryEntry { Id = "second_tool", Name = "second_tool", Source = ToolRegistryEntrySource.Local });

        await orchestrator.SwitchResourceAsync(conversation, new RealtimeOrchestrationRequest { Resource = profile }, TestContext.Current.CancellationToken);

        await foreach (var _ in conversation.GetEventsAsync(TestContext.Current.CancellationToken))
        {
        }

        Assert.True(second.Invoked);
    }

    [Fact]
    public async Task SwitchResourceAsync_ForAConversationThatCannotBeUpdated_Throws()
    {
        var profile = new AIProfile { Type = AIProfileType.Chat };

        using var requestServices = new ServiceCollection().BuildServiceProvider();
        var orchestrator = CreateOrchestrator(profile, new EchoTool(), new FakeRealtimeClient(new FakeRealtimeSession([])), requestServices);

        using var scope = AIInvocationScope.Begin();

        await Assert.ThrowsAsync<NotSupportedException>(() => orchestrator.SwitchResourceAsync(
            new Mock<IRealtimeConversation>().Object,
            new RealtimeOrchestrationRequest { Resource = profile },
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StartAsync_WithAVoiceTheDeploymentDoesNotOffer_OpensWithTheProvidersDefaultVoice()
    {
        // Live, an OpenAI realtime call was handed an ElevenLabs voice its profile had kept. OpenAI refused the whole
        // set-up over it, and the session ran with neither its instructions nor its tools.
        var fakeSession = await StartWithVoiceAsync("EXAVITQu4vr4xnSDxMaL", "alloy", "marin");

        Assert.NotNull(fakeSession.Options);
        Assert.Null(fakeSession.Options!.Voice);

        // The rest of the set-up is untouched: the session keeps its instructions.
        Assert.Contains("You are a helpful realtime assistant.", fakeSession.Options.Instructions, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartAsync_WithOneOfTheDeploymentsVoices_OpensWithIt()
    {
        var fakeSession = await StartWithVoiceAsync(" marin ", "alloy", "marin");

        Assert.Equal("marin", fakeSession.Options?.Voice);
    }

    [Fact]
    public async Task StartAsync_WhenTheDeploymentListsNoVoices_KeepsTheVoice()
    {
        // Nothing to check against: the voice may well be one the provider has.
        var fakeSession = await StartWithVoiceAsync("custom-voice");

        Assert.Equal("custom-voice", fakeSession.Options?.Voice);
    }

    private static async Task<FakeRealtimeSession> StartWithVoiceAsync(string voice, params string[] offered)
    {
        var profile = new AIProfile { Type = AIProfileType.Chat };
        var fakeSession = new FakeRealtimeSession([]);
        var voiceResolver = new Mock<IRealtimeVoiceResolver>();
        voiceResolver
            .Setup(resolver => resolver.GetVoicesAsync(It.IsAny<AIDeployment>()))
            .ReturnsAsync(offered.Select(id => new SpeechVoice { Id = id, Name = id }).ToArray());

        using var requestServices = new ServiceCollection().BuildServiceProvider();
        var orchestrator = CreateOrchestrator(profile, new EchoTool(), new FakeRealtimeClient(fakeSession), requestServices, voiceResolver: voiceResolver.Object);

        using var scope = AIInvocationScope.Begin();

        await using var conversation = await orchestrator.StartAsync(
            new RealtimeOrchestrationRequest { Resource = profile, Voice = voice },
            TestContext.Current.CancellationToken);

        return fakeSession;
    }

    private sealed class NamedTool(string name) : AIFunction
    {
        public bool Invoked { get; private set; }

        public override string Name => name;

        public override string Description => "named";

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            Invoked = true;

            return new("ok");
        }
    }

    /// <summary>
    /// A function that exists only to be counted.
    /// </summary>
    private sealed class StubFunction : AIFunction
    {
        public StubFunction(string name) => Name = name;

        public override string Name { get; }

        public override string Description => "stub";

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
            => new("ok");
    }

    private static DefaultRealtimeOrchestrator CreateOrchestrator(
        AIProfile profile,
        AIFunction tool,
        IRealtimeClient client,
        IServiceProvider requestServices,
        IRealtimeTurnGrounding? grounding = null,
        IReadOnlyList<ToolRegistryEntry>? registryEntries = null,
        AIDeployment? speechToText = null,
        IEnumerable<AIDeployment>? providerSpeechToText = null,
        Action? onBuild = null,
        OrchestrationContext? orchestrationContext = null,
        AIFunction? extraTool = null,
        IRealtimeVoiceResolver? voiceResolver = null,
        IToolMaterializer? toolMaterializer = null)
    {
        var context = orchestrationContext ?? new OrchestrationContext
        {
            CompletionContext = new AICompletionContext
            {
                SystemMessage = "You are a helpful realtime assistant.",
                DataSourceId = "ds-1",
            },
        };

        var contextBuilder = new FakeContextBuilder(context, onBuild);

        var capabilityService = new Mock<IAIDeploymentCapabilityService>();

        // The orchestrator resolves its deployment through the realtime slot rather than reading the site
        // settings directly, so the whole chain lives in one place.
        var deploymentManager = new Mock<IAIDeploymentManager>();
        deploymentManager
            .Setup(m => m.ResolveSlotAsync(
                AIDeploymentSlotNames.Realtime,
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AIDeployment { Name = "rt", ModelName = "gpt-realtime", ClientName = "test" });
        deploymentManager
            .Setup(m => m.ResolveSlotAsync(
                AIDeploymentSlotNames.SpeechToText,
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(speechToText!);
        deploymentManager
            .Setup(m => m.GetAllBySlotAsync(AIDeploymentSlotNames.SpeechToText, "test", It.IsAny<CancellationToken>()))
            .ReturnsAsync(providerSpeechToText ?? []);

        var clientFactory = new Mock<IAIClientFactory>();
        clientFactory
            .Setup(f => f.CreateRealtimeClientAsync(It.IsAny<AIDeployment>()))
            .Returns(new ValueTask<IRealtimeClient>(client));

        var toolRegistry = new Mock<IToolRegistry>();
        toolRegistry
            .Setup(r => r.GetAllAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(registryEntries ?? [new ToolRegistryEntry { Id = tool.Name, Name = tool.Name, Source = ToolRegistryEntrySource.System }]);

        // Materialize one stub function per entry so the session's tool count mirrors what scoping let through.
        var materializer = new Mock<IToolMaterializer>();
        materializer
            .Setup(m => m.MaterializeAsync(It.IsAny<IReadOnlyList<ToolRegistryEntry>>(), It.IsAny<ToolMaterializationOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<ToolRegistryEntry> entries, ToolMaterializationOptions _, CancellationToken _) =>
                new ToolMaterializationResult
                {
                    Tools = entries.Select(entry => entry.Name == tool.Name ? tool : entry.Name == extraTool?.Name ? extraTool : (AITool)new StubFunction(entry.Name)).ToList(),
                });

        return new DefaultRealtimeOrchestrator(
            contextBuilder,
            capabilityService.Object,
            deploymentManager.Object,
            clientFactory.Object,
            toolRegistry.Object,
            toolMaterializer ?? materializer.Object,
            new DefaultRealtimeSessionConfigurator(),
            grounding ?? UngroundedTurnGrounding.Instance,
            new ToolRelevanceScoper(new LuceneTextTokenizer(), new DefaultOrchestratorOptions()),
            voiceResolver ?? Mock.Of<IRealtimeVoiceResolver>(),
            requestServices,
            NullLoggerFactory.Instance,
            NullLogger<DefaultRealtimeOrchestrator>.Instance);
    }

    private static IEnumerable<AIContent> ExtractContents(RealtimeClientMessage message)
    {
        return message switch
        {
            CreateConversationItemRealtimeClientMessage create => create.Item?.Contents ?? [],
            CreateResponseRealtimeClientMessage response => response.Items?.SelectMany(item => item.Contents ?? []) ?? [],
            _ => [],
        };
    }

    private sealed class FakeContextBuilder : IOrchestrationContextBuilder
    {
        private readonly OrchestrationContext _context;
        private readonly Action? _onBuild;

        public FakeContextBuilder(OrchestrationContext context, Action? onBuild)
        {
            _context = context;
            _onBuild = onBuild;
        }

        public ValueTask<OrchestrationContext> BuildAsync(object resource, Action<OrchestrationContext>? configure = null, CancellationToken cancellationToken = default)
        {
            // Mirror the real builder: run the caller configuration, and set the tool execution context on
            // the ambient scope the way AIToolExecutionContextOrchestrationHandler does.
            _onBuild?.Invoke();
            configure?.Invoke(_context);

            if (AIInvocationScope.Current is { } invocation)
            {
                invocation.ToolExecutionContext ??= new AIToolExecutionContext(resource);
            }

            return ValueTask.FromResult(_context);
        }
    }

    private sealed class EchoTool : AIFunction
    {
        public bool Invoked { get; private set; }

        public bool ScopeWasPresent { get; private set; }

        public string? CapturedDataSourceId { get; private set; }

        public IServiceProvider? CapturedServices { get; private set; }

        public override string Name => "echo_tool";

        public override string Description => "Echoes the query back.";

        public override JsonElement JsonSchema => JsonSerializer.Deserialize<JsonElement>(
            """{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}""");

        protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            Invoked = true;
            CapturedServices = arguments.Services;

            var scope = AIInvocationScope.Current;
            ScopeWasPresent = scope is not null;
            CapturedDataSourceId = scope?.DataSourceId;

            return new ValueTask<object?>("TOOL_RESULT");
        }
    }

    private sealed class FakeRealtimeClient : IRealtimeClient
    {
        private readonly FakeRealtimeSession _session;

        public FakeRealtimeClient(FakeRealtimeSession session)
        {
            _session = session;
        }

        public Task<IRealtimeClientSession> CreateSessionAsync(RealtimeSessionOptions? options = null, CancellationToken cancellationToken = default)
        {
            _session.Configure(options);

            return Task.FromResult<IRealtimeClientSession>(_session);
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }

    private sealed class FakeRealtimeSession : IRealtimeClientSession
    {
        private readonly IReadOnlyList<RealtimeServerMessage> _script;

        public FakeRealtimeSession(IReadOnlyList<RealtimeServerMessage> script)
        {
            _script = script;
        }

        public List<RealtimeClientMessage> SentMessages { get; } = [];

        public RealtimeSessionOptions? Options { get; private set; }

        public void Configure(RealtimeSessionOptions? options) => Options = options;

        public Task SendAsync(RealtimeClientMessage message, CancellationToken cancellationToken = default)
        {
            SentMessages.Add(message);

            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<RealtimeServerMessage> GetStreamingResponseAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var message in _script)
            {
                cancellationToken.ThrowIfCancellationRequested();

                yield return message;

                await Task.Yield();
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
