using System.Text.Json;
using CrestApps.Core.AI.Mcp.Services;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using McpServerOptions = CrestApps.Core.AI.Mcp.Models.McpServerOptions;

namespace CrestApps.Core.AI.Mcp;

/// <summary>
/// A tool the MCP server exposes to the client of a request.
/// </summary>
internal sealed class McpExposedTool
{
    /// <summary>
    /// Gets the name the client lists and calls the tool by.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// Gets how the tool is listed.
    /// </summary>
    public required Tool Tool { get; init; }

    /// <summary>
    /// Gets the function a call runs, which checks the client's access again before it runs.
    /// </summary>
    public required AIFunction Function { get; init; }
}

/// <summary>
/// The one table of tools the MCP server exposes to the client of a request: <c>tools/list</c> lists it and
/// <c>tools/call</c> runs only a tool in it, by its exact name.
/// </summary>
/// <remarks>
/// A tool is in the table when, in this order: the server's settings name it or expose every tool; its kind and
/// approval let a direct client have it (<see cref="AIToolExposureExtensions"/>: a tool that needs an approval never is,
/// because nobody can approve an MCP client's call); and <see cref="IAIToolAccessGate"/> offers it to the client.
/// Code tools come first, then tool instances, then agents, so a name two of them share resolves to the first.
/// </remarks>
internal static class McpExposedToolTable
{
    /// <summary>
    /// The input schema advertised for an agent exposed as a tool. It mirrors the schema <c>AgentProxyTool</c> presents
    /// to the model, so an MCP client calls an agent exactly the way the orchestrator does.
    /// </summary>
    internal static readonly JsonElement AgentInputSchema = JsonSerializer.Deserialize<JsonElement>(
    """
    {
      "type": "object",
      "properties": {
        "prompt": {
          "type": "string",
          "description": "The prompt or message to send to the agent for processing."
        }
      },
      "required": ["prompt"],
      "additionalProperties": false
    }
    """);

    /// <summary>
    /// Builds the table for the client of a request.
    /// </summary>
    /// <param name="services">The services of the request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="denied">Receives the tools the settings expose but the gate does not offer to the client, or
    /// <see langword="null"/>.</param>
    /// <returns>The tools, in the order they are listed.</returns>
    public static async Task<IReadOnlyList<McpExposedTool>> BuildAsync(IServiceProvider services, CancellationToken cancellationToken, List<AIToolAccessSubject> denied = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var serverOptions = services.GetRequiredService<IOptionsMonitor<McpServerOptions>>().CurrentValue;
        var exposeAll = serverOptions.ExposeAllTools;
        var allowList = BuildAllowList(serverOptions.Tools);
        var toolDefinitions = services.GetRequiredService<IOptions<AIToolDefinitionOptions>>().Value;
        // The category the MCP server handlers have always logged under, so existing log filters keep working.
        var logger = services.GetService<ILogger<IMcpServerPromptService>>();
        var table = new List<McpExposedTool>();
        var seenNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (name, definition) in toolDefinitions.Tools)
        {
            // A tool the client may not use leaves no trace in the table.
            if (!definition.IsSelectable() ||
                definition.AccessRule is null ||
                !definition.IsExposedToDirectClients(name, exposeAll, allowList))
            {
                continue;
            }

            var definitionSubject = AIToolAccessSubject.ForDefinition(definition);

            if (!await services.IsAIToolOfferedAsync(definitionSubject, cancellationToken))
            {
                denied?.Add(definitionSubject);

                continue;
            }

            AIFunction function;

            try
            {
                // The keyed tool already checks its rule before each call.
                function = services.GetKeyedService<AITool>(name) as AIFunction;
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Error creating tool instance for '{ToolName}'.", name);

                continue;
            }

            if (function is not null && seenNames.Add(function.Name))
            {
                table.Add(new McpExposedTool
                {
                    Name = function.Name,
                    Function = function,
                    Tool = new Tool
                    {
                        Name = function.Name,
                        Description = function.Description,
                        InputSchema = function.JsonSchema,
                        Annotations = McpServerBuilderExtensions.CreateAnnotations(definition.Kind),
                    },
                });
            }
        }

        await AddToolInstancesAsync(services, exposeAll, allowList, table, seenNames, denied, logger, cancellationToken);
        await AddAgentsAsync(services, serverOptions, table, seenNames, denied, logger, cancellationToken);

