using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;

namespace CrestApps.Core.AI.Tooling;

/// <summary>
/// The tools of the client that the model was offered in the current turn. A client names its tools freely, so a name it
/// declares may be that of a tool of the application. When the caller may be offered that tool, the client's is left out;
/// otherwise nothing of this turn can call the application's. Only a call to a tool in this list waits for the client's
/// result: a client never answers for a tool of the application.
/// </summary>
internal static class OfferedClientTools
{
    private const string ItemKey = "OfferedClientToolNames";

    /// <summary>
    /// Notes the client tools the model is offered in the current turn.
    /// </summary>
    /// <param name="names">The names, or none.</param>
    public static void Set(IEnumerable<string> names)
    {
        if (AIInvocationScope.Current is { } invocation)
        {
            invocation.Items[ItemKey] = new HashSet<string>(names, StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Notes the client tools among the entries a request is offered. A request whose client declared none, such as the
    /// one of an agent the assistant delegated to, leaves the list as it is.
    /// </summary>
    /// <param name="context">The completion context of the request.</param>
    /// <param name="offeredEntries">The entries the request is offered.</param>
    public static void Set(AICompletionContext context, IEnumerable<ToolRegistryEntry> offeredEntries)
    {
        if (context?.AdditionalProperties.ContainsKey(AICompletionContextKeys.ClientTools) != true)
        {
            return;
        }

        Set(offeredEntries
            .Where(entry => entry.AccessSubject?.Type == AIToolAccessSubjectType.ClientTool && !string.IsNullOrEmpty(entry.Name))
            .Select(entry => entry.Name));
    }

    /// <summary>
    /// Determines whether a tool the client declared was offered to the model as the client's.
    /// </summary>
    /// <param name="name">The name of the tool.</param>
    /// <returns><see langword="true"/> when it was, or when the turn did not go through the tool registry at all.</returns>
    public static bool Contains(string name)
    {
        return AIInvocationScope.Current is not { } invocation ||
            !invocation.Items.TryGetValue(ItemKey, out var value) ||
            value is not HashSet<string> names ||
            names.Contains(name);
    }
}
