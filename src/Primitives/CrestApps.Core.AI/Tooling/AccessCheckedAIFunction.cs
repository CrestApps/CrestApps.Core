using CrestApps.Core.Security;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Asks the <see cref="IAIToolAccessGate"/> whether a call may run, right before the tool runs. A call whose access
/// cannot be checked does not run.
/// </summary>
/// <remarks>
/// <para>
/// It comes in two forms. Every tool registered in code is resolved as one, by its name, so the check also applies
/// where a tool is used without the materializer, such as the MCP server and WebMCP. And the materializer wraps every
/// tool it creates in one, around the approval wrappers and the context binding, for the
/// <see cref="AIToolAccessSubject"/> of its registry entry, so tool instances, MCP tools, A2A agents, agents and client
/// tools are checked too.
/// </para>
/// <para>
/// A tool registered in code is checked against the rule it has when the call runs, so a rule that changed since the
/// tool was offered is caught. When the outer form has already checked a call, the inner form of the same tool does not
/// check it again. A tool of an MCP or A2A connection is checked against the rule its connection has when the call runs,
/// in the same way (see <see cref="ICurrentAccessSubject"/>).
/// </para>
/// </remarks>
internal sealed class AccessCheckedAIFunction : DelegatingAIFunction
{
    private static readonly object _checkedCallKey = new();

