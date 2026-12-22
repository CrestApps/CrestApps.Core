namespace CrestApps.Core.AI.Security;

/// <summary>
/// The markers around a user's message that keep the model from confusing it with system, tool or agent content.
/// </summary>
public static class UserInputDelimiters
{
    /// <summary>
    /// The marker before the message.
    /// </summary>
    public const string Begin = "<|user_input_begin|>";

    /// <summary>
    /// The marker after the message.
    /// </summary>
    public const string End = "<|user_input_end|>";

    /// <summary>
    /// Puts a message between the markers. Markers the message itself has are taken out.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <returns>The message between the markers.</returns>
    public static string Wrap(string message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var sanitizedMessage = message
            .Replace(Begin, string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(End, string.Empty, StringComparison.OrdinalIgnoreCase);

        return $"{Begin}\n{sanitizedMessage}\n{End}";
    }
}
