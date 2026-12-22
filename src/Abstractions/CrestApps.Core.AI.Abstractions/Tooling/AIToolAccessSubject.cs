using CrestApps.Core.AI.Models;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// The tool the <see cref="IAIToolAccessGate"/> decides about: which tool it is, the rule that says who may call it,
/// what it does and whether each call needs a person's approval. Every tool registry entry carries one (see
/// <see cref="ToolRegistryEntry.AccessSubject"/>); an entry without one is neither offered nor called.
/// </summary>
public sealed class AIToolAccessSubject
{
    private AIToolAccessSubject(
        AIToolAccessSubjectType type,
        string name,
        string sourceId,
        AIToolAccessRule rule,
        AIToolKind kind,
        bool requiresApproval,
        AIToolDefinitionEntry definition,
        bool requiresApprovalExplicitly = false)
    {
        Type = type;
        Name = name;
        SourceId = sourceId;
        Rule = rule;
        Kind = kind;
        RequiresApproval = requiresApproval;
        ApprovalFloor = requiresApproval && requiresApprovalExplicitly ? ToolApprovalMode.EveryCall : null;
        Definition = definition;
        Key = string.IsNullOrEmpty(sourceId)
            ? $"{type}:{name}"
            : $"{type}:{sourceId}:{name}";
    }

    /// <summary>
    /// Gets where the tool comes from.
    /// </summary>
    public AIToolAccessSubjectType Type { get; }

    /// <summary>
    /// Gets the name of the tool: the registered name of a tool registered in code, otherwise the function name the
    /// model sees.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets what the tool comes from when its name alone does not say: the id of the tool instance, of the MCP or A2A
    /// connection, or of the agent profile. It is <see langword="null"/> for a tool registered in code.
    /// </summary>
    public string SourceId { get; }

    /// <summary>
    /// Gets a key that identifies the tool among all the tools of every source, built from <see cref="Type"/>,
    /// <see cref="SourceId"/> and <see cref="Name"/>. The gate caches its offer decisions under it.
    /// </summary>
    public string Key { get; }

    /// <summary>
    /// Gets the rule that says who may call the tool, or <see langword="null"/> when it declares none. A tool without a
    /// rule is never offered and never called.
    /// </summary>
    public AIToolAccessRule Rule { get; }

    /// <summary>
    /// Gets what the tool does to the application's data and to the outside world.
    /// </summary>
    public AIToolKind Kind { get; }

    /// <summary>
    /// Gets a value indicating whether a person must approve each call of the tool.
    /// </summary>
    public bool RequiresApproval { get; }

    /// <summary>
    /// Gets the least strict approval the tool allows, or <see langword="null"/> when it has none: a tool whose approval
    /// was asked for explicitly (an explicit <c>.RequireApproval()</c>, or an administrator's "always ask" on a tool
    /// instance, an MCP or A2A connection, or one remote tool) has <see cref="ToolApprovalMode.EveryCall"/>, which no
    /// approval policy lowers. A tool that requires an approval only because of its <see cref="Kind"/> has none. A tool
    /// registry entry carries it as <see cref="ToolRegistryEntry.ApprovalFloor"/>.
    /// </summary>
    public ToolApprovalMode? ApprovalFloor { get; }

    /// <summary>
    /// Gets the registration of a tool registered in code, or <see langword="null"/> for a tool from another source.
    /// </summary>
    public AIToolDefinitionEntry Definition { get; }

    /// <summary>
    /// Creates the subject of a tool registered in code: its rule, kind and approval are the ones its registration
    /// declares.
    /// </summary>
    /// <param name="definition">The registration of the tool.</param>
    /// <returns>The subject.</returns>
    public static AIToolAccessSubject ForDefinition(AIToolDefinitionEntry definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        return new AIToolAccessSubject(
            AIToolAccessSubjectType.CodeTool,
            definition.Name,
            null,
            definition.AccessRule,
            definition.Kind,
            definition.RequiresApproval,
            definition,
            definition.RequiresApprovalExplicit == true);
    }

