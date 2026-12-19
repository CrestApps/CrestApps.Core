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
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using McpServerOptions = CrestApps.Core.AI.Mcp.Models.McpServerOptions;

namespace CrestApps.Core.AI.Mcp;

/// <summary>
/// Provides extension methods for MCP Server Builder.
/// </summary>
public static class McpServerBuilderExtensions
{
    /// <summary>
    /// The tool source a call from an MCP client is recorded under, apart from the tools a model calls.
    /// </summary>
    private const string McpServerToolSource = "mcp_server";

    /// <summary>
    /// The input schema advertised for an agent exposed as a tool. It mirrors the schema
    /// <c>AgentProxyTool</c> presents to the model, so an MCP client calls an agent exactly the way the
    /// orchestrator does.
    /// </summary>
    private static readonly JsonElement AgentInputSchema = JsonSerializer.Deserialize<JsonElement>(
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
    /// Registers the standard CrestApps MCP server handlers for tools, prompts, and resources.
    /// This wires the CrestApps tool registry (<see cref="AIToolDefinitionOptions"/>),
    /// <see cref="IMcpServerPromptService"/>, and <see cref="IMcpServerResourceService"/>
    /// into the MCP protocol so both Orchard Core and standalone MVC hosts share the same handler logic.
    /// Only selectable tools (those that are neither system tools nor hidden) are ever exposed, so
    /// system tools that the orchestrator auto-includes are never listed or callable over MCP. A tool, tool instance or
    /// agent that <see cref="IAIToolAccessGate"/> does not offer to the client's principal is neither listed nor callable:
    /// a call names it in vain and is answered that the tool is not found.
    /// Which of those selectable tools and tool instances are actually listed and callable is further
    /// controlled by the <see cref="McpServerOptions"/> site settings allow-list. A tool that requires an approval is
    /// never exposed, because nobody can approve a call an MCP client makes. A call a tool refuses, or any failure the
    /// tool reports, is answered with <see cref="CallToolResult.IsError"/> set.
    /// Agent profiles named in <see cref="McpServerOptions.Agents"/> are exposed as tools too, under their
    /// own switch so enabling every tool never silently enables every agent. Invoking one runs that agent
    /// with the tools its own profile configures, which the tool allow-list neither grants nor restricts.
    /// </summary>
    /// <param name="builder">The builder.</param>
    public static IMcpServerBuilder WithCrestAppsHandlers(this IMcpServerBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder
            .WithListToolsHandler(async (request, cancellationToken) =>
            {
                var serverOptions = request.Services.GetRequiredService<IOptionsMonitor<McpServerOptions>>().CurrentValue;
                var exposeAll = serverOptions.ExposeAllTools;
                var allowList = BuildAllowList(serverOptions.Tools);
                var toolDefinitions = request.Services.GetRequiredService<IOptions<AIToolDefinitionOptions>>().Value;
                ILogger logger = null;
                var tools = new List<Tool>();
                var seenNames = new HashSet<string>(StringComparer.Ordinal);

                foreach (var (name, definition) in toolDefinitions.Tools)
                {
                    // A tool the client may not use leaves no trace in the list.
                    if (!IsCodeToolExposed(toolDefinitions, exposeAll, allowList, name, definition) ||
                        !await request.Services.IsAIToolOfferedAsync(AIToolAccessSubject.ForDefinition(definition), cancellationToken))
                    {
                        continue;
                    }

                    try
                    {
                        if (request.Services.GetKeyedService<AITool>(name) is AIFunction aiFunction && seenNames.Add(aiFunction.Name))
                        {
                            tools.Add(new Tool
                            {
                                Name = aiFunction.Name,
                                Description = aiFunction.Description,
                                InputSchema = aiFunction.JsonSchema,
                                Annotations = CreateAnnotations(definition.Kind),
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        logger ??= request.Services.GetRequiredService<ILogger<IMcpServerPromptService>>();
                        logger.LogError(ex, "Error creating tool instance for '{ToolName}'.", name);
                    }
                }

                var instanceCatalog = request.Services.GetService<INamedCatalog<AIToolInstance>>();

                if (instanceCatalog is not null)
                {
                    var instances = await instanceCatalog.GetAllAsync(cancellationToken);

                    foreach (var instance in instances)
                    {
                        if (string.IsNullOrEmpty(instance.Source))
                        {
                            continue;
                        }

                        var functionName = instance.GetFunctionName();

                        if (!IsAllowed(exposeAll, allowList, functionName, instance.Name) ||
                            !await request.Services.IsAIToolOfferedAsync(AIToolAccessSubject.ForToolInstance(instance, functionName), cancellationToken))
                        {
                            continue;
                        }

                        var source = request.Services.GetKeyedService<IAIToolInstanceSource>(instance.Source);

                        if (source is null)
                        {
                            continue;
                        }

                        try
                        {
                            if (source.CreateTool(instance) is AIFunction aiFunction && seenNames.Add(aiFunction.Name))
                            {
                                tools.Add(new Tool
                                {
                                    Name = aiFunction.Name,
                                    Description = aiFunction.Description,
                                    InputSchema = aiFunction.JsonSchema,
                                });
                            }
                        }
                        catch (Exception ex)
                        {
                            logger ??= request.Services.GetRequiredService<ILogger<IMcpServerPromptService>>();
                            logger.LogError(ex, "Error creating tool for instance '{InstanceName}'.", instance.Name);
                        }
                    }
                }

                // Agents are enumerated last so a name they share with a tool or instance resolves to that
                // tool, matching the call handler's resolution order.
                foreach (var agent in await GetAllowedAgentsAsync(request.Services, serverOptions, cancellationToken))
                {
                    if (!seenNames.Add(agent.Name))
                    {
                        // A name collision is a configuration mistake, not an exceptional one, so it is
                        // resolved and logged rather than allowed to fail the whole listing.
                        logger ??= request.Services.GetService<ILogger<IMcpServerPromptService>>();
                        logger?.LogWarning(
                            "Agent '{AgentName}' is not exposed over MCP because a tool of the same name is already exposed.",
                            agent.Name);

                        continue;
                    }

                    tools.Add(new Tool
                    {
                        Name = agent.Name,
                        Description = agent.Description,
                        InputSchema = AgentInputSchema,
                    });
                }

                return new ListToolsResult { Tools = tools };
            })
            .WithCallToolHandler(async (request, cancellationToken) =>
            {
                // Tools invoked over MCP run outside any completion, so nothing has established the ambient
                // invocation scope they expect. Without it an agent silently runs with its tools disabled
                // (AgentProxyTool treats an untrackable depth as unsafe) and citation-emitting tools fall back
                // to local reference numbering. Beginning a scope here makes an MCP call behave like the
                // top-level completion it stands in for.
                using var invocationScope = AIInvocationScope.Begin();

                var serverOptions = request.Services.GetRequiredService<IOptionsMonitor<McpServerOptions>>().CurrentValue;
                var exposeAll = serverOptions.ExposeAllTools;
                var allowList = BuildAllowList(serverOptions.Tools);
                var toolDefinitions = request.Services.GetRequiredService<IOptions<AIToolDefinitionOptions>>().Value;

                var logger = request.Services.GetService<ILogger<IMcpServerPromptService>>();
                // A tool the client may not use is not found, as if it did not exist.
                var codeTool = await ResolveAllowedCodeToolAsync(request.Services, toolDefinitions, exposeAll, allowList, request.Params.Name, logger, cancellationToken);

                if (codeTool is not null)
                {
                    var outcome = await AIToolInvocation.InvokeWithOutcomeAsync(codeTool, BuildArguments(request), McpServerToolSource, cancellationToken);

                    return McpToolResultMapper.ToCallToolResult(outcome.Result, outcome.Failed);
                }

                var instanceCatalog = request.Services.GetService<INamedCatalog<AIToolInstance>>();

                if (instanceCatalog is not null)
                {
                    var instanceFunction = await ResolveAllowedInstanceFunctionAsync(
                        request.Services,
                        instanceCatalog,
                        exposeAll,
                        allowList,
                        request.Params.Name,
                        logger,
                        cancellationToken);

                    if (instanceFunction is not null)
                    {
                        var outcome = await AIToolInvocation.InvokeWithOutcomeAsync(instanceFunction, BuildArguments(request), McpServerToolSource, cancellationToken);

                        return McpToolResultMapper.ToCallToolResult(outcome.Result, outcome.Failed);
                    }
                }

                // The name must be the one tools/list gives, exactly: an agent is matched by its name, not by a name
                // that differs only in case.
                var agent = (await GetAllowedAgentsAsync(request.Services, serverOptions, cancellationToken))
                    .FirstOrDefault(candidate => string.Equals(candidate.Name, request.Params.Name, StringComparison.Ordinal));

                if (agent is not null)
                {
                    // The agent runs its own configured tools. The allow-list governs which agents a client
                    // may invoke, never what an agent uses internally to do its job — filtering those would
                    // force an operator to expose each of them directly, which is the opposite of the point.
                    var agentTool = new AgentProxyTool(agent.Name, agent.Description);
                    var agentOutcome = await AIToolInvocation.InvokeWithOutcomeAsync(agentTool, BuildArguments(request), McpServerToolSource, cancellationToken);

                    return McpToolResultMapper.ToCallToolResult(agentOutcome.Result, agentOutcome.Failed);
                }

                throw new McpException($"Tool '{request.Params.Name}' not found.");
            })
            .WithListPromptsHandler(async (request, cancellationToken) =>
            {
                var promptService = request.Services.GetRequiredService<IMcpServerPromptService>();

                return new ListPromptsResult
                {
                    Prompts = await promptService.ListAsync(),
                };
            })
            .WithGetPromptHandler(async (request, cancellationToken) =>
            {
                var promptService = request.Services.GetRequiredService<IMcpServerPromptService>();

                return await promptService.GetAsync(request, cancellationToken);
            })
            .WithListResourcesHandler(async (request, cancellationToken) =>
            {
                var resourceService = request.Services.GetRequiredService<IMcpServerResourceService>();

                return new ListResourcesResult
                {
                    Resources = await resourceService.ListAsync(),
                };
            })
            .WithListResourceTemplatesHandler(async (request, cancellationToken) =>
            {
                var resourceService = request.Services.GetRequiredService<IMcpServerResourceService>();

                return new ListResourceTemplatesResult
                {
                    ResourceTemplates = await resourceService.ListTemplatesAsync(),
                };
            })
            .WithReadResourceHandler(async (request, cancellationToken) =>
            {
                var resourceService = request.Services.GetRequiredService<IMcpServerResourceService>();

                return await resourceService.ReadAsync(request, cancellationToken);
            });
    }

    /// <summary>
    /// Gets the agent profiles this server is configured to expose, in a stable order.
    /// </summary>
    /// <remarks>
    /// An agent needs a name and a description to be exposed at all: the description is the only signal an
    /// MCP client has for what the agent is for, and an agent nobody can tell apart is worse than an absent
    /// one. Availability (<c>AlwaysAvailable</c> versus <c>OnDemand</c>) is deliberately ignored — that
    /// governs a completion's token budget, not who may reach the agent from outside.
    /// </remarks>
    /// <param name="services">The request services.</param>
    /// <param name="serverOptions">The server exposure settings.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The exposable agent profiles.</returns>
    private static async Task<IReadOnlyList<AIProfile>> GetAllowedAgentsAsync(
        IServiceProvider services,
        McpServerOptions serverOptions,
        CancellationToken cancellationToken)
    {
        var exposeAllAgents = serverOptions.ExposeAllAgents;

        if (!exposeAllAgents && serverOptions.Agents is not { Count: > 0 })
        {
            return [];
        }

        var profileManager = services.GetService<IAIProfileManager>();

        if (profileManager is null)
        {
            return [];
        }

        var agents = await profileManager.GetAsync(AIProfileType.Agent, cancellationToken);

        if (agents is null)
        {
            return [];
        }

        var allowList = exposeAllAgents ? null : BuildAllowList(serverOptions.Agents);
        var allowed = new List<AIProfile>();

        foreach (var agent in agents)
        {
            // An agent the client may not use is neither listed nor callable.
            if (!string.IsNullOrEmpty(agent.Name) &&
                !string.IsNullOrEmpty(agent.Description) &&
                IsAllowed(exposeAllAgents, allowList, agent.Name) &&
                await services.IsAIToolOfferedAsync(AIToolAccessSubject.ForAgentProfile(agent), cancellationToken))
            {
                allowed.Add(agent);
            }
        }

        return allowed;
    }

    private static HashSet<string> BuildAllowList(IEnumerable<string> names)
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

    private static bool IsAllowed(bool exposeAll, HashSet<string> allowList, params string[] candidates)
    {
        if (exposeAll)
        {
            return true;
        }

        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrEmpty(candidate) && allowList.Contains(candidate))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Determines whether the settings let a code-registered tool be listed and called: it is selectable, it declares
    /// who may call it (a tool without a rule would refuse every call), and the settings expose it (see
    /// <see cref="AIToolExposureExtensions.IsExposedToDirectClients"/>, which WebMCP shares). Whether the client may use
    /// it is asked of <see cref="IAIToolAccessGate"/> next.
    /// </summary>
    /// <param name="toolDefinitions">The registered tools.</param>
    /// <param name="exposeAll">Whether the server exposes every tool.</param>
    /// <param name="allowList">The names the server's settings list.</param>
    /// <param name="name">The name the tool is registered under.</param>
    /// <param name="definition">The definition of the tool.</param>
    /// <returns><see langword="true"/> when the tool is listed and callable.</returns>
    private static bool IsCodeToolExposed(
        AIToolDefinitionOptions toolDefinitions,
        bool exposeAll,
        HashSet<string> allowList,
        string name,
        AIToolDefinitionEntry definition)
    {
        return definition.IsSelectable() &&
            !toolDefinitions.IsLeftOutForMissingRule(definition) &&
            definition.IsExposedToDirectClients(name, exposeAll, allowList);
    }

    /// <summary>
    /// Creates the MCP annotations that tell a client what a tool of the given kind does. Each hint is set
    /// explicitly, because the MCP defaults are <c>openWorldHint: true</c> and, for a tool that is not read-only,
    /// <c>destructiveHint: true</c>: a hint left out would tell a client that every tool reaches the outside world
    /// and that an external tool destroys data.
    /// </summary>
    /// <param name="kind">The kind of the tool.</param>
    /// <returns>The annotations, or <see langword="null"/> for a tool without a kind.</returns>
    internal static ToolAnnotations CreateAnnotations(AIToolKind kind)
    {
        return kind switch
        {
            AIToolKind.Read => new ToolAnnotations { ReadOnlyHint = true, OpenWorldHint = false },
            AIToolKind.Write => new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, OpenWorldHint = false },
            AIToolKind.Destructive => new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = true, OpenWorldHint = false },
            AIToolKind.External => new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, OpenWorldHint = true },
            AIToolKind.Security => new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = true, OpenWorldHint = false },
            _ => null,
        };
    }

