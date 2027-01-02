using System.Text.Json;
using CrestApps.Core.AI.Chat.Models;
using CrestApps.Core.AI.Models;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Chat.Hubs;

/// <summary>
/// Makes the pages a chat's history is loaded in. A page holds whole turns where it can, and leaves out the input and
/// the result of the tool calls the person is not likely to open, which the client asks for when they do.
/// </summary>
internal static class ChatHistoryPageBuilder
{
    /// <summary>
    /// The number of characters after which a page takes no further turn.
    /// </summary>
    internal const int MaxPageLength = 128 * 1024;

    /// <summary>
    /// The number of characters of tool input and results the newest turn keeps.
    /// </summary>
    internal const int MaxNewestTurnDetailsLength = 32 * 1024;

    // Details up to this length are sent: asking for them would cost about as much.
    private const int MaxShortDetailsLength = 500;

    // The longest argument that is kept when the others are left out, and how many are: a card's title can name one.
    private const int MaxKeptArgumentLength = 200;
    private const int MaxKeptArguments = 10;

    /// <summary>
    /// Gets how many prompts to read for a page: enough to go back to the start of a turn, and one more that tells
    /// whether there are earlier ones.
    /// </summary>
    /// <param name="messageCount">The number of messages the page is to hold.</param>
    /// <returns>The number of prompts to read.</returns>
    public static int GetReadCount(int messageCount)
    {
        return (messageCount * 2) + 1;
    }

    /// <summary>
    /// Makes a page of the last prompts of a list.
    /// </summary>
    /// <param name="prompts">The prompts that were read for the page, oldest first; see <see cref="GetReadCount"/>.</param>
    /// <param name="messageCount">The number of messages the page is to hold.</param>
    /// <param name="isNewest">Whether the page ends with the session's newest message.</param>
    /// <param name="createMessage">Creates the message a client is sent for a prompt.</param>
    /// <returns>The page, without its session.</returns>
    public static AIChatSessionMessagePage Build(
        IReadOnlyList<AIChatSessionPrompt> prompts,
        int messageCount,
        bool isNewest,
        Func<AIChatSessionPrompt, AIChatResponseMessageDetailed> createMessage)
    {
        var start = FindStart(prompts, messageCount);
        var messages = prompts.Skip(start).Select(createMessage).ToArray();

        LeaveOutDetails(messages, isNewest);

        var firstMessage = FindFirstMessageWithinLength(messages);

        return new AIChatSessionMessagePage
        {
            Messages = messages[firstMessage..],
            HasEarlierMessages = start + firstMessage > 0,
        };
    }

    /// <summary>
    /// Creates the message a client is sent for a prompt, with everything its tool calls hold.
    /// </summary>
    /// <param name="prompt">The prompt.</param>
    /// <returns>The message.</returns>
    public static AIChatResponseMessageDetailed CreateMessage(AIChatSessionPrompt prompt)
    {
        return new AIChatResponseMessageDetailed
        {
            Id = prompt.ItemId,
            Role = prompt.Role.Value,
            IsGeneratedPrompt = prompt.IsGeneratedPrompt,
            IsStopped = prompt.IsStopped,
            Title = prompt.Title,
            Content = prompt.Content,
            UserRating = prompt.UserRating,
            References = prompt.References,
            Appearance = prompt.TryGet<AssistantMessageAppearance>(out var appearance) ? appearance : null,
            ToolCalls = prompt.TryGet<ChatTurnToolActivity>(out var toolActivity) && toolActivity.ToolCalls.Count > 0
                ? toolActivity.ToolCalls
                : null,
            ContinuesOnNextPage = toolActivity?.ContinuesOnNextPage == true,
        };
    }

    /// <summary>
    /// Finds where a page starts: at the user message that started the turn, when it was read, so a tool call that waited
    /// for an approval stays with the message that answered it.
    /// </summary>
    /// <param name="prompts">The prompts that were read for the page.</param>
    /// <param name="messageCount">The number of messages the page is to hold.</param>
    /// <returns>The index of the page's first prompt.</returns>
    private static int FindStart(IReadOnlyList<AIChatSessionPrompt> prompts, int messageCount)
    {
        var isRestOfSession = prompts.Count < GetReadCount(messageCount);

        // The first prompt of a full read is the one that tells there are earlier ones, and is not part of the page.
        var lowest = isRestOfSession ? 0 : 1;
        var start = Math.Max(0, prompts.Count - messageCount);
        var turnStart = start;

        while (turnStart > lowest && prompts[turnStart].Role != ChatRole.User)
        {
            turnStart--;
        }

        return turnStart == 0 || prompts[turnStart].Role == ChatRole.User
            ? turnStart
            : start;
    }

    /// <summary>
    /// Leaves the input and the result out of the finished tool calls, except for those of the newest turn that fit,
    /// newest first: those are the cards the person is most likely to open.
    /// </summary>
    /// <param name="messages">The messages of the page.</param>
    /// <param name="isNewest">Whether the page ends with the session's newest message.</param>
    private static void LeaveOutDetails(AIChatResponseMessageDetailed[] messages, bool isNewest)
    {
        var remainingLength = isNewest ? MaxNewestTurnDetailsLength : 0;

        for (var i = messages.Length - 1; i >= 0; i--)
        {
            var message = messages[i];

            if (message.Role == ChatRole.User.Value)
            {
                remainingLength = 0;
            }

            if (message.ToolCalls is null)
            {
                continue;
            }

            var toolCalls = message.ToolCalls.ToArray();
            var toolCallsWithoutDetails = new List<string>();

            for (var j = toolCalls.Length - 1; j >= 0; j--)
            {
                var toolCall = toolCalls[j];

                if (!CanLeaveOutDetails(toolCall))
                {
                    continue;
                }

                var detailsLength = GetDetailsLength(toolCall);

                if (detailsLength <= remainingLength)
                {
                    remainingLength -= detailsLength;

                    continue;
                }

                // Once one does not fit, the older ones are left out as well.
                remainingLength = 0;
                toolCalls[j] = CopyWithoutDetails(toolCall);
                toolCallsWithoutDetails.Add(toolCall.CallId);
            }

            if (toolCallsWithoutDetails.Count > 0)
            {
                message.ToolCalls = toolCalls;
                message.ToolCallsWithoutDetails = toolCallsWithoutDetails;
            }
        }
    }