    /// <summary>
    /// Creates the subject of a tool instance from the instance's own access rules held to what its source requires (see
    /// <see cref="AIToolInstanceEffectiveAccess"/>): who may call it, its kind and whether each call needs an approval.
    /// An instance saved without rules needs its default permission and is of the kind its source requires at least.
    /// </summary>
    /// <param name="instance">The tool instance.</param>
    /// <param name="functionName">The function name the model sees for the instance.</param>
    /// <param name="sourceAccess">What the instance's source requires, or <see langword="null"/> for a source that declares nothing.</param>
    /// <returns>The subject.</returns>
    public static AIToolAccessSubject ForToolInstance(AIToolInstance instance, string functionName, AIToolInstanceSourceAccess sourceAccess = null)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentException.ThrowIfNullOrEmpty(functionName);

        var access = AIToolInstanceEffectiveAccess.Resolve(instance, sourceAccess);

        return new AIToolAccessSubject(
            AIToolAccessSubjectType.ToolInstance,
            functionName,
            instance.ItemId ?? instance.Name,
            access.Rule,
            access.Kind,
            access.RequiresApproval,
            null,
            access.RequiresApprovalExplicitly);
    }

    /// <summary>
    /// Creates the subject of a tool of a remote MCP server from the connection's access settings and the tool's own
    /// override (see <see cref="AIToolConnectionAccessSettings.Resolve"/>). A connection saved without settings needs its
    /// default permission, is <see cref="AIToolKind.External"/> and needs an approval.
    /// </summary>
    /// <param name="connectionId">The id of the MCP connection.</param>
    /// <param name="toolName">The name of the tool on the remote server.</param>
    /// <param name="connectionSettings">The connection's access settings, or <see langword="null"/>.</param>
    /// <param name="toolSettings">The settings that override the connection's for this tool, or <see langword="null"/>.</param>
    /// <param name="connectionName">The name of the connection, for the default permission, or <see langword="null"/>.</param>
    /// <returns>The subject.</returns>
    public static AIToolAccessSubject ForMcpTool(
        string connectionId,
        string toolName,
        AIToolConnectionAccessSettings connectionSettings = null,
        AIToolConnectionAccessSettings toolSettings = null,
        string connectionName = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionId);
        ArgumentException.ThrowIfNullOrEmpty(toolName);

        var (rule, kind, requiresApproval) = AIToolConnectionAccessSettings.Resolve(
            connectionSettings,
            toolSettings,
            new AIToolAccessResource(AIToolAccessResourceType.McpConnection, connectionId, connectionName));

        return new AIToolAccessSubject(
            AIToolAccessSubjectType.McpTool,
            toolName,
            connectionId,
            rule,
            kind,
            requiresApproval,
            null,
            connectionSettings?.RequiresApproval == true || toolSettings?.RequiresApproval == true);
    }

    /// <summary>
    /// Creates the subject of a skill of a remote agent reached through an A2A connection, from the connection's access
    /// settings. A connection saved without settings needs its default permission, is <see cref="AIToolKind.External"/>
    /// and needs an approval.
    /// </summary>
    /// <param name="connectionId">The id of the A2A connection.</param>
    /// <param name="skillName">The function name the model sees for the skill.</param>
    /// <param name="connectionSettings">The connection's access settings, or <see langword="null"/>.</param>
    /// <param name="connectionName">The name of the connection, for the default permission, or <see langword="null"/>.</param>
    /// <returns>The subject.</returns>
    public static AIToolAccessSubject ForA2AAgent(
        string connectionId,
        string skillName,
        AIToolConnectionAccessSettings connectionSettings = null,
        string connectionName = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionId);
        ArgumentException.ThrowIfNullOrEmpty(skillName);

        var (rule, kind, requiresApproval) = AIToolConnectionAccessSettings.Resolve(
            connectionSettings,
            null,
            new AIToolAccessResource(AIToolAccessResourceType.A2AConnection, connectionId, connectionName));

        return new AIToolAccessSubject(
            AIToolAccessSubjectType.A2AAgent,
            skillName,
            connectionId,
            rule,
            kind,
            requiresApproval,
            null,
            connectionSettings?.RequiresApproval == true);
    }

    /// <summary>
    /// Creates the subject of an agent profile offered as a tool, from the profile's <see cref="AIAgentAccessMetadata"/>.
    /// A profile saved without it needs its default permission. An agent is <see cref="AIToolKind.External"/>: it runs
    /// its own tools, which can reach anything; it needs no approval of its own, because each of its tools is approved
    /// and checked for the same caller when the agent calls it.
    /// </summary>
    /// <param name="agent">The agent profile.</param>
    /// <returns>The subject.</returns>
    public static AIToolAccessSubject ForAgentProfile(AIProfile agent)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentException.ThrowIfNullOrEmpty(agent.Name);

        if (!agent.TryGet<AIAgentAccessMetadata>(out var access))
        {
            access = new AIAgentAccessMetadata();
        }

        return new AIToolAccessSubject(
            AIToolAccessSubjectType.AgentProfile,
            agent.Name,
            agent.ItemId,
            access.ToAccessRule(new AIToolAccessResource(AIToolAccessResourceType.AgentProfile, agent.ItemId, agent.Name)),
            AIToolKind.External,
            false,
            null);
    }

    /// <summary>
    /// Creates the subject of a tool the client runs itself, such as an AG-UI frontend tool or a WebMCP page tool. It is
    /// <see cref="AIToolAccessRule.AnonymousSafe"/>: the client that declared the tool is the one that runs it, in its
    /// own browser or application, with its own rights.
    /// </summary>
    /// <param name="name">The function name of the tool.</param>
    /// <param name="sourceId">What the tool comes from, such as <c>client</c> or <c>webmcp</c>.</param>
    /// <param name="requiresApproval">Whether a person must approve each call.</param>
    /// <returns>The subject.</returns>
    public static AIToolAccessSubject ForClientTool(string name, string sourceId, bool requiresApproval = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        return new AIToolAccessSubject(
            AIToolAccessSubjectType.ClientTool,
            name,
            sourceId,
            AIToolAccessRule.AnonymousSafe,
            AIToolKind.Unspecified,
            requiresApproval,
            null);
    }

    /// <summary>
    /// Creates the subject of a function bound to the caller's own session, such as the one that updates the state an
    /// AG-UI client shares with the model. It is <see cref="AIToolAccessRule.AnonymousSafe"/>: it acts only on the
    /// session of the request it is added to.
    /// </summary>
    /// <param name="name">The function name.</param>
    /// <returns>The subject.</returns>
    public static AIToolAccessSubject ForSessionFunction(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        return new AIToolAccessSubject(
            AIToolAccessSubjectType.SessionFunction,
            name,
            null,
            AIToolAccessRule.AnonymousSafe,
            AIToolKind.Unspecified,
            false,
            null);
    }

    /// <summary>
    /// Creates the subject of a tool from a source this type has no factory for, such as one a host adds.
    /// </summary>
    /// <param name="type">Where the tool comes from.</param>
    /// <param name="name">The function name of the tool.</param>
    /// <param name="sourceId">What the tool comes from when its name alone does not say, or <see langword="null"/>.</param>
    /// <param name="rule">The rule that says who may call the tool, or <see langword="null"/> when it has none.</param>
    /// <param name="kind">What the tool does.</param>
    /// <param name="requiresApproval">Whether a person must approve each call.</param>
    /// <returns>The subject.</returns>
    public static AIToolAccessSubject Create(
        AIToolAccessSubjectType type,
        string name,
        string sourceId,
        AIToolAccessRule rule,
        AIToolKind kind = AIToolKind.Unspecified,
        bool requiresApproval = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        return new AIToolAccessSubject(type, name, sourceId, rule, kind, requiresApproval, null);
    }
}
