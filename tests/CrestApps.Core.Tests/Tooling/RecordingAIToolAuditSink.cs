using CrestApps.Core.AI.Tooling;

namespace CrestApps.Core.Tests.Tooling;

/// <summary>
/// An audit sink that keeps what it is given, for tests.
/// </summary>
internal sealed class RecordingAIToolAuditSink : IAIToolAuditSink
{
    public List<AIToolAuditRecord> Records { get; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether a cancelled token stops a record, as it stops a write to a database.
    /// </summary>
    public bool ThrowWhenCancelled { get; set; }

    public Task RecordAsync(AIToolAuditRecord record, CancellationToken cancellationToken = default)
    {
        if (ThrowWhenCancelled)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        lock (Records)
        {
            Records.Add(record);
        }

        return Task.CompletedTask;
    }
}
