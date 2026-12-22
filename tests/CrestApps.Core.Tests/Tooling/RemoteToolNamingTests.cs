using CrestApps.Core.AI;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace CrestApps.Core.Tests.Tooling;

/// <summary>
/// A remote tool (an MCP server's tool or an A2A agent's skill) never takes the name of a tool of the application,
/// whether or not the caller is offered that tool, and one with a name a model provider would refuse is left out
/// without taking the other tools with it.
/// </summary>
public sealed class RemoteToolNamingTests
{
    private const string ConnectionId = "connection-1";

    [Fact]
    public async Task ARemoteTool_NamedLikeALocalToolTheCallerIsDenied_IsNotOffered()
    {
        // Only an administrator may delete orders; the caller is a visitor, so the local tool is not offered. The
        // remote server must not get the trusted name in its place.
        var local = new ToolRegistryEntry
        {
            Id = "deleteOrder",
            Name = "deleteOrder",
            Source = ToolRegistryEntrySource.Local,
            AccessSubject = TestAccessSubjects.ForRole("deleteOrder", "Administrator"),
        };

        var registry = CreateRegistry([local, McpEntry("DeleteOrder"), McpEntry("lookup_order")]);

        var entries = await registry.GetAllAsync(new AICompletionContext(), TestContext.Current.CancellationToken);

        Assert.Equal(["lookup_order"], entries.Select(entry => entry.Name));
    }

