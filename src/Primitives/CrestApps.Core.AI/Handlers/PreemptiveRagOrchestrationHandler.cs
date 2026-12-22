using System.Diagnostics;
using CrestApps.Core.AI.DataSources;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Services;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Templates.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Handlers;

/// <summary>
/// Orchestration handler that coordinates preemptive RAG across all registered
/// <see cref="IPreemptiveRagHandler"/> implementations. Extracts focused search queries
/// once using <see cref="PreemptiveSearchQueryProvider"/> and dispatches them to each handler.
/// After all handlers have run, evaluates the IsInScope constraint and injects a scoping
/// directive if no references were produced.
/// </summary>
internal sealed class PreemptiveRagOrchestrationHandler : IOrchestrationContextBuilderHandler
{
    private readonly IEnumerable<IPreemptiveRagHandler> _handlers;
    private readonly PreemptiveSearchQueryProvider _queryProvider;
    private readonly ITemplateService _templateService;
    private readonly DefaultOrchestratorSettings _settings;
    private readonly ILogger<PreemptiveRagOrchestrationHandler> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PreemptiveRagOrchestrationHandler"/> class.
    /// </summary>
    /// <param name="handlers">The handlers.</param>
    /// <param name="queryProvider">The query provider.</param>
    /// <param name="templateService">The template service.</param>
    /// <param name="settings">The settings.</param>
    /// <param name="logger">The logger.</param>
    public PreemptiveRagOrchestrationHandler(
        IEnumerable<IPreemptiveRagHandler> handlers,
        PreemptiveSearchQueryProvider queryProvider,
        ITemplateService templateService,
        IOptions<DefaultOrchestratorSettings> settings,
        ILogger<PreemptiveRagOrchestrationHandler> logger)
    {
        _handlers = handlers;
        _queryProvider = queryProvider;
        _templateService = templateService;
        _settings = settings.Value;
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
    /// <param name="buildContext">The build context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task BuiltAsync(OrchestrationContextBuiltContext buildContext, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(buildContext.OrchestrationContext.UserMessage))
        {
            return;
        }

        if (!_handlers.Any())
        {
            return;
        }

        var usableHandlers = new List<IPreemptiveRagHandler>();
        foreach (var handler in _handlers)
        {
            if (!await handler.CanHandleAsync(buildContext))
            {
                continue;
            }

            usableHandlers.Add(handler);
        }

        if (usableHandlers.Count == 0)
        {
            return;
        }

        var ragMetadata = AIDataSourceRagMetadataResolver.Resolve(buildContext.Resource);
        // When preemptive RAG is disabled and tools are available, we skip the upfront knowledge
        // search but still inject instructions so the model knows to call search tools. Handlers
        // with their own switch, such as user memory, still run.
        if (!_settings.EnablePreemptiveRag && !buildContext.OrchestrationContext.DisableTools)
        {
            if (usableHandlers.Any(handler => !handler.RunsWhenPreemptiveRagIsDisabled))
            {
                await InjectToolSearchInstructionsAsync(buildContext, ragMetadata, cancellationToken);
            }

            await RunHandlersAsync(buildContext, usableHandlers.Where(handler => handler.RunsWhenPreemptiveRagIsDisabled).ToList());

            return;
        }

        if (!await RunHandlersAsync(buildContext, usableHandlers))
        {
            return;
        }

        // After all handlers have run, check if any references were produced.
        if (ragMetadata?.IsInScope != true)
        {
            var hasAnyRefs = buildContext.OrchestrationContext.Properties.ContainsKey("DataSourceReferences") || buildContext.OrchestrationContext.Properties.ContainsKey("DocumentReferences");
            if (hasAnyRefs)
            {
                var prompt = await _templateService.RenderAsync(AITemplateIds.RagResponseGuidelines, cancellationToken: cancellationToken);
                if (!string.IsNullOrEmpty(prompt))
                {
                    buildContext.OrchestrationContext.SystemMessageBuilder.AppendLine();
                    buildContext.OrchestrationContext.SystemMessageBuilder.AppendLine(prompt);
                }
            }

            return;
        }

        var hasDataSourceRefs = buildContext.OrchestrationContext.Properties.ContainsKey("DataSourceReferences");
        var hasDocumentRefs = buildContext.OrchestrationContext.Properties.ContainsKey("DocumentReferences");
        if (!hasDataSourceRefs && !hasDocumentRefs)
        {
            if (buildContext.OrchestrationContext.DisableTools)
            {
                var prompt = await _templateService.RenderAsync(AITemplateIds.RagScopeNoRefsToolsDisabled, cancellationToken: cancellationToken);
                if (!string.IsNullOrEmpty(prompt))
                {
                    buildContext.OrchestrationContext.SystemMessageBuilder.AppendLine();
                    buildContext.OrchestrationContext.SystemMessageBuilder.AppendLine(prompt);
                }
            }
            else
            {
                var prompt = await _templateService.RenderAsync(AITemplateIds.RagScopeNoRefsToolsEnabled, await CreateSearchToolArgumentsAsync(buildContext.OrchestrationContext.ServiceProvider, cancellationToken), cancellationToken);
                if (!string.IsNullOrEmpty(prompt))
                {
                    buildContext.OrchestrationContext.SystemMessageBuilder.AppendLine();
                    buildContext.OrchestrationContext.SystemMessageBuilder.AppendLine(prompt);
                }
            }
        }
        else
        {
            var prompt = await _templateService.RenderAsync(AITemplateIds.RagScopeWithRefs, cancellationToken: cancellationToken);
            if (!string.IsNullOrEmpty(prompt))
            {
                buildContext.OrchestrationContext.SystemMessageBuilder.AppendLine();
                buildContext.OrchestrationContext.SystemMessageBuilder.AppendLine(prompt);
            }
        }
    }

