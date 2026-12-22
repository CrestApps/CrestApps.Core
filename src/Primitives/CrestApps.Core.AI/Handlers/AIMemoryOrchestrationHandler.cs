using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Memory;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.AI.Tools;
using CrestApps.Core.Security;
using CrestApps.Core.Templates.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Handlers;

internal sealed class AIMemoryOrchestrationHandler : IOrchestrationContextBuilderHandler
{
    private readonly ITemplateService _templateService;
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IOptionsMonitor<ChatInteractionMemoryOptions> _chatInteractionMemoryOptions;
    private readonly AIToolDefinitionOptions _toolDefinitions;
    private readonly ILogger<AIMemoryOrchestrationHandler> _logger;
    private readonly IUserAccessor _userAccessor;

    /// <summary>
    /// Initializes a new instance of the <see cref="AIMemoryOrchestrationHandler"/> class.
    /// </summary>
    /// <param name="templateService">The template service.</param>
    /// <param name="httpContextAccessor">The http context accessor.</param>
    /// <param name="chatInteractionMemoryOptions">The chat interaction memory options.</param>
    /// <param name="toolDefinitions">The tool definitions.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="userAccessor">The caller the memory belongs to.</param>
    public AIMemoryOrchestrationHandler(
        ITemplateService templateService,
        IHttpContextAccessor httpContextAccessor,
        IOptionsMonitor<ChatInteractionMemoryOptions> chatInteractionMemoryOptions,
        IOptions<AIToolDefinitionOptions> toolDefinitions,
        ILogger<AIMemoryOrchestrationHandler> logger,
        IUserAccessor userAccessor = null)
    {
        _templateService = templateService;
        _httpContextAccessor = httpContextAccessor;
        _chatInteractionMemoryOptions = chatInteractionMemoryOptions;
        _toolDefinitions = toolDefinitions.Value;
        _logger = logger;
        _userAccessor = userAccessor;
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
        if (context.OrchestrationContext.CompletionContext is null)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Skipping memory orchestration for {ResourceType}: completion context is null.", context.Resource.GetType().Name);
            }

            return;
        }

        var userId = AIMemoryOrchestrationContextHelper.GetAuthenticatedUserId(_userAccessor, _httpContextAccessor);
        if (string.IsNullOrEmpty(userId))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Skipping memory orchestration for {ResourceType}: user is not authenticated.", context.Resource.GetType().Name);
            }

            return;
        }

        var isEnabled = AIMemoryOrchestrationContextHelper.IsEnabled(context.Resource, _chatInteractionMemoryOptions.CurrentValue);
        if (!isEnabled)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Skipping memory orchestration for {ResourceType}: memory is disabled.", context.Resource.GetType().Name);
            }

            return;
        }

        context.OrchestrationContext.CompletionContext.AdditionalProperties[AICompletionContextKeys.HasMemory] = true;
        AIInvocationScope.Current?.Items.TryAdd(MemoryConstants.CompletionContextKeys.UserId, userId);
        // The system prompt names only the tools the caller may be offered.
        var memoryTools = await context.OrchestrationContext.ServiceProvider.GetOfferedAIToolsAsync(
            _toolDefinitions.Tools.Where(t => t.Value.HasPurpose(AIToolPurposes.Memory)).Select(t => t.Value),
            cancellationToken);
        context.OrchestrationContext.MustIncludeTools.AddRange(memoryTools.Select(tool => tool.Name));
        var offeredNames = memoryTools.Select(tool => tool.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var arguments = new Dictionary<string, object> { ["tools"] = memoryTools, };

        // A memory tool is named in the instructions only when it is offered to the caller.
        AddToolName(arguments, offeredNames, "searchToolName", SearchUserMemoriesTool.TheName);
        AddToolName(arguments, offeredNames, "listToolName", ListUserMemoriesTool.TheName);
        AddToolName(arguments, offeredNames, "saveToolName", SaveUserMemoryTool.TheName);
        AddToolName(arguments, offeredNames, "removeToolName", RemoveUserMemoryTool.TheName);

        var header = await _templateService.RenderAsync(MemoryConstants.TemplateIds.MemoryAvailability, arguments, cancellationToken);
        if (!string.IsNullOrEmpty(header))
        {
            context.OrchestrationContext.SystemMessageBuilder.AppendLine();
            context.OrchestrationContext.SystemMessageBuilder.Append(header);
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Enabled memory orchestration for {ResourceType} and exposed tools: {Tools}.", context.Resource.GetType().Name, string.Join(", ", memoryTools.Select(tool => tool.Name)));
        }
    }

    private static void AddToolName(Dictionary<string, object> arguments, HashSet<string> offeredNames, string key, string toolName)
    {
        if (offeredNames.Contains(toolName))
        {
            arguments[key] = toolName;
        }
    }
}
