using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// The default <see cref="IAIToolAuditSink"/>: writes each record to the log at <c>Information</c>.
/// </summary>
public sealed class LoggingAIToolAuditSink : IAIToolAuditSink
{
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LoggingAIToolAuditSink"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    public LoggingAIToolAuditSink(ILogger<LoggingAIToolAuditSink> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public Task RecordAsync(AIToolAuditRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (!_logger.IsEnabled(LogLevel.Information))
        {
            return Task.CompletedTask;
        }

        if (record.Outcome == AIToolAuditOutcome.NotOffered)
        {
            _logger.LogInformation(
                "AI tool audit: {ToolCount} tool(s) not offered to {CallerTrust} '{CallerName}' on {Path} (profile '{ProfileId}', interaction '{InteractionId}', session '{SessionId}'): {DeniedTools}.",
                record.DeniedTools?.Count ?? 0,
                record.CallerTrust,
                record.CallerName,
                record.Path,
                record.ProfileId,
                record.InteractionId,
                record.SessionId,
                record.DeniedTools is null ? string.Empty : string.Join(", ", record.DeniedTools));

            return Task.CompletedTask;
        }

        _logger.LogInformation(
            "AI tool audit: {Outcome} call of {SubjectType} '{ToolName}' ({Kind}) by {CallerTrust} '{CallerName}' on {Path} (profile '{ProfileId}', interaction '{InteractionId}', session '{SessionId}'). Reason: {Reason}. Arguments: {Arguments}.",
            record.Outcome,
            record.SubjectType,
            record.ToolName,
            record.Kind,
            record.CallerTrust,
            record.CallerName,
            record.Path,
            record.ProfileId,
            record.InteractionId,
            record.SessionId,
            record.Reason,
            record.Arguments is null ? string.Empty : string.Join(", ", record.Arguments.Select(argument => $"{argument.Key}={argument.Value}")));

        return Task.CompletedTask;
    }
}
