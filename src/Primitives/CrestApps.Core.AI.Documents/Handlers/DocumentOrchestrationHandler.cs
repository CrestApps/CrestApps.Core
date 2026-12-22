using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Documents.Models;
using CrestApps.Core.AI.Documents.Services;
using CrestApps.Core.AI.Ingestion;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Templates.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Documents.Handlers;

/// <summary>
/// Orchestration context handler that populates document references
/// from a <see cref="ChatInteraction"/> or <see cref="AIProfile"/> resource
/// and enriches the system message with document metadata so the model knows
/// which documents are available and which tools to use to access them.
/// </summary>
/// <remarks>
/// Document processing tools are registered as system tools and are always included
/// by the orchestrator. This handler provides the model with document metadata
/// and tool descriptions. The resource ID is resolved server-side from
/// <see cref="AIToolExecutionContext.Resource"/> - it is never exposed to the model.
/// </remarks>
public sealed class DocumentOrchestrationHandler : IOrchestrationContextBuilderHandler
{
    private readonly AIToolDefinitionOptions _toolDefinitions;
    private readonly ChatDocumentsOptions _documentOptions;
    private readonly ITemplateService _templateService;
    private readonly ILogger<DocumentOrchestrationHandler> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="DocumentOrchestrationHandler"/> class.
    /// </summary>
    /// <param name="toolDefinitions">The tool definitions.</param>
    /// <param name="templateService">The template service.</param>
    /// <param name="logger">The logger.</param>
    public DocumentOrchestrationHandler(
        IOptions<AIToolDefinitionOptions> toolDefinitions,
        ITemplateService templateService,
        ILogger<DocumentOrchestrationHandler> logger)
        : this(toolDefinitions, Options.Create(new ChatDocumentsOptions()), templateService, logger)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DocumentOrchestrationHandler"/> class.
    /// </summary>
    /// <param name="toolDefinitions">The tool definitions.</param>
    /// <param name="documentOptions">The document options.</param>
    /// <param name="templateService">The template service.</param>
    /// <param name="logger">The logger.</param>
    public DocumentOrchestrationHandler(
        IOptions<AIToolDefinitionOptions> toolDefinitions,
        IOptions<ChatDocumentsOptions> documentOptions,
        ITemplateService templateService,
        ILogger<DocumentOrchestrationHandler> logger)
    {
        _toolDefinitions = toolDefinitions.Value;
        _documentOptions = documentOptions.Value;
        _templateService = templateService;
        _logger = logger;
    }

