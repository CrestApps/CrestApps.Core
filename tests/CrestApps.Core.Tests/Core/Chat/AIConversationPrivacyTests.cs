using CrestApps.Core.AI;
using CrestApps.Core.AI.Chat;
using CrestApps.Core.AI.Chat.Privacy;
using CrestApps.Core.AI.Clients;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Models;
using CrestApps.Core.Extensions;
using CrestApps.Core.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace CrestApps.Core.Tests.Core.Chat;

public sealed class AIConversationPrivacyTests
{
    private static readonly DateTime _now = new(2026, 10, 27, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("Write to jane.doe+orders@example.co.uk today", "Write to [EMAIL] today")]
    [InlineData("Call me at (702) 555-0147 or +44 20 7946 0958.", "Call me at [PHONE] or [PHONE].")]
    [InlineData("My card is 4111 1111 1111 1111.", "My card is [CARD].")]
    [InlineData("SSN 123-45-6789 please", "SSN [ID NUMBER] please")]
    [InlineData("Order 4471 shipped on 2026-10-27 for $1,250.00 at 14:30.", "Order 4471 shipped on 2026-10-27 for $1,250.00 at 14:30.")]
    [InlineData("Tracking 1234 5678 9012 3456 is not a card or a phone.", "Tracking 1234 5678 9012 3456 is not a card or a phone.")]
    public void Redactor_ReplacesWhatPatternsRecognize(string text, string expected)
    {
        Assert.Equal(expected, AIPersonalDataRedactor.RedactPatterns(text));
    }

    [Fact]
    public void Redactor_ReplacesFoundDetailsAsWholeWordsLongestFirst()
    {
        var terms = new[]
        {
            new AIPersonalDataTerm { Text = "Al", Kind = "name" },
            new AIPersonalDataTerm { Text = "Al Rivera", Kind = "name" },
            new AIPersonalDataTerm { Text = "12 Elm Street", Kind = "address" },
            new AIPersonalDataTerm { Text = "x", Kind = "name" },
            new AIPersonalDataTerm { Text = "M-55120", Kind = "id" },
        };

        Assert.Equal(
            "[NAME] also said [NAME] lives at [ADDRESS], member [ID NUMBER], email [EMAIL].",
            AIPersonalDataRedactor.Redact("Al Rivera also said al lives at 12 elm street, member M-55120, email al@example.com.", terms));

        Assert.Equal("[DATE OF BIRTH]", AIPersonalDataRedactor.GetPlaceholder("birthdate"));
        Assert.Null(AIPersonalDataRedactor.Redact(null, terms));
    }

    [Fact]
    public void Privacy_AlsoRedactsThePartsOfAFoundName()
    {
        var terms = AIConversationPrivacyService.WithNameParts(
        [
            new AIPersonalDataTerm { Text = "Marcus Bell", Kind = "name" },
            new AIPersonalDataTerm { Text = "18 Willow Lane", Kind = "address" },
            new AIPersonalDataTerm { Text = "al de la Cruz", Kind = "name" },
            new AIPersonalDataTerm { Text = " ", Kind = "name" },
        ]);

        Assert.Equal(["Marcus Bell", "18 Willow Lane", "al de la Cruz", "Marcus", "Bell", "Cruz"], terms.Select(term => term.Text));
        Assert.Equal(
            "Hello [NAME], I see [NAME] lives at [ADDRESS].",
            AIPersonalDataRedactor.Redact("Hello Marcus, I see Marcus Bell lives at 18 Willow Lane.", terms));
    }

    [Fact]
    public void Privacy_RedactsAndStripsEverythingTheSessionKeeps()
    {
        var terms = new[] { new AIPersonalDataTerm { Text = "Dana Smith", Kind = "name" } };

        var redacted = NewSession("s1");

        var text = AIConversationPrivacyService.CollectText(redacted, [new AIChatSessionPrompt { Content = "My number is 702 555 0147." }], ["Dana Smith was helped."]);
        Assert.Contains("Hi, I'm Dana Smith", text);
        Assert.Contains("My number is", text);
        Assert.Contains("Dana Smith was helped.", text);

        AIConversationPrivacyService.Redact(redacted, terms);

        Assert.Equal("Hi, I'm [NAME]", redacted.Title);
        Assert.Equal("[NAME] ([EMAIL]) wants a refund.", redacted.PostSessionResults["Summary"].Value);
        Assert.Equal(["evenings", "[PHONE]"], redacted.ExtractedData["Phone"].Values);

        var stripped = NewSession("s2");
        AIConversationPrivacyService.Strip(stripped);

        Assert.Null(stripped.Title);
        Assert.Null(stripped.PostSessionResults["Summary"].Value);
        Assert.Equal("Summary", stripped.PostSessionResults["Summary"].Name);
        Assert.Empty(stripped.ExtractedData["Phone"].Values);
    }

