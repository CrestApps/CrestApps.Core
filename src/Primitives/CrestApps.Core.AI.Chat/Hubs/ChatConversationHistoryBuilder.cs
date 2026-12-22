using System.Text.RegularExpressions;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Tooling;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Chat.Hubs;

/// <summary>
/// Builds the conversation history supplied to chat response handlers.
/// </summary>
internal static partial class ChatConversationHistoryBuilder
{
    /// <summary>
    /// Builds conversation history from chat interaction prompts.
    /// </summary>
    /// <param name="prompts">The stored prompts.</param>
    /// <param name="newPrompt">The newly created prompt.</param>
    /// <returns>The ordered, non-generated conversation history.</returns>
    public static List<ChatMessage> Build(
        IEnumerable<ChatInteractionPrompt> prompts,
        ChatInteractionPrompt newPrompt)
    {
        return Build<ChatInteractionPrompt, ChatInteractionPromptAccessor>(
            prompts,
            newPrompt);
    }

    /// <summary>
    /// Builds conversation history from AI chat session prompts.
    /// </summary>
    /// <param name="prompts">The stored prompts.</param>
    /// <param name="newPrompt">The newly created prompt.</param>
    /// <returns>The ordered, non-generated conversation history.</returns>
    public static List<ChatMessage> Build(
        IEnumerable<AIChatSessionPrompt> prompts,
        AIChatSessionPrompt newPrompt)
    {
        return Build<AIChatSessionPrompt, AIChatSessionPromptAccessor>(
            prompts,
            newPrompt);
    }

    /// <summary>
    /// Builds conversation history using the prompt-specific accessor.
    /// </summary>
    /// <typeparam name="TPrompt">The prompt model type.</typeparam>
    /// <typeparam name="TAccessor">The prompt accessor type.</typeparam>
    /// <param name="prompts">The stored prompts.</param>
    /// <param name="newPrompt">The newly created prompt.</param>
    /// <returns>The ordered, non-generated conversation history.</returns>
    private static List<ChatMessage> Build<TPrompt, TAccessor>(
        IEnumerable<TPrompt> prompts,
        TPrompt newPrompt)
        where TAccessor : IPromptAccessor<TPrompt>
    {
        var promptList = prompts as IReadOnlyList<TPrompt> ?? prompts.ToList();

        return Build<TPrompt, TAccessor>(promptList, newPrompt);
    }

    /// <summary>
    /// Builds conversation history from an indexable prompt source.
    /// </summary>
    /// <typeparam name="TPrompt">The prompt model type.</typeparam>
    /// <typeparam name="TAccessor">The prompt accessor type.</typeparam>
    /// <param name="prompts">The stored prompts.</param>
    /// <param name="newPrompt">The newly created prompt.</param>
    /// <returns>The ordered, non-generated conversation history.</returns>
    private static List<ChatMessage> Build<TPrompt, TAccessor>(
        IReadOnlyList<TPrompt> prompts,
        TPrompt newPrompt)
        where TAccessor : IPromptAccessor<TPrompt>
    {
        var newPromptItemId = TAccessor.GetItemId(newPrompt);
        var containsNewPrompt = false;
        var isOrdered = true;
        var projectedCount = 0;
        var previousCreatedUtc = default(DateTime);

        for (var index = 0; index < prompts.Count; index++)
        {
            var prompt = prompts[index];

            if (!containsNewPrompt &&
                TAccessor.GetItemId(prompt) == newPromptItemId)
            {
                containsNewPrompt = true;
            }

            var createdUtc = TAccessor.GetCreatedUtc(prompt);

            if (index > 0 && createdUtc < previousCreatedUtc)
            {
                isOrdered = false;
            }

            previousCreatedUtc = createdUtc;

            if (!TAccessor.GetIsGeneratedPrompt(prompt))
            {
                projectedCount++;
            }
        }

        if (!isOrdered)
        {
            return BuildSorted<TPrompt, TAccessor>(
                prompts,
                newPrompt,
                containsNewPrompt);
        }

        if (containsNewPrompt)
        {
            return BuildOrdered<TPrompt, TAccessor>(
                prompts,
                newPrompt,
                containsNewPrompt: true,
                projectedCount: projectedCount,
                newPromptCreatedUtc: default,
                isNewPromptGenerated: false);
        }

        var newPromptCreatedUtc = TAccessor.GetCreatedUtc(newPrompt);
        var isNewPromptGenerated = TAccessor.GetIsGeneratedPrompt(newPrompt);

        if (!isNewPromptGenerated)
        {
            projectedCount++;
        }

        return BuildOrdered<TPrompt, TAccessor>(
            prompts,
            newPrompt,
            containsNewPrompt: false,
            projectedCount: projectedCount,
            newPromptCreatedUtc: newPromptCreatedUtc,
            isNewPromptGenerated: isNewPromptGenerated);
    }

