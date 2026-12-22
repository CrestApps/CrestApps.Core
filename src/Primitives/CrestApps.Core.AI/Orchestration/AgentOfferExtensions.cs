using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Tooling;
using Microsoft.Extensions.DependencyInjection;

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

    /// <summary>
    /// Determines whether the model of a request gets an agent as a tool, for code that tells the model to hand work to
    /// that agent, such as the guidance about uploaded documents. It applies what the tool registry applies: the request
    /// offers the agent (see <see cref="OffersAgent"/>), the access gate offers it to the caller, and at least one of its
    /// tools is offered to the caller too. The rules read are those of the agent the application has under the name now,
    /// so a saved profile that replaces a built-in agent decides with its own.
    /// </summary>
    /// <param name="context">The orchestration context of the request.</param>
    /// <param name="agentName">The name of the agent.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// <see langword="true"/> when the model gets the agent; <see langword="false"/> when it does not, or when the context
    /// carries no services to find the agent with.
    /// </returns>
    public static async ValueTask<bool> OffersAgentToCallerAsync(
        this OrchestrationContext context,
        string agentName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(agentName);

        if (!context.CompletionContext.OffersAgents() ||
            context.ServiceProvider?.GetService<IAIProfileManager>() is not { } profileManager)
        {
            return false;
        }

        foreach (var agent in await profileManager.GetAsync(AIProfileType.Agent, cancellationToken) ?? [])
        {
            if (string.Equals(agent?.Name, agentName, StringComparison.OrdinalIgnoreCase) &&
                context.CompletionContext.OffersAgent(agent) &&
                await context.ServiceProvider.IsAIAgentOfferedAsync(agent, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }
}
