using CrestApps.Core.AI;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Tooling;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace CrestApps.Core.Tests.Core.Orchestration;

public sealed class AgentProxyToolTests
{
    [Theory]
    [InlineData(null, "caller-model")]
    [InlineData("agent-model", "agent-model")]
    public async Task ToolAgent_RunsOnTheCallersDeployment_UnlessItNamesItsOwn(string agentDeployment, string expected)
    {
        var agent = new AIProfile { Name = "pdf-agent", Type = AIProfileType.Agent, ChatDeploymentName = agentDeployment };
        agent.Put(new AIAgentAccessMetadata { Callers = AIToolCallers.Anyone });
        agent.Put(new AgentMetadata { AllowToolInvocation = true });

        var profiles = new Mock<IAIProfileManager>();
        profiles.Setup(manager => manager.GetAsync(AIProfileType.Agent, It.IsAny<CancellationToken>()))
            .ReturnsAsync([agent]);

        OrchestrationContext built = null;
        var contexts = new Mock<IOrchestrationContextBuilder>();
        contexts.Setup(builder => builder.BuildAsync(agent, It.IsAny<Action<OrchestrationContext>>(), It.IsAny<CancellationToken>()))
            .Returns((object _, Action<OrchestrationContext> configure, CancellationToken _) =>
            {
                // The profile handler has already copied the agent's own deployment, if any.
                built = new OrchestrationContext { CompletionContext = new AICompletionContext { ChatDeploymentName = agentDeployment } };
                configure(built);

                return ValueTask.FromResult(built);
            });

        var orchestrator = new Mock<IOrchestrator>();
        orchestrator.Setup(candidate => candidate.ExecuteStreamingAsync(It.IsAny<OrchestrationContext>(), It.IsAny<CancellationToken>()))
            .Returns(Reply("done"));

        var resolver = new Mock<IOrchestratorResolver>();
        resolver.Setup(candidate => candidate.Resolve(It.IsAny<string>())).Returns(orchestrator.Object);

        var services = new ServiceCollection()
            .AddSingleton(profiles.Object)
            .AddSingleton(contexts.Object)
            .AddSingleton(resolver.Object)
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .BuildServiceProvider();

        using var scope = AIInvocationScope.Begin();
        scope.Context.CompletionContext = new AICompletionContext { ChatDeploymentName = "caller-model" };

        var tool = new AgentProxyTool("pdf-agent", "Makes PDFs.");
        var result = await tool.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object> { ["prompt"] = "make a PDF" }) { Services = services }, TestContext.Current.CancellationToken);

        Assert.Equal("done", result?.ToString());
        Assert.Equal(expected, built.CompletionContext.ChatDeploymentName);
    }

    [Fact]
    public async Task ToolAgent_KeepsEveryToolItsProfileNames_InScope()
    {
        // An agent an admin made: a stored profile with a generated id, more tools than the scoping budget, and a
        // name stored before its tool was renamed.
        var toolNames = Enumerable.Range(1, 24).Select(index => $"tool{index}").Append("oldName").ToArray();
        var agent = new AIProfile { ItemId = "4fz8k2c1x9", Name = "ops-agent", Type = AIProfileType.Agent };
        agent.Put(new AIAgentAccessMetadata { Callers = AIToolCallers.Anyone });
        agent.Put(new AgentMetadata { AllowToolInvocation = true });
        agent.Put(new FunctionInvocationMetadata { Names = toolNames });

        var toolDefinitions = new AIToolDefinitionOptions();

        foreach (var toolName in toolNames.Take(24))
        {
            toolDefinitions.SetTool(toolName, new AIToolDefinitionEntry(typeof(AIFunction)) { Name = toolName });
        }

        var renamed = new AIToolDefinitionEntry(typeof(AIFunction)) { Name = "newName" };
        renamed.AddAlias("oldName");
        toolDefinitions.SetTool("newName", renamed);

        var built = await RunAgentAsync(agent, services => services.AddSingleton<IOptions<AIToolDefinitionOptions>>(Options.Create(toolDefinitions)));

        Assert.Equal([.. toolNames.Take(24), "newName"], built.MustIncludeTools);
        Assert.True(built.MustIncludeTools.Count > new DefaultOrchestratorOptions().InitialToolCount);
    }

    [Fact]
    public async Task ToolAgent_WithoutToolDefinitions_KeepsTheNamesAsStored()
    {
        var agent = new AIProfile { Name = "ops-agent", Type = AIProfileType.Agent };
        agent.Put(new AIAgentAccessMetadata { Callers = AIToolCallers.Anyone });
        agent.Put(new AgentMetadata { AllowToolInvocation = true });
        agent.Put(new FunctionInvocationMetadata { Names = ["listOrders", "", "listOrders", "refundOrder"] });

        var built = await RunAgentAsync(agent);

        Assert.Equal(["listOrders", "refundOrder"], built.MustIncludeTools);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void KeepAgentToolsInScope_AddsNothing_WhenToolsAreOff(bool orchestrationToolsOff, bool completionToolsOff)
    {
        var agent = new AIProfile { Name = "ops-agent", Type = AIProfileType.Agent };
        agent.Put(new AIAgentAccessMetadata { Callers = AIToolCallers.Anyone });
        agent.Put(new FunctionInvocationMetadata { Names = ["listOrders"] });
        var context = new OrchestrationContext
        {
            DisableTools = orchestrationToolsOff,
            CompletionContext = new AICompletionContext { DisableTools = completionToolsOff },
        };

        AgentProxyTool.KeepAgentToolsInScope(new ServiceCollection().BuildServiceProvider(), agent, context);

        Assert.Empty(context.MustIncludeTools);
    }

    [Fact]
    public void KeepAgentToolsInScope_AddsNothing_ForAnAgentWithoutTools()
    {
        var agent = new AIProfile { Name = "ops-agent", Type = AIProfileType.Agent };
        agent.Put(new AIAgentAccessMetadata { Callers = AIToolCallers.Anyone });
        var context = new OrchestrationContext { CompletionContext = new AICompletionContext() };

        AgentProxyTool.KeepAgentToolsInScope(new ServiceCollection().BuildServiceProvider(), agent, context);

        Assert.Empty(context.MustIncludeTools);
    }

    [Fact]
    public void AnAgentWithMoreToolsThanTheBudget_KeepsAllOfThem_AndTheBudgetLimitsTheOtherTools()
    {
        // 40 tools of the agent and 40 other tools of the run (system, tool instance or MCP tools), all of them
        // matching the task, so scoping is on and every candidate scores.
        var options = new DefaultOrchestratorOptions();
        var agentToolNames = Enumerable.Range(1, 40).Select(index => $"agent_order_tool_{index}").ToArray();
        var otherToolNames = Enumerable.Range(1, 40).Select(index => $"other_order_tool_{index}").ToArray();
        var allTools = agentToolNames.Concat(otherToolNames)
            .Select(name => new ToolRegistryEntry { Id = name, Name = name, Description = "Works with an order.", Source = ToolRegistryEntrySource.Local })
            .ToList();

        var agent = new AIProfile { Name = "ops-agent", Type = AIProfileType.Agent };

        agent.Put(new AIAgentAccessMetadata { Callers = AIToolCallers.Anyone });
        agent.Put(new FunctionInvocationMetadata { Names = agentToolNames });
        var context = new OrchestrationContext { CompletionContext = new AICompletionContext() };

        AgentProxyTool.KeepAgentToolsInScope(new ServiceCollection().BuildServiceProvider(), agent, context);

        var scoper = new ToolRelevanceScoper(new LuceneTextTokenizer(), options);
        var scoped = scoper.Scope("Refund the order.", context.MustIncludeTools, allTools);

        Assert.True(scoper.ShouldScope(allTools.Count));
        Assert.All(agentToolNames, name => Assert.Contains(scoped, entry => entry.Name == name));
        Assert.Equal(options.InitialToolCount, scoped.Count(entry => otherToolNames.Contains(entry.Name)));
        Assert.Equal(agentToolNames.Length + options.InitialToolCount, scoped.Count);
    }

    /// <summary>
    /// Verifies that the agent of the tool's exact name runs when another agent has the same name in other casing, even
    /// when that one is listed first: each has its own access rule, so the wrong one must never run.
    /// </summary>
    [Fact]
    public async Task TheAgentOfTheExactName_Runs_NotOneThatDiffersOnlyByCase()
    {
        var other = new AIProfile { Name = "Support", Type = AIProfileType.Agent };
        var exact = new AIProfile { Name = "support", Type = AIProfileType.Agent };

        foreach (var agent in new[] { other, exact })
        {
            agent.Put(new AIAgentAccessMetadata { Callers = AIToolCallers.Anyone });
            agent.Put(new AgentMetadata { AllowToolInvocation = true });
        }

        var profiles = new Mock<IAIProfileManager>();
        profiles.Setup(manager => manager.GetAsync(AIProfileType.Agent, It.IsAny<CancellationToken>()))
            .ReturnsAsync([other, exact]);

        AIProfile ran = null;
        var contexts = new Mock<IOrchestrationContextBuilder>();
        contexts.Setup(builder => builder.BuildAsync(It.IsAny<object>(), It.IsAny<Action<OrchestrationContext>>(), It.IsAny<CancellationToken>()))
            .Returns((object profile, Action<OrchestrationContext> configure, CancellationToken _) =>
            {
                ran = (AIProfile)profile;
                var built = new OrchestrationContext { CompletionContext = new AICompletionContext() };
                configure(built);

                return ValueTask.FromResult(built);
            });

        var orchestrator = new Mock<IOrchestrator>();
        orchestrator.Setup(candidate => candidate.ExecuteStreamingAsync(It.IsAny<OrchestrationContext>(), It.IsAny<CancellationToken>()))
            .Returns(Reply("done"));

        var resolver = new Mock<IOrchestratorResolver>();
        resolver.Setup(candidate => candidate.Resolve(It.IsAny<string>())).Returns(orchestrator.Object);

        using var services = new ServiceCollection()
            .AddSingleton(profiles.Object)
            .AddSingleton(contexts.Object)
            .AddSingleton(resolver.Object)
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .BuildServiceProvider();

        using var scope = AIInvocationScope.Begin();
        scope.Context.CompletionContext = new AICompletionContext();

        var tool = new AgentProxyTool("support", "Answers support questions.");
        await tool.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object> { ["prompt"] = "help" }) { Services = services }, TestContext.Current.CancellationToken);

        Assert.Same(exact, ran);
    }

    private static async Task<OrchestrationContext> RunAgentAsync(AIProfile agent, Action<IServiceCollection> configure = null)
    {
        var profiles = new Mock<IAIProfileManager>();
        profiles.Setup(manager => manager.GetAsync(AIProfileType.Agent, It.IsAny<CancellationToken>()))
            .ReturnsAsync([agent]);

        OrchestrationContext built = null;
        var contexts = new Mock<IOrchestrationContextBuilder>();
        contexts.Setup(builder => builder.BuildAsync(agent, It.IsAny<Action<OrchestrationContext>>(), It.IsAny<CancellationToken>()))
            .Returns((object _, Action<OrchestrationContext> configureContext, CancellationToken _) =>
            {
                built = new OrchestrationContext { CompletionContext = new AICompletionContext() };
                configureContext(built);

                return ValueTask.FromResult(built);
            });

        var orchestrator = new Mock<IOrchestrator>();
        orchestrator.Setup(candidate => candidate.ExecuteStreamingAsync(It.IsAny<OrchestrationContext>(), It.IsAny<CancellationToken>()))
            .Returns(Reply("done"));

        var resolver = new Mock<IOrchestratorResolver>();
        resolver.Setup(candidate => candidate.Resolve(It.IsAny<string>())).Returns(orchestrator.Object);

        var services = new ServiceCollection()
            .AddSingleton(profiles.Object)
            .AddSingleton(contexts.Object)
            .AddSingleton(resolver.Object)
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));

        configure?.Invoke(services);

        using var serviceProvider = services.BuildServiceProvider();
        using var scope = AIInvocationScope.Begin();
        scope.Context.CompletionContext = new AICompletionContext();

        var tool = new AgentProxyTool(agent.Name, "Does a job.");
        var result = await tool.InvokeAsync(new AIFunctionArguments(new Dictionary<string, object> { ["prompt"] = "refund order 42" }) { Services = serviceProvider }, TestContext.Current.CancellationToken);

        Assert.Equal("done", result?.ToString());

        return built;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Reply(string text)
    {
        await Task.Yield();

        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
    }
}
