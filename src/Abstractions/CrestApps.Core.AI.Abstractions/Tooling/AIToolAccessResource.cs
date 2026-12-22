namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// The record a rule with <see cref="AIToolCallers.Default"/> belongs to: the application turns it into the permission it
/// gives such records by default (see <see cref="IAIToolPermissionResolver.ResolveDefaultAsync"/>).
/// </summary>
public sealed class AIToolAccessResource
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AIToolAccessResource"/> class.
    /// </summary>
    /// <param name="type">What kind of record it is.</param>
    /// <param name="id">The id of the record, or <see langword="null"/> when it has none yet.</param>
    /// <param name="name">The name of the record, such as the technical name of a tool instance or an agent.</param>
    public AIToolAccessResource(AIToolAccessResourceType type, string id, string name)
    {
        Type = type;
        Id = id;
        Name = name;
    }

    /// <summary>
    /// Gets what kind of record it is.
    /// </summary>
    public AIToolAccessResourceType Type { get; }

    /// <summary>
    /// Gets the id of the record.
    /// </summary>
    public string Id { get; }

    /// <summary>
    /// Gets the name of the record.
    /// </summary>
    public string Name { get; }

    /// <inheritdoc />
    public override string ToString() => $"{Type}:{Id ?? Name}";
}
