namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// One change to who may use an AI tool, for the <see cref="IAIToolAccessChangeSink"/>: a remote tool's description
/// accepted or revoked, a rule edited, a key or a switch that lets callers in changed.
/// </summary>
/// <remarks>
/// Changes are recorded by what they are about (<see cref="ResourceType"/> and <see cref="ResourceId"/>), who made them
/// (<see cref="ChangedBy"/> and <see cref="ChangedById"/>) and what they were before and after, as short text that
/// holds no secrets.
/// </remarks>
public sealed class AIToolAccessChangeRecord
{
    /// <summary>
    /// Gets or sets what the change is about, such as <see cref="AIToolAccessChangeTypes.McpToolPin"/>.
    /// </summary>
    public string ResourceType { get; set; }

    /// <summary>
    /// Gets or sets the id of the record changed, such as the MCP connection's id.
    /// </summary>
    public string ResourceId { get; set; }

    /// <summary>
    /// Gets or sets the name of the thing changed, such as the remote tool's name, or <see langword="null"/>.
    /// </summary>
    public string ResourceName { get; set; }

    /// <summary>
    /// Gets or sets the setting of the record that changed, such as its access rule or the roles of a key, or
    /// <see langword="null"/> when the change is about the record as a whole.
    /// </summary>
    public string Setting { get; set; }

    /// <summary>
    /// Gets or sets what was done, such as <see cref="AIToolAccessChangeTypes.Accepted"/>.
    /// </summary>
    public string Change { get; set; }

    /// <summary>
    /// Gets or sets the identity name of whoever made the change, or <see langword="null"/> when nobody is named.
    /// </summary>
    public string ChangedBy { get; set; }

    /// <summary>
    /// Gets or sets the stable id (the name identifier claim) of whoever made the change, or <see langword="null"/>.
    /// </summary>
    public string ChangedById { get; set; }

    /// <summary>
    /// Gets or sets a short description of the value before the change, or <see langword="null"/>.
    /// </summary>
    public string Before { get; set; }

    /// <summary>
    /// Gets or sets a short description of the value after the change, or <see langword="null"/>.
    /// </summary>
    public string After { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the change lets more callers use the tool than before.
    /// </summary>
    public bool Loosened { get; set; }

    /// <summary>
    /// Gets or sets the trace id of the request that made the change, or <see langword="null"/>.
    /// </summary>
    public string TraceId { get; set; }
}
