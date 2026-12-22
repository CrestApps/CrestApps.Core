namespace CrestApps.Core.AI.Chat.Hubs;

/// <summary>
/// The rules both chat hubs share for a turn the user steers.
/// </summary>
internal static class SteeredTurn
{
    // The ids come from the client, which makes them short.
    private const int MaxIdLength = 100;

    // The messages of a conversation are ordered by the time they were created. Not every database keeps a time to the
    // tick, so the ones a turn saves together are this far apart.
    private static readonly TimeSpan _messageInterval = TimeSpan.FromMilliseconds(10);

    /// <summary>
    /// Checks the id the client gave a message.
    /// </summary>
    /// <param name="steerId">The id.</param>
    /// <returns><see langword="true"/> when the id can be used.</returns>
    public static bool IsValidId(string steerId)
    {
        return !string.IsNullOrWhiteSpace(steerId) && steerId.Length <= MaxIdLength;
    }

    /// <summary>
    /// Gets the time of a message that comes right after another one of the same turn.
    /// </summary>
    /// <param name="utcNow">The time now.</param>
    /// <param name="previousUtc">The time of the message before it.</param>
    /// <returns>The time.</returns>
    public static DateTime GetNextMessageTime(DateTime utcNow, DateTime previousUtc)
    {
        var earliest = previousUtc + _messageInterval;

        return utcNow > earliest
            ? utcNow
            : earliest;
    }
}
