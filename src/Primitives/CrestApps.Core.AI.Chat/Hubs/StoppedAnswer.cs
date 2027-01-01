using CrestApps.Core.AI.Models;

namespace CrestApps.Core.AI.Chat.Hubs;

/// <summary>
/// Decides what is kept of an answer that was stopped: by the user, or because its page was gone for too long.
/// </summary>
internal static class StoppedAnswer
{
    /// <summary>
    /// The longest the check of a stopped answer takes. The user moved on already, and the next message can wait for it.
    /// An answer that was not checked by then is not saved.
    /// </summary>
    public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The result the model gets for a call that was running when the answer was stopped.
    /// </summary>
    public const string InterruptedResult = "The answer was stopped before this call returned. It may have run in part: check what it did before you make it again.";

    /// <summary>
    /// Creates the tool activity of a stopped answer: the calls that have a result as they are, and the others marked as
    /// stopped, so none is left waiting and the turn cannot be resumed. A call that may have run says so in its result.
    /// </summary>
    /// <param name="toolCalls">The tool calls of the turn, or <see langword="null"/>.</param>
    /// <returns>The tool activity, or <see langword="null"/> when the turn made no tool call.</returns>
    public static ChatTurnToolActivity CreateToolActivity(IReadOnlyList<ChatTurnToolCall> toolCalls)
    {
        if (toolCalls is not { Count: > 0 })
        {
            return null;
        }

        // A copy: the run still reads its own calls to decide whether an approval can be asked for again.
        var activity = ChatTurnResume.Copy(new ChatTurnToolActivity
        {
            ToolCalls = toolCalls.ToList(),
        });

        foreach (var toolCall in activity.ToolCalls)
        {
            if (toolCall.Status is ChatTurnToolCallStatus.Completed or ChatTurnToolCallStatus.Rejected or ChatTurnToolCallStatus.Failed)
            {
                continue;
            }

            Stop(toolCall);
        }

        return activity;
    }

    /// <summary>
    /// Marks a call that has no result as stopped, so it cannot be resumed. A call that may have run says so in its result.
    /// </summary>
    /// <param name="toolCall">The tool call.</param>
    public static void Stop(ChatTurnToolCall toolCall)
    {
        toolCall.Status = ChatTurnToolCallStatus.Stopped;

        // A call that waited for a person, or for another call of its round that did, never ran.
        if (toolCall.ApprovalRequestId is null && !toolCall.NeedsNoApproval)
        {
            toolCall.Result = InterruptedResult;
        }
    }

    /// <summary>
    /// Checks whether a stopped answer has anything the next turn should know: text, or a call that ran or may have.
    /// </summary>
    /// <param name="text">The text that streamed.</param>
    /// <param name="toolActivity">The tool activity, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when the answer is to be saved; otherwise, <see langword="false"/>.</returns>
    public static bool IsWorthSaving(string text, ChatTurnToolActivity toolActivity)
    {
        return !string.IsNullOrEmpty(text) ||
            toolActivity?.ToolCalls.Any(toolCall =>
                toolCall.Status is ChatTurnToolCallStatus.Completed or ChatTurnToolCallStatus.Failed ||
                (toolCall.Status == ChatTurnToolCallStatus.Stopped && toolCall.Result is not null)) == true;
    }
}
