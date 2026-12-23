using CrestApps.Core.AI.Models;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Marks the results of tool calls that failed, so whatever shows or stores a call can tell it from one that worked
/// (see <see cref="ChatTurnToolCallStatus.Failed"/>). The model reads the reason in the result's text either way.
/// </summary>
/// <remarks>
/// A tool that threw has <see cref="FunctionResultContent.Exception"/> set. A call to a tool the request does not offer,
/// a call the access gate refused, and a tool that handed its error back as its result have none, so the tool-calling
/// loop that makes such a result marks it here. The exception is not set for them: Microsoft.Extensions.AI ends a run
/// after a few rounds in a row with an exception, and the Anthropic client sends the model an error because of it.
/// </remarks>
public static class ToolCallFailures
{
    /// <summary>
    /// The key of the additional property that marks the result of a call that failed.
    /// </summary>
    public const string FailedProperty = "crestapps.tool_call_failed";

    /// <summary>
    /// Marks a tool result as the result of a call that failed. What the model is sent does not change.
    /// </summary>
    /// <param name="result">The tool result.</param>
    /// <returns>The same result, for chaining.</returns>
    public static FunctionResultContent Mark(FunctionResultContent result)
    {
        ArgumentNullException.ThrowIfNull(result);

        result.AdditionalProperties ??= [];
        result.AdditionalProperties[FailedProperty] = true;

        return result;
    }

    /// <summary>
    /// Determines whether a tool result is the result of a call that failed: it is marked, or its tool threw.
    /// </summary>
    /// <param name="result">The tool result.</param>
    /// <returns><see langword="true"/> when the call failed.</returns>
    public static bool IsFailure(FunctionResultContent result)
    {
        ArgumentNullException.ThrowIfNull(result);

        return result.Exception is not null ||
            (result.AdditionalProperties?.TryGetValue(FailedProperty, out var failed) == true && failed is true);
    }
}
