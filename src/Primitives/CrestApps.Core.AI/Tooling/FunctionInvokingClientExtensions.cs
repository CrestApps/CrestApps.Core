#pragma warning disable MEAI001 // The realtime API from Microsoft.Extensions.AI is for evaluation purposes only.
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Extension methods that make function-invoking clients hand tool results to the model as text, and mark the results of
/// the calls that failed.
/// </summary>
public static class FunctionInvokingClientExtensions
{
    /// <summary>
    /// Runs the tool calls of a chat as <c>UseFunctionInvocation</c> does, traces and times each one, and marks the result
    /// of each call that failed (see <see cref="ToolCallFailures"/>), so the chat shows it as failed. Use it in place of
    /// <c>UseFunctionInvocation</c> for a client whose answer is shown to a person.
    /// </summary>
    /// <param name="builder">The chat client builder.</param>
    /// <param name="loggerFactory">The logger factory, or <see langword="null"/> to use the one of the services.</param>
    /// <param name="configure">Configures the function-invoking client, or <see langword="null"/>.</param>
    /// <returns>The builder.</returns>
    public static ChatClientBuilder UseToolInvocation(
        this ChatClientBuilder builder,
        ILoggerFactory loggerFactory = null,
        Action<FunctionInvokingChatClient> configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.Use((innerClient, services) =>
        {
            var client = new FailureMarkingFunctionInvokingChatClient(
                innerClient,
                loggerFactory ?? services.GetService<ILoggerFactory>(),
                services)
            {
                FunctionInvoker = (context, cancellationToken) => InvokeMarkingFailureAsync(context, normalize: false, cancellationToken),
            };

            configure?.Invoke(client);

            return client;
        });
    }

    /// <summary>
    /// Makes the client hand every tool result to the model through <see cref="AIToolResultText.Normalize"/>,
    /// so a result that renders itself reaches the model as its text rather than as serialized JSON. The result of a tool
    /// that reported a failure is marked (see <see cref="ToolCallFailures"/>).
    /// </summary>
    /// <param name="client">The function-invoking chat client.</param>
    /// <returns>The client, for chaining.</returns>
    public static FunctionInvokingChatClient UseTextToolResults(this FunctionInvokingChatClient client)
    {
        ArgumentNullException.ThrowIfNull(client);

        client.FunctionInvoker = (context, cancellationToken) => InvokeMarkingFailureAsync(context, normalize: true, cancellationToken);

        return client;
    }

    /// <summary>
    /// Makes the realtime client hand every tool result to the model through
    /// <see cref="AIToolResultText.Normalize"/>, so a result that renders itself reaches the model as its text
    /// rather than as serialized JSON.
    /// </summary>
    /// <param name="client">The function-invoking realtime client.</param>
    /// <returns>The client, for chaining.</returns>
    public static FunctionInvokingRealtimeClient UseTextToolResults(this FunctionInvokingRealtimeClient client)
    {
        ArgumentNullException.ThrowIfNull(client);

        client.FunctionInvoker = InvokeAsync;

        return client;
    }

    private static async ValueTask<object> InvokeAsync(FunctionInvocationContext context, CancellationToken cancellationToken)
    {
        var result = await AIToolInvocation.InvokeAsync(context.Function, context.Arguments, cancellationToken);

        return AIToolResultText.Normalize(result);
    }

    private static async ValueTask<object> InvokeMarkingFailureAsync(FunctionInvocationContext context, bool normalize, CancellationToken cancellationToken)
    {
        var outcome = await AIToolInvocation.InvokeWithOutcomeAsync(context.Function, context.Arguments, cancellationToken);
        var result = normalize
            ? AIToolResultText.Normalize(outcome.Result)
            : outcome.Result;

        // The client uses a result that is the content for this very call as it is.
        return outcome.Failed
            ? ToolCallFailures.Mark(new FunctionResultContent(context.CallContent.CallId, result))
            : result;
    }
}
