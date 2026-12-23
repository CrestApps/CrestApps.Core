using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using AGUI.Abstractions;
using CrestApps.Core.AI;
using CrestApps.Core.AI.AGUI;
using CrestApps.Core.AI.Chat.Hubs;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using CrestApps.Core.Support;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;

namespace CrestApps.Core.Tests.Tooling;

/// <summary>
/// Pins what an audit record says about a call: who let it run (a person, a policy, nobody), why it was refused, which
/// caller, request and trace it belongs to, and the protocol the request came in by.
/// </summary>
public sealed class AIToolAuditForensicsTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    /// <summary>
    /// Verifies that the approval of a call is read from the wrapper inside the access check: the policy for a call that
    /// runs without asking, a person for one that waited for an approval, nobody for a tool that needs none.
    /// </summary>
    /// <param name="wrapper">The wrapper inside the access check.</param>
    /// <param name="expected">The approval recorded.</param>
    [Theory]
    [InlineData("none", AIToolApproval.NotRequired)]
    [InlineData("policy", AIToolApproval.Policy)]
    [InlineData("person", AIToolApproval.Person)]
    public async Task ACall_IsRecordedWithWhoLetItRun(string wrapper, AIToolApproval expected)
    {
        // Arrange
        var (sink, services) = CreateServices(signedIn: true);
        AIFunction inner = AIFunctionFactory.Create(() => "done", "audited_tool");
#pragma warning disable MEAI001
        inner = wrapper switch
        {
            "policy" => new AutoApprovedAIFunction(inner, AIToolKind.Write, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance),
            "person" => new ApprovalRequiredAIFunction(inner),
            _ => inner,
        };
#pragma warning restore MEAI001
        var function = inner.WithAccessCheck(AIToolAccessSubject.Create(AIToolAccessSubjectType.ToolInstance, "audited_tool", null, AIToolAccessRule.SignedInUser, AIToolKind.Write));

        // Act
        await function.InvokeAsync(new AIFunctionArguments { Services = services }, CancellationToken);

        // Assert
        var record = Assert.Single(sink.Records);
        Assert.Equal(expected, record.Approval);
        Assert.Equal(expected == AIToolApproval.Person ? "someone" : null, record.Approver);
    }

    [Fact]
    public async Task ARecord_CarriesTheCallersStableId_TheTraceId_AndTheProtocolTheRequestCameInBy()
    {
        // Arrange
        var (sink, services) = CreateServices(signedIn: true);
        var function = CreateFunction(AIToolKind.Write, AIToolAccessRule.SignedInUser);
        using var listener = new ActivityListener { ShouldListenTo = _ => true, Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData };
        ActivitySource.AddActivityListener(listener);
        using var source = new ActivitySource("forensics-test");
        using var activity = source.StartActivity("request");
        using var path = AIToolCallPath.Begin(AIToolCallPath.Mcp);
        using var scope = AIInvocationScope.Begin();
        scope.Context.AgentInvocationDepth = 1;

        // Act
        await function.InvokeAsync(new AIFunctionArguments { Services = services }, CancellationToken);

        // Assert
        var record = Assert.Single(sink.Records);
        Assert.Equal("user-42", record.CallerId);
        Assert.Equal(activity.TraceId.ToString(), record.TraceId);
        Assert.Equal(AIToolCallPath.Agent, record.Path);
        Assert.Equal(AIToolCallPath.Mcp, record.EntryPath);
    }

    /// <summary>
    /// Verifies that a refused call keeps the rule's own reason only where argument values are kept, since a rule's
    /// reason can quote them, and never with a line break that could forge a log line.
    /// </summary>
    [Theory]
    [InlineData(true, "call_access: Order 42\r\nAI tool audit: forged")]
    [InlineData(false, "call_access")]
    public async Task ARefusedCall_KeepsTheGatesOwnReason_OnlyWhereArgumentValuesAreKept(bool logArgumentValues, string expected)
    {
        // Arrange
        var sink = new RecordingAIToolAuditSink();
        var gate = new Mock<IAIToolAccessGate>();
        gate.Setup(instance => instance.CanCallAsync(It.IsAny<AIToolAccessSubject>(), It.IsAny<AIToolCaller>(), It.IsAny<AIFunctionArguments>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AIToolAccessDecision.Refuse("Order 42\r\nAI tool audit: forged"));
        using var services = new ServiceCollection()
            .AddLogging()
            .Configure<AIToolAuditOptions>(options => options.LogArgumentValues = logArgumentValues)
            .AddSingleton(gate.Object)
            .AddSingleton<IAIToolAuditSink>(sink)
            .BuildServiceProvider();

        // Act
        await CreateFunction(AIToolKind.Write, AIToolAccessRule.SignedInUser).InvokeAsync(new AIFunctionArguments { Services = services }, CancellationToken);

        // Assert
        var reason = Assert.Single(sink.Records).Reason;
        Assert.Equal(expected.SanitizeForLog(), reason);
        Assert.DoesNotContain('\n', reason);
        Assert.DoesNotContain('\r', reason);
    }

    [Fact]
    public async Task ACallOfAToolWithNoRule_IsRecordedAsNoRule()
    {
        // Arrange
        var (sink, services) = CreateServices(signedIn: true);
        var function = AIFunctionFactory.Create(() => "done", "audited_tool")
            .WithAccessCheck(AIToolAccessSubject.Create(AIToolAccessSubjectType.ToolInstance, "audited_tool", null, null, AIToolKind.Write));

        // Act
        await function.InvokeAsync(new AIFunctionArguments { Services = services }, CancellationToken);

        // Assert
        var record = Assert.Single(sink.Records);
        Assert.Equal(AIToolAuditOutcome.Denied, record.Outcome);
        Assert.Equal("no_rule", record.Reason);
    }

    [Fact]
    public async Task ACallWhoseCheckThrows_IsRecordedAsAnAccessError()
    {
        // Arrange
        var sink = new RecordingAIToolAuditSink();
        var gate = new Mock<IAIToolAccessGate>();
        gate.Setup(instance => instance.CanCallAsync(It.IsAny<AIToolAccessSubject>(), It.IsAny<AIToolCaller>(), It.IsAny<AIFunctionArguments>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("down"));
        using var services = new ServiceCollection().AddLogging().AddSingleton(gate.Object).AddSingleton<IAIToolAuditSink>(sink).BuildServiceProvider();

        var ran = false;
        var function = AIFunctionFactory.Create(() => ran = true, "audited_tool")
            .WithAccessCheck(AIToolAccessSubject.Create(AIToolAccessSubjectType.ToolInstance, "audited_tool", null, AIToolAccessRule.SignedInUser, AIToolKind.Read));

        // Act
        await function.InvokeAsync(new AIFunctionArguments { Services = services }, CancellationToken);

        // Assert
        Assert.False(ran);
        Assert.Equal("access_error", Assert.Single(sink.Records).Reason);
    }

    [Fact]
    public async Task AToolThatThrows_IsRecordedAsFailed_WithTheTypeOfTheError()
    {
        // Arrange
        var (sink, services) = CreateServices(signedIn: true);
        var function = AIFunctionFactory.Create(new Func<string>(() => throw new TimeoutException()), "audited_tool")
            .WithAccessCheck(AIToolAccessSubject.Create(AIToolAccessSubjectType.ToolInstance, "audited_tool", null, AIToolAccessRule.SignedInUser, AIToolKind.Write));

        // Act
        await Assert.ThrowsAsync<TimeoutException>(async () => await function.InvokeAsync(new AIFunctionArguments { Services = services }, CancellationToken));

        // Assert
        var record = Assert.Single(sink.Records);
        Assert.Equal(AIToolAuditOutcome.Failed, record.Outcome);
        Assert.Equal(nameof(TimeoutException), record.Reason);
    }

    [Fact]
    public async Task AToolThatRefusesItsCallerFromInside_IsRecordedAsDenied_NotAsFailed()
    {
        // Arrange
        var (sink, services) = CreateServices(signedIn: true);
        var function = AIFunctionFactory.Create(() =>
        {
            AIToolInvocation.ReportRefusal("agent_access");

            return "Agent 'x' is not available.";
        }, "audited_tool").WithAccessCheck(AIToolAccessSubject.Create(AIToolAccessSubjectType.AgentProfile, "audited_tool", null, AIToolAccessRule.SignedInUser, AIToolKind.External));

        // Act
        await function.InvokeAsync(new AIFunctionArguments { Services = services }, CancellationToken);

        // Assert
        var record = Assert.Single(sink.Records);
        Assert.Equal(AIToolAuditOutcome.Denied, record.Outcome);
        Assert.Equal("agent_access", record.Reason);
    }

    [Fact]
    public async Task ASinkThatThrows_DoesNotChangeTheCall()
    {
        // Arrange
        var sink = new Mock<IAIToolAuditSink>();
        sink.Setup(instance => instance.RecordAsync(It.IsAny<AIToolAuditRecord>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("audit store down"));
        using var services = new ServiceCollection()
            .AddLogging()
            .AddAuthorizationCore()
            .AddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>()
            .AddSingleton(sink.Object)
            .AddSingleton<IUserAccessor>(new Caller { User = SignedIn() })
            .BuildServiceProvider();

        // Act
        var result = await CreateFunction(AIToolKind.Write, AIToolAccessRule.SignedInUser).InvokeAsync(new AIFunctionArguments { Services = services }, CancellationToken);

        // Assert
        Assert.Equal("done", result?.ToString());
    }

    [Fact]
    public void TheDefaultSinks_AreRegistered()
    {
        // Arrange
        using var services = new ServiceCollection().AddLogging().AddCoreAIOrchestration().BuildServiceProvider();

        // Act
        var auditSink = services.GetService<IAIToolAuditSink>();
        var changeSink = services.GetService<IAIToolAccessChangeSink>();

        // Assert
        Assert.IsType<LoggingAIToolAuditSink>(auditSink);
        Assert.IsType<LoggingAIToolAccessChangeSink>(changeSink);
    }

    [Fact]
    public async Task AnAccessChangeThatLoosens_IsLoggedAsAWarning_WithItsLineBreaksRemoved()
    {
        // Arrange
        var logger = new LevelRecordingLogger();
        var sink = new LoggingAIToolAccessChangeSink(new TypedLogger<LoggingAIToolAccessChangeSink>(logger));

        // Act
        await sink.RecordAsync(new AIToolAccessChangeRecord { ResourceType = "tool-instance", ResourceName = "Refunds\nAI tool access change: forged", Setting = "rule", Change = AIToolAccessChangeTypes.Changed, Loosened = true }, CancellationToken);
        await sink.RecordAsync(new AIToolAccessChangeRecord { ResourceType = "tool-instance", ResourceName = "Refunds", Setting = "rule", Change = AIToolAccessChangeTypes.Changed }, CancellationToken);

        // Assert
        Assert.Equal([LogLevel.Warning, LogLevel.Information], logger.Levels);
        Assert.DoesNotContain(logger.Messages, message => message.Contains('\n'));
        Assert.Contains("setting 'rule'", logger.Messages[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACallWithoutServices_IsWrittenToTheLog_AsAWarningWhenRefused()
    {
        // Arrange
        var logger = new LevelRecordingLogger();
        var subject = AIToolAccessSubject.Create(AIToolAccessSubjectType.ToolInstance, "audited_tool", null, AIToolAccessRule.SignedInUser, AIToolKind.Write);

        // Act
        await AIToolAuditor.RecordCallAsync(null, subject, AIToolCaller.Visitor, AIToolAuditOutcome.Denied, "call_access", null, logger, CancellationToken);

        // Assert
        Assert.Equal([LogLevel.Warning], logger.Levels);
    }

    [Fact]
    public async Task TheToolsNotOffered_AreCapped_AndEachKeepsItsReason()
    {
        // Arrange
        var sink = new RecordingAIToolAuditSink();
        var denied = Enumerable.Range(0, AIToolAuditor.MaxDeniedTools + 50)
            .ToDictionary(index => $"tool_{index:000}", index => index == 0 ? AIToolOfferNotes.OfferError : AIToolOfferNotes.NotAllowed);

        // Act
        await AIToolAuditor.RecordOfferDenialsAsync(sink, AIToolCaller.Visitor, denied, null, CancellationToken);

        // Assert
        var record = Assert.Single(sink.Records);
        Assert.Equal(AIToolAuditor.MaxDeniedTools, record.DeniedTools.Count);
        Assert.Equal(AIToolAuditor.MaxDeniedTools + 50, record.DeniedToolCount);
        Assert.Equal(AIToolOfferNotes.OfferError, record.DeniedToolReasons["tool_000"]);
    }

    [Fact]
    public void AnOfferCheckThatThrew_IsToldApartFromARefusal()
    {
        // Arrange
        var notes = new AIToolOfferNotes();
        var failed = AIToolAccessSubject.Create(AIToolAccessSubjectType.CodeTool, "failed", null, AIToolAccessRule.SignedInUser);
        var refused = AIToolAccessSubject.Create(AIToolAccessSubjectType.CodeTool, "refused", null, AIToolAccessRule.SignedInUser);

        // Act
        notes.NoteFailure(failed);
        notes.NoteRefused("Remote server", AIToolOfferNotes.ConnectionAccess);

        // Assert
        Assert.Equal(AIToolOfferNotes.OfferError, notes.GetReason(failed));
        Assert.Equal(AIToolOfferNotes.NotAllowed, notes.GetReason(refused));
        Assert.Equal(AIToolOfferNotes.ConnectionAccess, notes.TakeRefused()["Remote server"]);
        Assert.Null(notes.TakeRefused());
    }

    [Fact]
    public void ThePersonsAnswers_AreCollectedForTheAudit_AndARefusedCallStaysRefused()
    {
        // Arrange
        var activity = new ChatTurnToolActivity
        {
            ToolCalls =
            [
                new ChatTurnToolCall { CallId = "c1", Name = "delete_item", Arguments = """{"id":1}""", Status = ChatTurnToolCallStatus.AwaitingApproval, ApprovalRequestId = "r1" },
                new ChatTurnToolCall { CallId = "c2", Name = "send_mail", Arguments = "{}", Status = ChatTurnToolCallStatus.AwaitingApproval, ApprovalRequestId = "r2" },
                new ChatTurnToolCall { CallId = "c3", Name = "pay_invoice", Arguments = "{}", Status = ChatTurnToolCallStatus.AwaitingApproval, ApprovalRequestId = "r3" },
                new ChatTurnToolCall { CallId = "c4", Name = "drop_table", Arguments = "{}", Status = ChatTurnToolCallStatus.Requested, NeedsNoApproval = true, Refused = true },
            ],
        };
        var history = new List<ChatMessage> { new(ChatRole.User, "Do it") };
        var rejected = new HashSet<string>(StringComparer.Ordinal);
        var denials = new List<AIToolApprovalDenial>();
        var request = CreateResumeRequest(new Dictionary<string, bool> { ["r1"] = true, ["r2"] = false });
        using var scope = AIInvocationScope.Begin();

        // Act
        ChatTurnResume.Apply(activity, request, history, rejected, scope.Context, denials);

        // Assert
        Assert.Equal(
            [("send_mail", AIToolApprovalDenial.Rejected), ("pay_invoice", AIToolApprovalDenial.NotAnswered)],
            denials.Select(denial => (denial.ToolName, denial.Reason)));

        // Nobody was asked about the refused call, so it failed: only what the person did not allow shows as denied.
        Assert.Equal(ChatTurnToolCallStatus.Failed, activity.ToolCalls[3].Status);
        Assert.Equal(["c2", "c3"], rejected.Order(StringComparer.Ordinal));

        var response = history.SelectMany(message => message.Contents).OfType<ToolApprovalResponseContent>().Single(answer => answer.ToolCall is FunctionCallContent { CallId: "c4" });
        Assert.False(response.Approved);
    }

    [Fact]
    public async Task ThePersonsAnswers_AreRecordedAsDenied_WithThePersonApproval()
    {
        // Arrange
        var (sink, services) = CreateServices(signedIn: true);
        var denials = new[] { AIToolApprovalDenial.Create("send_mail", "c2", new Dictionary<string, object> { ["to"] = "a@b.c" }, wasAnswered: true) };

        // Act
        await AIToolAuditor.RecordApprovalDenialsAsync(services, AIToolCaller.FromPrincipal(SignedIn()), denials, null, CancellationToken);

        // Assert
        var record = Assert.Single(sink.Records);
        Assert.Equal(AIToolAuditOutcome.Denied, record.Outcome);
        Assert.Equal("rejected", record.Reason);
        Assert.Equal(AIToolApproval.Person, record.Approval);
        Assert.Equal("someone", record.Approver);
        Assert.Equal("c2", record.CallId);
    }

    /// <summary>
    /// Verifies that a tool stopped while it runs, and one whose request was cancelled just as it finished, are both
    /// recorded: what they did may have taken effect.
    /// </summary>
    [Theory]
    [InlineData(true, AIToolAuditOutcome.Failed)]
    [InlineData(false, AIToolAuditOutcome.Succeeded)]
    public async Task ACallWhoseRequestIsCancelled_IsStillRecorded(bool toolStops, AIToolAuditOutcome expected)
    {
        // Arrange
        var (sink, services) = CreateServices(signedIn: true);
        sink.ThrowWhenCancelled = true;
        using var stop = new CancellationTokenSource();
        var function = AIFunctionFactory.Create(
            () =>
            {
                stop.Cancel();

                return toolStops ? throw new OperationCanceledException(stop.Token) : "done";
            },
            "audited_tool").WithAccessCheck(AIToolAccessSubject.Create(AIToolAccessSubjectType.ToolInstance, "audited_tool", null, AIToolAccessRule.SignedInUser, AIToolKind.Write));

        // Act
        await Record.ExceptionAsync(async () => await function.InvokeAsync(new AIFunctionArguments { Services = services }, stop.Token));

        // Assert
        var record = Assert.Single(sink.Records);
        Assert.Equal(expected, record.Outcome);
        Assert.Equal(toolStops ? "cancelled" : null, record.Reason);
    }

    /// <summary>
    /// Verifies that the record of a rejected call says what the tool is and does, which the stored call keeps from the
    /// approval request, for the assistant's own calls and for an agent's.
    /// </summary>
    [Fact]
    public async Task ARejectedCallOfARemoteTool_IsRecordedAsWhatItIs()
    {
        // Arrange
        var (sink, services) = CreateServices(signedIn: true);
#pragma warning disable MEAI001
        var request = new ToolApprovalRequestContent("r1", new FunctionCallContent("c1", "send_mail", new Dictionary<string, object>()));
#pragma warning restore MEAI001
        ToolApprovalRequests.SetTool(request, AIToolAccessSubject.Create(AIToolAccessSubjectType.McpTool, "send_mail", "conn", AIToolAccessRule.SignedInUser, AIToolKind.External));
        var run = new ChatTurnAgentRun();
        AgentRunHistory.Record(run, new ChatResponseUpdate(ChatRole.Assistant, [request]));

        // The call is stored with the conversation until the person answers.
        var stored = JsonSerializer.Deserialize<ChatTurnToolCall>(JsonSerializer.Serialize(Assert.Single(run.ToolCalls)));
        var denials = new List<AIToolApprovalDenial>();
        var activity = new ChatTurnToolActivity { ToolCalls = [stored] };
        using var scope = AIInvocationScope.Begin();
        ChatTurnResume.Apply(activity, CreateResumeRequest(new Dictionary<string, bool> { ["r1"] = false }), [], new HashSet<string>(), scope.Context, denials);

        // Act
        await AIToolAuditor.RecordApprovalDenialsAsync(services, AIToolCaller.FromPrincipal(SignedIn()), denials, null, CancellationToken);

        // Assert
        var record = Assert.Single(sink.Records);
        Assert.Equal((AIToolAccessSubjectType.McpTool, AIToolKind.External), (record.SubjectType, record.Kind));
    }

    private static AGUIRunRequest CreateResumeRequest(IReadOnlyDictionary<string, bool> answers)
    {
        var input = new
        {
            threadId = "thread-1",
            runId = "run-2",
            messages = Array.Empty<object>(),
            tools = Array.Empty<object>(),
            context = Array.Empty<object>(),
            forwardedProps = new { profileId = "profile-1" },
            resume = answers
                .Select(answer => new { interruptId = answer.Key, status = "resolved", payload = new { approved = answer.Value } })
                .ToArray(),
        };

        return AGUIRunRequest.From(AGUIJson.DeserializeInput(JsonSerializer.SerializeToElement(input)));
    }

    private static AIFunction CreateFunction(AIToolKind kind, AIToolAccessRule rule)
        => AIFunctionFactory.Create(() => "done", "audited_tool")
            .WithAccessCheck(AIToolAccessSubject.Create(AIToolAccessSubjectType.ToolInstance, "audited_tool", null, rule, kind));

    private static ClaimsPrincipal SignedIn()
        => new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "someone"), new Claim(ClaimTypes.NameIdentifier, "user-42")], "test"));

    private static (RecordingAIToolAuditSink Sink, ServiceProvider Services) CreateServices(bool signedIn)
    {
        var sink = new RecordingAIToolAuditSink();
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddAuthorizationCore();
        services.AddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>();
        services.AddSingleton<IAIToolAuditSink>(sink);
        services.AddSingleton<IUserAccessor>(new Caller { User = signedIn ? SignedIn() : new ClaimsPrincipal(new ClaimsIdentity()) });

        return (sink, services.BuildServiceProvider());
    }

    private sealed class Caller : IUserAccessor
    {
        public ClaimsPrincipal User { get; set; }
    }

    private sealed class LevelRecordingLogger : ILogger
    {
        public List<LogLevel> Levels { get; } = [];

        public List<string> Messages { get; } = [];

        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            Levels.Add(logLevel);
            Messages.Add(formatter(state, exception));
        }
    }

    private sealed class TypedLogger<T> : ILogger<T>
    {
        private readonly ILogger _inner;

        public TypedLogger(ILogger inner)
        {
            _inner = inner;
        }

        public IDisposable BeginScope<TState>(TState state) => _inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => _inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            => _inner.Log(logLevel, eventId, state, exception, formatter);
    }
}
