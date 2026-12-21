using CrestApps.Core.AI.Models;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// A tool call a person rejected, or did not answer, when a paused turn resumed.
/// </summary>
/// <param name="ToolName">The name of the tool.</param>
/// <param name="CallId">The id the model gave the call.</param>
/// <param name="Arguments">The arguments of the call.</param>
/// <param name="Reason"><see cref="Rejected"/> or <see cref="NotAnswered"/>.</param>
/// <param name="SubjectType">What the tool is, or <see langword="null"/> when it was not kept with the call.</param>
/// <param name="Kind">What the tool does, or <see langword="null"/> when it was not kept with the call.</param>
internal sealed record AIToolApprovalDenial(
    string ToolName,
    string CallId,
    AIFunctionArguments Arguments,
    string Reason,
    AIToolAccessSubjectType? SubjectType = null,
    AIToolKind? Kind = null)
{
    /// <summary>
    /// The reason of a call a person rejected.
    /// </summary>
    public const string Rejected = "rejected";

    /// <summary>
    /// The reason of a call nobody answered.
    /// </summary>
    public const string NotAnswered = "not_answered";

    /// <summary>
    /// Creates the denial of a call kept with a paused turn.
    /// </summary>
    /// <param name="call">The call.</param>
    /// <param name="arguments">The arguments of the call, as stored.</param>
    /// <param name="wasAnswered">Whether a person answered the request.</param>
    /// <returns>The denial.</returns>
    public static AIToolApprovalDenial Create(ChatTurnToolCall call, IDictionary<string, object> arguments, bool wasAnswered)
        => Create(call.Name, call.CallId, arguments, wasAnswered) with { SubjectType = call.ToolType, Kind = call.ToolKind };

    /// <summary>
    /// Creates the denial of a call.
    /// </summary>
    /// <param name="toolName">The name of the tool.</param>
    /// <param name="callId">The id of the call.</param>
    /// <param name="arguments">The arguments of the call, as stored.</param>
    /// <param name="wasAnswered">Whether a person answered the request.</param>
    /// <returns>The denial.</returns>
    public static AIToolApprovalDenial Create(string toolName, string callId, IDictionary<string, object> arguments, bool wasAnswered)
        => new(toolName, callId, arguments is null ? null : new AIFunctionArguments(arguments), wasAnswered ? Rejected : NotAnswered);
}
