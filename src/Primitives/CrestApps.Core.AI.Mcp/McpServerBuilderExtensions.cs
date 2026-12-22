using CrestApps.Core.AI.Mcp.Services;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using McpServerOptions = CrestApps.Core.AI.Mcp.Models.McpServerOptions;
using SdkServerOptions = ModelContextProtocol.Server.McpServerOptions;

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
    /// The category the MCP server handlers log under.
    /// </summary>
    internal const string LoggerCategory = "CrestApps.Core.AI.Mcp.McpServer";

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
    /// Tools registered with the MCP SDK (<see cref="McpServerTool"/>) have no access rule, so they are not exposed.
    /// Prompts and resources registered with it are served by the two services above, which check them.
    /// </summary>
    /// <param name="builder">The builder.</param>
    public static IMcpServerBuilder WithCrestAppsHandlers(this IMcpServerBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // The handlers authorize each call for the HTTP request that makes it: a transport that runs a whole session on
        // its first request's execution context is refused when the application starts.
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<HttpServerTransportOptions>, McpTransportOptionsValidator>());
        builder.Services.AddOptions<HttpServerTransportOptions>().ValidateOnStart();
        builder.Services.AddHttpContextAccessor();

        // The SDK copies the tools, prompts and resources registered in the services into collections of its own, and
        // answers from them before it asks the handlers below. Nothing would check who the client is, what the settings
        // expose or record the call, so the collections are emptied and the handlers are the only way in.
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<SdkServerOptions>, McpSdkCollectionsPostConfigure>());

        return builder
            .WithListToolsHandler(async (request, cancellationToken) =>
            {
                McpOriginCheck.EnsureAllowed(request.Services);

                // tools/list and tools/call read the same table, so a call can reach only a tool the list gives.
                var denied = new List<AIToolAccessSubject>();
                var table = await McpExposedToolTable.BuildAsync(request.Services, cancellationToken, denied);

                await AIToolAuditor.RecordOfferDenialsAsync(
                    request.Services,
                    AIToolCaller.From(request.Services.GetService<IUserAccessor>()),
                    denied.Select(subject => subject.Name).ToList(),
                    request.Services.GetService<ILoggerFactory>()?.CreateLogger(LoggerCategory),
                    cancellationToken,
                    AIToolCallPath.Mcp);

                return new ListToolsResult { Tools = table.Select(tool => tool.Tool).ToList() };
            })
            .WithCallToolHandler(async (request, cancellationToken) =>
            {
                McpOriginCheck.EnsureAllowed(request.Services);

                // Tools invoked over MCP run outside any completion, so nothing has established the ambient
                // invocation scope they expect. Without it an agent silently runs with its tools disabled
                // (AgentProxyTool treats an untrackable depth as unsafe) and citation-emitting tools fall back
                // to local reference numbering. Beginning a scope here makes an MCP call behave like the
                // top-level completion it stands in for.
                using var invocationScope = AIInvocationScope.Begin();
                using var callPath = AIToolCallPath.Begin(AIToolCallPath.Mcp);

                // A tool the client may not use, or that the settings do not expose, is not found, as if it did not
                // exist. Only the exact name the list gives is matched.
                var denied = new List<AIToolAccessSubject>();
                var table = await McpExposedToolTable.BuildAsync(request.Services, cancellationToken, denied);
                var tool = McpExposedToolTable.Find(table, request.Params.Name);

                if (tool is null)
                {
                    // A call of a tool the client may not use is audited; a call of a name nothing exposes is not.
                    var refused = denied.FirstOrDefault(subject => string.Equals(subject.Name, request.Params.Name, StringComparison.Ordinal));

                    if (refused is not null)
                    {
                        await AIToolAuditor.RecordCallAsync(
                            request.Services,
                            refused,
                            AIToolCaller.From(request.Services.GetService<IUserAccessor>()),
                            AIToolAuditOutcome.Denied,
                            "not_offered",
                            BuildArguments(request),
                            request.Services.GetService<ILoggerFactory>()?.CreateLogger(LoggerCategory),
                            cancellationToken);
                    }

                    throw new McpException($"Tool '{request.Params.Name}' not found.");
                }

                var outcome = await AIToolInvocation.InvokeWithOutcomeAsync(tool.Function, BuildArguments(request), McpServerToolSource, cancellationToken);

                return McpToolResultMapper.ToCallToolResult(outcome.Result, outcome.Failed);
            })
            .WithListPromptsHandler(async (request, cancellationToken) =>
            {
                McpOriginCheck.EnsureAllowed(request.Services);

                var promptService = request.Services.GetRequiredService<IMcpServerPromptService>();

                return new ListPromptsResult
                {
                    Prompts = await promptService.ListAsync(),
                };
            })
            .WithGetPromptHandler(async (request, cancellationToken) =>
            {
                McpOriginCheck.EnsureAllowed(request.Services);

                var promptService = request.Services.GetRequiredService<IMcpServerPromptService>();

                return await promptService.GetAsync(request, cancellationToken);
            })
            .WithListResourcesHandler(async (request, cancellationToken) =>
            {
                McpOriginCheck.EnsureAllowed(request.Services);

                var resourceService = request.Services.GetRequiredService<IMcpServerResourceService>();

                return new ListResourcesResult
                {
                    Resources = await resourceService.ListAsync(),
                };
            })
            .WithListResourceTemplatesHandler(async (request, cancellationToken) =>
            {
                McpOriginCheck.EnsureAllowed(request.Services);

                var resourceService = request.Services.GetRequiredService<IMcpServerResourceService>();

                return new ListResourceTemplatesResult
                {
                    ResourceTemplates = await resourceService.ListTemplatesAsync(),
                };
            })
            .WithReadResourceHandler(async (request, cancellationToken) =>
            {
                McpOriginCheck.EnsureAllowed(request.Services);

                var resourceService = request.Services.GetRequiredService<IMcpServerResourceService>();

                return await resourceService.ReadAsync(request, cancellationToken);
            });
    }

    /// <summary>
    /// Creates the MCP annotations that tell a client what a tool of the given kind does. The MCP defaults are
    /// <c>openWorldHint: true</c> and, for a tool that is not read-only, <c>destructiveHint: true</c>, so each hint the
    /// kind can back is set: a tool that stays inside the application says so, and a write that only adds or updates
    /// says it destroys nothing. An external tool reaches systems whose effects the kind does not describe, so its
    /// <c>destructiveHint</c> is left to the default rather than claiming it is harmless. No tool claims
    /// <c>idempotentHint</c>: the kind does not say whether calling a tool again has no further effect.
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
            AIToolKind.External => new ToolAnnotations { ReadOnlyHint = false, OpenWorldHint = true },
            AIToolKind.Security => new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = true, OpenWorldHint = false },
            _ => null,
        };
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
