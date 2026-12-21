namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Who let an audited tool call run, or decided against it, in an <see cref="AIToolAuditRecord"/>.
/// </summary>
public enum AIToolApproval
{
    /// <summary>
    /// Not known: the record was made where the approval cannot be seen, such as an offer.
    /// </summary>
    Unknown,

    /// <summary>
    /// The tool needs no approval: the access gate's decision alone let the call run.
    /// </summary>
    NotRequired,

    /// <summary>
    /// A person answered the approval request: <see cref="AIToolAuditRecord.Approver"/> names who.
    /// </summary>
    Person,

    /// <summary>
    /// A policy answered instead of a person: the profile's tool approval policy, an MCP connection's automatic
    /// approval, or a host that approves every call (such as a Copilot session that allows all tools).
    /// </summary>
    Policy,
}
