using System.Security.Cryptography;
using System.Text;
using CrestApps.Core.AI.Models;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// Marks the tool approval requests (<see cref="ToolApprovalRequestContent"/>) whose call needs no approval of its
/// own. Once one call of a round of tool calls requires an approval, Microsoft.Extensions.AI's function-invoking chat
/// client asks for an approval of every call of the round, and a completion client that runs its own tool-calling loop
/// does the same. The mark lets whatever shows the requests to a person leave those calls out, and the run that
/// resumes approve them itself.
/// </summary>
/// <remarks>
/// <para>
/// A request is marked where it is made, from the tools of that very request: an agent has tools of its own, so the
/// name of a tool does not say whether a call to it needs an approval. Only a call to a function the server runs, and
/// that does not require an approval, is marked. Any other request, including one for a tool the client runs, a tool
/// the request does not offer, or a name that more than one kind of tool of the request shares, keeps asking.
/// </para>
/// <para>
/// The run that resumes checks the marked calls again against its own tools: a call whose tool requires an approval by
/// then is rejected, not run, so a call never runs unasked once its tool asks. A completion client that runs tools calls
/// <see cref="MarkCallsThatNeedNoApproval"/> on what it returns and <see cref="RejectApprovalsThatNowNeedAPerson"/> on
/// what it receives.
/// </para>
/// </remarks>
public static class ToolApprovalRequests
{
    /// <summary>
    /// The key of the additional property that marks a request whose call needs no approval of its own.
    /// </summary>
    public const string NeedsNoApprovalProperty = "crestapps.needs_no_approval";

    /// <summary>
    /// The reason given to the model for a call that needed no approval when its round paused, and whose tool requires
    /// one by the time the run resumes.
    /// </summary>
    public const string NowRequiresApprovalReason = "This tool now requires a person's approval, so the call was not run.";

    /// <summary>
    /// The reason given to the model for a call a person did not allow, and all that later turns tell it about the call.
    /// What Microsoft.Extensions.AI says alone depends on its version: that the call was rejected, which a model takes for
    /// an error and makes the call again at once, or that it must never be retried, so the model refuses a person who
    /// asks for it later.
    /// </summary>
    public const string NotAllowedReason = "The user was asked and chose not to allow this call, so it was not run. That is their decision, not an error. Do not make this call again in this reply, and do not try the same in another way: tell the user that it was not done. If the user asks for it in a later message, make the call again: they are then asked to allow it.";

    /// <summary>
    /// The reason given to the model for a call a person was asked about and did not answer, such as when a client resumes
    /// the run with only some of the answers. The call is not run, but nobody decided against it.
    /// </summary>
    public const string NotAnsweredReason = "The user was asked to allow this call and did not answer, so it was not run. They did not decide against it. Do not make this call again in this reply: tell the user that it was not done because it was not answered. If the user asks for it in a later message, make the call again: they are then asked to allow it.";

    /// <summary>
    /// The key of the additional property that marks a request whose call the access gate would refuse, so it is refused
    /// without asking a person (see <see cref="RefusedReason"/>).
    /// </summary>
    public const string RefusedProperty = "crestapps.refused";

    /// <summary>
    /// The key of the additional property that holds what the tool of a request is.
    /// </summary>
    private const string ToolTypeProperty = "crestapps.tool_type";

    /// <summary>
    /// The key of the additional property that holds what the tool of a request does.
    /// </summary>
    private const string ToolKindProperty = "crestapps.tool_kind";

    /// <summary>
    /// The key of the additional property that tells the tool of a request from another one of the same name.
    /// </summary>
    private const string ToolIdentityProperty = "crestapps.tool_identity";

    /// <summary>
    /// The key of the additional property that holds the approval summary of a request.
    /// </summary>
    private const string SummaryProperty = "crestapps.approval_summary";

    /// <summary>
    /// The most characters of the sentence of an approval summary that are kept.
    /// </summary>
    public const int MaxSummaryLength = 500;

