using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Tooling;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.Startup.Shared.Services;

/// <summary>
/// Finds and runs the agent an A2A request is for, for the A2A hosts of the sample applications.
/// </summary>
public static class A2AHostAgents
{
    /// <summary>
    /// Gets the agents the caller of the request may call: each agent's own access rule decides, so a client is never
    /// shown, and can never reach, an agent it may not call.
    /// </summary>
    /// <param name="services">The services of the request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The agents.</returns>
    public static async Task<List<AIProfile>> GetCallableAgentsAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);

        var profileManager = services.GetRequiredService<IAIProfileManager>();
        var profiles = await profileManager.GetAsync(AIProfileType.Agent, cancellationToken);
        var callable = new List<AIProfile>();

        foreach (var profile in profiles ?? [])
        {
            if (await services.IsAIAgentOfferedAsync(profile, cancellationToken))
            {
                callable.Add(profile);
            }
        }

        return callable;
    }

    /// <summary>
    /// Finds the agent a request is for. A request that names an agent gets that agent or none: a name the caller may
    /// not call, or that no agent has, is answered as not found, never by another agent. Only a request that names no
    /// agent gets the first agent the caller may call.
    /// </summary>
    /// <param name="services">The services of the request.</param>
    /// <param name="queryAgentName">The agent the request's URL names, or <see langword="null"/>.</param>
    /// <param name="metadataAgentName">The agent the message's metadata names, or <see langword="null"/>.</param>
    /// <param name="exposeAgentsAsSkill">Whether the host exposes its agents as skills of one card, which ignores the URL.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The agent, or <see langword="null"/> when there is none for the request, and the name the request asked for, or
    /// <see langword="null"/> when it named none.
    /// </returns>
    public static async Task<(AIProfile Agent, string RequestedName)> ResolveTargetAsync(
        IServiceProvider services,
        string queryAgentName,
        string metadataAgentName,
        bool exposeAgentsAsSkill,
        CancellationToken cancellationToken)
    {
        var profiles = await GetCallableAgentsAsync(services, cancellationToken);

        // The URL names the agent of a card; the message's metadata names one when the URL does not.
        var requestedName = !exposeAgentsAsSkill && !string.IsNullOrEmpty(queryAgentName)
            ? queryAgentName
            : metadataAgentName;

        if (string.IsNullOrEmpty(requestedName))
        {
            return (profiles.FirstOrDefault(), null);
        }

        return (profiles.FirstOrDefault(p => string.Equals(p.Name, requestedName, StringComparison.OrdinalIgnoreCase)), requestedName);
    }

    /// <summary>
    /// Runs an agent for the caller of the request, as an MCP client's call of an agent runs: the access gate decides the
    /// call (<see cref="IAIToolAccessGate.CanCallAsync"/>) right before the agent runs, and the call, or its refusal, is
    /// handed to the <see cref="IAIToolAuditSink"/>.
    /// </summary>
    /// <param name="services">The services of the request.</param>
    /// <param name="agent">The agent.</param>
    /// <param name="run">Runs the agent and returns its answer.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Whether the agent ran, and its answer or why it did not run.</returns>
    public static async Task<(bool Ran, string Text)> RunAsync(
        IServiceProvider services,
        AIProfile agent,
        Func<CancellationToken, Task<string>> run,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(run);

        var agentRun = new AgentRunFunction(agent, run);
        var function = agentRun.WithAccessCheck(AIToolAccessSubject.ForAgentProfile(agent), logger);

        var result = await function.InvokeAsync(new AIFunctionArguments { Services = services }, cancellationToken);

        return (agentRun.Ran, result?.ToString());
    }

    /// <summary>
    /// The run of an agent, as a function the access check can wrap.
    /// </summary>
    private sealed class AgentRunFunction : AIFunction
    {
        private readonly AIProfile _agent;
        private readonly Func<CancellationToken, Task<string>> _run;

        public AgentRunFunction(AIProfile agent, Func<CancellationToken, Task<string>> run)
        {
            _agent = agent;
            _run = run;
        }

        public override string Name => _agent.Name;

        public override string Description => _agent.Description ?? string.Empty;

        /// <summary>
        /// Gets whether the agent ran.
        /// </summary>
        public bool Ran { get; private set; }

        protected override async ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            Ran = true;

            return await _run(cancellationToken);
        }
    }
}
