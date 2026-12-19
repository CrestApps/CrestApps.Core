using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Templates.Services;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Handlers;

internal sealed class AgentOrchestrationContextBuilderHandler : IOrchestrationContextBuilderHandler
{
    private readonly IAIProfileManager _profileManager;
    private readonly ITemplateService _templateService;
    private readonly ILogger<AgentOrchestrationContextBuilderHandler> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AgentOrchestrationContextBuilderHandler"/> class.
    /// </summary>
    /// <param name="profileManager">The profile manager.</param>
    /// <param name="templateService">The template service.</param>
    /// <param name="logger">The logger.</param>
    public AgentOrchestrationContextBuilderHandler(
        IAIProfileManager profileManager,
        ITemplateService templateService,
        ILogger<AgentOrchestrationContextBuilderHandler> logger)
    {
        _profileManager = profileManager;
        _templateService = templateService;
        _logger = logger;
    }

    /// <summary>
    /// Buildings the operation.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public Task BuildingAsync(OrchestrationContextBuildingContext context, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// Builts the operation.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task BuiltAsync(OrchestrationContextBuiltContext context, CancellationToken cancellationToken = default)
    {
        var completionContext = context.OrchestrationContext.CompletionContext;
        if (completionContext is null)
        {
            return;
        }

        // When running inside a sub-agent (depth > 0), agents are not exposed, so there is
        // no need to enrich the system message with agent descriptions.
        if (AIInvocationScope.Current?.AgentInvocationDepth > 0)
        {
            return;
        }

        var requestedAgentNames = completionContext.AgentNames;
        var agents = await _profileManager.GetAsync(AIProfileType.Agent, cancellationToken);
        if (!agents.Any())
        {
            return;
        }

        var availableAgents = new List<AgentInfo>();
        foreach (var agent in agents)
        {
            if (string.IsNullOrEmpty(agent.Name) || string.IsNullOrEmpty(agent.Description))
            {
                continue;
            }

            // An agent run directly is never told about itself, matching AgentToolRegistryProvider.
            if (completionContext.IsRunningAgent(agent.Name))
            {
                continue;
            }

            var isAlwaysAvailable = agent.TryGet<AgentMetadata>(out var agentMetadata)
                && agentMetadata.Availability == AgentAvailability.AlwaysAvailable;
            if ((isAlwaysAvailable || (requestedAgentNames is { Length: > 0 } && requestedAgentNames.Contains(agent.Name, StringComparer.OrdinalIgnoreCase))) &&
                await context.OrchestrationContext.ServiceProvider.IsAIToolOfferedAsync(AIToolAccessSubject.ForAgentProfile(agent), cancellationToken) &&
                await AgentToolRegistryProvider.HasSomethingForTheCallerAsync(context.OrchestrationContext.ServiceProvider, agent, cancellationToken))
            {
                // The system prompt names only the agents the caller may be offered, as the registry does.
                availableAgents.Add(new AgentInfo { Name = agent.Name, Description = agent.Description, });
            }
        }

        if (availableAgents.Count == 0)
        {
            return;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Enriching system message with {AgentCount} available agent(s).", availableAgents.Count);
        }

        var header = await _templateService.RenderAsync(AITemplateIds.AgentAvailability, new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { ["agents"] = availableAgents, }, cancellationToken);
        if (!string.IsNullOrEmpty(header))
        {
            context.OrchestrationContext.SystemMessageBuilder.AppendLine();
            context.OrchestrationContext.SystemMessageBuilder.Append(header);
        }
    }

    private sealed class AgentInfo
    {
        public string Name { get; set; }
        public string Description { get; set; }
    }
}
