using CrestApps.Core.AI.Chat.Hubs;
using CrestApps.Core.AI.Chat.Models;
using CrestApps.Core.AI.Models;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.Tests.Core.Chat;

/// <summary>
/// Tests the pages a chat's history is loaded in: where they start, and which tool calls come without their details.
/// </summary>
public sealed class ChatHistoryPageBuilderTests
{
    private static readonly string _longText = new('x', 5_000);

    [Fact]
    public void Build_WholeSessionFits_ReturnsEverythingAndNothingEarlier()
    {
        var prompts = Turns(2);

        var page = Build(prompts, 10);

        Assert.Equal(prompts.Select(prompt => prompt.ItemId), page.Messages.Select(message => message.Id));
        Assert.False(page.HasEarlierMessages);
    }

    [Fact]
    public void Build_NoPrompts_ReturnsAnEmptyPage()
    {
        var page = Build([], 10);

        Assert.Empty(page.Messages);
        Assert.False(page.HasEarlierMessages);
    }

    [Fact]
    public void Build_LongSession_ReturnsTheNewestMessages()
    {
        var page = Build(Turns(40), 10);

        Assert.Equal(10, page.Messages.Count);
        Assert.Equal("user-35", page.Messages[0].Id);
        Assert.Equal("assistant-39", page.Messages[^1].Id);
        Assert.True(page.HasEarlierMessages);
    }

    [Fact]
    public void Build_PageWouldStartInsideATurn_StartsAtItsUserMessage()
    {
        // Three answers in the turn the page would cut: the approval that was asked and the two messages after it.
        AIChatSessionPrompt[] prompts = [.. Turns(5), User("cut"), Assistant("asked"), Assistant("answered"), Assistant("done")];

        var page = Build(prompts, 2);

        Assert.Equal(["cut", "asked", "answered", "done"], page.Messages.Select(message => message.Id));
        Assert.True(page.HasEarlierMessages);
    }

    [Fact]
    public void Build_TurnIsLongerThanWhatWasRead_IsCutAtTheCount()
    {
        AIChatSessionPrompt[] prompts = [User("start"), .. Enumerable.Range(0, 50).Select(i => Assistant($"answer-{i}"))];

        var page = Build(prompts, 4);

        Assert.Equal(["answer-46", "answer-47", "answer-48", "answer-49"], page.Messages.Select(message => message.Id));
        Assert.True(page.HasEarlierMessages);
    }

    [Fact]
    public void Build_FirstReadPromptStartsATurn_IsNotPartOfThePage()
    {
        // Five prompts are read for a page of two. The first one only tells that there are earlier messages, even when it
        // starts the turn: whether something is before it was not read.
        AIChatSessionPrompt[] prompts = [.. Turns(3), User("start"), Assistant("a"), Assistant("b"), Assistant("c"), Assistant("d")];

        var page = Build(prompts, 2);

        Assert.Equal(["c", "d"], page.Messages.Select(message => message.Id));
        Assert.True(page.HasEarlierMessages);
    }

    [Fact]
    public void Build_SessionStartsWithAnAssistantMessage_KeepsIt()
    {
        AIChatSessionPrompt[] prompts = [Assistant("initial"), User("question"), Assistant("answer")];

        var page = Build(prompts, 3);

        Assert.Equal("initial", page.Messages[0].Id);
        Assert.False(page.HasEarlierMessages);
    }

    [Fact]
    public void Build_AnswersAreVeryLong_DropsTheOldestTurns()
    {
        var content = new string('a', ChatHistoryPageBuilder.MaxPageLength / 2);
        AIChatSessionPrompt[] prompts = [User("q1"), Assistant("a1", content), User("q2"), Assistant("a2", content), User("q3"), Assistant("a3", content)];

        var page = Build(prompts, 10);

        Assert.Equal(["q3", "a3"], page.Messages.Select(message => message.Id));
        Assert.True(page.HasEarlierMessages);
    }

    [Fact]
    public void Build_ListsThePersonWasAskedWithAreVeryLong_DropsTheOldestTurns()
    {
        var calls = Enumerable.Range(1, 3).Select(number => Call("c" + number, ChatTurnToolCallStatus.Approved, "{}", "ok")).ToArray();

        foreach (var call in calls)
        {
            call.ApprovalSummary = "Send reminders\n" + new string('a', ChatHistoryPageBuilder.MaxPageLength / 2);
        }

        AIChatSessionPrompt[] prompts = [User("q1"), Assistant("a1", calls: calls[0]), User("q2"), Assistant("a2", calls: calls[1]), User("q3"), Assistant("a3", calls: calls[2])];

        var page = Build(prompts, 10);

        Assert.Equal(["q3", "a3"], page.Messages.Select(message => message.Id));
    }

