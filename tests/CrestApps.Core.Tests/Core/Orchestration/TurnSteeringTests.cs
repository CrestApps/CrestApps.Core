using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.Tests.Support;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.Tests.Core.Orchestration;

/// <summary>
/// How a message the user sends during a turn gets into the rounds of the tool-calling loop.
/// </summary>
public sealed class TurnSteeringTests
{
    private static readonly ChatMessage _question = new(ChatRole.User, "Start.");

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AMessageSentDuringAToolCall_IsAddedAfterItsResult_AndStaysThereInLaterRounds()
    {
        using var scope = AIInvocationScope.Begin();
        var probe = new TurnSteeringProbe(scope.Context);
        var model = new RoundsChatClient([Call("c1")], [Call("c2")], [Call("c3")], [new TextContent("Done.")]);

        await RunAsync(model, callNumber =>
        {
            if (callNumber == 1)
            {
                Assert.True(probe.Add("s1", "Go left."));
            }
        });

        Assert.Equal(["user:Start."], Describe(model.Requests[0]));
        Assert.Equal(["user:Start.", "call:c1", "result:c1", "user:<Go left.>"], Describe(model.Requests[1]));
        Assert.Equal(["user:Start.", "call:c1", "result:c1", "user:<Go left.>", "call:c2", "result:c2"], Describe(model.Requests[2]));
        Assert.Equal(
            ["user:Start.", "call:c1", "result:c1", "user:<Go left.>", "call:c2", "result:c2", "call:c3", "result:c3"],
            Describe(model.Requests[3]));
        Assert.Equal(["s1"], probe.Applied);
        Assert.Empty(probe.Steering.Close());
    }

    [Fact]
    public async Task MessagesOfDifferentRounds_EachStayAfterTheResultsTheyCameWith()
    {
        using var scope = AIInvocationScope.Begin();
        var probe = new TurnSteeringProbe(scope.Context);
        var model = new RoundsChatClient([Call("c1"), Call("c2")], [Call("c3")], [new TextContent("Done.")]);

        // The first message arrives between the two calls of one round. It waits for the results of both.
        await RunAsync(model, callNumber =>
        {
            if (callNumber != 2)
            {
                probe.Add($"s{callNumber}", $"Message {callNumber}");
            }
        });

        Assert.Equal(["user:Start.", "call:c1,c2", "result:c1,c2", "user:<Message 1>"], Describe(model.Requests[1]));
        Assert.Equal(
            ["user:Start.", "call:c1,c2", "result:c1,c2", "user:<Message 1>", "call:c3", "result:c3", "user:<Message 3>"],
            Describe(model.Requests[2]));
        Assert.Equal(["s1", "s3"], probe.Applied);
    }

    [Fact]
    public async Task ARequestThatDoesNotFollowToolResults_TakesNoMessage()
    {
        using var scope = AIInvocationScope.Begin();
        var probe = new TurnSteeringProbe(scope.Context);
        var model = new RoundsChatClient([new TextContent("Hello.")]);
        var options = CreateOptions(_ => { });
        var client = model.CreatePipeline(options);

        Assert.True(probe.Add("s1", "Go left."));
        await client.GetStreamingResponseAsync([_question], options, TestToken).ToChatResponseAsync(TestToken);

        Assert.Equal(["user:Start."], Describe(Assert.Single(model.Requests)));
        Assert.Empty(probe.Applied);

        // Reported once, so the client sends it once.
        Assert.Equal("s1", Assert.Single(probe.Steering.Close()).Id);
        Assert.Empty(probe.Steering.Close());
    }

    [Fact]
    public async Task ALoopInsideAToolOfTheTurn_TakesNoMessage()
    {
        using var scope = AIInvocationScope.Begin();
        var probe = new TurnSteeringProbe(scope.Context);
        var innerModel = new RoundsChatClient([Call("inner")], [new TextContent("Inner done.")]);
        var model = new RoundsChatClient([Call("c1")], [new TextContent("Done.")]);
        var options = CreateOptions(async _ =>
        {
            probe.Add("s1", "Go left.");
            await RunAsync(innerModel, _ => { });
        });

        await model.CreatePipeline(options).GetStreamingResponseAsync([_question], options, TestToken).ToChatResponseAsync(TestToken);

        Assert.Equal(["user:Start.", "call:inner", "result:inner"], Describe(innerModel.Requests[1]));
        Assert.Equal(["user:Start.", "call:c1", "result:c1", "user:<Go left.>"], Describe(model.Requests[1]));
    }

    [Fact]
    public void ALoopOfAnAgent_DoesNotTakeTheMessagesOfTheTurn()
    {
        using var scope = AIInvocationScope.Begin();
        var probe = new TurnSteeringProbe(scope.Context);

        scope.Context.AgentInvocationDepth++;

        Assert.Null(TurnSteering.TryClaim(new object()));

        scope.Context.AgentInvocationDepth--;

        // Nothing takes the messages of the turn yet, so none is accepted.
        Assert.False(probe.Add("s1", "Go left."));

        var loop = new object();

        Assert.Same(probe.Steering, TurnSteering.TryClaim(loop));
        Assert.Same(probe.Steering, TurnSteering.TryClaim(loop));
        Assert.Null(TurnSteering.TryClaim(new object()));
        Assert.True(probe.Add("s1", "Go left."));
        Assert.False(probe.Add("s1", "Go left."));
    }

