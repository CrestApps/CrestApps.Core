namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// What one scope learned about the tools it did not offer, beyond the gate's yes or no: the tools whose offer check
/// threw, and the tools of whole connections left out before their entries were made. The registry reads it to give
/// each tool of its <see cref="AIToolAuditOutcome.NotOffered"/> entry a reason.
/// </summary>
internal sealed class AIToolOfferNotes
{
    /// <summary>
    /// The reason of a tool whose registration does not say who may call it.
    /// </summary>
    public const string NoRule = "no_rule";

    /// <summary>
    /// The reason of a tool the caller may not use.
    /// </summary>
    public const string NotAllowed = "not_allowed";

    /// <summary>
    /// The reason of a tool whose offer check threw.
    /// </summary>
    public const string OfferError = "offer_error";

    /// <summary>
    /// The reason of the tools of a connection (an MCP server or an A2A agent) the caller may not use at all.
    /// </summary>
    public const string ConnectionAccess = "connection_access";

    private readonly HashSet<string> _failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _refused = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Notes that the offer check of a tool threw.
    /// </summary>
    /// <param name="subject">The tool.</param>
    public void NoteFailure(AIToolAccessSubject subject)
    {
        if (subject is null)
        {
            return;
        }

        lock (_failures)
        {
            _failures.Add(subject.Key);
        }
    }

    /// <summary>
    /// Gets the reason a tool the gate did not offer was left out.
    /// </summary>
    /// <param name="subject">The tool.</param>
    /// <returns><see cref="OfferError"/> when its check threw, else <see cref="NotAllowed"/>.</returns>
    public string GetReason(AIToolAccessSubject subject)
    {
        if (subject is null)
        {
            return NoRule;
        }

        lock (_failures)
        {
            return _failures.Contains(subject.Key) ? OfferError : NotAllowed;
        }
    }

    /// <summary>
    /// Notes a connection left out before its tools were listed.
    /// </summary>
    /// <param name="name">The connection's name.</param>
    /// <param name="reason">The reason, such as <see cref="ConnectionAccess"/>.</param>
    public void NoteRefused(string name, string reason)
    {
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        lock (_refused)
        {
            _refused[name] = reason;
        }
    }

    /// <summary>
    /// Takes the connections noted since the last call, so each is recorded once.
    /// </summary>
    /// <returns>The reason of each, by name.</returns>
    public IReadOnlyDictionary<string, string> TakeRefused()
    {
        lock (_refused)
        {
            if (_refused.Count == 0)
            {
                return null;
            }

            var taken = new Dictionary<string, string>(_refused, StringComparer.OrdinalIgnoreCase);

            _refused.Clear();

            return taken;
        }
    }
}
