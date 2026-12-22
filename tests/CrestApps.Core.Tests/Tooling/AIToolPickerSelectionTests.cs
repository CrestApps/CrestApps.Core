using System.Security.Claims;
using CrestApps.Core.AI.Connections;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;

namespace CrestApps.Core.Tests.Tooling;

public sealed class AIToolPickerSelectionTests
{
    /// <summary>
    /// Verifies the rule: the posted selection replaces the saved one for the values the user may pick, and a value the
    /// user may not pick keeps its saved state, kept when saved, never added.
    /// </summary>
    [Fact]
    public void Apply_ReplacesOnlyWhatTheUserMayPick()
    {
        var pickable = new HashSet<string> { "kept-pick", "dropped-pick", "new-pick" };

        var result = AIToolPickerSelection.Apply(
            savedValues: ["admin-only", "kept-pick", "dropped-pick", "admin-unticked"],
            postedValues: ["kept-pick", "new-pick", "crafted", "kept-pick", " "],
            pickable.Contains);

        Assert.Equal(["admin-only", "kept-pick", "admin-unticked", "new-pick"], result);
    }

    [Fact]
    public void Apply_WithNothingSavedOrPosted_IsEmpty()
    {
        Assert.Empty(AIToolPickerSelection.Apply(null, null, _ => true));
    }

    /// <summary>
    /// Verifies that the tools a lower user saves keep the tools an administrator chose and the lower user may not pick,
    /// whether or not they are posted, and add only tools the lower user may pick.
    /// </summary>
    [Fact]
    public async Task ApplyToolNamesAsync_KeepsAnAdministratorsTools_OnALowerUsersSave()
    {
        var tools = CreateTools();

        var result = await AIToolPickerSelection.ApplyToolNamesAsync(
            tools,
            new NamedEvaluator("user-tool", "other-user-tool"),
            CreateUser(),
            savedToolNames: ["admin-tool", "user-tool"],
            postedToolNames: ["other-user-tool", "denied-tool", "made-up-tool", "hidden-tool"],
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["admin-tool", "other-user-tool"], result);
    }

    /// <summary>
    /// Verifies that a name saved or posted under an alias of a tool is matched and stored under the tool's current name,
    /// and that access granted for a renamed tool's earlier name lets the user pick it.
    /// </summary>
    [Fact]
    public async Task ApplyToolNamesAsync_StoresAliasesUnderTheCurrentName()
    {
        var tools = CreateTools();

        var result = await AIToolPickerSelection.ApplyToolNamesAsync(
            tools,
            new NamedEvaluator("earlier-renamed-tool"),
            CreateUser(),
            savedToolNames: ["earlier-admin-tool"],
            postedToolNames: ["earlier-renamed-tool"],
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["admin-tool", "renamed-tool"], result);
    }

    /// <summary>
    /// Verifies that without an evaluator no tool is pickable: the saved tools are kept and nothing is added.
    /// </summary>
    [Fact]
    public async Task ApplyToolNamesAsync_WithoutAnEvaluator_KeepsTheSavedToolsAndAddsNone()
    {
        var result = await AIToolPickerSelection.ApplyToolNamesAsync(
            CreateTools(),
            accessEvaluator: null,
            CreateUser(),
            savedToolNames: ["admin-tool"],
            postedToolNames: ["user-tool"],
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["admin-tool"], result);
    }

