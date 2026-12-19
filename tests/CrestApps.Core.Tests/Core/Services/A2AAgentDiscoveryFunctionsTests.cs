using System.Text.Json;
using A2A;
using CrestApps.Core.AI.A2A.Functions;
using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.A2A.Services;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Speech;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CrestApps.Core.Tests.Core.Services;

public sealed class A2AAgentDiscoveryFunctionsTests
{
    private const string RemoteConnection = "remote-connection";

    [Fact]
    public async Task ListAvailableAgents_ListsTheAgentsTheRequestOffers()
    {
        var arguments = CreateArguments(offered: new AICompletionContext { AgentNames = ["research-agent", "email-agent"] });

        var result = await new ListAvailableAgentsFunction().InvokeAsync(arguments, TestContext.Current.CancellationToken);

        Assert.Equal(["research-agent", "email-agent"], ReadIds(result));
    }

    [Fact]
    public async Task ListAvailableAgents_LeavesOutAgentsAndConnectionsTheRequestDidNotSelect()
    {
        // The ambient context of a caller that selected everything does not widen what the tool was offered for.
        using var scope = AIInvocationScope.Begin();
        scope.Context.CompletionContext = new AICompletionContext
        {
            AgentNames = ["research-agent", "email-agent"],
            A2AConnectionIds = [RemoteConnection],
        };

        var arguments = CreateArguments(CreateRemoteCard(), new AICompletionContext { AgentNames = ["email-agent"] });

        var result = await new ListAvailableAgentsFunction().InvokeAsync(arguments, TestContext.Current.CancellationToken);

        Assert.Equal(["email-agent"], ReadIds(result));
    }

    [Fact]
    public async Task DiscoveryTools_WithoutAnOfferedRequest_TellOfNothing()
    {
        var arguments = CreateArguments(CreateRemoteCard());
        arguments["taskDescription"] = "research summaries";

        var listed = await new ListAvailableAgentsFunction().InvokeAsync(arguments, TestContext.Current.CancellationToken);
        var found = await new FindAgentForTaskFunction().InvokeAsync(arguments, TestContext.Current.CancellationToken);

        Assert.Equal("No agents are currently available.", listed);
        Assert.Equal("No agents were found matching the given task description.", found);
    }

    [Fact]
    public async Task ListAvailableAgents_AgentRunDirectly_LeavesItselfOut()
    {
        var arguments = CreateArguments(offered: new AICompletionContext
        {
            RunningAgentName = "Research-Agent",
            AgentNames = ["research-agent", "email-agent"],
        });

        var result = await new ListAvailableAgentsFunction().InvokeAsync(arguments, TestContext.Current.CancellationToken);

        Assert.Equal(["email-agent"], ReadIds(result));
    }

    [Fact]
    public async Task FindAgentForTask_AgentRunDirectly_NeverSuggestsItself()
    {
        var arguments = CreateArguments(offered: new AICompletionContext
        {
            RunningAgentName = "research-agent",
            AgentNames = ["research-agent", "email-agent"],
        });
        arguments["taskDescription"] = "research summaries";

        var result = await new FindAgentForTaskFunction().InvokeAsync(arguments, TestContext.Current.CancellationToken);

        Assert.Equal(["email-agent"], ReadIds(result));
    }

    [Fact]
    public async Task ListAvailableAgents_InsideSubAgent_ListsOnlyRemoteAgents()
    {
        using var scope = AIInvocationScope.Begin();
        scope.Context.AgentInvocationDepth = 1;

        var arguments = CreateArguments(CreateRemoteCard(), new AICompletionContext
        {
            AgentNames = ["research-agent"],
            A2AConnectionIds = [RemoteConnection],
        });

        var result = await new ListAvailableAgentsFunction().InvokeAsync(arguments, TestContext.Current.CancellationToken);

        Assert.Equal(["remote-agent"], ReadIds(result));
    }

