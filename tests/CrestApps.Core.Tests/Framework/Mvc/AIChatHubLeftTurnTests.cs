using System.Text.Json;
using System.Threading.Channels;
using CrestApps.Core.AI.Chat;
using CrestApps.Core.AI.Chat.AGUI;
using CrestApps.Core.AI.Handlers;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Security;
using CrestApps.Core.Tests.Support;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace CrestApps.Core.Tests.Framework.Mvc;

/// <summary>
/// What becomes of an answer of the AI chat hub whose page is gone, because it was reloaded, opened another page or was
/// closed.
/// </summary>
public sealed class AIChatHubLeftTurnTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WatchAnswer_UntilTheAnswerEnded_SaysThatItIsBeingWritten()
    {
        await using var host = new ChatTurnTestHost();
        using var page = new Page();

        var events = host.Run("Hi", page.StreamToken, page.Connection);
        var answer = await host.NextAnswerAsync(TestToken);

        // The page shows that answer itself.
        Assert.False(await host.CreateHub(connectionId: "other-tab").WatchAnswer(host.SessionId));

        page.Leave();
        Assert.True(await host.CreateHub(connectionId: "new-page").WatchAnswer(host.SessionId));

        answer.Write("Hello.");
        answer.Complete();

        // The pages are told once it is saved, and nothing is left of it.
        await WaitUntilPagesAreToldAsync(host);
        Assert.Equal("Hello.", host.SavedPrompts[^1].Content);
        Assert.False(host.SavedPrompts[^1].IsStopped);
        Assert.False(await host.CreateHub(connectionId: "new-page").WatchAnswer(host.SessionId));

        // Nobody read what was written after the page was gone, so it was not kept.
        Assert.DoesNotContain(
            await ChatTurnTestHost.ReadToEndAsync(events, TestToken),
            evt => evt.GetProperty("type").GetString() == "TEXT_MESSAGE_CONTENT");
    }

    [Fact]
    public async Task WatchAnswer_KeepsTheAnswerGoingPastTheTimeItHasWithoutAPage()
    {
        await using var host = CreateHost(TimeSpan.FromSeconds(1));
        using var page = new Page();

        host.Run("Hi", page.StreamToken, page.Connection);
        var answer = await host.NextAnswerAsync(TestToken);

        page.Leave();
        Assert.True(await host.CreateHub(connectionId: "new-page").WatchAnswer(host.SessionId));

        await Task.Delay(TimeSpan.FromSeconds(1.5), TestToken);
        answer.Write("Hello.");
        answer.Complete();

        await WaitUntilPagesAreToldAsync(host);
        Assert.Equal("Hello.", host.SavedPrompts[^1].Content);
        Assert.False(host.SavedPrompts[^1].IsStopped);
    }

    [Fact]
    public async Task RunAgent_WhenNoPageTakesOver_EndsAndLeavesNothingBehind()
    {
        await using var host = CreateHost(TimeSpan.FromMilliseconds(100));
        using var page = new Page();

        host.Run("Hi", page.StreamToken, page.Connection);
        await host.NextAnswerAsync(TestToken);

        page.Leave();

        // The model never answers.
        await WaitUntilPagesAreToldAsync(host);
        Assert.Equal([ChatRole.User], host.SavedPrompts.Select(prompt => prompt.Role));
        Assert.False(await host.CreateHub(connectionId: "new-page").WatchAnswer(host.SessionId));
    }

    [Fact]
    public async Task RunAgent_WhenAnswersMayNotGoOnWithoutAPage_EndsWithThePage()
    {
        await using var host = CreateHost(TimeSpan.Zero);
        using var page = new Page();

        host.Run("Hi", page.StreamToken, page.Connection);
        await host.NextAnswerAsync(TestToken);

        page.Leave();
        await host.CreateHub(connectionId: "new-page").WatchAnswer(host.SessionId);

        await WaitUntilPagesAreToldAsync(host);
        Assert.False(await host.CreateHub(connectionId: "new-page").WatchAnswer(host.SessionId));
    }

    [Fact]
    public async Task StopAnswer_FromThePageThatTookOver_SavesWhatTheAnswerHadMarkedAsStopped()
    {
        await using var host = new ChatTurnTestHost();
        using var page = new Page();

        var events = host.Run("Hi", page.StreamToken, page.Connection);
        var answer = await host.NextAnswerAsync(TestToken);

        answer.Write("Hello");
        await WaitForTextAsync(events, "Hello");
        page.Leave();

        await host.CreateHub(connectionId: "new-page").StopAnswer(host.SessionId);

        await WaitUntilPagesAreToldAsync(host);
        Assert.Equal("Hello", host.SavedPrompts[^1].Content);
        Assert.True(host.SavedPrompts[^1].IsStopped);
    }

    [Fact]
    public async Task StopAnswer_LeavesTheAnswerOfAnOpenPageAlone()
    {
        await using var host = new ChatTurnTestHost();
        using var page = new Page();

        var events = host.Run("Hi", page.StreamToken, page.Connection);
        var answer = await host.NextAnswerAsync(TestToken);

        await host.CreateHub(connectionId: "other-tab").StopAnswer(host.SessionId);

        answer.Write("Hello.");
        answer.Complete();
        await ChatTurnTestHost.ReadToEndAsync(events, TestToken);

        Assert.Equal("Hello.", host.SavedPrompts[^1].Content);
        Assert.False(host.SavedPrompts[^1].IsStopped);
    }

    [Fact]
    public async Task WatchAnswerAndStopAnswer_ByAnotherUser_DoNothing()
    {
        await using var host = CreateHost(TimeSpan.FromSeconds(1));
        using var page = new Page();

        host.Run("Hi", page.StreamToken, page.Connection);
        var answer = await host.NextAnswerAsync(TestToken);

        page.Leave();

        var stranger = host.CreateHub(userId: "stranger", connectionId: "strange-page");

        await stranger.StopAnswer(host.SessionId);
        Assert.False(await stranger.WatchAnswer(host.SessionId));
        Assert.True(await host.CreateHub(connectionId: "new-page").WatchAnswer(host.SessionId));

        answer.Write("Hello.");
        answer.Complete();

        await WaitUntilPagesAreToldAsync(host);
        Assert.False(host.SavedPrompts[^1].IsStopped);
    }

    /// <summary>
    /// A message sent from the page that took over, or by a page that does not know of the answer, is answered after it.
    /// </summary>
    [Fact]
    public async Task RunAgent_WhileAnAnswerGoesOnWithoutItsPage_WaitsAndSeesItInItsHistory()
    {
        await using var host = new ChatTurnTestHost();
        using var page = new Page();

        host.Run("Tell me about foxes.", page.StreamToken, page.Connection);
        var foxes = await host.NextAnswerAsync(TestToken);

        page.Leave();

        var wolvesEvents = host.Run("Now about wolves.", TestToken);
        var next = host.NextAnswerAsync(TestToken);

        await Task.Delay(TimeSpan.FromMilliseconds(500), TestToken);
        Assert.False(next.IsCompleted);

        foxes.Write("Foxes are small.");
        foxes.Complete();

        var wolves = await next;

        Assert.Equal(["Tell me about foxes.", "Foxes are small.", "Now about wolves."], wolves.History.Select(message => message.Text));

        wolves.Write("Wolves are big.");
        wolves.Complete();
        await ChatTurnTestHost.ReadToEndAsync(wolvesEvents, TestToken);

        Assert.Equal(4, host.SavedPrompts.Count);
    }

    /// <summary>
    /// The request says who a visitor without an account is, and it is over once the page is gone. The message still belongs
    /// in the visitor's session.
    /// </summary>
    [Fact]
    public async Task RunAgent_WhenAVisitorLeavesWhileTheMessageWaits_AnswersItInTheVisitorsSession()
    {
        var visitor = new TestVisitor();

        await using var host = CreateVisitorHost(visitor);
        using var firstPage = new Page();
        using var secondPage = new Page();

        host.Run("Tell me about foxes.", firstPage.StreamToken, firstPage.Connection, userId: null);
        var foxes = await host.NextAnswerAsync(TestToken);

        firstPage.Leave();
        host.Run("Now about wolves.", secondPage.StreamToken, secondPage.Connection, userId: null);
        secondPage.Leave();

        visitor.IsRequestOver = true;
        foxes.Write("Foxes are small.");
        foxes.Complete();

        var wolves = await host.NextAnswerAsync(TestToken);

        Assert.Equal(["Tell me about foxes.", "Foxes are small.", "Now about wolves."], wolves.History.Select(message => message.Text));
        Assert.Empty(host.StartedSessions);
        wolves.Complete();
    }

    /// <summary>
    /// The same for the page an answer opened, which goes on with that answer.
    /// </summary>
    [Fact]
    public async Task RunAgent_WhenAVisitorLeavesWhileAContinuationWaits_GoesOnWithTheAnswer()
    {
        var visitor = new TestVisitor();

        await using var host = CreateVisitorHost(visitor, services => services.AddSingleton<IAIChatSessionHandler>(new OpenedPageHandler()));
        using var firstPage = new Page();
        using var secondPage = new Page();

        host.Run("Open the articles.", firstPage.StreamToken, firstPage.Connection, userId: null);
        var opening = await host.NextAnswerAsync(TestToken);

        firstPage.Leave();
        host.CreateHub(secondPage.Connection, userId: null).RunAgent(
            host.CreateInput(new { forwardedProps = new { profileId = host.Profile.ItemId, continueRun = true } }),
            secondPage.StreamToken);
        secondPage.Leave();

        visitor.IsRequestOver = true;
        opening.Write("I open the articles.");
        opening.Complete();

        var next = await host.NextAnswerAsync(TestToken);

        Assert.Contains("I open the articles.", next.History.Select(message => message.Text));
        next.Complete();
    }

    /// <summary>
    /// A message whose session was deleted while it waited starts a new one, which the caller can open.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("owner")]
    public async Task RunAgent_WhenTheSessionIsDeletedWhileTheMessageWaits_StartsASessionOfTheCaller(string userId)
    {
        var visitor = new TestVisitor();

        await using var host = CreateVisitorHost(visitor);
        using var firstPage = new Page();
        using var secondPage = new Page();

        if (userId is not null)
        {
            host.Session.UserId = userId;
            host.Session.ClientId = null;
        }

        host.Run("Tell me about foxes.", firstPage.StreamToken, firstPage.Connection, userId);
        var foxes = await host.NextAnswerAsync(TestToken);

        firstPage.Leave();
        host.Run("Now about wolves.", secondPage.StreamToken, secondPage.Connection, userId);
        secondPage.Leave();

        visitor.IsRequestOver = true;
        host.IsSessionDeleted = true;
        foxes.Complete();
        (await host.NextAnswerAsync(TestToken)).Complete();

        var session = Assert.Single(host.StartedSessions);

        Assert.Equal(userId, session.UserId);
        Assert.Equal(userId is null ? visitor.Id : null, session.ClientId);
    }

    /// <summary>
    /// The page that waits does not have to ask about the answer before its own.
    /// </summary>
    [Fact]
    public async Task RunAgent_WhileItWaitsForAnAnswerWithoutAPage_KeepsThatAnswerGoing()
    {
        await using var host = CreateHost(TimeSpan.FromSeconds(1));
        using var page = new Page();

        host.Run("One", page.StreamToken, page.Connection);
        var one = await host.NextAnswerAsync(TestToken);

        page.Leave();

        var events = host.Run("Two", TestToken);

        await Task.Delay(TimeSpan.FromSeconds(1.5), TestToken);
        one.Write("1");
        one.Complete();
        (await host.NextAnswerAsync(TestToken)).Complete();
        await ChatTurnTestHost.ReadToEndAsync(events, TestToken);

        Assert.Equal("1", host.SavedPrompts[1].Content);
        Assert.False(host.SavedPrompts[1].IsStopped);
    }

    [Fact]
    public async Task WatchAnswer_ForASessionThatWasDeleted_IsNoError()
    {
        await using var host = new ChatTurnTestHost();
        using var page = new Page();

        host.Run("Hi", page.StreamToken, page.Connection);
        var answer = await host.NextAnswerAsync(TestToken);

        page.Leave();
        host.IsSessionDeleted = true;

        var hub = host.CreateHub(connectionId: "new-page");

        Assert.False(await hub.WatchAnswer(host.SessionId));
        hub.Caller.Verify(caller => caller.ReceiveError(It.IsAny<string>()), Times.Never);
        answer.Complete();
    }

    /// <summary>
    /// A page that is reloaded again and again leaves several turns behind. Each waits for the ones before it only.
    /// </summary>
    [Fact]
    public async Task RunAgent_WhenSeveralAnswersGoOnWithoutTheirPages_AnswersThemInTurn()
    {
        await using var host = new ChatTurnTestHost();
        using var firstPage = new Page();
        using var secondPage = new Page();

        host.Run("One", firstPage.StreamToken, firstPage.Connection);
        var one = await host.NextAnswerAsync(TestToken);

        firstPage.Leave();
        host.Run("Two", secondPage.StreamToken, secondPage.Connection);
        secondPage.Leave();

        var events = host.Run("Three", TestToken);

        one.Write("1");
        one.Complete();

        var two = await host.NextAnswerAsync(TestToken);

        two.Write("2");
        two.Complete();

        var three = await host.NextAnswerAsync(TestToken);

        three.Write("3");
        three.Complete();
        await ChatTurnTestHost.ReadToEndAsync(events, TestToken);

        Assert.Equal(["One", "1", "Two", "2", "Three", "3"], host.SavedPrompts.Select(prompt => prompt.Content));
    }

    [Fact]
    public async Task RunAgent_WhenThePageIsReloadedBeforeTheModelIsAsked_StillAnswers()
    {
        var isNaming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var host = new ChatTurnTestHost();
        using var page = new Page();

        host.Session.Title = null;
        host.GenerateTitle = async () =>
        {
            isNaming.TrySetResult();
            await release.Task;

            return "Foxes";
        };

        host.Run("Tell me about foxes.", page.StreamToken, page.Connection);
        await isNaming.Task.WaitAsync(TimeSpan.FromSeconds(10), TestToken);

        page.Leave();
        release.SetResult();

        var answer = await host.NextAnswerAsync(TestToken);

        answer.Write("Foxes are small.");
        answer.Complete();

        await WaitUntilPagesAreToldAsync(host);
        Assert.Equal(["Tell me about foxes.", "Foxes are small."], host.SavedPrompts.Select(prompt => prompt.Content));
        Assert.Equal("Foxes", host.Session.Title);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAgent_WhenTheSessionIsDeletedAfterThePageWasGone_SavesNothing(bool isStopped)
    {
        await using var host = CreateHost(isStopped ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromMinutes(1));
        using var page = new Page();

        var events = host.Run("Hi", page.StreamToken, page.Connection);
        var answer = await host.NextAnswerAsync(TestToken);

        answer.Write("Hello.");
        await WaitForTextAsync(events, "Hello.");
        page.Leave();

        // The turn saved the session when it started.
        var savedBefore = host.SavedEntries;

        host.IsSessionDeleted = true;

        if (!isStopped)
        {
            answer.Complete();
        }

        await ChatTurnTestHost.ReadToEndAsync(events, TestToken);
        Assert.Equal(savedBefore, host.SavedEntries);
    }

    /// <summary>
    /// A message the answer took before its page was gone still joins it, unless the session was deleted since then.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SteerRun_BeforeThePageIsGone_JoinsTheAnswerUnlessTheSessionIsDeleted(bool isDeleted)
    {
        await using var host = new ChatTurnTestHost();
        using var page = new Page();
        var work = new WorkTool();
        var model = new RoundsChatClient([new TextContent("Let me look."), WorkTool.Call("c1")], [new TextContent("Went left.")]);

        host.StreamAnswer = answer => work.StreamAsync(model, answer.History);

        var events = host.Run("Find the way.", page.StreamToken, page.Connection);

        await work.WaitForCallAsync();
        Assert.True((await host.CreateHub().SteerRun(host.SessionId, "card-1", "Go left.")).IsAccepted);
        page.Leave();

        var savedBefore = host.SavedEntries;

        host.IsSessionDeleted = isDeleted;
        work.Finish("A fork.");
        await ChatTurnTestHost.ReadToEndAsync(events, TestToken);

        if (isDeleted)
        {
            Assert.Equal(savedBefore, host.SavedEntries);
        }
        else
        {
            Assert.Equal(["Find the way.", "Let me look.", "Go left.", "Went left."], host.SavedPrompts.Select(prompt => prompt.Content));
        }
    }

    private static ChatTurnTestHost CreateHost(TimeSpan timeWithoutPage)
    {
        return new ChatTurnTestHost(services => services.Configure<AGUIChatOptions>(options => options.DisconnectedRunTimeout = timeWithoutPage));
    }

    /// <summary>
    /// Creates a host whose session belongs to a visitor without an account.
    /// </summary>
    private static ChatTurnTestHost CreateVisitorHost(TestVisitor visitor, Action<IServiceCollection> configure = null)
    {
        var host = new ChatTurnTestHost(services =>
        {
            services.AddSingleton<IAIVisitorIdentityResolver>(visitor);
            configure?.Invoke(services);
        });

        host.Session.UserId = null;
        host.Session.ClientId = visitor.Id;

        return host;
    }

    private static async Task WaitUntilPagesAreToldAsync(ChatTurnTestHost host)
    {
        await host.SentToPages.Reader.ReadAsync(TestToken).AsTask().WaitAsync(TimeSpan.FromSeconds(10), TestToken);
    }

    private static async Task WaitForTextAsync(ChannelReader<JsonElement> events, string text)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        while (true)
        {
            var evt = await events.ReadAsync(timeout.Token);

            if (evt.GetProperty("type").GetString() == "TEXT_MESSAGE_CONTENT" && evt.GetProperty("delta").GetString() == text)
            {
                return;
            }
        }
    }

    /// <summary>
    /// A visitor without an account, whom the request identifies as long as it is there.
    /// </summary>
    private sealed class TestVisitor : IAIVisitorIdentityResolver
    {
        public string Id { get; } = "visitor-1";

        public bool IsRequestOver { get; set; }

        public AIVisitorIdentity Resolve()
        {
            return new AIVisitorIdentity { VisitorId = IsRequestOver ? null : Id };
        }
    }

    /// <summary>
    /// Marks an answer as one that opened another page.
    /// </summary>
    private sealed class OpenedPageHandler : AIChatSessionHandlerBase
    {
        public override Task MessageCompletedAsync(ChatMessageCompletedContext context, CancellationToken cancellationToken = default)
        {
            context.Prompts[^1].Put(new ChatTurnToolActivity { ContinuesOnNextPage = true });

            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// A page that shows an answer until it is left.
    /// </summary>
    private sealed class Page : IDisposable
    {
        private readonly CancellationTokenSource _stream = new();

        public CancellationTokenSource Connection { get; } = new();

        public CancellationToken StreamToken => _stream.Token;

        public void Leave()
        {
            // SignalR links the stream to its connection, so the connection is known to be gone first.
            Connection.Cancel();
            _stream.Cancel();
        }

        public void Dispose()
        {
            Connection.Dispose();
            _stream.Dispose();
        }
    }
}
