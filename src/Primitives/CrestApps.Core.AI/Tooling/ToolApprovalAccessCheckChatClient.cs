using System.Runtime.CompilerServices;
using CrestApps.Core.Security;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Sits on top of the function-invoking chat client and checks each call that waits for a person's approval with
/// <see cref="IAIToolAccessGate.CanCallAsync"/> before the person is asked. Without it, the approval of a tool whose
/// access depends on the call, such as a policy that looks at the record a call names, is asked first and the access is
/// checked only after the person approved, so a person could approve a call that is then refused.
/// </summary>
/// <remarks>
/// <para>
/// A call the gate would refuse is refused without asking: the refusal is audited, and the model is told
/// <see cref="ToolApprovalRequests.RefusedReason"/>. When no other call of the round waits for a person, the round is
/// answered here and the run goes on, so nobody sees an approval card. When another call of the round still waits for a
/// person, the refused call is marked as one that needs no approval (so it is not shown) and as refused, and the run that
/// resumes rejects it instead of running it (see <see cref="ToolApprovalRequests.RejectApprovalsThatNowNeedAPerson"/>).
/// </para>
/// <para>
/// A call the gate allows is asked about as before, and the gate decides it again when it runs after the approval.
/// </para>
/// </remarks>
internal sealed class ToolApprovalAccessCheckChatClient : DelegatingChatClient
{
#pragma warning disable MEAI001 // Tool approvals are a preview API of Microsoft.Extensions.AI.

    // A model that keeps making calls the caller may not make is answered this many times before the round is left
    // to a person, as it would be without this check.
    private const int MaximumRefusedRounds = 3;

    private readonly IServiceProvider _services;

    /// <summary>
    /// Initializes a new instance of the <see cref="ToolApprovalAccessCheckChatClient"/> class.
    /// </summary>
    /// <param name="innerClient">The function-invoking chat client.</param>
    /// <param name="services">The services of the request.</param>
    public ToolApprovalAccessCheckChatClient(IChatClient innerClient, IServiceProvider services)
        : base(innerClient)
    {
        _services = services;
    }

