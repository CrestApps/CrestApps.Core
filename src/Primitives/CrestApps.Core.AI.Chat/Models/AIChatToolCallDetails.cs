namespace CrestApps.Core.AI.Chat.Models;

/// <summary>
/// What a tool call of a chat message was given and what it returned, which a page of messages leaves out.
/// </summary>
public sealed class AIChatToolCallDetails
{
    /// <summary>
    /// Gets or sets the arguments, as a JSON object.
    /// </summary>
    public string Arguments { get; set; }

    /// <summary>
    /// Gets or sets the result, as text, or <see langword="null"/> when the call has none.
    /// </summary>
    public string Result { get; set; }
}