    /// <summary>
    /// The reason given to the model for a call the access gate refused before anyone was asked to approve it.
    /// </summary>
    public const string RefusedReason = "The current user does not have access to make this call, so it was not run and nobody was asked to allow it. Do not make this call again in this reply. Tell the user that this action was not done because they do not have access to it.";

    /// <summary>
    /// Gets the reason to give to the model for the answer to an approval request.
    /// </summary>
    /// <param name="approved">Whether the call was approved.</param>
    /// <param name="wasAnswered">Whether the person answered the request.</param>
    /// <returns>The reason, or <see langword="null"/> when the call was approved.</returns>
    public static string GetRejectionReason(bool approved, bool wasAnswered)
    {
        if (approved)
        {
            return null;
        }

        return wasAnswered
            ? NotAllowedReason
            : NotAnsweredReason;
    }

    /// <summary>
    /// Gets the result of a tool call as a later request tells it to the model. A call that a person did not allow, or
    /// that was not run for another reason given here, gets that reason alone, whatever Microsoft.Extensions.AI answered
    /// for it: some versions put before the reason that the call must never be retried, and the model would then refuse a
    /// person who changed their mind and asks for it again.
    /// </summary>
    /// <param name="call">The tool call, which has a result.</param>
    /// <returns>The result for the model.</returns>
    public static string GetResultForModel(ChatTurnToolCall call)
    {
        ArgumentNullException.ThrowIfNull(call);

        if (call.Status is not (ChatTurnToolCallStatus.Rejected or ChatTurnToolCallStatus.Failed))
        {
            return call.Result ?? string.Empty;
        }

        if (HasReason(call, NowRequiresApprovalReason))
        {
            return NowRequiresApprovalReason;
        }

        if (HasReason(call, RefusedReason))
        {
            return RefusedReason;
        }

        // Any other call that failed was run, and its result says what went wrong.
        if (call.Status == ChatTurnToolCallStatus.Failed)
        {
            return call.Result ?? string.Empty;
        }

        return HasReason(call, NotAnsweredReason)
            ? NotAnsweredReason
            : NotAllowedReason;
    }

    /// <summary>
    /// Marks each tool approval request among the contents whose call is to a function of <paramref name="tools"/>
    /// that does not require an approval. When several tools share the call's name, the request is marked only when
    /// each of them is such a function, so a call never skips the approval of the tool that would answer it.
    /// </summary>
    /// <param name="contents">The contents of a response message or of a streaming update.</param>
    /// <param name="tools">The tools of the request that made the calls.</param>
#pragma warning disable MEAI001 // Tool approvals are a preview API of Microsoft.Extensions.AI.
    public static void MarkCallsThatNeedNoApproval(IEnumerable<AIContent> contents, IEnumerable<AITool> tools)
    {
        if (contents is null || tools is null)
        {
            return;
        }

        foreach (var content in contents)
        {
            if (content is not ToolApprovalRequestContent { ToolCall: FunctionCallContent call } request)
            {
                continue;
            }

            var namedTools = GetToolsNamed(tools, call.Name);

            if (namedTools.Length == 0 || !AreFunctionsThatNeedNoApproval(namedTools))
            {
                continue;
            }

            request.AdditionalProperties ??= new AdditionalPropertiesDictionary();
            request.AdditionalProperties[NeedsNoApprovalProperty] = true;
        }
    }

