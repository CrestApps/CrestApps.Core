using System.Security.Claims;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Tooling;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.Tests.Core.Orchestration;

/// <summary>
/// Runs whole conversations through the default orchestrator, the completion service and the agent, and checks that a
/// caller who may not use a tool gets no trace of it, while a caller who may gets it.
/// </summary>
public sealed class ToolAccessPathTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("Other", false)]
    [InlineData("Admin", true)]
    public async Task AProfileChat_OffersAndRunsOnlyTheToolsTheCallerMayUse(string role, bool mayDelete)
    {
        using var harness = CreateHarness(role);
        harness.AssistantRunsTheTools = true;

        // The delete tool is destructive: the profile lets it run without asking, so only access decides.
        harness.AssistantRunsToolsWithoutAsking = true;
        using var scope = AIInvocationScope.Begin();

        await harness.RunAssistantAsync(scope.Context, [new ChatMessage(ChatRole.User, AgentApprovalTestHarness.Prompt)], supportsApproval: false);

        Assert.All(harness.Model.OfferedToolNames, names => Assert.Equal(mayDelete, names.Contains(AgentApprovalTestHarness.DeleteItemTool.TheName)));
        Assert.Equal(mayDelete ? 1 : 0, harness.DeleteTool.CallCount);
        Assert.Equal(1, harness.ListTool.CallCount);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("Admin", true)]
    public async Task AnAgent_IsOfferedOnlyTheToolsItsCallerMayUse(string role, bool mayDelete)
    {
        using var harness = CreateHarness(role);
        // Inside an agent the stricter side wins, so both profiles let the destructive tool run without asking.
        harness.AgentContexts.RunsToolsWithoutAsking = true;
        harness.AssistantRunsToolsWithoutAsking = true;
        using var scope = AIInvocationScope.Begin();

        await harness.RunAssistantAsync(scope.Context, [new ChatMessage(ChatRole.User, AgentApprovalTestHarness.Prompt)], supportsApproval: false);

        // The agent's own requests are the ones without the agent tool.
        var agentRequests = harness.Model.OfferedToolNames.Where(names => !names.Contains(AgentApprovalTestHarness.AgentName)).ToList();

        Assert.NotEmpty(agentRequests);
        Assert.All(agentRequests, names => Assert.Equal(mayDelete, names.Contains(AgentApprovalTestHarness.DeleteItemTool.TheName)));
        Assert.Equal(mayDelete ? 1 : 0, harness.DeleteTool.CallCount);
    }

    private static AgentApprovalTestHarness CreateHarness(string role)
    {
        var harness = new AgentApprovalTestHarness(configure: services =>
        {
            // The host replaces the rule of the delete tool: only an administrator may use it.
            services.PostConfigure<AIToolDefinitionOptions>(options =>
                options.Tools[AgentApprovalTestHarness.DeleteItemTool.TheName].AccessRule =
                    AIToolAccessRule.ForPermission(new RolesAuthorizationRequirement(["Admin"])));
        });

        harness.Caller.User = role is null
            ? null
            : new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "caller"), new Claim(ClaimTypes.Role, role)], "test"));

        return harness;
    }
}
