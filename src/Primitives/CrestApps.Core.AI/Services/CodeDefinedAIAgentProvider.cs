using CrestApps.Core.AI.Agents;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Tooling;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Services;

/// <summary>
/// Lists the agents defined in code with <see cref="AIAgentServiceCollectionExtensions.AddAIAgent"/> as On demand agent
/// profiles, so they run only for the profiles that name them in their agent list. An agent carries only the tools that
/// are registered, at most <see cref="AIAgentOptions.MaxToolCount"/>, and an agent with none of its own tools registered
/// is not listed. A stored profile with the same name takes precedence, as for every provided profile.
/// </summary>
internal sealed class CodeDefinedAIAgentProvider : IAIProfileProvider
{
    /// <summary>
    /// The prefix of the item id of every code-defined agent, which tells it apart from a stored profile of the same name.
    /// </summary>
    public const string ItemIdPrefix = "code-agent-";

    /// <summary>
    /// The source of every code-defined agent.
    /// </summary>
    public const string Source = "Code";

    private readonly AIAgentOptions _agentOptions;
    private readonly AIToolDefinitionOptions _toolDefinitions;
    private readonly ILogger _logger;

    private IReadOnlyList<AIProfile> _agents;

    /// <summary>
    /// Initializes a new instance of the <see cref="CodeDefinedAIAgentProvider"/> class.
    /// </summary>
    /// <param name="agentOptions">The agents defined in code.</param>
    /// <param name="toolDefinitions">The registered tools.</param>
    /// <param name="logger">The logger.</param>
    public CodeDefinedAIAgentProvider(
        IOptions<AIAgentOptions> agentOptions,
        IOptions<AIToolDefinitionOptions> toolDefinitions,
        ILogger<CodeDefinedAIAgentProvider> logger)
    {
        _agentOptions = agentOptions.Value;
        _toolDefinitions = toolDefinitions.Value;
        _logger = logger;
    }

    /// <summary>
    /// Gets the code-defined agents when agent profiles are asked for.
    /// </summary>
    /// <param name="type">The profile type.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The agent profiles, or none for any other profile type.</returns>
    public ValueTask<IReadOnlyList<AIProfile>> GetProfilesAsync(AIProfileType type, CancellationToken cancellationToken = default)
    {
        if (type != AIProfileType.Agent)
        {
            return ValueTask.FromResult<IReadOnlyList<AIProfile>>([]);
        }

        _agents ??= BuildAgents();

        return ValueTask.FromResult(_agents);
    }

