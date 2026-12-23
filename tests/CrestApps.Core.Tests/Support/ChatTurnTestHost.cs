using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Chat;
using CrestApps.Core.AI.Chat.AGUI;
using CrestApps.Core.AI.Chat.Hubs;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.ResponseHandling;
using CrestApps.Core.AI.Security;
using CrestApps.Core.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CrestApps.Core.Tests.Support;

/// <summary>
/// Runs turns of the AI chat hub against an in-memory store that outlives each turn's scope. The test writes the parts of
/// the answer itself, so it decides when a turn is stopped.
/// </summary>
internal sealed class ChatTurnTestHost : IAsyncDisposable
{
    public const string ConnectionId = "connection";

    private const string UserId = "owner";

    private readonly ServiceProvider _services;
    private readonly List<AsyncServiceScope> _scopes = [];

    public ChatTurnTestHost(Action<IServiceCollection> configure = null)
    {
        // The turns of a conversation are found by its id, so the tests that run at the same time each have their own.
        Session = new AIChatSession
        {
            SessionId = Guid.NewGuid().ToString("n"),
            ProfileId = Profile.ItemId,
            Title = "Existing title",
            Status = ChatSessionStatus.Active,
            UserId = UserId,
        };

        var handlerMock = new Mock<IChatResponseHandler>();
        handlerMock
            .Setup(handler => handler.HandleAsync(It.IsAny<ChatResponseHandlerContext>(), It.IsAny<CancellationToken>()))
            .Returns<ChatResponseHandlerContext, CancellationToken>((context, _) =>
            {
                var answer = new TestAnswer(context);

                Answers.Writer.TryWrite(answer);

                return Task.FromResult(ChatResponseHandlerResult.Streaming(StreamAnswer?.Invoke(answer) ?? answer.ReadAsync(CancellationToken.None)));
            });

        var handlerResolverMock = new Mock<IChatResponseHandlerResolver>();
        handlerResolverMock
            .Setup(resolver => resolver.Resolve(It.IsAny<string>(), It.IsAny<ChatMode>()))
            .Returns(handlerMock.Object);

        var profileManagerMock = new Mock<IAIProfileManager>();
        profileManagerMock
            .Setup(manager => manager.FindByIdAsync(Profile.ItemId, It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<AIProfile>(Profile));

        var sessionHandlerMock = new Mock<IAIChatSessionHandler>();
        sessionHandlerMock
            .Setup(handler => handler.MessageCompletedAsync(It.IsAny<ChatMessageCompletedContext>(), It.IsAny<CancellationToken>()))
            .Returns<ChatMessageCompletedContext, CancellationToken>((context, _) =>
            {
                CompletedTurns.Add(context);

                return Task.CompletedTask;
            });

        var services = new ServiceCollection()
            .AddSingleton(profileManagerMock.Object)
            .AddSingleton(handlerResolverMock.Object)
            .AddSingleton(sessionHandlerMock.Object)
            .AddSingleton<TestStoreDatabase>()
            .AddScoped<TestStoreSession>()
            .AddScoped<IStoreCommitter>(provider => provider.GetRequiredService<TestStoreSession>())
            .AddScoped(provider => CreateSessionManager(provider.GetRequiredService<TestStoreSession>()))
            .AddScoped(provider => CreatePromptStore(provider.GetRequiredService<TestStoreSession>()));

        configure?.Invoke(services);

        _services = services.BuildServiceProvider();
    }

    public AIProfile Profile { get; } = new() { ItemId = "profile-1", Type = AIProfileType.Chat };

    public AIChatSession Session { get; }

    public string SessionId => Session.SessionId;

    /// <summary>
    /// Gets or sets a value indicating whether the user deleted the session.
    /// </summary>
    public bool IsSessionDeleted { get; set; }

    /// <summary>
    /// Gets the sessions a message started because it could not go on in an existing one.
    /// </summary>
    public List<AIChatSession> StartedSessions { get; } = [];

    /// <summary>
    /// Gets the sessions that were sent to every page that shows the session.
    /// </summary>
    public Channel<object> SentToPages { get; } = Channel.CreateUnbounded<object>();

    public List<ChatMessageCompletedContext> CompletedTurns { get; } = [];

    /// <summary>
    /// Gets or sets the clock of the hubs.
    /// </summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>
    /// Gets or sets what streams an answer, instead of the parts the test writes.
    /// </summary>
    public Func<TestAnswer, IAsyncEnumerable<ChatResponseUpdate>> StreamAnswer { get; set; }

    /// <summary>
    /// Gets the messages that were committed, in the order they were saved.
    /// </summary>
    public IReadOnlyList<AIChatSessionPrompt> SavedPrompts => _services.GetRequiredService<TestStoreDatabase>().Committed
        .OfType<AIChatSessionPrompt>()
        .Distinct()
        .ToList();

    /// <summary>
    /// Gets how many times something was committed.
    /// </summary>
    public int SavedEntries => _services.GetRequiredService<TestStoreDatabase>().Committed.Count;

    /// <summary>
    /// Gets or sets what names a session that has no title.
    /// </summary>
    public Func<Task<string>> GenerateTitle { get; set; }

    private Channel<TestAnswer> Answers { get; } = Channel.CreateUnbounded<TestAnswer>();

    /// <summary>
    /// Waits for the next turn to ask the model.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<TestAnswer> NextAnswerAsync(CancellationToken cancellationToken)
    {
        return await Answers.Reader.ReadAsync(cancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
    }

    /// <summary>
    /// Creates the hub that serves one invocation.
    /// </summary>
    /// <param name="connection">Cancelled when the connection drops.</param>
    /// <param name="userId">The id of the caller, or <see langword="null"/> for one who is not signed in.</param>
    /// <param name="connectionId">The id of the connection.</param>
    public ChatTurnTestHub CreateHub(CancellationTokenSource connection = null, string userId = UserId, string connectionId = ConnectionId)
    {
        var caller = new Mock<IAIChatHubClient>();
        var pages = new Mock<IAIChatHubClient>();
        var clients = new Mock<IHubCallerClients<IAIChatHubClient>>();

        clients.SetupGet(value => value.Caller).Returns(caller.Object);
        clients.Setup(value => value.Group(It.IsAny<string>())).Returns(pages.Object);
        pages
            .Setup(value => value.LoadSession(It.IsAny<object>()))
            .Returns<object>(session =>
            {
                SentToPages.Writer.TryWrite(session);

                return Task.CompletedTask;
            });

        var identity = userId is null
            ? new System.Security.Claims.ClaimsIdentity()
            : new System.Security.Claims.ClaimsIdentity([new(System.Security.Claims.ClaimTypes.NameIdentifier, userId)], "test");
        var context = new Mock<HubCallerContext>();

        context.SetupGet(value => value.ConnectionId).Returns(connectionId);
        context.SetupGet(value => value.ConnectionAborted).Returns(connection?.Token ?? CancellationToken.None);
        context.SetupGet(value => value.User).Returns(new System.Security.Claims.ClaimsPrincipal(identity));

        var scope = _services.CreateAsyncScope();

        _scopes.Add(scope);

        var hub = new ChatTurnTestHub(scope.ServiceProvider, TimeProvider)
        {
            Clients = clients.Object,
            Context = context.Object,
            Groups = new Mock<IGroupManager>().Object,
            Caller = caller,
            GenerateTitle = GenerateTitle,
        };

        // As SignalR does as soon as the stream of a client that is gone was cancelled.
        connection?.Token.Register(hub.Dispose);

        return hub;
    }

    /// <summary>
    /// Starts an AG-UI run that sends a message to the session.
    /// </summary>
    /// <param name="prompt">The message.</param>
    /// <param name="streamToken">The token of the stream.</param>
    /// <param name="connection">Cancelled when the connection drops.</param>
    /// <param name="userId">The id of the caller, or <see langword="null"/> for one who is not signed in.</param>
    /// <returns>The run's events.</returns>
    public ChannelReader<JsonElement> Run(string prompt, CancellationToken streamToken, CancellationTokenSource connection = null, string userId = UserId)
    {
        return CreateHub(connection, userId).RunAgent(CreateInput(new { messages = new[] { new { id = "u", role = "user", content = prompt } } }), streamToken);
    }

    /// <summary>
    /// Creates the input of an AG-UI run in the session.
    /// </summary>
    /// <param name="input">The parts of the input the run is about.</param>
    public JsonElement CreateInput(object input)
    {
        var values = JsonSerializer.SerializeToNode(input).AsObject();

        values["threadId"] ??= SessionId;
        values["runId"] ??= Guid.NewGuid().ToString("n");
        values["messages"] ??= new System.Text.Json.Nodes.JsonArray();
        values["tools"] ??= new System.Text.Json.Nodes.JsonArray();
        values["context"] ??= new System.Text.Json.Nodes.JsonArray();
        values["forwardedProps"] ??= new System.Text.Json.Nodes.JsonObject { ["profileId"] = Profile.ItemId };

        return JsonSerializer.SerializeToElement(values);
    }

    /// <summary>
    /// Reads a run's events until it ended.
    /// </summary>
    /// <param name="reader">The run's events.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public static async Task<List<JsonElement>> ReadToEndAsync(ChannelReader<JsonElement> reader, CancellationToken cancellationToken)
    {
        var events = new List<JsonElement>();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        await foreach (var evt in reader.ReadAllAsync(timeout.Token))
        {
            events.Add(evt);
        }

        return events;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var scope in _scopes)
        {
            await scope.DisposeAsync();
        }

        await _services.DisposeAsync();
    }

    private IAIChatSessionManager CreateSessionManager(TestStoreSession storeSession)
    {
        var sessionManagerMock = new Mock<IAIChatSessionManager>();
        sessionManagerMock
            .Setup(manager => manager.FindAsync(SessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => IsSessionDeleted ? null : Session);
        sessionManagerMock
            .Setup(manager => manager.FindByIdAsync(SessionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => IsSessionDeleted ? null : Session);
        sessionManagerMock
            .Setup(manager => manager.NewAsync(It.IsAny<AIProfile>(), It.IsAny<NewAIChatSessionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var session = new AIChatSession { SessionId = Guid.NewGuid().ToString("n"), ProfileId = Profile.ItemId, Title = "New chat" };

                StartedSessions.Add(session);

                return session;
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

    private IAIChatSessionPromptStore CreatePromptStore(TestStoreSession storeSession)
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
            .Setup(store => store.UpdateAsync(It.IsAny<AIChatSessionPrompt>(), It.IsAny<CancellationToken>()))
            .Returns<AIChatSessionPrompt, CancellationToken>((prompt, _) =>
            {
                storeSession.Stage(prompt);

                return ValueTask.CompletedTask;
            });
        promptStoreMock
            .Setup(store => store.FindByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, CancellationToken>((id, _) => new ValueTask<AIChatSessionPrompt>(SavedPrompts.FirstOrDefault(prompt => prompt.ItemId == id)));
        promptStoreMock
            .Setup(store => store.GetPromptsBeforeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .CallBase();
        promptStoreMock
            .Setup(store => store.GetPromptsAsync(It.IsAny<string>()))
            .ReturnsAsync(() => SavedPrompts
                .Concat(storeSession.GetStaged<AIChatSessionPrompt>())
                .Distinct()
                .OrderBy(prompt => prompt.CreatedUtc)
                .ToList());

        return promptStoreMock.Object;
    }

    /// <summary>
    /// Creates an output filter that decides with a function.
    /// </summary>
    /// <param name="validateAsync">Checks an answer.</param>
    public static IOutputSecurityFilter CreateOutputFilter(Func<string, CancellationToken, Task<PromptSecurityResult>> validateAsync)
    {
        var filter = new Mock<IOutputSecurityFilter>();
        filter
            .Setup(value => value.ValidateOutputAsync(It.IsAny<OutputSecurityContext>(), It.IsAny<CancellationToken>()))
            .Returns<OutputSecurityContext, CancellationToken>((context, cancellationToken) => validateAsync(context.Output, cancellationToken));

        return filter.Object;
    }
}

/// <summary>
/// The answer of one turn. The test writes its parts.
/// </summary>
internal sealed class TestAnswer
{
    private readonly Channel<ChatResponseUpdate> _updates = Channel.CreateUnbounded<ChatResponseUpdate>();

    public TestAnswer(ChatResponseHandlerContext context)
    {
        Context = context;
        History = context.ConversationHistory.ToList();
    }

    public ChatResponseHandlerContext Context { get; }

    /// <summary>
    /// Gets the conversation the model was asked to answer.
    /// </summary>
    public IReadOnlyList<ChatMessage> History { get; }

    public void Write(string text)
    {
        _updates.Writer.TryWrite(new ChatResponseUpdate(ChatRole.Assistant, text));
    }

    public void Write(ChatRole role, params AIContent[] contents)
    {
        _updates.Writer.TryWrite(new ChatResponseUpdate(role, contents));
    }

    public void Complete()
    {
        _updates.Writer.TryComplete();
    }

    public async IAsyncEnumerable<ChatResponseUpdate> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var update in _updates.Reader.ReadAllAsync(cancellationToken))
        {
            yield return update;
        }
    }
}

/// <summary>
/// The AI chat hub of a <see cref="ChatTurnTestHost"/>.
/// </summary>
internal sealed class ChatTurnTestHub : AIChatHubCore<IAIChatHubClient>
{
    public ChatTurnTestHub(IServiceProvider services, TimeProvider timeProvider)
        : base(services, timeProvider, NullLogger.Instance)
    {
    }

    public Mock<IAIChatHubClient> Caller { get; init; }

    public Func<Task<string>> GenerateTitle { get; init; }

    /// <inheritdoc />
    protected override Task<string> GenerateSessionTitleAsync(IServiceProvider services, AIProfile profile, string userPrompt)
    {
        return GenerateTitle?.Invoke() ?? base.GenerateSessionTitleAsync(services, profile, userPrompt);
    }
}
