using CrestApps.Core.AI;
using CrestApps.Core.AI.Agents;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Services;
using CrestApps.Core.AI.Tooling;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.Tests.Core.Agents;

/// <summary>
/// An agent added with <c>AddAIAgent</c> is listed as an On demand agent profile that can be picked, with only the tools
/// that are registered, at most <see cref="AIAgentOptions.MaxToolCount"/> of them, and a system message made of its
/// instructions and the shared rules a host can reword.
/// </summary>
public sealed class CodeDefinedAIAgentProviderTests
{
    [Fact]
    public async Task AnAgent_IsListedOnDemand_AndCanBePicked()
    {
        var provider = CreateProvider(
            services => services.AddAIAgent("stock-agent", agent =>
            {
                agent.DisplayText = "Stock Agent";
                agent.Description = "Works with stock.";
                agent.Instructions = "Count before you move stock.";
                agent.AddTools("listStockItems", "adjustStock");
            }),
            "listStockItems",
            "adjustStock");

        var agents = await provider.GetProfilesAsync(AIProfileType.Agent, TestContext.Current.CancellationToken);

        var agent = Assert.Single(agents);
        Assert.Equal("stock-agent", agent.Name);
        Assert.Equal("Stock Agent", agent.DisplayText);
        Assert.Equal("Works with stock.", agent.Description);
        Assert.Equal(AIProfileType.Agent, agent.Type);
        Assert.Equal(CodeDefinedAIAgentProvider.ItemIdPrefix + "stock-agent", agent.ItemId);
        Assert.Equal(CodeDefinedAIAgentProvider.Source, agent.Source);
        Assert.True(agent.TryGet<AgentMetadata>(out var metadata));
        Assert.Equal(AgentAvailability.OnDemand, metadata.Availability);
        Assert.True(metadata.AllowToolInvocation);
        Assert.False(metadata.IsSystem);
        Assert.True(agent.IsUserSelectableAgent());
        Assert.Null(agent.ChatDeploymentName);
        Assert.Equal(["listStockItems", "adjustStock"], agent.GetOrCreate<FunctionInvocationMetadata>().Names);
    }

    [Fact]
    public async Task AnAgent_CarriesOnlyTheToolsThatAreRegistered_UnderTheirRegisteredNames()
    {
        var toolDefinitions = CreateTools("listStockItems", "adjustStock");
        toolDefinitions.SetTool("transferStock", CreateTool("transferStock", alias: "moveStock"));

        var provider = CreateProvider(
            services => services.AddAIAgent("stock-agent", agent =>
            {
                agent.Description = "Works with stock.";
                agent.AddTools("listStockItems", "listPurchaseOrders", "moveStock", "adjustStock");
            }),
            toolDefinitions);

        var agent = Assert.Single(await provider.GetProfilesAsync(AIProfileType.Agent, TestContext.Current.CancellationToken));

        Assert.Equal(["listStockItems", "transferStock", "adjustStock"], agent.GetOrCreate<FunctionInvocationMetadata>().Names);
    }

    [Fact]
    public async Task AnAgentWithNoneOfItsToolsRegistered_IsNotListed()
    {
        var provider = CreateProvider(
            services => services.AddAIAgent("stock-agent", agent =>
            {
                agent.Description = "Works with stock.";
                agent.AddTools("adjustStock");
            }),
            "listPurchaseOrders");

        var agents = await provider.GetProfilesAsync(AIProfileType.Agent, TestContext.Current.CancellationToken);

        Assert.Empty(agents);
    }

    [Fact]
    public async Task AnAgentWithOnlyItsSupportingToolsRegistered_IsNotListed()
    {
        var provider = CreateProvider(
            services => services
                .AddAIAgent("lookup-agent", agent =>
                {
                    agent.Description = "Looks things up.";
                    agent.AddTools("listPurchaseOrders");
                    agent.AddSupportingTools("listStockItems");
                })
                .AddAIAgent("stock-agent", agent =>
                {
                    agent.Description = "Works with stock.";
                    agent.AddTools("adjustStock");
                    agent.AddSupportingTools("listStockItems");
                }),
            "listStockItems",
            "adjustStock");

        var agents = await provider.GetProfilesAsync(AIProfileType.Agent, TestContext.Current.CancellationToken);

        // The stock agent has its own tool and keeps the supporting one; the lookup agent's own tool is not registered.
        var agent = Assert.Single(agents);
        Assert.Equal("stock-agent", agent.Name);
        Assert.Equal(["adjustStock", "listStockItems"], agent.GetOrCreate<FunctionInvocationMetadata>().Names);
    }

