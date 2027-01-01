using CrestApps.Core.AI.Tooling;

namespace CrestApps.Core.AI.Models;

/// <summary>
/// Where a tool call of an assistant message stands.
/// </summary>
public enum ChatTurnToolCallStatus
{
    /// <summary>
    /// The model asked for the call and it has no result yet.
    /// </summary>
    Requested,

    /// <summary>
    /// The call ran and has a result.
    /// </summary>
    Completed,

    /// <summary>
    /// The call waits for a person to approve it.
    /// </summary>
    AwaitingApproval,

    /// <summary>
    /// The call was approved, and the run that resumed made it. A person approved it, or, for a call that needs no
    /// approval of its own (see <see cref="ChatTurnToolCall.NeedsNoApproval"/>), the run that resumed did; such a call
    /// is rejected instead of made when its tool requires an approval by the time the run resumes.
    /// </summary>
    Approved,

    /// <summary>
    /// A person rejected the call, and it did not run.
    /// </summary>
    Rejected,

    /// <summary>
    /// The call is to a tool the client runs, and waits for the client's result.
    /// </summary>
    AwaitingClient,

    /// <summary>
    /// The user stopped the turn before the call had a result, or the personal data of the conversation was redacted
    /// while the call waited, and it is not resumed. When the call can have run in part,
    /// <see cref="ChatTurnToolCall.Result"/> tells the model so; a call that waited for an approval has no result.
    /// </summary>
    Stopped,

    /// <summary>
    /// The call has a result, and the result says that it failed: its tool is not one the request offers, the access
    /// gate refused the call, or the tool threw or reported a failure (see <see cref="ToolCallFailures"/>).
    /// </summary>
    Failed,
}