    [Fact]
    public void Build_NewestTurnAloneIsTooLong_KeepsItWhole()
    {
        var content = new string('a', ChatHistoryPageBuilder.MaxPageLength);
        AIChatSessionPrompt[] prompts = [User("q1"), Assistant("a1"), User("q2"), Assistant("a2", content), Assistant("a3", content)];

        var page = Build(prompts, 10);

        Assert.Equal(["q2", "a2", "a3"], page.Messages.Select(message => message.Id));
    }

    [Fact]
    public void Build_FinishedCallOfAnOlderTurn_ComesWithoutItsDetails()
    {
        var stored = Call("old", ChatTurnToolCallStatus.Completed, """{"query":"drafts"}""", _longText);
        AIChatSessionPrompt[] prompts = [User("q1"), Assistant("a1", calls: stored), User("q2"), Assistant("a2")];

        var message = Build(prompts, 10).Messages.Single(message => message.Id == "a1");

        var call = Assert.Single(message.ToolCalls);
        Assert.Equal(["old"], message.ToolCallsWithoutDetails);
        Assert.Null(call.Result);
        Assert.Equal("tool", call.Name);
        Assert.Equal(ChatTurnToolCallStatus.Completed, call.Status);

        // What is stored is not changed.
        Assert.Equal(_longText, stored.Result);
    }

    [Fact]
    public void Build_NewestTurn_KeepsItsDetails()
    {
        AIChatSessionPrompt[] prompts = [User("q1"), Assistant("a1", calls: Call("new", ChatTurnToolCallStatus.Completed, "{}", _longText))];

        var message = Build(prompts, 10).Messages[^1];

        Assert.Equal(_longText, Assert.Single(message.ToolCalls).Result);
        Assert.Null(message.ToolCallsWithoutDetails);
    }

    [Fact]
    public void Build_NewestTurnHasTooManyDetails_KeepsThoseOfItsNewestCalls()
    {
        var result = new string('x', (ChatHistoryPageBuilder.MaxNewestTurnDetailsLength / 2) - 10);
        AIChatSessionPrompt[] prompts =
        [
            User("q1"),
            Assistant("a1", calls: [Call("1", ChatTurnToolCallStatus.Completed, "{}", result), Call("2", ChatTurnToolCallStatus.Completed, "{}", result)]),
            Assistant("a2", calls: Call("3", ChatTurnToolCallStatus.Completed, "{}", result)),
        ];

        var messages = Build(prompts, 10).Messages;

        Assert.Equal(["1"], messages[1].ToolCallsWithoutDetails);
        Assert.Null(messages[1].ToolCalls[0].Result);
        Assert.Equal(result, messages[1].ToolCalls[1].Result);
        Assert.Null(messages[2].ToolCallsWithoutDetails);
    }

    [Fact]
    public void Build_PageOfEarlierMessages_HasNoNewestTurn()
    {
        AIChatSessionPrompt[] prompts = [User("q1"), Assistant("a1", calls: Call("old", ChatTurnToolCallStatus.Completed, "{}", _longText))];

        var page = ChatHistoryPageBuilder.Build(prompts, 10, isNewest: false, ChatHistoryPageBuilder.CreateMessage);

        Assert.Equal(["old"], page.Messages[^1].ToolCallsWithoutDetails);
    }

    [Theory]
    [InlineData(ChatTurnToolCallStatus.AwaitingApproval)]
    [InlineData(ChatTurnToolCallStatus.AwaitingClient)]
    public void Build_WaitingCall_IsAlwaysComplete(ChatTurnToolCallStatus status)
    {
        var arguments = $$"""{"body":"{{_longText}}"}""";
        AIChatSessionPrompt[] prompts = [User("q1"), Assistant("a1", calls: Call("waits", status, arguments, null)), User("q2"), Assistant("a2")];

        var message = Build(prompts, 10).Messages[1];

        Assert.Equal(arguments, Assert.Single(message.ToolCalls).Arguments);
        Assert.Null(message.ToolCallsWithoutDetails);
    }

    [Fact]
    public void Build_RejectedCall_KeepsItsReason()
    {
        AIChatSessionPrompt[] prompts =
        [
            User("q1"),
            Assistant("a1", calls: Call("denied", ChatTurnToolCallStatus.Rejected, $$"""{"body":"{{_longText}}"}""", "The user said no.")),
            User("q2"),
            Assistant("a2"),
        ];

        var message = Build(prompts, 10).Messages[1];

        Assert.Equal(["denied"], message.ToolCallsWithoutDetails);
        Assert.Equal("The user said no.", Assert.Single(message.ToolCalls).Result);
    }

