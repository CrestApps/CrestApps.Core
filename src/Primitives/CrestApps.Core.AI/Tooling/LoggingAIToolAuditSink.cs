using CrestApps.Core.Support;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// The default <see cref="IAIToolAuditSink"/>: writes each call or refused call to the log at <c>Information</c>, with the
/// names of a call's arguments but not their values unless <see cref="AIToolAuditOptions.LogArgumentValues"/> is on. The
/// tools a request did not offer (<see cref="AIToolAuditOutcome.NotOffered"/>) are written at <c>Debug</c>: nearly every
/// request leaves some tools out for its caller, so that entry is not news.
/// </summary>
public sealed class LoggingAIToolAuditSink : IAIToolAuditSink
{
    private readonly ILogger _logger;
    private readonly IOptionsMonitor<AIToolAuditOptions> _options;

    /// <summary>
    /// Initializes a new instance of the <see cref="LoggingAIToolAuditSink"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    /// <param name="options">The options, or <see langword="null"/> for the defaults.</param>
    public LoggingAIToolAuditSink(ILogger<LoggingAIToolAuditSink> logger, IOptionsMonitor<AIToolAuditOptions> options = null)
    {
        _logger = logger;
        _options = options;
    }

    /// <inheritdoc />
    public Task RecordAsync(AIToolAuditRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (record.Outcome == AIToolAuditOutcome.NotOffered)
        {
            if (!_logger.IsEnabled(LogLevel.Debug))
            {
                return Task.CompletedTask;
            }

            _logger.LogDebug(
                "AI tool audit: {ToolCount} tool(s) not offered to {CallerTrust} '{CallerName}' ({CallerId}) on {Path} by {EntryPath} (profile '{ProfileId}', interaction '{InteractionId}', session '{SessionId}', trace '{TraceId}'): {DeniedTools}.",
                Math.Max(record.DeniedToolCount, record.DeniedTools?.Count ?? 0),
                record.CallerTrust,
                record.CallerName.SanitizeForLog(),
                record.CallerId.SanitizeForLog(),
                record.Path,
                record.EntryPath,
                record.ProfileId.SanitizeForLog(),
                record.InteractionId.SanitizeForLog(),
                record.SessionId.SanitizeForLog(),
                record.TraceId,
                FormatDenied(record).SanitizeForLog());

            return Task.CompletedTask;
        }

        if (!_logger.IsEnabled(LogLevel.Information))
        {
            return Task.CompletedTask;
        }

        _logger.LogInformation(
            "AI tool audit: {Outcome} call {CallId} of {SubjectType} '{ToolName}' ({Kind}) by {CallerTrust} '{CallerName}' ({CallerId}) on {Path} by {EntryPath}, approval {Approval} by '{Approver}' (profile '{ProfileId}', interaction '{InteractionId}', session '{SessionId}', trace '{TraceId}'). Reason: {Reason}. Arguments: {Arguments}.",
            record.Outcome,
            record.CallId.SanitizeForLog(),
            record.SubjectType,
            record.ToolName.SanitizeForLog(),
            record.Kind,
            record.CallerTrust,
            record.CallerName.SanitizeForLog(),
            record.CallerId.SanitizeForLog(),
            record.Path,
            record.EntryPath,
            record.Approval,
            record.Approver.SanitizeForLog(),
            record.ProfileId.SanitizeForLog(),
            record.InteractionId.SanitizeForLog(),
            record.SessionId.SanitizeForLog(),
            record.TraceId,
            record.Reason.SanitizeForLog(),
            FormatArguments(record.Arguments, _options?.CurrentValue.LogArgumentValues == true).SanitizeForLog());

        return Task.CompletedTask;
    }

    /// <summary>
    /// Writes the tools of a <see cref="AIToolAuditOutcome.NotOffered"/> entry for the log, each with its reason.
    /// </summary>
    /// <param name="record">The entry.</param>
    /// <returns>The text.</returns>
    internal static string FormatDenied(AIToolAuditRecord record)
    {
        if (record.DeniedTools is null || record.DeniedTools.Count == 0)
        {
            return string.Empty;
        }

        var text = string.Join(", ", record.DeniedTools.Select(name =>
            record.DeniedToolReasons is not null && record.DeniedToolReasons.TryGetValue(name, out var reason) && !string.IsNullOrEmpty(reason)
                ? $"{name} ({reason})"
                : name));

        return record.DeniedToolCount > record.DeniedTools.Count
            ? $"{text} and {record.DeniedToolCount - record.DeniedTools.Count} more"
            : text;
    }

    /// <summary>
    /// Writes the arguments of a call for the log: their names, and their redacted values only when asked to.
    /// </summary>
    /// <param name="arguments">The redacted arguments, or <see langword="null"/>.</param>
    /// <param name="withValues">Whether to write the values.</param>
    /// <returns>The text.</returns>
    internal static string FormatArguments(IReadOnlyDictionary<string, string> arguments, bool withValues)
    {
        if (arguments is null || arguments.Count == 0)
        {
            return string.Empty;
        }

        return withValues
            ? string.Join(", ", arguments.Select(argument => $"{argument.Key}={argument.Value}"))
            : string.Join(", ", arguments.Keys);
    }
}
