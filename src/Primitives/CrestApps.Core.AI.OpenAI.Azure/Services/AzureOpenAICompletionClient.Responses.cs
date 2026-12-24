using System.Diagnostics;
using System.Runtime.CompilerServices;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.OpenAI.Services;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Services;
using CrestApps.Core.AI.Tooling;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.OpenAI.Azure.Services;

public sealed partial class AzureOpenAICompletionClient
{
    /// <summary>
    /// Determines whether the request is sent to the Responses API instead of Chat Completions.
    /// </summary>
    /// <remarks>
    /// Reasoning models reject function tools combined with a reasoning effort on Chat Completions and accept that
    /// combination only on the Responses API. A connection whose <c>ChatApi</c> setting is <c>ChatCompletions</c> keeps
    /// every request on Chat Completions, for example in a region where the Responses API is not available yet.
    /// </remarks>
    /// <param name="connection">The connection that serves the request.</param>
    /// <param name="requestOptions">The resolved request options.</param>
    private bool UseResponsesApi(AIProviderConnectionEntry connection, AzureRequestOptions requestOptions)
    {
        if (requestOptions.Functions.Count == 0 || !OpenAIReasoningRoutingChatClient.RequiresResponsesApi(requestOptions.ResolvedOptions))
        {
            return false;
        }

        return OpenAIChatApis.GetChatApi(connection, _logger) != OpenAIChatApis.ChatCompletions;
    }

    private async Task<ChatResponse> CompleteWithResponsesApiAsync(IEnumerable<ChatMessage> messages, AICompletionContext context, AIDeployment deployment, AIProviderConnectionEntry connection, AzureRequestOptions requestOptions, CancellationToken cancellationToken)
    {
        try
        {
            var chatClient = await CreateResponsesChatClientAsync(deployment);
            var chatOptions = GetResponsesOptions(context, requestOptions);
            var prompts = GetResponsesPrompts(messages, context);

            // A call that needed no approval when its round paused is not run unasked once its tool requires one.
            ToolApprovalRequests.RejectApprovalsThatNowNeedAPerson(prompts, chatOptions.Tools);

            var response = await chatClient.GetResponseAsync(prompts, chatOptions, cancellationToken);

            foreach (var message in response.Messages)
            {
                ToolApprovalRequests.MarkCallsThatNeedNoApproval(message.Contents, chatOptions.Tools);
            }

            return response;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogCompletionFailure(ex, deployment, connection);
        }

        return null;
    }

