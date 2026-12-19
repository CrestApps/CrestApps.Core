using System.Security.Claims;
using CrestApps.Core.AI.Connections;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;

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
            TestContext.Current.CancellationToken);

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
            TestContext.Current.CancellationToken);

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
            TestContext.Current.CancellationToken);

        Assert.Equal(["admin-tool"], result);
    }

    /// <summary>
    /// Verifies that a crafted agent name, or one the pickers do not list, is never added, and that a saved one is kept.
    /// </summary>
    [Fact]
    public void ApplyAgentNames_AddsOnlyUserSelectableAgents_AndKeepsTheSavedOthers()
    {
        AIProfile[] agents =
        [
            CreateAgent("selectable-agent"),
            CreateAgent("other-selectable-agent"),
            CreateAgent("system-agent", isSystem: true),
            CreateAgent("always-agent", availability: AgentAvailability.AlwaysAvailable),
        ];

        var result = AIToolPickerSelection.ApplyAgentNames(
            agents,
            savedAgentNames: ["system-agent", "selectable-agent"],
            postedAgentNames: ["OTHER-SELECTABLE-AGENT", "always-agent", "made-up-agent"]);

        Assert.Equal(["system-agent", "OTHER-SELECTABLE-AGENT"], result);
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