    /// <summary>
    /// Projects an already ordered prompt source and inserts an absent new prompt at its stable
    /// creation-time position.
    /// </summary>
    /// <typeparam name="TPrompt">The prompt model type.</typeparam>
    /// <typeparam name="TAccessor">The prompt accessor type.</typeparam>
    /// <param name="prompts">The ordered stored prompts.</param>
    /// <param name="newPrompt">The newly created prompt.</param>
    /// <param name="containsNewPrompt">Whether the stored prompts already contain the new prompt identifier.</param>
    /// <param name="projectedCount">The number of messages that will be projected.</param>
    /// <param name="newPromptCreatedUtc">The new prompt creation timestamp.</param>
    /// <param name="isNewPromptGenerated">Whether the new prompt is generated.</param>
    /// <returns>The ordered, non-generated conversation history.</returns>
    private static List<ChatMessage> BuildOrdered<TPrompt, TAccessor>(
        IReadOnlyList<TPrompt> prompts,
        TPrompt newPrompt,
        bool containsNewPrompt,
        int projectedCount,
        DateTime newPromptCreatedUtc,
        bool isNewPromptGenerated)
        where TAccessor : IPromptAccessor<TPrompt>
    {
        var history = new List<ChatMessage>(projectedCount);
        var newPromptAdded = containsNewPrompt || isNewPromptGenerated;

        for (var index = 0; index < prompts.Count; index++)
        {
            var prompt = prompts[index];

            if (!newPromptAdded &&
                TAccessor.GetCreatedUtc(prompt) > newPromptCreatedUtc)
            {
                AddMessages<TPrompt, TAccessor>(history, newPrompt);
                newPromptAdded = true;
            }

            if (!TAccessor.GetIsGeneratedPrompt(prompt))
            {
                AddMessages<TPrompt, TAccessor>(history, prompt);
            }
        }

        if (!newPromptAdded)
        {
            AddMessages<TPrompt, TAccessor>(history, newPrompt);
        }

        return history;
    }

    /// <summary>
    /// Preserves stable creation-time ordering for a contract-violating unordered prompt source.
    /// </summary>
    /// <typeparam name="TPrompt">The prompt model type.</typeparam>
    /// <typeparam name="TAccessor">The prompt accessor type.</typeparam>
    /// <param name="prompts">The stored prompts.</param>
    /// <param name="newPrompt">The newly created prompt.</param>
    /// <param name="containsNewPrompt">Whether the stored prompts already contain the new prompt identifier.</param>
    /// <returns>The ordered, non-generated conversation history.</returns>
    private static List<ChatMessage> BuildSorted<TPrompt, TAccessor>(
        IReadOnlyList<TPrompt> prompts,
        TPrompt newPrompt,
        bool containsNewPrompt)
        where TAccessor : IPromptAccessor<TPrompt>
    {
        IEnumerable<TPrompt> historySource = prompts;

        if (!containsNewPrompt)
        {
            historySource = historySource.Append(newPrompt);
        }

        var history = new List<ChatMessage>();

        foreach (var prompt in historySource
            .OrderBy(static prompt => TAccessor.GetCreatedUtc(prompt))
            .Where(static prompt => !TAccessor.GetIsGeneratedPrompt(prompt)))
        {
            AddMessages<TPrompt, TAccessor>(history, prompt);
        }

        return history;
    }

    /// <summary>
    /// Adds the messages of a stored prompt: the tool calls an assistant message made and their results first, so the
    /// model sees what it did, then the prompt's text.
    /// </summary>
    /// <typeparam name="TPrompt">The prompt model type.</typeparam>
    /// <typeparam name="TAccessor">The prompt accessor type.</typeparam>
    /// <param name="history">The history to add to.</param>
    /// <param name="prompt">The stored prompt.</param>
    private static void AddMessages<TPrompt, TAccessor>(List<ChatMessage> history, TPrompt prompt)
        where TAccessor : IPromptAccessor<TPrompt>
    {
        if (TAccessor.GetRole(prompt) == ChatRole.Assistant &&
            TAccessor.GetToolActivity(prompt) is { ToolCalls.Count: > 0 } activity)
        {
            AddToolCallMessages(history, activity, TAccessor.GetIsStopped(prompt));

            // A message that only made tool calls (for example one that paused for an approval) has no text of its own.
            if (string.IsNullOrEmpty(TAccessor.GetText(prompt)))
            {
                return;
            }
        }

        history.Add(CreateMessage<TPrompt, TAccessor>(prompt));
    }

