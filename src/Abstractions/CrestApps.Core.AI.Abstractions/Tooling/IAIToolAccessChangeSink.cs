namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Receives an <see cref="AIToolAccessChangeRecord"/> for each change to who may use an AI tool. The framework records
/// the MCP tool descriptions accepted and revoked; an application records the rules, keys and switches it edits.
/// </summary>
/// <remarks>
/// The default writes each record to the log at <c>Information</c>. An application that keeps an audit trail replaces
/// it. A sink that throws does not undo the change; the failure is logged.
/// </remarks>
public interface IAIToolAccessChangeSink
{
    /// <summary>
    /// Records a change.
    /// </summary>
    /// <param name="record">The change.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes when the change is recorded.</returns>
    Task RecordAsync(AIToolAccessChangeRecord record, CancellationToken cancellationToken = default);
}
