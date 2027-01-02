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
/// A model that keeps making calls the gate refuses is answered a few times (<c>MaximumRefusedRounds</c>); after that the
/// run ends without another round: the calls of the last round are returned with their results (each refused one with
/// <see cref="ToolApprovalRequests.RefusedReason"/>), so a refused call is never shown to a person as an approval card.
/// </para>
/// <para>
/// A call the gate allows is asked about as before, and the gate decides it again when it runs after the approval. The
/// request carries the sentence its tool writes for the person, when it writes one (see
/// <see cref="AIToolBuilder{TTool}.WithApprovalSummary(Func{AIFunctionArguments, CancellationToken, ValueTask{ToolApprovalSummary}})"/>).
/// </para>
/// </remarks>
internal sealed class ToolApprovalAccessCheckChatClient : DelegatingChatClient
{
#pragma warning disable MEAI001 // Tool approvals are a preview API of Microsoft.Extensions.AI.

    // A model that keeps making calls the caller may not make is answered this many times; the next such round ends the
    // run instead of asking the model again.
    private const int MaximumRefusedRounds = 3;

    // The result of a call that needed no approval, in the round that ends the run: it was not run either.
    private const string NotRunReason = "This call was not run, because this reply was ended after repeated calls the current user does not have access to make. Tell the user what was not done.";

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
            MarkResultsOfRejectedCalls(response.Messages.SelectMany(message => message.Contents), GetRejectedCallIds(history));

            var requests = GetApprovalRequests(response.Messages.SelectMany(message => message.Contents));
            var (answers, ending) = await AnswerRefusedRequestsAsync(requests, options, round, cancellationToken);

            if (ending is not null)
            {
                // The model keeps making calls that are refused: the run ends here, nobody is asked, and the calls of
                // this round are returned with their results.
                response.Messages = [.. answered, .. WithoutApprovalRequests(response.Messages), .. ending];

                return response;
            }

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
            var rejectedCallIds = GetRejectedCallIds(history);

