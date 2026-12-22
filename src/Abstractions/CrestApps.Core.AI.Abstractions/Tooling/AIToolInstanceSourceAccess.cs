namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// What a tool instance source requires of every instance made from it: the kind its instances are at least, and whether
/// a person may open them to anyone. A source declares it when it is registered (on <c>AIToolInstanceSourceEntry.Access</c>);
/// a source that declares nothing makes instances that write data and that cannot be opened to anyone.
/// </summary>
public sealed class AIToolInstanceSourceAccess
{
    /// <summary>
    /// Gets or sets the kind every instance of the source is at least. The default is <see cref="AIToolKind.Write"/>.
    /// </summary>
    public AIToolKind MinimumKind { get; set; } = AIToolKind.Write;

    /// <summary>
    /// Gets or sets a function that reads the kind one instance is at least from its settings, such as the HTTP method of
    /// an HTTP request, or <see langword="null"/>. The higher of its answer and <see cref="MinimumKind"/> applies.
    /// </summary>
    public Func<AIToolInstance, AIToolKind> MinimumKindResolver { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a person may let anyone call the source's instances. Even then, an
    /// instance of kind <see cref="AIToolKind.Destructive"/> or <see cref="AIToolKind.Security"/> is never open to anyone.
    /// The default is <see langword="false"/>.
    /// </summary>
    public bool AllowsAnyone { get; set; }

    /// <summary>
    /// Gets the kind an instance of the source is at least.
    /// </summary>
    /// <param name="instance">The instance.</param>
    /// <returns>The kind, never <see cref="AIToolKind.Unspecified"/>.</returns>
    public AIToolKind GetMinimumKind(AIToolInstance instance)
    {
        var kind = MinimumKind;

        if (MinimumKindResolver is not null && instance is not null)
        {
            kind = kind.Max(MinimumKindResolver(instance));
        }

        return kind == AIToolKind.Unspecified ? AIToolKind.Write : kind;
    }

    /// <summary>
    /// Determines whether an instance of the source of the given kind may be open to anyone.
    /// </summary>
    /// <param name="kind">The kind that applies to the instance.</param>
    /// <returns><see langword="true"/> when anyone may call it.</returns>
    public bool IsAnyoneAllowed(AIToolKind kind)
    {
        return AllowsAnyone && kind is not (AIToolKind.Destructive or AIToolKind.Security);
    }
}
