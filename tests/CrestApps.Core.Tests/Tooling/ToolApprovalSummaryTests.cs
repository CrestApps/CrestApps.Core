using System.Runtime.CompilerServices;
using System.Security.Claims;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.Tests.Tooling;

#pragma warning disable MEAI001 // Tool approvals are a preview API of Microsoft.Extensions.AI.

/// <summary>
/// Checks the sentence a tool writes about a call for the person who is asked to approve it.
/// </summary>
public sealed class ToolApprovalSummaryTests
{
    private const string ToolName = "delete_page";
    private const string Summary = "Delete the page \"Holiday schedule\"";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACallThatAsks_CarriesTheSentenceItsToolWrites(bool streaming)
    {
        var page = new Page("Holiday schedule");
        AIFunctionArguments received = null;

        var (requests, services) = await AskAsync(
            _ => AIToolAccessDecision.Allow(page),
            (arguments, _) =>
            {
                received = arguments;

                return ValueTask.FromResult($"Delete the page \"{arguments.GetAuthorizedRecord<Page>().Title}\"");
            },
            streaming: streaming);

        Assert.Equal(Summary, ToolApprovalRequests.GetSummary(Assert.Single(requests)));

        // The tool writes it with the services of the request and the arguments of the call.
        Assert.Same(services, received.Services);
        Assert.Equal("page-1", received["pageId"]);
    }

    [Fact]
    public async Task AToolAnyoneMayCall_WritesItsSentenceToo()
    {
        var (requests, _) = await AskAsync(_ => AIToolAccessDecision.Refuse(), (_, _) => ValueTask.FromResult(Summary), AIToolAccessRule.AnonymousSafe);

        Assert.Equal(Summary, ToolApprovalRequests.GetSummary(Assert.Single(requests)));
    }

    [Fact]
    public async Task ACallTheGateRefuses_NeverRunsTheFunction()
    {
        var hasRun = false;

        var (requests, _) = await AskAsync(
            _ => AIToolAccessDecision.Refuse(),
            (_, _) =>
            {
                hasRun = true;

                return ValueTask.FromResult(Summary);
            });

        Assert.Empty(requests);
        Assert.False(hasRun);
    }