    /// <summary>
    /// Gets the names of the agent's tools that are registered, under their registered names, in the agent's order.
    /// </summary>
    /// <param name="definition">The agent.</param>
    /// <param name="toolDefinitions">The registered tools.</param>
    /// <returns>The names of the registered tools.</returns>
    internal static List<string> GetRegisteredToolNames(AIAgentDefinition definition, AIToolDefinitionOptions toolDefinitions)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var toolName in definition.ToolNames)
        {
            if (string.IsNullOrWhiteSpace(toolName) || !toolDefinitions.TryGetTool(toolName, out _))
            {
                continue;
            }

            var resolvedName = toolDefinitions.ResolveToolName(toolName) ?? toolName;

            if (seen.Add(resolvedName))
            {
                names.Add(resolvedName);
            }
        }

        return names;
    }

    /// <summary>
    /// Gets the tools an agent carries: at most <paramref name="maxToolCount"/> of its registered tools, in its order.
    /// </summary>
    /// <param name="registeredToolNames">The agent's registered tools, in its order.</param>
    /// <param name="maxToolCount">The largest number of tools an agent carries; less than <c>1</c> means no limit.</param>
    /// <returns>The names of the tools the agent carries.</returns>
    internal static string[] ApplyToolLimit(IReadOnlyList<string> registeredToolNames, int maxToolCount)
    {
        if (maxToolCount < 1 || registeredToolNames.Count <= maxToolCount)
        {
            return [.. registeredToolNames];
        }

        return [.. registeredToolNames.Take(maxToolCount)];
    }

    /// <summary>
    /// Whether a registered tool is one of the agent's supporting tools, by its name or one of its aliases.
    /// </summary>
    /// <param name="definition">The agent.</param>
    /// <param name="toolName">The registered name of the tool.</param>
    /// <param name="toolDefinitions">The registered tools.</param>
    /// <returns><see langword="true"/> when the tool only supports the agent.</returns>
    internal static bool IsSupportingTool(AIAgentDefinition definition, string toolName, AIToolDefinitionOptions toolDefinitions)
    {
        return definition.SupportingToolNames.Any(supporting =>
            string.Equals(supporting, toolName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(toolDefinitions.ResolveToolName(supporting), toolName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Builds the agent's system message: who it is, its own instructions and the rules every code-defined agent follows.
    /// </summary>
    /// <param name="definition">The agent.</param>
    /// <param name="sharedInstructions">The rules every code-defined agent follows, or an empty string for none.</param>
    /// <returns>The system message.</returns>
    internal static string BuildSystemMessage(AIAgentDefinition definition, string sharedInstructions)
    {
        var displayText = string.IsNullOrWhiteSpace(definition.DisplayText)
            ? definition.Name
            : definition.DisplayText;

        var parts = new List<string>
        {
            $"You are the {displayText}, a specialist agent of the assistant. The assistant hands you one job at a time. Do it with your tools, then report back to the assistant.",
        };

        if (!string.IsNullOrWhiteSpace(definition.Instructions))
        {
            parts.Add(definition.Instructions.Trim());
        }

        if (!string.IsNullOrWhiteSpace(sharedInstructions))
        {
            parts.Add(sharedInstructions.Trim());
        }

        return string.Join("\n\n", parts);
    }

    /// <summary>
    /// Builds the agent profiles of the agents defined in code, ordered by name.
    /// </summary>
    /// <returns>The agent profiles.</returns>
    private List<AIProfile> BuildAgents()
    {
        var agents = new List<AIProfile>();

        foreach (var definition in _agentOptions.Agents.Values.OrderBy(agent => agent.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(definition.Description))
            {
                continue;
            }

            var registeredToolNames = GetRegisteredToolNames(definition, _toolDefinitions);
            var toolNames = ApplyToolLimit(registeredToolNames, _agentOptions.MaxToolCount);

            if (toolNames.Length < registeredToolNames.Count && _logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    "The code-defined agent '{AgentName}' names {ToolCount} registered tools; it carries the first {MaxToolCount}.",
                    definition.Name,
                    registeredToolNames.Count,
                    toolNames.Length);
            }

            // An agent is listed for its own tools: supporting tools alone, such as a search other agents also carry,
            // don't list an agent whose own tools are not registered.
            if (!toolNames.Any(toolName => !IsSupportingTool(definition, toolName, _toolDefinitions)))
            {
                continue;
            }

            var displayText = string.IsNullOrWhiteSpace(definition.DisplayText)
                ? definition.Name
                : definition.DisplayText;

            var profile = new AIProfile
            {
                ItemId = ItemIdPrefix + definition.Name,
                Name = definition.Name,
                DisplayText = displayText,
                Type = AIProfileType.Agent,
                Source = Source,
                Description = definition.Description,
            };

            profile.Put(new AIAgentAccessMetadata
            {
                Callers = definition.Callers,
                Permissions = [.. definition.Permissions],
            });

            profile.Put(new AgentMetadata
            {
                Availability = AgentAvailability.OnDemand,
                AllowToolInvocation = true,
            });

            profile.Put(new FunctionInvocationMetadata
            {
                Names = toolNames,
            });

            profile.Put(new AIProfileMetadata
            {
                SystemMessage = BuildSystemMessage(definition, _agentOptions.SharedInstructions),
            });

            agents.Add(profile);
        }

        return agents;
    }
}
