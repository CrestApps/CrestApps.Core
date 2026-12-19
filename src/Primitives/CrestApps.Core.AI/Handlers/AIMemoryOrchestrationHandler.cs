using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Memory;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.AI.Tools;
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

    /// <summary>
    /// Initializes a new instance of the <see cref="AIMemoryOrchestrationHandler"/> class.
    /// </summary>
    /// <param name="templateService">The template service.</param>
    /// <param name="httpContextAccessor">The http context accessor.</param>
    /// <param name="chatInteractionMemoryOptions">The chat interaction memory options.</param>
    /// <param name="toolDefinitions">The tool definitions.</param>
    /// <param name="logger">The logger.</param>
    public AIMemoryOrchestrationHandler(
        ITemplateService templateService,
        IHttpContextAccessor httpContextAccessor,
        IOptionsMonitor<ChatInteractionMemoryOptions> chatInteractionMemoryOptions,
        IOptions<AIToolDefinitionOptions> toolDefinitions,
        ILogger<AIMemoryOrchestrationHandler> logger)
    {
        _templateService = templateService;
        _httpContextAccessor = httpContextAccessor;
        _chatInteractionMemoryOptions = chatInteractionMemoryOptions;
        _toolDefinitions = toolDefinitions.Value;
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
        if (context.OrchestrationContext.CompletionContext is null)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Skipping memory orchestration for {ResourceType}: completion context is null.", context.Resource.GetType().Name);
            }

            return;
        }

        var userId = AIMemoryOrchestrationContextHelper.GetAuthenticatedUserId(_httpContextAccessor);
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
        var header = await _templateService.RenderAsync(MemoryConstants.TemplateIds.MemoryAvailability, new Dictionary<string, object> { ["tools"] = memoryTools, ["searchToolName"] = SearchUserMemoriesTool.TheName, ["listToolName"] = ListUserMemoriesTool.TheName, ["saveToolName"] = SaveUserMemoryTool.TheName, ["removeToolName"] = RemoveUserMemoryTool.TheName, }, cancellationToken);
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
}
