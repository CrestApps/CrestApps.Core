using System.Diagnostics;
using System.Runtime.CompilerServices;
using CrestApps.Core.AI.Handlers;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Invokes the tools the framework hands to a model, so every tool call is traced and timed the same way whichever
/// client runs the tool-calling loop.
/// </summary>
public static class AIToolInvocation
{
    /// <summary>
    /// The key under which a tool-calling loop that does not use <see cref="FunctionInvokingChatClient"/> puts the
    /// id of the tool call (a <see cref="string"/>) in <see cref="AIFunctionArguments.Context"/>, so the tool can
    /// read it with <see cref="GetCallId"/>.
    /// </summary>
    public const string CallIdContextKey = "CrestApps.Core.AI.ToolCallId";

    // Set for the duration of each invocation; a tool that turns its failure into a result marks it here.
    private static readonly AsyncLocal<FailureMark> _failure = new();

    /// <summary>
    /// Gets the id the model gave the tool call that is running, when the tool-calling loop makes it known: from
    /// <see cref="AIFunctionArguments.Context"/> (see <see cref="CallIdContextKey"/>), or from the function
    /// invocation of <see cref="FunctionInvokingChatClient"/>. Call it at the start of the tool, before the tool
    /// starts a completion of its own.
    /// </summary>
    /// <param name="arguments">The arguments the tool was invoked with.</param>
    /// <returns>The id of the tool call, or <see langword="null"/> when it is not known.</returns>
    public static string GetCallId(AIFunctionArguments arguments)
    {
        if (arguments?.Context is { } context &&
            context.TryGetValue(CallIdContextKey, out var value) &&
            value is string callId &&
            callId.Length > 0)
        {
            return callId;
        }

        return FunctionInvokingChatClient.CurrentContext?.CallContent?.CallId;
    }

    /// <summary>
    /// Invokes a tool in a <c>crestapps.tool.invoke</c> span and records its duration, source and outcome on
    /// <see cref="AITelemetry.ToolDuration"/>.
    /// </summary>
    /// <param name="function">The tool to invoke.</param>
    /// <param name="arguments">The arguments the model passed to it.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The tool's result, unchanged.</returns>
    public static ValueTask<object> InvokeAsync(AIFunction function, AIFunctionArguments arguments, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(function);

        return InvokeAsync(function, arguments, GetToolSource(function.Name), cancellationToken);
    }

    /// <summary>
    /// Invokes a tool that was not handed to a model by the orchestrator, such as one an MCP or WebMCP client
    /// called, in a <c>crestapps.tool.invoke</c> span, and records it on <see cref="AITelemetry.ToolDuration"/> under
    /// the given source.
    /// </summary>
    /// <param name="function">The tool to invoke.</param>
    /// <param name="arguments">The arguments the caller passed to it.</param>
    /// <param name="toolSource">The bounded <see cref="AITelemetry.ToolSourceTag"/> value, such as <c>mcp_server</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The tool's result, unchanged.</returns>
    public static async ValueTask<object> InvokeAsync(AIFunction function, AIFunctionArguments arguments, string toolSource, CancellationToken cancellationToken = default)
    {
        var outcome = await InvokeWithOutcomeAsync(function, arguments, toolSource, cancellationToken);

        return outcome.Result;
    }