    /// <summary>
    /// Buildings the operation.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public Task BuildingAsync(OrchestrationContextBuildingContext context, CancellationToken cancellationToken = default)
    {
        if (context.Resource is ChatInteraction interaction &&
            interaction.Documents is { Count: > 0 })
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Populating {DocCount} document(s) from ChatInteraction '{ItemId}' into orchestration context.",
                interaction.Documents.Count, interaction.ItemId);
            }

            context.Context.Documents ??= [];
            context.Context.Documents.AddRange(interaction.Documents);
        }
        else if (context.Resource is AIProfile profile)
        {
            if (profile.TryGet<DocumentsMetadata>(out var documentsMetadata) && documentsMetadata.Documents is { Count: > 0 })
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("Populating {DocCount} document(s) from AIProfile '{ProfileId}' into orchestration context.",
                    documentsMetadata.Documents.Count, profile.ItemId);
                }

                context.Context.Documents ??= [];
                context.Context.Documents.AddRange(documentsMetadata.Documents);
            }
            else if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("AIProfile '{ProfileId}' has no documents attached.", profile.ItemId);
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Builts the operation.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task BuiltAsync(OrchestrationContextBuiltContext context, CancellationToken cancellationToken = default)
    {
        IEnumerable<ChatDocumentInfo> knowledgeBaseDocuments = null;
        IEnumerable<ChatDocumentInfo> userSuppliedDocuments = null;

        if (context.Resource is ChatInteraction interaction && interaction.Documents is { Count: > 0 })
        {
            userSuppliedDocuments = interaction.Documents;
        }
        else if (context.Resource is AIProfile profile)
        {
            knowledgeBaseDocuments = profile.TryGet<DocumentsMetadata>(out var documentsMetadata)
                ? documentsMetadata.Documents
                : null;

            if (context.OrchestrationContext.CompletionContext?.AdditionalProperties is not null &&
                context.OrchestrationContext.CompletionContext.AdditionalProperties.TryGetValue("Session", out var sessionObj) &&
                    sessionObj is AIChatSession session &&
                        session.Documents is { Count: > 0 })
            {
                userSuppliedDocuments = session.Documents;
            }
        }

        var ragMetadata = GetRagMetadata(context.Resource);

        var hasKnowledgeBaseDocuments = knowledgeBaseDocuments?.Any() == true;
        var hasUserSuppliedDocuments = userSuppliedDocuments?.Any() == true;

        if (!hasKnowledgeBaseDocuments && !hasUserSuppliedDocuments &&
            context.OrchestrationContext.Documents is { Count: > 0 } existingDocuments)
        {
            var clonedDocuments = existingDocuments.ToArray();

            if (context.Resource is AIProfile)
            {
                knowledgeBaseDocuments = clonedDocuments;
                hasKnowledgeBaseDocuments = true;
            }
            else
            {
                userSuppliedDocuments = clonedDocuments;
                hasUserSuppliedDocuments = true;
            }
        }

        if ((!hasKnowledgeBaseDocuments && !hasUserSuppliedDocuments) || context.OrchestrationContext.CompletionContext is null)
        {
            return;
        }

        // Separate vision images from regular documents so the template can
        // provide appropriate tool usage guidance for each category.
        var tabularUserSuppliedDocuments = userSuppliedDocuments?
            .Where(IsTabularDocument)
            .ToArray() ?? [];

        // Tabular files are handed to the tabular agent. When this request does not offer the agent to the caller, the
        // model is not told about it, and the files are listed with the other documents.
        if (tabularUserSuppliedDocuments.Length > 0 &&
            !await context.OrchestrationContext.OffersAgentToCallerAsync(TabularDataAgentProvider.AgentName, cancellationToken))
        {
            tabularUserSuppliedDocuments = [];
        }

        var searchableUserSuppliedDocuments = userSuppliedDocuments?
            .Where(document => !IsVisionDocument(document) && !tabularUserSuppliedDocuments.Contains(document))
            .ToArray();

        var visionUserSuppliedDocuments = userSuppliedDocuments?
            .Where(IsVisionDocument)
            .ToArray();

        context.OrchestrationContext.Documents ??= [];
        context.OrchestrationContext.Documents.Clear();

        if (hasKnowledgeBaseDocuments)
        {
            context.OrchestrationContext.Documents.AddRange(knowledgeBaseDocuments);
        }

        if (hasUserSuppliedDocuments)
        {
            context.OrchestrationContext.Documents.AddRange(userSuppliedDocuments);
        }

        // Signal document availability so system tools (e.g., search_documents)
        // are included in the tool registry for this completion context.
        context.OrchestrationContext.CompletionContext.AdditionalProperties[AICompletionContextKeys.HasDocuments] = true;

        // Discover document processing tools dynamically by purpose
        // to list their descriptions in the system message.
        // The system prompt names only the tools the caller may be offered.
        var docTools = await context.OrchestrationContext.ServiceProvider.GetOfferedAIToolsAsync(
            _toolDefinitions.Tools
                .Where(t => t.Value.HasPurpose(AIToolPurposes.DocumentProcessing))
                .Select(t => t.Value),
            cancellationToken);

        var arguments = new Dictionary<string, object>
        {
            ["tools"] = docTools,
            ["availableDocuments"] = context.OrchestrationContext.Documents,
            ["knowledgeBaseDocuments"] = hasKnowledgeBaseDocuments ? knowledgeBaseDocuments : [],
            ["userSuppliedDocuments"] = searchableUserSuppliedDocuments ?? [],
            ["tabularUserSuppliedDocuments"] = tabularUserSuppliedDocuments,
            ["visionUserSuppliedDocuments"] = visionUserSuppliedDocuments ?? [],
            ["tabularAgentName"] = TabularDataAgentProvider.AgentName,
            ["isInScope"] = ragMetadata?.IsInScope == true,
            ["isRealtime"] = context.OrchestrationContext.ExecutionMode == OrchestrationExecutionMode.Realtime,
        };

        var header = await _templateService.RenderAsync(AITemplateIds.DocumentAvailability, arguments, cancellationToken);

        if (!string.IsNullOrEmpty(header))
        {
            context.OrchestrationContext.SystemMessageBuilder.AppendLine();
            context.OrchestrationContext.SystemMessageBuilder.Append(header);
        }
    }

    private static AIDataSourceRagMetadata GetRagMetadata(object resource)
    {
        if (resource is AIProfile profile &&
            profile.TryGet<AIDataSourceRagMetadata>(out var profileMetadata))
        {
            return profileMetadata;
        }

        if (resource is ChatInteraction interaction &&
            interaction.TryGet<AIDataSourceRagMetadata>(out var interactionMetadata))
        {
            return interactionMetadata;
        }

        return null;
    }

    private static bool IsVisionDocument(ChatDocumentInfo document)
    {
        if (document == null)
        {
            return false;
        }

        if (MediaTypeHelper.IsVisionImageMediaType(document.ContentType))
        {
            return true;
        }

        return MediaTypeHelper.IsVisionImageExtension(Path.GetExtension(document.FileName));
    }

    private bool IsTabularDocument(ChatDocumentInfo document)
    {
        if (document == null)
        {
            return false;
        }

        return _documentOptions.IsTabularFileExtension(document.FileName);
    }
}
