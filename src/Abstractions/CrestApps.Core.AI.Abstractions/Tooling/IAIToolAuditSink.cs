namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Receives an <see cref="AIToolAuditRecord"/> for every call of a tool that writes, deletes, reaches outside the
/// application or touches security (<see cref="AIToolKind.Write"/>, <see cref="AIToolKind.Destructive"/>,
/// <see cref="AIToolKind.External"/>, <see cref="AIToolKind.Security"/>), for every call the access gate refuses,
/// and once per request for the tools the gate does not offer.
/// </summary>
/// <remarks>
/// The default writes each record to the log at <c>Information</c>. An application that keeps an audit trail replaces
/// it. A sink that throws does not stop the call; the failure is logged.
/// </remarks>
public interface IAIToolAuditSink
{
    /// <summary>
    /// Records an entry.
    /// </summary>
    /// <param name="record">The entry.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the entry is recorded.</returns>
    Task RecordAsync(AIToolAuditRecord record, CancellationToken cancellationToken = default);
}
