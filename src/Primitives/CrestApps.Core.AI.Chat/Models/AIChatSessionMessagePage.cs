using CrestApps.Core.AI.Models;

namespace CrestApps.Core.AI.Chat.Models;

/// <summary>
/// Some of a chat session's messages, in the order they were written: the newest ones, or the ones before a message the
/// client already has.
/// </summary>
public sealed class AIChatSessionMessagePage
{
    /// <summary>
    /// The number of messages a page holds when nobody asked for another number.
    /// </summary>
    public const int DefaultMessageCount = 10;

    /// <summary>
    /// The number of older messages a chat loads each time the user scrolls up, when nobody asked for another number.
    /// </summary>
    public const int DefaultEarlierMessageCount = 20;

    /// <summary>
    /// The most messages a client can ask for. A page can hold up to twice as many, to start at a user message.
    /// </summary>
    public const int MaxMessageCount = 100;

    /// <summary>
    /// Gets or sets the id of the session.
    /// </summary>
    public string SessionId { get; set; }

    /// <summary>
    /// Gets or sets the documents attached to the session. <see langword="null"/> on a page of earlier messages, since
    /// the client has them already.
    /// </summary>
    public IReadOnlyList<ChatDocumentInfo> Documents { get; set; }

    /// <summary>
    /// Gets or sets the messages.
    /// </summary>
    public IReadOnlyList<AIChatResponseMessageDetailed> Messages { get; set; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether the session has messages before the first one of the page.
    /// </summary>
    public bool HasEarlierMessages { get; set; }
}
