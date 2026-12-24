namespace CrestApps.Core.AI.Chat.AGUI;

/// <summary>
/// The options of the AI chat's AG-UI runs, and of the answers in Chat Interactions.
/// </summary>
public sealed class AGUIChatOptions
{
    /// <summary>
    /// Gets or sets how long a run keeps going after its connection dropped, for example because the page was reloaded or
    /// a page tool opened another page, so its answer is still saved. A page that shows the chat again keeps the run going
    /// until it ends; without one, what the answer had by then is saved, marked as stopped. Two minutes by default;
    /// <see cref="TimeSpan.Zero"/> ends the run with the connection.
    /// </summary>
    public TimeSpan DisconnectedRunTimeout { get; set; } = TimeSpan.FromMinutes(2);
}
