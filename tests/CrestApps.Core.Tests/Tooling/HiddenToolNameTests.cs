using System.Text.Json;
using CrestApps.Core.AI;
using CrestApps.Core.AI.AGUI;
using CrestApps.Core.AI.Chat.Hubs;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace CrestApps.Core.Tests.Tooling;

/// <summary>
/// A client that declares a tool learns nothing about a tool of the application the caller may not use, and its tool never
/// stands in for one.
/// </summary>
#pragma warning disable MEAI001 // Tool approvals are a preview API of Microsoft.Extensions.AI.
public sealed class HiddenToolNameTests
{
    private const string UnusedName = "unused_name";

    /// <summary>
    /// The name of each kind of tool, when the caller may not use the tool, is offered as the client's exactly as a name
    /// nothing has.
    /// </summary>
    [Fact]
    public async Task AHiddenName_LooksToTheClientLikeAnUnusedOne()
    {
        string[] names = ["hidden_entry", "hidden_tool", "hidden_alias", HiddenInstance.GetFunctionName(), "hidden_agent", "hidden_remote", UnusedName];

        using var invocation = AIInvocationScope.Begin();

        var entries = await CreateRegistry(TestAccessSubjects.Gate()).GetAllAsync(CreateContext(names), TestContext.Current.CancellationToken);

        Assert.Equal(names, entries.Select(entry => entry.Name));
        Assert.All(entries, entry => Assert.Equal(AIToolAccessSubjectType.ClientTool, entry.AccessSubject.Type));
        Assert.All(names, name => Assert.True(OfferedClientTools.Contains(name)));
    }

    /// <summary>
    /// The same names are the application's for a caller who may use the tools.
    /// </summary>
    [Fact]
    public async Task ANameOfAToolTheCallerMayUse_StaysTheApplications()
    {
        string[] names = ["hidden_entry", "HIDDEN_TOOL", "hidden_alias", HiddenInstance.GetFunctionName(), "hidden_agent", "hidden_remote", UnusedName];

        using var invocation = AIInvocationScope.Begin();

        var entries = await CreateRegistry(TestAccessSubjects.Gate(allowAll: true)).GetAllAsync(CreateContext(names), TestContext.Current.CancellationToken);
        var clientTools = entries.Where(entry => entry.AccessSubject.Type == AIToolAccessSubjectType.ClientTool);

        Assert.Equal([UnusedName], clientTools.Select(entry => entry.Name));
        Assert.Equal([UnusedName], names.Where(OfferedClientTools.Contains));
    }

    /// <summary>
    /// The dependencies of a hidden tool are not pulled in by a client tool of its name, which would show what it needs.
    /// </summary>
    [Fact]
    public async Task AClientToolWithAHiddenName_DoesNotBringTheDependenciesOfTheHiddenTool()
    {
        var context = CreateContext(["hidden_tool"]);

        await CreateRegistry(TestAccessSubjects.Gate(), Entry("dependency", AIToolAccessRule.AnonymousSafe)).GetAllAsync(context, TestContext.Current.CancellationToken);

        Assert.False(context.AdditionalProperties.ContainsKey(AICompletionContextKeys.DependencyToolNames));
    }

