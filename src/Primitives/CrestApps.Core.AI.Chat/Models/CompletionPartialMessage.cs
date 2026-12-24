using CrestApps.Core.AI.Models;

namespace CrestApps.Core.AI.Chat.Models;

/// <summary>
/// Represents the completion Partial Message.
/// </summary>
public sealed class CompletionPartialMessage
{
    /// <summary>
    /// Gets or sets the message ID.
    /// </summary>
    public string MessageId { get; set; }

    /// <summary>
    /// Gets or sets the response ID.
    /// </summary>
    public string ResponseId { get; set; }

    /// <summary>
    /// Gets or sets the content.
    /// </summary>
    public string Content { get; set; }

    /// <summary>
    /// Gets or sets the session ID.
    /// </summary>
    public string SessionId { get; set; }

    /// <summary>
    /// Gets or sets the references.
    /// </summary>
    public Dictionary<string, AICompletionReference> References { get; set; }

    /// <summary>
    /// Gets or sets the appearance.
    /// </summary>
    public AssistantMessageAppearance Appearance { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the content says that the turn failed, instead of answering. A client that
    /// queued messages holds them then.
    /// </summary>
    public bool IsError { get; set; }

    /// <summary>
    /// Gets or sets the messages the user sent for the running turn that are now part of the conversation. The answer so
    /// far ends here, and what comes next is a new message after them.
    /// </summary>
    public IReadOnlyList<AppliedSteerMessage> AppliedSteers { get; set; }

    /// <summary>
    /// Gets or sets the ids of the messages the user sent for the running turn that it ended without. The client sends
    /// them as the next turn.
    /// </summary>
    public IReadOnlyList<string> NotAppliedSteerIds { get; set; }
}
