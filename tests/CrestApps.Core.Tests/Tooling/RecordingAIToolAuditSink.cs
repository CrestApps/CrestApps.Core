using CrestApps.Core.AI.Tooling;

namespace CrestApps.Core.Tests.Tooling;

/// <summary>
/// An audit sink that keeps what it is given, for tests.
/// </summary>
internal sealed class RecordingAIToolAuditSink : IAIToolAuditSink
{
    public List<AIToolAuditRecord> Records { get; } = [];

    public Task RecordAsync(AIToolAuditRecord record, CancellationToken cancellationToken = default)
    {
        lock (Records)
        {
            Records.Add(record);
        }

        return Task.CompletedTask;
    }
}
