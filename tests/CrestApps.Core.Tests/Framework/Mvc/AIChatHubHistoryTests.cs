using System.Security.Claims;
using System.Text.Json;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Chat;
using CrestApps.Core.AI.Chat.AGUI;
using CrestApps.Core.AI.Chat.Hubs;
using CrestApps.Core.AI.Chat.Models;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Profiles;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CrestApps.Core.Tests.Framework.Mvc;

/// <summary>
/// Tests the hub methods that load a session in pages, and who may call them.
/// </summary>
public sealed class AIChatHubHistoryTests
{
    private const string SessionId = "session-1";

    private readonly Mock<IAIChatHubClient> _client = new();
    private readonly Mock<IAIChatHubClient> _sessionGroup = new();
    private readonly Mock<IGroupManager> _groups = new();
    private readonly List<AIChatSessionPrompt> _prompts = [];

    private CancellationToken _connectionAborted;

    [Fact]
    public async Task LoadRecentMessages_ReturnsTheNewestMessagesAndJoinsTheSession()
    {
        AddTurns(20);
        var hub = CreateHub("owner");

        var page = await hub.LoadRecentMessages(SessionId, 4);

        Assert.Equal(SessionId, page.SessionId);
        Assert.Equal(["user-18", "assistant-18", "user-19", "assistant-19"], page.Messages.Select(message => message.Id));
        Assert.True(page.HasEarlierMessages);
        Assert.Equal("file.pdf", Assert.Single(page.Documents).FileName);
        _groups.Verify(groups => groups.AddToGroupAsync("connection", AIChatHubCore<IAIChatHubClient>.GetSessionGroupName(SessionId), It.IsAny<CancellationToken>()), Times.Once);

        // The page is the method's answer, not an event.
        _client.Verify(client => client.LoadSession(It.IsAny<object>()), Times.Never);
    }

    [Fact]
    public async Task LoadEarlierMessages_CalledUntilNothingIsLeft_ReturnsEveryMessageOnce()
    {
        AddTurns(20);
        var hub = CreateHub("owner");
        var page = await hub.LoadRecentMessages(SessionId, 6);
        var loaded = page.Messages.Select(message => message.Id).ToList();

        while (page.HasEarlierMessages)
        {
            page = await hub.LoadEarlierMessages(SessionId, loaded[0], 6);

            Assert.NotEmpty(page.Messages);
            loaded.InsertRange(0, page.Messages.Select(message => message.Id));
        }

        Assert.Equal(_prompts.Select(prompt => prompt.ItemId), loaded);
        Assert.Null(page.Documents);
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(-5, 2)]
    [InlineData(100_000, 100)]
    public async Task LoadRecentMessages_CountOutOfRange_IsBroughtIntoIt(int messageCount, int expected)
    {
        AddTurns(300);
        var hub = CreateHub("owner");

        var page = await hub.LoadRecentMessages(SessionId, messageCount);

        Assert.Equal(expected, page.Messages.Count);
    }

    [Fact]
    public async Task LoadEarlierMessages_UnknownMessage_ReturnsAnEmptyPage()
    {
        AddTurns(3);
        var hub = CreateHub("owner");

        var page = await hub.LoadEarlierMessages(SessionId, "gone", 10);

        Assert.Empty(page.Messages);
        Assert.False(page.HasEarlierMessages);
    }

    [Fact]
    public async Task GetToolCallDetails_ReturnsWhatThePageLeftOut()
    {
        AddTurns(5);
        AddToolCall("assistant-1", "call-1", """{"query":"drafts"}""", new string('x', 5_000));
        var hub = CreateHub("owner");
        var page = await hub.LoadRecentMessages(SessionId, 10);

        Assert.Equal(["call-1"], page.Messages.Single(message => message.Id == "assistant-1").ToolCallsWithoutDetails);

        var details = await hub.GetToolCallDetails(SessionId, "assistant-1", "call-1");

        Assert.Equal("""{"query":"drafts"}""", details.Arguments);
        Assert.Equal(5_000, details.Result.Length);
    }

    [Theory]
    [InlineData("assistant-1", "other-call")]
    [InlineData("assistant-0", "call-1")]
    [InlineData("gone", "call-1")]
    [InlineData("", "call-1")]
    [InlineData("assistant-1", "")]
    public async Task GetToolCallDetails_NoSuchCall_ReturnsNothing(string messageId, string callId)
    {
        AddTurns(2);
        AddToolCall("assistant-1", "call-1", "{}", "result");
        var hub = CreateHub("owner");

        Assert.Null(await hub.GetToolCallDetails(SessionId, messageId, callId));
    }