            await foreach (var update in base.GetStreamingResponseAsync(history, options, cancellationToken))
            {
                MarkResultsOfRejectedCalls(update.Contents, rejectedCallIds);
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
            var (answers, ending) = await AnswerRefusedRequestsAsync(requests, options, round, cancellationToken);

            if (answers is null && ending is null)
            {
                foreach (var update in held)
                {
                    yield return update;
                }

                yield break;
            }

            // Nobody needs to be asked about this round: what the held updates carry besides the requests goes out.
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

            if (ending is not null)
            {
                // The model keeps making calls that are refused: the run ends here, and the calls of this round go out
                // with their results.
                foreach (var message in ending)
                {
                    yield return new ChatResponseUpdate(message.Role, message.Contents)
                    {
                        MessageId = message.MessageId,
                    };
                }

                yield break;
            }

            // The run goes on with the answers.
            history.AddRange(updates.ToChatResponse().Messages);
            history.Add(answers);
        }
    }

    /// <summary>
    /// Checks the calls of a round that wait for a person. When every one the gate would refuse is refused, and no other
    /// call waits for a person, returns the message that answers the round, or, once the model made refused calls in too
    /// many rounds, the messages that end the run; otherwise marks the refused ones and returns neither, so the round goes
    /// to a person.
    /// </summary>
    private async Task<(ChatMessage Answers, List<ChatMessage> Ending)> AnswerRefusedRequestsAsync(
        List<ToolApprovalRequestContent> requests,
        ChatOptions options,
        int round,
        CancellationToken cancellationToken)
    {
        if (requests.Count == 0 || options?.Tools is not { Count: > 0 } tools)
        {
            return default;
        }

        var refused = new HashSet<ToolApprovalRequestContent>();

        foreach (var request in requests)
        {
            if (request.ToolCall is FunctionCallContent call && GetCheckedTool(call, tools) is { } subject)
            {
                ToolApprovalRequests.SetTool(request, subject);
            }

            if (ToolApprovalRequests.NeedsNoApproval(request))
            {
                continue;
            }

            var check = await CheckAsync(_services, request.ToolCall as FunctionCallContent, tools, cancellationToken);

            if (check.IsRefused)
            {
                refused.Add(request);
            }
            else if (check.Summary is not null)
            {
                ToolApprovalRequests.SetSummary(request, check.Summary);
            }
        }

        if (refused.Count == 0)
        {
            return default;
        }

        // The calls of a round go out as approval requests when any of them needs an approval; the ones whose tools need
        // none are marked only after this client, so they are marked here too: a round whose other calls need no
        // approval is answered here rather than shown to a person with nothing to decide.
        ToolApprovalRequests.MarkCallsThatNeedNoApproval(requests, tools);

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

            return default;
        }

        if (round >= MaximumRefusedRounds)
        {
            // The model keeps making calls that are refused. A refused call is never shown to a person, and asking the
            // model again may never end: the run ends with the calls of this round and their results. Nothing is run,
            // and each refused call was audited once, when it was checked.
            return (null, EndRun(requests, refused));
        }

        return (new ChatMessage(
            ChatRole.User,
            [.. requests.Select(request => refused.Contains(request)
                ? request.CreateResponse(approved: false, reason: ToolApprovalRequests.RefusedReason)
                : request.CreateResponse(approved: true))]), null);
    }

    /// <summary>
    /// Builds the messages that end a run: the calls of the round, and a result for each that says it was not run.
    /// </summary>
    private static List<ChatMessage> EndRun(List<ToolApprovalRequestContent> requests, HashSet<ToolApprovalRequestContent> refused)
    {
        var calls = new List<AIContent>(requests.Count);
        var results = new List<AIContent>(requests.Count);

        foreach (var request in requests)
        {
            var call = (FunctionCallContent)request.ToolCall;

            calls.Add(call);
            results.Add(ToolCallFailures.Mark(new FunctionResultContent(call.CallId, refused.Contains(request) ? ToolApprovalRequests.RefusedReason : NotRunReason)));
        }

        return
        [
            new ChatMessage(ChatRole.Assistant, calls) { MessageId = Guid.NewGuid().ToString("N") },
            new ChatMessage(ChatRole.Tool, results) { MessageId = Guid.NewGuid().ToString("N") },
        ];
    }

    /// <summary>
    /// Gets the ids of the calls the request rejects: the ones refused here, and the ones the request came with.
    /// </summary>
    private static HashSet<string> GetRejectedCallIds(List<ChatMessage> messages)
    {
        return messages
            .SelectMany(message => message.Contents)
            .OfType<ToolApprovalResponseContent>()
            .Where(response => !response.Approved)
            .Select(response => response.ToolCall.CallId)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Marks the results of rejected calls as failed: such a call never ran, and the function-invoking client gives it a
    /// result that only its text tells from the result of a tool that worked.
    /// </summary>
    private static void MarkResultsOfRejectedCalls(IEnumerable<AIContent> contents, HashSet<string> rejectedCallIds)
    {
        if (rejectedCallIds.Count == 0)
        {
            return;
        }

        foreach (var result in contents.OfType<FunctionResultContent>())
        {
            if (rejectedCallIds.Contains(result.CallId))
            {
                ToolCallFailures.Mark(result);
            }
        }
    }

    /// <summary>
    /// Determines whether the gate would refuse a call, and audits the refusal; for an allowed call a person is about to
    /// be asked about, gets the sentence the tool writes for them (see
    /// <see cref="AIToolDefinitionEntry.ApprovalSummaryWriter"/>). Only a call to a function whose access check is known
    /// is checked; any other call is left to the person and to the checks that run after the approval. A client that
    /// runs its own tool loop asks it before it asks a person to approve a round of calls.
    /// </summary>
    /// <param name="services">The services of the request.</param>
    /// <param name="call">The call.</param>
    /// <param name="tools">The tools the request offers.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether the call is refused, and the sentence for the person when it is not and its tool wrote one.</returns>
    internal static async Task<(bool IsRefused, ToolApprovalSummary Summary)> CheckAsync(IServiceProvider services, FunctionCallContent call, IEnumerable<AITool> tools, CancellationToken cancellationToken)
    {
        if (call is null || tools is null)
        {
            return default;
        }

        if (GetCheckedFunction(call, tools) is not { Subject: { } subject } function)
        {
            return default;
        }

        var logger = services?.GetService<ILoggerFactory>()?.CreateLogger<ToolApprovalAccessCheckChatClient>() ?? (ILogger)NullLogger.Instance;

        if (subject.Rule?.IsAnonymousSafe == true)
        {
            return (false, await WriteSummaryAsync(services, call, function, authorizedRecord: null, logger, cancellationToken));
        }

        var caller = AIToolCaller.From(services?.GetService<IUserAccessor>());
        var arguments = new AIFunctionArguments(call.Arguments) { Services = services };
        string reason = null;
        object authorizedRecord = null;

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
                else
                {
                    authorizedRecord = decision.Record;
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
            return (false, await WriteSummaryAsync(services, call, function, authorizedRecord, logger, cancellationToken));
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("The call of the AI tool '{ToolName}' was refused before anyone was asked to approve it, because its caller may not make it.", subject.Name);
        }

        AITelemetry.ToolDenials.Add(1, new KeyValuePair<string, object>(AITelemetry.ReasonTag, reason));

        await AIToolAuditor.RecordCallAsync(services, subject, caller, AIToolAuditOutcome.Denied, reason, arguments, logger, cancellationToken);

        return (true, null);
    }

    /// <summary>
    /// Gets the sentence a tool writes for the person who is asked to approve an allowed call, or
    /// <see langword="null"/> when the call needs no approval, or the tool writes none. A function that fails leaves the
    /// card as it is without one: the person is still asked, with the arguments of the call.
    /// </summary>
    /// <param name="services">The services of the request.</param>
    /// <param name="call">The call.</param>
    /// <param name="function">The function the call is for.</param>
    /// <param name="authorizedRecord">The record the access check authorized, or <see langword="null"/>.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private static async Task<ToolApprovalSummary> WriteSummaryAsync(
        IServiceProvider services,
        FunctionCallContent call,
        AccessCheckedAIFunction function,
        object authorizedRecord,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (function.Subject.Definition?.ApprovalSummaryWriter is not { } writer || function.GetService<ApprovalRequiredAIFunction>() is null)
        {
            return null;
        }

        // The function gets arguments of its own, so it cannot change the call the person is asked about.
        var arguments = new AIFunctionArguments(call.Arguments is null ? null : new Dictionary<string, object>(call.Arguments))
        {
            Services = services,
        };

        arguments.SetAuthorizedRecord(authorizedRecord);

        try
        {
            return await writer(arguments, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The approval summary of a call of the AI tool '{ToolName}' could not be written, so the person is asked with the arguments alone.", function.Subject.Name);

            return null;
        }
    }

    /// <summary>
    /// Gets the tool a call is for, or <see langword="null"/> when its access check is not known.
    /// </summary>
    private static AIToolAccessSubject GetCheckedTool(FunctionCallContent call, IEnumerable<AITool> tools)
    {
        return GetCheckedFunction(call, tools)?.Subject;
    }

    /// <summary>
    /// Gets the function a call is for, or <see langword="null"/> when its access check is not known. A name more than
    /// one tool shares is left alone: which of them answers the call is not known here.
    /// </summary>
    private static AccessCheckedAIFunction GetCheckedFunction(FunctionCallContent call, IEnumerable<AITool> tools)
    {
        var namedTools = tools.Where(tool => string.Equals(tool.Name, call.Name, StringComparison.Ordinal)).Take(2).ToArray();

        return namedTools.Length == 1 && namedTools[0] is AccessCheckedAIFunction { Subject: not null } function
            ? function
            : null;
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
