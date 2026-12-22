using CrestApps.Core.AI;
using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.Capabilities;
using CrestApps.Core.AI.Chat;
using CrestApps.Core.AI.Claude.Models;
using CrestApps.Core.AI.Claude.Services;
using CrestApps.Core.AI.Clients;
using CrestApps.Core.AI.Connections;
using CrestApps.Core.AI.Copilot.Models;
using CrestApps.Core.AI.Copilot.Services;
using CrestApps.Core.AI.DataSources;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Documents;
using CrestApps.Core.AI.Documents.Models;
using CrestApps.Core.AI.Documents.Services;
using CrestApps.Core.AI.Ingestion;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Infrastructure.Indexing;
using CrestApps.Core.Mvc.Web.Areas.A2A.ViewModels;
using CrestApps.Core.Mvc.Web.Areas.AI.ViewModels;
using CrestApps.Core.Mvc.Web.Areas.AIChat.Services;
using CrestApps.Core.Mvc.Web.Areas.ChatInteractions.Models;
using CrestApps.Core.Mvc.Web.Areas.ChatInteractions.ViewModels;
using CrestApps.Core.Mvc.Web.Areas.Mcp.ViewModels;
using CrestApps.Core.Mvc.Web.Areas.Tooling.ViewModels;
using CrestApps.Core.Mvc.Web.Services;
using CrestApps.Core.Services;
using CrestApps.Core.Startup.Shared.Services;
using CrestApps.Core.Templates.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.Mvc.Web.Areas.ChatInteractions.Controllers;

[Area("ChatInteractions")]
[Authorize(Policy = "Admin")]
public sealed class ChatInteractionController : Controller
{
    private readonly ICatalogManager<ChatInteraction> _interactionManager;
    private readonly IChatInteractionPromptStore _promptStore;
    private readonly IAIDeploymentStore _deploymentCatalog;
    private readonly ICatalog<A2AConnection> _a2aConnectionCatalog;
    private readonly ICatalog<McpConnection> _mcpConnectionCatalog;
    private readonly IAIDataSourceStore _dataSourceCatalog;
    private readonly IAIProfileManager _profileManager;
    private readonly IAIDocumentStore _documentStore;
    private readonly IAIDocumentChunkStore _chunkStore;
    private readonly IDocumentFileStore _fileStore;
    private readonly IAIDocumentProcessingService _documentProcessingService;
    private readonly IAIDeploymentManager _deploymentManager;
    private readonly IAIClientFactory _aiClientFactory;
    private readonly SiteSettingsStore _siteSettings;
    private readonly DefaultAIDocumentIndexingService _documentIndexingService;
    private readonly ISearchIndexProfileStore _indexProfileStore;
    private readonly ITemplateService _aiTemplateService;
    private readonly OrchestratorOptions _orchestratorOptions;

    private readonly IOptionsSnapshot<ClaudeOptions> _anthropicOptions;
    private readonly ClaudeClientService _anthropicClientService;
    private readonly IOptionsSnapshot<CopilotOptions> _copilotOptions;
    private readonly GitHubOAuthService _oauthService;
    private readonly AIToolDefinitionOptions _toolOptions;
    private readonly IAIToolAccessEvaluator _toolAccessEvaluator;
    private readonly ISourceCatalog<AIToolInstance> _toolInstanceCatalog;
    private readonly AIDeploymentParameterViewService _modelParameterViewService;
    private readonly IAIDeploymentCapabilityService _capabilityService;

    public ChatInteractionController(
        ICatalogManager<ChatInteraction> interactionManager,
        IChatInteractionPromptStore promptStore,
        IAIDeploymentStore deploymentCatalog,
        ICatalog<A2AConnection> a2aConnectionCatalog,
        ICatalog<McpConnection> mcpConnectionCatalog,
        IAIDataSourceStore dataSourceCatalog,
        IAIProfileManager profileManager,
        IAIDocumentStore documentStore,
        IAIDocumentChunkStore chunkStore,
        IDocumentFileStore fileStore,
        IAIDocumentProcessingService documentProcessingService,
        IAIDeploymentManager deploymentManager,
        IAIClientFactory aiClientFactory,
        SiteSettingsStore siteSettings,
        DefaultAIDocumentIndexingService documentIndexingService,
        ISearchIndexProfileStore indexProfileStore,
        ITemplateService aiTemplateService,
        IOptions<OrchestratorOptions> orchestratorOptions,
        IOptionsSnapshot<ClaudeOptions> anthropicOptions,
        ClaudeClientService anthropicClientService,
        IOptionsSnapshot<CopilotOptions> copilotOptions,
        GitHubOAuthService oauthService,
        IOptions<AIToolDefinitionOptions> toolOptions,
        IAIToolAccessEvaluator toolAccessEvaluator,
        ISourceCatalog<AIToolInstance> toolInstanceCatalog,
        AIDeploymentParameterViewService modelParameterViewService,
        IAIDeploymentCapabilityService capabilityService)
    {
        _interactionManager = interactionManager;
        _promptStore = promptStore;
        _deploymentCatalog = deploymentCatalog;
        _a2aConnectionCatalog = a2aConnectionCatalog;
        _mcpConnectionCatalog = mcpConnectionCatalog;
        _dataSourceCatalog = dataSourceCatalog;
        _profileManager = profileManager;
        _documentStore = documentStore;
        _chunkStore = chunkStore;
        _fileStore = fileStore;
        _documentProcessingService = documentProcessingService;
        _deploymentManager = deploymentManager;
        _aiClientFactory = aiClientFactory;
        _siteSettings = siteSettings;
        _documentIndexingService = documentIndexingService;
        _indexProfileStore = indexProfileStore;
        _aiTemplateService = aiTemplateService;
        _orchestratorOptions = orchestratorOptions.Value;
        _anthropicOptions = anthropicOptions;
        _anthropicClientService = anthropicClientService;
        _copilotOptions = copilotOptions;
        _oauthService = oauthService;
        _toolOptions = toolOptions.Value;
        _toolAccessEvaluator = toolAccessEvaluator;
        _toolInstanceCatalog = toolInstanceCatalog;
        _modelParameterViewService = modelParameterViewService;
        _capabilityService = capabilityService;
    }

