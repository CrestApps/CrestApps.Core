namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// The answer to whether a call of a tool may run.
/// </summary>
public sealed class AIToolAccessDecision
{
    private static readonly AIToolAccessDecision _allowed = new(true, null, null);
    private static readonly AIToolAccessDecision _refused = new(false, null, null);

    private AIToolAccessDecision(
        bool isAllowed,
        object record,
        string reason)
    {
        IsAllowed = isAllowed;
        Record = record;
        Reason = reason;
    }

    /// <summary>
    /// Gets a value indicating whether the call may run.
    /// </summary>
    public bool IsAllowed { get; }

    /// <summary>
    /// Gets the record the caller was authorized for, or <see langword="null"/> when there is none. The tool reads it
    /// with <see cref="AIToolAuthorizedRecordExtensions.GetAuthorizedRecord{TRecord}"/>.
    /// </summary>
    public object Record { get; }

    /// <summary>
    /// Gets why the call was refused, or <see langword="null"/> for the standard message.
    /// </summary>
    public string Reason { get; }

    /// <summary>
    /// Allows the call.
    /// </summary>
    /// <param name="record">The record the caller was authorized for, when the check loaded one.</param>
    /// <returns>The decision.</returns>
    public static AIToolAccessDecision Allow(object record = null)
    {
        return record is null
            ? _allowed
            : new AIToolAccessDecision(true, record, null);
    }

    /// <summary>
    /// Refuses the call.
    /// </summary>
    /// <param name="reason">
    /// Why, as a full sentence the model can pass on to the caller. Give the same reason for a record that does not
    /// exist and one the caller may not see, so a refusal never tells which records exist.
    /// </param>
    /// <returns>The decision.</returns>
    public static AIToolAccessDecision Refuse(string reason = null)
    {
        return string.IsNullOrWhiteSpace(reason)
            ? _refused
            : new AIToolAccessDecision(false, null, reason);
    }
}