    private async Task<bool> RunHandlersAsync(OrchestrationContextBuiltContext buildContext, List<IPreemptiveRagHandler> handlers)
    {
        if (handlers.Count == 0)
        {
            return false;
        }

        var queries = await _queryProvider.GetQueriesAsync(buildContext.OrchestrationContext);
        if (queries.Count == 0)
        {
            return false;
        }

        var ragContext = new PreemptiveRagContext(buildContext.OrchestrationContext, buildContext.Resource, queries);
        foreach (var handler in handlers)
        {
            var handlerName = handler.GetType().Name;

            using var activity = CrestAppsTelemetry.ActivitySource.StartActivity("crestapps.rag.preemptive");
            activity?.SetTag(AITelemetry.HandlerTag, handlerName);

            var startTimestamp = Stopwatch.GetTimestamp();
            var outcome = CrestAppsTelemetry.OutcomeOk;

            try
            {
                await handler.HandleAsync(ragContext);
            }
            catch (Exception ex)
            {
                outcome = CrestAppsTelemetry.GetOutcome(ex);
                activity?.SetStatus(ActivityStatusCode.Error, ex.Message).AddException(ex);

                AILog.CountHandlerFailure(handler);

                _logger.LogError(AILog.HandlerFailedEventId, ex, "Preemptive RAG handler '{HandlerType}' failed.", handlerName);
            }
            finally
            {
                AITelemetry.RagPreemptiveDuration.Record(
                    Stopwatch.GetElapsedTime(startTimestamp).TotalSeconds,
                    new KeyValuePair<string, object>(AITelemetry.HandlerTag, handlerName),
                    new KeyValuePair<string, object>(CrestAppsTelemetry.OutcomeTag, outcome));
            }
        }

        return true;
    }

    private async Task InjectToolSearchInstructionsAsync(OrchestrationContextBuiltContext buildContext, AIDataSourceRagMetadata ragMetadata, CancellationToken cancellationToken)
    {
        if (ragMetadata?.IsInScope == true)
        {
            // IsInScope ON: the model MUST call search tools and MUST NOT use general knowledge.
            var prompt = await _templateService.RenderAsync(AITemplateIds.RagToolSearchStrict, await CreateSearchToolArgumentsAsync(buildContext.OrchestrationContext.ServiceProvider, cancellationToken), cancellationToken);
            if (!string.IsNullOrEmpty(prompt))
            {
                buildContext.OrchestrationContext.SystemMessageBuilder.AppendLine();
                buildContext.OrchestrationContext.SystemMessageBuilder.AppendLine(prompt);
            }
        }
        else
        {
            // IsInScope OFF: the model MUST try search tools first, then may supplement with general knowledge.
            var prompt = await _templateService.RenderAsync(AITemplateIds.RagToolSearchRelaxed, await CreateSearchToolArgumentsAsync(buildContext.OrchestrationContext.ServiceProvider, cancellationToken), cancellationToken);
            if (!string.IsNullOrEmpty(prompt))
            {
                buildContext.OrchestrationContext.SystemMessageBuilder.AppendLine();
                buildContext.OrchestrationContext.SystemMessageBuilder.AppendLine(prompt);
            }
        }
    }

    private static async Task<Dictionary<string, object>> CreateSearchToolArgumentsAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        // Only the search tools offered to the caller are named.
        return new()
        {
            ["searchToolNames"] = await services.GetOfferedAIToolNamesAsync(
                [SystemToolNames.SearchDataSources, SystemToolNames.SearchDocuments],
                cancellationToken),
        };
    }
}
