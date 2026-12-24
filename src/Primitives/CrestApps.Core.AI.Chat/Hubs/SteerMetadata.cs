namespace CrestApps.Core.AI.Chat.Hubs;

/// <summary>
/// Marks a saved user message as one that joined a running turn, so a client that lost track of its message can ask what
/// became of it.
/// </summary>
internal sealed class SteerMetadata
{
    /// <summary>
    /// Gets or sets the id the client gave the message.
    /// </summary>
    public string SteerId { get; set; }
}
