using System.Text.Json;
using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.A2A.Services;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Extensions;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.AI.Speech;
using CrestApps.Core.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.A2A.Functions;

/// <summary>
/// An AI system function that uses keyword and semantic matching to find the best agents
/// capable of handling a given task description. Searches both local agent profiles and
/// remote A2A agents.
/// </summary>
internal sealed class FindAgentForTaskFunction : AIFunction
{
    public const string TheName = "findAgentForTask";
    private static readonly JsonElement _jsonSchema = JsonSerializer.Deserialize<JsonElement>("""
    {
      "type": "object",
      "properties": {
        "taskDescription": {
          "type": "string",
          "description": "A description of the task to find an agent for."
        },
        "maxResults": {
          "type": "integer",
          "description": "Maximum number of agents to return. Defaults to 5."
        }
      },
      "required": ["taskDescription"],
      "additionalProperties": false
    }
    """);
    public override string Name => TheName;

    public override string Description
    {
        get
        {
            return "Finds the most relevant AI agents for a specific task using keyword and semantic matching. Searches both local agents and remote A2A agents.";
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
        var logger = arguments.Services.GetRequiredService<ILogger<FindAgentForTaskFunction>>();
        if (!arguments.TryGetFirstString("taskDescription", out var taskDescription) || string.IsNullOrWhiteSpace(taskDescription))
        {
            return "A task description is required to find matching agents.";
        }

        var maxResults = 5;
        if (arguments.TryGetValue("maxResults", out var maxResultsObj))
        {
            if (maxResultsObj is int intVal)
            {
                maxResults = intVal;
            }
            else if (maxResultsObj is JsonElement element && element.TryGetInt32(out var parsed))
            {
                maxResults = parsed;
            }
        }

        var tokenizer = arguments.Services.GetRequiredService<ITextTokenizer>();
        var queryTokens = tokenizer.Tokenize(taskDescription);
        if (queryTokens.Count == 0)
        {
            return "Unable to analyze the task description. Please provide more details.";
        }

        // Only the agents and A2A connections of the request the tool was offered for are suggested.
        var offeredContext = arguments.GetOfferedCompletionContext();

        if (offeredContext is null)
        {
            return "No agents were found matching the given task description.";
        }

        var scoredAgents = new List<(object Agent, double Score)>();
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

                    var text = (profile.DisplayText ?? profile.Name) + ' ' + profile.Description;
                    var score = ScoreRelevance(queryTokens, tokenizer.Tokenize(text));
                    scoredAgents.Add((new { name = profile.DisplayText ?? profile.Name, id = profile.Name, description = profile.Description, source = "local", relevanceScore = Math.Round(score, 3), }, score));
                }
            }
        }
        catch (Exception ex)
        {
            A2ALog.FailedToSearchLocalAgentProfiles(logger, ex);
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

                        var name = RemoteToolText.LimitName(skill.Name ?? skillName);
                        var description = RemoteToolText.Limit(skill.Description ?? agentCard.Description);
                        var tags = A2AOfferedSkills.LimitTags(skill.Tags);
                        var text = name + " " + description;

                        if (tags is not null)
                        {
                            text += " " + string.Join(" ", tags);
                        }

                        var score = ScoreRelevance(queryTokens, tokenizer.Tokenize(text));
                        scoredAgents.Add((new
                        {
                            name,
                            id = skillName,
                            description = RemoteToolText.MarkUntrusted(description),
                            source = "remote",
                            host = RemoteToolText.LimitName(connection.DisplayText),
                            tags,
                            relevanceScore = Math.Round(score, 3),
                        }, score));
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
            A2ALog.FailedToSearchRemoteA2AAgents(logger, ex);
        }

        var results = scoredAgents.Where(s => s.Score > 0).OrderByDescending(s => s.Score).Take(maxResults).Select(s => s.Agent).ToList();

        return results.Count > 0
            ? JsonSerializer.Serialize(results)
            : "No agents were found matching the given task description.";
    }

    private static double ScoreRelevance(HashSet<string> queryTokens, HashSet<string> targetTokens)
    {
        if (queryTokens.Count == 0 || targetTokens.Count == 0)
        {
            return 0;
        }

        var matchCount = 0;

        foreach (var token in queryTokens)
        {
            if (targetTokens.Contains(token))
            {
                matchCount++;
            }
        }

        if (matchCount == 0)
        {
            return 0;
        }

        var forwardScore = (double)matchCount / queryTokens.Count;
        var reverseScore = (double)matchCount / targetTokens.Count;

        return Math.Max(forwardScore, reverseScore);
    }
}