    /// <summary>
    /// A call shows the title of an agent only to a caller who is offered the agent.
    /// </summary>
    /// <param name="callers">Who may call the agent.</param>
    /// <param name="expected">The title a visitor sees.</param>
    [Theory]
    [InlineData(AIToolCallers.Anyone, "Payroll Agent")]
    [InlineData(AIToolCallers.SignedInUsers, null)]
    public async Task TheTitleOfAnAgent_IsShownOnlyToACallerWhoIsOfferedIt(AIToolCallers callers, string expected)
    {
        var agent = new AIProfile { Type = AIProfileType.Agent, Name = "hidden_agent", DisplayText = "Payroll Agent", Description = "Runs the payroll." };

        agent.Put(new AIAgentAccessMetadata { Callers = callers });

        await using var services = new ServiceCollection()
            .AddSingleton(TestAccessSubjects.Gate())
            .AddSingleton(TestAccessSubjects.Caller(null))
            .AddSingleton(CreateProfileManager(agent))
            .BuildServiceProvider();

        var resolver = AIChatHubCore<IAIChatHubClient>.CreateToolDisplayTextResolver(services, NullLogger.Instance);

        Assert.Equal(expected, await resolver("hidden_agent", TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// A call to a client tool that waits with the other calls of its round is kept, and audited when a person rejects it,
    /// as the client's, not as the registered tool that has its name.
    /// </summary>
    [Fact]
    public async Task AWaitingCallToAClientTool_IsKeptAndAuditedAsTheClients()
    {
        var writer = new AGUIRunEventWriter("thread-1", "run-1", (_, _) => ValueTask.CompletedTask, new HashSet<string>(["hidden_tool"]));
        var request = new ToolApprovalRequestContent("approval-1", new FunctionCallContent("c1", "hidden_tool"));

        await writer.WriteUpdateAsync(new ChatResponseUpdate(ChatRole.Assistant, [request]), "m1", TestContext.Current.CancellationToken);

        var call = Assert.Single(writer.ToolCalls);

        Assert.Equal(AIToolAccessSubjectType.ClientTool, call.ToolType);

        var sink = new Mock<IAIToolAuditSink>();
        var records = new List<AIToolAuditRecord>();

        sink
            .Setup(service => service.RecordAsync(It.IsAny<AIToolAuditRecord>(), It.IsAny<CancellationToken>()))
            .Callback((AIToolAuditRecord record, CancellationToken _) => records.Add(record))
            .Returns(Task.CompletedTask);

        await using var services = new ServiceCollection()
            .AddSingleton(sink.Object)
            .AddSingleton(Options.Create(CreateDefinitions()))
            .BuildServiceProvider();

        await AIToolAuditor.RecordApprovalDenialsAsync(
            services,
            AIToolCaller.Visitor,
            [AIToolApprovalDenial.Create(call, new Dictionary<string, object>(), wasAnswered: true)],
            NullLogger.Instance,
            TestContext.Current.CancellationToken);

        var audited = Assert.Single(records);

        Assert.Equal(AIToolAccessSubjectType.ClientTool, audited.SubjectType);
        Assert.Equal(AIToolKind.Unspecified, audited.Kind);
    }

    /// <summary>
    /// An approval given to a client's tool does not run a tool of the application that has its name by the time the run
    /// resumes, nor does a client's tool answer for the application's; an approval of the same tool still stands.
    /// </summary>
    /// <param name="asked">What the person was asked about.</param>
    /// <param name="isServerTool">Whether the name is a server's tool when the run resumes.</param>
    /// <param name="expected">Whether the approval stands.</param>
    [Theory]
    [InlineData(AIToolAccessSubjectType.ClientTool, true, false)]
    [InlineData(AIToolAccessSubjectType.ClientTool, false, true)]
    [InlineData(AIToolAccessSubjectType.CodeTool, true, true)]
    [InlineData(AIToolAccessSubjectType.CodeTool, false, false)]
    public void AnApproval_CountsOnlyForTheSideThatWasAskedAbout(AIToolAccessSubjectType asked, bool isServerTool, bool expected)
    {
        var activity = new ChatTurnToolActivity
        {
            ToolCalls =
            [
                new ChatTurnToolCall
                {
                    CallId = "c1",
                    Name = "delete_items",
                    Arguments = "{}",
                    Status = ChatTurnToolCallStatus.AwaitingApproval,
                    ApprovalRequestId = "approval-1",
                    ToolType = asked,
                },
            ],
        };
        var input = AGUIJson.DeserializeInput(JsonSerializer.SerializeToElement(new
        {
            threadId = "t",
            runId = "r",
            messages = Array.Empty<object>(),
            tools = Array.Empty<object>(),
            context = Array.Empty<object>(),
            forwardedProps = new { },
            resume = new[] { new { interruptId = "approval-1", status = "resolved", payload = new { approved = true } } },
        }));
        var history = new List<ChatMessage>();

        ChatTurnResume.Apply(activity, AGUIRunRequest.From(input), history, new HashSet<string>(), invocation: null);

        AITool tool = isServerTool
            ? AIFunctionFactory.Create(() => "Deleted.", "delete_items")
            : Declaration("delete_items");

        ToolApprovalRequests.RejectApprovalsThatNowNeedAPerson(history, [tool]);

        var response = Assert.Single(history.SelectMany(message => message.Contents).OfType<ToolApprovalResponseContent>());

        Assert.Equal(expected, response.Approved);
    }

    private static AIToolInstance HiddenInstance => new() { ItemId = "instance-1", Name = "hidden", Source = "test" };

    private static AIToolDefinitionOptions CreateDefinitions()
    {
        var definition = new AIToolDefinitionEntry(typeof(object))
        {
            Name = "hidden_tool",
            Kind = AIToolKind.Write,
            AccessRule = AIToolAccessRule.ForPermission(TestAccessSubjects.Everyone()),
        };

        definition.AddAlias("hidden_alias");
        definition.AddDependency("dependency");

        var definitions = new AIToolDefinitionOptions();

        definitions.SetTool("hidden_tool", definition);

        return definitions;
    }

    /// <summary>
    /// Creates a registry whose application tools all need a permission, so the gate decides whether they are hidden.
    /// </summary>
    private static DefaultToolRegistry CreateRegistry(IAIToolAccessGate gate, params ToolRegistryEntry[] otherEntries)
    {
        var instances = new Mock<INamedCatalog<AIToolInstance>>();

        instances
            .Setup(catalog => catalog.GetAllAsync(It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<IReadOnlyCollection<AIToolInstance>>([HiddenInstance]));

        var permission = AIToolAccessRule.ForPermission(TestAccessSubjects.Everyone());
        var agent = new AIProfile { Type = AIProfileType.Agent, Name = "hidden_agent", Description = "A hidden agent." };
        var remote = Entry("hidden_remote", permission);

        remote.AccessSubject = AIToolAccessSubject.Create(AIToolAccessSubjectType.McpTool, "hidden_remote", "connection-1", permission, AIToolKind.External);

        return new DefaultToolRegistry(
            [new StaticProvider([Entry("hidden_entry", permission), remote, .. otherEntries]), new ClientToolRegistryProvider()],
            Options.Create(CreateDefinitions()),
            new LuceneTextTokenizer(),
            gate,
            NullLogger<DefaultToolRegistry>.Instance,
            TestAccessSubjects.Caller(null),
            instanceCatalog: instances.Object,
            profileManager: CreateProfileManager(agent));
    }

    private static IAIProfileManager CreateProfileManager(AIProfile agent)
    {
        var manager = new Mock<IAIProfileManager>();

        manager
            .Setup(service => service.GetAsync(AIProfileType.Agent, It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<IEnumerable<AIProfile>>([agent]));

        return manager.Object;
    }

    private static ToolRegistryEntry Entry(string name, AIToolAccessRule rule)
    {
        return new ToolRegistryEntry
        {
            Id = name,
            Name = name,
            Source = ToolRegistryEntrySource.Local,
            AccessSubject = AIToolAccessSubject.Create(AIToolAccessSubjectType.ToolInstance, name, "test", rule),
        };
    }

    private static AICompletionContext CreateContext(string[] clientToolNames)
    {
        var context = new AICompletionContext();

        context.AdditionalProperties[AICompletionContextKeys.ClientTools] = clientToolNames.Select(Declaration).ToList();

        return context;
    }

    private static AITool Declaration(string name)
    {
        return AIFunctionFactory.CreateDeclaration(name, "A tool of the client.", JsonElement.Parse("""{"type":"object"}"""));
    }

    private sealed class StaticProvider : IToolRegistryProvider
    {
        private readonly IReadOnlyList<ToolRegistryEntry> _entries;

        public StaticProvider(IReadOnlyList<ToolRegistryEntry> entries)
        {
            _entries = entries;
        }

        public Task<IReadOnlyList<ToolRegistryEntry>> GetToolsAsync(AICompletionContext context, CancellationToken cancellationToken = default)
            => Task.FromResult(_entries);
    }
}
#pragma warning restore MEAI001
