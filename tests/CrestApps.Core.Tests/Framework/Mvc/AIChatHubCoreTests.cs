using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using System.Threading.Channels;
using CrestApps.Core.AI;
using CrestApps.Core.AI.AGUI;
using CrestApps.Core.AI.Chat;
using CrestApps.Core.AI.Chat.AGUI;
using CrestApps.Core.AI.Chat.Hubs;
using CrestApps.Core.AI.Chat.Models;
using CrestApps.Core.AI.Clients;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Exceptions;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.ResponseHandling;
using CrestApps.Core.AI.Security;
using CrestApps.Core.Services;
using CrestApps.Core.Tests.Support;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CrestApps.Core.Tests.Framework.Mvc;

public sealed class AIChatHubCoreTests
{
    [Theory]
    [InlineData("user-1", null, "user-1", null, true)]
    [InlineData("user-1", null, "user-2", null, false)]
    [InlineData("user-1", null, null, "visitor-1", false)]
    [InlineData(null, "visitor-1", null, "visitor-1", true)]
    [InlineData(null, "visitor-1", null, "visitor-2", false)]
    [InlineData(null, "visitor-1", "user-1", "visitor-2", false)]
    [InlineData(null, null, "user-1", "visitor-1", false)]
    public async Task AuthorizeSessionAsync_OnlyTheOwnerCanAccessASession(
        string sessionUserId,
        string sessionClientId,
        string callerUserId,
        string callerVisitorId,
        bool expected)
    {
        var visitorResolver = new Mock<IAIVisitorIdentityResolver>();
        visitorResolver.Setup(resolver => resolver.Resolve()).Returns(new AIVisitorIdentity { VisitorId = callerVisitorId });
        var services = new ServiceCollection()
            .AddSingleton(visitorResolver.Object)
            .BuildServiceProvider();
        var hub = new TestAIChatHub(services)
        {
            Context = CreateCallerContext(callerUserId),
        };

        var authorized = await hub.AuthorizeSessionForTestAsync(
            services,
            new AIChatSession { SessionId = "session-1", UserId = sessionUserId, ClientId = sessionClientId });

        Assert.Equal(expected, authorized);
    }