    /// <summary>
    /// Invokes a tool the same way as <see cref="InvokeAsync(AIFunction, AIFunctionArguments, string, CancellationToken)"/>,
    /// and also says whether the tool reported a failure with <see cref="ReportFailure"/>, as a tool does when it
    /// refuses a call or hands its error back as its result. A caller that answers a client directly, such as the MCP
    /// server, uses it to mark that answer as an error.
    /// </summary>
    /// <param name="function">The tool to invoke.</param>
    /// <param name="arguments">The arguments the caller passed to it.</param>
    /// <param name="toolSource">The bounded <see cref="AITelemetry.ToolSourceTag"/> value, such as <c>mcp_server</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The tool's result, unchanged, and whether the tool reported a failure.</returns>
    public static async ValueTask<AIToolInvocationOutcome> InvokeWithOutcomeAsync(AIFunction function, AIFunctionArguments arguments, string toolSource, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(function);
        ArgumentException.ThrowIfNullOrEmpty(toolSource);

        using var activity = CrestAppsTelemetry.ActivitySource.StartActivity("crestapps.tool.invoke");
        activity?.SetTag(AITelemetry.ToolNameTag, function.Name);
        activity?.SetTag(AITelemetry.ToolSourceTag, toolSource);

        var startTimestamp = Stopwatch.GetTimestamp();
        var outcome = CrestAppsTelemetry.OutcomeOk;
        var failure = new FailureMark();

        _failure.Value = failure;

        try
        {
            var result = await function.InvokeAsync(arguments, cancellationToken);

            if (failure.Failed)
            {
                outcome = CrestAppsTelemetry.OutcomeError;
                activity?.SetStatus(ActivityStatusCode.Error);
            }

            return new AIToolInvocationOutcome(result, failure.Failed);
        }
        catch (Exception ex)
        {
            outcome = CrestAppsTelemetry.GetOutcome(ex);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message).AddException(ex);

            throw;
        }
        finally
        {
            AITelemetry.ToolDuration.Record(
                Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds,
                new KeyValuePair<string, object>(AITelemetry.ToolSourceTag, toolSource),
                new KeyValuePair<string, object>(CrestAppsTelemetry.OutcomeTag, outcome));
        }
    }

    /// <summary>
    /// Invokes a tool the same way as <see cref="InvokeAsync(AIFunction, AIFunctionArguments, CancellationToken)"/>, and
    /// also says whether the tool reported a failure, so a tool-calling loop can mark the result it returns.
    /// </summary>
    /// <param name="function">The tool to invoke.</param>
    /// <param name="arguments">The arguments the model passed to it.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The tool's result, unchanged, and whether the tool reported a failure.</returns>
    internal static ValueTask<AIToolInvocationOutcome> InvokeWithOutcomeAsync(AIFunction function, AIFunctionArguments arguments, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(function);

        return InvokeWithOutcomeAsync(function, arguments, GetToolSource(function.Name), cancellationToken);
    }

    /// <summary>
    /// Runs a call with a failure mark of its own, so the caller learns whether this call reported a failure. A failure
    /// is also passed on to the mark of the invocation around it.
    /// </summary>
    /// <param name="invoke">The call.</param>
    /// <returns>The result of the call and whether it reported a failure.</returns>
    internal static async ValueTask<(object Result, bool Failed, string RefusalReason)> InvokeTrackingFailureAsync(Func<ValueTask<object>> invoke)
    {
        var previous = _failure.Value;
        var failure = new FailureMark();

        _failure.Value = failure;

        try
        {
            var result = await invoke();

            return (result, failure.Failed, failure.RefusalReason);
        }
        finally
        {
            _failure.Value = previous;

            if (failure.Failed && previous is not null)
            {
                previous.Failed = true;
                previous.RefusalReason ??= failure.RefusalReason;
            }
        }
    }

    /// <summary>
    /// Marks the tool call in progress as failed. A tool that hands its failure back to the model as a result, so
    /// the model can recover, calls this so the call is still counted and traced as a failure.
    /// </summary>
    public static void ReportFailure()
    {
        if (_failure.Value is { } failure)
        {
            failure.Failed = true;
        }
    }

    /// <summary>
    /// Marks the tool call that is running as refused: the tool turned an access refusal into its result, as an agent
    /// does for a caller who may not call it. The call counts as failed, and its audit record is
    /// <see cref="AIToolAuditOutcome.Denied"/> with <paramref name="reason"/> instead of a failure.
    /// </summary>
    /// <param name="reason">The reason, such as <c>call_access</c>.</param>
    internal static void ReportRefusal(string reason)
    {
        if (_failure.Value is { } failure)
        {
            failure.Failed = true;
            failure.RefusalReason ??= reason;
        }
    }

    private sealed class FailureMark
    {
        public bool Failed { get; set; }

        public string RefusalReason { get; set; }
    }

    /// <summary>
    /// Gets where a tool comes from, read from the tool registry entries scoped for the current request.
    /// </summary>
    /// <param name="toolName">The name of the invoked tool.</param>
    /// <returns>The bounded tool source, or <c>unknown</c> when the tool was not handed over by the orchestrator.</returns>
    private static string GetToolSource(string toolName)
    {
        if (AIInvocationScope.Current?.CompletionContext?.AdditionalProperties.TryGetValue(FunctionInvocationAICompletionServiceHandler.ScopedEntriesKey, out var value) == true &&
            value is IReadOnlyList<ToolRegistryEntry> entries)
        {
            foreach (var entry in entries)
            {
                if (string.Equals(entry.Name, toolName, StringComparison.OrdinalIgnoreCase))
                {
                    return entry.Source switch
                    {
                        ToolRegistryEntrySource.McpServer => "mcp",
                        ToolRegistryEntrySource.System => "system",
                        ToolRegistryEntrySource.Agent => "agent",
                        ToolRegistryEntrySource.A2AAgent => "a2a",
                        _ => "local",
                    };
                }
            }
        }

        return "unknown";
    }
}