    /// <inheritdoc />
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions options = null, CancellationToken cancellationToken = default)
    {
        var history = messages.ToList();
        var answered = new List<ChatMessage>();

        for (var round = 0; ; round++)
        {
            var response = await base.GetResponseAsync(history, options, cancellationToken);
            var requests = GetApprovalRequests(response.Messages.SelectMany(message => message.Contents));
            var answers = await AnswerRefusedRequestsAsync(requests, options, round, cancellationToken);

            if (answers is null)
            {
                if (answered.Count > 0)
                {
                    response.Messages = [.. answered, .. response.Messages];
                }

                return response;
            }

            // Nobody needs to be asked about this round: it is answered here and the run goes on.
            history.AddRange(response.Messages);
            history.Add(answers);
            answered.AddRange(WithoutApprovalRequests(response.Messages));
        }
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var history = messages.ToList();

        for (var round = 0; ; round++)
        {
            var updates = new List<ChatResponseUpdate>();
            var held = new List<ChatResponseUpdate>();

            await foreach (var update in base.GetStreamingResponseAsync(history, options, cancellationToken))
            {
                updates.Add(update);

                // An update that asks for an approval is held until the round is over: whether a person is asked
                // depends on every call of the round.
                if (update.Contents.Any(content => content is ToolApprovalRequestContent))
                {
                    held.Add(update);

                    continue;
                }

                yield return update;
            }

            var requests = GetApprovalRequests(held.SelectMany(update => update.Contents));
            var answers = await AnswerRefusedRequestsAsync(requests, options, round, cancellationToken);

            if (answers is null)
            {
                foreach (var update in held)
                {
                    yield return update;
                }

                yield break;
            }

            // Nobody needs to be asked about this round: what the held updates carry besides the requests goes out, and
            // the run goes on with the answers.
            foreach (var update in held)
            {
                var contents = update.Contents.Where(content => content is not ToolApprovalRequestContent).ToList();

                if (contents.Count > 0)
                {
                    var remainder = update.Clone();
                    remainder.Contents = contents;

                    yield return remainder;
                }
            }

            history.AddRange(updates.ToChatResponse().Messages);
            history.Add(answers);
        }
    }

    /// <summary>
    /// Checks the calls of a round that wait for a person. When every one the gate would refuse is refused, and no other
    /// call waits for a person, returns the message that answers the round; otherwise marks the refused ones and returns
    /// <see langword="null"/>, so the round goes to a person.
    /// </summary>
    private async Task<ChatMessage> AnswerRefusedRequestsAsync(
        List<ToolApprovalRequestContent> requests,
        ChatOptions options,
        int round,
        CancellationToken cancellationToken)
    {
        if (requests.Count == 0 || options?.Tools is not { Count: > 0 } tools)
        {
            return null;
        }

        var refused = new HashSet<ToolApprovalRequestContent>();

        foreach (var request in requests)
        {
            if (!ToolApprovalRequests.NeedsNoApproval(request) &&
                await IsRefusedAsync(request, tools, cancellationToken))
            {
                refused.Add(request);
            }
        }

        if (refused.Count == 0)
        {
            return null;
        }

        var waitsForAPerson = requests.Any(request => !refused.Contains(request) && !ToolApprovalRequests.NeedsNoApproval(request));

        if (waitsForAPerson)
        {
            // The person is asked about the other calls only. The refused ones are not shown, and the run that resumes
            // rejects them.
            foreach (var request in refused)
            {
                request.AdditionalProperties ??= new AdditionalPropertiesDictionary();
                request.AdditionalProperties[ToolApprovalRequests.NeedsNoApprovalProperty] = true;
                request.AdditionalProperties[ToolApprovalRequests.RefusedProperty] = true;
            }

            return null;
        }

        if (round >= MaximumRefusedRounds)
        {
            // The model keeps making calls that are refused: the person is asked, and the gate refuses the call after
            // the approval, as it would without this check.
            return null;
        }

        return new ChatMessage(
            ChatRole.User,
            [.. requests.Select(request => refused.Contains(request)
                ? request.CreateResponse(approved: false, reason: ToolApprovalRequests.RefusedReason)
                : request.CreateResponse(approved: true))]);
    }

    /// <summary>
    /// Determines whether the gate would refuse a call. Only a call to a function whose access check is known is
    /// checked; any other call is left to the person and to the checks that run after the approval.
    /// </summary>
    private async Task<bool> IsRefusedAsync(ToolApprovalRequestContent request, IList<AITool> tools, CancellationToken cancellationToken)
    {
        if (request.ToolCall is not FunctionCallContent call)
        {
            return false;
        }

        var namedTools = tools.Where(tool => string.Equals(tool.Name, call.Name, StringComparison.Ordinal)).ToArray();

        // A name more than one tool shares is left alone: which of them answers the call is not known here.
        if (namedTools.Length != 1 || namedTools[0] is not AccessCheckedAIFunction { Subject: { } subject })
        {
            return false;
        }

        if (subject.Rule?.IsAnonymousSafe == true)
        {
            return false;
        }

        var services = _services;
        var logger = services?.GetService<ILoggerFactory>()?.CreateLogger<ToolApprovalAccessCheckChatClient>() ?? (ILogger)NullLogger.Instance;
        var caller = AIToolCaller.From(services?.GetService<IUserAccessor>());
        var arguments = new AIFunctionArguments(call.Arguments) { Services = services };
        string reason = null;

        if (subject.Rule is null)
        {
            reason = "no_rule";
        }
        else if (services?.GetService<IAIToolAccessGate>() is not { } gate)
        {
            // Without a gate no call that needs one is allowed when it runs.
            reason = "call_access";
        }
        else
        {
            try
            {
                var decision = await gate.CanCallAsync(subject, caller, arguments, cancellationToken);

                if (decision?.IsAllowed != true)
                {
                    reason = "call_access";
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Whether the caller may make a call of the AI tool '{ToolName}' could not be checked, so the call is refused without asking for an approval.", subject.Name);
                reason = "access_error";
            }
        }

        if (reason is null)
        {
            return false;
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("The call of the AI tool '{ToolName}' was refused before anyone was asked to approve it, because its caller may not make it.", subject.Name);
        }

        AITelemetry.ToolDenials.Add(1, new KeyValuePair<string, object>(AITelemetry.ReasonTag, reason));

        await AIToolAuditor.RecordCallAsync(services, subject, caller, AIToolAuditOutcome.Denied, reason, arguments, logger, cancellationToken);

        return true;
    }

    private static List<ToolApprovalRequestContent> GetApprovalRequests(IEnumerable<AIContent> contents)
    {
        return contents
            .OfType<ToolApprovalRequestContent>()
            .Where(request => request.ToolCall is FunctionCallContent)
            .ToList();
    }

    private static IEnumerable<ChatMessage> WithoutApprovalRequests(IEnumerable<ChatMessage> messages)
    {
        foreach (var message in messages)
        {
            var contents = message.Contents.Where(content => content is not ToolApprovalRequestContent).ToList();

            if (contents.Count == 0)
            {
                continue;
            }

            var copy = message.Clone();
            copy.Contents = contents;

            yield return copy;
        }
    }
#pragma warning restore MEAI001
}