    [Fact]
    public void Build_FailedCallWithoutDetails_IsStillFailed()
    {
        AIChatSessionPrompt[] prompts = [User("q1"), Assistant("a1", calls: Call("failed", ChatTurnToolCallStatus.Failed, "{}", _longText)), User("q2"), Assistant("a2")];

        var message = Build(prompts, 10).Messages[1];

        Assert.Equal(["failed"], message.ToolCallsWithoutDetails);
        Assert.Equal(ChatTurnToolCallStatus.Failed, Assert.Single(message.ToolCalls).Status);
    }

    [Fact]
    public void Build_ShortDetails_AreSent()
    {
        AIChatSessionPrompt[] prompts = [User("q1"), Assistant("a1", calls: Call("short", ChatTurnToolCallStatus.Completed, "{}", "done")), User("q2"), Assistant("a2")];

        var message = Build(prompts, 10).Messages[1];

        Assert.Equal("done", Assert.Single(message.ToolCalls).Result);
        Assert.Null(message.ToolCallsWithoutDetails);
    }

    [Fact]
    public void Build_CallWithoutDetails_KeepsTheShortArgumentsItsTitleCanName()
    {
        var arguments = $$"""{"field":"Title","value":"{{_longText}}","options":{"a":1},"items":[1,2]}""";
        AIChatSessionPrompt[] prompts = [User("q1"), Assistant("a1", calls: Call("fill", ChatTurnToolCallStatus.Completed, arguments, "ok")), User("q2"), Assistant("a2")];

        var call = Assert.Single(Build(prompts, 10).Messages[1].ToolCalls);

        Assert.Equal("""{"field":"Title"}""", call.Arguments);
    }

    [Fact]
    public void Build_CallWithoutDetails_KeepsTheSentenceThePersonWasAskedWith()
    {
        var stored = Call("allowed", ChatTurnToolCallStatus.Approved, """{"id":1}""", _longText);
        stored.ApprovalSummary = "Delete the page \"Holiday schedule\"";
        AIChatSessionPrompt[] prompts = [User("q1"), Assistant("a1", calls: stored), User("q2"), Assistant("a2")];

        var message = Build(prompts, 10).Messages[1];

        Assert.Equal(["allowed"], message.ToolCallsWithoutDetails);
        Assert.Equal(stored.ApprovalSummary, Assert.Single(message.ToolCalls).ApprovalSummary);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData(null)]
    public void Build_ArgumentsAreNotAnObject_AreLeftOut(string arguments)
    {
        AIChatSessionPrompt[] prompts = [User("q1"), Assistant("a1", calls: Call("odd", ChatTurnToolCallStatus.Completed, arguments, _longText)), User("q2"), Assistant("a2")];

        var call = Assert.Single(Build(prompts, 10).Messages[1].ToolCalls);

        Assert.Null(call.Arguments);
    }

    private static AIChatSessionMessagePage Build(AIChatSessionPrompt[] prompts, int messageCount)
    {
        // What the hub passes: the last prompts of the session, as many as a page needs.
        var read = prompts.Skip(prompts.Length - ChatHistoryPageBuilder.GetReadCount(messageCount)).ToArray();

        return ChatHistoryPageBuilder.Build(read, messageCount, isNewest: true, ChatHistoryPageBuilder.CreateMessage);
    }

    private static AIChatSessionPrompt[] Turns(int count)
    {
        return Enumerable.Range(0, count).SelectMany(i => new[] { User($"user-{i}"), Assistant($"assistant-{i}") }).ToArray();
    }

    private static AIChatSessionPrompt User(string id)
    {
        return new AIChatSessionPrompt { ItemId = id, Role = ChatRole.User, Content = id };
    }

    private static AIChatSessionPrompt Assistant(string id, string content = null, params ChatTurnToolCall[] calls)
    {
        var prompt = new AIChatSessionPrompt { ItemId = id, Role = ChatRole.Assistant, Content = content ?? id };

        if (calls.Length > 0)
        {
            prompt.Put(new ChatTurnToolActivity { ToolCalls = [.. calls] });
        }

        return prompt;
    }

    private static ChatTurnToolCall Call(string id, ChatTurnToolCallStatus status, string arguments, string result)
    {
        return new ChatTurnToolCall { CallId = id, Name = "tool", Status = status, Arguments = arguments, Result = result };
    }
}
