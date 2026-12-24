using System.Text.Json;
using System.Threading.Channels;
using CrestApps.Core.AI.Chat;
using CrestApps.Core.AI.Chat.AGUI;
using CrestApps.Core.AI.Chat.Hubs;
using CrestApps.Core.AI.Handlers;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.AI.Security;
using CrestApps.Core.Tests.Support;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.Tests.Framework.Mvc;

/// <summary>
/// What the AI chat hub keeps of an answer the user stops, and what the next message then finds.
/// </summary>
public sealed class AIChatHubStoppedTurnTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RunAgent_WhenTheUserStopsIt_SavesWhatTheAnswerHadMarkedAsStopped()
    {
        await using var host = new ChatTurnTestHost();
        using var stop = new CancellationTokenSource();

        var events = host.Run("Tell me a story.", stop.Token);
        var answer = await host.NextAnswerAsync(TestToken);

        answer.Write(ChatRole.Assistant, new FunctionCallContent("c1", "find_story"));
        answer.Write(ChatRole.Tool, new FunctionResultContent("c1", "A fox."));
        answer.Write("Once upon");
        answer.Write(" a time");
        await WaitForTextAsync(events, " a time");

        stop.Cancel();
        await ChatTurnTestHost.ReadToEndAsync(events, TestToken);

        var saved = host.SavedPrompts[^1];

        Assert.Equal(ChatRole.Assistant, saved.Role);
        Assert.Equal("Once upon a time", saved.Content);
        Assert.True(saved.IsStopped);
        Assert.True(saved.TryGet<ChatTurnToolActivity>(out var activity));

        var toolCall = Assert.Single(activity.ToolCalls);
        Assert.Equal(ChatTurnToolCallStatus.Completed, toolCall.Status);
        Assert.Equal("A fox.", toolCall.Result);

        // The turn did not complete, so what runs after a complete turn does not run.
        Assert.Empty(host.CompletedTurns);
    }

    [Fact]
    public async Task SendMessage_WhenTheUserStopsIt_SavesWhatTheAnswerHadMarkedAsStopped()
    {
        await using var host = new ChatTurnTestHost();
        using var stop = new CancellationTokenSource();

        var messages = host.CreateHub().SendMessage(host.Profile.ItemId, "Tell me a story.", host.SessionId, sessionProfileId: null, stop.Token);
        var answer = await host.NextAnswerAsync(TestToken);

        answer.Write("Once upon");
        Assert.Equal("Once upon", (await messages.ReadAsync(TestToken)).Content);

        stop.Cancel();
        await messages.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestToken);

        var saved = host.SavedPrompts[^1];

        Assert.Equal("Once upon", saved.Content);
        Assert.True(saved.IsStopped);
    }

    [Fact]
    public async Task RunAgent_WhenTheOutputChecksBlockAStoppedAnswer_DoesNotSaveIt()
    {
        await using var host = new ChatTurnTestHost(services => services.AddSingleton(ChatTurnTestHost.CreateOutputFilter((output, _) =>
        {
            Assert.Equal("The password is", output);

            return Task.FromResult(PromptSecurityResult.Blocked("test"));
        })));
        using var stop = new CancellationTokenSource();

        var events = host.Run("What is the password?", stop.Token);
        var answer = await host.NextAnswerAsync(TestToken);

        answer.Write("The password is");
        await WaitForTextAsync(events, "The password is");

        stop.Cancel();
        await ChatTurnTestHost.ReadToEndAsync(events, TestToken);

        Assert.Equal([ChatRole.User], host.SavedPrompts.Select(prompt => prompt.Role));
    }

    [Fact]
    public async Task RunAgent_WhenStoppedWhileTheAnswerIsChecked_ChecksItAgainAndSavesIt()
    {
        var checks = 0;
        var isChecking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var host = new ChatTurnTestHost(services => services.AddSingleton(ChatTurnTestHost.CreateOutputFilter(async (_, cancellationToken) =>
        {
            if (++checks == 1)
            {
                isChecking.SetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return PromptSecurityResult.Safe;
        })));
        using var stop = new CancellationTokenSource();

        var events = host.Run("Hi", stop.Token);
        var answer = await host.NextAnswerAsync(TestToken);

        answer.Write("Hello there.");
        answer.Complete();
        await isChecking.Task.WaitAsync(TimeSpan.FromSeconds(10), TestToken);

        stop.Cancel();
        await ChatTurnTestHost.ReadToEndAsync(events, TestToken);

        Assert.Equal(2, checks);
        Assert.Equal("Hello there.", host.SavedPrompts[^1].Content);
        Assert.True(host.SavedPrompts[^1].IsStopped);
    }

    [Fact]
    public async Task RunAgent_WhenStoppedWithCallsThatWait_LeavesNothingToResume()
    {
        await using var host = new ChatTurnTestHost();
        using var stop = new CancellationTokenSource();

        var events = host.Run("Delete the order.", stop.Token);
        var answer = await host.NextAnswerAsync(TestToken);

        answer.Write("I will look it up and delete it.");
        answer.Write(ChatRole.Assistant, new FunctionCallContent("c1", "find_order"));
#pragma warning disable MEAI001 // Tool approvals are a preview API of Microsoft.Extensions.AI.
        answer.Write(ChatRole.Assistant, new ToolApprovalRequestContent("a1", new FunctionCallContent("c2", "delete_order")));
#pragma warning restore MEAI001
        await WaitForAsync(events, evt => evt.GetRawText().Contains("c2", StringComparison.Ordinal));

        stop.Cancel();
        await ChatTurnTestHost.ReadToEndAsync(events, TestToken);

        Assert.True(host.SavedPrompts[^1].TryGet<ChatTurnToolActivity>(out var activity));
        Assert.False(activity.HasPendingCalls);
        Assert.Equal(["c1", "c2"], activity.ToolCalls.Select(call => call.CallId));
        Assert.All(activity.ToolCalls, call => Assert.Equal(ChatTurnToolCallStatus.Stopped, call.Status));

        // The call that waited for the person never ran.
        Assert.Equal([StoppedAnswer.InterruptedResult, null], activity.ToolCalls.Select(call => call.Result));

        // The person answers the approval after all.
        var resumed = host.CreateHub().RunAgent(host.CreateInput(new
        {
            resume = new[] { new { interruptId = "a1", status = "resolved", payload = new { approved = true } } },
        }), TestToken);
        var resumedEvents = await ChatTurnTestHost.ReadToEndAsync(resumed, TestToken);

        var error = Assert.Single(resumedEvents, evt => GetEventType(evt) == "RUN_ERROR");
        Assert.Equal("There is nothing waiting for an answer in this chat.", error.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("I will send it.")]
    public async Task RunAgent_WhenStoppedDuringAToolCall_TellsTheModelThatItMayHaveRun(string text)
    {
        await using var host = new ChatTurnTestHost();
        using var stop = new CancellationTokenSource();

        var events = host.Run("Send the email.", stop.Token);
        var answer = await host.NextAnswerAsync(TestToken);

        answer.Write(text);
        answer.Write(ChatRole.Assistant, new FunctionCallContent("c1", "find_address"));
        answer.Write(ChatRole.Tool, new FunctionResultContent("c1", "jo@example.com"));
        answer.Write(ChatRole.Assistant, new FunctionCallContent("c2", "send_email"));
        await WaitForAsync(events, evt => evt.GetRawText().Contains("c2", StringComparison.Ordinal));

        stop.Cancel();
        await ChatTurnTestHost.ReadToEndAsync(events, TestToken);
        Assert.True(host.SavedPrompts[^1].IsStopped);

        var nextEvents = host.Run("Did you send it?", CancellationToken.None);
        var next = await host.NextAnswerAsync(TestToken);

        next.Write("Let me check.");
        next.Complete();
        await ChatTurnTestHost.ReadToEndAsync(nextEvents, TestToken);

        Assert.Equal(
            ["jo@example.com", StoppedAnswer.InterruptedResult],
            next.History.SelectMany(message => message.Contents).OfType<FunctionResultContent>().Select(result => result.Result));
        Assert.Equal(["c1", "c2"], next.History.SelectMany(message => message.Contents).OfType<FunctionCallContent>().Select(call => call.CallId));
    }

    [Theory]
    [InlineData("")]
    [InlineData("I will send it.")]
    public async Task RunAgent_WhenStoppedAfterACallThatFailed_KeepsTheCallAsFailed(string text)
    {
        await using var host = new ChatTurnTestHost();
        using var stop = new CancellationTokenSource();

        var events = host.Run("Send the email.", stop.Token);
        var answer = await host.NextAnswerAsync(TestToken);

        answer.Write(text);
        answer.Write(ChatRole.Assistant, new FunctionCallContent("c1", "send_email"));
        answer.Write(ChatRole.Tool, ToolCallFailures.Mark(new FunctionResultContent("c1", "The address does not exist.")));
        await WaitForAsync(events, evt => evt.GetRawText().Contains("The address does not exist.", StringComparison.Ordinal));

        stop.Cancel();
        await ChatTurnTestHost.ReadToEndAsync(events, TestToken);

        Assert.True(host.SavedPrompts[^1].IsStopped);
        Assert.True(host.SavedPrompts[^1].TryGet<ChatTurnToolActivity>(out var activity));

        var call = Assert.Single(activity.ToolCalls);
        Assert.Equal(ChatTurnToolCallStatus.Failed, call.Status);
        Assert.Equal("The address does not exist.", call.Result);
    }

    [Fact]
    public async Task RunAgent_WhenStoppedDuringItsFirstToolCall_SavesTheCall()
    {
        await using var host = new ChatTurnTestHost();
        using var stop = new CancellationTokenSource();

        var events = host.Run("Send the email.", stop.Token);
        var answer = await host.NextAnswerAsync(TestToken);

        answer.Write(ChatRole.Assistant, new FunctionCallContent("c1", "send_email"));
        await WaitForAsync(events, evt => evt.GetRawText().Contains("c1", StringComparison.Ordinal));

        stop.Cancel();
        await ChatTurnTestHost.ReadToEndAsync(events, TestToken);

        Assert.True(host.SavedPrompts[^1].IsStopped);
        Assert.True(host.SavedPrompts[^1].TryGet<ChatTurnToolActivity>(out var activity));
        Assert.Equal(StoppedAnswer.InterruptedResult, Assert.Single(activity.ToolCalls).Result);
    }

    [Fact]
    public async Task RunAgent_WhenStoppedDuringAnApprovedCall_DoesNotAskForTheApprovalAgain()
    {
        await using var host = new ChatTurnTestHost();
        using var stop = new CancellationTokenSource();
        var approval = new { resume = new[] { new { interruptId = "a1", status = "resolved", payload = new { approved = true } } } };

        var events = host.Run("Delete the order.", CancellationToken.None);
        var answer = await host.NextAnswerAsync(TestToken);

#pragma warning disable MEAI001 // Tool approvals are a preview API of Microsoft.Extensions.AI.
        answer.Write(ChatRole.Assistant, new ToolApprovalRequestContent("a1", new FunctionCallContent("c1", "delete_order")));
#pragma warning restore MEAI001
        answer.Complete();
        await ChatTurnTestHost.ReadToEndAsync(events, TestToken);

        var resumedEvents = host.CreateHub().RunAgent(host.CreateInput(approval), stop.Token);
        var resumed = await host.NextAnswerAsync(TestToken);

        // The tool-calling loop writes the approved call before it runs it.
        resumed.Write(ChatRole.Assistant, new FunctionCallContent("c1", "delete_order"));
        await WaitForAsync(resumedEvents, evt => evt.GetProperty("type").GetString() == "TOOL_CALL_START");

        stop.Cancel();
        await ChatTurnTestHost.ReadToEndAsync(resumedEvents, TestToken);

        // Asking again could run it twice.
        var again = await ChatTurnTestHost.ReadToEndAsync(host.CreateHub().RunAgent(host.CreateInput(approval), TestToken), TestToken);

        Assert.Single(again, evt => GetEventType(evt) == "RUN_ERROR");
        Assert.True(host.SavedPrompts[^1].TryGet<ChatTurnToolActivity>(out var activity));
        Assert.Equal(StoppedAnswer.InterruptedResult, Assert.Single(activity.ToolCalls).Result);
    }

    [Fact]
    public async Task RunAgent_WhenStoppedBeforeTheAnswerHadAnything_SavesNoAnswer()
    {
        await using var host = new ChatTurnTestHost();
        using var stop = new CancellationTokenSource();

        var events = host.Run("Hi", stop.Token);
        await host.NextAnswerAsync(TestToken);

        stop.Cancel();
        await ChatTurnTestHost.ReadToEndAsync(events, TestToken);

        Assert.Equal([ChatRole.User], host.SavedPrompts.Select(prompt => prompt.Role));
    }

    [Fact]
    public async Task RunAgent_WhenTheConnectionDrops_GoesOnAndSavesTheWholeAnswer()
    {
        await using var host = new ChatTurnTestHost();
        using var connection = new CancellationTokenSource();
        using var stream = new CancellationTokenSource();

        var events = host.Run("Hi", stream.Token, connection);
        var answer = await host.NextAnswerAsync(TestToken);

        answer.Write("Hello");
        await WaitForTextAsync(events, "Hello");

        connection.Cancel();
        stream.Cancel();

        answer.Write(" there.");
        answer.Complete();
        await ChatTurnTestHost.ReadToEndAsync(events, TestToken);

        Assert.Equal("Hello there.", host.SavedPrompts[^1].Content);
        Assert.False(host.SavedPrompts[^1].IsStopped);
    }

    [Fact]
    public async Task RunAgent_WhenTheConnectionDropsAndTheRunTakesTooLong_SavesWhatItHadMarkedAsStopped()
    {
        await using var host = new ChatTurnTestHost(services => services.Configure<AGUIChatOptions>(options => options.DisconnectedRunTimeout = TimeSpan.FromMilliseconds(100)));
        using var connection = new CancellationTokenSource();
        using var stream = new CancellationTokenSource();

        var events = host.Run("Hi", stream.Token, connection);
        var answer = await host.NextAnswerAsync(TestToken);

        answer.Write("Hello");
        await WaitForTextAsync(events, "Hello");

        connection.Cancel();
        stream.Cancel();
        await ChatTurnTestHost.ReadToEndAsync(events, TestToken);

        Assert.Equal([ChatRole.User, ChatRole.Assistant], host.SavedPrompts.Select(prompt => prompt.Role));
        Assert.Equal("Hello", host.SavedPrompts[^1].Content);
        Assert.True(host.SavedPrompts[^1].IsStopped);
    }

    [Fact]
    public async Task RunAgent_WhenStoppedAndTheConnectionDropsRightAfter_IsStopped()
    {
        await using var host = new ChatTurnTestHost();
        using var connection = new CancellationTokenSource();
        using var stream = new CancellationTokenSource();

        var events = host.Run("Hi", stream.Token, connection);
        var answer = await host.NextAnswerAsync(TestToken);

        answer.Write("Hello");
        await WaitForTextAsync(events, "Hello");

        // The user stops the answer and reloads the page.
        stream.Cancel();
        connection.Cancel();
        await ChatTurnTestHost.ReadToEndAsync(events, TestToken);

        Assert.Equal("Hello", host.SavedPrompts[^1].Content);
        Assert.True(host.SavedPrompts[^1].IsStopped);
    }

    [Fact]
    public async Task SendMessage_WhenStoppedAndTheConnectionDropsRightAfter_SavesWhatItHadMarkedAsStopped()
    {
        await using var host = new ChatTurnTestHost();
        using var connection = new CancellationTokenSource();
        using var stream = new CancellationTokenSource();

        var messages = host.CreateHub(connection).SendMessage(host.Profile.ItemId, "Hi", host.SessionId, sessionProfileId: null, stream.Token);
        var answer = await host.NextAnswerAsync(TestToken);

        answer.Write("Hello");
        await messages.ReadAsync(TestToken);

        stream.Cancel();
        connection.Cancel();
        await messages.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestToken);

        Assert.Equal("Hello", host.SavedPrompts[^1].Content);
        Assert.True(host.SavedPrompts[^1].IsStopped);
    }

    [Fact]
    public async Task SendMessage_WhenTheConnectionDrops_SavesNoAnswer()
    {
        await using var host = new ChatTurnTestHost();
        using var connection = new CancellationTokenSource();
        using var stream = new CancellationTokenSource();

        var messages = host.CreateHub(connection).SendMessage(host.Profile.ItemId, "Hi", host.SessionId, sessionProfileId: null, stream.Token);
        var answer = await host.NextAnswerAsync(TestToken);

        answer.Write("Hello");
        await messages.ReadAsync(TestToken);

        connection.Cancel();
        stream.Cancel();
        await messages.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestToken);

        Assert.Equal([ChatRole.User], host.SavedPrompts.Select(prompt => prompt.Role));
    }

    [Fact]
    public async Task RunAgent_StartedRightAfterAStop_SeesTheStoppedAnswerInItsHistory()
    {
        var isChecking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The check of the stopped answer takes a while, so the next turn starts long before it is saved.
        await using var host = new ChatTurnTestHost(services => services.AddSingleton(ChatTurnTestHost.CreateOutputFilter(async (_, cancellationToken) =>
        {
            isChecking.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);

            return PromptSecurityResult.Safe;
        })));
        using var stop = new CancellationTokenSource();

        var stoppedEvents = host.Run("Tell me about foxes.", stop.Token);
        var stoppedAnswer = await host.NextAnswerAsync(TestToken);

        stoppedAnswer.Write("Foxes are small");
        await WaitForTextAsync(stoppedEvents, "Foxes are small");

        stop.Cancel();
        host.Run("Now about wolves.", TestToken);
        await isChecking.Task.WaitAsync(TimeSpan.FromSeconds(10), TestToken);

        var nextAnswerTask = host.NextAnswerAsync(TestToken);
        await Task.Delay(TimeSpan.FromMilliseconds(200), TestToken);
        Assert.False(nextAnswerTask.IsCompleted);

        release.SetResult();

        var nextAnswer = await nextAnswerTask;

        Assert.Equal(
            ["Tell me about foxes.", "Foxes are small", "Now about wolves."],
            nextAnswer.History.Select(message => message.Text));
    }

    [Fact]
    public async Task RunAgent_StartedAfterAStopThatCameTooLate_WaitsUntilTheCompletedTurnHasSavedEverything()
    {
        var isExtracting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The answer is complete, and the data extraction takes longer than a stopped turn is waited for.
        await using var host = new ChatTurnTestHost(services => services.AddSingleton<IAIChatSessionHandler>(new TestSessionHandler(async context =>
        {
            isExtracting.TrySetResult();
            await release.Task;
            context.ChatSession.ExtractedData["email"] = new ExtractedFieldState { Values = ["jo@example.com"] };
        })))
        {
            TimeProvider = new FastTimeProvider(),
        };
        using var stop = new CancellationTokenSource();

        var stoppedEvents = host.Run("I am jo@example.com. Order a leash.", stop.Token);
        var completeAnswer = await host.NextAnswerAsync(TestToken);

        completeAnswer.Write("Ordered.");
        completeAnswer.Complete();
        await isExtracting.Task.WaitAsync(TimeSpan.FromSeconds(10), TestToken);

        stop.Cancel();
        host.Run("Make it two.", TestToken);

        var nextAnswerTask = host.NextAnswerAsync(TestToken);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestToken);
        Assert.False(nextAnswerTask.IsCompleted);

        release.SetResult();

        var nextAnswer = await nextAnswerTask;

        Assert.Equal(["jo@example.com"], nextAnswer.Context.ChatSession.ExtractedData["email"].Values);
        Assert.Equal(
            ["I am jo@example.com. Order a leash.", "Ordered.", "Make it two."],
            nextAnswer.History.Select(message => message.Text));
        Assert.False(host.SavedPrompts[1].IsStopped);
    }

    [Fact]
    public async Task RunAgent_StartedAfterAStop_DoesNotWaitForeverForTheCheckOfTheStoppedAnswer()
    {
        await using var host = new ChatTurnTestHost(services => services.AddSingleton(ChatTurnTestHost.CreateOutputFilter(async (_, _) =>
        {
            await Task.Delay(Timeout.Infinite, TestToken);

            return PromptSecurityResult.Safe;
        })))
        {
            TimeProvider = new FastTimeProvider(),
        };
        using var stop = new CancellationTokenSource();

        var stoppedEvents = host.Run("Tell me about foxes.", stop.Token);
        var stoppedAnswer = await host.NextAnswerAsync(TestToken);

        stoppedAnswer.Write("Foxes are small");
        await WaitForTextAsync(stoppedEvents, "Foxes are small");

        stop.Cancel();
        host.Run("Now about wolves.", TestToken);

        var nextAnswer = await host.NextAnswerAsync(TestToken);

        Assert.Equal(["Tell me about foxes.", "Now about wolves."], nextAnswer.History.Select(message => message.Text));
    }

    [Fact]
    public async Task RunAgent_WhenASessionHandlerWrites_ReleasesTheStoreBeforeTheNextHandlerWaitsForAModel()
    {
        bool? holdsConnection = null;

        await using var host = new ChatTurnTestHost(services => services
            .AddScoped<IAIChatSessionHandler>(provider => new TestSessionHandler(context =>
            {
                provider.GetRequiredService<TestStoreSession>().Stage("The analytics of the session.");

                return Task.CompletedTask;
            }))
            .AddScoped<IAIChatSessionHandler>(provider => new TestSessionHandler(context =>
            {
                holdsConnection = provider.GetRequiredService<TestStoreSession>().HoldsConnection;

                return Task.CompletedTask;
            })));

        var events = host.Run("Hi", TestToken);
        var answer = await host.NextAnswerAsync(TestToken);

        answer.Write("Hello there.");
        answer.Complete();
        await ChatTurnTestHost.ReadToEndAsync(events, TestToken);

        Assert.False(holdsConnection);
    }

    [Fact]
    public async Task RunAgent_WhileAnotherTurnGoesOn_DoesNotWaitForIt()
    {
        await using var host = new ChatTurnTestHost();

        host.Run("First tab.", TestToken);
        await host.NextAnswerAsync(TestToken);

        host.Run("Second tab.", TestToken);
        var answer = await host.NextAnswerAsync(TestToken);

        Assert.Equal(["First tab.", "Second tab."], answer.History.Select(message => message.Text));
    }

    [Fact]
    public async Task RunAgent_WhenTheModelFails_TellsTheClientTheTurnFailed()
    {
        await using var host = new ChatTurnTestHost();

        var events = host.Run("Hi", TestToken);
        var answer = await host.NextAnswerAsync(TestToken);

        answer.Complete();

        Assert.Contains(
            await ChatTurnTestHost.ReadToEndAsync(events, TestToken),
            evt => GetEventType(evt) == "CUSTOM" && evt.GetProperty("name").GetString() == AGUIChatTurn.TurnFailedEventName);
    }

    private static string GetEventType(JsonElement evt)
    {
        return evt.GetProperty("type").GetString();
    }

    private static Task WaitForTextAsync(ChannelReader<JsonElement> events, string text)
    {
        return WaitForAsync(events, evt => GetEventType(evt) == "TEXT_MESSAGE_CONTENT" && evt.GetProperty("delta").GetString() == text);
    }

    private static async Task WaitForAsync(ChannelReader<JsonElement> events, Func<JsonElement, bool> isMatch)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        while (!isMatch(await events.ReadAsync(timeout.Token)))
        {
        }
    }

    private sealed class TestSessionHandler(Func<ChatMessageCompletedContext, Task> onCompleted) : AIChatSessionHandlerBase
    {
        public override Task MessageCompletedAsync(ChatMessageCompletedContext context, CancellationToken cancellationToken = default)
        {
            return onCompleted(context);
        }
    }

    /// <summary>
    /// A clock whose timers are a thousand times as fast, so a limit of seconds is over after milliseconds.
    /// </summary>
    private sealed class FastTimeProvider : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
        {
            return new FastTimer(base.CreateTimer(callback, state, Shorten(dueTime), Shorten(period)));
        }

        private static TimeSpan Shorten(TimeSpan time)
        {
            return time == Timeout.InfiniteTimeSpan ? time : time / 1000;
        }

        private sealed class FastTimer(ITimer timer) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                return timer.Change(Shorten(dueTime), Shorten(period));
            }

            public void Dispose()
            {
                timer.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                return timer.DisposeAsync();
            }
        }
    }
}