    private static async Task<AIFunction> ResolveAllowedCodeToolAsync(
        IServiceProvider services,
        AIToolDefinitionOptions toolDefinitions,
        bool exposeAll,
        HashSet<string> allowList,
        string protocolName,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (toolDefinitions.Tools.TryGetValue(protocolName, out var direct) &&
            IsCodeToolExposed(toolDefinitions, exposeAll, allowList, protocolName, direct) &&
            await services.IsAIToolOfferedAsync(AIToolAccessSubject.ForDefinition(direct), cancellationToken) &&
            TryCreateFunction(services, protocolName, logger) is { } directFunction &&
            string.Equals(directFunction.Name, protocolName, StringComparison.Ordinal))
        {
            return directFunction;
        }

        foreach (var (name, definition) in toolDefinitions.Tools)
        {
            if (!IsCodeToolExposed(toolDefinitions, exposeAll, allowList, name, definition) ||
                !await services.IsAIToolOfferedAsync(AIToolAccessSubject.ForDefinition(definition), cancellationToken))
            {
                continue;
            }

            if (TryCreateFunction(services, name, logger) is { } function &&
                string.Equals(function.Name, protocolName, StringComparison.Ordinal))
            {
                return function;
            }
        }

        return null;
    }

    private static AIFunction TryCreateFunction(IServiceProvider services, string key, ILogger logger)
    {
        try
        {
            return services.GetKeyedService<AITool>(key) as AIFunction;
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Error creating tool '{ToolName}'.", key);

            return null;
        }
    }

