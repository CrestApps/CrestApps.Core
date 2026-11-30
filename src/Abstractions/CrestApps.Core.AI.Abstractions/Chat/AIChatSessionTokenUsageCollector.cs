namespace CrestApps.Core.AI.Chat;

/// <summary>
/// Collects the tokens that AI calls use for chat sessions while a chat turn runs, so the chat hub adds them to the
/// session metrics once, when the turn ends, instead of after every AI call.
/// </summary>
/// <remarks>
/// Adding tokens to the metrics reads and updates the session's metrics in the store. Done after every AI call, that
/// work lands in the middle of the turn, where the store's next query would flush it into a transaction that stays
/// open, with its connection, while the next model call runs. The collector flows with the async context of the turn,
/// is safe to use from several threads at once, and refuses tokens once the turn has taken them, so an AI call that
/// ends after the turn records its tokens on its own.
/// </remarks>
public sealed class AIChatSessionTokenUsageCollector
{
    private static readonly AsyncLocal<AIChatSessionTokenUsageCollector> _current = new();

    private readonly Lock _lock = new();
    private readonly Dictionary<string, (int InputTokens, int OutputTokens)> _usage = new(StringComparer.Ordinal);
    private bool _completed;

    /// <summary>
    /// Gets the collector of the chat turn that runs in the current async context, or <see langword="null"/> when no
    /// chat turn collects tokens.
    /// </summary>
    public static AIChatSessionTokenUsageCollector Current => _current.Value;

    /// <summary>
    /// Starts collecting tokens for the chat turn that runs in the current async context.
    /// </summary>
    /// <returns>The collector of the turn.</returns>
    public static AIChatSessionTokenUsageCollector Begin()
    {
        var collector = new AIChatSessionTokenUsageCollector();
        _current.Value = collector;

        return collector;
    }

    /// <summary>
    /// Adds the tokens of an AI call to a chat session's total for the turn.
    /// </summary>
    /// <param name="sessionId">The chat session identifier.</param>
    /// <param name="inputTokens">The number of input tokens.</param>
    /// <param name="outputTokens">The number of output tokens.</param>
    /// <returns>
    /// <see langword="true"/> when the turn takes the tokens; <see langword="false"/> when the turn has ended, and the
    /// caller records them itself.
    /// </returns>
    public bool TryAdd(string sessionId, int inputTokens, int outputTokens)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);

        lock (_lock)
        {
            if (_completed)
            {
                return false;
            }

            _usage[sessionId] = _usage.TryGetValue(sessionId, out var total)
                ? (total.InputTokens + inputTokens, total.OutputTokens + outputTokens)
                : (inputTokens, outputTokens);

            return true;
        }
    }

    /// <summary>
    /// Ends the collection and returns the tokens collected for each chat session. Tokens added later are refused.
    /// </summary>
    /// <returns>The tokens of each chat session.</returns>
    public IReadOnlyList<AIChatSessionTokenUsage> Complete()
    {
        lock (_lock)
        {
            _completed = true;

            return _usage
                .Select(entry => new AIChatSessionTokenUsage(entry.Key, entry.Value.InputTokens, entry.Value.OutputTokens))
                .ToList();
        }
    }
}