        return table;
    }

    /// <summary>
    /// Finds the tool a call names: only a tool in the table, by its exact name.
    /// </summary>
    /// <param name="table">The table.</param>
    /// <param name="name">The name the call gives.</param>
    /// <returns>The tool, or <see langword="null"/> when the table has none of that name.</returns>
    public static McpExposedTool Find(IReadOnlyList<McpExposedTool> table, string name)
    {
        return table.FirstOrDefault(tool => string.Equals(tool.Name, name, StringComparison.Ordinal));
    }

    internal static HashSet<string> BuildAllowList(IEnumerable<string> names)
    {
        var allowList = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (names is not null)
        {
            foreach (var name in names)
            {
                if (!string.IsNullOrWhiteSpace(name))
                {
                    allowList.Add(name.Trim());
                }
            }
        }

        return allowList;
    }

    private static async Task AddToolInstancesAsync(
        IServiceProvider services,
        bool exposeAll,
        HashSet<string> allowList,
        List<McpExposedTool> table,
        HashSet<string> seenNames,
        List<AIToolAccessSubject> denied,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var instanceCatalog = services.GetService<INamedCatalog<AIToolInstance>>();
        var aiOptions = services.GetService<IOptions<AIOptions>>()?.Value;

        if (instanceCatalog is null || aiOptions is null)
        {
            return;
        }

        foreach (var instance in await instanceCatalog.GetAllAsync(cancellationToken))
        {
            if (string.IsNullOrEmpty(instance.Source))
            {
                continue;
            }

            var functionName = instance.GetFunctionName();
            AIToolInstanceEffectiveAccess access;
            AIToolAccessSubject subject;

            try
            {
                access = aiOptions.GetEffectiveAccess(instance);
                subject = aiOptions.CreateToolInstanceSubject(instance, functionName);
            }
            catch (Exception ex)
            {
                // A source whose rules cannot be read for one instance leaves that instance out, not the whole list.
                logger?.LogError(ex, "The access rules of the AI tool instance '{InstanceName}' could not be read, so it is not exposed.", instance.Name);

                continue;
            }

            if (!access.IsExposedToDirectClients(exposeAll, allowList, functionName, instance.Name))
            {
                continue;
            }

            if (!await services.IsAIToolOfferedAsync(subject, cancellationToken))
            {
                denied?.Add(subject);

                continue;
            }

            var source = services.GetKeyedService<IAIToolInstanceSource>(instance.Source);

            if (source is null)
            {
                continue;
            }

            try
            {
                if (source.CreateTool(instance) is AIFunction function && seenNames.Add(function.Name))
                {
                    table.Add(new McpExposedTool
                    {
                        Name = function.Name,
                        Function = function.WithAccessCheck(subject, logger),
                        Tool = new Tool
                        {
                            Name = function.Name,
                            Description = function.Description,
                            InputSchema = function.JsonSchema,
                            Annotations = McpServerBuilderExtensions.CreateAnnotations(access.Kind),
                        },
                    });
                }
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Error creating tool for instance '{InstanceName}'.", instance.Name);
            }
        }
    }

    /// <summary>
    /// Adds the agents this server is configured to expose, in a stable order.
    /// </summary>
    /// <remarks>
    /// An agent needs a name and a description to be exposed at all: the description is the only signal an MCP client
    /// has for what the agent is for. Availability (<c>AlwaysAvailable</c> versus <c>OnDemand</c>) is deliberately
    /// ignored: that governs a completion's token budget, not who may reach the agent from outside. An agent runs its
    /// own configured tools, each checked for the same caller, which the tool allow-list neither grants nor restricts.
    /// Exposing all agents leaves out the ones built into the application: they work on the documents of a chat, which
    /// an MCP client has none of, and most are open to anyone. Naming one exposes it.
    /// </remarks>
    private static async Task AddAgentsAsync(
        IServiceProvider services,
        McpServerOptions serverOptions,
        List<McpExposedTool> table,
        HashSet<string> seenNames,
        List<AIToolAccessSubject> denied,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var exposeAllAgents = serverOptions.ExposeAllAgents;

        if (!exposeAllAgents && serverOptions.Agents is not { Count: > 0 })
        {
            return;
        }

        var profileManager = services.GetService<IAIProfileManager>();
        var agents = profileManager is null ? null : await profileManager.GetAsync(AIProfileType.Agent, cancellationToken);

        if (agents is null)
        {
            return;
        }

        var allowList = exposeAllAgents ? null : BuildAllowList(serverOptions.Agents);

        foreach (var agent in agents)
        {
            if (string.IsNullOrEmpty(agent.Name) ||
                string.IsNullOrEmpty(agent.Description) ||
                (exposeAllAgents ? agent.IsSystemAgent() : !allowList.Contains(agent.Name)))
            {
                continue;
            }

            var subject = AIToolAccessSubject.ForAgentProfile(agent);

            if (!await services.IsAIAgentOfferedAsync(agent, cancellationToken))
            {
                denied?.Add(subject);

                continue;
            }

            if (!seenNames.Add(agent.Name))
            {
                // A name collision is a configuration mistake, resolved and logged rather than allowed to fail the listing.
                logger?.LogWarning("Agent '{AgentName}' is not exposed over MCP because a tool of the same name is already exposed.", agent.Name);

                continue;
            }

            table.Add(new McpExposedTool
            {
                Name = agent.Name,

                // The call is checked and audited like any other: an agent is an external tool.
                Function = new AgentProxyTool(agent.Name, agent.Description).WithAccessCheck(subject, logger),
                Tool = new Tool
                {
                    Name = agent.Name,
                    Description = agent.Description,
                    InputSchema = AgentInputSchema,

                    // An agent runs its own tools, which can reach anything.
                    Annotations = McpServerBuilderExtensions.CreateAnnotations(subject.Kind),
                },
            });
        }
    }
}