    [Fact]
    public void Privacy_RedactsAndStripsTheConversationSummary()
    {
        var terms = new[] { new AIPersonalDataTerm { Text = "Dana Smith", Kind = "name" } };
        var redacted = new AIChatSession { SessionId = "s1" };
        redacted.Put(new AIConversationMemory { Summary = "Dana Smith wants a refund of $40.", SummarizedMessageCount = 6 });

        Assert.Contains("Dana Smith wants a refund", AIConversationPrivacyService.CollectText(redacted, [], []));

        AIConversationPrivacyService.Redact(redacted, terms);

        Assert.True(redacted.TryGet<AIConversationMemory>(out var memory));
        Assert.Equal("[NAME] wants a refund of $40.", memory.Summary);
        Assert.Equal(6, memory.SummarizedMessageCount);

        var stripped = new AIChatSession { SessionId = "s2" };
        stripped.Put(new AIConversationMemory { Summary = "Dana Smith wants a refund.", SummarizedMessageCount = 6 });

        AIConversationPrivacyService.Strip(stripped);

        Assert.False(stripped.TryGet<AIConversationMemory>(out _));
    }

    [Fact]
    public void Privacy_WaitsForAConversationToEndAndBeProcessed()
    {
        Assert.False(AIConversationPrivacyService.IsFinished(new AIChatSession { Status = ChatSessionStatus.Active }));
        Assert.False(AIConversationPrivacyService.IsFinished(new AIChatSession { Status = ChatSessionStatus.Closed, PostSessionProcessingStatus = PostSessionProcessingStatus.Pending }));
        Assert.True(AIConversationPrivacyService.IsFinished(new AIChatSession { Status = ChatSessionStatus.Closed, PostSessionProcessingStatus = PostSessionProcessingStatus.Completed }));
        Assert.True(AIConversationPrivacyService.IsFinished(new AIChatSession { Status = ChatSessionStatus.Abandoned }));
    }

