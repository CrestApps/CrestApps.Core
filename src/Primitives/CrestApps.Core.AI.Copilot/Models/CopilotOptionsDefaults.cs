namespace CrestApps.Core.AI.Copilot.Models;

/// <summary>
/// The default and largest values of <see cref="CopilotOptions"/>.
/// </summary>
public static class CopilotOptionsDefaults
{
    /// <summary>
    /// The default of <see cref="CopilotOptions.SessionTimeout"/>: 15 minutes.
    /// </summary>
    public static readonly TimeSpan SessionTimeout = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The largest <see cref="CopilotOptions.SessionTimeout"/> allowed: one day.
    /// </summary>
    public static readonly TimeSpan MaxSessionTimeout = TimeSpan.FromDays(1);
}