    /// <summary>
    /// Adds the tool calls of an assistant message that have a result (completed, or rejected by a person), as the
    /// assistant tool call message and the tool message the model produced. Calls without a result (waiting for an
    /// approval or for the client) are left out; a resumed run adds what it needs itself.
    /// </summary>
    /// <param name="history">The history to add to.</param>
    /// <param name="activity">The tool calls the message made.</param>
    /// <param name="isStopped">Whether the user stopped the answer that made the calls.</param>
    internal static void AddToolCallMessages(List<ChatMessage> history, ChatTurnToolActivity activity, bool isStopped = false)
    {
        if (activity?.ToolCalls is not { Count: > 0 } calls)
        {
            return;
        }

        var completed = calls
            .Where(call => call.Status is ChatTurnToolCallStatus.Completed or ChatTurnToolCallStatus.Rejected &&
                call.Result is not null &&
                !string.IsNullOrEmpty(call.CallId))
            .ToList();

        if (completed.Count == 0)
        {
            return;
        }

        // An answer that was cut short does not say what its calls found, so a client that leaves out the calls of earlier
        // answers keeps these.
        var properties = isStopped
            ? new AdditionalPropertiesDictionary { [AICompletionContextKeys.StoppedAnswer] = true }
            : null;

        history.Add(new ChatMessage(ChatRole.Assistant, completed
            .Select(call => (AIContent)new FunctionCallContent(call.CallId, call.Name, AgentRunHistory.ParseArguments(call.Arguments)))
            .ToList())
        {
            AdditionalProperties = properties,
        });
        history.Add(new ChatMessage(ChatRole.Tool, completed
            .Select(call => (AIContent)new FunctionResultContent(call.CallId, ToolApprovalRequests.GetResultForModel(call)))
            .ToList())
        {
            AdditionalProperties = properties,
        });
    }

    /// <summary>
    /// Creates a chat message from a stored prompt.
    /// </summary>
    /// <typeparam name="TPrompt">The prompt model type.</typeparam>
    /// <typeparam name="TAccessor">The prompt accessor type.</typeparam>
    /// <param name="prompt">The stored prompt.</param>
    /// <returns>The projected chat message.</returns>
    private static ChatMessage CreateMessage<TPrompt, TAccessor>(TPrompt prompt)
        where TAccessor : IPromptAccessor<TPrompt>
    {
        var role = TAccessor.GetRole(prompt);
        var text = TAccessor.GetText(prompt);

        if (role == ChatRole.Assistant)
        {
            text = RetireFileMarkers(text, TAccessor.GetReferences(prompt));
        }

        return new ChatMessage(role, text);
    }