    [Fact]
    public async Task AnAgentWithoutADescription_IsNotListed()
    {
        var provider = CreateProvider(
            services => services.AddAIAgent("stock-agent", agent => agent.AddTools("adjustStock")),
            "adjustStock");

        var agents = await provider.GetProfilesAsync(AIProfileType.Agent, TestContext.Current.CancellationToken);

        Assert.Empty(agents);
    }

    [Theory]
    [InlineData(AIProfileType.Chat)]
    [InlineData(AIProfileType.Utility)]
    public async Task Agents_AreListedOnlyAsAgents(AIProfileType type)
    {
        var provider = CreateProvider(
            services => services.AddAIAgent("stock-agent", agent =>
            {
                agent.Description = "Works with stock.";
                agent.AddTools("adjustStock");
            }),
            "adjustStock");

        var profiles = await provider.GetProfilesAsync(type, TestContext.Current.CancellationToken);

        Assert.Empty(profiles);
    }

    [Fact]
    public async Task AnAgentsTools_AreCappedAtTwentyByDefault_InTheOrderGiven()
    {
        var toolNames = Enumerable.Range(1, 25).Select(index => $"tool{index}").ToArray();
        var provider = CreateProvider(
            services => services.AddAIAgent("busy-agent", agent =>
            {
                agent.Description = "Does many things.";
                agent.AddTools(toolNames);
            }),
            toolNames);

        var agent = Assert.Single(await provider.GetProfilesAsync(AIProfileType.Agent, TestContext.Current.CancellationToken));

        Assert.Equal(20, AIAgentOptions.DefaultMaxToolCount);
        Assert.Equal(toolNames.Take(AIAgentOptions.DefaultMaxToolCount), agent.GetOrCreate<FunctionInvocationMetadata>().Names);
    }

    [Theory]
    [InlineData(5, 5)]
    [InlineData(30, 25)]
    [InlineData(0, 25)]
    [InlineData(-1, 25)]
    public async Task TheToolLimit_IsAnOption(int maxToolCount, int expected)
    {
        var toolNames = Enumerable.Range(1, 25).Select(index => $"tool{index}").ToArray();
        var provider = CreateProvider(
            services => services
                .AddAIAgent("busy-agent", agent =>
                {
                    agent.Description = "Does many things.";
                    agent.AddTools(toolNames);
                })
                .Configure<AIAgentOptions>(options => options.MaxToolCount = maxToolCount),
            toolNames);

        var agent = Assert.Single(await provider.GetProfilesAsync(AIProfileType.Agent, TestContext.Current.CancellationToken));

        Assert.Equal(toolNames.Take(expected), agent.GetOrCreate<FunctionInvocationMetadata>().Names);
    }

