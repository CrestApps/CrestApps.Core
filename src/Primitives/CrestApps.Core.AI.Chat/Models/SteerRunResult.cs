namespace CrestApps.Core.AI.Chat.Models;

/// <summary>
/// What became of a message the user sent for the turn that is running.
/// </summary>
public sealed class SteerRunResult
{
    /// <summary>
    /// Gets or sets a value indicating whether the turn took the message. It then says later whether it used it: the
    /// message is applied before the next round, or reported as not applied when the turn ends first.
    /// </summary>
    public bool IsAccepted { get; set; }

    /// <summary>
    /// Gets or sets why the message is refused, for the user to read; for example, what the prompt security check answers.
    /// It is <see langword="null"/> when the turn cannot take a message now, and the client sends it as a new turn instead.
    /// </summary>
    public string ErrorMessage { get; set; }
}
