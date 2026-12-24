using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// The function-invoking chat client, which also marks the results of the calls that did not run to completion (see
/// <see cref="ToolCallFailures"/>). For a call to a tool the request does not offer, the text of the result is all that
/// <see cref="FunctionInvokingChatClient"/> itself tells apart from the result of a tool that worked.
/// </summary>
internal sealed class FailureMarkingFunctionInvokingChatClient : FunctionInvokingChatClient
{
    /// <summary>
    /// Initializes a new instance of the <see cref="FailureMarkingFunctionInvokingChatClient"/> class.
    /// </summary>
    /// <param name="innerClient">The client that asks the model.</param>
    /// <param name="loggerFactory">The logger factory, or <see langword="null"/>.</param>
    /// <param name="services">The services the tools get.</param>
    public FailureMarkingFunctionInvokingChatClient(
        IChatClient innerClient,
        ILoggerFactory loggerFactory,
        IServiceProvider services)
        : base(innerClient, loggerFactory, services)
    {
    }

    /// <inheritdoc />
    protected override IList<ChatMessage> CreateResponseMessages(ReadOnlySpan<FunctionInvocationResult> results)
    {
        var messages = base.CreateResponseMessages(results);

        foreach (var invocation in results)
        {
            if (invocation.Status == FunctionInvocationStatus.RanToCompletion)
            {
                continue;
            }

            foreach (var result in messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>())
            {
                if (result.CallId == invocation.CallContent.CallId)
                {
                    ToolCallFailures.Mark(result);
                }
            }
        }

        return messages;
    }
}