    [Fact]
    public async Task TheSystemMessage_HasTheAgentsInstructions_AndTheSharedRules()
    {
        var provider = CreateProvider(
            services => services.AddAIAgent("stock-agent", agent =>
            {
                agent.DisplayText = "Stock Agent";
                agent.Description = "Works with stock.";
                agent.Instructions = "  Count before you move stock with transferStock.  ";
                agent.AddTools("transferStock");
            }),
            "transferStock");

        var agent = Assert.Single(await provider.GetProfilesAsync(AIProfileType.Agent, TestContext.Current.CancellationToken));
        var systemMessage = agent.GetOrCreate<AIProfileMetadata>().SystemMessage;

        Assert.StartsWith("You are the Stock Agent, a specialist agent of the assistant.", systemMessage, StringComparison.Ordinal);
        Assert.Contains("\n\nCount before you move stock with transferStock.\n\n", systemMessage, StringComparison.Ordinal);
        Assert.EndsWith(AIAgentOptions.DefaultSharedInstructions, systemMessage, StringComparison.Ordinal);
        Assert.Contains("Never guess an id", systemMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("stock-agent")]
    [InlineData("stock_agent")]
    [InlineData("StockAgent2")]
    public void AnAgentName_OfLettersDigitsDashesAndUnderscores_IsAccepted(string name)
    {
        Assert.Equal(name, new AIAgentDefinition(name).Name);
        Assert.True(AIAgentDefinition.IsValidName(name));
    }

    [Theory]
    [InlineData("stock agent")]
    [InlineData("stock.agent")]
    [InlineData("stock/agent")]
    [InlineData("agént")]
    public void AnAgentName_WithAnyOtherCharacter_IsRefused(string name)
    {
        Assert.False(AIAgentDefinition.IsValidName(name));
        Assert.Throws<ArgumentException>(nameof(name), () => new AIAgentDefinition(name));
        Assert.Throws<ArgumentException>(nameof(name), () => new AIAgentOptions().GetOrAdd(name));
    }

    [Fact]
    public void TheDefaultSharedRules_AreNeutral()
    {
        Assert.DoesNotContain("feature", AIAgentOptions.DefaultSharedInstructions, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("site", AIAgentOptions.DefaultSharedInstructions, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("isn't available here", AIAgentOptions.DefaultSharedInstructions, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', AIAgentOptions.DefaultSharedInstructions);
    }

    [Fact]
    public async Task TheSharedRules_CanBeReworded()
    {
        const string rules = "How you work:\n- When a tool is missing, say that its feature may be turned off.";
        var provider = CreateProvider(
            services => services
                .AddAIAgent("stock-agent", agent =>
                {
                    agent.Description = "Works with stock.";
                    agent.Instructions = "Count before you move stock.";
                    agent.AddTools("adjustStock");
                })
                .Configure<AIAgentOptions>(options => options.SharedInstructions = rules),
            "adjustStock");

        var agent = Assert.Single(await provider.GetProfilesAsync(AIProfileType.Agent, TestContext.Current.CancellationToken));
        var systemMessage = agent.GetOrCreate<AIProfileMetadata>().SystemMessage;

        Assert.EndsWith("Count before you move stock.\n\n" + rules, systemMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("Never guess an id", systemMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptySharedRules_AreLeftOut()
    {
        var provider = CreateProvider(
            services => services
                .AddAIAgent("stock-agent", agent =>
                {
                    agent.Description = "Works with stock.";
                    agent.Instructions = "Count before you move stock.";
                    agent.AddTools("adjustStock");
                })
                .Configure<AIAgentOptions>(options => options.SharedInstructions = string.Empty),
            "adjustStock");

        var agent = Assert.Single(await provider.GetProfilesAsync(AIProfileType.Agent, TestContext.Current.CancellationToken));

        Assert.Equal(
            "You are the stock-agent, a specialist agent of the assistant. The assistant hands you one job at a time. Do it with your tools, then report back to the assistant.\n\nCount before you move stock.",
            agent.GetOrCreate<AIProfileMetadata>().SystemMessage);
        Assert.Equal("stock-agent", agent.DisplayText);
    }

    [Fact]
    public async Task AddAIAgent_CalledAgain_ConfiguresTheSameAgent()
    {
        var provider = CreateProvider(
            services => services
                .AddAIAgent("stock-agent", agent =>
                {
                    agent.Description = "Works with stock.";
                    agent.AddTools("adjustStock");
                })
                .AddAIAgent("Stock-Agent", agent => agent.AddTools("transferStock")),
            "adjustStock",
            "transferStock");

        var agent = Assert.Single(await provider.GetProfilesAsync(AIProfileType.Agent, TestContext.Current.CancellationToken));

        Assert.Equal(["adjustStock", "transferStock"], agent.GetOrCreate<FunctionInvocationMetadata>().Names);
    }

    [Fact]
    public async Task AddCoreAIServices_ListsTheAgentsDefinedInCode()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCoreAIServices();
        services.AddAIAgent("stock-agent", agent =>
        {
            agent.Description = "Works with stock.";
            agent.AddTools("adjustStock");
        });
        services.Configure<AIToolDefinitionOptions>(options => options.SetTool("adjustStock", CreateTool("adjustStock")));

        await using var serviceProvider = services.BuildServiceProvider();
        await using var scope = serviceProvider.CreateAsyncScope();

        var provider = Assert.Single(scope.ServiceProvider.GetServices<IAIProfileProvider>().OfType<CodeDefinedAIAgentProvider>());
        var agent = Assert.Single(await provider.GetProfilesAsync(AIProfileType.Agent, TestContext.Current.CancellationToken));

        Assert.Equal("stock-agent", agent.Name);
    }

    private static CodeDefinedAIAgentProvider CreateProvider(Action<IServiceCollection> configure, params string[] registeredToolNames)
    {
        return CreateProvider(configure, CreateTools(registeredToolNames));
    }

    private static CodeDefinedAIAgentProvider CreateProvider(Action<IServiceCollection> configure, AIToolDefinitionOptions toolDefinitions)
    {
        var services = new ServiceCollection();
        configure(services);

        using var serviceProvider = services.BuildServiceProvider();

        return new CodeDefinedAIAgentProvider(
            serviceProvider.GetRequiredService<IOptions<AIAgentOptions>>(),
            Options.Create(toolDefinitions),
            NullLogger<CodeDefinedAIAgentProvider>.Instance);
    }

    private static AIToolDefinitionOptions CreateTools(params string[] toolNames)
    {
        var options = new AIToolDefinitionOptions();

        foreach (var toolName in toolNames)
        {
            options.SetTool(toolName, CreateTool(toolName));
        }

        return options;
    }

    private static AIToolDefinitionEntry CreateTool(string name, string alias = null)
    {
        var entry = new AIToolDefinitionEntry(typeof(AIFunction))
        {
            Name = name,
            Description = name,
        };

        if (alias is not null)
        {
            entry.AddAlias(alias);
        }

        return entry;
    }
}
