using CrestApps.Core.AI.Models;

namespace CrestApps.Core.AI.Chat.Hubs;

/// <summary>
/// Decides what is kept of an answer the user stopped.
/// </summary>
internal static class StoppedAnswer
{
    /// <summary>
    /// The longest the check of a stopped answer takes. The user moved on already, and the next message can wait for it.
    /// An answer that was not checked by then is not saved.
    /// </summary>
    public static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Creates the tool activity of a stopped answer: the calls that have a result as they are, and the others marked as
    /// stopped, so none is left waiting and the turn cannot be resumed.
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
            if (toolCall.Status is not (ChatTurnToolCallStatus.Completed or ChatTurnToolCallStatus.Rejected))
            {
                toolCall.Status = ChatTurnToolCallStatus.Stopped;
            }
        }

        return activity;
    }

    /// <summary>
    /// Checks whether a stopped answer has anything the next turn should know: text, or a call that ran.
    /// </summary>
    /// <param name="text">The text that streamed.</param>
    /// <param name="toolActivity">The tool activity, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when the answer is to be saved; otherwise, <see langword="false"/>.</returns>
    public static bool IsWorthSaving(string text, ChatTurnToolActivity toolActivity)
    {
        return !string.IsNullOrEmpty(text) ||
            toolActivity?.ToolCalls.Any(toolCall => toolCall.Status == ChatTurnToolCallStatus.Completed) == true;
    }
}
