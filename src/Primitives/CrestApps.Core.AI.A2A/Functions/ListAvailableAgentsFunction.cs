using System.Text.Json;
using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.A2A.Services;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.A2A.Functions;

/// <summary>
/// An AI system function that lists all available agents, including both local AI Agent profiles
/// and remote agents from connected A2A hosts.
/// </summary>
internal sealed class ListAvailableAgentsFunction : AIFunction
{
    public const string TheName = "listAvailableAgents";
    private static readonly JsonElement _jsonSchema = JsonSerializer.Deserialize<JsonElement>("""
    {
      "type": "object",
      "properties": {},
      "additionalProperties": false
    }
    """);
    public override string Name => TheName;

    public override string Description
    {
        get
        {
            return "Lists all available AI agents, including local agents and remote agents from connected A2A hosts. Returns their names, descriptions, and capabilities.";
        }
    }

    public override JsonElement JsonSchema => _jsonSchema;

    public override IReadOnlyDictionary<string, object> AdditionalProperties { get; } = new Dictionary<string, object>()
    {
        ["Strict"] = false,
    };

    /// <summary>
    /// Invokes core.
    /// </summary>
    /// <param name="arguments">The arguments.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    protected override async ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(arguments.Services);
        var logger = arguments.Services.GetRequiredService<ILogger<ListAvailableAgentsFunction>>();
        var agents = new List<object>();

        // Only the agents and A2A connections of the request the tool was offered for are listed.
        var offeredContext = arguments.GetOfferedCompletionContext();

        if (offeredContext is null)
        {
            return "No agents are currently available.";
        }

        try
        {
            var profileManager = arguments.Services.GetRequiredService<IAIProfileManager>();

            // Inside an agent no local agent is offered (see OffersAgents), so the profiles are not even loaded.
            var localProfiles = offeredContext.OffersAgents()
                ? await profileManager.GetAsync(AIProfileType.Agent, cancellationToken)
                : null;

            if (localProfiles is not null)
            {
                foreach (var profile in localProfiles)
                {
                    // Only the agents the request offers and the caller may call, matching AgentToolRegistryProvider.
                    if (!offeredContext.OffersAgent(profile) ||
                        !await arguments.Services.IsAIAgentOfferedAsync(profile, cancellationToken))
                    {
                        continue;
                    }

                    agents.Add(new { name = profile.DisplayText ?? profile.Name, id = profile.Name, description = profile.Description, source = "local", });
                }
            }
        }
        catch (Exception ex)
        {
            A2ALog.FailedToListLocalAgentProfiles(logger, ex);
        }

        try
        {
            var connectionStore = arguments.Services.GetRequiredService<ICatalog<A2AConnection>>();
            var agentCardCache = arguments.Services.GetRequiredService<IA2AAgentCardCacheService>();
            // Only the remote skills the request handed to the model are listed: the registry leaves out a skill the
            // caller may not use and one whose name would shadow another tool, and the model must not be told of it.
            var offeredSkillIds = A2AOfferedSkills.GetOfferedToolIds(offeredContext);
            var connections = offeredContext.A2AConnectionIds is { Length: > 0 } connectionIds && offeredSkillIds.Count > 0
                ? await connectionStore.GetAsync(connectionIds, cancellationToken)
                : [];
            foreach (var connection in connections)
            {
                // A connection the caller may use none of leaves no trace in the list, and its card is not fetched.
                if (string.IsNullOrWhiteSpace(connection.Endpoint) ||
                    !A2AOfferedSkills.OffersAnySkillOf(offeredSkillIds, connection.ItemId) ||
                    !await arguments.Services.IsAIToolOfferedAsync(connection.CreateAccessSubject(string.IsNullOrEmpty(connection.DisplayText) ? connection.ItemId : connection.DisplayText), cancellationToken))
                {
                    continue;
                }

                try
                {
                    var agentCard = await agentCardCache.GetAgentCardAsync(connection.ItemId, connection, cancellationToken);
                    if (agentCard?.Skills is null)
                    {
                        continue;
                    }

                    // The skills the request offered, under the names it offered them, each checked as the registry checks
                    // it. What the remote agent wrote is cleaned and marked as untrusted.
                    foreach (var (skill, skillName) in A2AOfferedSkills.Get(agentCard, connection, logger: null))
                    {
                        if (!offeredSkillIds.Contains(A2AOfferedSkills.ToolId(connection.ItemId, skillName)) ||
                            !await arguments.Services.IsAIToolOfferedAsync(connection.CreateAccessSubject(skillName), cancellationToken))
                        {
                            continue;
                        }

                        agents.Add(new
                        {
                            name = RemoteToolText.LimitName(skill.Name ?? skillName),
                            id = skillName,
                            description = RemoteToolText.MarkUntrusted(skill.Description ?? agentCard.Description),
                            source = "remote",
                            host = RemoteToolText.LimitName(connection.DisplayText),
                            tags = A2AOfferedSkills.LimitTags(skill.Tags),
                        });
                    }
                }
                catch (Exception ex)
                {
                    A2ALog.FailedToFetchAgentCardFromConnection(logger, connection.ItemId, ex);
                }
            }
        }
        catch (Exception ex)
        {
            A2ALog.FailedToListRemoteA2AAgents(logger, ex);
        }

        return agents.Count > 0 ? JsonSerializer.Serialize(agents) : "No agents are currently available.";
    }
}