    /// <summary>
    /// Finds the first message of the turns that fit in a page. The newest turn always does.
    /// </summary>
    /// <param name="messages">The messages, without the details that are left out.</param>
    /// <returns>The index of the first message.</returns>
    private static int FindFirstMessageWithinLength(AIChatResponseMessageDetailed[] messages)
    {
        var firstMessage = messages.Length;
        var length = 0;

        for (var i = messages.Length - 1; i >= 0; i--)
        {
            length += (messages[i].Content?.Length ?? 0) + (messages[i].ToolCalls?.Sum(GetSentLength) ?? 0);

            if (length > MaxPageLength && firstMessage < messages.Length)
            {
                break;
            }

            if (i == 0 || messages[i].Role == ChatRole.User.Value)
            {
                firstMessage = i;
            }
        }

        return firstMessage;
    }

    /// <summary>
    /// Checks whether a tool call can be sent without its details. One that waits cannot: the person reads what they
    /// approve, and the client runs its own calls. Short details are not worth asking for later.
    /// </summary>
    /// <param name="toolCall">The tool call.</param>
    /// <returns><see langword="true"/> when the details can be left out; otherwise, <see langword="false"/>.</returns>
    private static bool CanLeaveOutDetails(ChatTurnToolCall toolCall)
    {
        if (toolCall.Status is ChatTurnToolCallStatus.AwaitingApproval or ChatTurnToolCallStatus.AwaitingClient)
        {
            return false;
        }

        // The reason of a rejected call is kept, so only its input can be left out.
        var length = toolCall.Status == ChatTurnToolCallStatus.Rejected
            ? toolCall.Arguments?.Length ?? 0
            : GetDetailsLength(toolCall);

        return length > MaxShortDetailsLength;
    }

    /// <summary>
    /// Gets the length of a tool call's input and result.
    /// </summary>
    /// <param name="toolCall">The tool call.</param>
    /// <returns>The number of characters.</returns>
    private static int GetDetailsLength(ChatTurnToolCall toolCall)
    {
        return (toolCall.Arguments?.Length ?? 0) + (toolCall.Result?.Length ?? 0);
    }

    /// <summary>
    /// Gets the length of everything a page holds of a tool call: its input and result, and the sentence and lines the
    /// person was asked with, which are never left out.
    /// </summary>
    /// <param name="toolCall">The tool call.</param>
    /// <returns>The number of characters.</returns>
    private static int GetSentLength(ChatTurnToolCall toolCall)
    {
        return GetDetailsLength(toolCall) + (toolCall.ApprovalSummary?.Length ?? 0);
    }

    /// <summary>
    /// Copies a tool call without its result and its long arguments. The prompt keeps the call it was stored with.
    /// </summary>
    /// <param name="toolCall">The tool call.</param>
    /// <returns>The copy.</returns>
    private static ChatTurnToolCall CopyWithoutDetails(ChatTurnToolCall toolCall)
    {
        return new ChatTurnToolCall
        {
            CallId = toolCall.CallId,
            Name = toolCall.Name,
            DisplayText = toolCall.DisplayText,
            Arguments = GetShortArguments(toolCall.Arguments),
            ApprovalSummary = toolCall.ApprovalSummary,
            Result = toolCall.Status == ChatTurnToolCallStatus.Rejected
                ? toolCall.Result
                : null,
            Status = toolCall.Status,
            ApprovalRequestId = toolCall.ApprovalRequestId,
            NeedsNoApproval = toolCall.NeedsNoApproval,
            AgentName = toolCall.AgentName,
            AgentDisplayText = toolCall.AgentDisplayText,
            AgentCallId = toolCall.AgentCallId,
        };
    }

    /// <summary>
    /// Gets the short values of a call's arguments. A card's title can name one, such as the field a page tool filled in.
    /// </summary>
    /// <param name="arguments">The arguments, as a JSON object.</param>
    /// <returns>A JSON object with the short values, or <see langword="null"/> when there are none.</returns>
    private static string GetShortArguments(string arguments)
    {
        if (string.IsNullOrEmpty(arguments))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(arguments);

            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var shortArguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

            foreach (var argument in document.RootElement.EnumerateObject())
            {
                if (shortArguments.Count == MaxKeptArguments)
                {
                    break;
                }

                if (argument.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array) && argument.Value.GetRawText().Length <= MaxKeptArgumentLength)
                {
                    shortArguments[argument.Name] = argument.Value;
                }
            }

            return shortArguments.Count > 0
                ? JsonSerializer.Serialize(shortArguments)
                : null;
        }
        catch (JsonException)
        {
            // What a model wrote as arguments is not always JSON. The card then shows the tool's title alone.
            return null;
        }
    }
}
