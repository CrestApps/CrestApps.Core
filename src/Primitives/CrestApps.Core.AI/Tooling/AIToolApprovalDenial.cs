using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// A tool call a person rejected, or did not answer, when a paused turn resumed.
/// </summary>
/// <param name="ToolName">The name of the tool.</param>
/// <param name="CallId">The id the model gave the call.</param>
/// <param name="Arguments">The arguments of the call.</param>
/// <param name="Reason"><see cref="Rejected"/> or <see cref="NotAnswered"/>.</param>
internal sealed record AIToolApprovalDenial(string ToolName, string CallId, AIFunctionArguments Arguments, string Reason)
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
