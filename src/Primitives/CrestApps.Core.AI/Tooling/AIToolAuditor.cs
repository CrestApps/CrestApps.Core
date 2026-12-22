using System.Diagnostics;
using System.Security.Claims;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.Support;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Hands tool calls and refusals to the <see cref="IAIToolAuditSink"/>, filling in the caller, the path and the
/// profile, interaction and session the call runs under.
/// </summary>
public static class AIToolAuditor
{
    /// <summary>
    /// Gets whether the calls of a tool of a kind are audited when they run: the kinds that write, delete, reach outside
    /// the application or touch security. A refused call is audited whatever its kind.
    /// </summary>
    /// <param name="kind">The kind.</param>
    /// <returns><see langword="true"/> for <see cref="AIToolKind.Write"/>, <see cref="AIToolKind.Destructive"/>,
    /// <see cref="AIToolKind.External"/> and <see cref="AIToolKind.Security"/>.</returns>
    public static bool AuditsCallsOf(AIToolKind kind)
    {
        return kind is AIToolKind.Write or AIToolKind.Destructive or AIToolKind.External or AIToolKind.Security;
    }

    /// <summary>
    /// Records a call.
    /// </summary>
    /// <param name="services">The services of the call; nothing is recorded when they hold no sink.</param>
    /// <param name="subject">The tool.</param>
    /// <param name="caller">The caller.</param>
    /// <param name="outcome">What became of the call.</param>
    /// <param name="reason">Why it was refused or failed, or <see langword="null"/>.</param>
    /// <param name="arguments">The arguments of the call, redacted before they are recorded.</param>
    /// <param name="logger">The logger for a sink that fails.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="approval">Who let the call run or decided against it, or <see cref="AIToolApproval.Unknown"/>.</param>
    /// <param name="callId">The id the model gave the call, or <see langword="null"/> for the id of the call the
    /// function invocation is running now.</param>
    /// <remarks>
    /// A call whose services hold no sink is written to <paramref name="logger"/> instead, at <c>Warning</c> when it was
    /// refused or failed, so a host that runs tools without services still leaves a trace.
    /// </remarks>
    public static async ValueTask RecordCallAsync(
        IServiceProvider services,
        AIToolAccessSubject subject,
        AIToolCaller caller,
        AIToolAuditOutcome outcome,
        string reason,
        AIFunctionArguments arguments,
        ILogger logger,
        CancellationToken cancellationToken,
        AIToolApproval approval = AIToolApproval.Unknown,
        string callId = null)
    {
        if (subject is null)
        {
            return;
        }

        var record = CreateRecord(caller, outcome, AIToolCallPath.Current);

        record.ToolName = subject.Name;
        record.SubjectType = subject.Type;
        record.Kind = subject.Kind;
        record.Reason = GetReason(reason, LogsArgumentValues(services));
        record.Arguments = AIToolAuditArguments.Redact(arguments);
        record.Approval = approval;
        record.Approver = approval == AIToolApproval.Person ? record.CallerName : null;
        record.CallId = callId ?? FunctionInvokingChatClient.CurrentContext?.CallContent?.CallId;

        if (services?.GetService<IAIToolAuditSink>() is not { } sink)
        {
            LogWithoutSink(record, logger);

            return;
        }

        // A call that ran, or was refused, is recorded even when its request was cancelled in the meantime.
        await RecordAsync(sink, record, logger, CancellationToken.None);
    }

    /// <summary>
    /// Records the calls a person rejected or did not answer when a paused turn resumed: each is
    /// <see cref="AIToolAuditOutcome.Denied"/> with the reason <c>rejected</c> or <c>not_answered</c> and the approval
    /// <see cref="AIToolApproval.Person"/>. A call the gate refused before anyone was asked is not recorded again.
    /// </summary>
    /// <param name="services">The services of the resumed request.</param>
    /// <param name="caller">The caller that resumed the turn: the person who answered.</param>
    /// <param name="denials">The calls not run.</param>
    /// <param name="logger">The logger for a sink that fails.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    internal static async ValueTask RecordApprovalDenialsAsync(
        IServiceProvider services,
        AIToolCaller caller,
        IEnumerable<AIToolApprovalDenial> denials,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (denials is null)
        {
            return;
        }

        var toolDefinitions = services?.GetService<Microsoft.Extensions.Options.IOptions<AIToolDefinitionOptions>>()?.Value;