    [Fact]
    public async Task LoadSession_ForAnotherUsersSession_ReportsNotFoundAndSendsNoTranscript()
    {
        var chatSession = new AIChatSession { SessionId = "session-1", ProfileId = "profile-1", UserId = "owner" };
        var sessionManager = new Mock<IAIChatSessionManager>();
        sessionManager.Setup(manager => manager.FindAsync("session-1", It.IsAny<CancellationToken>())).ReturnsAsync(chatSession);
        var profileManager = new Mock<IAIProfileManager>();
        profileManager
            .Setup(manager => manager.FindByIdAsync("profile-1", It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<AIProfile>(new AIProfile { ItemId = "profile-1" }));
        var promptStore = new Mock<IAIChatSessionPromptStore>();
        var services = new ServiceCollection()
            .AddSingleton(sessionManager.Object)
            .AddSingleton(profileManager.Object)
            .AddSingleton(promptStore.Object)
            .BuildServiceProvider();
        var client = new Mock<IAIChatHubClient>();
        var clients = new Mock<IHubCallerClients<IAIChatHubClient>>();
        clients.SetupGet(c => c.Caller).Returns(client.Object);
        var hub = new TestAIChatHub(services)
        {
            Context = CreateCallerContext("intruder"),
            Clients = clients.Object,
            Groups = Mock.Of<IGroupManager>(),
        };

        await hub.LoadSession("session-1");

        client.Verify(c => c.ReceiveError(It.IsAny<string>()), Times.Once);
        client.Verify(c => c.LoadSession(It.IsAny<object>()), Times.Never);
        promptStore.Verify(store => store.GetPromptsAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public void ResolveVisitorIdentity_IsAvailableToDerivedHubs()
    {
        var resolver = new Mock<IAIVisitorIdentityResolver>();
        resolver.Setup(r => r.Resolve()).Returns(new AIVisitorIdentity { VisitorId = "visitor-1" });
        var services = new ServiceCollection().AddSingleton(resolver.Object).BuildServiceProvider();

        Assert.Equal("visitor-1", TestAIChatHub.ResolveVisitorIdentityForTest(services).VisitorId);
    }

    [Fact]
    public async Task EvaluateMessageRateLimitAsync_WhenThrottled_ReturnsARateLimitBlock()
    {
        var limiter = new Mock<IChatRateLimiter>();
        limiter
            .Setup(l => l.EvaluateAsync(It.IsAny<PromptSecurityContext>(), It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<RateLimitResult>(RateLimitResult.Throttled(7, 5, 5)));
        var services = new ServiceCollection().AddSingleton(limiter.Object).BuildServiceProvider();
        var hub = new TestAIChatHub(services)
        {
            Context = CreateCallerContext("user-1"),
        };

        var result = await hub.EvaluateMessageRateLimitForTestAsync(services, new AIProfile { ItemId = "profile-1" }, "session-1");

        Assert.True(result.IsBlocked);
        Assert.Equal(PromptSecurityResult.RateLimitDetectionRule, result.DetectionRule);
    }

    [Fact]
    public async Task SynthesizeSpeech_WithTextOverTheCap_IsRefusedBeforeAnythingIsLoaded()
    {
        var profileManager = new Mock<IAIProfileManager>();
        var (hub, client) = CreateSpeechHub(profileManager, new AIProfile { ItemId = "profile-1" });

        await hub.SynthesizeSpeech("profile-1", "session-1", new string('a', 10_001));

        client.Verify(c => c.ReceiveError("The text is too long to read aloud."), Times.Once);
        profileManager.Verify(m => m.FindByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SynthesizeSpeech_ForAProfileThatNeverSpeaks_IsRefusedBeforeTheLimitOrAProvider()
    {
        var profileManager = new Mock<IAIProfileManager>();
        var limiter = new Mock<IChatRateLimiter>();
        var (hub, client) = CreateSpeechHub(profileManager, new AIProfile { ItemId = "profile-1" }, limiter);

        await hub.SynthesizeSpeech("profile-1", "session-1", "hello");

        client.Verify(c => c.ReceiveError("Text-to-speech is not enabled for this profile."), Times.Once);
        limiter.Verify(l => l.EvaluateAsync(It.IsAny<PromptSecurityContext>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(0, hub.DeploymentSettingsCalls);
    }

    [Theory]
    [InlineData(true, ChatMode.TextInput)]
    [InlineData(false, ChatMode.Conversation)]
    public async Task SynthesizeSpeech_ForAProfileThatSpeaks_GoesOnToTheLimitAndTheDeployment(bool playback, ChatMode chatMode)
    {
        var profile = new AIProfile { ItemId = "profile-1" };
        profile.AlterSettings<ChatModeProfileSettings>(settings =>
        {
            settings.EnableTextToSpeechPlayback = playback;
            settings.ChatMode = chatMode;
        });
        var limiter = new Mock<IChatRateLimiter>();
        limiter
            .Setup(l => l.EvaluateAsync(It.IsAny<PromptSecurityContext>(), It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<RateLimitResult>(RateLimitResult.Allowed));
        var (hub, client) = CreateSpeechHub(new Mock<IAIProfileManager>(), profile, limiter);

        await hub.SynthesizeSpeech("profile-1", "session-1", new string('a', 10_000));

        client.Verify(c => c.ReceiveError("Text-to-speech is not enabled for this profile."), Times.Never);
        client.Verify(c => c.ReceiveError("The text is too long to read aloud."), Times.Never);
        limiter.Verify(l => l.EvaluateAsync(It.IsAny<PromptSecurityContext>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(1, hub.DeploymentSettingsCalls);

        // No text-to-speech deployment is configured in the test, so the call stops there.
        client.Verify(c => c.ReceiveError("No text-to-speech deployment is configured."), Times.Once);
    }

    private static (TestAIChatHub Hub, Mock<IAIChatHubClient> Client) CreateSpeechHub(
        Mock<IAIProfileManager> profileManager,
        AIProfile profile,
        Mock<IChatRateLimiter> limiter = null)
    {
        profileManager
            .Setup(manager => manager.FindByIdAsync(profile.ItemId, It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<AIProfile>(profile));
        var collection = new ServiceCollection()
            .AddSingleton(profileManager.Object)
            .AddSingleton(Mock.Of<IAIDeploymentManager>())
            .AddSingleton(Mock.Of<IAIClientFactory>());

        if (limiter is not null)
        {
            collection.AddSingleton(limiter.Object);
        }

        var services = collection.BuildServiceProvider();
        var client = new Mock<IAIChatHubClient>();
        var clients = new Mock<IHubCallerClients<IAIChatHubClient>>();
        clients.SetupGet(c => c.Caller).Returns(client.Object);
        var hub = new TestAIChatHub(services)
        {
            Context = CreateCallerContext("user-1"),
            Clients = clients.Object,
        };

        return (hub, client);
    }

    [Fact]
    public async Task EvaluateMessageRateLimitAsync_WithoutALimiter_AllowsTheMessage()
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var hub = new TestAIChatHub(services)
        {
            Context = CreateCallerContext("user-1"),
        };

        var result = await hub.EvaluateMessageRateLimitForTestAsync(services, new AIProfile { ItemId = "profile-1" }, "session-1");

        Assert.False(result.IsBlocked);
    }

    [Fact]
    public async Task HandleSendMessageAsync_ForATemplatePrompt_AuthorizesTheParentProfileBeforeGenerating()
    {
        var template = new AIProfile { ItemId = "template-1", Type = AIProfileType.TemplatePrompt };
        var parent = new AIProfile { ItemId = "parent-1", Type = AIProfileType.Chat };
        var hub = CreateTemplateHub(template, parent, ["template-1"], out var client, out var services);
        var channel = Channel.CreateUnbounded<CompletionPartialMessage>();

        await hub.HandleSendMessageForTestAsync(channel.Writer, services, "template-1", null, null, "parent-1");

        client.Verify(c => c.ReceiveError("You are not authorized to interact with the given profile."), Times.Once);
        Assert.Equal(0, hub.GeneratedPromptCalls);
    }

    [Fact]
    public async Task HandleSendMessageAsync_ForATemplatePrompt_StopsWhenTheMessageRateLimitIsExceeded()
    {
        var template = new AIProfile { ItemId = "template-1", Type = AIProfileType.TemplatePrompt };
        var parent = new AIProfile { ItemId = "parent-1", Type = AIProfileType.Chat };
        var hub = CreateTemplateHub(template, parent, ["template-1", "parent-1"], out var client, out var services, throttle: true);
        var channel = Channel.CreateUnbounded<CompletionPartialMessage>();

        await hub.HandleSendMessageForTestAsync(channel.Writer, services, "template-1", null, null, "parent-1");

        client.Verify(c => c.ReceiveError(It.Is<string>(m => m.Contains("Rate limit"))), Times.Once);
        Assert.Equal(0, hub.GeneratedPromptCalls);
    }

    [Fact]
    public async Task HandleSendMessageAsync_ForAnAuthorizedTemplatePrompt_GeneratesThePrompt()
    {
        var template = new AIProfile { ItemId = "template-1", Type = AIProfileType.TemplatePrompt };
        var parent = new AIProfile { ItemId = "parent-1", Type = AIProfileType.Chat };
        var hub = CreateTemplateHub(template, parent, ["template-1", "parent-1"], out _, out var services);
        var channel = Channel.CreateUnbounded<CompletionPartialMessage>();

        await hub.HandleSendMessageForTestAsync(channel.Writer, services, "template-1", null, null, "parent-1");

        Assert.Equal(1, hub.GeneratedPromptCalls);
        Assert.Same(parent, hub.GeneratedPromptParent);
    }

    [Fact]
    public async Task HandleSendMessageAsync_ForATemplatePrompt_RequiresASessionProfile()
    {
        var template = new AIProfile { ItemId = "template-1", Type = AIProfileType.TemplatePrompt };
        var parent = new AIProfile { ItemId = "parent-1", Type = AIProfileType.Chat };
        var hub = CreateTemplateHub(template, parent, ["template-1", "parent-1"], out var client, out var services);
        var channel = Channel.CreateUnbounded<CompletionPartialMessage>();

        await hub.HandleSendMessageForTestAsync(channel.Writer, services, "template-1", null, null, sessionProfileId: null);

        client.Verify(c => c.ReceiveError("sessionProfileId is required."), Times.Once);
        Assert.Equal(0, hub.GeneratedPromptCalls);
    }

    [Fact]
    public async Task HandleSendMessageAsync_ForATemplatePrompt_NeverUsesTheTemplateItselfAsTheSessionProfile()
    {
        var template = new AIProfile { ItemId = "template-1", Type = AIProfileType.TemplatePrompt };
        var parent = new AIProfile { ItemId = "parent-1", Type = AIProfileType.Chat };
        var hub = CreateTemplateHub(template, parent, ["template-1", "parent-1"], out var client, out var services);
        var channel = Channel.CreateUnbounded<CompletionPartialMessage>();

        await hub.HandleSendMessageForTestAsync(channel.Writer, services, "template-1", null, null, sessionProfileId: "template-1");

        client.Verify(c => c.ReceiveError("Only chat profiles can start chat sessions."), Times.Once);
        Assert.Equal(0, hub.GeneratedPromptCalls);
    }

    [Fact]
    public async Task HandleSendMessageAsync_ForATemplatePrompt_RequiresAChatSessionProfile()
    {
        var template = new AIProfile { ItemId = "template-1", Type = AIProfileType.TemplatePrompt };
        var parent = new AIProfile { ItemId = "parent-1", Type = AIProfileType.Utility };
        var hub = CreateTemplateHub(template, parent, ["template-1", "parent-1"], out var client, out var services);
        var channel = Channel.CreateUnbounded<CompletionPartialMessage>();

        await hub.HandleSendMessageForTestAsync(channel.Writer, services, "template-1", null, null, "parent-1");

        client.Verify(c => c.ReceiveError("Only chat profiles can start chat sessions."), Times.Once);
        Assert.Equal(0, hub.GeneratedPromptCalls);
    }

    [Fact]
    public async Task HandleSendMessageAsync_ForATemplatePrompt_WhenOnlyTheSessionProfileIsAuthorized_Stops()
    {
        // The template is not the caller to use even though the profile it would run in is.
        var template = new AIProfile { ItemId = "template-1", Type = AIProfileType.TemplatePrompt };
        var parent = new AIProfile { ItemId = "parent-1", Type = AIProfileType.Chat };
        var hub = CreateTemplateHub(template, parent, ["parent-1"], out var client, out var services);
        var channel = Channel.CreateUnbounded<CompletionPartialMessage>();

        await hub.HandleSendMessageForTestAsync(channel.Writer, services, "template-1", null, null, "parent-1");

        client.Verify(c => c.ReceiveError("You are not authorized to interact with the given profile."), Times.Once);
        Assert.Equal(0, hub.GeneratedPromptCalls);
    }

    [Fact]
    public async Task HandleSendMessageAsync_ForATemplatePrompt_AnswersAnUnknownAndAForbiddenSessionProfileTheSameWay()
    {
        var template = new AIProfile { ItemId = "template-1", Type = AIProfileType.TemplatePrompt };
        var parent = new AIProfile { ItemId = "parent-1", Type = AIProfileType.Chat };
        var hub = CreateTemplateHub(template, parent, ["template-1"], out var client, out var services);
        var channel = Channel.CreateUnbounded<CompletionPartialMessage>();

        await hub.HandleSendMessageForTestAsync(channel.Writer, services, "template-1", null, null, "parent-1");
        await hub.HandleSendMessageForTestAsync(Channel.CreateUnbounded<CompletionPartialMessage>().Writer, services, "template-1", null, null, "does-not-exist");

        // A caller probing ids cannot tell which ones exist.
        client.Verify(c => c.ReceiveError("You are not authorized to interact with the given profile."), Times.Exactly(2));
    }

    [Fact]
    public async Task HandleSendMessageAsync_ForABlankChatPrompt_IsStillRateLimited()
    {
        var chat = new AIProfile { ItemId = "chat-1", Type = AIProfileType.Chat };
        var hub = CreateTemplateHub(chat, chat, ["chat-1"], out var client, out var services, throttle: true, skipChatPrompt: true);
        var channel = Channel.CreateUnbounded<CompletionPartialMessage>();

        await hub.HandleSendMessageForTestAsync(channel.Writer, services, "chat-1", prompt: "   ", sessionId: "session-1", sessionProfileId: null);

        client.Verify(c => c.ReceiveError(It.Is<string>(m => m.Contains("Rate limit"))), Times.Once);
        Assert.Equal(0, hub.ChatPromptCalls);
    }

    [Fact]
    public async Task HandleSendMessageAsync_ForABlankChatPrompt_WithinTheLimit_StillRunsTheTurn()
    {
        var chat = new AIProfile { ItemId = "chat-1", Type = AIProfileType.Chat };
        var hub = CreateTemplateHub(chat, chat, ["chat-1"], out _, out var services, skipChatPrompt: true);
        var channel = Channel.CreateUnbounded<CompletionPartialMessage>();

        await hub.HandleSendMessageForTestAsync(channel.Writer, services, "chat-1", prompt: "", sessionId: "session-1", sessionProfileId: null);

        Assert.Equal(1, hub.ChatPromptCalls);
    }

    [Fact]
    public async Task ProcessGeneratedPromptAsync_ReportsTheSessionTheAnswerWasSavedIn()
    {
        var template = new AIProfile { ItemId = "template-1", Type = AIProfileType.TemplatePrompt, PromptTemplate = "Write something" };
        var parent = new AIProfile { ItemId = "parent-1", Type = AIProfileType.Chat };
        var hub = CreateTemplateHub(template, parent, ["template-1", "parent-1"], out _, out var services, useBaseGeneratedPrompt: true, configure: ConfigureGeneration(["Hel", "lo"]));
        var channel = Channel.CreateUnbounded<CompletionPartialMessage>();

        // A first message: the caller sends no session id, and the session is made here.
        await hub.HandleSendMessageForTestAsync(channel.Writer, services, "template-1", null, sessionId: null, "parent-1");

        var messages = new List<CompletionPartialMessage>();
        await foreach (var message in channel.Reader.ReadAllAsync(TestContext.Current.CancellationToken))
        {
            messages.Add(message);
        }

        Assert.Equal(2, messages.Count);
        Assert.All(messages, message => Assert.Equal("new-session", message.SessionId));
        Assert.Equal("Hello", string.Concat(messages.Select(m => m.Content)));
    }

    [Fact]
    public async Task ProcessGeneratedPromptAsync_OnAnAGUIRun_StreamsEachChunkAsText()
    {
        var template = new AIProfile { ItemId = "template-1", Type = AIProfileType.TemplatePrompt, PromptTemplate = "Write something" };
        var parent = new AIProfile { ItemId = "parent-1", Type = AIProfileType.Chat };
        var hub = CreateTemplateHub(template, parent, ["template-1", "parent-1"], out _, out var services, useBaseGeneratedPrompt: true, configure: ConfigureGeneration(["Hel", "lo", " there"]));
        var events = new List<AGUI.Abstractions.BaseEvent>();
        var turn = CreateAGUITurn(events);

        await hub.HandleSendMessageForTestAsync(turn, services, "template-1", null, sessionId: null, "parent-1");

        // Each chunk is its own piece of the one message. A second write for a message that already has text is how the
        // chat replaces a message, and the client would then show only the last chunk.
        var deltas = events.OfType<AGUI.Abstractions.TextMessageContentEvent>().Select(e => e.Delta).ToList();
        Assert.Equal(["Hel", "lo", " there"], deltas);
        Assert.DoesNotContain(events, e => e is AGUI.Abstractions.CustomEvent custom && custom.Name == AGUIChatTurn.MessageReplacedEventName);
    }

    [Fact]
    public async Task ProcessUtilityAsync_OnAnAGUIRun_StreamsEachChunkAsText()
    {
        var utility = new AIProfile { ItemId = "utility-1", Type = AIProfileType.Utility };
        var hub = CreateTemplateHub(utility, utility, ["utility-1"], out _, out var services, configure: ConfigureGeneration(["Test", "ing", "."]));
        var events = new List<AGUI.Abstractions.BaseEvent>();
        var turn = CreateAGUITurn(events);

        await hub.ProcessUtilityForTestAsync(turn, services, utility, "testing");

        // Each chunk is its own piece of the one message. A second write for a message that already has text is how the
        // chat replaces a message, and the client would then show only the last chunk ("." instead of "Testing.").
        var deltas = events.OfType<AGUI.Abstractions.TextMessageContentEvent>().Select(e => e.Delta).ToList();
        Assert.Equal(["Test", "ing", "."], deltas);
        Assert.DoesNotContain(events, e => e is AGUI.Abstractions.CustomEvent custom && custom.Name == AGUIChatTurn.MessageReplacedEventName);
    }

    [Fact]
    public async Task ProcessUtilityAsync_OnAChannel_WritesEachChunkAsAPartialMessage()
    {
        var utility = new AIProfile { ItemId = "utility-1", Type = AIProfileType.Utility };
        var hub = CreateTemplateHub(utility, utility, ["utility-1"], out _, out var services, configure: ConfigureGeneration(["Test", "ing", "."]));
        var channel = Channel.CreateUnbounded<CompletionPartialMessage>();

        await hub.ProcessUtilityForTestAsync(channel.Writer, services, utility, "testing");
        channel.Writer.Complete();

        var messages = new List<CompletionPartialMessage>();
        await foreach (var message in channel.Reader.ReadAllAsync(TestContext.Current.CancellationToken))
        {
            messages.Add(message);
        }

        Assert.Equal("Testing.", string.Concat(messages.Select(m => m.Content)));
        Assert.Single(messages.Select(m => m.MessageId).Distinct());
    }

    private static Action<IServiceCollection> ConfigureGeneration(string[] chunks)
    {
        return collection =>
        {
            var sessionManager = new Mock<IAIChatSessionManager>();
            sessionManager
                .Setup(m => m.NewAsync(It.IsAny<AIProfile>(), It.IsAny<NewAIChatSessionContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new AIChatSession { SessionId = "new-session", ProfileId = "parent-1" });
            var templateEngine = new Mock<CrestApps.Core.Templates.Rendering.ITemplateEngine>();
            templateEngine
                .Setup(e => e.RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync("rendered prompt");
            var contextBuilder = new Mock<CrestApps.Core.AI.Completions.IAICompletionContextBuilder>();
            contextBuilder
                .Setup(b => b.BuildAsync(It.IsAny<object>(), It.IsAny<Action<AICompletionContext>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new AICompletionContext());
            var deployments = new Mock<CrestApps.Core.AI.Deployments.IAIDeploymentManager>();
            deployments
                .Setup(m => m.ResolveSlotAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<AIDeployment>(new AIDeployment { Name = "chat" }));
            var completions = new Mock<CrestApps.Core.AI.Completions.IAICompletionService>();
            completions
                .Setup(s => s.CompleteStreamingAsync(It.IsAny<AIDeployment>(), It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>()))
                .Returns(() => ToAsyncEnumerable(chunks));

            collection.AddSingleton(sessionManager.Object);
            collection.AddSingleton(Mock.Of<IAIChatSessionPromptStore>());
            collection.AddSingleton(templateEngine.Object);
            collection.AddSingleton(contextBuilder.Object);
            collection.AddSingleton(deployments.Object);
            collection.AddSingleton(completions.Object);
            collection.AddSingleton(Mock.Of<IStoreCommitter>());
        };
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ToAsyncEnumerable(string[] chunks)
    {
        foreach (var chunk in chunks)
        {
            await Task.Yield();

            yield return new ChatResponseUpdate(ChatRole.Assistant, chunk);
        }
    }

    private static AGUIChatTurn CreateAGUITurn(List<AGUI.Abstractions.BaseEvent> events)
    {
        var request = AGUIRunRequest.From(AGUIJson.DeserializeInput(System.Text.Json.JsonElement.Parse(
            "{ \"threadId\": \"\", \"runId\": \"r\", \"messages\": [], \"tools\": [], \"context\": [], \"forwardedProps\": {} }")));
        var writer = new AGUIRunEventWriter(request.ThreadId, request.RunId, (evt, _) =>
        {
            events.Add(evt);

            return ValueTask.CompletedTask;
        });

        return new AGUIChatTurn(request, writer);
    }

    private static TestAIChatHub CreateTemplateHub(
        AIProfile template,
        AIProfile parent,
        string[] authorizedProfileIds,
        out Mock<IAIChatHubClient> client,
        out IServiceProvider services,
        bool throttle = false,
        bool useBaseGeneratedPrompt = false,
        bool skipChatPrompt = false,
        Action<IServiceCollection> configure = null)
    {
        var profileManager = new Mock<IAIProfileManager>();
        profileManager
            .Setup(m => m.FindByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string id, CancellationToken _) => new ValueTask<AIProfile>(id == template.ItemId ? template : id == parent.ItemId ? parent : null));
        var limiter = new Mock<IChatRateLimiter>();
        limiter
            .Setup(l => l.EvaluateAsync(It.IsAny<PromptSecurityContext>(), It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<RateLimitResult>(throttle ? RateLimitResult.Throttled(7, 5, 5) : RateLimitResult.Allowed));
        var collection = new ServiceCollection()
            .AddSingleton(profileManager.Object)
            .AddSingleton(limiter.Object);
        configure?.Invoke(collection);
        services = collection.BuildServiceProvider();
        client = new Mock<IAIChatHubClient>();
        var clients = new Mock<IHubCallerClients<IAIChatHubClient>>();
        clients.SetupGet(c => c.Caller).Returns(client.Object);

        return new TestAIChatHub(services)
        {
            Context = CreateCallerContext("user-1"),
            Clients = clients.Object,
            Groups = Mock.Of<IGroupManager>(),
            AuthorizedProfileIds = new HashSet<string>(authorizedProfileIds),
            UseBaseGeneratedPrompt = useBaseGeneratedPrompt,
            SkipChatPrompt = skipChatPrompt,
        };
    }

    private static HubCallerContext CreateCallerContext(string userId)
    {
        var context = new Mock<HubCallerContext>();
        context.SetupGet(c => c.ConnectionId).Returns("connection");
        context.SetupGet(c => c.User).Returns(string.IsNullOrEmpty(userId)
            ? new ClaimsPrincipal(new ClaimsIdentity())
            : new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId)], "Test")));

        return context.Object;
    }

    [Fact]
    public async Task SaveChatSessionAsync_SavesSessionAndCommits()
    {
        var sessionManager = new TestAIChatSessionManager();

        var committer = new TestStoreCommitter();

        var services = new ServiceCollection();
        services.AddSingleton<IStoreCommitter>(committer);
        var serviceProvider = services.BuildServiceProvider();

        var chatSession = new AIChatSession
        {
            SessionId = "session-1",
            Documents =
            [
                new ChatDocumentInfo
                {
                    DocumentId = "doc-1",
                    FileName = "brief.pdf",
                    ContentType = "application/pdf",
                    FileSize = 42,
                },
            ],
        };

        var hub = new TestAIChatHub(serviceProvider);

        await hub.SaveChatSessionForTestAsync(serviceProvider, sessionManager, chatSession);

        Assert.Same(chatSession, sessionManager.SavedSession);
        Assert.Single(chatSession.Documents);
        Assert.Equal("doc-1", chatSession.Documents[0].DocumentId);
        Assert.True(committer.WasCommitted);
    }

    [Theory]
    [InlineData(ChatSessionStatus.Closed, true)]
    [InlineData(ChatSessionStatus.Abandoned, true)]
    [InlineData(ChatSessionStatus.Active, false)]
    public void IsEndedStatus_ReturnsExpectedValue(ChatSessionStatus status, bool expected)
    {
        Assert.Equal(expected, TestAIChatHub.IsEndedStatusForTest(status));
    }

    [Fact]
    public void GetFriendlyErrorMessage_WithInvalidChatModelSettings_ReturnsProfileGuidance()
    {
        var hub = new TestAIChatHub(new ServiceCollection().BuildServiceProvider());

        var message = hub.GetFriendlyErrorMessageForTest(new AIDeploymentNotFoundException("Unable to resolve a chat deployment for the profile."));

        Assert.Equal("The chat model settings are missing or invalid. Update the Chat model in the AI Profile or the global AI settings.", message);
    }

    [Fact]
    public void GetFriendlyErrorMessage_WithProviderNotFound_ReturnsModelOrEndpointGuidance()
    {
        var hub = new TestAIChatHub(new ServiceCollection().BuildServiceProvider());

        var notFound = new HttpRequestException(
            "Response status code does not indicate success: 404 (Not Found).",
            inner: null,
            statusCode: HttpStatusCode.NotFound);

        var message = hub.GetFriendlyErrorMessageForTest(notFound);

        Assert.Equal("The AI provider could not find the requested model or endpoint (404). Verify that the deployment's model name exists on the provider and that the connection endpoint is correct. If you are using Ollama, make sure the model has been pulled first.", message);
    }

    [Fact]
    public void GetFriendlyErrorMessage_WithWrappedProviderNotFound_ReturnsModelOrEndpointGuidance()
    {
        var hub = new TestAIChatHub(new ServiceCollection().BuildServiceProvider());

        var notFound = new InvalidOperationException(
            "Streaming failed.",
            new HttpRequestException(
                "Response status code does not indicate success: 404 (Not Found).",
                inner: null,
                statusCode: HttpStatusCode.NotFound));

        var message = hub.GetFriendlyErrorMessageForTest(notFound);

        Assert.Equal("The AI provider could not find the requested model or endpoint (404). Verify that the deployment's model name exists on the provider and that the connection endpoint is correct. If you are using Ollama, make sure the model has been pulled first.", message);
    }

    [Fact]
    public void GetFriendlyErrorMessage_WithNonNotFoundHttpError_ReturnsGenericMessage()
    {
        var hub = new TestAIChatHub(new ServiceCollection().BuildServiceProvider());

        var serverError = new HttpRequestException(
            "Response status code does not indicate success: 500 (Internal Server Error).",
            inner: null,
            statusCode: HttpStatusCode.InternalServerError);

        var message = hub.GetFriendlyErrorMessageForTest(serverError);

        Assert.Equal("An error occurred processing your message.", message);
    }

    /// <summary>
    /// Verifies prompt persistence, group membership, and handler dispatch retain the caller's
    /// cancellation token around conversation-history construction.
    /// </summary>
    [Fact]
    public async Task ProcessChatPromptAsync_PropagatesCancellationTokenAroundHistoryConstruction()
    {
        using var cancellationSource = new CancellationTokenSource();
        var cancellationToken = cancellationSource.Token;
        var profile = new AIProfile
        {
            ItemId = "profile",
        };
        var chatSession = new AIChatSession
        {
            SessionId = "session",
            ProfileId = profile.ItemId,
            Title = "Existing title",
            Status = ChatSessionStatus.Active,
        };
        var sessionManagerMock = new Mock<IAIChatSessionManager>();
        sessionManagerMock
            .Setup(manager => manager.SaveAsync(chatSession, default))
            .Returns(Task.CompletedTask);
        var promptStoreMock = new Mock<IAIChatSessionPromptStore>();
        promptStoreMock
            .Setup(store => store.CreateAsync(
                It.Is<AIChatSessionPrompt>(prompt => prompt.ItemId == "new-prompt"),
                cancellationToken))
            .Returns(ValueTask.CompletedTask);
        promptStoreMock
            .Setup(store => store.GetPromptsAsync(chatSession.SessionId))
            .ReturnsAsync([]);
        ChatResponseHandlerContext handlerContext = null;
        var handlerMock = new Mock<IChatResponseHandler>();
        handlerMock
            .Setup(handler => handler.HandleAsync(
                It.IsAny<ChatResponseHandlerContext>(),
                cancellationToken))
            .Callback<ChatResponseHandlerContext, CancellationToken>(
                (context, _) => handlerContext = context)
            .ReturnsAsync(ChatResponseHandlerResult.Deferred());
        var handlerResolverMock = new Mock<IChatResponseHandlerResolver>();
        handlerResolverMock
            .Setup(resolver => resolver.Resolve(null, ChatMode.TextInput))
            .Returns(handlerMock.Object);
        var services = new ServiceCollection()
            .AddSingleton(sessionManagerMock.Object)
            .AddSingleton(promptStoreMock.Object)
            .AddSingleton(handlerResolverMock.Object)
            .AddSingleton<IStoreCommitter>(new TestStoreCommitter())
            .BuildServiceProvider();
        var contextMock = new Mock<HubCallerContext>();
        contextMock.SetupGet(context => context.ConnectionId).Returns("connection");
        contextMock.SetupGet(context => context.ConnectionAborted).Returns(cancellationToken);
        var groupsMock = new Mock<IGroupManager>();
        groupsMock
            .Setup(groups => groups.AddToGroupAsync(
                "connection",
                AIChatHubCore<IAIChatHubClient>.GetSessionGroupName(chatSession.SessionId),
                cancellationToken))
            .Returns(Task.CompletedTask);
        var hub = new TestAIChatHub(services, chatSession)
        {
            Context = contextMock.Object,
            Groups = groupsMock.Object,
        };
        var channel = Channel.CreateUnbounded<CompletionPartialMessage>();

        await hub.ProcessChatPromptForTestAsync(
            channel.Writer,
            services,
            profile,
            chatSession.SessionId,
            "prompt",
            cancellationToken);

        Assert.NotNull(handlerContext);
        var historyMessage = Assert.Single(handlerContext.ConversationHistory);
        Assert.Equal(ChatRole.User, historyMessage.Role);
        Assert.Equal("prompt", historyMessage.Text);
        promptStoreMock.Verify(
            store => store.CreateAsync(It.IsAny<AIChatSessionPrompt>(), cancellationToken),
            Times.Once);
        groupsMock.Verify(
            groups => groups.AddToGroupAsync(
                "connection",
                AIChatHubCore<IAIChatHubClient>.GetSessionGroupName(chatSession.SessionId),
                cancellationToken),
            Times.Exactly(2));
        handlerMock.Verify(
            handler => handler.HandleAsync(
                It.IsAny<ChatResponseHandlerContext>(),
                cancellationToken),
            Times.Once);
    }

    /// <summary>
    /// When an explicit new-session request is throttled, the caller receives the dedicated
    /// session-start-rejection signal (which the client shows without triggering the widget's
    /// clear-and-retry recovery) rather than a generic error, and no session is created.
    /// </summary>
    [Fact]
    public async Task StartSession_WhenThrottled_SignalsSessionStartRejected_AndDoesNotCreateSession()
    {
        var profile = new AIProfile { ItemId = "profile-1", Type = AIProfileType.Chat };

        var profileManagerMock = new Mock<IAIProfileManager>();
        profileManagerMock
            .Setup(manager => manager.FindByIdAsync(profile.ItemId, It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<AIProfile>(profile));

        var sessionManagerMock = new Mock<IAIChatSessionManager>();

        var rateLimiterMock = new Mock<IChatSessionStartRateLimiter>();
        rateLimiterMock
            .Setup(limiter => limiter.EvaluateAsync(It.IsAny<PromptSecurityContext>(), It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<RateLimitResult>(RateLimitResult.Throttled(retryAfterSeconds: 94, currentCount: 10, maxAllowed: 10)));

        var services = new ServiceCollection()
            .AddSingleton(profileManagerMock.Object)
            .AddSingleton(sessionManagerMock.Object)
            .AddSingleton(new Mock<IAIChatSessionPromptStore>().Object)
            .AddSingleton(rateLimiterMock.Object)
            .BuildServiceProvider();

        var (hub, callerMock) = CreateHubWithCaller(services);

        await hub.StartSession(profile.ItemId);

        callerMock.Verify(
            client => client.ReceiveSessionStartRejected(
                "You've reached the limit for starting new chats. Please wait a few minutes and try again."),
            Times.Once);
        callerMock.Verify(client => client.ReceiveError(It.IsAny<string>()), Times.Never);
        sessionManagerMock.Verify(
            manager => manager.NewAsync(It.IsAny<AIProfile>(), It.IsAny<NewAIChatSessionContext>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// When the first message of a brand-new (session-less) conversation is throttled, the same
    /// dedicated rejection signal is sent instead of a generic error, and no session is created.
    /// </summary>
    [Fact]
    public async Task ProcessChatPromptAsync_WhenSessionStartThrottled_SignalsSessionStartRejected_NotGenericError()
    {
        var profile = new AIProfile { ItemId = "profile-1", Type = AIProfileType.Chat };

        var sessionManagerMock = new Mock<IAIChatSessionManager>();

        var rateLimiterMock = new Mock<IChatSessionStartRateLimiter>();
        rateLimiterMock
            .Setup(limiter => limiter.EvaluateAsync(It.IsAny<PromptSecurityContext>(), It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<RateLimitResult>(RateLimitResult.Throttled(retryAfterSeconds: 94, currentCount: 10, maxAllowed: 10)));

        var services = new ServiceCollection()
            .AddSingleton(sessionManagerMock.Object)
            .AddSingleton(new Mock<IAIChatSessionPromptStore>().Object)
            .AddSingleton(new Mock<IChatResponseHandlerResolver>().Object)
            .AddSingleton(rateLimiterMock.Object)
            .BuildServiceProvider();

        var (hub, callerMock) = CreateHubWithCaller(services);

        var channel = Channel.CreateUnbounded<CompletionPartialMessage>();

        // A null sessionId forces a new session, so the session-start rate limit is evaluated.
        await hub.ProcessChatPromptForTestAsync(
            channel.Writer,
            services,
            profile,
            sessionId: null,
            prompt: "hello",
            cancellationToken: CancellationToken.None);

        callerMock.Verify(
            client => client.ReceiveSessionStartRejected(
                "You've reached the limit for starting new chats. Please wait a few minutes and try again."),
            Times.Once);
        callerMock.Verify(client => client.ReceiveError(It.IsAny<string>()), Times.Never);
        sessionManagerMock.Verify(
            manager => manager.NewAsync(It.IsAny<AIProfile>(), It.IsAny<NewAIChatSessionContext>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// A Stop click once the answer has streamed cancels the stream, and SignalR then disposes the hub and
    /// its invocation scope while the session handlers are still completing the turn. The turn must be
    /// committed anyway: the user prompt, the full answer and the session.
    /// </summary>
    [Fact]
    public async Task SendMessage_WhenStoppedAfterTheAnswerStreamed_StillCommitsTheTurn()
    {
        var profile = new AIProfile { ItemId = "profile-1", Type = AIProfileType.Chat };
        var chatSession = new AIChatSession
        {
            SessionId = "session-1",
            ProfileId = profile.ItemId,
            Title = "Existing title",
            Status = ChatSessionStatus.Active,
            UserId = "owner",
        };
        var completionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var profileManagerMock = new Mock<IAIProfileManager>();
        profileManagerMock
            .Setup(manager => manager.FindByIdAsync(profile.ItemId, It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<AIProfile>(profile));
        var handlerMock = new Mock<IChatResponseHandler>();
        handlerMock
            .Setup(handler => handler.HandleAsync(It.IsAny<ChatResponseHandlerContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ChatResponseHandlerResult.Streaming(StreamAnswerAsync("Hello", " there")));
        var handlerResolverMock = new Mock<IChatResponseHandlerResolver>();
        handlerResolverMock
            .Setup(resolver => resolver.Resolve(It.IsAny<string>(), It.IsAny<ChatMode>()))
            .Returns(handlerMock.Object);

        // Holds the turn in its post-answer work, where data extraction makes its model call.
        var sessionHandlerMock = new Mock<IAIChatSessionHandler>();
        sessionHandlerMock
            .Setup(handler => handler.MessageCompletedAsync(It.IsAny<ChatMessageCompletedContext>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                completionStarted.TrySetResult();
                await releaseCompletion.Task;
            });

        var rootServices = new ServiceCollection()
            .AddSingleton(profileManagerMock.Object)
            .AddSingleton(handlerResolverMock.Object)
            .AddSingleton(sessionHandlerMock.Object)
            .AddSingleton<TestStoreDatabase>()
            .AddScoped<TestStoreSession>()
            .AddScoped<IStoreCommitter>(services => services.GetRequiredService<TestStoreSession>())
            .AddScoped(services => CreateStagingSessionManager(services.GetRequiredService<TestStoreSession>(), chatSession))
            .AddScoped(services => CreateStagingPromptStore(services.GetRequiredService<TestStoreSession>()))
            .BuildServiceProvider();

        // SignalR creates the hub in an invocation scope and disposes both when the stream ends.
        var invocationScope = rootServices.CreateAsyncScope();
        var (hub, _) = CreateHubWithCaller(invocationScope.ServiceProvider, "owner");
        hub.Groups = new Mock<IGroupManager>().Object;
        using var stop = new CancellationTokenSource();

        var reader = hub.SendMessage(profile.ItemId, "Hi", chatSession.SessionId, sessionProfileId: null, stop.Token);

        await completionStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        stop.Cancel();
        await invocationScope.DisposeAsync();
        hub.Dispose();
        releaseCompletion.SetResult();

        var streamed = new List<string>();

        await foreach (var message in reader.ReadAllAsync(TestContext.Current.CancellationToken))
        {
            streamed.Add(message.Content);
        }

        Assert.Equal(["Hello", " there"], streamed);

        var committed = rootServices.GetRequiredService<TestStoreDatabase>().Committed.ToList();
        var prompts = committed.OfType<AIChatSessionPrompt>().ToList();

        Assert.Collection(
            prompts,
            prompt =>
            {
                Assert.Equal(ChatRole.User, prompt.Role);
                Assert.Equal("Hi", prompt.Content);
            },
            prompt =>
            {
                Assert.Equal(ChatRole.Assistant, prompt.Role);
                Assert.Equal("Hello there", prompt.Content);
            });
        Assert.Contains(chatSession, committed);
    }

    /// <summary>
    /// A turn must not hold the store's connection or transaction while it waits on a model: the user's message and the
    /// session are committed before the handler runs, the reads the handler makes to build its context are released
    /// before the answer streams, and the answer is committed before the session handlers (which can call a model) run.
    /// </summary>
    [Fact]
    public async Task SendMessage_ReleasesTheStoreWhileTheModelAndTheSessionHandlersRun()
    {
        var profile = new AIProfile { ItemId = "profile-1", Type = AIProfileType.Chat };
        var chatSession = new AIChatSession
        {
            SessionId = "session-1",
            ProfileId = profile.ItemId,
            Title = "Existing title",
            Status = ChatSessionStatus.Active,
            UserId = "owner",
        };
        TestStoreSession storeSession = null;
        bool? heldWhenHandlerRan = null;
        bool? heldWhenAnswerStreamed = null;
        bool? heldWhenSessionHandlerRan = null;
        List<object> committedBeforeHandler = null;
        List<object> committedBeforeSessionHandler = null;

        var profileManagerMock = new Mock<IAIProfileManager>();
        profileManagerMock
            .Setup(manager => manager.FindByIdAsync(profile.ItemId, It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<AIProfile>(profile));

        var rootServices = default(ServiceProvider);
        var handlerMock = new Mock<IChatResponseHandler>();
        handlerMock
            .Setup(handler => handler.HandleAsync(It.IsAny<ChatResponseHandlerContext>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                heldWhenHandlerRan = storeSession.HoldsConnection;
                committedBeforeHandler = rootServices.GetRequiredService<TestStoreDatabase>().Committed.ToList();

                // Building the context reads deployments and data sources from the store.
                storeSession.MarkRead();

                return Task.FromResult(ChatResponseHandlerResult.Streaming(StreamAnswerAsync(() => heldWhenAnswerStreamed ??= storeSession.HoldsConnection, "Hello", " there")));
            });
        var handlerResolverMock = new Mock<IChatResponseHandlerResolver>();
        handlerResolverMock
            .Setup(resolver => resolver.Resolve(It.IsAny<string>(), It.IsAny<ChatMode>()))
            .Returns(handlerMock.Object);

        var sessionHandlerMock = new Mock<IAIChatSessionHandler>();
        sessionHandlerMock
            .Setup(handler => handler.MessageCompletedAsync(It.IsAny<ChatMessageCompletedContext>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                heldWhenSessionHandlerRan = storeSession.HoldsConnection;
                committedBeforeSessionHandler = rootServices.GetRequiredService<TestStoreDatabase>().Committed.ToList();

                return Task.CompletedTask;
            });

        rootServices = new ServiceCollection()
            .AddSingleton(profileManagerMock.Object)
            .AddSingleton(handlerResolverMock.Object)
            .AddSingleton(sessionHandlerMock.Object)
            .AddSingleton<TestStoreDatabase>()
            .AddScoped(services => storeSession = new TestStoreSession(services.GetRequiredService<TestStoreDatabase>()))
            .AddScoped<IStoreCommitter>(services => services.GetRequiredService<TestStoreSession>())
            .AddScoped(services => CreateStagingSessionManager(services.GetRequiredService<TestStoreSession>(), chatSession))
            .AddScoped(services => CreateStagingPromptStore(services.GetRequiredService<TestStoreSession>()))
            .BuildServiceProvider();

        await using var invocationScope = rootServices.CreateAsyncScope();
        var (hub, _) = CreateHubWithCaller(invocationScope.ServiceProvider, "owner");
        hub.Groups = new Mock<IGroupManager>().Object;

        var reader = hub.SendMessage(profile.ItemId, "Hi", chatSession.SessionId, sessionProfileId: null, TestContext.Current.CancellationToken);
        var streamed = new List<string>();

        await foreach (var message in reader.ReadAllAsync(TestContext.Current.CancellationToken))
        {
            streamed.Add(message.Content);
        }

        Assert.Equal(["Hello", " there"], streamed);
        Assert.False(heldWhenHandlerRan);
        Assert.False(heldWhenAnswerStreamed);
        Assert.False(heldWhenSessionHandlerRan);

        // The user's message and the session were committed before the model ran.
        Assert.Contains(committedBeforeHandler, entry => entry is AIChatSessionPrompt { Role.Value: "user", Content: "Hi" });
        Assert.Contains(chatSession, committedBeforeHandler);

        // The answer was committed before the session handlers ran.
        Assert.Contains(committedBeforeSessionHandler, entry => entry is AIChatSessionPrompt { Role.Value: "assistant", Content: "Hello there" });
        Assert.False(storeSession.HoldsConnection);
    }

    /// <summary>
    /// The tokens a turn's AI calls use are added to the session metrics once, after the turn, instead of after each call
    /// in the middle of the turn, where the metrics update would be held in a transaction across the next model call.
    /// </summary>
    [Fact]
    public async Task SendMessage_AddsTheTurnsTokensToTheSessionMetricsOnceTheTurnEnds()
    {
        var profile = new AIProfile { ItemId = "profile-1", Type = AIProfileType.Chat };
        var chatSession = new AIChatSession
        {
            SessionId = "session-1",
            ProfileId = profile.ItemId,
            Title = "Existing title",
            Status = ChatSessionStatus.Active,
            UserId = "owner",
        };
        var streamEnded = false;
        var recordedAfterStream = false;

        var profileManagerMock = new Mock<IAIProfileManager>();
        profileManagerMock
            .Setup(manager => manager.FindByIdAsync(profile.ItemId, It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<AIProfile>(profile));

        var handlerMock = new Mock<IChatResponseHandler>();
        handlerMock
            .Setup(handler => handler.HandleAsync(It.IsAny<ChatResponseHandlerContext>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(ChatResponseHandlerResult.Streaming(StreamWithUsageAsync())));
        var handlerResolverMock = new Mock<IChatResponseHandlerResolver>();
        handlerResolverMock
            .Setup(resolver => resolver.Resolve(It.IsAny<string>(), It.IsAny<ChatMode>()))
            .Returns(handlerMock.Object);

        var eventServiceMock = new Mock<IAIChatSessionEventService>();
        eventServiceMock
            .Setup(service => service.RecordCompletionUsageAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback(() => recordedAfterStream = streamEnded)
            .Returns(Task.CompletedTask);

        var rootServices = new ServiceCollection()
            .AddSingleton(profileManagerMock.Object)
            .AddSingleton(handlerResolverMock.Object)
            .AddSingleton(eventServiceMock.Object)
            .AddSingleton<TestStoreDatabase>()
            .AddScoped<TestStoreSession>()
            .AddScoped<IStoreCommitter>(services => services.GetRequiredService<TestStoreSession>())
            .AddScoped(services => CreateStagingSessionManager(services.GetRequiredService<TestStoreSession>(), chatSession))
            .AddScoped(services => CreateStagingPromptStore(services.GetRequiredService<TestStoreSession>()))
            .BuildServiceProvider();

        await using var invocationScope = rootServices.CreateAsyncScope();
        var (hub, _) = CreateHubWithCaller(invocationScope.ServiceProvider, "owner");
        hub.Groups = new Mock<IGroupManager>().Object;

        var reader = hub.SendMessage(profile.ItemId, "Hi", chatSession.SessionId, sessionProfileId: null, TestContext.Current.CancellationToken);

        await foreach (var _ in reader.ReadAllAsync(TestContext.Current.CancellationToken))
        {
        }

        // The turn records the tokens after the stream completed, so wait for it rather than for the stream.
        await WaitUntilAsync(() => eventServiceMock.Invocations.Count > 0);

        eventServiceMock.Verify(service => service.RecordCompletionUsageAsync("session-1", 5, 11, CancellationToken.None), Times.Once);
        Assert.True(recordedAfterStream);

        async IAsyncEnumerable<ChatResponseUpdate> StreamWithUsageAsync()
        {
            // As the usage service does after each AI call of the turn.
            Assert.True(AIChatSessionTokenUsageCollector.Current.TryAdd("session-1", 4, 9));
            await Task.Yield();

            yield return new ChatResponseUpdate(ChatRole.Assistant, "Hello");

            Assert.True(AIChatSessionTokenUsageCollector.Current.TryAdd("session-1", 1, 2));
            streamEnded = true;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var stopwatch = Stopwatch.StartNew();

        while (!condition() && stopwatch.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamAnswerAsync(Func<bool> onFirstChunk, params string[] chunks)
    {
        onFirstChunk();

        foreach (var chunk in chunks)
        {
            await Task.Yield();

            yield return new ChatResponseUpdate(ChatRole.Assistant, chunk);
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamAnswerAsync(params string[] chunks)
    {
        foreach (var chunk in chunks)
        {
            await Task.Yield();

            yield return new ChatResponseUpdate(ChatRole.Assistant, chunk);
        }
    }

    private static IAIChatSessionManager CreateStagingSessionManager(TestStoreSession storeSession, AIChatSession chatSession)
    {
        var sessionManagerMock = new Mock<IAIChatSessionManager>();
        sessionManagerMock
            .Setup(manager => manager.FindAsync(chatSession.SessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                storeSession.MarkRead();

                return chatSession;
            });
        sessionManagerMock
            .Setup(manager => manager.SaveAsync(It.IsAny<AIChatSession>(), It.IsAny<CancellationToken>()))
            .Returns<AIChatSession, CancellationToken>((session, _) =>
            {
                storeSession.Stage(session);

                return Task.CompletedTask;
            });

        return sessionManagerMock.Object;
    }

    private static IAIChatSessionPromptStore CreateStagingPromptStore(TestStoreSession storeSession)
    {
        var promptStoreMock = new Mock<IAIChatSessionPromptStore>();
        promptStoreMock
            .Setup(store => store.CreateAsync(It.IsAny<AIChatSessionPrompt>(), It.IsAny<CancellationToken>()))
            .Returns<AIChatSessionPrompt, CancellationToken>((prompt, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                storeSession.Stage(prompt);

                return ValueTask.CompletedTask;
            });
        promptStoreMock
            .Setup(store => store.GetPromptsAsync(It.IsAny<string>()))
            .ReturnsAsync(() => storeSession.GetStaged<AIChatSessionPrompt>());

        return promptStoreMock.Object;
    }

    private static (TestAIChatHub Hub, Mock<IAIChatHubClient> Caller) CreateHubWithCaller(IServiceProvider services, string userId = null)
    {
        var callerMock = new Mock<IAIChatHubClient>();
        var clientsMock = new Mock<IHubCallerClients<IAIChatHubClient>>();
        clientsMock.SetupGet(clients => clients.Caller).Returns(callerMock.Object);

        var contextMock = new Mock<HubCallerContext>();
        contextMock.SetupGet(context => context.ConnectionId).Returns("connection");
        contextMock.SetupGet(context => context.ConnectionAborted).Returns(CancellationToken.None);

        if (userId is not null)
        {
            contextMock.SetupGet(context => context.User).Returns(CreateCallerContext(userId).User);
        }

        var hub = new TestAIChatHub(services)
        {
            Clients = clientsMock.Object,
            Context = contextMock.Object,
        };

        return (hub, callerMock);
    }

    [Fact]
    public async Task EnsureInitialPromptAsync_PersistsInitialPromptOnlyWhenSessionHasNoMessages()
    {
        var promptStore = new Mock<IAIChatSessionPromptStore>();
        promptStore.Setup(store => store.CountAsync("session-1")).ReturnsAsync(0);
        promptStore
            .Setup(store => store.CreateAsync(It.IsAny<AIChatSessionPrompt>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.CompletedTask);
        var profile = new AIProfile
        {
            ItemId = "profile-1",
            Type = AIProfileType.Chat,
            PromptSubject = "Welcome",
        };
        profile.Put(new AIProfileMetadata
        {
            InitialPrompt = "Hello there",
        });
        var chatSession = new AIChatSession
        {
            SessionId = "session-1",
            CreatedUtc = new DateTime(2026, 07, 15, 18, 0, 0, DateTimeKind.Utc),
        };
        var hub = new TestAIChatHub(new ServiceCollection().BuildServiceProvider());

        await hub.EnsureInitialPromptForTestAsync(promptStore.Object, profile, chatSession, TestContext.Current.CancellationToken);

        promptStore.Verify(store => store.CreateAsync(It.Is<AIChatSessionPrompt>(prompt =>
            prompt.SessionId == "session-1" &&
            prompt.Role.Value == "assistant" &&
            prompt.Title == "Welcome" &&
            prompt.Content == "Hello there" &&
            prompt.CreatedUtc == chatSession.CreatedUtc), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EnsureInitialPromptAsync_DoesNothingWhenSessionAlreadyHasMessages()
    {
        var promptStore = new Mock<IAIChatSessionPromptStore>(MockBehavior.Strict);
        promptStore.Setup(store => store.CountAsync("session-1")).ReturnsAsync(1);
        var profile = new AIProfile
        {
            ItemId = "profile-1",
            Type = AIProfileType.Chat,
        };
        profile.Put(new AIProfileMetadata
        {
            InitialPrompt = "Hello there",
        });
        var hub = new TestAIChatHub(new ServiceCollection().BuildServiceProvider());

        await hub.EnsureInitialPromptForTestAsync(promptStore.Object, profile, new AIChatSession
        {
            SessionId = "session-1",
            CreatedUtc = DateTime.UtcNow,
        }, TestContext.Current.CancellationToken);

        promptStore.Verify(store => store.CountAsync("session-1"), Times.Once);
    }

    private sealed class TestAIChatHub : AIChatHubCore<IAIChatHubClient>
    {
        private readonly AIChatSession _chatSession;

        /// <summary>
        /// Initializes a new instance of the <see cref="TestAIChatHub"/> class.
        /// </summary>
        /// <param name="services">The service provider.</param>
        /// <param name="chatSession">The optional chat session returned by the test override.</param>
        public TestAIChatHub(
            IServiceProvider services,
            AIChatSession chatSession = null)
            : base(services, TimeProvider.System, NullLogger.Instance)
        {
            _chatSession = chatSession;
        }

        public HashSet<string> AuthorizedProfileIds { get; init; }

        public int GeneratedPromptCalls { get; private set; }

        public int DeploymentSettingsCalls { get; private set; }

        protected override Task<DefaultAIDeploymentSettings> GetDeploymentSettingsAsync(IServiceProvider services)
        {
            DeploymentSettingsCalls++;

            return Task.FromResult(new DefaultAIDeploymentSettings());
        }

        public AIProfile GeneratedPromptParent { get; private set; }

        public static AIVisitorIdentity ResolveVisitorIdentityForTest(IServiceProvider services)
        {
            return ResolveVisitorIdentity(services);
        }

        public Task<PromptSecurityResult> EvaluateMessageRateLimitForTestAsync(IServiceProvider services, AIProfile profile, string sessionId)
        {
            return EvaluateMessageRateLimitAsync(services, profile, sessionId, CancellationToken.None);
        }

        public Task HandleSendMessageForTestAsync(ChannelWriter<CompletionPartialMessage> writer, IServiceProvider services, string profileId, string prompt, string sessionId, string sessionProfileId)
        {
            return HandleSendMessageAsync(writer, services, profileId, prompt, sessionId, sessionProfileId, CancellationToken.None);
        }

        protected override Task<bool> AuthorizeProfileAsync(IServiceProvider services, AIProfile profile)
        {
            return Task.FromResult(AuthorizedProfileIds is null || AuthorizedProfileIds.Contains(profile.ItemId));
        }

        public bool UseBaseGeneratedPrompt { get; init; }

        public bool SkipChatPrompt { get; init; }

        public int ChatPromptCalls { get; private set; }

        protected override Task ProcessChatPromptAsync(ChannelWriter<CompletionPartialMessage> writer, IServiceProvider services, AIProfile profile, string sessionId, string prompt, CancellationToken cancellationToken)
        {
            ChatPromptCalls++;

            return SkipChatPrompt ? Task.CompletedTask : base.ProcessChatPromptAsync(writer, services, profile, sessionId, prompt, cancellationToken);
        }

        protected override Task ProcessGeneratedPromptAsync(ChannelWriter<CompletionPartialMessage> writer, IServiceProvider services, AIProfile profile, string sessionId, AIProfile parentProfile, CancellationToken cancellationToken)
        {
            if (UseBaseGeneratedPrompt)
            {
                return base.ProcessGeneratedPromptAsync(writer, services, profile, sessionId, parentProfile, cancellationToken);
            }

            GeneratedPromptCalls++;
            GeneratedPromptParent = parentProfile;

            return Task.CompletedTask;
        }

        public Task ProcessUtilityForTestAsync(ChannelWriter<CompletionPartialMessage> writer, IServiceProvider services, AIProfile profile, string prompt)
        {
            return ProcessUtilityAsync(writer, services, profile, prompt, CancellationToken.None);
        }

        public Task SaveChatSessionForTestAsync(IServiceProvider services, IAIChatSessionManager sessionManager, AIChatSession chatSession)
        {
            return SaveChatSessionAsync(services, sessionManager, chatSession);
        }

        public Task<bool> AuthorizeSessionForTestAsync(IServiceProvider services, AIChatSession chatSession)
        {
            return AuthorizeSessionAsync(services, chatSession);
        }

        public string GetFriendlyErrorMessageForTest(Exception ex)
        {
            return GetFriendlyErrorMessage(ex);
        }

        /// <summary>
        /// Invokes chat prompt processing for tests.
        /// </summary>
        /// <param name="writer">The output channel writer.</param>
        /// <param name="services">The service provider.</param>
        /// <param name="profile">The AI profile.</param>
        /// <param name="sessionId">The session identifier.</param>
        /// <param name="prompt">The prompt text.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task representing prompt processing.</returns>
        public Task ProcessChatPromptForTestAsync(
            ChannelWriter<CompletionPartialMessage> writer,
            IServiceProvider services,
            AIProfile profile,
            string sessionId,
            string prompt,
            CancellationToken cancellationToken)
        {
            return ProcessChatPromptAsync(
                writer,
                services,
                profile,
                sessionId,
                prompt,
                cancellationToken);
        }

        public Task EnsureInitialPromptForTestAsync(
            IAIChatSessionPromptStore promptStore,
            AIProfile profile,
            AIChatSession chatSession,
            CancellationToken cancellationToken = default)
        {
            return EnsureInitialPromptAsync(promptStore, profile, chatSession, cancellationToken);
        }

        public static bool IsEndedStatusForTest(ChatSessionStatus status)
        {
            var method = typeof(AIChatHubCore<IAIChatHubClient>).GetMethod(
                "IsEndedStatus",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);

            Assert.NotNull(method);

            return (bool)method.Invoke(null, [status]);
        }

        /// <inheritdoc />
        protected override string GenerateId()
        {
            return "new-prompt";
        }

        /// <inheritdoc />
        protected override Task<(AIChatSession ChatSession, bool IsNewSession)> GetOrCreateSessionAsync(
            IServiceProvider services,
            string sessionId,
            AIProfile profile,
            string userPrompt)
        {
            if (_chatSession is null)
            {
                return base.GetOrCreateSessionAsync(
                    services,
                    sessionId,
                    profile,
                    userPrompt);
            }

            return Task.FromResult((_chatSession, false));
        }
    }

    private sealed class TestStoreCommitter : IStoreCommitter
    {
        public bool WasCommitted { get; private set; }

        public ValueTask CommitAsync(CancellationToken cancellationToken = default)
        {
            WasCommitted = true;

            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestAIChatSessionManager : IAIChatSessionManager
    {
        public AIChatSession SavedSession { get; private set; }

        public Task<bool> DeleteAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<int> DeleteAllAsync(string profileId, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<AIChatSession> FindAsync(string id, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<AIChatSession> FindByIdAsync(string id, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<AIChatSession> NewAsync(AIProfile profile, NewAIChatSessionContext context, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<AIChatSessionResult> PageAsync(int page, int pageSize, AIChatSessionQueryContext context = null, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task SaveAsync(AIChatSession chatSession, CancellationToken cancellationToken = default)
        {
            SavedSession = chatSession;

            return Task.CompletedTask;
        }
    }
}
