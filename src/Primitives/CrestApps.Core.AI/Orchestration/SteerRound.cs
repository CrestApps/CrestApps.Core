namespace CrestApps.Core.AI.Orchestration;

/// <summary>
/// What a tool-calling loop does with the round it is about to start.
/// </summary>
/// <param name="Messages">The messages to add after the tool results, as user messages.</param>
/// <param name="EndsTurn">Whether the loop ends here, without asking the model again.</param>
public readonly record struct SteerRound(IReadOnlyList<SteerMessage> Messages, bool EndsTurn)
{
    /// <summary>
    /// Gets a round that goes on as it is.
    /// </summary>
    public static SteerRound Unchanged { get; } = new([], EndsTurn: false);
}