    /// <summary>
    /// Replaces the download and picture markers of an earlier answer with the names of what they showed.
    /// </summary>
    /// <remarks>
    /// A <c>[doc:N]</c> or <c>[fig:N]</c> marker resolves only in the turn whose tool made it. Left in the
    /// history, it teaches the model that writing the marker again gives the reader the file: asked for "the
    /// download link" again, it answered with a bare <c>[doc:1]</c> and no tool call, and the reader saw the
    /// marker as text. Naming the file instead keeps what the answer said without a marker to copy.
    /// Citations of searched sources are left alone; only generated files and pictures are retired.
    /// </remarks>
    /// <param name="text">The answer text.</param>
    /// <param name="references">The references the answer was stored with.</param>
    /// <returns>The text with its file markers replaced.</returns>
    internal static string RetireFileMarkers(string text, IReadOnlyDictionary<string, AICompletionReference> references)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('[', StringComparison.Ordinal))
        {
            return text;
        }

        return FileMarkerRegex().Replace(text, match =>
        {
            if (references is null || !references.TryGetValue(match.Value, out var reference) || reference is null)
            {
                // A marker no tool returned showed the reader as broken text; it must not be copied either.
                return "(no file was attached here)";
            }

            var name = !string.IsNullOrWhiteSpace(reference.Title) ? reference.Title : reference.Text;

            if (reference.IsImage)
            {
                return $"(picture shown in that answer: \"{name}\")";
            }

            if (reference.IsGenerated)
            {
                return $"(download \"{name}\" given in that answer; its link does not carry over)";
            }

            return match.Value;
        });
    }

    [GeneratedRegex(@"\[(?:doc|fig):\d+\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FileMarkerRegex();

    /// <summary>
    /// Provides model-specific prompt property access.
    /// </summary>
    /// <typeparam name="TPrompt">The prompt model type.</typeparam>
    private interface IPromptAccessor<TPrompt>
    {
        /// <summary>
        /// Gets the prompt identifier.
        /// </summary>
        /// <param name="prompt">The prompt.</param>
        /// <returns>The prompt identifier.</returns>
        static abstract string GetItemId(TPrompt prompt);

        /// <summary>
        /// Gets the prompt creation timestamp.
        /// </summary>
        /// <param name="prompt">The prompt.</param>
        /// <returns>The prompt creation timestamp.</returns>
        static abstract DateTime GetCreatedUtc(TPrompt prompt);

        /// <summary>
        /// Gets whether the prompt is generated.
        /// </summary>
        /// <param name="prompt">The prompt.</param>
        /// <returns>Whether the prompt is generated.</returns>
        static abstract bool GetIsGeneratedPrompt(TPrompt prompt);

        /// <summary>
        /// Gets the prompt role.
        /// </summary>
        /// <param name="prompt">The prompt.</param>
        /// <returns>The prompt role.</returns>
        static abstract ChatRole GetRole(TPrompt prompt);

        /// <summary>
        /// Gets the prompt text.
        /// </summary>
        /// <param name="prompt">The prompt.</param>
        /// <returns>The prompt text.</returns>
        static abstract string GetText(TPrompt prompt);

        /// <summary>
        /// Gets the references the prompt was stored with.
        /// </summary>
        /// <param name="prompt">The prompt.</param>
        /// <returns>The references, keyed by marker.</returns>
        static abstract IReadOnlyDictionary<string, AICompletionReference> GetReferences(TPrompt prompt);

        /// <summary>
        /// Gets the tool calls the prompt was stored with.
        /// </summary>
        /// <param name="prompt">The prompt.</param>
        /// <returns>The tool calls, or <see langword="null"/>.</returns>
        static abstract ChatTurnToolActivity GetToolActivity(TPrompt prompt);

        /// <summary>
        /// Gets whether the user stopped the answer.
        /// </summary>
        /// <param name="prompt">The prompt.</param>
        /// <returns>Whether the user stopped the answer.</returns>
        static abstract bool GetIsStopped(TPrompt prompt);
    }

    /// <summary>
    /// Provides chat interaction prompt property access.
    /// </summary>
    private readonly struct ChatInteractionPromptAccessor :
        IPromptAccessor<ChatInteractionPrompt>
    {
        /// <inheritdoc />
        public static string GetItemId(ChatInteractionPrompt prompt) => prompt.ItemId;

        /// <inheritdoc />
        public static DateTime GetCreatedUtc(ChatInteractionPrompt prompt) => prompt.CreatedUtc;

        /// <inheritdoc />
        public static bool GetIsGeneratedPrompt(ChatInteractionPrompt prompt) => prompt.IsGeneratedPrompt;

        /// <inheritdoc />
        public static ChatRole GetRole(ChatInteractionPrompt prompt) => prompt.Role;

        /// <inheritdoc />
        public static string GetText(ChatInteractionPrompt prompt) => prompt.Text;

        /// <inheritdoc />
        public static IReadOnlyDictionary<string, AICompletionReference> GetReferences(ChatInteractionPrompt prompt) => prompt.References;

        /// <inheritdoc />
        public static ChatTurnToolActivity GetToolActivity(ChatInteractionPrompt prompt) => prompt.TryGet<ChatTurnToolActivity>(out var activity) ? activity : null;

        /// <inheritdoc />
        public static bool GetIsStopped(ChatInteractionPrompt prompt) => prompt.IsStopped;
    }

    /// <summary>
    /// Provides AI chat session prompt property access.
    /// </summary>
    private readonly struct AIChatSessionPromptAccessor :
        IPromptAccessor<AIChatSessionPrompt>
    {
        /// <inheritdoc />
        public static string GetItemId(AIChatSessionPrompt prompt) => prompt.ItemId;

        /// <inheritdoc />
        public static DateTime GetCreatedUtc(AIChatSessionPrompt prompt) => prompt.CreatedUtc;

        /// <inheritdoc />
        public static bool GetIsGeneratedPrompt(AIChatSessionPrompt prompt) => prompt.IsGeneratedPrompt;

        /// <inheritdoc />
        public static ChatRole GetRole(AIChatSessionPrompt prompt) => prompt.Role;

        /// <inheritdoc />
        public static string GetText(AIChatSessionPrompt prompt) => prompt.Content;

        /// <inheritdoc />
        public static IReadOnlyDictionary<string, AICompletionReference> GetReferences(AIChatSessionPrompt prompt) => prompt.References;

        /// <inheritdoc />
        public static ChatTurnToolActivity GetToolActivity(AIChatSessionPrompt prompt) => prompt.TryGet<ChatTurnToolActivity>(out var activity) ? activity : null;

        /// <inheritdoc />
        public static bool GetIsStopped(AIChatSessionPrompt prompt) => prompt.IsStopped;
    }
}