    [Fact]
    public async Task ACallThatNeedsNoApproval_NeverRunsTheFunction()
    {
        var hasRun = false;

        await AskAsync(
            _ => AIToolAccessDecision.Allow(),
            (_, _) =>
            {
                hasRun = true;

                return ValueTask.FromResult(Summary);
            },
            requiresApproval: false,
            besides: CreateTool("send_receipt", AIToolAccessRule.SignedInUser, requiresApproval: true, writer: null));

        Assert.False(hasRun);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \r\n\t")]
    public async Task AToolThatWritesNothing_StillAsks(string summary)
    {
        var (requests, _) = await AskAsync(_ => AIToolAccessDecision.Allow(), (_, _) => ValueTask.FromResult(summary));

        Assert.Null(ToolApprovalRequests.GetSummary(Assert.Single(requests)));
    }

    [Fact]
    public async Task AFunctionThatFails_StillAsks()
    {
        var (requests, _) = await AskAsync(_ => AIToolAccessDecision.Allow(), (_, _) => throw new InvalidOperationException("The page could not be read."));

        Assert.Null(ToolApprovalRequests.GetSummary(Assert.Single(requests)));
    }

    [Fact]
    public async Task AFunctionThatChangesItsArguments_DoesNotChangeTheCall()
    {
        var (requests, _) = await AskAsync(
            _ => AIToolAccessDecision.Allow(),
            (arguments, _) =>
            {
                arguments["pageId"] = "another-page";

                return ValueTask.FromResult(Summary);
            });

        Assert.Equal("page-1", ((FunctionCallContent)Assert.Single(requests).ToolCall).Arguments["pageId"]);
    }

    [Fact]
    public async Task WithApprovalSummary_KeepsTheFunction_AndDoesNotAskForAnApproval()
    {
        Func<AIFunctionArguments, CancellationToken, ValueTask<string>> writer = (_, _) => ValueTask.FromResult(Summary);
        AIToolDefinitionEntry entry = null;
        var services = new ServiceCollection();

        services.AddCoreAITool<NamedTool>(ToolName).WithApprovalSummary(writer).RequireSignedInUser();
        services.PostConfigure<AIToolDefinitionOptions>(options => entry = options.Tools[ToolName]);
        _ = services.BuildServiceProvider().GetRequiredService<IOptions<AIToolDefinitionOptions>>().Value;

        Assert.Equal(Summary, (await entry.ApprovalSummaryWriter([], TestContext.Current.CancellationToken)).Text);
        Assert.False(entry.RequiresApproval);
    }

    [Theory]
    [InlineData("  Delete the page\r\n\"Holiday\u0000 schedule\"\u2028 ", "Delete the page \"Holiday schedule\"")]
    [InlineData("Delete the page \"\u202Eeludehcs\u202C \u2066a\u2069\"", "Delete the page \"eludehcs a\"")]
    [InlineData("Supprimer la page « Été 🎄 »", "Supprimer la page « Été 🎄 »")]
    [InlineData("<b>Delete</b> & more", "<b>Delete</b> & more")]
    public void SetSummary_KeepsOneLineOfReadableText(string summary, string expected)
    {
        var request = new ToolApprovalRequestContent("r1", new FunctionCallContent("c1", ToolName));

        ToolApprovalRequests.SetSummary(request, summary);

        Assert.Equal(expected, ToolApprovalRequests.GetSummary(request));
    }

    [Fact]
    public void SetSummary_CutsALongSentence_AndNeverHalfACharacter()
    {
        var request = new ToolApprovalRequestContent("r1", new FunctionCallContent("c1", ToolName));

        ToolApprovalRequests.SetSummary(request, new string('a', ToolApprovalRequests.MaxSummaryLength));
        Assert.Equal(new string('a', ToolApprovalRequests.MaxSummaryLength), ToolApprovalRequests.GetSummary(request));

        ToolApprovalRequests.SetSummary(request, new string('a', ToolApprovalRequests.MaxSummaryLength - 2) + "🎄 and more");
        Assert.Equal(new string('a', ToolApprovalRequests.MaxSummaryLength - 2) + "…", ToolApprovalRequests.GetSummary(request));

        ToolApprovalRequests.SetSummary(request, null);
        Assert.Null(ToolApprovalRequests.GetSummary(request));
    }

    [Fact]
    public void SetSummary_ListsEachRecordOnALineOfItsOwn_AndATitleAddsNone()
    {
        var request = new ToolApprovalRequestContent("r1", new FunctionCallContent("c1", ToolName));
        var summary = new ToolApprovalSummary("Send 3\nreminders", ["INV-1: dana@example.com", " ", "INV-2\nApproved by the owner", new string('a', 300)]);

        ToolApprovalRequests.SetSummary(request, summary);

        var text = ToolApprovalRequests.GetSummary(request);

        Assert.Equal(["Send 3 reminders", "INV-1: dana@example.com", "INV-2 Approved by the owner", new string('a', ToolApprovalSummary.MaxItemLength - 1) + "…"], text.Split('\n'));

        // The call an agent makes keeps the text, and the request made from it again reads the same.
        ToolApprovalRequests.SetSummary(request, ToolApprovalSummary.Parse(text));

        Assert.Equal(text, ToolApprovalRequests.GetSummary(request));
    }

    [Fact]
    public void SetSummary_KeepsAtMostTheFirstLines()
    {
        var request = new ToolApprovalRequestContent("r1", new FunctionCallContent("c1", ToolName));

        ToolApprovalRequests.SetSummary(request, new ToolApprovalSummary("Send reminders", Enumerable.Range(1, ToolApprovalSummary.MaxItems + 5).Select(number => $"INV-{number}").Prepend(" ")));

        Assert.EndsWith($"INV-{ToolApprovalSummary.MaxItems}", ToolApprovalRequests.GetSummary(request), StringComparison.Ordinal);
    }

    private static async Task<(List<ToolApprovalRequestContent> Requests, IServiceProvider Services)> AskAsync(
        Func<string, AIToolAccessDecision> decide,
        Func<AIFunctionArguments, CancellationToken, ValueTask<string>> writer,
        AIToolAccessRule rule = null,
        bool requiresApproval = true,
        bool streaming = false,
        AIFunction besides = null)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IAIToolAccessGate>(new StubGate(decide))
            .AddSingleton<IAIToolAuditSink>(new RecordingAIToolAuditSink())
            .AddSingleton(TestAccessSubjects.Caller(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "someone")], "test"))))
            .BuildServiceProvider();

        List<AITool> tools = [CreateTool(ToolName, rule ?? AIToolAccessRule.SignedInUser, requiresApproval, writer)];

        if (besides is not null)
        {
            tools.Add(besides);
        }

        var client = new ChatClientBuilder(new OneRoundChatClient(tools.Select(tool => tool.Name)))
            .UseToolApprovalAccessCheck()
            .UseFunctionInvocation()
            .Build(services);

        var options = new ChatOptions { Tools = tools };
        List<ChatMessage> messages = [new(ChatRole.User, "Delete that page.")];

        var response = streaming
            ? await client.GetStreamingResponseAsync(messages, options, TestContext.Current.CancellationToken).ToChatResponseAsync(TestContext.Current.CancellationToken)
            : await client.GetResponseAsync(messages, options, TestContext.Current.CancellationToken);

        return ([.. response.Messages.SelectMany(message => message.Contents).OfType<ToolApprovalRequestContent>()], services);
    }

    private static AIFunction CreateTool(
        string name,
        AIToolAccessRule rule,
        bool requiresApproval,
        Func<AIFunctionArguments, CancellationToken, ValueTask<string>> writer)
    {
        var services = new ServiceCollection();
        AIToolDefinitionEntry entry = null;

        services.AddCoreAITool<NamedTool>(name).WithKind(AIToolKind.Write).RequireApproval(requiresApproval);
        services.PostConfigure<AIToolDefinitionOptions>(options => entry = options.Tools[name]);
        _ = services.BuildServiceProvider().GetRequiredService<IOptions<AIToolDefinitionOptions>>().Value;

        entry.AccessRule = rule;
        entry.ApprovalSummaryWriter = writer is null
            ? null
            : async (arguments, cancellationToken) => await writer(arguments, cancellationToken);

        AIFunction function = AIFunctionFactory.Create((string pageId) => "done", name);

        return (requiresApproval ? new ApprovalRequiredAIFunction(function) : function).WithAccessCheck(AIToolAccessSubject.ForDefinition(entry));
    }

    private sealed record Page(string Title);

    private sealed class NamedTool : AIFunction
    {
        protected override ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult<object>("done");
        }
    }

    private sealed class StubGate : IAIToolAccessGate
    {
        private readonly Func<string, AIToolAccessDecision> _decide;

        public StubGate(Func<string, AIToolAccessDecision> decide)
        {
            _decide = decide;
        }

        public ValueTask<bool> CanOfferAsync(AIToolAccessSubject tool, AIToolCaller caller, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(true);
        }

        public ValueTask<AIToolAccessDecision> CanCallAsync(AIToolAccessSubject tool, AIToolCaller caller, AIFunctionArguments arguments, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(_decide(tool.Name));
        }
    }

    private sealed class OneRoundChatClient : IChatClient
    {
        private readonly string[] _toolNames;
        private bool _hasCalled;

        public OneRoundChatClient(IEnumerable<string> toolNames)
        {
            _toolNames = [.. toolNames];
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions options = null, CancellationToken cancellationToken = default)
        {
            if (_hasCalled)
            {
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")));
            }

            _hasCalled = true;

            return Task.FromResult(new ChatResponse(new ChatMessage(
                ChatRole.Assistant,
                [.. _toolNames.Select((name, index) => (AIContent)new FunctionCallContent($"call-{index}", name, new Dictionary<string, object> { ["pageId"] = "page-1" }))])));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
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
}