    [Fact]
    public void AMessageIsTakenOnlyWhileTheAssistantWorksThroughToolCalls()
    {
        using var scope = AIInvocationScope.Begin();
        var probe = new TurnSteeringProbe(scope.Context);

        TurnSteering.TryClaim(new object());
        probe.Steering.Observe(new ChatResponseUpdate(ChatRole.Assistant, "Here is"));
        Assert.False(probe.Steering.IsOpen);
        Assert.False(probe.Add("s1", "Go left."));

        // The model can think between the rounds.
        probe.Steering.Observe(new ChatResponseUpdate(ChatRole.Assistant, [Call("c1")]));
        probe.Steering.Observe(new ChatResponseUpdate(ChatRole.Assistant, [new TextReasoningContent("Hmm.")]));
        Assert.True(probe.Steering.IsOpen);
        Assert.True(probe.Add("s1", "Go left."));

        probe.Steering.Close();
        Assert.False(probe.Steering.IsOpen);
        Assert.False(probe.Add("s2", "Go right."));
    }

    [Fact]
    public async Task WhenTheMessageMayNotReachTheModel_TheLoopEnds_AndTheMessageIsReportedAsUnused()
    {
        using var scope = AIInvocationScope.Begin();
        var probe = new TurnSteeringProbe(scope.Context, applies: false);
        var model = new RoundsChatClient([Call("c1")], [new TextContent("Never asked for.")]);

        await RunAsync(model, _ => probe.Add("s1", "Go left."));

        Assert.Single(model.Requests);
        Assert.Equal("s1", Assert.Single(probe.Steering.Close()).Id);
    }

    [Fact]
    public async Task WithdrawAsync_TellsWhetherTheMessageIsPartOfTheConversation()
    {
        using var scope = AIInvocationScope.Begin();
        var probe = new TurnSteeringProbe(scope.Context);

        TurnSteering.TryClaim(new object());
        probe.Add("kept", "Go left.");
        probe.Add("withdrawn", "Go right.");

        Assert.True(await probe.Steering.WithdrawAsync("withdrawn"));
        Assert.Null(await probe.Steering.WithdrawAsync("withdrawn"));

        var round = await probe.Steering.StartRoundAsync();

        Assert.False(round.EndsTurn);
        Assert.Equal("kept", Assert.Single(round.Messages).Id);
        Assert.False(await probe.Steering.WithdrawAsync("kept"));
    }

    [Fact]
    public async Task AMessageThatWasTakenBackBeforeItArrived_IsRefused()
    {
        using var scope = AIInvocationScope.Begin();
        var probe = new TurnSteeringProbe(scope.Context);

        TurnSteering.TryClaim(new object());

        Assert.Null(await probe.Steering.WithdrawAsync("s1"));
        Assert.False(probe.Add("s1", "Go left."));
        Assert.True(probe.Add("s2", "Go left."));

        var round = await probe.Steering.StartRoundAsync();

        Assert.Equal("s2", Assert.Single(round.Messages).Id);
    }

    [Fact]
    public async Task WithdrawAsync_WaitsForAMessageThatIsBeingSaved()
    {
        var saved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var scope = AIInvocationScope.Begin();
        var steering = new TurnSteering(_ => saved.Task);

        scope.Context.Items[AI.Completions.AICompletionContextKeys.TurnSteering] = steering;
        TurnSteering.TryClaim(new object());
        steering.BeginToolWork();
        steering.TryAdd(new SteerMessage("s1", "Go left.", "Go left."));

        var round = steering.StartRoundAsync();
        var withdrawal = steering.WithdrawAsync("s1");

        Assert.False(withdrawal.IsCompleted);

        saved.SetResult(true);

        Assert.False(await withdrawal);
        Assert.Single((await round).Messages);
    }

    /// <summary>
    /// Describes the messages of a request: who wrote each, and its text or the ids of its calls.
    /// </summary>
    /// <param name="messages">The messages.</param>
    internal static List<string> Describe(IEnumerable<ChatMessage> messages)
    {
        return messages.Select(message =>
        {
            var calls = message.Contents.OfType<FunctionCallContent>().Select(call => call.CallId).ToList();
            var results = message.Contents.OfType<FunctionResultContent>().Select(result => result.CallId).ToList();

            return calls.Count > 0
                ? $"call:{string.Join(',', calls)}"
                : results.Count > 0
                    ? $"result:{string.Join(',', results)}"
                    : $"{message.Role}:{message.Text}";
        }).ToList();
    }

    private static FunctionCallContent Call(string callId)
    {
        return new FunctionCallContent(callId, "work", new Dictionary<string, object>());
    }

    private static ChatOptions CreateOptions(Func<int, Task> onCall)
    {
        var calls = 0;

        return new ChatOptions
        {
            Tools =
            [
                AIFunctionFactory.Create(async () =>
                {
                    await onCall(++calls);

                    return "done";
                }, "work"),
            ],
        };
    }

    private static ChatOptions CreateOptions(Action<int> onCall)
    {
        return CreateOptions(callNumber =>
        {
            onCall(callNumber);

            return Task.CompletedTask;
        });
    }

    private static async Task RunAsync(RoundsChatClient model, Action<int> onCall)
    {
        var options = CreateOptions(onCall);

        await model.CreatePipeline(options).GetStreamingResponseAsync([_question], options, TestToken).ToChatResponseAsync(TestToken);
    }
}
