using System.Security.Claims;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.Tests.Tooling;

#pragma warning disable MEAI001 // Tool approvals are a preview API of Microsoft.Extensions.AI.

/// <summary>
/// Checks that a call that waits for a person's approval is checked by the access gate before the person is asked.
/// </summary>
public sealed class ToolApprovalAccessCheckTests
{
    private const string ToolName = "refund_order";

    /// <summary>
    /// Verifies that a call the gate would refuse is refused without asking anyone, that the model is told, and that the
    /// refusal is audited.
    /// </summary>
    /// <param name="streaming">Whether the response is streamed.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACallTheGateWouldRefuse_IsRefusedWithoutAskingAPerson(bool streaming)
    {
        var gate = new StubGate(name => name != ToolName);
        var (services, sink) = CreateServices(gate);
        var ran = 0;
        var provider = new ScriptedChatClient(
            CallResponse(("call-1", ToolName)),
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "The refund was not done.")));

        var contents = await CompleteAsync(services, provider, [CreateApprovalTool(ToolName, () => ran++)], streaming);

        Assert.DoesNotContain(contents, content => content is ToolApprovalRequestContent);
        Assert.Contains(contents, content => content is TextContent { Text: "The refund was not done." });
        Assert.Equal(0, ran);

        // The model was told that the call was refused.
        var result = Assert.Single(provider.Histories[^1].SelectMany(message => message.Contents).OfType<FunctionResultContent>());
        Assert.Equal("call-1", result.CallId);
        Assert.Contains(ToolApprovalRequests.RefusedReason, result.Result?.ToString(), StringComparison.Ordinal);

        // The chat is told that the call failed.
        Assert.True(ToolCallFailures.IsFailure(Assert.Single(contents.OfType<FunctionResultContent>())));

        var record = Assert.Single(sink.Records);
        Assert.Equal(AIToolAuditOutcome.Denied, record.Outcome);
        Assert.Equal(ToolName, record.ToolName);
        Assert.Equal(1, gate.CallChecks);
    }

    /// <summary>
    /// Verifies that a model that keeps asking for a call the gate refuses is never answered with an approval card: after
    /// a few rounds the run ends, the last refused call answered with the reason, and each refused call audited once.
    /// </summary>
    /// <param name="streaming">Whether the response is streamed.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AModelThatKeepsMakingARefusedCall_NeverGetsAnApprovalCard_AndTheRunEnds(bool streaming)
    {
        var gate = new StubGate(name => name != ToolName);
        var (services, sink) = CreateServices(gate);
        var ran = 0;
        var provider = new ScriptedChatClient([.. Enumerable.Range(1, 10).Select(round => CallResponse(($"call-{round}", ToolName)))]);

        var contents = await CompleteAsync(services, provider, [CreateApprovalTool(ToolName, () => ran++)], streaming);

        Assert.DoesNotContain(contents, content => content is ToolApprovalRequestContent);
        Assert.Equal(0, ran);

        // The run ended after a few rounds instead of asking the model for ever.
        Assert.InRange(provider.Histories.Count, 2, 5);

        // The last call is answered with the reason, so a caller that keeps the history has its result.
        var lastCall = $"call-{provider.Histories.Count}";
        Assert.Contains(contents, content => content is FunctionCallContent { CallId: var id } && id == lastCall);
        var result = Assert.Single(contents.OfType<FunctionResultContent>(), result => result.CallId == lastCall);
        Assert.Contains(ToolApprovalRequests.RefusedReason, result.Result?.ToString(), StringComparison.Ordinal);
        Assert.All(contents.OfType<FunctionResultContent>(), refused => Assert.True(ToolCallFailures.IsFailure(refused)));

        // Each refused call is audited once.
        Assert.Equal(provider.Histories.Count, sink.Records.Count);
        Assert.All(sink.Records, record => Assert.Equal(AIToolAuditOutcome.Denied, record.Outcome));
        Assert.Equal(provider.Histories.Count, gate.CallChecks);
    }



    /// <summary>
    /// Verifies that a call the gate allows still asks a person.
    /// </summary>
    /// <param name="streaming">Whether the response is streamed.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACallTheGateAllows_StillAsksAPerson(bool streaming)
    {
        var (services, sink) = CreateServices(new StubGate(_ => true));
        var provider = new ScriptedChatClient(CallResponse(("call-1", ToolName)));

        var contents = await CompleteAsync(services, provider, [CreateApprovalTool(ToolName, () => { })], streaming);

        var request = Assert.Single(contents.OfType<ToolApprovalRequestContent>());
        Assert.False(ToolApprovalRequests.NeedsNoApproval(request));
        Assert.Empty(sink.Records);

        // The request carries what the tool is, for the record of a call the person rejects.
        var stored = new CrestApps.Core.AI.Models.ChatTurnToolCall();
        ToolApprovalRequests.CopyTool(request, stored);
        Assert.NotNull(stored.ToolType);
        Assert.NotNull(stored.ToolKind);
    }

    /// <summary>
    /// Verifies that, in a round where another call still waits for a person, the call the gate would refuse is not
    /// shown to the person, and is not run when the run resumes.
    /// </summary>
    [Fact]
    public async Task ARefusedCall_BesideACallThatAsks_IsNotShownToThePerson()
    {
        var (services, _) = CreateServices(new StubGate(name => name != ToolName));
        var provider = new ScriptedChatClient(CallResponse(("call-1", ToolName), ("call-2", "send_receipt")));

        var contents = await CompleteAsync(
            services,
            provider,
            [CreateApprovalTool(ToolName, () => { }), CreateApprovalTool("send_receipt", () => { })],
            streaming: false);

        var requests = contents.OfType<ToolApprovalRequestContent>().ToDictionary(request => ((FunctionCallContent)request.ToolCall).Name);

        Assert.True(ToolApprovalRequests.NeedsNoApproval(requests[ToolName]));
        Assert.False(ToolApprovalRequests.NeedsNoApproval(requests["send_receipt"]));

        // When the run resumes, the call that was approved without a person is rejected with the reason, not run.
        var history = new List<ChatMessage>
        {
            new(ChatRole.Assistant, [.. requests.Values]),
            new(ChatRole.User, [requests[ToolName].CreateResponse(approved: true), requests["send_receipt"].CreateResponse(approved: true)]),
        };

        ToolApprovalRequests.RejectApprovalsThatNowNeedAPerson(history, [CreateApprovalTool(ToolName, () => { }), CreateApprovalTool("send_receipt", () => { })]);

        var answers = history[1].Contents.OfType<ToolApprovalResponseContent>().ToDictionary(answer => ((FunctionCallContent)answer.ToolCall).Name);

        Assert.False(answers[ToolName].Approved);
        Assert.Equal(ToolApprovalRequests.RefusedReason, answers[ToolName].Reason);
        Assert.True(answers["send_receipt"].Approved);
    }

    /// <summary>
    /// Verifies that a round with a refused call and a call whose tool needs no approval is answered without asking a
    /// person: nothing is left for a person to decide, so the refused call is answered with the reason and the other runs.
    /// </summary>
    /// <param name="streaming">Whether the response is streamed.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusedCall_BesideACallThatNeedsNoApproval_AsksNobody(bool streaming)
    {
        var (services, _) = CreateServices(new StubGate(name => name != ToolName));
        var refundRan = 0;
        var lookupRan = 0;
        var provider = new ScriptedChatClient(
            CallResponse(("call-1", ToolName), ("call-2", "look_up_order")),
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "Order 42 was found; the refund was not done.")));

        var contents = await CompleteAsync(
            services,
            provider,
            [CreateApprovalTool(ToolName, () => refundRan++), CreateTool("look_up_order", () => lookupRan++)],
            streaming);

        Assert.DoesNotContain(contents, content => content is ToolApprovalRequestContent);
        Assert.Contains(contents, content => content is TextContent { Text: "Order 42 was found; the refund was not done." });
        Assert.Equal(0, refundRan);
        Assert.Equal(1, lookupRan);

        var results = provider.Histories[^1].SelectMany(message => message.Contents).OfType<FunctionResultContent>().ToDictionary(result => result.CallId);

        Assert.Contains(ToolApprovalRequests.RefusedReason, results["call-1"].Result?.ToString(), StringComparison.Ordinal);
        Assert.Equal("done", results["call-2"].Result?.ToString());
    }

    private static async Task<List<AIContent>> CompleteAsync(IServiceProvider services, ScriptedChatClient provider, IList<AITool> tools, bool streaming)
    {
        var client = new ChatClientBuilder(provider)
            .UseToolApprovalAccessCheck()
            .UseFunctionInvocation()
            .Build(services);

        var options = new ChatOptions { Tools = tools };
        List<ChatMessage> messages = [new(ChatRole.User, "Refund order 42.")];

        if (!streaming)
        {
            var response = await client.GetResponseAsync(messages, options, TestContext.Current.CancellationToken);

            return [.. response.Messages.SelectMany(message => message.Contents)];
        }

        var contents = new List<AIContent>();

        await foreach (var update in client.GetStreamingResponseAsync(messages, options, TestContext.Current.CancellationToken))
        {
            contents.AddRange(update.Contents);
        }

        // Streamed text arrives in pieces; the test compares it whole.
        var text = string.Concat(contents.OfType<TextContent>().Select(content => content.Text));
        contents.RemoveAll(content => content is TextContent);

        if (text.Length > 0)
        {
            contents.Add(new TextContent(text));
        }

        return contents;
    }

    private static ChatResponse CallResponse(params (string CallId, string Name)[] calls)
    {
        return new ChatResponse(new ChatMessage(
            ChatRole.Assistant,
            [.. calls.Select(call => (AIContent)new FunctionCallContent(call.CallId, call.Name, new Dictionary<string, object> { ["orderId"] = "42" }))]));
    }

    private static AIFunction CreateApprovalTool(string name, Action onRun)
    {
        var subject = AIToolAccessSubject.Create(AIToolAccessSubjectType.ToolInstance, name, null, AIToolAccessRule.SignedInUser, AIToolKind.Write, requiresApproval: true);
        var function = AIFunctionFactory.Create(
            (string orderId) =>
            {
                onRun();

                return "done";
            },
            name);

        return new ApprovalRequiredAIFunction(function).WithAccessCheck(subject);
    }

    private static AIFunction CreateTool(string name, Action onRun)
    {
        var subject = AIToolAccessSubject.Create(AIToolAccessSubjectType.ToolInstance, name, null, AIToolAccessRule.SignedInUser, AIToolKind.Read, requiresApproval: false);
        var function = AIFunctionFactory.Create(
            (string orderId) =>
            {
                onRun();

                return "done";
            },
            name);

        return function.WithAccessCheck(subject);
    }

    private static (ServiceProvider Services, RecordingAIToolAuditSink Sink) CreateServices(IAIToolAccessGate gate)
    {
        var sink = new RecordingAIToolAuditSink();
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddSingleton(gate);
        services.AddSingleton<IAIToolAuditSink>(sink);
        services.AddSingleton<IUserAccessor>(new Caller
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "someone")], "test")),
        });

        return (services.BuildServiceProvider(), sink);
    }

    private sealed class StubGate : IAIToolAccessGate
    {
        private readonly Func<string, bool> _allows;

        public StubGate(Func<string, bool> allows)
        {
            _allows = allows;
        }

        public int CallChecks { get; private set; }

        public ValueTask<bool> CanOfferAsync(AIToolAccessSubject tool, AIToolCaller caller, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(true);
        }

        public ValueTask<AIToolAccessDecision> CanCallAsync(AIToolAccessSubject tool, AIToolCaller caller, AIFunctionArguments arguments, CancellationToken cancellationToken = default)
        {
            CallChecks++;

            return ValueTask.FromResult(_allows(tool.Name) ? AIToolAccessDecision.Allow() : AIToolAccessDecision.Refuse());
        }
    }

    private sealed class ScriptedChatClient : IChatClient
    {
        private readonly Queue<ChatResponse> _responses;

        public ScriptedChatClient(params ChatResponse[] responses)
        {
            _responses = new Queue<ChatResponse>(responses);
        }

        public List<List<ChatMessage>> Histories { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions options = null, CancellationToken cancellationToken = default)
        {
            Histories.Add([.. messages]);

            return Task.FromResult(_responses.Count > 0 ? _responses.Dequeue() : new ChatResponse(new ChatMessage(ChatRole.Assistant, "No more answers.")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);

            foreach (var update in response.ToChatResponseUpdates())
            {
                yield return update;
            }
        }

        public object GetService(Type serviceType, object serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class Caller : IUserAccessor
    {
        public ClaimsPrincipal User { get; set; }
    }
}
