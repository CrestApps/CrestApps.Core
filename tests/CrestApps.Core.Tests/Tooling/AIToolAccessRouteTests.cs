using CrestApps.Core.AI;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Services;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Tests.Core.Orchestration;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;

namespace CrestApps.Core.Tests.Tooling;

/// <summary>
/// Shows that a tool's access rule is checked whichever way the tool is found and called. The tests of the MCP server,
/// WebMCP and post-session processing cover those.
/// </summary>
public sealed class AIToolAccessRouteTests
{
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task AToolAProfileNames_IsChecked(bool signedIn, int runs)
    {
        using var provider = CreateProvider(signedIn, selectable: true);

        // Chat, Claude, Copilot, realtime and agents all create the tools of a profile from these entries.
        var registry = new ProfileToolRegistryProvider(provider.GetRequiredService<IOptions<AIToolDefinitionOptions>>());
        var entries = await registry.GetToolsAsync(new AICompletionContext { ToolNames = [AccessRuleTestTool.TheName] }, TestContext.Current.CancellationToken);

        await InvokeAsync(await Assert.Single(entries).CreateAsync(provider), provider);

        Assert.Equal(runs, provider.GetRequiredService<AccessRuleTestTool>().CallCount);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task ASystemTool_IsChecked(bool signedIn, int runs)
    {
        using var provider = CreateProvider(signedIn);

        var registry = new SystemToolRegistryProvider(provider.GetRequiredService<IOptions<AIToolDefinitionOptions>>());
        var entries = await registry.GetToolsAsync(new AICompletionContext(), TestContext.Current.CancellationToken);

        await InvokeAsync(await Assert.Single(entries).CreateAsync(provider), provider);

        Assert.Equal(runs, provider.GetRequiredService<AccessRuleTestTool>().CallCount);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task AToolTheToolsServiceFinds_IsChecked(bool signedIn, int runs)
    {
        using var provider = CreateProvider(signedIn);

        var toolsService = new DefaultAIToolsService(provider, provider.GetRequiredService<IOptions<AIToolDefinitionOptions>>());

        await InvokeAsync(await toolsService.GetByNameAsync(AccessRuleTestTool.TheName), provider);

        Assert.Equal(runs, provider.GetRequiredService<AccessRuleTestTool>().CallCount);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task AToolAPlainFunctionInvokingClientCalls_IsChecked(bool signedIn, int runs)
    {
        // The chat leg of a cascaded voice conversation is built this way: it does not call tools through
        // AIToolInvocation, so the check cannot live there.
        using var provider = CreateProvider(signedIn);

        var model = new Mock<IChatClient>();

        model
            .SetupSequence(client => client.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", AccessRuleTestTool.TheName)])))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")));

        using var client = new ChatClientBuilder(model.Object).UseFunctionInvocation().Build(provider);

        await client.GetResponseAsync(
            "Run the tool.",
            new ChatOptions { Tools = [provider.GetRequiredKeyedService<AITool>(AccessRuleTestTool.TheName)] },
            TestContext.Current.CancellationToken);

        Assert.Equal(runs, provider.GetRequiredService<AccessRuleTestTool>().CallCount);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task AToolInsideAnAgent_IsChecked(bool signedIn, int runs)
    {
        using var harness = new AgentApprovalTestHarness(configure: services =>
        {
            services.AddTestCaller(signedIn);
            services.PostConfigure<AIToolDefinitionOptions>(options =>
                options.Tools[AgentApprovalTestHarness.ListItemsTool.TheName].AccessRule = AIToolAccessRule.ForPermission(new DenyAnonymousAuthorizationRequirement()));
        });
        using var scope = AIInvocationScope.Begin();

        await harness.RunAssistantAsync(
            scope.Context,
            [new ChatMessage(ChatRole.User, AgentApprovalTestHarness.Prompt)],
            supportsApproval: true);

        Assert.Equal(runs, harness.ListTool.CallCount);
    }

    private static ServiceProvider CreateProvider(bool signedIn, bool selectable = false)
    {
        var services = new ServiceCollection();
        var tool = services.AddAccessRuleTestTool(signedIn);

        if (selectable)
        {
            tool.Selectable();
        }

        return services.BuildServiceProvider();
    }

    private static async Task InvokeAsync(AITool tool, IServiceProvider services)
    {
        await Assert.IsAssignableFrom<AIFunction>(tool).InvokeAsync(
            new AIFunctionArguments { Services = services },
            TestContext.Current.CancellationToken);
    }
}
