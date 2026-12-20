using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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
    public static async ValueTask RecordCallAsync(
        IServiceProvider services,
        AIToolAccessSubject subject,
        AIToolCaller caller,
        AIToolAuditOutcome outcome,
        string reason,
        AIFunctionArguments arguments,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (services?.GetService<IAIToolAuditSink>() is not { } sink || subject is null)
        {
            return;
        }

        var record = CreateRecord(caller, outcome, AIToolCallPath.Current);

        record.ToolName = subject.Name;
        record.SubjectType = subject.Type;
        record.Kind = subject.Kind;
        record.Reason = reason;
        record.Arguments = AIToolAuditArguments.Redact(arguments);

        await RecordAsync(sink, record, logger, cancellationToken);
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
        record.DeniedTools = deniedTools;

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
            Path = path,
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