    [Fact]
    public async Task Apply_RedactsTheTranscriptAndWhatHandlersKeep_Once()
    {
        var sessions = new InMemorySessionStore();
        var session = NewSession("s1");
        session.RemoteAddress = "203.0.113.7";
        sessions.Add(session);

        var prompts = new InMemoryPromptStore();
        prompts.Add(new AIChatSessionPrompt { ItemId = "p1", SessionId = "s1", Content = "Email me at dana@example.com" });
        prompts.Add(new AIChatSessionPrompt { ItemId = "p2", SessionId = "s1", Content = "Thanks!" });

        var handler = new NotesHandler("Agent noted dana@example.com.");
        var service = NewService(sessions, prompts, [handler]);

        Assert.True(await service.ApplyAsync(session, AIDataStorageMode.RedactPersonalData, TestContext.Current.CancellationToken));

        Assert.Equal("Email me at [EMAIL]", prompts.Prompts["p1"].Content);
        Assert.Equal(["p1"], prompts.Updated);
        // Without a utility deployment only the patterns are recognized.
        Assert.Equal("Dana Smith ([EMAIL]) wants a refund.", session.PostSessionResults["Summary"].Value);
        Assert.Equal("Agent noted [EMAIL].", handler.Notes);
        Assert.Contains("Agent noted dana@example.com.", handler.CollectedText);
        Assert.Null(session.RemoteAddress);
        Assert.True(session.TryGet<AIConversationPrivacyMetadata>(out var metadata));
        Assert.Equal(AIDataStorageMode.RedactPersonalData, metadata.Mode);
        Assert.Equal(_now, metadata.AppliedUtc);
        Assert.Same(session, sessions.Saved.Single());

        // A conversation the mode was applied to is left alone.
        Assert.False(await service.ApplyAsync(session, AIDataStorageMode.MetadataOnly, TestContext.Current.CancellationToken));
        Assert.False(await service.ApplyAsync(NewSession("s3"), AIDataStorageMode.Everything, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Redactor_FindsADetailSpokenOverConsecutiveTurnsAndReplacesEveryPartOfIt()
    {
        var redacted = AIPersonalDataRedactor.RedactTurns(
            ["My email is mike at", "example.com, my phone number is 702 555 0147."]);

        Assert.Equal(["My email is [EMAIL]", "[EMAIL], my phone number is [PHONE]."], redacted);
    }

    [Theory]
    [InlineData("it is mike at example dot com", "it is [EMAIL]")]
    [InlineData("it is mike at example.com.", "it is [EMAIL].")]
    [InlineData("it is jane.doe at mail dot example dot co dot uk please", "it is [EMAIL] please")]
    [InlineData("it is mike@example dot com", "it is [EMAIL]")]
    [InlineData("I am free at 5.30pm or at noon dot", "I am free at 5.30pm or at noon dot")]
    [InlineData("Look at the dot com boom", "Look at the dot com boom")]
    public void Redactor_RecognizesAnEmailAddressSpokenAloud(string text, string expected)
    {
        Assert.Equal(expected, AIPersonalDataRedactor.RedactPatterns(text));
    }

    [Fact]
    public void Redactor_LabelsAnEmailTheModelCalledAnIdentityNumberAsAnEmail()
    {
        var terms = new[] { new AIPersonalDataTerm { Text = "mike at example dot com", Kind = "id" } };

        Assert.Equal(
            "Just to double-check, your email is [EMAIL].",
            AIPersonalDataRedactor.Redact("Just to double-check, your email is mike at example dot com.", terms));
    }

    [Fact]
    public void Privacy_KeepsTheNamesTheAssistantAndTheBusinessUseForThemselves()
    {
        var found = AIConversationPrivacyService.WithNameParts(
        [
            new AIPersonalDataTerm { Text = "Mike", Kind = "name" },
            new AIPersonalDataTerm { Text = "Sarah", Kind = "name" },
            new AIPersonalDataTerm { Text = "Prestige Auto Group", Kind = "name" },
            new AIPersonalDataTerm { Text = "M-55120", Kind = "id" },
        ]);

        var terms = AIConversationPrivacyService.WithoutKeptNames(found, ["sarah", "Prestige Auto Group"]);

        Assert.Equal(["Mike", "M-55120"], terms.Select(term => term.Text));
        Assert.Equal(
            "Hey [NAME], it's Sarah from Prestige Auto Group.",
            AIPersonalDataRedactor.Redact("Hey Mike, it's Sarah from Prestige Auto Group.", terms));

        Assert.Contains("\"Sarah\", \"Prestige Auto Group\"", AIConversationPrivacyService.BuildFindingPrompt(["Sarah", "Prestige Auto Group"]));
        Assert.Equal(AIConversationPrivacyService.FindingPrompt, AIConversationPrivacyService.BuildFindingPrompt([]));
    }

    [Fact]
    public async Task Apply_RedactsADetailDictatedOverTwoTurnsOfTheSameSpeaker()
    {
        var sessions = new InMemorySessionStore();
        var session = NewSession("s1");
        sessions.Add(session);

        var prompts = new InMemoryPromptStore();
        prompts.Add(new AIChatSessionPrompt { ItemId = "p1", SessionId = "s1", Role = ChatRole.Assistant, Content = "Is this a good time to chat?" });
        prompts.Add(new AIChatSessionPrompt { ItemId = "p2", SessionId = "s1", Role = ChatRole.User, Content = "My email is mike at" });
        prompts.Add(new AIChatSessionPrompt { ItemId = "p3", SessionId = "s1", Role = ChatRole.User, Content = "example.com, my phone number is 702 555 0147." });
        prompts.Add(new AIChatSessionPrompt { ItemId = "p4", SessionId = "s1", Role = ChatRole.Assistant, Content = "Just to double-check, your email is mike at example dot com." });

        var service = NewService(sessions, prompts, []);

        Assert.True(await service.ApplyAsync(session, AIDataStorageMode.RedactPersonalData, ["Sarah"], TestContext.Current.CancellationToken));

        Assert.Equal("Is this a good time to chat?", prompts.Prompts["p1"].Content);
        Assert.Equal("My email is [EMAIL]", prompts.Prompts["p2"].Content);
        Assert.Equal("[EMAIL], my phone number is [PHONE].", prompts.Prompts["p3"].Content);
        Assert.Equal("Just to double-check, your email is [EMAIL].", prompts.Prompts["p4"].Content);
        Assert.Equal(["p2", "p3", "p4"], prompts.Updated.Order());
    }

    [Fact]
    public void Redactor_JoinsACallersTurnsAcrossAShortAssistantLine()
    {
        var redacted = AIPersonalDataRedactor.RedactConversation(
            ["user", "assistant", "user"],
            [
                "My email is mike at",
                "I'm ready when you are, go ahead and give me the full email address, and I'll read it back to confirm.",
                "example.com",
            ]);

        Assert.Equal("My email is [EMAIL]", redacted[0]);
        Assert.StartsWith("I'm ready when you are", redacted[1]);
        Assert.Equal("[EMAIL]", redacted[2]);
    }

    [Fact]
    public void Redactor_DoesNotTakeASentenceEndForTheDotOfAnAddress()
    {
        var redacted = AIPersonalDataRedactor.RedactConversation(
            ["user", "user"],
            ["Call me at noon.", "Example Motors is the dealership."]);

        Assert.Equal(["Call me at noon.", "Example Motors is the dealership."], redacted);
    }

    [Fact]
    public void Redactor_DoesNotJoinAcrossALongAssistantTurn()
    {
        var long_ = new string('x', AIPersonalDataRedactor.MaxInterleavedTurnLength + 1);

        var redacted = AIPersonalDataRedactor.RedactConversation(
            ["user", "assistant", "user"],
            ["My email is mike at", long_, "example.com"]);

        Assert.Equal(["My email is mike at", long_, "example.com"], redacted);
    }

    [Fact]
    public void Redactor_RedactsAnAddressSpelledOverSeveralTurnsFromTheReadBack()
    {
        var redacted = AIPersonalDataRedactor.RedactConversation(
            ["user", "assistant", "user", "assistant", "user", "assistant", "user", "assistant", "user"],
            [
                "My email is",
                "Go ahead.",
                "Test",
                "Thanks for that.",
                "dot",
                "Got it so far.",
                "Calm",
                "Let me read it back: test.calm＠example.com. Did I get that right?",
                "Yes, that is right, and the test went well.",
            ]);

        Assert.Equal("My email is", redacted[0]);
        Assert.Equal("[EMAIL]", redacted[2]);
        Assert.Equal("dot", redacted[4]);
        Assert.Equal("[EMAIL]", redacted[6]);
        Assert.Equal("Let me read it back: [EMAIL]. Did I get that right?", redacted[7]);
        Assert.Equal("Yes, that is right, and the test went well.", redacted[8]);
    }

    [Fact]
    public void Redactor_TakesAFoundAddressOutOfTheTurnsThatSayPartsOfIt()
    {
        var redacted = AIPersonalDataRedactor.RedactConversation(
            ["assistant", "user", "assistant", "user", "user"],
            [
                "Just to confirm, your email is mike＠example.com?",
                "Right, mike at",
                "Okay.",
                "I will test it, and I said mike at noon today.",
                "example dot com",
            ]);

        Assert.Equal("Just to confirm, your email is [EMAIL]?", redacted[0]);
        Assert.Equal("Right, [EMAIL]", redacted[1]);
        Assert.Equal("I will test it, and I said mike at noon today.", redacted[3]);
        Assert.Equal("[EMAIL]", redacted[4]);
    }

    [Fact]
    public async Task Apply_RedactsADetailDictatedAroundAnAssistantLine()
    {
        var sessions = new InMemorySessionStore();
        var session = NewSession("s1");
        sessions.Add(session);

        var prompts = new InMemoryPromptStore();
        prompts.Add(new AIChatSessionPrompt { ItemId = "p1", SessionId = "s1", Role = ChatRole.User, Content = "My email is mike at" });
        prompts.Add(new AIChatSessionPrompt { ItemId = "p2", SessionId = "s1", Role = ChatRole.Assistant, Content = "Go ahead and give me the full address." });
        prompts.Add(new AIChatSessionPrompt { ItemId = "p3", SessionId = "s1", Role = ChatRole.User, Content = "example.com" });

        Assert.True(await NewService(sessions, prompts, []).ApplyAsync(session, AIDataStorageMode.RedactPersonalData, TestContext.Current.CancellationToken));

        Assert.Equal("My email is [EMAIL]", prompts.Prompts["p1"].Content);
        Assert.Equal("Go ahead and give me the full address.", prompts.Prompts["p2"].Content);
        Assert.Equal("[EMAIL]", prompts.Prompts["p3"].Content);
    }

    [Fact]
    public async Task Apply_MetadataOnly_DeletesTheTranscriptAndClearsWhatHandlersKeep()
    {
        var sessions = new InMemorySessionStore();
        var session = NewSession("s1");
        sessions.Add(session);

        var prompts = new InMemoryPromptStore();
        prompts.Add(new AIChatSessionPrompt { ItemId = "p1", SessionId = "s1", Content = "Hi" });

        var handler = new NotesHandler("Agent noted something.");
        var service = NewService(sessions, prompts, [handler]);

        Assert.True(await service.ApplyAsync(session, AIDataStorageMode.MetadataOnly, TestContext.Current.CancellationToken));

        Assert.Empty(prompts.Prompts);
        Assert.Null(session.Title);
        Assert.Null(handler.Notes);
        Assert.True(session.TryGet<AIConversationPrivacyMetadata>(out var metadata));
        Assert.Equal(AIDataStorageMode.MetadataOnly, metadata.Mode);
    }

    [Fact]
    public async Task Process_AppliesTheModeInOrderAndStopsAtAConversationStillGoingOn()
    {
        var sessions = new InMemorySessionStore();
        sessions.Add(NewSession("old", lastActivityUtc: _now.AddDays(-3)));
        sessions.Add(NewSession("first", lastActivityUtc: _now.AddHours(-5)));
        sessions.Add(NewSession("second", lastActivityUtc: _now.AddHours(-4)));
        sessions.Add(NewSession("active", lastActivityUtc: _now.AddHours(-3), status: ChatSessionStatus.Active));
        sessions.Add(NewSession("after", lastActivityUtc: _now.AddHours(-2)));
        sessions.Add(NewSession("recent", lastActivityUtc: _now.AddMinutes(-5)));

        var service = NewService(sessions, new InMemoryPromptStore(), []);
        var profile = new AIProfile { ItemId = "profile1" };
        profile.AlterSettings<AIProfileDataPrivacySettings>(settings =>
        {
            settings.StorageMode = AIDataStorageMode.MetadataOnly;
            settings.StorageModeSinceUtc = _now.AddDays(-1);
        });

        var result = await service.ProcessAsync(profile, null, TestContext.Current.CancellationToken);

        // The conversation from before the mode was chosen is kept; the walk stops at the one still going on.
        Assert.Equal(2, result.Applied);
        Assert.Equal(_now.AddHours(-4), result.Cursor);
        Assert.Equal(["first", "second"], sessions.Saved.Select(session => session.SessionId));
        Assert.Equal(0, result.Deleted);

        // Keeping everything tells the host to forget the cursor.
        profile.AlterSettings<AIProfileDataPrivacySettings>(settings => settings.StorageMode = AIDataStorageMode.Everything);
        Assert.Null((await service.ProcessAsync(profile, result.Cursor, TestContext.Current.CancellationToken)).Cursor);
    }

    [Fact]
    public async Task Process_DeletesConversationsPastTheRetention()
    {
        var sessions = new InMemorySessionStore();
        sessions.Add(NewSession("expired", lastActivityUtc: _now.AddDays(-40)));
        sessions.Add(NewSession("kept", lastActivityUtc: _now.AddDays(-10)));

        var sessionHandler = new Mock<IAIChatSessionHandler>();
        var privacyHandler = new NotesHandler(null);
        var service = NewService(sessions, new InMemoryPromptStore(), [privacyHandler], [sessionHandler.Object]);
        var profile = new AIProfile { ItemId = "profile1" };
        profile.AlterSettings<AIProfileDataPrivacySettings>(settings => settings.RetentionDays = 30);

        var result = await service.ProcessAsync(profile, null, TestContext.Current.CancellationToken);

        Assert.Equal(1, result.Deleted);
        Assert.Equal(["expired"], sessions.Deleted);
        Assert.Equal(["expired"], privacyHandler.DeletedSessions);
        sessionHandler.Verify(handler => handler.DeletingAsync(It.Is<DeletingContext<AIChatSession>>(context => context.Model.SessionId == "expired"), It.IsAny<CancellationToken>()), Times.Once);
        sessionHandler.Verify(handler => handler.DeletedAsync(It.Is<DeletedContext<AIChatSession>>(context => context.Model.SessionId == "expired"), It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(await service.DeleteAsync("missing", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Apply_RedactsTheStoredToolCallsAndTheAgentRuns()
    {
        var prompts = new InMemoryPromptStore();
        var activity = new ChatTurnToolActivity
        {
            ToolCalls =
            [
                NewToolCall(
                    "c1",
                    ChatTurnToolCallStatus.Completed,
                    "{\"to\":\"dana@example.com\",\"copies\":2,\"phone\":7025550147,\"score\":0.8234567891}",
                    "{\"sent\":[{\"dana@example.com\":true}],\"note\":\"Call 702 555 0147\"}"),
                NewToolCall("c2", ChatTurnToolCallStatus.Failed, "{}", "No mailbox for dana@example.com."),
            ],
            AgentRuns =
            [
                new ChatTurnAgentRun
                {
                    CallId = "c1",
                    ToolCalls = [NewToolCall("a1", ChatTurnToolCallStatus.Completed, "{\"q\":\"dana@example.com\"}", "[\"702 555 0147\"]")],
                },
            ],
        };

        var stored = await ApplyToToolCallsAsync(prompts, activity);

        var call = stored.ToolCalls[0];
        Assert.Equal("{\"to\":\"[EMAIL]\",\"copies\":2,\"phone\":\"[PHONE]\",\"score\":0.8234567891}", call.Arguments);
        Assert.Equal("{\"sent\":[{\"[EMAIL]\":true}],\"note\":\"Call [PHONE]\"}", call.Result);
        Assert.Equal(ChatTurnToolCallStatus.Completed, call.Status);
        Assert.Equal("No mailbox for [EMAIL].", stored.ToolCalls[1].Result);

        var agentCall = Assert.Single(Assert.Single(stored.AgentRuns).ToolCalls);
        Assert.Equal("{\"q\":\"[EMAIL]\"}", agentCall.Arguments);
        Assert.Equal("[\"[PHONE]\"]", agentCall.Result);
        Assert.Equal(["p1"], prompts.Updated);
    }

    [Theory]
    [InlineData("{\"a@example.com\":1,\"b@example.com\":2}", "{\"[EMAIL]\":1,\"[EMAIL] 2\":2}")]
    [InlineData("{\"note\":\"\\ud800 a@example.com\"}", "{\"note\":\"\\ud800 [EMAIL]\"}")]
    [InlineData("{\"cut\":\"a@example.com…", "{\"cut\":\"[EMAIL]…")]
    public async Task Apply_RedactsAToolResultThatIsNotPlainJson(string result, string expected)
    {
        var activity = new ChatTurnToolActivity
        {
            ToolCalls = [NewToolCall("c1", ChatTurnToolCallStatus.Completed, "{}", result)],
        };

        var stored = await ApplyToToolCallsAsync(new InMemoryPromptStore(), activity);

        Assert.Equal(expected, stored.ToolCalls[0].Result);
    }

    [Fact]
    public async Task Apply_LeavesAMessageWhoseToolCallsHoldNoPersonalData()
    {
        var prompts = new InMemoryPromptStore();
        var activity = new ChatTurnToolActivity
        {
            ToolCalls = [NewToolCall("c1", ChatTurnToolCallStatus.Completed, "{ \"pageId\": \"page-1\" }", "Done.")],
        };

        var stored = await ApplyToToolCallsAsync(prompts, activity);

        Assert.Equal("{ \"pageId\": \"page-1\" }", stored.ToolCalls[0].Arguments);
        Assert.Empty(prompts.Updated);
    }

    [Theory]
    [InlineData(ChatTurnToolCallStatus.AwaitingApproval, false)]
    [InlineData(ChatTurnToolCallStatus.AwaitingClient, false)]
    [InlineData(ChatTurnToolCallStatus.Requested, true)]
    public async Task Apply_StopsAPausedTurnWhoseCallsWouldRunWithRedactedArguments(ChatTurnToolCallStatus status, bool needsNoApproval)
    {
        var waiting = NewToolCall("c2", status, "{\"to\":\"dana@example.com\"}", null);
        waiting.NeedsNoApproval = needsNoApproval;

        var activity = new ChatTurnToolActivity
        {
            ToolCalls =
            [
                NewToolCall("c1", ChatTurnToolCallStatus.Completed, "{}", "Found."),
                waiting,
                NewToolCall("c3", ChatTurnToolCallStatus.AwaitingApproval, "{\"pageId\":\"page-1\"}", null),
            ],
        };

        var stored = await ApplyToToolCallsAsync(new InMemoryPromptStore(), activity);

        Assert.False(stored.HasPendingCalls);
        Assert.Equal(ChatTurnToolCallStatus.Completed, stored.ToolCalls[0].Status);
        Assert.Equal(ChatTurnToolCallStatus.Stopped, stored.ToolCalls[1].Status);
        Assert.Equal("{\"to\":\"[EMAIL]\"}", stored.ToolCalls[1].Arguments);
        Assert.Equal(ChatTurnToolCallStatus.Stopped, stored.ToolCalls[2].Status);
    }

    [Fact]
    public async Task Apply_StopsAPausedAgentWhoseCallWouldRunWithRedactedArguments()
    {
        var activity = new ChatTurnToolActivity
        {
            ToolCalls = [NewToolCall("c1", ChatTurnToolCallStatus.AwaitingApproval, "{\"task\":\"Send the invoice.\"}", null)],
            AgentRuns =
            [
                new ChatTurnAgentRun
                {
                    CallId = "c1",
                    ToolCalls = [NewToolCall("a1", ChatTurnToolCallStatus.AwaitingApproval, "{\"to\":\"dana@example.com\"}", null)],
                },
            ],
        };

        var stored = await ApplyToToolCallsAsync(new InMemoryPromptStore(), activity);

        Assert.False(stored.HasPendingCalls);
        Assert.Equal(ChatTurnToolCallStatus.Stopped, stored.ToolCalls[0].Status);
        Assert.Empty(stored.AgentRuns);
    }

    [Fact]
    public async Task Apply_KeepsAPausedTurnWaiting_WhenWhatItWouldRunHoldsNoPersonalData()
    {
        var activity = new ChatTurnToolActivity
        {
            ToolCalls =
            [
                NewToolCall("c1", ChatTurnToolCallStatus.Completed, "{}", "Written by dana@example.com."),
                NewToolCall("c2", ChatTurnToolCallStatus.AwaitingApproval, "{\"pageId\":\"page-1\"}", null),
            ],
        };

        var stored = await ApplyToToolCallsAsync(new InMemoryPromptStore(), activity);

        Assert.True(stored.HasPendingCalls);
        Assert.Equal("Written by [EMAIL].", stored.ToolCalls[0].Result);
        Assert.Equal(ChatTurnToolCallStatus.AwaitingApproval, stored.ToolCalls[1].Status);
    }

    [Fact]
    public async Task Apply_AsksForTheDetailsThatOnlyAToolCallHolds()
    {
        string asked = null;
        var chatClient = new Mock<IChatClient>();
        chatClient
            .Setup(client => client.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Callback((IEnumerable<ChatMessage> messages, ChatOptions _, CancellationToken _) => asked = messages.Last().Text)
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"items\":[{\"text\":\"Jordan Reyes\",\"kind\":\"name\"}]}")));
        var activity = new ChatTurnToolActivity
        {
            ToolCalls = [NewToolCall("c1", ChatTurnToolCallStatus.Completed, "{\"id\":\"page-1\"}", "{\"owner\":\"Jordan Reyes\"}")],
        };

        var stored = await ApplyToToolCallsAsync(new InMemoryPromptStore(), activity, chatClient.Object);

        Assert.Contains("Jordan Reyes", asked);
        Assert.Equal("{\"owner\":\"[NAME]\"}", stored.ToolCalls[0].Result);
    }

    private static ChatTurnToolCall NewToolCall(string callId, ChatTurnToolCallStatus status, string arguments, string result)
    {
        return new ChatTurnToolCall
        {
            CallId = callId,
            Name = "send_message",
            Arguments = arguments,
            Result = result,
            Status = status,
        };
    }

    private static async Task<ChatTurnToolActivity> ApplyToToolCallsAsync(
        InMemoryPromptStore prompts,
        ChatTurnToolActivity activity,
        IChatClient utilityClient = null)
    {
        var sessions = new InMemorySessionStore();
        var session = new AIChatSession { SessionId = "s1", ProfileId = "profile1", Status = ChatSessionStatus.Closed };
        sessions.Add(session);

        var prompt = new AIChatSessionPrompt { ItemId = "p1", SessionId = "s1", Role = ChatRole.Assistant };
        prompt.Put(activity);
        prompts.Add(prompt);

        var service = NewService(sessions, prompts, [], utilityClient: utilityClient);

        Assert.True(await service.ApplyAsync(session, AIDataStorageMode.RedactPersonalData, TestContext.Current.CancellationToken));
        Assert.True(prompts.Prompts["p1"].TryGet<ChatTurnToolActivity>(out var stored));

        return stored;
    }

    private static AIConversationPrivacyService NewService(
        InMemorySessionStore sessions,
        InMemoryPromptStore prompts,
        IEnumerable<IAIConversationPrivacyHandler> privacyHandlers,
        IEnumerable<IAIChatSessionHandler> sessionHandlers = null,
        IChatClient utilityClient = null)
    {
        // Without a utility deployment only the patterns are used, so no model is asked.
        var clientFactory = new Mock<IAIClientFactory>();
        clientFactory
            .Setup(factory => factory.CreateChatClientAsync(It.IsAny<AIDeployment>(), It.IsAny<Action<ChatClientBuilder>>()))
            .ReturnsAsync(utilityClient);
        var deploymentManager = new Mock<IAIDeploymentManager>();
        deploymentManager
            .Setup(manager => manager.ResolveSlotAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(utilityClient is null ? null : new AIDeployment { ItemId = "utility" });

        return new AIConversationPrivacyService(
            sessions,
            prompts.Object,
            sessionHandlers ?? [],
            privacyHandlers,
            deploymentManager.Object,
            clientFactory.Object,
            Options.Create(new AIConversationPrivacyOptions()),
            new FixedTimeProvider(new DateTimeOffset(_now)),
            NullLogger<AIConversationPrivacyService>.Instance);
    }

    private static AIChatSession NewSession(string sessionId, DateTime? lastActivityUtc = null, ChatSessionStatus status = ChatSessionStatus.Closed)
    {
        var session = new AIChatSession
        {
            SessionId = sessionId,
            ProfileId = "profile1",
            Title = "Hi, I'm Dana Smith",
            Status = status,
            LastActivityUtc = lastActivityUtc ?? _now.AddHours(-1),
        };
        session.PostSessionResults["Summary"] = new PostSessionResult { Name = "Summary", Value = "Dana Smith (dana@example.com) wants a refund." };
        session.ExtractedData["Phone"] = new ExtractedFieldState { Values = ["evenings", "+1 702 555 0147"] };

        return session;
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _utcNow;

        public FixedTimeProvider(DateTimeOffset utcNow)
        {
            _utcNow = utcNow;
        }

        public override DateTimeOffset GetUtcNow()
        {
            return _utcNow;
        }
    }

    private sealed class NotesHandler : AIConversationPrivacyHandlerBase
    {
        public NotesHandler(string notes)
        {
            Notes = notes;
        }

        public string Notes { get; private set; }

        public string CollectedText { get; private set; }

        public List<string> DeletedSessions { get; } = [];

        public override Task CollectingAsync(AIConversationPrivacyContext context, CancellationToken cancellationToken)
        {
            context.Texts.Add(Notes);
            CollectedText = string.Join('\n', context.Texts);

            return Task.CompletedTask;
        }

        public override Task ApplyingAsync(AIConversationPrivacyContext context, CancellationToken cancellationToken)
        {
            Notes = context.Mode == AIDataStorageMode.MetadataOnly
                ? null
                : context.Redact(Notes);

            return Task.CompletedTask;
        }

        public override Task DeletingAsync(AIChatSession session, CancellationToken cancellationToken)
        {
            DeletedSessions.Add(session.SessionId);

            return Task.CompletedTask;
        }
    }

    private sealed class InMemorySessionStore : IAIChatSessionStore
    {
        private readonly List<AIChatSession> _sessions = [];

        public List<AIChatSession> Saved { get; } = [];

        public List<string> Deleted { get; } = [];

        public void Add(AIChatSession session)
        {
            _sessions.Add(session);
        }

        public Task<AIChatSession> FindByIdAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_sessions.FirstOrDefault(session => session.SessionId == sessionId));
        }

        public Task<IReadOnlyList<AIChatSession>> GetInactiveActiveSessionsAsync(string profileId, DateTime cutoffUtc, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<IReadOnlyList<AIChatSession>> GetClosedSessionsAsync(string profileId, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public Task<IReadOnlyList<AIChatSession>> ListByLastActivityAsync(string profileId, DateTime? afterUtc, DateTime beforeUtc, int count, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<AIChatSession> sessions = _sessions
                .Where(session => session.ProfileId == profileId && (afterUtc is null || session.LastActivityUtc > afterUtc) && session.LastActivityUtc < beforeUtc)
                .OrderBy(session => session.LastActivityUtc)
                .Take(count)
                .ToList();

            return Task.FromResult(sessions);
        }

        public Task SaveAsync(AIChatSession chatSession, CancellationToken cancellationToken = default)
        {
            Saved.Add(chatSession);

            return Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            Deleted.Add(sessionId);

            return Task.FromResult(_sessions.RemoveAll(session => session.SessionId == sessionId) > 0);
        }
    }

    private sealed class InMemoryPromptStore
    {
        private readonly Mock<IAIChatSessionPromptStore> _mock = new();

        public InMemoryPromptStore()
        {
            _mock
                .Setup(store => store.GetPromptsAsync(It.IsAny<string>()))
                .ReturnsAsync((string sessionId) => Prompts.Values.Where(prompt => prompt.SessionId == sessionId).ToList());
            _mock
                .Setup(store => store.DeleteAllPromptsAsync(It.IsAny<string>()))
                .ReturnsAsync((string sessionId) =>
                {
                    var ids = Prompts.Values.Where(prompt => prompt.SessionId == sessionId).Select(prompt => prompt.ItemId).ToList();
                    ids.ForEach(id => Prompts.Remove(id));

                    return ids.Count;
                });
            _mock
                .Setup(store => store.UpdateAsync(It.IsAny<AIChatSessionPrompt>(), It.IsAny<CancellationToken>()))
                .Callback((AIChatSessionPrompt prompt, CancellationToken _) => Updated.Add(prompt.ItemId))
                .Returns(ValueTask.CompletedTask);
        }

        public Dictionary<string, AIChatSessionPrompt> Prompts { get; } = [];

        public List<string> Updated { get; } = [];

        public IAIChatSessionPromptStore Object => _mock.Object;

        public void Add(AIChatSessionPrompt prompt)
        {
            Prompts[prompt.ItemId] = prompt;
        }
    }
}