    [Fact]
    public async Task FindAgentForTask_InsideSubAgent_SuggestsOnlyRemoteAgents()
    {
        using var scope = AIInvocationScope.Begin();
        scope.Context.AgentInvocationDepth = 1;

        var arguments = CreateArguments(CreateRemoteCard(), new AICompletionContext
        {
            AgentNames = ["research-agent"],
            A2AConnectionIds = [RemoteConnection],
        });
        arguments["taskDescription"] = "research summaries";

        var result = await new FindAgentForTaskFunction().InvokeAsync(arguments, TestContext.Current.CancellationToken);

        Assert.Equal(["remote-agent"], ReadIds(result));
    }

    [Fact]
    public async Task FindToolsForTask_SearchesTheToolsOfTheOfferedRequest()
    {
        var offered = new AICompletionContext { A2AConnectionIds = [RemoteConnection] };
        AICompletionContext searched = null;
        var registry = new Mock<IToolRegistry>();
        registry
            .Setup(r => r.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>()))
            .Callback((string _, int _, AICompletionContext context, CancellationToken _) => searched = context)
            .ReturnsAsync([]);

        var arguments = new AIFunctionArguments
        {
            Services = new ServiceCollection()
                .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
                .AddSingleton(registry.Object)
                .BuildServiceProvider(),
            ["taskDescription"] = "translate",
        };
        arguments.SetOfferedCompletionContext(offered);

        await new FindToolsForTaskFunction().InvokeAsync(arguments, TestContext.Current.CancellationToken);

        Assert.Same(offered, searched);
    }

    private static AIFunctionArguments CreateArguments(AgentCard remoteCard = null, AICompletionContext offered = null)
    {
        var profileManager = new Mock<IAIProfileManager>();
        profileManager
            .Setup(manager => manager.GetAsync(AIProfileType.Agent, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                CreateAgent("research-agent", "Researches a topic and returns research summaries."),
                CreateAgent("email-agent", "Sends research summaries by email."),
            ]);

        var remoteConnection = new A2AConnection
        {
            ItemId = RemoteConnection,
            DisplayText = "Remote host",
            Endpoint = "https://example.com",
        };

        var connectionStore = new Mock<ICatalog<A2AConnection>>();
        connectionStore
            .Setup(store => store.GetAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IEnumerable<string> ids, CancellationToken _) =>
                remoteCard is not null && ids.Contains(RemoteConnection) ? [remoteConnection] : []);

        var agentCardCache = new Mock<IA2AAgentCardCacheService>();
        agentCardCache
            .Setup(cache => cache.GetAgentCardAsync(remoteConnection.ItemId, It.IsAny<A2AConnection>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(remoteCard);

        var tokenizer = new Mock<ITextTokenizer>();
        tokenizer
            .Setup(t => t.Tokenize(It.IsAny<string>()))
            .Returns((string text) => text.ToLowerInvariant().Split([' ', '.'], StringSplitOptions.RemoveEmptyEntries).ToHashSet());

        var services = new ServiceCollection()
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .AddSingleton(profileManager.Object)
            .AddSingleton(connectionStore.Object)
            .AddSingleton(agentCardCache.Object)
            .AddSingleton(tokenizer.Object)
            .BuildServiceProvider();

        var arguments = new AIFunctionArguments { Services = services };

        if (offered is not null)
        {
            arguments.SetOfferedCompletionContext(offered);
        }

        return arguments;
    }

    private static AIProfile CreateAgent(string name, string description)
    {
        return new AIProfile
        {
            ItemId = $"{name}-id",
            Name = name,
            DisplayText = name,
            Description = description,
            Type = AIProfileType.Agent,
        };
    }

    private static AgentCard CreateRemoteCard()
    {
        return new AgentCard
        {
            Name = "Remote host",
            Description = "A remote A2A host.",
            SupportedInterfaces =
            [
                new AgentInterface
                {
                    Url = "https://example.com",
                },
            ],
            Skills =
            [
                new AgentSkill
                {
                    Id = "remote-agent",
                    Name = "Remote agent",
                    Description = "Translates research summaries.",
                },
            ],
        };
    }

    private static string[] ReadIds(object result)
    {
        using var document = JsonDocument.Parse(Assert.IsType<string>(result));

        return [.. document.RootElement.EnumerateArray().Select(agent => agent.GetProperty("id").GetString())];
    }
}
