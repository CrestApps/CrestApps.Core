namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// What became of a tool call or offer that an <see cref="IAIToolAuditSink"/> records.
/// </summary>
public enum AIToolAuditOutcome
{
    /// <summary>
    /// The tool ran and did not report a failure.
    /// </summary>
    Succeeded,

    /// <summary>
    /// The tool ran and failed: it threw, or it reported its failure as its result.
    /// </summary>
    Failed,

    /// <summary>
    /// The call was refused before the tool ran, because the caller may not make it or its access could not be checked.
    /// </summary>
    Denied,

    /// <summary>
    /// The tools were not offered to the caller. One record names all the tools left out of one request.
    /// </summary>
    NotOffered,
}