    /// <summary>
    /// Finds the tool instance a call names, the way <c>tools/list</c> lists it: an instance the settings expose, whose
    /// function has exactly the name of the call. An instance is never matched by its own name or by a name that
    /// differs only in case, so a call cannot reach an instance under a name that was not listed.
    /// </summary>
    /// <param name="services">The request services.</param>
    /// <param name="catalog">The tool instance catalog.</param>
    /// <param name="exposeAll">Whether the server exposes every tool.</param>
    /// <param name="allowList">The names the server's settings list.</param>
    /// <param name="protocolName">The tool name of the call.</param>
    /// <param name="logger">The logger, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The function of the instance, or <see langword="null"/> when no exposed instance has the name.</returns>
    private static async Task<AIFunction> ResolveAllowedInstanceFunctionAsync(
        IServiceProvider services,
        INamedCatalog<AIToolInstance> catalog,
        bool exposeAll,
        HashSet<string> allowList,
        string protocolName,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var instances = await catalog.GetAllAsync(cancellationToken);

        foreach (var instance in instances)
        {
            if (string.IsNullOrEmpty(instance.Source) ||
                !IsAllowed(exposeAll, allowList, instance.GetFunctionName(), instance.Name) ||
                !await services.IsAIToolOfferedAsync(AIToolAccessSubject.ForToolInstance(instance, instance.GetFunctionName()), cancellationToken))
            {
                continue;
            }

            var source = services.GetKeyedService<IAIToolInstanceSource>(instance.Source);

            if (source is null)
            {
                continue;
            }

            try
            {
                if (source.CreateTool(instance) is AIFunction function &&
                    string.Equals(function.Name, protocolName, StringComparison.Ordinal))
                {
                    return function;
                }
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Error creating tool for instance '{InstanceName}'.", instance.Name);
            }
        }

        return null;
    }

    private static AIFunctionArguments BuildArguments(RequestContext<CallToolRequestParams> request)
    {
        var arguments = new AIFunctionArguments
        {
            Services = request.Services,
            Context = new Dictionary<object, object>
            {
                ["mcpRequest"] = request,
            },
        };

        if (request.Params.Arguments is not null)
        {
            foreach (var kvp in request.Params.Arguments)
            {
                arguments[kvp.Key] = kvp.Value;
            }
        }

        return arguments;
    }
}