    /// <summary>
    /// Creates the approval request that the run that resumes answers itself for a call that needed no approval of its
    /// own when its round paused. The request is marked, so <see cref="RejectApprovalsThatNowNeedAPerson"/> can check the
    /// call again against the tools of the run that resumes.
    /// </summary>
    /// <param name="requestId">The id of the request.</param>
    /// <param name="call">The tool call.</param>
    /// <returns>The marked approval request.</returns>
    public static ToolApprovalRequestContent CreateRequestForCallThatNeedsNoApproval(string requestId, FunctionCallContent call)
    {
        return new ToolApprovalRequestContent(requestId, call)
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [NeedsNoApprovalProperty] = true,
            },
        };
    }

    /// <summary>
    /// Rejects each approval that the run that resumes gave itself to a marked call (see
    /// <see cref="CreateRequestForCallThatNeedsNoApproval"/>) when a tool of the call's name, in the tools of the run that
    /// resumes, requires an approval or is one the client runs. The call is not run, the model reads
    /// <see cref="NowRequiresApprovalReason"/>, and a person is asked when the model calls the tool again. A marked call
    /// the access gate refused before anyone was asked (marked with <see cref="RefusedProperty"/>) is rejected with
    /// <see cref="RefusedReason"/> instead. An approval a person gave is left as it is, unless they were asked about a
    /// tool the client runs and the name is now that of a tool the server runs, or the other way around, or the name now
    /// belongs to a tool of another source, such as another MCP connection or another tool instance: that call is rejected
    /// too, since nobody was asked about the tool that would answer it.
    /// </summary>
    /// <param name="messages">The messages of the run that resumes. A rejection replaces the approval in its message.</param>
    /// <param name="tools">The tools of the run that resumes.</param>
    public static void RejectApprovalsThatNowNeedAPerson(IEnumerable<ChatMessage> messages, IEnumerable<AITool> tools)
    {
        if (messages is null || tools is null)
        {
            return;
        }

        var history = messages.Where(message => message is not null).ToArray();
        var checkedRequests = new Dictionary<string, ToolApprovalRequestContent>(StringComparer.Ordinal);

        foreach (var request in history.SelectMany(message => message.Contents).OfType<ToolApprovalRequestContent>())
        {
            if (request.ToolCall is FunctionCallContent && (NeedsNoApproval(request) || GetToolType(request) is not null))
            {
                checkedRequests.TryAdd(request.RequestId, request);
            }
        }

        if (checkedRequests.Count == 0)
        {
            return;
        }

        foreach (var message in history)
        {
            for (var index = 0; index < message.Contents.Count; index++)
            {
                if (message.Contents[index] is not ToolApprovalResponseContent { Approved: true } response ||
                    !checkedRequests.TryGetValue(response.RequestId, out var request))
                {
                    continue;
                }

                var namedTools = GetToolsNamed(tools, ((FunctionCallContent)request.ToolCall).Name);

                var isRejected = NeedsNoApproval(request)
                    ? namedTools.Length > 0 && !AreFunctionsThatNeedNoApproval(namedTools)
                    : namedTools.Any(tool => IsClientTool(tool) != (GetToolType(request) == AIToolAccessSubjectType.ClientTool) || IsAnotherTool(tool, request));

                if (isRejected)
                {
                    message.Contents[index] = request.CreateResponse(approved: false, reason: IsRefused(request) ? RefusedReason : NowRequiresApprovalReason);
                }
            }
        }
    }

    /// <summary>
    /// Determines whether a tool approval request was marked as one whose call needs no approval of its own.
    /// </summary>
    /// <param name="request">The tool approval request.</param>
    /// <returns><see langword="true"/> when the call needs no approval of its own.</returns>
    public static bool NeedsNoApproval(ToolApprovalRequestContent request)
    {
        return request?.AdditionalProperties is not null &&
            request.AdditionalProperties.TryGetValue(NeedsNoApprovalProperty, out var value) &&
            value is true;
    }

    /// <summary>
    /// Determines whether a tool approval request was marked as one whose call the access gate refused before anyone was
    /// asked.
    /// </summary>
    /// <param name="request">The tool approval request.</param>
    /// <returns><see langword="true"/> when the call was refused.</returns>
    public static bool IsRefused(ToolApprovalRequestContent request)
    {
        return request?.AdditionalProperties is not null &&
            request.AdditionalProperties.TryGetValue(RefusedProperty, out var value) &&
            value is true;
    }

    /// <summary>
    /// Keeps with an approval request the tool it asks about: for the audit record of a call a person rejects, and so that
    /// the run that resumes calls no other tool of the same name (see <see cref="RejectApprovalsThatNowNeedAPerson"/>).
    /// </summary>
    /// <param name="request">The tool approval request.</param>
    /// <param name="subject">The tool.</param>
    public static void SetTool(ToolApprovalRequestContent request, AIToolAccessSubject subject)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(subject);

        request.AdditionalProperties ??= [];
        request.AdditionalProperties[ToolTypeProperty] = subject.Type;
        request.AdditionalProperties[ToolKindProperty] = subject.Kind;
        request.AdditionalProperties[ToolIdentityProperty] = GetIdentity(subject);
    }

    /// <summary>
    /// Copies the tool an approval request asks about (see <see cref="SetTool"/>) to the stored call.
    /// </summary>
    /// <param name="request">The tool approval request.</param>
    /// <param name="call">The stored call.</param>
    public static void CopyTool(ToolApprovalRequestContent request, ChatTurnToolCall call)
    {
        ArgumentNullException.ThrowIfNull(call);

        if (request?.AdditionalProperties is not { } properties)
        {
            return;
        }

        if (properties.TryGetValue(ToolTypeProperty, out var type) && type is AIToolAccessSubjectType toolType)
        {
            call.ToolType = toolType;
        }

        if (properties.TryGetValue(ToolKindProperty, out var kind) && kind is AIToolKind toolKind)
        {
            call.ToolKind = toolKind;
        }

        if (properties.TryGetValue(ToolIdentityProperty, out var identity) && identity is string toolIdentity)
        {
            call.ToolIdentity = toolIdentity;
        }
    }

    /// <summary>
    /// Copies the tool a stored call was kept with to the approval request made again for it by the run that resumes.
    /// </summary>
    /// <param name="call">The stored call.</param>
    /// <param name="request">The tool approval request.</param>
    public static void CopyTool(ChatTurnToolCall call, ToolApprovalRequestContent request)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(request);

        if (call.ToolType is not { } toolType)
        {
            return;
        }

        request.AdditionalProperties ??= [];
        request.AdditionalProperties[ToolTypeProperty] = toolType;

        if (call.ToolKind is { } toolKind)
        {
            request.AdditionalProperties[ToolKindProperty] = toolKind;
        }

        if (!string.IsNullOrEmpty(call.ToolIdentity))
        {
            request.AdditionalProperties[ToolIdentityProperty] = call.ToolIdentity;
        }
    }

    /// <summary>
    /// Keeps with an approval request the sentence that tells the person what the call would do (see
    /// <see cref="ToolApprovalSummary"/>). The sentence is kept as one line of at most <see cref="MaxSummaryLength"/>
    /// characters, and each line below it as one line too. A sentence with nothing to read removes the one the request had.
    /// </summary>
    /// <param name="request">The tool approval request.</param>
    /// <param name="summary">The sentence and the lines below it, as plain text, or <see langword="null"/>.</param>
    public static void SetSummary(ToolApprovalRequestContent request, ToolApprovalSummary summary)
    {
        ArgumentNullException.ThrowIfNull(request);

        var text = ToSingleLine(summary?.Text, MaxSummaryLength);

        if (text is null)
        {
            request.AdditionalProperties?.Remove(SummaryProperty);

            return;
        }

        request.AdditionalProperties ??= [];
        request.AdditionalProperties[SummaryProperty] = string.Join('\n', summary.Items
            .Select(item => ToSingleLine(item, ToolApprovalSummary.MaxItemLength))
            .Where(item => item is not null)
            .Take(ToolApprovalSummary.MaxItems)
            .Prepend(text));
    }

    /// <summary>
    /// Gets the sentence that tells the person what the call of an approval request would do.
    /// </summary>
    /// <param name="request">The tool approval request.</param>
    /// <returns>The sentence, as plain text, with each line below it after a line break, or <see langword="null"/> when the
    /// request has none.</returns>
    public static string GetSummary(ToolApprovalRequestContent request)
    {
        return request?.AdditionalProperties is { } properties && properties.TryGetValue(SummaryProperty, out var value)
            ? value as string
            : null;
    }

    /// <summary>
    /// Makes a summary one line of readable text. A title in it can come from another user, so the bidirectional controls
    /// that show text in another order than it is written, and the tag characters, are removed. The joiners and direction
    /// marks some languages are written with stay (see <see cref="RemoteToolText.SanitizeContent"/>).
    /// </summary>
    /// <param name="summary">The summary.</param>
    /// <param name="maxLength">The most characters to keep.</param>
    /// <returns>The line, cut and marked when it is too long, or <see langword="null"/> when nothing is left.</returns>
    private static string ToSingleLine(string summary, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(summary))
        {
            return null;
        }

        var builder = new StringBuilder();
        var needsSpace = false;

        foreach (var character in RemoteToolText.SanitizeContent(summary))
        {
            if (char.IsWhiteSpace(character) || char.IsControl(character))
            {
                needsSpace = builder.Length > 0;

                continue;
            }

            if (needsSpace)
            {
                builder.Append(' ');
                needsSpace = false;
            }

            builder.Append(character);

            if (builder.Length > maxLength)
            {
                // The mark takes the place of the last character, and a character made of two is never cut in half.
                builder.Length = char.IsHighSurrogate(builder[maxLength - 2])
                    ? maxLength - 2
                    : maxLength - 1;
                builder.Append('…');

                break;
            }
        }

        return builder.Length > 0
            ? builder.ToString()
            : null;
    }

    /// <summary>
    /// Gets a value that tells a tool from another one of the same name. Clients read stored calls, so it is a hash: it
    /// doesn't give away the id of the connection or record the tool comes from.
    /// </summary>
    private static string GetIdentity(AIToolAccessSubject subject)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(subject.Key)), 0, 16);
    }

    /// <summary>
    /// Determines whether a tool is not the one an approval request asked about. A request kept by an earlier version
    /// doesn't say which tool it was, and a tool without an access check is not known by its source.
    /// </summary>
    private static bool IsAnotherTool(AITool tool, ToolApprovalRequestContent request)
    {
        return request.AdditionalProperties is { } properties &&
            properties.TryGetValue(ToolIdentityProperty, out var value) &&
            value is string identity &&
            tool.GetService<AIToolAccessSubject>() is { } subject &&
            !string.Equals(GetIdentity(subject), identity, StringComparison.Ordinal);
    }

    private static AIToolAccessSubjectType? GetToolType(ToolApprovalRequestContent request)
    {
        return request.AdditionalProperties is { } properties &&
            properties.TryGetValue(ToolTypeProperty, out var type) &&
            type is AIToolAccessSubjectType toolType
                ? toolType
                : null;
    }

    /// <summary>
    /// Determines whether the client runs a tool: one offered as the client's, such as a page tool, or a declaration the
    /// server has no function for.
    /// </summary>
    private static bool IsClientTool(AITool tool)
    {
        return tool.GetService<AIToolAccessSubject>() is { } subject
            ? subject.Type == AIToolAccessSubjectType.ClientTool
            : tool is not AIFunction;
    }

    /// <summary>
    /// Determines whether the result of a tool call that was not run holds a reason.
    /// </summary>
    /// <param name="call">The tool call.</param>
    /// <param name="reason">The reason.</param>
    /// <returns><see langword="true"/> when the result holds the reason.</returns>
    private static bool HasReason(ChatTurnToolCall call, string reason)
    {
        return call.Result?.Contains(reason, StringComparison.Ordinal) == true;
    }

    /// <summary>
    /// Gets the tools that have the given name.
    /// </summary>
    /// <param name="tools">The tools.</param>
    /// <param name="name">The name.</param>
    /// <returns>The tools of that name.</returns>
    private static AITool[] GetToolsNamed(IEnumerable<AITool> tools, string name)
    {
        return tools
            .Where(tool => string.Equals(tool.Name, name, StringComparison.Ordinal))
            .ToArray();
    }

    /// <summary>
    /// Determines whether each tool is a function the server runs that does not require an approval.
    /// </summary>
    /// <param name="tools">The tools.</param>
    /// <returns><see langword="true"/> when no tool asks a person or is one the client runs.</returns>
    private static bool AreFunctionsThatNeedNoApproval(IEnumerable<AITool> tools)
    {
        return tools.All(tool => tool is AIFunction && tool.GetService<ApprovalRequiredAIFunction>() is null);
    }
#pragma warning restore MEAI001
}
