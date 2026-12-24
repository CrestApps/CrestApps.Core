namespace CrestApps.Core.AI.Chat.Models;

/// <summary>
/// A message the running turn took, as it is saved in the conversation.
/// </summary>
public sealed class AppliedSteerMessage
{
    /// <summary>
    /// Gets or sets the id the client gave the message.
    /// </summary>
    public string SteerId { get; set; }

    /// <summary>
    /// Gets or sets the id of the saved user message.
    /// </summary>
    public string MessageId { get; set; }

    /// <summary>
    /// Gets or sets the text of the message.
    /// </summary>
    public string Content { get; set; }
}
