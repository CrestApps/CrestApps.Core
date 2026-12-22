namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Options of the default <see cref="IAIToolAuditSink"/>, <see cref="LoggingAIToolAuditSink"/>.
/// </summary>
public sealed class AIToolAuditOptions
{
    /// <summary>
    /// Gets or sets a value indicating whether the log entries carry the (redacted) values of a call's arguments. Off by
    /// default: the arguments of a tool call often hold personal data, which does not belong in a log unless the
    /// application decides it does. Only the names of the arguments are logged then.
    /// </summary>
    public bool LogArgumentValues { get; set; }
}
