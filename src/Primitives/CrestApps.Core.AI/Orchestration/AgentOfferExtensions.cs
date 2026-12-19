using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Models;

namespace CrestApps.Core.AI.Orchestration;

/// <summary>
/// Decides which agent profiles a request offers as tools, so everything that lists or suggests agents shows the ones
/// the request can call and no other.
/// </summary>
public static class AgentOfferExtensions
{
    /// <summary>
    /// Determines whether the current call can offer agents at all. While an agent runs (an ambient
    /// <see cref="AIInvocationContext.AgentInvocationDepth"/> above zero), no agent is offered, so an agent never calls
    /// another agent or itself, which bounds recursion.
    /// </summary>
    /// <param name="context">The completion context of the request, or <see langword="null"/> when there is none.</param>
    /// <returns><see langword="true"/> when agents can be offered; <see langword="false"/> inside an agent.</returns>
    public static bool OffersAgents(this AICompletionContext context)
    {
        return !(AIInvocationScope.Current?.AgentInvocationDepth > 0);
    }

    /// <summary>
    /// Determines whether the request offers the agent: agents can be offered at all (see <see cref="OffersAgents"/>:
    /// none inside an agent), it has a name and a description, it is not the agent the context was built for, and it
    /// is always available or named in <see cref="AICompletionContext.AgentNames"/>.
    /// </summary>
    /// <param name="context">The completion context of the request, or <see langword="null"/> when there is none.</param>
    /// <param name="agent">The agent profile.</param>
    /// <returns><see langword="true"/> when the request offers the agent.</returns>
    public static bool OffersAgent(this AICompletionContext context, AIProfile agent)
    {
        if (!context.OffersAgents() || agent is null || string.IsNullOrEmpty(agent.Name) || string.IsNullOrEmpty(agent.Description))
        {
            return false;
        }

        // An agent run directly is never offered to itself, even when it is always available or listed in its own AgentNames.
        if (context.IsRunningAgent(agent.Name))
        {
            return false;
        }

        // Always-available agents are offered in every request; on-demand ones only when the request names them.
        if (agent.TryGet<AgentMetadata>(out var agentMetadata) && agentMetadata.Availability == AgentAvailability.AlwaysAvailable)
        {
            return true;
        }

        return context?.AgentNames is { Length: > 0 } requestedAgents &&
            requestedAgents.Contains(agent.Name, StringComparer.OrdinalIgnoreCase);
    }
}