    private async IAsyncEnumerable<ChatResponseUpdate> CompleteStreamingWithResponsesApiAsync(IEnumerable<ChatMessage> messages, AICompletionContext context, AIDeployment deployment, AIProviderConnectionEntry connection, AzureRequestOptions requestOptions, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var chatClient = await CreateResponsesChatClientAsync(deployment);
        var chatOptions = GetResponsesOptions(context, requestOptions);
        var prompts = GetResponsesPrompts(messages, context);
        var startTimestamp = Stopwatch.GetTimestamp();
        var receivedText = false;

        // A call that needed no approval when its round paused is not run unasked once its tool requires one.
        ToolApprovalRequests.RejectApprovalsThatNowNeedAPerson(prompts, chatOptions.Tools);

        chatClient.ClaimTurnSteering(chatOptions);

        await using var updates = chatClient
            .GetStreamingResponseAsync(prompts, chatOptions, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);

        while (true)
        {
            try
            {
                if (!await updates.MoveNextAsync())
                {
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogCompletionFailure(ex, deployment, connection);

                throw;
            }

            if (!receivedText && !string.IsNullOrEmpty(updates.Current.Text))
            {
                receivedText = true;

                AITelemetry.CompletionTimeToFirstToken.Record(
                    Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds,
                    new KeyValuePair<string, object>(AITelemetry.ClientTag, ClientName));
            }

            ToolApprovalRequests.MarkCallsThatNeedNoApproval(updates.Current.Contents, chatOptions.Tools);

            yield return updates.Current;
        }
    }

    /// <summary>
    /// Creates the client for a Responses API request.
    /// </summary>
    /// <remarks>
    /// The provider's chat client sends a request that carries function tools and a reasoning effort to the Responses
    /// API without storing the conversation, and the factory meters every round trip. Function invocation runs on top,
    /// so the tool calls of every round trip go to the Responses API as well.
    /// </remarks>
    /// <param name="deployment">The deployment that serves the request.</param>
    private ValueTask<IChatClient> CreateResponsesChatClientAsync(AIDeployment deployment)
    {
        return _clientFactory.CreateChatClientAsync(deployment, builder =>
        {
            // On top of the function invocation, as in NamedAICompletionClient: a call that waits for an approval is
            // checked before a person is asked.
            builder.UseToolApprovalAccessCheck();

            builder.Use((innerClient, services) =>
            {
                var functionInvokingClient = new FunctionInvokingChatClient(innerClient, _loggerFactory, services)
                {
                    MaximumIterationsPerRequest = _defaultOptions.MaximumIterationsPerRequest,
                };

                return functionInvokingClient.UseTextToolResults();
            });
            builder.UseTurnSteering();

            // Innermost, as in NamedAICompletionClient, so every round trip and the tool calls between them are traced.
            if (_defaultOptions.EnableOpenTelemetry)
            {
                builder.UseOpenTelemetry(_loggerFactory, CrestAppsTelemetry.AIClientSourceName, telemetry => telemetry.EnableSensitiveData = _defaultOptions.EnableSensitiveData);
            }
        });
    }

    private static ChatOptions GetResponsesOptions(AICompletionContext context, AzureRequestOptions requestOptions)
    {
        var chatOptions = new ChatOptions
        {
            Temperature = context.Temperature,
            TopP = context.TopP,
            FrequencyPenalty = context.FrequencyPenalty,
            PresencePenalty = context.PresencePenalty,
            MaxOutputTokens = context.MaxTokens,
            Reasoning = requestOptions.ResolvedOptions.Reasoning,
            Tools = [.. requestOptions.Functions, .. requestOptions.Declarations],
            ToolMode = ChatToolMode.Auto,
        };

        return chatOptions.AddUsageTracking(context, clientName: AzureOpenAIConstants.ClientName, defaultPurpose: AIUsagePurposes.Conversation);
    }

    /// <summary>
    /// Builds the Responses API prompts the way <see cref="AzureOpenAIChatMessageConverter"/> does for Chat Completions:
    /// the system message, then the user messages that carry content, the text of the assistant answers and the tool
    /// calls with their results, limited to the configured number of past messages.
    /// </summary>
    /// <remarks>
    /// Tool calls are kept only together with their results, because the Responses API rejects a function call without
    /// its result. A paused run's approval requests are kept too: the function-invoking client turns them into calls
    /// and results before anything reaches the service.
    /// <para>
    /// Unlike in the converter, tool calls and their results do not count toward the limit. A request that goes over
    /// several pages makes many of them, and they would push out the request itself.
    /// </para>
    /// </remarks>
    /// <param name="messages">The conversation messages.</param>
    /// <param name="context">The completion context.</param>
    private static List<ChatMessage> GetResponsesPrompts(IEnumerable<ChatMessage> messages, AICompletionContext context)
    {
        var source = messages.ToList();
        var history = new List<ChatMessage>();

        for (var index = 0; index < source.Count; index++)
        {
            var message = source[index];

            if (message.Role == ChatRole.User && (!string.IsNullOrEmpty(message.Text) || message.Contents.Count > 0))
            {
                history.Add(message);
            }
            else if (message.Role == ChatRole.Assistant && message.Contents.Any(IsApprovalRequest))
            {
                history.Add(message);
            }
            else if (IsAnsweredToolCallMessage(source, index))
            {
                // The calls and, in the next message, their results.
                history.Add(message);
                history.Add(source[++index]);
            }
            else if (message.Role == ChatRole.Assistant && !string.IsNullOrWhiteSpace(message.Text))
            {
                history.Add(new ChatMessage(ChatRole.Assistant, message.Text));
            }
        }

        var prompts = new List<ChatMessage>();

        if (!string.IsNullOrEmpty(context.SystemMessage))
        {
            prompts.Add(new ChatMessage(ChatRole.System, context.SystemMessage));
        }

        var firstKept = history.Count;
        var remaining = context.PastMessagesCount > 0
            ? context.PastMessagesCount.Value
            : int.MaxValue;

        // The cut is always at a message that counts, so it never separates a tool call from its result.
        while (firstKept > 0 && remaining > 0)
        {
            firstKept--;

            if (!AzureOpenAIChatMessageConverter.IsToolMessage(history[firstKept]))
            {
                remaining--;
            }
        }

        prompts.AddRange(history.Skip(firstKept));

        return prompts;
    }

#pragma warning disable MEAI001 // Tool approvals are a preview API of Microsoft.Extensions.AI.
    private static bool IsApprovalRequest(AIContent content)
    {
        return content is ToolApprovalRequestContent;
    }
#pragma warning restore MEAI001

    /// <summary>
    /// Determines whether a message holds only tool calls and the next message holds the result of each of them, so
    /// the pair can be sent to the service as it is.
    /// </summary>
    /// <param name="messages">The conversation messages.</param>
    /// <param name="index">The index of the message that may hold the tool calls.</param>
    /// <returns><see langword="true"/> when the message and the next one are a complete pair of calls and results.</returns>
    private static bool IsAnsweredToolCallMessage(List<ChatMessage> messages, int index)
    {
        var message = messages[index];

        if (message.Role != ChatRole.Assistant ||
            message.Contents.Count == 0 ||
            index + 1 >= messages.Count ||
            messages[index + 1].Role != ChatRole.Tool)
        {
            return false;
        }

        var resultIds = messages[index + 1].Contents
            .OfType<FunctionResultContent>()
            .Select(result => result.CallId)
            .ToHashSet(StringComparer.Ordinal);

        return message.Contents.All(content => content is FunctionCallContent call && resultIds.Contains(call.CallId)) &&
            resultIds.Count == message.Contents.Count &&
            messages[index + 1].Contents.All(content => content is FunctionResultContent);
    }
}
