namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// A function whose access rule is stored outside its registration, such as a tool of an MCP or A2A connection, and can
/// change after the function was offered. <see cref="AccessCheckedAIFunction"/> asks it for the rule of each call, so a
/// long session, such as a realtime voice one, does not keep an access that was taken away since it began.
/// </summary>
internal interface ICurrentAccessSubject
{
    /// <summary>
    /// Gets the tool with the rule it has now.
    /// </summary>
    /// <param name="services">The services of the call.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The tool and its rule, or <see langword="null"/> when it is no longer offered to anyone as it was: its
    /// connection was removed or moved, or the tool is no longer an accepted one.</returns>
    ValueTask<AIToolAccessSubject> GetCurrentSubjectAsync(IServiceProvider services, CancellationToken cancellationToken);
}
