using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Orchestration;

/// <summary>
/// Provides agent profiles as tool entries in the tool registry.
/// Each AI profile with <see cref="AIProfileType.Agent"/> type is exposed
/// as a <see cref="ToolRegistryEntry"/> so the AI model can invoke agents as tools.
/// </summary>
/// <remarks>
/// This provider is registered as scoped to ensure it always reads the latest
/// agent profiles without requiring a tenant restart.
/// </remarks>
internal sealed class AgentToolRegistryProvider : IToolRegistryProvider
{
    // The profile settings that give an agent something to work with besides the tools named on it. They live in
    // assemblies this one does not reference, so they are found by the property name they are stored under.
    private static readonly string[] _otherCapabilityProperties =
    [
        "AIProfileMcpMetadata",
        "AIProfileA2AMetadata",
        "DocumentsMetadata",
    ];

    private readonly IAIProfileManager _profileManager;
    private readonly IServiceProvider _services;

    /// <summary>
    /// Initializes a new instance of the <see cref="AgentToolRegistryProvider"/> class.
    /// </summary>
    /// <param name="profileManager">The profile manager.</param>
    /// <param name="services">The services of the request, used to ask whether the agent's tools are offered to its caller.</param>
    public AgentToolRegistryProvider(IAIProfileManager profileManager, IServiceProvider services = null)
    {
        _profileManager = profileManager;
        _services = services;
    }

    /// <summary>
    /// Gets tools.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<IReadOnlyList<ToolRegistryEntry>> GetToolsAsync(
        AICompletionContext context,
        CancellationToken cancellationToken = default)
    {
        // Inside an agent no agent is offered (see OffersAgents), so the profiles are not even loaded.
        if (!context.OffersAgents())
        {
            return [];
        }

        var agents = await _profileManager.GetAsync(AIProfileType.Agent, cancellationToken);
        var entries = new List<ToolRegistryEntry>();

        if (agents is null)
        {
            return entries;
        }

        foreach (var agent in agents)
        {
            if (!context.OffersAgent(agent))
            {
                continue;
            }

            // An agent given tools, none of which this caller may use, and nothing else to work with, could do
            // nothing for the caller: it is not offered.
            if (!await HasSomethingForTheCallerAsync(_services, agent, cancellationToken))
            {
                continue;
            }

            var agentName = agent.Name;
            var subject = AIToolAccessSubject.ForAgentProfile(agent);

            entries.Add(new ToolRegistryEntry
            {
                Id = $"agent:{agentName}",
                Name = agentName,
                Description = agent.Description,
                Source = ToolRegistryEntrySource.Agent,
                SourceId = agent.ItemId,
                Kind = subject.Kind,
                RequiresApproval = subject.RequiresApproval,
                AccessSubject = subject,
                CreateAsync = (sp) => ValueTask.FromResult<AITool>(new AgentProxyTool(agentName, agent.Description)),
            });
        }

        return entries;
    }

    /// <summary>
    /// Whether an agent has something to work with for the caller of the request: it names no tools, or it has
    /// knowledge or connections of its own, or at least one of the tools it names is offered to the caller.
    /// </summary>
    /// <param name="services">The services of the request.</param>
    /// <param name="agent">The agent.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns><see langword="false"/> when every tool the agent names is withheld from the caller and it has nothing else.</returns>
    internal static async ValueTask<bool> HasSomethingForTheCallerAsync(IServiceProvider services, AIProfile agent, CancellationToken cancellationToken)
    {
        if (services is null)
        {
            return true;
        }

        var toolNames = agent.TryGet<FunctionInvocationMetadata>(out var functions) ? functions.Names ?? [] : [];
        var instanceNames = agent.TryGet<AIToolInstanceMetadata>(out var instances) ? instances.ToolInstanceNames ?? [] : [];

        // An agent that names no tools works from its instructions alone (or from its knowledge): it is offered.
        if (toolNames.Length == 0 && instanceNames.Length == 0)
        {
            return true;
        }

        if (agent.TryGet<DataSourceMetadata>(out var dataSource) && !string.IsNullOrEmpty(dataSource.DataSourceId))
        {
            return true;
        }

        if (_otherCapabilityProperties.Any(name => agent.Properties.TryGetValue(name, out var value) && value is not null))
        {
            return true;
        }

        foreach (var toolName in toolNames)
        {
            if (!string.IsNullOrEmpty(toolName) && await services.IsAIToolOfferedAsync(toolName, cancellationToken))
            {
                return true;
            }
        }

        var catalog = instanceNames.Length > 0 ? services.GetService<INamedCatalog<AIToolInstance>>() : null;
        var aiOptions = services.GetService<IOptions<AIOptions>>()?.Value;

        if (catalog is null || aiOptions is null)
        {
            return false;
        }

        foreach (var instanceName in instanceNames)
        {
            if (string.IsNullOrEmpty(instanceName))
            {
                continue;
            }

            var instance = await catalog.FindByNameAsync(instanceName, cancellationToken);

            if (instance is not null && await services.IsAIToolOfferedAsync(aiOptions.CreateToolInstanceSubject(instance), cancellationToken))
            {
                return true;
            }
        }

        return false;
    }
}
