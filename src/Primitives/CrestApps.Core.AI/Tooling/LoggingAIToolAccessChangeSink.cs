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

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation(
                "AI tool access change: {Change} {ResourceType} '{ResourceName}' of '{ResourceId}' by '{ChangedBy}' ({ChangedById}), from '{Before}' to '{After}', loosened {Loosened} (trace '{TraceId}').",
                record.Change,
                record.ResourceType,
                record.ResourceName,
                record.ResourceId,
                record.ChangedBy,
                record.ChangedById,
                record.Before,
                record.After,
                record.Loosened,
                record.TraceId);
        }

        return Task.CompletedTask;
    }
}