        foreach (var denial in denials)
        {
            // The type and kind were kept with the call when it was asked about. A call stored without them is looked up.
            var subject = denial.SubjectType is null && toolDefinitions is not null && toolDefinitions.TryGetTool(denial.ToolName, out var definition)
                ? AIToolAccessSubject.ForDefinition(definition)
                : AIToolAccessSubject.Create(denial.SubjectType ?? AIToolAccessSubjectType.CodeTool, denial.ToolName, null, null, denial.Kind ?? AIToolKind.Unspecified, false);

            await RecordCallAsync(
                services,
                subject,
                caller,
                AIToolAuditOutcome.Denied,
                denial.Reason,
                denial.Arguments,
                logger,
                cancellationToken,
                AIToolApproval.Person,
                denial.CallId);
        }
    }

    /// <summary>
    /// Records, in one entry, the tools one request did not offer to its caller.
    /// </summary>
    /// <param name="services">The services of the request; nothing is recorded when they hold no sink.</param>
    /// <param name="caller">The caller.</param>
    /// <param name="deniedTools">The names of the tools left out; nothing is recorded when it is empty.</param>
    /// <param name="logger">The logger for a sink that fails.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="path">The path of the request, or <see langword="null"/> for <see cref="AIToolCallPath.Current"/>.</param>
    public static async ValueTask RecordOfferDenialsAsync(
        IServiceProvider services,
        AIToolCaller caller,
        IReadOnlyList<string> deniedTools,
        ILogger logger,
        CancellationToken cancellationToken,
        string path = null)
    {
        await RecordOfferDenialsAsync(services?.GetService<IAIToolAuditSink>(), caller, deniedTools, logger, cancellationToken, path);
    }

    /// <summary>
    /// The most tool names one <see cref="AIToolAuditOutcome.NotOffered"/> entry lists; the entry counts the rest in
    /// <see cref="AIToolAuditRecord.DeniedToolCount"/>.
    /// </summary>
    public const int MaxDeniedTools = 100;

    /// <summary>
    /// The reason of a call a tool's rule refused. A rule's own reason follows it after a colon, and is kept only where
    /// argument values are (see <see cref="GetReason"/>).
    /// </summary>
    public const string CallAccessReason = "call_access";

    /// <summary>
    /// The reason of a call that was stopped while it ran.
    /// </summary>
    internal const string CancelledReason = "cancelled";

    /// <summary>
    /// The reason of a call whose tool, or the remote server that ran it, answered with an error.
    /// </summary>
    internal const string ReportedFailureReason = "reported_failure";

    /// <summary>
    /// The longest reason a record keeps.
    /// </summary>
    public const int MaxReasonLength = 256;

    /// <summary>
    /// Records, in one entry, the tools one request did not offer to its caller, with the reason for each.
    /// </summary>
    /// <param name="services">The services of the request; nothing is recorded when they hold no sink.</param>
    /// <param name="caller">The caller.</param>
    /// <param name="deniedTools">The reason each tool was left out, by tool name.</param>
    /// <param name="logger">The logger for a sink that fails.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="path">The path of the request, or <see langword="null"/> for <see cref="AIToolCallPath.Current"/>.</param>
    public static ValueTask RecordOfferDenialsAsync(
        IServiceProvider services,
        AIToolCaller caller,
        IReadOnlyDictionary<string, string> deniedTools,
        ILogger logger,
        CancellationToken cancellationToken,
        string path = null)
        => RecordOfferDenialsAsync(services?.GetService<IAIToolAuditSink>(), caller, deniedTools, logger, cancellationToken, path);

    /// <summary>
    /// Records, in one entry, the tools one request did not offer to its caller, with the reason for each.
    /// </summary>
    /// <param name="sink">The sink; nothing is recorded when it is <see langword="null"/>.</param>
    /// <param name="caller">The caller.</param>
    /// <param name="deniedTools">The reason each tool was left out, by tool name, such as <c>not_allowed</c>,
    /// <c>offer_error</c> or <c>connection_access</c>; nothing is recorded when it is empty.</param>
    /// <param name="logger">The logger for a sink that fails.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="path">The path of the request, or <see langword="null"/> for <see cref="AIToolCallPath.Current"/>.</param>
    public static async ValueTask RecordOfferDenialsAsync(
        IAIToolAuditSink sink,
        AIToolCaller caller,
        IReadOnlyDictionary<string, string> deniedTools,
        ILogger logger,
        CancellationToken cancellationToken,
        string path = null)
    {
        if (deniedTools is null || deniedTools.Count == 0 || sink is null)
        {
            return;
        }

        var record = CreateRecord(caller, AIToolAuditOutcome.NotOffered, path ?? AIToolCallPath.Current);
        var names = deniedTools.Keys.Take(MaxDeniedTools).ToList();

        record.ToolName = $"{deniedTools.Count} tool(s)";
        record.DeniedTools = names;
        record.DeniedToolReasons = names.ToDictionary(name => name, name => deniedTools[name], StringComparer.OrdinalIgnoreCase);
        record.DeniedToolCount = deniedTools.Count;

        await RecordAsync(sink, record, logger, cancellationToken);
    }

    /// <summary>
    /// Records, in one entry, the tools one request did not offer to its caller.
    /// </summary>
    /// <param name="sink">The sink, or <see langword="null"/> to record nothing.</param>
    /// <param name="caller">The caller.</param>
    /// <param name="deniedTools">The names of the tools left out; nothing is recorded when it is empty.</param>
    /// <param name="logger">The logger for a sink that fails.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="path">The path of the request, or <see langword="null"/> for <see cref="AIToolCallPath.Current"/>.</param>
    public static async ValueTask RecordOfferDenialsAsync(
        IAIToolAuditSink sink,
        AIToolCaller caller,
        IReadOnlyList<string> deniedTools,
        ILogger logger,
        CancellationToken cancellationToken,
        string path = null)
    {
        if (deniedTools is null || deniedTools.Count == 0 || sink is null)
        {
            return;
        }

        var record = CreateRecord(caller, AIToolAuditOutcome.NotOffered, path ?? AIToolCallPath.Current);

        record.ToolName = $"{deniedTools.Count} tool(s)";
        record.DeniedTools = deniedTools.Count > MaxDeniedTools ? deniedTools.Take(MaxDeniedTools).ToList() : deniedTools;
        record.DeniedToolCount = deniedTools.Count;

        await RecordAsync(sink, record, logger, cancellationToken);
    }

    /// <summary>
    /// Gets the name a record shows for a caller: none for a visitor, the service identity's name for a service, with the
    /// name of the person or client it acts for when it marks another principal, and the identity name of a user.
    /// </summary>
    private static string GetCallerName(AIToolCaller caller)
    {
        if (caller.IsVisitor)
        {
            return null;
        }

        if (caller.Trust != AIToolCallerTrust.Service)
        {
            return caller.Principal?.Identity?.Name;
        }

        var serviceName = AIServiceIdentity.GetServiceName(caller.Principal);
        var actingFor = caller.Principal?.Identities
            .Where(identity => identity.IsAuthenticated && !string.Equals(identity.AuthenticationType, AIServiceIdentity.AuthenticationType, StringComparison.Ordinal))
            .Select(identity => identity.Name)
            .FirstOrDefault(name => !string.IsNullOrEmpty(name));

        if (string.IsNullOrEmpty(actingFor) || string.Equals(actingFor, serviceName, StringComparison.Ordinal))
        {
            return serviceName;
        }

        return string.IsNullOrEmpty(serviceName) ? actingFor : $"{serviceName} for {actingFor}";
    }

    private static AIToolAuditRecord CreateRecord(AIToolCaller caller, AIToolAuditOutcome outcome, string path)
    {
        caller ??= AIToolCaller.Visitor;

        var record = new AIToolAuditRecord
        {
            Outcome = outcome,
            CallerTrust = caller.Trust,
            CallerName = GetCallerName(caller),
            CallerId = caller.IsVisitor ? null : caller.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value,
            Path = path,
            EntryPath = AIToolCallPath.Entry,
            TraceId = Activity.Current?.TraceId.ToString(),
        };

        var invocation = AIInvocationScope.Current;

        if (invocation is not null)
        {
            record.InteractionId = invocation.ChatInteraction?.ItemId;
            record.SessionId = invocation.ChatSession?.SessionId;
            record.ProfileId = (invocation.ToolExecutionContext?.Resource as AIProfile)?.ItemId
                ?? invocation.ChatSession?.ProfileId;
        }

        return record;
    }

    /// <summary>
    /// Gets the reason an audit record keeps. A rule's own reason (<c>call_access: ...</c>) can quote the call's
    /// arguments, such as an id or a path, so it is kept only where argument values are
    /// (<see cref="AIToolAuditOptions.LogArgumentValues"/>); otherwise the record keeps <c>call_access</c>. Line breaks
    /// are removed, so a reason cannot forge a log line, and the reason is cut to <see cref="MaxReasonLength"/>.
    /// </summary>
    /// <param name="reason">The reason given.</param>
    /// <param name="withDetails">Whether argument values are kept.</param>
    /// <returns>The reason to record.</returns>
    internal static string GetReason(string reason, bool withDetails)
    {
        if (string.IsNullOrEmpty(reason))
        {
            return reason;
        }

        if (!withDetails && reason.StartsWith(CallAccessReason + ":", StringComparison.Ordinal))
        {
            return CallAccessReason;
        }

        reason = reason.SanitizeForLog();

        return reason.Length > MaxReasonLength ? reason[..MaxReasonLength] : reason;
    }

    private static bool LogsArgumentValues(IServiceProvider services)
        => services?.GetService<IOptionsMonitor<AIToolAuditOptions>>()?.CurrentValue.LogArgumentValues == true;

    private static void LogWithoutSink(AIToolAuditRecord record, ILogger logger)
    {
        if (logger is null)
        {
            return;
        }

        var level = record.Outcome is AIToolAuditOutcome.Denied or AIToolAuditOutcome.Failed
            ? LogLevel.Warning
            : LogLevel.Information;

        if (logger.IsEnabled(level))
        {
            logger.Log(
                level,
                "AI tool call not recorded in an audit trail, because the call carries no services: {Outcome} '{ToolName}' ({Reason}) by {CallerTrust} '{CallerName}' on path '{Path}'.",
                record.Outcome,
                record.ToolName,
                record.Reason,
                record.CallerTrust,
                record.CallerName,
                record.Path);
        }
    }

    private static async ValueTask RecordAsync(IAIToolAuditSink sink, AIToolAuditRecord record, ILogger logger, CancellationToken cancellationToken)
    {
        try
        {
            await sink.RecordAsync(record, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The audit trail failing does not decide whether a tool runs; the gate already did.
            logger?.LogError(ex, "The AI tool audit sink failed to record the {Outcome} of '{ToolName}'.", record.Outcome, record.ToolName);
        }
    }
}
