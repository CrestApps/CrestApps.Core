using System.Text.RegularExpressions;

namespace CrestApps.Core.AI.Security;

/// <summary>
/// Holds the match timeout of the built-in prompt and output security patterns, and how they treat a timeout.
/// </summary>
internal static class PromptSecurityRegex
{
    /// <summary>
    /// The longest time, in milliseconds, one built-in security pattern may take to match one input.
    /// </summary>
    /// <remarks>
    /// The timeout is measured in wall-clock time, so it also counts the time the first match of a
    /// built-in pattern spends compiling the pattern's generated code, and any time the thread waits for
    /// a garbage collection or a busy CPU. A few hundred milliseconds is not enough for those on a loaded
    /// host. A normal match of a built-in pattern takes a few microseconds, so one second still stops a
    /// pathological input. Custom blocked patterns keep their own shorter timeout: they are built at run
    /// time, so their first match compiles no generated code.
    /// </remarks>
    public const int MatchTimeoutMilliseconds = 1000;

    /// <summary>
    /// The metadata key a rule result carries, set to <c>true</c>, when its pattern timed out.
    /// </summary>
    public const string MatchTimedOutMetadataKey = "matchTimedOut";

    /// <summary>
    /// Determines whether a security pattern matches the input, counting a timeout as a match so the check fails closed.
    /// </summary>
    /// <param name="pattern">The security pattern.</param>
    /// <param name="input">The text to check.</param>
    /// <param name="timedOut">Set to <see langword="true"/> when the pattern timed out.</param>
    /// <returns><see langword="true"/> when the pattern matches the input or timed out.</returns>
    public static bool IsMatch(Regex pattern, string input, out bool timedOut)
    {
        try
        {
            timedOut = false;

            return pattern.IsMatch(input);
        }
        catch (RegexMatchTimeoutException)
        {
            timedOut = true;

            return true;
        }
    }
}
