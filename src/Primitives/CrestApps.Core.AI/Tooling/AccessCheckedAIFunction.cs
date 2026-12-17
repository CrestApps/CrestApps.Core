using CrestApps.Core.Security;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Checks the <see cref="AIToolAccessRule"/> of a registered tool right before the tool runs. Every registered tool is
/// resolved as one of these, so the same check applies whether a chat, an agent, an MCP client, a browser agent, a
/// voice conversation or background work makes the call. A call whose access cannot be checked does not run.
/// </summary>
internal sealed class AccessCheckedAIFunction : DelegatingAIFunction
{
    private readonly string _toolName;
    private readonly IOptions<AIToolDefinitionOptions> _toolDefinitions;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AccessCheckedAIFunction"/> class.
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
    /// Runs the tool when the caller may use it. Otherwise answers with a message that says the tool was not run.
    /// </summary>
    /// <param name="arguments">The arguments of the call.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The result of the tool, or the message.</returns>
    protected override async ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        // Arguments can be handed from one tool to another. A record another tool was authorized for must not be
        // read as this one's.
        arguments.SetAuthorizedRecord(null);

        var options = _toolDefinitions.Value;

        if (!options.TryGetTool(_toolName, out var definition) || definition.AccessRule is null)
        {
            if (!options.RequireAccessRules)
            {
                return await base.InvokeCoreAsync(arguments, cancellationToken);
            }

            _logger.LogError(
                "The AI tool '{ToolName}' was not run because its registration does not say who may call it. Declare AnonymousSafe(), RequirePermission(...) or RequirePolicy<T>() on it.",
                _toolName);

            return Refuse("no_rule", $"The tool '{Name}' was not run. It is not set up for use on this site. Do not call it again. Tell the user that this action was not done.");
        }

        if (definition.AccessRule.IsAnonymousSafe)
        {
            return await base.InvokeCoreAsync(arguments, cancellationToken);
        }

        AIToolAccessDecision decision;

        try
        {
            decision = await AuthorizeAsync(definition, arguments, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The AI tool '{ToolName}' was not run because the access of its caller could not be checked.", _toolName);

            return Refuse("access_error", $"The tool '{Name}' was not run. Whether the user may use it could not be checked. Tell the user that this action was not done and that the details are in the site's log.");
        }

        if (!decision.IsAllowed)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("The AI tool '{ToolName}' was not run because its caller may not make this call.", _toolName);
            }

            return Refuse("call_access", decision.Reason is null
                ? $"The tool '{Name}' was not run. The current user does not have access to do this. Tell the user that this action was not done because they do not have access to it."
                : $"The tool '{Name}' was not run. {decision.Reason}");
        }

        arguments.SetAuthorizedRecord(decision.Record);

        return await base.InvokeCoreAsync(arguments, cancellationToken);
    }

    private static async ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolDefinitionEntry definition, AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        // The tool is a singleton, so the only services that belong to this call are the ones that came with it.
        var services = arguments.Services
            ?? throw new InvalidOperationException($"The call of the AI tool '{definition.Name}' carries no services. Set '{nameof(AIFunctionArguments)}.{nameof(AIFunctionArguments.Services)}'.");

        var user = services.GetRequiredService<IUserAccessor>().User;
        var context = new AIToolAccessContext(definition, user, arguments, services);

        return await services.GetRequiredService<IAIToolCallAuthorizer>().AuthorizeAsync(context, cancellationToken)
            ?? throw new InvalidOperationException($"The access check of the AI tool '{definition.Name}' gave no decision.");
    }

    private static string Refuse(string reason, string message)
    {
        AITelemetry.ToolDenials.Add(1, new KeyValuePair<string, object>(AITelemetry.ReasonTag, reason));
        AIToolInvocation.ReportFailure();

        return message;
    }
}
