namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Who may call a tool instance, what it does and where it is exposed, stored in the instance's
/// <see cref="ExtensibleEntity.Properties"/> (with <c>Put</c> and <c>TryGet</c>). An instance saved
/// without it reads as the defaults: the instance's default permission, the kind its source requires at least, the
/// approval that kind needs, and exposed neither to MCP clients nor to WebMCP. See
/// <see cref="AIToolInstanceEffectiveAccess"/> for the values that apply.
/// </summary>
public sealed class AIToolInstanceAccessMetadata : AIToolCallerSettings
{
    /// <summary>
    /// Gets or sets what the instance does. The kind that applies is the higher of this and the kind the instance's source
    /// requires at least (see <see cref="AIToolInstanceSourceAccess"/>), so a person can raise it but never lower it.
    /// </summary>
    public AIToolKind Kind { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether each call needs a person's approval even when the kind does not ask for
    /// one. It can only add an approval: a kind that needs one keeps it.
    /// </summary>
    public bool RequiresApproval { get; set; }
}