    /// <summary>
    /// Verifies that a missing evaluator, which makes every posted tool unpickable, is logged once per call as a warning.
    /// </summary>
    [Fact]
    public async Task ApplyToolNamesAsync_WithoutAnEvaluator_LogsAWarningOnce()
    {
        var logger = new Mock<ILogger>();

        await AIToolPickerSelection.ApplyToolNamesAsync(
            CreateTools(),
            accessEvaluator: null,
            CreateUser(),
            savedToolNames: ["admin-tool"],
            postedToolNames: ["user-tool", "other-user-tool"],
            logger.Object,
            TestContext.Current.CancellationToken);

        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state.ToString().Contains(nameof(IAIToolAccessEvaluator))),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception, string>>()),
            Times.Once);
    }

    /// <summary>
    /// Verifies that a crafted agent name, or one the pickers do not list, is never added, and that a saved one is kept.
    /// </summary>
    [Fact]
    public async Task ApplyAgentNamesAsync_AddsOnlyUserSelectableAgents_AndKeepsTheSavedOthers()
    {
        AIProfile[] agents =
        [
            CreateAgent("selectable-agent"),
            CreateAgent("other-selectable-agent"),
            CreateAgent("system-agent", isSystem: true),
            CreateAgent("always-agent", availability: AgentAvailability.AlwaysAvailable),
        ];

        using var services = CreateAgentServices(new AgentGate());

        var result = await AIToolPickerSelection.ApplyAgentNamesAsync(
            services,
            agents,
            savedAgentNames: ["system-agent", "selectable-agent"],
            postedAgentNames: ["OTHER-SELECTABLE-AGENT", "always-agent", "made-up-agent"],
            TestContext.Current.CancellationToken);

        Assert.Equal(["system-agent", "OTHER-SELECTABLE-AGENT"], result);
    }

    /// <summary>
    /// Verifies that a user-selectable agent the access gate does not offer to the caller is never added, even when it
    /// is posted, and that the same agent saved by someone with more access is kept on the caller's save.
    /// </summary>
    [Fact]
    public async Task ApplyAgentNamesAsync_NeverAddsAnAgentTheCallerMayNotAccess_AndKeepsASavedOne()
    {
        AIProfile[] agents =
        [
            CreateAgent("selectable-agent"),
            CreateAgent("restricted-agent"),
            CreateAgent("other-restricted-agent"),
        ];

        using var services = CreateAgentServices(new AgentGate("restricted-agent", "other-restricted-agent"));

        var result = await AIToolPickerSelection.ApplyAgentNamesAsync(
            services,
            agents,
            savedAgentNames: ["other-restricted-agent"],
            postedAgentNames: ["selectable-agent", "restricted-agent"],
            TestContext.Current.CancellationToken);

        Assert.Equal(["other-restricted-agent", "selectable-agent"], result);
    }

    /// <summary>
    /// Verifies that a crafted connection id, or one the filters refuse the user, is never added, and that a saved one is
    /// kept; and that no connection is pickable when no filter handles the type.
    /// </summary>
    [Fact]
    public async Task ApplyConnectionIdsAsync_AddsOnlyConnectionsTheFiltersKeep()
    {
        IAIConnectionSelectionFilter[] filters = [new KeepFilter(AIConnectionSelectionTypes.Mcp, "mcp-user", "mcp-other")];

        var mcp = await AIToolPickerSelection.ApplyConnectionIdsAsync(
            filters,
            AIConnectionSelectionTypes.Mcp,
            savedConnectionIds: ["mcp-admin", "mcp-user"],
            postedConnectionIds: ["mcp-other", "mcp-made-up"],
            TestContext.Current.CancellationToken);

        var a2a = await AIToolPickerSelection.ApplyConnectionIdsAsync(
            filters,
            AIConnectionSelectionTypes.A2A,
            savedConnectionIds: ["a2a-admin"],
            postedConnectionIds: ["a2a-made-up"],
            TestContext.Current.CancellationToken);

        Assert.Equal(["mcp-admin", "mcp-other"], mcp);
        Assert.Equal(["a2a-admin"], a2a);
    }

    /// <summary>
    /// Verifies that a tool instance the access gate does not offer to the caller is neither listed as pickable nor added
    /// when posted, that an unknown name is never added, and that a saved one the caller may not pick is kept.
    /// </summary>
    [Fact]
    public async Task ApplyToolInstanceNamesAsync_NeverAddsAnInstanceTheCallerMayNotAccess_AndKeepsASavedOne()
    {
        AIToolInstance[] instances =
        [
            new() { ItemId = "instance-1", Name = "docs" },
            new() { ItemId = "instance-2", Name = "payroll" },
            new() { ItemId = "instance-3", Name = "billing" },
        ];

        using var services = CreateAgentServices(new AgentGate(instances[1].GetFunctionName(), instances[2].GetFunctionName()));

        var pickable = await AIToolPickerSelection.GetPickableToolInstanceNamesAsync(services, instances, TestContext.Current.CancellationToken);
        var result = await AIToolPickerSelection.ApplyToolInstanceNamesAsync(
            services,
            instances,
            savedNames: ["billing"],
            postedNames: ["docs", "payroll", "made-up"],
            TestContext.Current.CancellationToken);

        Assert.Equal(["docs"], pickable);
        Assert.Equal(["billing", "docs"], result);
    }

    private static AIToolDefinitionOptions CreateTools()
    {
        var tools = new AIToolDefinitionOptions();

        var admin = new AIToolDefinitionEntry(typeof(object));
        admin.AddAlias("earlier-admin-tool");
        tools.SetTool("admin-tool", admin);

        var renamed = new AIToolDefinitionEntry(typeof(object));
        renamed.AddAlias("earlier-renamed-tool", grantsAccess: true);
        tools.SetTool("renamed-tool", renamed);

        tools.SetTool("user-tool", new AIToolDefinitionEntry(typeof(object)));
        tools.SetTool("other-user-tool", new AIToolDefinitionEntry(typeof(object)));
        tools.SetTool("denied-tool", new AIToolDefinitionEntry(typeof(object)));
        tools.SetTool("hidden-tool", new AIToolDefinitionEntry(typeof(object)) { Hidden = true });

        return tools;
    }

    private static ClaimsPrincipal CreateUser()
    {
        return new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "lower-user")], "test"));
    }

    private static AIProfile CreateAgent(string name, AgentAvailability availability = AgentAvailability.OnDemand, bool isSystem = false)
    {
        var profile = new AIProfile
        {
            Name = name,
            Description = $"The {name}.",
            Type = AIProfileType.Agent,
        };

        profile.Put(new AgentMetadata
        {
            Availability = availability,
            IsSystem = isSystem,
        });

        return profile;
    }

    private static ServiceProvider CreateAgentServices(IAIToolAccessGate gate)
    {
        return new ServiceCollection()
            .AddSingleton(gate)
            .AddSingleton<IUserAccessor>(new Caller { User = CreateUser() })
            .BuildServiceProvider();
    }

    /// <summary>
    /// Offers every agent except the named ones.
    /// </summary>
    private sealed class AgentGate : IAIToolAccessGate
    {
        private readonly HashSet<string> _refused;

        public AgentGate(params string[] refused)
        {
            _refused = new HashSet<string>(refused, StringComparer.OrdinalIgnoreCase);
        }

        public ValueTask<bool> CanOfferAsync(AIToolAccessSubject tool, AIToolCaller caller, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(!_refused.Contains(tool.Name));
        }

        public ValueTask<AIToolAccessDecision> CanCallAsync(AIToolAccessSubject tool, AIToolCaller caller, AIFunctionArguments arguments, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(_refused.Contains(tool.Name) ? AIToolAccessDecision.Refuse() : AIToolAccessDecision.Allow());
        }
    }

    private sealed class Caller : IUserAccessor
    {
        public ClaimsPrincipal User { get; set; }
    }

    /// <summary>
    /// Lets the user pick the named tools only, hidden tools included, so the selectable check is what keeps those out.
    /// </summary>
    private sealed class NamedEvaluator : IAIToolAccessEvaluator
    {
        private readonly HashSet<string> _names;

        public NamedEvaluator(params string[] names)
        {
            _names = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase) { "hidden-tool" };
        }

        public Task<bool> IsAuthorizedAsync(ClaimsPrincipal user, string toolName)
        {
            return Task.FromResult(_names.Contains(toolName));
        }
    }

    private sealed class KeepFilter : IAIConnectionSelectionFilter
    {
        private readonly HashSet<string> _kept;

        public KeepFilter(string connectionType, params string[] kept)
        {
            ConnectionType = connectionType;
            _kept = new HashSet<string>(kept, StringComparer.Ordinal);
        }

        public string ConnectionType { get; }

        public ValueTask<IReadOnlyCollection<string>> FilterAsync(IReadOnlyCollection<string> connectionIds, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult<IReadOnlyCollection<string>>(connectionIds.Where(_kept.Contains).ToArray());
        }
    }
}