    [Fact]
    public async Task GetToolCallDetails_MessageOfAnotherSession_ReturnsNothing()
    {
        AddTurns(2);
        AddToolCall("assistant-1", "call-1", "{}", "secret");
        _prompts.Single(prompt => prompt.ItemId == "assistant-1").SessionId = "someone-elses-session";
        var hub = CreateHub("owner");

        Assert.Null(await hub.GetToolCallDetails(SessionId, "assistant-1", "call-1"));
    }

    [Fact]
    public async Task JoinSession_JoinsWithoutReadingAnyMessage()
    {
        AddTurns(2);
        var hub = CreateHub("owner", out var promptStore);

        Assert.True(await hub.JoinSession(SessionId));

        _groups.Verify(groups => groups.AddToGroupAsync("connection", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        promptStore.Verify(store => store.GetPromptsAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task EveryMethod_ForAnotherUsersSession_ReportsNotFoundAndReturnsNothing()
    {
        AddTurns(2);
        AddToolCall("assistant-1", "call-1", "{}", "secret");
        var hub = CreateHub("intruder", out var promptStore);

        Assert.False(await hub.JoinSession(SessionId));
        Assert.Null(await hub.LoadRecentMessages(SessionId, 10));
        Assert.Null(await hub.LoadEarlierMessages(SessionId, "assistant-1", 10));
        Assert.Null(await hub.GetToolCallDetails(SessionId, "assistant-1", "call-1"));

        _client.Verify(client => client.ReceiveError("Session not found."), Times.Exactly(4));
        _groups.Verify(groups => groups.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        promptStore.Verify(store => store.GetPromptsAsync(It.IsAny<string>()), Times.Never);
        promptStore.Verify(store => store.FindByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task LoadSession_StillSendsTheWholeSessionWithEveryDetail()
    {
        AddTurns(30);
        AddToolCall("assistant-1", "call-1", "{}", new string('x', 5_000));
        object payload = null;
        _client.Setup(client => client.LoadSession(It.IsAny<object>())).Callback<object>(data => payload = data).Returns(Task.CompletedTask);
        var hub = CreateHub("owner");

        await hub.LoadSession(SessionId);

        var messages = ((IEnumerable<AIChatResponseMessageDetailed>)payload.GetType().GetProperty("Messages").GetValue(payload)).ToArray();

        Assert.Equal(60, messages.Length);
        Assert.Equal(5_000, Assert.Single(messages[3].ToolCalls).Result.Length);
        Assert.Null(messages[3].ToolCallsWithoutDetails);
    }

    [Fact]
    public async Task CreateSessionMessage_OverriddenToHideToolCalls_HidesThemEverywhere()
    {
        AddTurns(2);
        AddToolCall("assistant-1", "call-1", "{}", "secret");
        object payload = null;
        _client.Setup(client => client.LoadSession(It.IsAny<object>())).Callback<object>(data => payload = data).Returns(Task.CompletedTask);
        var hub = CreateHub("owner");
        hub.HidesToolCalls = true;

        await hub.LoadSession(SessionId);

        Assert.All((IEnumerable<AIChatResponseMessageDetailed>)payload.GetType().GetProperty("Messages").GetValue(payload), message => Assert.Null(message.ToolCalls));
        Assert.All((await hub.LoadRecentMessages(SessionId, 10)).Messages, message => Assert.Null(message.ToolCalls));
        Assert.Null(await hub.GetToolCallDetails(SessionId, "assistant-1", "call-1"));
    }

    /// <summary>
    /// A reply that finishes after its page is gone reaches the page that took over, also when the host's owner check
    /// reads the user from the request, which is gone as well.
    /// </summary>
    [Fact]
    public async Task RunAgent_ConnectionLostBeforeTheReplyIsReady_SendsTheReplyToTheSessionsGroup()
    {
        AddTurns(1);
        using var connection = new CancellationTokenSource();
        _connectionAborted = connection.Token;
        var connectionLost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        _sessionGroup.Setup(client => client.LoadSession(It.IsAny<object>())).Callback<object>(sent.SetResult).Returns(Task.CompletedTask);
        var hub = CreateHub("owner");
        hub.HandleRunAsync = async () =>
        {
            await connectionLost.Task;
            _prompts.Add(new AIChatSessionPrompt { ItemId = "late-reply", SessionId = SessionId, Role = ChatRole.Assistant, Content = "answer" });
        };

        hub.RunAgent(JsonElement.Parse($$"""{ "threadId": "{{SessionId}}", "runId": "run-1", "messages": [], "tools": [], "context": [], "forwardedProps": {} }"""), connection.Token);

        // SignalR cancels the stream and disposes the hub when the connection drops.
        connection.Cancel();
        hub.Dispose();
        connectionLost.SetResult();

        var page = Assert.IsType<AIChatSessionMessagePage>(await sent.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        Assert.Equal(SessionId, page.SessionId);
        Assert.Equal("late-reply", page.Messages[^1].Id);
    }

    private void AddTurns(int count)
    {
        for (var i = 0; i < count; i++)
        {
            _prompts.Add(new AIChatSessionPrompt { ItemId = $"user-{i}", SessionId = SessionId, Role = ChatRole.User, Content = "question" });
            _prompts.Add(new AIChatSessionPrompt { ItemId = $"assistant-{i}", SessionId = SessionId, Role = ChatRole.Assistant, Content = "answer" });
        }
    }

    private void AddToolCall(string messageId, string callId, string arguments, string result)
    {
        _prompts.Single(prompt => prompt.ItemId == messageId).Put(new ChatTurnToolActivity
        {
            ToolCalls = [new ChatTurnToolCall { CallId = callId, Name = "tool", Arguments = arguments, Result = result, Status = ChatTurnToolCallStatus.Completed }],
        });
    }

    private TestHub CreateHub(string userId)
    {
        return CreateHub(userId, out _);
    }

    private TestHub CreateHub(string userId, out Mock<IAIChatSessionPromptStore> promptStore)
    {
        var chatSession = new AIChatSession
        {
            SessionId = SessionId,
            ProfileId = "profile-1",
            UserId = "owner",
            Documents = [new ChatDocumentInfo { FileName = "file.pdf" }],
        };
        var sessionManager = new Mock<IAIChatSessionManager>();
        sessionManager.Setup(manager => manager.FindByIdAsync(SessionId, It.IsAny<CancellationToken>())).ReturnsAsync(chatSession);

        // The owner check of a host that reads the user from the request finds nobody once the connection is gone.
        sessionManager
            .Setup(manager => manager.FindAsync(SessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _connectionAborted.IsCancellationRequested ? null : chatSession);
        var profileManager = new Mock<IAIProfileManager>();
        profileManager
            .Setup(manager => manager.FindByIdAsync("profile-1", It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<AIProfile>(new AIProfile { ItemId = "profile-1" }));

        // Calls the store's own implementation of the page, which is what a store that has none of its own runs.
        promptStore = new Mock<IAIChatSessionPromptStore> { CallBase = true };
        promptStore.Setup(store => store.GetPromptsAsync(SessionId)).ReturnsAsync(_prompts);
        promptStore
            .Setup(store => store.FindByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, CancellationToken>((id, _) => new ValueTask<AIChatSessionPrompt>(_prompts.Find(prompt => prompt.ItemId == id)));

        var services = new ServiceCollection()
            .AddSingleton(sessionManager.Object)
            .AddSingleton(profileManager.Object)
            .AddSingleton(promptStore.Object)
            .BuildServiceProvider();
        var clients = new Mock<IHubCallerClients<IAIChatHubClient>>();
        clients.SetupGet(callers => callers.Caller).Returns(_client.Object);
        clients.Setup(callers => callers.Group(AIChatHubCore<IAIChatHubClient>.GetSessionGroupName(SessionId))).Returns(_sessionGroup.Object);
        var context = new Mock<HubCallerContext>();
        context.SetupGet(caller => caller.ConnectionId).Returns("connection");
        context.SetupGet(caller => caller.ConnectionAborted).Returns(_connectionAborted);
        context.SetupGet(caller => caller.User).Returns(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId)], "Test")));

        return new TestHub(services)
        {
            Context = context.Object,
            Clients = clients.Object,
            Groups = _groups.Object,
        };
    }

    private sealed class TestHub : AIChatHubCore<IAIChatHubClient>
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="TestHub"/> class.
        /// </summary>
        /// <param name="services">The service provider.</param>
        public TestHub(IServiceProvider services)
            : base(services, TimeProvider.System, NullLogger.Instance)
        {
        }

        public bool HidesToolCalls { get; set; }

        public Func<Task> HandleRunAsync { get; set; }

        protected override Task HandleRunAgentAsync(AGUIChatTurn turn, IServiceProvider services, CancellationToken cancellationToken)
        {
            return HandleRunAsync();
        }

        protected override AIChatResponseMessageDetailed CreateSessionMessage(AIChatSessionPrompt prompt)
        {
            var message = base.CreateSessionMessage(prompt);

            if (HidesToolCalls)
            {
                message.ToolCalls = null;
            }

            return message;
        }
    }
}