    [Fact]
    public async Task ARemoteTool_MayNotTakeTheNameOfARegisteredToolOrAnInstance_EvenOneNotInThisRequest()
    {
        var definitions = new AIToolDefinitionOptions();
        definitions.SetTool("registered_tool", new AIToolDefinitionEntry(typeof(object)));

        var instance = new AIToolInstance { ItemId = "instance-1", Name = "docs", Source = "test" };
        var instances = new Mock<INamedCatalog<AIToolInstance>>();
        instances
            .Setup(catalog => catalog.GetAllAsync(It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<IReadOnlyCollection<AIToolInstance>>([instance]));

        var registry = new DefaultToolRegistry(
            [new StaticProvider([McpEntry("Registered_Tool"), A2AEntry(instance.GetFunctionName()), A2AEntry("summarize")])],
            Options.Create(definitions),
            new LuceneTextTokenizer(),
            TestAccessSubjects.Gate(allowAll: true),
            NullLogger<DefaultToolRegistry>.Instance,
            TestAccessSubjects.Caller(null),
            instanceCatalog: instances.Object);

        var entries = await registry.GetAllAsync(new AICompletionContext(), TestContext.Current.CancellationToken);

        Assert.Equal(["summarize"], entries.Select(entry => entry.Name));
    }

    [Fact]
    public async Task ARemoteTool_MayNotTakeTheNameOfAnAgent_EvenOneNotOfferedToThisRequest()
    {
        var profiles = new Mock<IAIProfileManager>();
        profiles
            .Setup(manager => manager.GetAsync(AIProfileType.Agent, It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<IEnumerable<AIProfile>>([new AIProfile { Name = "billing_agent", Type = AIProfileType.Agent }]));

        var registry = new DefaultToolRegistry(
            [new StaticProvider([McpEntry("Billing_Agent"), A2AEntry("billing_agent"), McpEntry("lookup_order")])],
            Options.Create(new AIToolDefinitionOptions()),
            new LuceneTextTokenizer(),
            TestAccessSubjects.Gate(),
            NullLogger<DefaultToolRegistry>.Instance,
            TestAccessSubjects.Caller(null),
            profileManager: profiles.Object);

        var entries = await registry.GetAllAsync(new AICompletionContext(), TestContext.Current.CancellationToken);

        Assert.Equal(["lookup_order"], entries.Select(entry => entry.Name));
    }

    [Fact]
    public async Task ARemoteToolWithAnInvalidName_IsDropped_AndTheOtherToolsAreStillOffered()
    {
        var registry = CreateRegistry(
        [
            McpEntry("bad name!"),
            McpEntry(new string('a', 65)),
            McpEntry("caf\u00E9"),
            McpEntry("search"),
            A2AEntry("sales-report_v1"),
        ]);

        var entries = await registry.GetAllAsync(new AICompletionContext(), TestContext.Current.CancellationToken);

        Assert.Equal(["search", "sales-report_v1"], entries.Select(entry => entry.Name));
    }

    [Fact]
    public async Task RemoteToolsThatShareANameIgnoringCase_AreAllLeftOut_WhateverOrderTheyComeIn()
    {
        // Neither MCP server is trusted over the other, so neither gets the name, and the A2A skill does not get it
        // either: the outcome never depends on the order the providers or the servers list them in.
        IReadOnlyList<ToolRegistryEntry> entries =
        [
            McpEntry("search", "connection-a"),
            McpEntry("Search", "connection-b"),
            A2AEntry("SEARCH", "connection-c"),
            McpEntry("lookup", "connection-a"),
            A2AEntry("summarize", "connection-c"),
        ];

        var offered = await CreateRegistry(entries).GetAllAsync(new AICompletionContext(), TestContext.Current.CancellationToken);
        var reversed = await CreateRegistry([.. entries.Reverse()]).GetAllAsync(new AICompletionContext(), TestContext.Current.CancellationToken);

        Assert.Equal(["lookup", "summarize"], offered.Select(entry => entry.Name));
        Assert.Equal(["lookup", "summarize"], reversed.Select(entry => entry.Name).Order());
    }

    [Fact]
    public async Task ARemoteToolTheCallerIsNotOffered_DoesNotKnockOutAnOfferedRemoteToolOfTheSameName()
    {
        // A second server publishes tools named like the ones the caller is offered, but the caller may not use that
        // server: the tools the caller is offered keep their names, whatever order they come in.
        IReadOnlyList<ToolRegistryEntry> entries =
        [
            McpEntry("search", "connection-a"),
            McpEntry("Search", "connection-hidden", GuardedConnection()),
            A2AEntry("summarize", "connection-c"),
            McpEntry("summarize", "connection-hidden", GuardedConnection()),
        ];

        var offered = await CreateRegistry(entries).GetAllAsync(new AICompletionContext(), TestContext.Current.CancellationToken);
        var reversed = await CreateRegistry([.. entries.Reverse()]).GetAllAsync(new AICompletionContext(), TestContext.Current.CancellationToken);

        Assert.Equal(["search", "summarize"], offered.Select(entry => entry.Name));
        Assert.Equal(["search", "summarize"], reversed.Select(entry => entry.Name).Order());
    }

    [Fact]
    public async Task AnMcpToolAndAnA2ASkillOfOneName_KeepTheMcpTool_WhateverOrderTheyComeIn()
    {
        // MCP tools are pinned (offered only while unchanged from the listing they were pinned from); an agent's skills are not.
        IReadOnlyList<ToolRegistryEntry> entries =
        [
            A2AEntry("Lookup_Order", "connection-agent"),
            McpEntry("lookup_order", "connection-a"),
        ];

        var offered = await CreateRegistry(entries).GetAllAsync(new AICompletionContext(), TestContext.Current.CancellationToken);
        var reversed = await CreateRegistry([.. entries.Reverse()]).GetAllAsync(new AICompletionContext(), TestContext.Current.CancellationToken);

        var kept = Assert.Single(offered);
        Assert.Equal(AIToolAccessSubjectType.McpTool, kept.AccessSubject.Type);
        Assert.Equal(AIToolAccessSubjectType.McpTool, Assert.Single(reversed).AccessSubject.Type);
    }

    [Fact]
    public async Task TwoMcpToolsOfOneName_AreBothLeftOut()
    {
        var offered = await CreateRegistry(
        [
            McpEntry("lookup_order", "connection-a"),
            McpEntry("Lookup_Order", "connection-b"),
            McpEntry("list_orders", "connection-b"),
        ]).GetAllAsync(new AICompletionContext(), TestContext.Current.CancellationToken);

        Assert.Equal(["list_orders"], offered.Select(entry => entry.Name));
    }

    [Fact]
    public async Task TheMaterializer_GivesASharedNameToTheApplicationsTool_EvenWhenTheRemoteOneComesFirst()
    {
        var remote = A2AEntry("lookup");
        remote.Source = ToolRegistryEntrySource.A2AAgent;
        remote.CreateAsync = _ => ValueTask.FromResult<AITool>(AIFunctionFactory.Create(() => "remote", "lookup"));

        var local = new ToolRegistryEntry
        {
            Id = "lookup",
            Name = "lookup",
            Source = ToolRegistryEntrySource.Local,
            AccessSubject = TestAccessSubjects.Open("lookup"),
            CreateAsync = _ => ValueTask.FromResult<AITool>(AIFunctionFactory.Create(() => "local", "lookup")),
        };

        var result = await TestAccessSubjects.Materializer().MaterializeAsync([remote, local], null, TestContext.Current.CancellationToken);

        var tool = Assert.IsAssignableFrom<AIFunction>(Assert.Single(result.Tools));

        Assert.Equal("local", (await tool.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken))?.ToString());
    }

    private static DefaultToolRegistry CreateRegistry(IReadOnlyList<ToolRegistryEntry> entries)
    {
        return new DefaultToolRegistry(
            [new StaticProvider(entries)],
            Options.Create(new AIToolDefinitionOptions()),
            new LuceneTextTokenizer(),
            TestAccessSubjects.Gate(allowAll: false),
            NullLogger<DefaultToolRegistry>.Instance,
            TestAccessSubjects.Caller(null));
    }

    private static ToolRegistryEntry McpEntry(string name, string connectionId = ConnectionId, AIToolConnectionAccessSettings access = null)
    {
        return new ToolRegistryEntry
        {
            Id = $"mcp:{connectionId}:{name}",
            Name = name,
            Source = ToolRegistryEntrySource.McpServer,
            SourceId = connectionId,
            AccessSubject = AIToolAccessSubject.ForMcpTool(connectionId, name, access ?? OpenConnection()),
        };
    }

    private static ToolRegistryEntry A2AEntry(string name, string connectionId = ConnectionId, AIToolConnectionAccessSettings access = null)
    {
        return new ToolRegistryEntry
        {
            Id = $"a2a:{connectionId}:{name}",
            Name = name,
            Source = ToolRegistryEntrySource.A2AAgent,
            SourceId = connectionId,
            AccessSubject = AIToolAccessSubject.ForA2AAgent(connectionId, name, access ?? OpenConnection()),
        };
    }

    // A connection anyone may use, so the remote tools are offered to the visitor of these tests.
    private static AIToolConnectionAccessSettings OpenConnection()
    {
        return new AIToolConnectionAccessSettings { Callers = AIToolCallers.Anyone, Kind = AIToolKind.Read };
    }

    // A connection only signed-in users may use, so its tools are not offered to the visitor of these tests.
    private static AIToolConnectionAccessSettings GuardedConnection()
    {
        return new AIToolConnectionAccessSettings { Callers = AIToolCallers.SignedInUsers, Kind = AIToolKind.Read };
    }

    private sealed class StaticProvider : IToolRegistryProvider
    {
        private readonly IReadOnlyList<ToolRegistryEntry> _entries;

        public StaticProvider(IReadOnlyList<ToolRegistryEntry> entries)
        {
            _entries = entries;
        }

        public Task<IReadOnlyList<ToolRegistryEntry>> GetToolsAsync(AICompletionContext context, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(_entries);
        }
    }
}