    public async Task<IActionResult> Index()
    {
        var interactions = await _interactionManager.GetAllAsync();

        return View(interactions.OrderByDescending(i => i.CreatedUtc).ToList());
    }

    public async Task<IActionResult> Create()
    {
        var interaction = await _interactionManager.NewAsync();
        interaction.Title = "Untitled Chat";

        interaction.OwnerId = User.Identity?.Name ?? "anonymous";

        interaction.Author = User.Identity?.Name ?? "anonymous";
        interaction.CreatedUtc = DateTime.UtcNow;

        await _interactionManager.CreateAsync(interaction);

        return RedirectToAction(nameof(Chat), new { id = interaction.ItemId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(ChatInteractionViewModel model, List<IFormFile> Documents)
    {
        if (!ModelState.IsValid)
        {
            await PopulateDropdownsAsync(model);

            return View(model);
        }

        var interaction = await _interactionManager.NewAsync();

        interaction.Title = model.Title;
        interaction.OwnerId = User.Identity?.Name ?? "anonymous";
        interaction.Author = User.Identity?.Name ?? "anonymous";
        interaction.ChatDeploymentName = model.ChatDeploymentName;
        interaction.ConversationDeploymentName = model.ConversationDeploymentName;
        interaction.UtilityDeploymentName = model.UtilityDeploymentName;
        interaction.OrchestratorName = model.OrchestratorName;
        interaction.SystemMessage = model.SystemMessage;
        interaction.Temperature = model.Temperature;
        interaction.TopP = model.TopP;
        interaction.FrequencyPenalty = model.FrequencyPenalty;
        interaction.PresencePenalty = model.PresencePenalty;
        interaction.MaxTokens = model.MaxTokens;
        interaction.PastMessagesCount = model.PastMessagesCount;
        interaction.A2AConnectionIds = await GetValidA2AConnectionIdsAsync(model.SelectedA2AConnectionIds);
        interaction.McpConnectionIds = await GetValidMcpConnectionIdsAsync(model.SelectedMcpConnectionIds);
        interaction.ToolNames = await GetValidToolNamesAsync(model.SelectedToolNames);
        interaction.AgentNames = await GetValidAgentNamesAsync(model.SelectedAgentNames);
        interaction.CreatedUtc = DateTime.UtcNow;
        await ApplyMetadataAsync(interaction, model);

        await _interactionManager.CreateAsync(interaction);

        if (Documents != null && Documents.Count > 0)
        {
            await UploadDocumentsAsync(interaction, Documents);
        }

        return RedirectToAction(nameof(Chat), new { id = interaction.ItemId });
    }

    public async Task<IActionResult> Chat(string id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return RedirectToAction(nameof(Index));
        }

        var interaction = await _interactionManager.FindByIdAsync(id);

        if (interaction == null)
        {
            return NotFound();
        }

        var prompts = await _promptStore.GetPromptsAsync(id);
        var chatInteractionSettings = _siteSettings.Get<ChatInteractionSettings>();
        var deploymentDefaults = _siteSettings.Get<DefaultAIDeploymentSettings>();

        interaction.TryGet<DataSourceMetadata>(out var dataSourceMetadata);
        interaction.TryGet<AIDataSourceRagMetadata>(out var ragMetadata);
        interaction.TryGet<PromptTemplateMetadata>(out var promptMetadata);
        interaction.TryGet<ClaudeSessionMetadata>(out var anthropicMetadata);
        interaction.TryGet<DocumentsMetadata>(out var documentMetadata);
        interaction.TryGet<AIToolInstanceMetadata>(out var toolInstanceMetadata);

        var chatMode = chatInteractionSettings.ChatMode;
        var hasSpeechToText = !string.IsNullOrWhiteSpace(deploymentDefaults.DefaultSpeechToTextDeploymentName);
        var hasTextToSpeech = !string.IsNullOrWhiteSpace(deploymentDefaults.DefaultTextToSpeechDeploymentName);

        // Every deployment whose model declares the realtime (speech-to-speech) capability. The chat client uses
        // this to turn the voice toggle on and off as the conversation deployment changes in the settings panel.
        var realtimeDeployments = await _capabilityService.GetDeploymentsWithFeatureAsync(AIDeploymentFeatureNames.Realtime);
        var realtimeDeploymentNames = realtimeDeployments
            .Select(deployment => deployment.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToArray();

        // Conversation mode — a site setting for interactions — decides whether this is a voice conversation,
        // and the interaction's own conversation deployment names the model that carries it.
        var conversation = await _deploymentManager.ResolveConversationModeAsync(
            chatMode,
            interaction.ConversationDeploymentName,
            interaction.ChatDeploymentName,
            hasSpeechToText,
            hasTextToSpeech,
            chatModeIsSiteWide: true);

        var effectiveChatMode = conversation.ChatMode;

        var model = new ChatInteractionChatViewModel
        {
            ItemId = interaction.ItemId,
            Title = interaction.Title,
            ChatDeploymentName = conversation.FoldedFromChatDeployment ? null : interaction.ChatDeploymentName,
            ConversationDeploymentName = conversation.FoldedFromChatDeployment
                ? conversation.RequestedDeploymentName
                : interaction.ConversationDeploymentName,
            UtilityDeploymentName = interaction.UtilityDeploymentName,
            OrchestratorName = interaction.OrchestratorName,
            SystemMessage = interaction.SystemMessage,
            Temperature = interaction.Temperature,
            TopP = interaction.TopP,
            FrequencyPenalty = interaction.FrequencyPenalty,
            PresencePenalty = interaction.PresencePenalty,
            MaxTokens = interaction.MaxTokens,
            PastMessagesCount = interaction.PastMessagesCount,
            Documents = interaction.Documents ?? [],
            DataSourceId = dataSourceMetadata is not null && !string.IsNullOrWhiteSpace(dataSourceMetadata.DataSourceId) ? dataSourceMetadata.DataSourceId : null,
            DataSourceStrictness = ragMetadata?.Strictness,
            DataSourceTopNDocuments = ragMetadata?.TopNDocuments,
            DataSourceIsInScope = ragMetadata?.IsInScope ?? false,
            DataSourceFilter = ragMetadata?.Filter,
            DataSourceObjectTypes = ragMetadata?.ObjectTypes is { Length: > 0 } kinds ? string.Join(", ", kinds) : null,
            DocumentRetrievalMode = documentMetadata?.RetrievalMode,
            ClaudeModel = anthropicMetadata?.ClaudeModel,
            ClaudeEffortLevel = anthropicMetadata?.EffortLevel ?? ClaudeEffortLevel.None,
            SelectedA2AConnectionIds = interaction.A2AConnectionIds?.ToArray() ?? [],
            SelectedMcpConnectionIds = interaction.McpConnectionIds?.ToArray() ?? [],
            SelectedToolNames = interaction.ToolNames?.ToArray() ?? [],
            SelectedToolInstanceNames = toolInstanceMetadata?.ToolInstanceNames ?? [],
            SelectedAgentNames = interaction.AgentNames?.ToArray() ?? [],
            PromptTemplates = (promptMetadata?.Templates ?? [])
                .Where(template => !string.IsNullOrWhiteSpace(template.TemplateId))
                .Select(template => new PromptTemplateSelectionItem
                {
                    TemplateId = template.TemplateId,
                    PromptParameters = template.Parameters is { Count: > 0 }
                        ? System.Text.Json.JsonSerializer.Serialize(template.Parameters)
                        : null,
                })
                .ToList(),
            ExistingMessages = prompts
                .Where(p => p.Role.Value is "user" or "assistant")
                // The part of an answer before a message that joined it can have only called tools.
                .Where(p => p.Role.Value is "user" || p.IsStopped || !string.IsNullOrEmpty(p.Text))
                .Select(m => new { role = m.Role.Value, content = m.Text, id = m.ItemId, references = m.References, isStopped = m.IsStopped })
                .ToArray(),
            ChatMode = effectiveChatMode,
            // A realtime session captures the microphone itself, so the dictation button would be a second
            // microphone doing something different. Suppress it while realtime carries the conversation.
            SpeechToTextEnabled = !conversation.RealtimeEnabled && effectiveChatMode is ChatMode.AudioInput or ChatMode.Conversation,
            ConversationModeEnabled = effectiveChatMode == ChatMode.Conversation,
            RealtimeEnabled = conversation.RealtimeEnabled,
            RealtimeWebRtcEnabled = CrestApps.Core.AI.Chat.Realtime.RealtimeTransportSettings.IsWebRtcEnabled(HttpContext.RequestServices),
            TextToSpeechEnabled = chatInteractionSettings.EnableTextToSpeechPlayback && hasTextToSpeech,
            TextToSpeechVoiceName = deploymentDefaults.DefaultTextToSpeechVoiceId,
            RealtimeVoiceName = interaction.RealtimeVoiceName,
            RealtimeCapableDeploymentNames = realtimeDeploymentNames,
            DefaultRealtimeDeploymentName = deploymentDefaults.DefaultRealtimeDeploymentName,
        };

        await PopulateChatDropdownsAsync(model);

        // The interaction carries its own parameter values; the editor narrows them to what the selected
        // deployment actually declares, so a reasoning model exposes reasoning effort and others do not.
        interaction.TryGet<AIDeploymentParametersMetadata>(out var parameterMetadata);

        model.ModelParameterEditor = await _modelParameterViewService.BuildAsync(
            parameterMetadata?.Values,
            elementPrefix: "interactionModelParameters",
            title: "Model parameters");

        model.UtilityModelParameterEditor = await _modelParameterViewService.BuildAsync(
            parameterMetadata?.UtilityValues,
            elementPrefix: "interactionUtilityModelParameters",
            title: "Utility model parameters");

        return View(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]

    public async Task<IActionResult> Delete(string id)
    {
        var interaction = await _interactionManager.FindByIdAsync(id);

        if (interaction == null)
        {
            return NotFound();
        }

        await _promptStore.DeleteAllPromptsAsync(id);

        await _interactionManager.DeleteAsync(interaction);

        return RedirectToAction(nameof(Index));
    }

    private static string BuildDeploymentLabel(AIDeployment deployment)
    {
        return string.Equals(deployment.Name, deployment.ModelName, StringComparison.OrdinalIgnoreCase)
            ? deployment.Name
            : $"{deployment.Name} ({deployment.ModelName})";
    }

    private async Task PopulateDropdownsAsync(ChatInteractionViewModel model)
    {
        model.ModelParameterEditor = await _modelParameterViewService.BuildAsync(
            model.ModelParameters);
        model.UtilityModelParameterEditor = await _modelParameterViewService.BuildAsync(
            model.UtilityModelParameters,
            deploymentFieldName: nameof(ChatInteractionViewModel.UtilityDeploymentName),
            fieldPrefix: nameof(ChatInteractionViewModel.UtilityModelParameters),
            elementPrefix: "utilityModelParameters",
            title: "Utility model parameters");

        // The chat deployment is the text model the interaction talks to, so the picker offers the chat slot
        // only. A speech-to-speech model belongs in the conversation deployment picker.
        model.Deployments = (await _deploymentManager.GetAllBySlotAsync(AIDeploymentSlotNames.Chat))
            .Select(d => new SelectListItem(BuildDeploymentLabel(d), d.Name))
            .ToList();
        model.ConversationDeployments = (await _deploymentManager.GetAllBySlotAsync(AIDeploymentSlotNames.Realtime))
            .Select(d => new SelectListItem(BuildDeploymentLabel(d), d.Name))
            .ToList();
        model.UtilityDeployments = (await _deploymentManager.GetAllBySlotAsync(AIDeploymentSlotNames.Utility))
            .Select(d => new SelectListItem(BuildDeploymentLabel(d), d.Name))
            .ToList();
        var interactionDocSettings = _siteSettings.Get<InteractionDocumentSettings>();
        model.AllowImageUploads = interactionDocSettings.AllowImageUploads
            && (await _deploymentManager.ResolveSlotAsync(AIDeploymentSlotNames.Vision)) != null;
        model.AllowDocumentUploads = interactionDocSettings.AllowDocumentUploads;

        // Orchestrators
        var orchestrators = _orchestratorOptions.GetOrchestratorDescriptors();
        var hasAnthropicOptions = _anthropicOptions.TryGetValidValue(out ClaudeOptions anthropicOptions);
        model.Orchestrators = orchestrators.Select(o => new SelectListItem(o.Value.Title ?? o.Key, o.Key)).ToList();

        // Anthropic
        model.ClaudeIsConfigured = hasAnthropicOptions && anthropicOptions.IsConfigured();
        await PopulateClaudeModelsAsync(model, anthropicOptions);

        // Copilot

        var hasCopilotOptions = _copilotOptions.TryGetValidValue(out var copilotOptions);
        model.CopilotAuthenticationType = hasCopilotOptions ? (int)copilotOptions.AuthenticationType : 0;
        model.CopilotIsConfigured = hasCopilotOptions && copilotOptions.IsConfigured();
        await PopulateCopilotStatusAsync(model, copilotOptions);

        // A2A Connections
        // Only the connections, tool instances and agents the user may pick are listed, by the same rules the save applies.
        var connections = await PickableAIToolSources.GetConnectionsAsync(HttpContext.RequestServices, await _a2aConnectionCatalog.GetAllAsync(), AIConnectionSelectionTypes.A2A, HttpContext.RequestAborted);
        var selectedConnectionIds = new HashSet<string>(model.SelectedA2AConnectionIds ?? [], StringComparer.Ordinal);
        model.AvailableA2AConnections = connections
            .OrderBy(connection => connection.DisplayText, StringComparer.OrdinalIgnoreCase)
            .Select(connection => new A2AConnectionSelectionItem
            {
                ItemId = connection.ItemId,
                DisplayText = connection.DisplayText,
                Endpoint = connection.Endpoint,
                IsSelected = selectedConnectionIds.Contains(connection.ItemId),
            })
        .ToList();

        // MCP Connections
        var mcpConnections = await PickableAIToolSources.GetConnectionsAsync(HttpContext.RequestServices, await _mcpConnectionCatalog.GetAllAsync(), AIConnectionSelectionTypes.Mcp, HttpContext.RequestAborted);
        var selectedMcpIds = new HashSet<string>(model.SelectedMcpConnectionIds ?? [], StringComparer.Ordinal);
        model.AvailableMcpConnections = mcpConnections
            .OrderBy(c => c.DisplayText, StringComparer.OrdinalIgnoreCase)
            .Select(c => new McpConnectionSelectionItem
            {
                ItemId = c.ItemId,
                DisplayText = c.DisplayText,
                Source = c.Source,
                IsSelected = selectedMcpIds.Contains(c.ItemId),
            })
        .ToList();

        // AI Tools
        var selectedNames = new HashSet<string>(model.SelectedToolNames ?? [], StringComparer.OrdinalIgnoreCase);
        // Only list tools the current user may pick. The default IAIToolAccessEvaluator lets a user pick a tool
        // the access gate would offer them; replace it to add editor permissions on top.
        var authorizedTools = await SelectableToolAccessFilter.GetAuthorizedSelectableToolsAsync(_toolOptions, _toolAccessEvaluator, User);
        model.AvailableTools = authorizedTools
            .Select(kvp => new ToolSelectionItem
            {
                Name = kvp.Key,
                Title = kvp.Value.Title ?? kvp.Key,
                Description = kvp.Value.Description,
                Category = kvp.Value.Category ?? "Miscellaneous",
                IsSelected = selectedNames.Contains(kvp.Key) || kvp.Value.IsNamedIn(selectedNames),
            })

        .OrderBy(t => t.Category)
        .ThenBy(t => t.Title)
        .ToList();

        // AI Tool Instances
        var toolInstances = await PickableAIToolSources.GetToolInstancesAsync(HttpContext.RequestServices, await _toolInstanceCatalog.GetAllAsync(), HttpContext.RequestAborted);
        var selectedToolInstanceNames = new HashSet<string>(model.SelectedToolInstanceNames ?? [], StringComparer.OrdinalIgnoreCase);
        model.AvailableToolInstances = toolInstances
            .OrderBy(instance => instance.Name, StringComparer.OrdinalIgnoreCase)
            .Select(instance => new AIToolInstanceSelectionItem
            {
                ItemId = instance.ItemId,
                Name = instance.Name,
                Description = instance.Description,
                Source = instance.Source,
                IsSelected = selectedToolInstanceNames.Contains(instance.Name),
            })
            .ToList();

        // AI Agents
        var agentProfiles = await PickableAIToolSources.GetAgentsAsync(HttpContext.RequestServices, await _profileManager.GetAsync(AIProfileType.Agent), HttpContext.RequestAborted);
        var selectedAgentNames = new HashSet<string>(model.SelectedAgentNames ?? [], StringComparer.OrdinalIgnoreCase);
        model.AvailableAgents = agentProfiles
            .OrderBy(p => p.DisplayText ?? p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => new AgentSelectionItem
            {
                Name = p.Name,
                DisplayText = p.DisplayText ?? p.Name,
                IsSelected = selectedAgentNames.Contains(p.Name),
            })
        .ToList();

        // Prompt Templates
        var promptTemplates = await _aiTemplateService.GetByKindAsync(AITemplateSources.SystemPrompt);
        model.AvailablePromptTemplates = promptTemplates
            .Where(t => t.Metadata.IsListable)
            .OrderBy(t => t.Metadata.Category ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Metadata.Title ?? t.Id, StringComparer.OrdinalIgnoreCase)
            .Select(t => new PromptTemplateOptionItem
            {
                TemplateId = t.Id,
                Title = t.Metadata.Title ?? t.Id,
                Description = t.Metadata.Description,
                Category = t.Metadata.Category ?? "General",
                Parameters = (t.Metadata.Parameters ?? []).Select(p => new PromptTemplateParameterItem
                {
                    Name = p.Name,
                    Description = p.Description,
                }).ToList(),
            })
        .ToList();
        model.AvailableSystemPromptTemplates = (await _aiTemplateService.GetByKindAsync(AITemplateSources.SystemPrompt))
            .Where(template => template.Metadata.IsListable)
            .OrderBy(template => template.Metadata.Title ?? template.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Document settings
        var documentSettings = _siteSettings.Get<InteractionDocumentSettings>();
        model.DocumentIndexProfileName = documentSettings.IndexProfileName;

        if (!string.IsNullOrWhiteSpace(documentSettings.IndexProfileName))
        {
            var documentIndexProfile = await _indexProfileStore.FindByNameAsync(documentSettings.IndexProfileName);
            model.HasDocumentIndexConfiguration = documentIndexProfile != null;
        }
        else
        {
            model.HasDocumentIndexConfiguration = false;
        }

        // Data Sources
        var dataSources = await _dataSourceCatalog.GetAllAsync();
        model.DataSources = dataSources
            .OrderBy(ds => ds.DisplayText, StringComparer.OrdinalIgnoreCase)
            .Select(ds => new SelectListItem(ds.DisplayText, ds.ItemId, string.Equals(ds.ItemId, model.DataSourceId, StringComparison.Ordinal)))
            .ToList();
    }

    private async Task PopulateChatDropdownsAsync(ChatInteractionChatViewModel model)
    {
        // The chat deployment is the text model the interaction talks to, so the picker offers the chat slot
        // only. A speech-to-speech model belongs in the conversation deployment picker.
        model.Deployments = (await _deploymentManager.GetAllBySlotAsync(AIDeploymentSlotNames.Chat))
            .Select(d => new SelectListItem(BuildDeploymentLabel(d), d.Name))
            .ToList();
        model.ConversationDeployments = (await _deploymentManager.GetAllBySlotAsync(AIDeploymentSlotNames.Realtime))
            .Select(d => new SelectListItem(BuildDeploymentLabel(d), d.Name))
            .ToList();

        // Background work is text-only, so the utility slot never offers a realtime deployment.
        model.UtilityDeployments = (await _deploymentManager.GetAllBySlotAsync(AIDeploymentSlotNames.Utility))
            .Select(d => new SelectListItem(
                string.Equals(d.Name, d.ModelName, StringComparison.OrdinalIgnoreCase)
                    ? d.Name
                    : $"{d.Name} ({d.ModelName})",
                d.Name))
            .ToList();

        var interactionDocSettings = _siteSettings.Get<InteractionDocumentSettings>();
        model.AllowImageUploads = interactionDocSettings.AllowImageUploads
            && (await _deploymentManager.ResolveSlotAsync(AIDeploymentSlotNames.Vision)) != null;
        model.AllowDocumentUploads = interactionDocSettings.AllowDocumentUploads;

        // Orchestrators

        var orchestrators = _orchestratorOptions.GetOrchestratorDescriptors();
        model.Orchestrators = orchestrators
            .Select(o => new SelectListItem(o.Value.Title ?? o.Key, o.Key))
            .ToList();

        // Anthropic
        var hasAnthropicOptions = _anthropicOptions.TryGetValidValue(out ClaudeOptions anthropicOptions);
        model.ClaudeIsConfigured = hasAnthropicOptions && anthropicOptions.IsConfigured();
        await PopulateClaudeModelsAsync(model, anthropicOptions);

        // Copilot

        var hasCopilotOptions = _copilotOptions.TryGetValidValue(out var copilotOptions);
        model.CopilotAuthenticationType = hasCopilotOptions ? (int)copilotOptions.AuthenticationType : 0;
        model.CopilotIsConfigured = hasCopilotOptions && copilotOptions.IsConfigured();
        await PopulateCopilotChatStatusAsync(model, copilotOptions);

        // A2A Connections
        // Only the connections, tool instances and agents the user may pick are listed, by the same rules the save applies.
        var connections = await PickableAIToolSources.GetConnectionsAsync(HttpContext.RequestServices, await _a2aConnectionCatalog.GetAllAsync(), AIConnectionSelectionTypes.A2A, HttpContext.RequestAborted);
        var selectedConnectionIds = new HashSet<string>(model.SelectedA2AConnectionIds ?? [], StringComparer.Ordinal);
        model.AvailableA2AConnections = connections
            .OrderBy(connection => connection.DisplayText, StringComparer.OrdinalIgnoreCase)
            .Select(connection => new A2AConnectionSelectionItem
            {
                ItemId = connection.ItemId,
                DisplayText = connection.DisplayText,
                Endpoint = connection.Endpoint,
                IsSelected = selectedConnectionIds.Contains(connection.ItemId),
            })
        .ToList();

        // MCP Connections
        var mcpConnections = await PickableAIToolSources.GetConnectionsAsync(HttpContext.RequestServices, await _mcpConnectionCatalog.GetAllAsync(), AIConnectionSelectionTypes.Mcp, HttpContext.RequestAborted);
        var selectedMcpIds = new HashSet<string>(model.SelectedMcpConnectionIds ?? [], StringComparer.Ordinal);
        model.AvailableMcpConnections = mcpConnections
            .OrderBy(c => c.DisplayText, StringComparer.OrdinalIgnoreCase)
            .Select(c => new McpConnectionSelectionItem
            {
                ItemId = c.ItemId,
                DisplayText = c.DisplayText,
                Source = c.Source,
                IsSelected = selectedMcpIds.Contains(c.ItemId),
            })
        .ToList();

        // AI Tools
        var selectedNames = new HashSet<string>(model.SelectedToolNames ?? [], StringComparer.OrdinalIgnoreCase);
        // Only list tools the current user may pick. The default IAIToolAccessEvaluator lets a user pick a tool
        // the access gate would offer them; replace it to add editor permissions on top.
        var authorizedTools = await SelectableToolAccessFilter.GetAuthorizedSelectableToolsAsync(_toolOptions, _toolAccessEvaluator, User);
        model.AvailableTools = authorizedTools
            .Select(kvp => new ToolSelectionItem
            {
                Name = kvp.Key,
                Title = kvp.Value.Title ?? kvp.Key,
                Description = kvp.Value.Description,
                Category = kvp.Value.Category ?? "Miscellaneous",
                IsSelected = selectedNames.Contains(kvp.Key) || kvp.Value.IsNamedIn(selectedNames),
            })

        .OrderBy(t => t.Category)
        .ThenBy(t => t.Title)
        .ToList();

        // AI Tool Instances
        var toolInstances = await PickableAIToolSources.GetToolInstancesAsync(HttpContext.RequestServices, await _toolInstanceCatalog.GetAllAsync(), HttpContext.RequestAborted);
        var selectedToolInstanceNames = new HashSet<string>(model.SelectedToolInstanceNames ?? [], StringComparer.OrdinalIgnoreCase);
        model.AvailableToolInstances = toolInstances
            .OrderBy(instance => instance.Name, StringComparer.OrdinalIgnoreCase)
            .Select(instance => new AIToolInstanceSelectionItem
            {
                ItemId = instance.ItemId,
                Name = instance.Name,
                Description = instance.Description,
                Source = instance.Source,
                IsSelected = selectedToolInstanceNames.Contains(instance.Name),
            })
            .ToList();

        // AI Agents
        var agentProfiles = await PickableAIToolSources.GetAgentsAsync(HttpContext.RequestServices, await _profileManager.GetAsync(AIProfileType.Agent), HttpContext.RequestAborted);
        var selectedAgentNames = new HashSet<string>(model.SelectedAgentNames ?? [], StringComparer.OrdinalIgnoreCase);
        model.AvailableAgents = agentProfiles
            .OrderBy(p => p.DisplayText ?? p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => new AgentSelectionItem
            {
                Name = p.Name,
                DisplayText = p.DisplayText ?? p.Name,
                IsSelected = selectedAgentNames.Contains(p.Name),
            })
        .ToList();

        // Prompt Templates
        var promptTemplates = await _aiTemplateService.GetByKindAsync(AITemplateSources.SystemPrompt);
        model.AvailablePromptTemplates = promptTemplates
            .Where(t => t.Metadata.IsListable)
            .OrderBy(t => t.Metadata.Category ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Metadata.Title ?? t.Id, StringComparer.OrdinalIgnoreCase)
            .Select(t => new PromptTemplateOptionItem
            {
                TemplateId = t.Id,
                Title = t.Metadata.Title ?? t.Id,
                Description = t.Metadata.Description,
                Category = t.Metadata.Category ?? "General",
                Parameters = (t.Metadata.Parameters ?? []).Select(p => new PromptTemplateParameterItem
                {
                    Name = p.Name,
                    Description = p.Description,
                }).ToList(),
            })
        .ToList();
        model.AvailableSystemPromptTemplates = (await _aiTemplateService.GetByKindAsync(AITemplateSources.SystemPrompt))
            .Where(template => template.Metadata.IsListable)
            .OrderBy(template => template.Metadata.Title ?? template.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Document settings
        var documentSettings = _siteSettings.Get<InteractionDocumentSettings>();
        model.DocumentIndexProfileName = documentSettings.IndexProfileName;

        if (!string.IsNullOrWhiteSpace(documentSettings.IndexProfileName))
        {
            var documentIndexProfile = await _indexProfileStore.FindByNameAsync(documentSettings.IndexProfileName);
            model.HasDocumentIndexConfiguration = documentIndexProfile != null;
        }
        else
        {
            model.HasDocumentIndexConfiguration = false;
        }

        // Data Sources
        var dataSources = await _dataSourceCatalog.GetAllAsync();
        model.DataSources = dataSources
            .OrderBy(ds => ds.DisplayText, StringComparer.OrdinalIgnoreCase)
            .Select(ds => new SelectListItem(ds.DisplayText, ds.ItemId, string.Equals(ds.ItemId, model.DataSourceId, StringComparison.Ordinal)))
            .ToList();
    }

    private static Dictionary<string, string> SelectedModelParameters(Dictionary<string, string> values)
    {
        if (values is null)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        return new Dictionary<string, string>(
            values.Where(static entry => !string.IsNullOrWhiteSpace(entry.Key) && !string.IsNullOrWhiteSpace(entry.Value)),
            StringComparer.OrdinalIgnoreCase);
    }

    private async Task ApplyMetadataAsync(ChatInteraction interaction, ChatInteractionViewModel model)
    {
        var dataSourceId = await ResolveDataSourceIdAsync(model.DataSourceId);
        var toolInstanceNames = await GetValidToolInstanceNamesAsync(model.SelectedToolInstanceNames);

        interaction.Alter<DataSourceMetadata>(metadata =>
        {
            metadata.DataSourceId = dataSourceId;
        });

        interaction.Alter<AIDataSourceRagMetadata>(metadata =>
        {
            metadata.Strictness = model.DataSourceStrictness;
            metadata.TopNDocuments = model.DataSourceTopNDocuments;
            metadata.IsInScope = model.DataSourceIsInScope;
            metadata.Filter = string.IsNullOrWhiteSpace(model.DataSourceFilter) ? null : model.DataSourceFilter;
        });

        interaction.Alter<DocumentsMetadata>(metadata =>
        {
            metadata.RetrievalMode = model.DocumentRetrievalMode;
        });

        interaction.Alter<PromptTemplateMetadata>(metadata =>
        {
            metadata.SetSelections(BuildPromptTemplateSelections(model.PromptTemplates));
        });

        interaction.Alter<AIToolInstanceMetadata>(metadata =>
        {
            metadata.ToolInstanceNames = toolInstanceNames.ToArray();
        });

        interaction.Alter<AIDeploymentParametersMetadata>(metadata =>
        {
            metadata.Values = SelectedModelParameters(model.ModelParameters);
            metadata.UtilityValues = SelectedModelParameters(model.UtilityModelParameters);
        });

        if (string.Equals(model.OrchestratorName, ClaudeOrchestrator.OrchestratorName, StringComparison.OrdinalIgnoreCase))
        {
            interaction.Alter<ClaudeSessionMetadata>(metadata =>
            {
                metadata.ClaudeModel = model.ClaudeModel;
                metadata.EffortLevel = model.ClaudeEffortLevel;
            });
        }
        else
        {
            interaction.Remove<ClaudeSessionMetadata>();
        }

        if (string.Equals(model.OrchestratorName, CopilotOrchestrator.OrchestratorName, StringComparison.OrdinalIgnoreCase))
        {
            interaction.Alter<CopilotSessionMetadata>(metadata =>
            {
                metadata.CopilotModel = model.CopilotModel;
                metadata.ReasoningEffort = model.CopilotReasoningEffort;

                // Only an AI profile may approve every permission request of a Copilot session; an interaction never does.
                metadata.IsAllowAll = false;
            });
        }
        else
        {
            interaction.Remove<CopilotSessionMetadata>();
        }
    }

    private async Task<string> ResolveDataSourceIdAsync(string dataSourceId)
    {
        if (string.IsNullOrWhiteSpace(dataSourceId))
        {
            return null;
        }

        var dataSource = await _dataSourceCatalog.FindByIdAsync(dataSourceId);

        return dataSource?.ItemId;
    }

    private static List<PromptTemplateSelectionEntry> BuildPromptTemplateSelections(IEnumerable<PromptTemplateSelectionItem> promptTemplates)
    {
        return (promptTemplates ?? [])
            .Where(template => !string.IsNullOrWhiteSpace(template.TemplateId))
            .Select(template => new PromptTemplateSelectionEntry
            {
                TemplateId = template.TemplateId,
                Parameters = ParsePromptParameters(template.PromptParameters),
            })
            .ToList();
    }

    private static Dictionary<string, object> ParsePromptParameters(string promptParameters)
    {
        if (string.IsNullOrWhiteSpace(promptParameters))
        {
            return null;
        }

        using var document = System.Text.Json.JsonDocument.Parse(promptParameters);

        if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return null;
        }

        var parameters = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                parameters[property.Name] = property.Value.GetString();
            }
        }

        return parameters.Count > 0 ? parameters : null;
    }

    // A new interaction has nothing saved, so the shared picker rule (AIToolPickerSelection) keeps only what the user
    // may pick: a tampered form post cannot save a tool, agent or connection the user may not pick. The chat page saves
    // later changes through the hub, by the same rule.
    private async Task<List<string>> GetValidA2AConnectionIdsAsync(IEnumerable<string> selectedIds)
    {
        return [.. await AIToolPickerSelection.ApplyConnectionIdsAsync(
            HttpContext.RequestServices.GetServices<IAIConnectionSelectionFilter>(),
            AIConnectionSelectionTypes.A2A,
            savedConnectionIds: null,
            selectedIds,
            HttpContext.RequestAborted)];
    }

    private async Task<List<string>> GetValidMcpConnectionIdsAsync(IEnumerable<string> selectedIds)
    {
        return [.. await AIToolPickerSelection.ApplyConnectionIdsAsync(
            HttpContext.RequestServices.GetServices<IAIConnectionSelectionFilter>(),
            AIConnectionSelectionTypes.Mcp,
            savedConnectionIds: null,
            selectedIds,
            HttpContext.RequestAborted)];
    }

    private async Task<List<string>> GetValidToolNamesAsync(IEnumerable<string> selectedNames)
    {
        return [.. await AIToolPickerSelection.ApplyToolNamesAsync(
            _toolOptions,
            _toolAccessEvaluator,
            User,
            savedToolNames: null,
            selectedNames,
            HttpContext.RequestServices.GetService<ILogger<ChatInteractionController>>(),
            HttpContext.RequestAborted)];
    }

    private async Task<List<string>> GetValidToolInstanceNamesAsync(IEnumerable<string> selectedNames)
    {
        return [.. await AIToolPickerSelection.ApplyToolInstanceNamesAsync(
            HttpContext.RequestServices,
            await _toolInstanceCatalog.GetAllAsync(),
            savedNames: null,
            selectedNames,
            HttpContext.RequestAborted)];
    }

    private async Task<List<string>> GetValidAgentNamesAsync(IEnumerable<string> selectedNames)
    {
        var agentProfiles = await _profileManager.GetAsync(AIProfileType.Agent);

        return [.. await AIToolPickerSelection.ApplyAgentNamesAsync(
            HttpContext.RequestServices,
            agentProfiles,
            savedAgentNames: null,
            selectedNames,
            HttpContext.RequestAborted)];
    }

    private async Task UploadDocumentsAsync(ChatInteraction interaction, List<IFormFile> files)
    {
        var embeddingGenerator = await CreateEmbeddingGeneratorAsync();

        foreach (var file in files)
        {
            if (file.Length == 0)
            {
                continue;
            }

            var result = await _documentProcessingService.ProcessFileAsync(
                file,
                interaction.ItemId,
                AIReferenceTypes.Document.ChatInteraction,
                embeddingGenerator);

            if (!result.Success)
            {
                continue;
            }

            var storageLocation = DocumentFileStoragePath.Create(
                AIReferenceTypes.Document.ChatInteraction,
                interaction.ItemId,
                file.FileName);

            using (var stream = file.OpenReadStream())
            {
                await _fileStore.SaveFileAsync(storageLocation.StoragePath, stream);
            }

            result.Document.StoredFileName = storageLocation.StoredFileName;
            result.Document.StoredFilePath = storageLocation.StoragePath;

            await _documentStore.CreateAsync(result.Document);

            foreach (var chunk in result.Chunks)
            {
                await _chunkStore.CreateAsync(chunk);
            }

            await _documentIndexingService.IndexAsync(result.Document, result.Chunks);

            interaction.Documents ??= [];
            interaction.Documents.Add(result.DocumentInfo);
        }

        await _interactionManager.UpdateAsync(interaction);
    }

    private async Task PopulateCopilotStatusAsync(ChatInteractionViewModel model, CopilotOptions copilotOptions)
    {
        if (copilotOptions is not null && copilotOptions.AuthenticationType == CopilotAuthenticationType.GitHubOAuth)
        {
            var userId = User.Identity?.Name;

            if (!string.IsNullOrEmpty(userId))
            {
                var isAuth = await _oauthService.IsAuthenticatedAsync(userId);
                model.CopilotIsAuthenticated = isAuth;

                if (isAuth)
                {
                    var cred = await _oauthService.GetCredentialAsync(userId);
                    model.CopilotGitHubUsername = cred?.GitHubUsername;
                    var models = await _oauthService.ListModelsAsync(userId);
                    model.CopilotAvailableModels = models
                        .Select(m => new SelectListItem(FormatCopilotModelName(m), m.Id))
                        .ToList();
                }
            }
        }
    }

    private async Task PopulateClaudeModelsAsync(ChatInteractionViewModel model, ClaudeOptions anthropicOptions = null)
    {
        if (anthropicOptions is null || !anthropicOptions.IsConfigured())
        {
            model.AnthropicAvailableModels = ClaudeModelSelectListFactory.Build([], model.ClaudeModel, anthropicOptions?.DefaultModel);

            return;
        }

        var models = await _anthropicClientService.ListModelsAsync();
        model.AnthropicAvailableModels = ClaudeModelSelectListFactory.Build(models, model.ClaudeModel, anthropicOptions.DefaultModel);
    }

    private async Task<Microsoft.Extensions.AI.IEmbeddingGenerator<string, Microsoft.Extensions.AI.Embedding<float>>> CreateEmbeddingGeneratorAsync()
    {
        var deployment = await _deploymentManager.ResolveSlotAsync(AIDeploymentSlotNames.Embedding);

        return deployment == null
            ? null
            : await _aiClientFactory.CreateEmbeddingGeneratorAsync(deployment);
    }

    private async Task PopulateCopilotChatStatusAsync(ChatInteractionChatViewModel model, CopilotOptions copilotOptions)
    {
        if (copilotOptions is not null && copilotOptions.AuthenticationType == CopilotAuthenticationType.GitHubOAuth)
        {
            var userId = User.Identity?.Name;

            if (!string.IsNullOrEmpty(userId))
            {
                var isAuth = await _oauthService.IsAuthenticatedAsync(userId);
                model.CopilotIsAuthenticated = isAuth;

                if (isAuth)
                {
                    var cred = await _oauthService.GetCredentialAsync(userId);
                    model.CopilotGitHubUsername = cred?.GitHubUsername;
                    var models = await _oauthService.ListModelsAsync(userId);
                    model.CopilotAvailableModels = models
                        .Select(m => new SelectListItem(FormatCopilotModelName(m), m.Id))
                        .ToList();
                }
            }
        }

        // Load saved Copilot metadata from interaction
        var interaction = await _interactionManager.FindByIdAsync(model.ItemId);

        if (interaction != null && interaction.TryGet<CopilotSessionMetadata>(out var copilotMeta))
        {
            model.CopilotModel = copilotMeta.CopilotModel;
            model.CopilotReasoningEffort = copilotMeta.ReasoningEffort;
        }
    }

    private async Task PopulateClaudeModelsAsync(ChatInteractionChatViewModel model, ClaudeOptions anthropicOptions = null)
    {
        if (anthropicOptions is null || !anthropicOptions.IsConfigured())
        {
            model.AnthropicAvailableModels = ClaudeModelSelectListFactory.Build([], model.ClaudeModel, anthropicOptions?.DefaultModel);

            return;
        }

        var models = await _anthropicClientService.ListModelsAsync();
        model.AnthropicAvailableModels = ClaudeModelSelectListFactory.Build(models, model.ClaudeModel, anthropicOptions.DefaultModel);
    }

    private static string FormatCopilotModelName(CopilotModelInfo model)
    {
        var name = !string.IsNullOrWhiteSpace(model.Name) ? model.Name : model.Id;

        return model.CostMultiplier > 0
                    ? $"{name} (x{model.CostMultiplier.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)})"
                    : name;
    }
}
