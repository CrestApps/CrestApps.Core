namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// The access rules that apply to one tool instance: its own <see cref="AIToolInstanceAccessMetadata"/> held to what its
/// source requires (<see cref="AIToolInstanceSourceAccess"/>).
/// </summary>
public sealed class AIToolInstanceEffectiveAccess
{
    private AIToolInstanceEffectiveAccess()
    {
    }

    /// <summary>
    /// Gets who may call the instance. An instance set to anyone whose source or kind does not allow it reads as
    /// <see cref="AIToolCallers.Default"/>.
    /// </summary>
    public AIToolCallers Callers { get; private init; }

    /// <summary>
    /// Gets the permission names of <see cref="AIToolCallers.Permissions"/>.
    /// </summary>
    public IReadOnlyList<string> Permissions { get; private init; }

    /// <summary>
    /// Gets the rule the <see cref="IAIToolAccessGate"/> reads.
    /// </summary>
    public AIToolAccessRule Rule { get; private init; }

    /// <summary>
    /// Gets the kind that applies: the higher of the chosen kind and the source's minimum.
    /// </summary>
    public AIToolKind Kind { get; private init; }

    /// <summary>
    /// Gets the kind the source requires at least.
    /// </summary>
    public AIToolKind MinimumKind { get; private init; }

    /// <summary>
    /// Gets a value indicating whether each call needs a person's approval: when the kind asks for one, or the instance does.
    /// </summary>
    public bool RequiresApproval { get; private init; }

    /// <summary>
    /// Gets a value indicating whether the MCP server may expose the instance.
    /// </summary>
    public bool ExposeToMcp { get; private init; }

    /// <summary>
    /// Gets a value indicating whether WebMCP may expose the instance.
    /// </summary>
    public bool ExposeToWebMcp { get; private init; }

    /// <summary>
    /// Gets the record the instance's default permission belongs to.
    /// </summary>
    /// <param name="instance">The instance.</param>
    /// <returns>The record.</returns>
    public static AIToolAccessResource GetResource(AIToolInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);

        return new AIToolAccessResource(AIToolAccessResourceType.ToolInstance, instance.ItemId, instance.Name);
    }

    /// <summary>
    /// Works out the rules that apply to an instance.
    /// </summary>
    /// <param name="instance">The instance.</param>
    /// <param name="sourceAccess">What the instance's source requires, or <see langword="null"/> for a source that declares nothing.</param>
    /// <returns>The rules.</returns>
    public static AIToolInstanceEffectiveAccess Resolve(AIToolInstance instance, AIToolInstanceSourceAccess sourceAccess)
    {
        ArgumentNullException.ThrowIfNull(instance);

        sourceAccess ??= new AIToolInstanceSourceAccess();

        if (!instance.TryGet<AIToolInstanceAccessMetadata>(out var metadata))
        {
            metadata = new AIToolInstanceAccessMetadata();
        }

        var minimumKind = sourceAccess.GetMinimumKind(instance);
        var kind = minimumKind.Max(metadata.Kind);
        var settings = new AIToolCallerSettings
        {
            Callers = metadata.Callers,
            Permissions = [.. metadata.GetPermissionNames()],
        };

        // An instance set to anyone that may not be open to anyone, such as one saved before its source or kind changed,
        // falls back to its default permission rather than to everyone.
        if (settings.Callers == AIToolCallers.Anyone && !sourceAccess.IsAnyoneAllowed(kind))
        {
            settings.Callers = AIToolCallers.Default;
        }

        return new AIToolInstanceEffectiveAccess
        {
            Callers = settings.Callers,
            Permissions = settings.Permissions,
            Rule = settings.ToAccessRule(GetResource(instance)),
            Kind = kind,
            MinimumKind = minimumKind,
            RequiresApproval = metadata.RequiresApproval || kind.RequiresApproval(),
            ExposeToMcp = metadata.ExposeToMcp,
            ExposeToWebMcp = metadata.ExposeToWebMcp,
        };
    }
}
