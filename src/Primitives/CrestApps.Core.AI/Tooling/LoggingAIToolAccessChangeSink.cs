using CrestApps.Core.Support;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// The default <see cref="IAIToolAccessChangeSink"/>: writes each change to the log at <c>Information</c>.
/// </summary>
public sealed class LoggingAIToolAccessChangeSink : IAIToolAccessChangeSink
{
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LoggingAIToolAccessChangeSink"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    public LoggingAIToolAccessChangeSink(ILogger<LoggingAIToolAccessChangeSink> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public Task RecordAsync(AIToolAccessChangeRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        // A change that lets more callers in is a warning: it is what an operator watching the log looks for.
        var level = record.Loosened ? LogLevel.Warning : LogLevel.Information;

        if (_logger.IsEnabled(level))
        {
            _logger.Log(
                level,
                "AI tool access change: {Change} {ResourceType} '{ResourceName}' of '{ResourceId}', setting '{Setting}', by '{ChangedBy}' ({ChangedById}), from '{Before}' to '{After}', loosened {Loosened} (trace '{TraceId}').",
                record.Change.SanitizeForLog(),
                record.ResourceType.SanitizeForLog(),
                record.ResourceName.SanitizeForLog(),
                record.ResourceId.SanitizeForLog(),
                record.Setting.SanitizeForLog(),
                record.ChangedBy.SanitizeForLog(),
                record.ChangedById.SanitizeForLog(),
                record.Before.SanitizeForLog(),
                record.After.SanitizeForLog(),
                record.Loosened,
                record.TraceId.SanitizeForLog());
        }

        return Task.CompletedTask;
    }
}
