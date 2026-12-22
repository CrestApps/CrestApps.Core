using System.Security.Claims;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.AI.WebMcp.Models;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.WebMcp.Services;

/// <summary>
/// Lists and calls the AI tools a user may give to browser agents, from the same tool catalog and tool instances the rest
/// of the AI services use. As for the MCP server, <see cref="IAIToolAccessGate"/> alone decides at run time: a tool is
/// listed when the gate offers it to the user, and each call runs only when the gate allows that call. A call of a tool
/// that is not listed is not found.
/// </summary>
/// <remarks>
/// The rules for picking a tool in an editor (<see cref="IAIToolAccessEvaluator"/>) do not apply here: WebMCP does not
/// save a choice of tools, it calls them for the user, as a chat does.
/// </remarks>
public sealed class DefaultWebMcpToolService : IWebMcpToolService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly AIToolDefinitionOptions _toolDefinitions;
    private readonly IOptionsMonitor<WebMcpOptions> _options;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="DefaultWebMcpToolService"/> class.
    /// </summary>
    /// <param name="serviceProvider">The request services, which resolve the tools and are given to them.</param>
    /// <param name="toolDefinitions">The registered AI tool definitions.</param>
    /// <param name="options">The WebMCP options.</param>
    /// <param name="logger">The logger.</param>
    public DefaultWebMcpToolService(
        IServiceProvider serviceProvider,
        IOptions<AIToolDefinitionOptions> toolDefinitions,
        IOptionsMonitor<WebMcpOptions> options,
        ILogger<DefaultWebMcpToolService> logger)
    {
        _serviceProvider = serviceProvider;
        _toolDefinitions = toolDefinitions.Value;
        _options = options;
        _logger = logger;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<WebMcpToolDescriptor>> GetToolsAsync(ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);

        var denied = new List<AIToolAccessSubject>();
        var tools = await ResolveToolsAsync(user, denied, cancellationToken);

        // The tools the user may not use are audited in one entry for the request.
        await AIToolAuditor.RecordOfferDenialsAsync(
            _serviceProvider,
            AIToolCaller.FromPrincipal(user),
            denied.Select(subject => subject.Name).ToList(),
            _logger,
            cancellationToken,
            AIToolCallPath.WebMcp);

        return tools
            .Select(tool => tool.Descriptor)
            .ToList();
    }

    /// <inheritdoc/>
    public async Task<WebMcpToolInvocationResult> InvokeAsync(
        ClaimsPrincipal user,
        string name,
        IDictionary<string, object> arguments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);

        if (string.IsNullOrWhiteSpace(name))
        {
            return WebMcpToolInvocationResult.NotFound();
        }

        var denied = new List<AIToolAccessSubject>();
        var tools = await ResolveToolsAsync(user, denied, cancellationToken);
        var tool = tools.FirstOrDefault(candidate => string.Equals(candidate.Descriptor.Name, name, StringComparison.Ordinal));

        if (tool.Function is null)
        {
            // A call of a tool the user may not use is audited; a call of a name nothing exposes is not.
            var refused = denied.FirstOrDefault(subject => string.Equals(subject.Name, name, StringComparison.Ordinal));

            if (refused is not null)
            {
                // Recorded on the WebMCP path, with the arguments the call was sent with (redacted).
                using var refusedPath = AIToolCallPath.Begin(AIToolCallPath.WebMcp);

                await AIToolAuditor.RecordCallAsync(
                    _serviceProvider,
                    refused,
                    AIToolCaller.FromPrincipal(user),
                    AIToolAuditOutcome.Denied,
                    "not_offered",
                    arguments is null ? null : new AIFunctionArguments(arguments),
                    _logger,
                    cancellationToken);
            }

            return WebMcpToolInvocationResult.NotFound();
        }

        var functionArguments = new AIFunctionArguments
        {
            Services = _serviceProvider,
        };

        if (arguments is not null)
        {
            foreach (var argument in arguments)
            {
                functionArguments[argument.Key] = argument.Value;
            }
        }

        try
        {
            // The call runs as the user it was offered to: the tool's own access check, and the tool itself, read the
            // caller from the user accessor, which must be the principal the offer was decided for. The scope is opened
            // here, where the tool runs, so it is not undone before the call.
            using var userScope = _serviceProvider.GetService<IUserAccessor>()?.BeginScope(user);

            // A WebMCP call stands in for a top-level completion, so it opens the invocation scope tools expect.
            using var invocationScope = AIInvocationScope.Begin();
            using var callPath = AIToolCallPath.Begin(AIToolCallPath.WebMcp);

            var outcome = await AIToolInvocation.InvokeWithOutcomeAsync(tool.Function, functionArguments, "webmcp", cancellationToken);
            var text = WebMcpToolResultFormatter.Format(outcome.Result);

            // A call the tool refused, such as one its access rule denied, is an error to the agent, not a result.
            return outcome.Failed
                ? WebMcpToolInvocationResult.Failure(text)
                : WebMcpToolInvocationResult.Success(text);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The WebMCP tool '{ToolName}' failed.", name);

            return WebMcpToolInvocationResult.Failure("The tool failed. The details are in the site's log.");
        }
    }

    private async Task<List<(WebMcpToolDescriptor Descriptor, AIFunction Function)>> ResolveToolsAsync(
        ClaimsPrincipal user,
        List<AIToolAccessSubject> denied,
        CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        var namedTools = BuildAllowList(options.Tools);
        var tools = new List<(WebMcpToolDescriptor Descriptor, AIFunction Function)>();
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var caller = AIToolCaller.FromPrincipal(user);

        foreach (var (key, definition) in _toolDefinitions.Tools)
        {
            // A tool that declares no rule would refuse every call, and a tool the gate does not offer to the user would
            // refuse their calls, so neither is given. A tool registered in code checks each call itself.
            if (!definition.IsSelectable() ||
                definition.AccessRule is null ||
                !definition.IsExposedToDirectClients(key, options.ExposeAllTools, namedTools))
            {
                continue;
            }

            var definitionSubject = AIToolAccessSubject.ForDefinition(definition);

            if (!await IsOfferedAsync(definitionSubject, caller, cancellationToken))
            {
                denied.Add(definitionSubject);

                continue;
            }

            var function = CreateFunction(key);

            if (function is null || !seenNames.Add(function.Name))
            {
                continue;
            }

            var descriptor = CreateDescriptor(function, definition.Title, definition.Description);

            descriptor.Kind = definition.Kind == AIToolKind.Unspecified
                ? null
                : definition.Kind.ToString().ToLowerInvariant();

            tools.Add((descriptor, function));
        }

        var instanceCatalog = _serviceProvider.GetService<INamedCatalog<AIToolInstance>>();
        var aiOptions = _serviceProvider.GetService<IOptions<AIOptions>>()?.Value;

        if (instanceCatalog is null || aiOptions is null)
        {
            return tools;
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
                _logger.LogError(ex, "The access rules of the AI tool instance '{InstanceName}' could not be read, so it is not exposed.", instance.Name);

                continue;
            }
            // The same rules as the MCP server: the settings expose it, it needs no approval (nobody can approve a page
            // agent's call), the instance is exposed to WebMCP, and the gate offers it to the user.
            if (!access.IsExposedToDirectClients(options.ExposeAllTools, namedTools, functionName, instance.Name))
            {
                continue;
            }

            if (!await IsOfferedAsync(subject, caller, cancellationToken))
            {
                denied.Add(subject);

                continue;
            }

            var function = CreateInstanceFunction(instance);

            if (function is null || !seenNames.Add(function.Name))
            {
                continue;
            }

            var descriptor = CreateDescriptor(function, instance.Name, instance.Description);

            descriptor.Kind = access.Kind == AIToolKind.Unspecified
                ? null
                : access.Kind.ToString().ToLowerInvariant();

            // The call checks the user's access again, as a call from a chat does.
            tools.Add((descriptor, function.WithAccessCheck(subject, _logger)));
        }

        return tools;
    }

    private async ValueTask<bool> IsOfferedAsync(AIToolAccessSubject subject, AIToolCaller caller, CancellationToken cancellationToken)
    {
        var gate = _serviceProvider.GetService<IAIToolAccessGate>();

        if (gate is null)
        {
            return subject.Rule?.IsAnonymousSafe == true;
        }

        return await gate.CanOfferAsync(subject, caller, cancellationToken);
    }

    private AIFunction CreateFunction(string key)
    {
        try
        {
            return _serviceProvider.GetKeyedService<AITool>(key) as AIFunction;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The AI tool '{ToolName}' could not be created for WebMCP.", key);

            return null;
        }
    }

    private AIFunction CreateInstanceFunction(AIToolInstance instance)
    {
        try
        {
            var source = _serviceProvider.GetKeyedService<IAIToolInstanceSource>(instance.Source);

            return source?.CreateTool(instance) as AIFunction;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The AI tool instance '{InstanceName}' could not be created for WebMCP.", instance.Name);

            return null;
        }
    }

    private static WebMcpToolDescriptor CreateDescriptor(AIFunction function, string title, string description)
    {
        return new WebMcpToolDescriptor
        {
            Name = function.Name,
            Title = string.IsNullOrWhiteSpace(title)
                ? function.Name
                : title,
            Description = string.IsNullOrWhiteSpace(function.Description)
                ? description
                : function.Description,
            InputSchema = function.JsonSchema,
        };
    }

    private static HashSet<string> BuildAllowList(IEnumerable<string> names)
    {
        var allowList = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in names ?? [])
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                allowList.Add(name.Trim());
            }
        }

        return allowList;
    }
}
