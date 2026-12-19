using System.Security.Claims;
using System.Text.Json;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Templates.Models;
using CrestApps.Core.Templates.Services;
using CrestApps.Core.Tests.Tooling;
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

        // No trace of it elsewhere either: the entries that tools such as findToolsForTask search, and the prompt.
        Assert.Equal(mayDelete, scope.Context.CompletionContext.GetOfferedToolEntries().Any(entry => entry.Name == AgentApprovalTestHarness.DeleteItemTool.TheName));

        if (!mayDelete)
        {
            AssertNoTrace(harness);
        }
    }

    [Theory]
    [InlineData("Other", false)]
    [InlineData("Admin", true)]
    public async Task ThePlanner_SeesOnlyTheToolsTheCallerMayUse(string role, bool mayDelete)
    {
        var templates = new RecordingTemplateService();
        using var harness = CreateHarness(role, services =>
        {
            services.AddSingleton<ITemplateService>(templates);

            // Plan for every request, so the planner is shown the tools.
            services.Configure<DefaultOrchestratorOptions>(options =>
            {
                options.ScopingThreshold = 0;
                options.PlanningThreshold = 0;
            });
        });
        harness.AssistantRunsTheTools = true;
        harness.AssistantRunsToolsWithoutAsking = true;
        using var scope = AIInvocationScope.Begin();

        await harness.RunAssistantAsync(scope.Context, [new ChatMessage(ChatRole.User, AgentApprovalTestHarness.Prompt)], supportsApproval: false);

        var planningTools = Assert.Single(templates.Rendered, rendering => rendering.Id == AITemplateIds.TaskPlanning).Text;

        Assert.Contains(AgentApprovalTestHarness.ListItemsTool.TheName, planningTools);
        Assert.Equal(mayDelete, planningTools.Contains(AgentApprovalTestHarness.DeleteItemTool.TheName, StringComparison.Ordinal));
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

        if (!mayDelete)
        {
            AssertNoTrace(harness);
        }
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("Other", true)]
    public async Task AnAgent_IsOfferedAndRunOnlyForTheCallersItsRuleLetsIn(string role, bool mayCall)
    {
        using var harness = CreateHarness(role);
        harness.AgentContexts.RunsToolsWithoutAsking = true;
        harness.AssistantRunsToolsWithoutAsking = true;
        (await GetAgentAsync(harness)).Put(new AIAgentAccessMetadata { Callers = AIToolCallers.SignedInUsers });
        using var scope = AIInvocationScope.Begin();

        await harness.RunAssistantAsync(scope.Context, [new ChatMessage(ChatRole.User, AgentApprovalTestHarness.Prompt)], supportsApproval: false);

        Assert.Equal(mayCall, harness.Model.OfferedToolNames.Any(names => names.Contains(AgentApprovalTestHarness.AgentName)));
        Assert.Equal(mayCall, harness.AgentContexts.Built.Count > 0);
    }

    [Fact]
    public async Task AnAgentWithoutRules_NeedsItsDefaultPermission_EvenWhenCalledDirectly()
    {
        using var harness = CreateHarness("Other");
        (await GetAgentAsync(harness)).Remove<AIAgentAccessMetadata>();
        using var scope = AIInvocationScope.Begin();

        var tool = new AgentProxyTool(AgentApprovalTestHarness.AgentName, "Lists and deletes items.");
        var result = await tool.InvokeAsync(
            new AIFunctionArguments(new Dictionary<string, object> { ["prompt"] = "Delete item 7" }) { Services = harness.Services },
            TestContext.Current.CancellationToken);

        // The application maps no default permission, so nobody may call the agent, whatever path reaches it.
        Assert.Equal($"Agent '{AgentApprovalTestHarness.AgentName}' is not available.", result?.ToString());
        Assert.Empty(harness.AgentContexts.Built);
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData(null, true, true)]
    [InlineData("Admin", false, true)]
    public async Task AnAgentWhoseToolsAreAllWithheld_AndThatHasNothingElse_IsNotOffered(string role, bool hasKnowledge, bool offered)
    {
        using var harness = CreateHarness(role);
        var agent = await GetAgentAsync(harness);
        agent.Put(new FunctionInvocationMetadata { Names = [AgentApprovalTestHarness.DeleteItemTool.TheName] });

        if (hasKnowledge)
        {
            agent.Put(new DataSourceMetadata { DataSourceId = "handbook" });
        }

        var provider = new AgentToolRegistryProvider(harness.Services.GetRequiredService<IAIProfileManager>(), harness.Services);
        using var scope = AIInvocationScope.Begin();

        var entries = await provider.GetToolsAsync(new AICompletionContext { AgentNames = [AgentApprovalTestHarness.AgentName] }, TestContext.Current.CancellationToken);

        Assert.Equal(offered, entries.Any(entry => entry.Name == AgentApprovalTestHarness.AgentName));
        Assert.All(entries, entry =>
        {
            Assert.Equal(AIToolKind.External, entry.Kind);
            Assert.False(entry.RequiresApproval);
        });
    }

    [Theory]
    [InlineData("Other", false)]
    [InlineData("Admin", true)]
    public async Task AProfileChat_AuditsTheDestructiveCall_OrTheToolItDidNotOffer(string role, bool mayDelete)
    {
        var sink = new RecordingAIToolAuditSink();

        using var harness = CreateHarness(role, services => services.AddSingleton<IAIToolAuditSink>(sink));
        harness.AssistantRunsTheTools = true;
        harness.AssistantRunsToolsWithoutAsking = true;
        using var scope = AIInvocationScope.Begin();

        await harness.RunAssistantAsync(scope.Context, [new ChatMessage(ChatRole.User, AgentApprovalTestHarness.Prompt)], supportsApproval: false);

        // The list tool only reads, so its call is not audited.
        Assert.DoesNotContain(sink.Records, record => record.ToolName == AgentApprovalTestHarness.ListItemsTool.TheName);

        if (mayDelete)
        {
            var call = Assert.Single(sink.Records, record => record.ToolName == AgentApprovalTestHarness.DeleteItemTool.TheName);

            Assert.Equal(AIToolAuditOutcome.Succeeded, call.Outcome);
            Assert.Equal(AIToolKind.Destructive, call.Kind);
            Assert.Equal(AIToolCallerTrust.User, call.CallerTrust);
            Assert.Equal("caller", call.CallerName);
            Assert.Equal(AIToolCallPath.Chat, call.Path);
        }
        else
        {
            // The offers the caller did not get are audited in one entry per request, not one per tool.
            var offers = sink.Records.Where(record => record.Outcome == AIToolAuditOutcome.NotOffered).ToList();

            Assert.NotEmpty(offers);
            Assert.All(offers, offer => Assert.Contains(AgentApprovalTestHarness.DeleteItemTool.TheName, offer.DeniedTools));
            Assert.DoesNotContain(sink.Records, record => record.Outcome is AIToolAuditOutcome.Succeeded or AIToolAuditOutcome.Failed);
        }
    }

    private static async Task<AIProfile> GetAgentAsync(AgentApprovalTestHarness harness)
    {
        var agents = await harness.Services.GetRequiredService<IAIProfileManager>().GetAsync(AIProfileType.Agent, TestContext.Current.CancellationToken);

        return Assert.Single(agents);
    }

    private static void AssertNoTrace(AgentApprovalTestHarness harness)
    {
        // Neither the system prompt nor any other message of any request names the tool.
        var messages = harness.Model.AssistantRequests.Concat(harness.Model.AgentRequests).SelectMany(request => request);

        Assert.All(messages, message => Assert.DoesNotContain(AgentApprovalTestHarness.DeleteItemTool.TheName, message.Text ?? string.Empty, StringComparison.Ordinal));
    }

    private static AgentApprovalTestHarness CreateHarness(string role, Action<IServiceCollection> configure = null)
    {
        var harness = new AgentApprovalTestHarness(configure: services =>
        {
            configure?.Invoke(services);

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

    private sealed class RecordingTemplateService : ITemplateService
    {
        public List<(string Id, string Text)> Rendered { get; } = [];

        public Task<IReadOnlyList<Template>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<Template>>([]);

        public Task<Template> GetAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult<Template>(null);

        public Task<string> RenderAsync(string id, IDictionary<string, object> arguments = null, CancellationToken cancellationToken = default)
        {
            // Every value the template would be given, so a test can see each tool name it could print.
            var text = arguments is null ? string.Empty : JsonSerializer.Serialize(arguments);

            lock (Rendered)
            {
                Rendered.Add((id, text));
            }

            return Task.FromResult(string.Empty);
        }

        public Task<string> MergeAsync(IEnumerable<string> ids, IDictionary<string, object> arguments = null, string separator = null, CancellationToken cancellationToken = default)
            => Task.FromResult(string.Empty);
    }
}