    private readonly string _toolName;
    private readonly AIToolAccessSubject _subject;
    private readonly IOptions<AIToolDefinitionOptions> _toolDefinitions;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AccessCheckedAIFunction"/> class for a tool registered in code.
    /// </summary>
    /// <param name="toolName">The name the tool is registered under.</param>
    /// <param name="innerFunction">The tool.</param>
    /// <param name="toolDefinitions">The registered tools, which hold the rule of each one.</param>
    /// <param name="logger">The logger.</param>
    public AccessCheckedAIFunction(
        string toolName,
        AIFunction innerFunction,
        IOptions<AIToolDefinitionOptions> toolDefinitions,
        ILogger<AccessCheckedAIFunction> logger)
        : base(innerFunction)
    {
        _toolName = toolName;
        _toolDefinitions = toolDefinitions;
        _logger = logger;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AccessCheckedAIFunction"/> class for the tool a registry entry
    /// describes.
    /// </summary>
    /// <param name="subject">The tool and its rule.</param>
    /// <param name="innerFunction">The tool, with its approval wrapper when it has one.</param>
    /// <param name="logger">The logger.</param>
    public AccessCheckedAIFunction(
        AIToolAccessSubject subject,
        AIFunction innerFunction,
        ILogger logger)
        : base(innerFunction)
    {
        ArgumentNullException.ThrowIfNull(subject);

        _subject = subject;
        _toolName = subject.Name;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// Gets the tool and its rule, when this is the form the materializer created.
    /// </summary>
    internal AIToolAccessSubject Subject => _subject;

    /// <summary>
    /// Gets the function this check runs before.
    /// </summary>
    internal AIFunction WrappedFunction => InnerFunction;

    /// <summary>
    /// Gets a service of the tool, or its <see cref="AIToolAccessSubject"/>, which says what the tool is and does.
    /// </summary>
    /// <param name="serviceType">The type of the service.</param>
    /// <param name="serviceKey">The key of the service, or <see langword="null"/>.</param>
    /// <returns>The service, or <see langword="null"/>.</returns>
    public override object GetService(Type serviceType, object serviceKey = null)
    {
        return serviceKey is null && serviceType == typeof(AIToolAccessSubject) && _subject is not null
            ? _subject
            : base.GetService(serviceType, serviceKey);
    }

    /// <summary>
    /// Runs the tool when the caller may use it. Otherwise answers with a message that says the tool was not run.
    /// </summary>
    /// <param name="arguments">The arguments of the call.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The result of the tool, or the message.</returns>
    protected override async ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        if (_subject is null && TryTakeCheckedCall(arguments, _toolName))
        {
            // The materializer's check of this call ran a moment ago, around the approval: it decided for this tool.
            return await base.InvokeCoreAsync(arguments, cancellationToken);
        }

        // Arguments can be handed from one tool to another. A record another tool was authorized for must not be
        // read as this one's.
        arguments.SetAuthorizedRecord(null);

        AIToolAccessSubject subject;

        try
        {
            subject = await ResolveSubjectAsync(arguments, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The AI tool '{ToolName}' was not run because the rule it has now could not be read.", _toolName);

            return await RefuseUncheckedAsync(_subject, arguments, cancellationToken);
        }

        if (subject is null && _subject is not null && _subject.Type != AIToolAccessSubjectType.CodeTool)
        {
            await AuditAsync(_subject, arguments, AIToolAuditOutcome.Denied, "no_longer_offered", cancellationToken);

            return Refuse("no_longer_offered", $"The tool '{Name}' was not run. It is no longer available. Do not call it again. Tell the user that this action was not done.");
        }

        if (subject?.Rule is null)
        {
            _logger.LogError(
                "The AI tool '{ToolName}' was not run because its registration does not say who may call it. Declare AnonymousSafe(), RequireSignedInUser(), RequirePermission(...) or RequirePolicy<T>() on it.",
                _toolName);

            await AuditAsync(subject ?? _subject, arguments, AIToolAuditOutcome.Denied, "no_rule", cancellationToken);

            return Refuse("no_rule", $"The tool '{Name}' was not run. It is not set up for use on this site. Do not call it again. Tell the user that this action was not done.");
        }

        if (NeedsAnApprovalItWasNotOfferedWith(subject))
        {
            await AuditAsync(subject, arguments, AIToolAuditOutcome.Denied, "approval", cancellationToken);

            return Refuse("approval", $"The tool '{Name}' was not run. It needs a person's approval since this conversation began. Tell the user that this action was not done, and that they can ask for it in a new conversation.");
        }

        if (subject.Rule.IsAnonymousSafe)
        {
            return await RunAuditedAsync(subject, arguments, cancellationToken);
        }

        AIToolAccessDecision decision;

        try
        {
            decision = await AuthorizeAsync(subject, arguments, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The AI tool '{ToolName}' was not run because the access of its caller could not be checked.", _toolName);

            return await RefuseUncheckedAsync(subject, arguments, cancellationToken);
        }

        if (!decision.IsAllowed)
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("The AI tool '{ToolName}' was not run because its caller may not make this call.", _toolName);
            }

            // The gate's own reason is kept with the refusal, so the audit trail says which rule refused the call.
            await AuditAsync(subject, arguments, AIToolAuditOutcome.Denied, decision.Reason is null ? "call_access" : $"call_access: {decision.Reason}", cancellationToken);

            return Refuse("call_access", decision.Reason is null
                ? $"The tool '{Name}' was not run. The current user does not have access to do this. Tell the user that this action was not done because they do not have access to it."
                : $"The tool '{Name}' was not run. {decision.Reason}");
        }

        arguments.SetAuthorizedRecord(decision.Record);

        return await RunAuditedAsync(subject, arguments, cancellationToken);
    }

    private async ValueTask<object> RunAuditedAsync(AIToolAccessSubject subject, AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        if (!AIToolAuditor.AuditsCallsOf(subject.Kind))
        {
            return await RunCheckedAsync(arguments, cancellationToken);
        }

        // A call that writes, deletes, reaches outside the application or touches security is audited when it ends.
        try
        {
            var (result, failed, refusalReason) = await AIToolInvocation.InvokeTrackingFailureAsync(() => RunCheckedAsync(arguments, cancellationToken));

            // A tool that refused its caller from inside (an agent whose own rule refuses the caller) is recorded as a
            // refusal, not as a failure.
            if (refusalReason is not null)
            {
                await AuditAsync(subject, arguments, AIToolAuditOutcome.Denied, refusalReason, cancellationToken);
            }
            else
            {
                await AuditAsync(subject, arguments, failed ? AIToolAuditOutcome.Failed : AIToolAuditOutcome.Succeeded, failed ? AIToolAuditor.ReportedFailureReason : null, cancellationToken);
            }

            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // What the tool did before it was stopped is not known, so the call is recorded.
            await AuditAsync(subject, arguments, AIToolAuditOutcome.Failed, AIToolAuditor.CancelledReason, cancellationToken);

            throw;
        }
        catch (Exception ex)
        {
            await AuditAsync(subject, arguments, AIToolAuditOutcome.Failed, ex.GetType().Name, cancellationToken);

            throw;
        }
    }

    private async ValueTask AuditAsync(AIToolAccessSubject subject, AIFunctionArguments arguments, AIToolAuditOutcome outcome, string reason, CancellationToken cancellationToken)
    {
        subject ??= AIToolAccessSubject.Create(AIToolAccessSubjectType.CodeTool, _toolName, null, null, AIToolKind.Unspecified, false);

        var services = arguments.Services;

        await AIToolAuditor.RecordCallAsync(
            services,
            subject,
            AIToolCaller.From(services?.GetService<IUserAccessor>()),
            outcome,
            reason,
            arguments,
            _logger,
            cancellationToken,
            GetApproval());
    }

    /// <summary>
    /// Gets who lets this call run, from the wrappers inside the access check: the approval policy when it runs without
    /// asking, a person when it waits for an approval (the function invocation runs it only once a person approved it),
    /// else nobody, because the tool needs no approval.
    /// </summary>
    /// <returns>The approval.</returns>
#pragma warning disable MEAI001 // ApprovalRequiredAIFunction is a preview API of Microsoft.Extensions.AI.
    internal AIToolApproval GetApproval()
    {
        if (InnerFunction.GetService<AutoApprovedAIFunction>() is not null)
        {
            return AIToolApproval.Policy;
        }

        return InnerFunction.GetService<ApprovalRequiredAIFunction>() is not null
            ? AIToolApproval.Person
            : AIToolApproval.NotRequired;
    }
#pragma warning restore MEAI001

    private async ValueTask<string> RefuseUncheckedAsync(AIToolAccessSubject subject, AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        await AuditAsync(subject, arguments, AIToolAuditOutcome.Denied, "access_error", cancellationToken);

        return Refuse("access_error", $"The tool '{Name}' was not run. Whether the user may use it could not be checked. Tell the user that this action was not done and that the details are in the site's log.");
    }

    /// <summary>
    /// Determines whether an administrator asked for an approval of this tool after it was offered, which nobody is asked
    /// for here: the function was wrapped for the rule it had then.
    /// </summary>
    private bool NeedsAnApprovalItWasNotOfferedWith(AIToolAccessSubject subject)
    {
        if (_subject is null || ReferenceEquals(subject, _subject) || _subject.Type == AIToolAccessSubjectType.CodeTool)
        {
            return false;
        }

        // A call that runs without asking was let through for the kind the tool had then.
        return (subject.RequiresApproval && !_subject.RequiresApproval) ||
            (subject.RequiresApproval && subject.Kind != _subject.Kind && GetApproval() == AIToolApproval.Policy) ||
            (subject.ApprovalFloor is not null && _subject.ApprovalFloor is null && GetApproval() != AIToolApproval.Person);
    }

    private async ValueTask<AIToolAccessSubject> ResolveSubjectAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        if (_subject is not null && _subject.Type != AIToolAccessSubjectType.CodeTool)
        {
            return arguments.Services is not null && InnerFunction.GetService<ICurrentAccessSubject>() is { } current
                ? await current.GetCurrentSubjectAsync(arguments.Services, cancellationToken)
                : _subject;
        }

        // A tool registered in code is checked against the rule it has now, not the one it had when it was offered.
        var toolDefinitions = _toolDefinitions?.Value
            ?? arguments.Services?.GetService<IOptions<AIToolDefinitionOptions>>()?.Value;

        if (toolDefinitions is not null && toolDefinitions.TryGetTool(_toolName, out var definition))
        {
            return AIToolAccessSubject.ForDefinition(definition);
        }

        // A code tool the outer form was made for, whose definition cannot be read now, keeps the rule it was offered
        // with only when there is no way to read the definitions at all.
        return toolDefinitions is null ? _subject : null;
    }

