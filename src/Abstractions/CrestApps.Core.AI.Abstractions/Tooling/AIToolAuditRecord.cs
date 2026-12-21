namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// One entry for the <see cref="IAIToolAuditSink"/>: a tool call that changes something or reaches outside the
/// application, or a call or offer the access gate refused. It holds no secrets: the caller is named by its identity
/// name, and the arguments are redacted with <see cref="AIToolAuditArguments.Redact"/>.
/// </summary>
public sealed class AIToolAuditRecord
{
    /// <summary>
    /// Gets or sets the name of the tool, or the summary of the tools when <see cref="Outcome"/> is
    /// <see cref="AIToolAuditOutcome.NotOffered"/>.
    /// </summary>
    public string ToolName { get; set; }

    /// <summary>
    /// Gets or sets what kind of tool it is: a code tool, a tool instance, an MCP tool, an agent...
    /// </summary>
    public AIToolAccessSubjectType SubjectType { get; set; }

    /// <summary>
    /// Gets or sets what the tool does.
    /// </summary>
    public AIToolKind Kind { get; set; }

    /// <summary>
    /// Gets or sets what became of the call or the offer.
    /// </summary>
    public AIToolAuditOutcome Outcome { get; set; }

    /// <summary>
    /// Gets or sets a short code for why the call was refused or failed, such as <c>call_access</c>, or
    /// <see langword="null"/>.
    /// </summary>
    public string Reason { get; set; }

    /// <summary>
    /// Gets or sets how far the caller is trusted.
    /// </summary>
    public AIToolCallerTrust CallerTrust { get; set; }

    /// <summary>
    /// Gets or sets the identity name of the caller, or <see langword="null"/> for a visitor. A service identity shows its
    /// own name (see <see cref="AIServiceIdentity.GetServiceName"/>), followed by "for" and the name of the person or
    /// client it acts for when it marks another principal.
    /// </summary>
    public string CallerName { get; set; }

    /// <summary>
    /// Gets or sets the way the call reached the application (see <see cref="AIToolCallPath"/>).
    /// </summary>
    public string Path { get; set; }

    /// <summary>
    /// Gets or sets the id of the AI profile the call ran under, or <see langword="null"/>.
    /// </summary>
    public string ProfileId { get; set; }

    /// <summary>
    /// Gets or sets the id of the chat interaction the call ran under, or <see langword="null"/>.
    /// </summary>
    public string InteractionId { get; set; }

    /// <summary>
    /// Gets or sets the id of the chat session the call ran under, or <see langword="null"/>.
    /// </summary>
    public string SessionId { get; set; }

    /// <summary>
    /// Gets or sets the redacted arguments of the call, or <see langword="null"/> for an offer.
    /// </summary>
    public IReadOnlyDictionary<string, string> Arguments { get; set; }

    /// <summary>
    /// Gets or sets the names of the tools left out of one request, when <see cref="Outcome"/> is
    /// <see cref="AIToolAuditOutcome.NotOffered"/>.
    /// </summary>
    public IReadOnlyList<string> DeniedTools { get; set; }

    /// <summary>
    /// Gets or sets the reason given for each tool in <see cref="DeniedTools"/>, by tool name, such as
    /// <c>not_allowed</c> or <c>offer_error</c>, when <see cref="Outcome"/> is <see cref="AIToolAuditOutcome.NotOffered"/>.
    /// </summary>
    public IReadOnlyDictionary<string, string> DeniedToolReasons { get; set; }

    /// <summary>
    /// Gets or sets the number of tools left out when <see cref="DeniedTools"/> holds only the first of them.
    /// </summary>
    public int DeniedToolCount { get; set; }

    /// <summary>
    /// Gets or sets who let the call run, or decided against it.
    /// </summary>
    public AIToolApproval Approval { get; set; }

    /// <summary>
    /// Gets or sets the identity name of the person who answered the approval request, when <see cref="Approval"/> is
    /// <see cref="AIToolApproval.Person"/>: the caller that resumed the turn with the answer.
    /// </summary>
    public string Approver { get; set; }

    /// <summary>
    /// Gets or sets the id the model gave the call, or <see langword="null"/>.
    /// </summary>
    public string CallId { get; set; }

    /// <summary>
    /// Gets or sets the stable id of the caller (its name identifier claim), or <see langword="null"/> for a visitor.
    /// </summary>
    public string CallerId { get; set; }

    /// <summary>
    /// Gets or sets the trace id of the request, from the current <see cref="System.Diagnostics.Activity"/>, or
    /// <see langword="null"/>.
    /// </summary>
    public string TraceId { get; set; }

    /// <summary>
    /// Gets or sets the protocol the request came in by, such as <see cref="AIToolCallPath.Mcp"/>, even when the call
    /// was made by an agent the request delegated to and <see cref="Path"/> is <see cref="AIToolCallPath.Agent"/>.
    /// </summary>
    public string EntryPath { get; set; }
}