    private async ValueTask<object> RunCheckedAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        // Only the outer form of a tool registered in code leaves a mark: the inner form of the same tool takes it and
        // does not check the call again.
        if (_subject?.Type != AIToolAccessSubjectType.CodeTool)
        {
            return await base.InvokeCoreAsync(arguments, cancellationToken);
        }

        var originalContext = arguments.Context;

        if (arguments.Context is null)
        {
            arguments.Context = new Dictionary<object, object>();
        }
        else if (arguments.Context.IsReadOnly)
        {
            arguments.Context = new Dictionary<object, object>(arguments.Context);
        }

        arguments.Context[_checkedCallKey] = _toolName;

        try
        {
            return await base.InvokeCoreAsync(arguments, cancellationToken);
        }
        finally
        {
            // A mark nobody took, such as one under a tool that waits for an approval nobody can give, goes with the call.
            if (ReferenceEquals(arguments.Context, originalContext) || originalContext is null)
            {
                arguments.Context?.Remove(_checkedCallKey);
            }
            else
            {
                arguments.Context = originalContext;
            }
        }
    }

    private static bool TryTakeCheckedCall(AIFunctionArguments arguments, string toolName)
    {
        if (arguments.Context is null ||
            !arguments.Context.TryGetValue(_checkedCallKey, out var value) ||
            value is not string checkedName)
        {
            return false;
        }

        // The mark is taken right away, so a tool that hands its arguments to another tool does not pass it on.
        arguments.Context.Remove(_checkedCallKey);

        return string.Equals(checkedName, toolName, StringComparison.OrdinalIgnoreCase);
    }

    private static async ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessSubject subject, AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        // The tool is a singleton, so the only services that belong to this call are the ones that came with it.
        var services = arguments.Services
            ?? throw new InvalidOperationException($"The call of the AI tool '{subject.Name}' carries no services. Set '{nameof(AIFunctionArguments)}.{nameof(AIFunctionArguments.Services)}'.");

        // A call nobody is named for is a visitor's: nothing is trusted because nobody is named.
        var caller = AIToolCaller.From(services.GetService<IUserAccessor>());

        return await services.GetRequiredService<IAIToolAccessGate>().CanCallAsync(subject, caller, arguments, cancellationToken)
            ?? throw new InvalidOperationException($"The access check of the AI tool '{subject.Name}' gave no decision.");
    }

    private static string Refuse(string reason, string message)
    {
        AITelemetry.ToolDenials.Add(1, new KeyValuePair<string, object>(AITelemetry.ReasonTag, reason));
        AIToolInvocation.ReportFailure();

        return message;
    }
}
