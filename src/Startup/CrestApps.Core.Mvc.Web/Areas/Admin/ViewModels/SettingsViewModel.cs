using CrestApps.Core.AI.Chat.Models;
using CrestApps.Core.AI.Claude.Models;
using CrestApps.Core.AI.Copilot.Models;
using CrestApps.Core.AI.Documents.Models;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Security;
using CrestApps.Core.Mvc.Web.Areas.AIChat.Models;
using CrestApps.Core.Security;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Rendering;

namespace CrestApps.Core.Mvc.Web.Areas.Admin.ViewModels;

public sealed class SettingsViewModel
{
    public bool EnablePreemptiveMemoryRetrieval { get; set; } = true;

    public int MaximumIterationsPerRequest { get; set; } = 30;

    public int MaxPostCloseAttempts { get; set; } = AIChatSessionProcessingOptions.DefaultMaxPostCloseAttempts;

    public bool EnableDistributedCaching { get; set; } = true;

    public bool EnableOpenTelemetry { get; set; }

    public bool EnableSensitiveData { get; set; }

    public bool DefaultOrchestratorEnablePreemptiveRag { get; set; } = true;

    public ChatMode ChatInteractionChatMode { get; set; }

    public bool ChatInteractionEnableTextToSpeechPlayback { get; set; }

    public string MemoryIndexProfileName { get; set; }

    public int MemoryTopN { get; set; } = 5;

    public bool EnableUserMemoryByDefault { get; set; } = true;

    public bool EnableSessionMemoryByDefault { get; set; } = true;

    public string DocumentIndexProfileName { get; set; }

    public int DocumentTopN { get; set; } = 3;

    /// <summary>
    /// Gets or sets how much extracted text an uploaded document may hold and still be indexed.
    /// </summary>
    public int MaxIndexableCharacters { get; set; } = 50000;

    /// <summary>
    /// Gets or sets whether figures inside an uploaded document are described by a vision model.
    /// </summary>
    public bool DescribeFiguresInUploads { get; set; } = true;

    public DocumentRetrievalMode DocumentRetrievalMode { get; set; } = DocumentRetrievalMode.Chunk;

    public bool AllowInteractionImageUploads { get; set; }

    public bool AllowInteractionDocumentUploads { get; set; } = true;

    public int DataSourceDefaultStrictness { get; set; } = AIDataSourceSettings.MinStrictness;

    public int DataSourceDefaultTopNDocuments { get; set; } = AIDataSourceSettings.MinTopNDocuments;

    public McpServerAuthenticationType McpServerAuthenticationType { get; set; } = McpServerAuthenticationType.OpenId;

    public string McpServerApiKey { get; set; }

    public bool McpServerRequireAccessPermission { get; set; } = true;

    public bool McpServerExposeAllTools { get; set; }

    public string[] McpServerSelectedToolNames { get; set; } = [];

    [BindNever]
    public List<McpServerToolSelectionItem> McpServerAvailableTools { get; set; } = [];

    [BindNever]
    public List<McpServerToolInstanceSelectionItem> McpServerAvailableToolInstances { get; set; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether every agent is exposed to MCP clients.
    /// </summary>
    public bool McpServerExposeAllAgents { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether every prompt is exposed to the MCP clients its access rule lets in.
    /// </summary>
    public bool McpServerExposeAllPrompts { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether every resource is exposed to the MCP clients its access rule lets in.
    /// </summary>
    public bool McpServerExposeAllResources { get; set; }

    /// <summary>
    /// Gets or sets the names of the agents exposed to MCP clients.
    /// </summary>
    public string[] McpServerSelectedAgentNames { get; set; } = [];

    /// <summary>
    /// Gets or sets the agents available to expose to MCP clients.
    /// </summary>
    public List<McpServerAgentSelectionItem> McpServerAvailableAgents { get; set; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether every selectable tool and tool instance is given to AI agents in the browser.
    /// </summary>
    public bool WebMcpExposeAllTools { get; set; }

    /// <summary>
    /// Gets or sets the names of the tools and tool instances given to AI agents in the browser.
    /// </summary>
    public string[] WebMcpSelectedToolNames { get; set; } = [];

    /// <summary>
    /// Gets or sets the tools available to give to AI agents in the browser.
    /// </summary>
    public List<McpServerToolSelectionItem> WebMcpAvailableTools { get; set; } = [];

    /// <summary>
    /// Gets or sets the tool instances available to give to AI agents in the browser.
    /// </summary>
    public List<McpServerToolInstanceSelectionItem> WebMcpAvailableToolInstances { get; set; } = [];

    // Default deployment settings.
    public string DefaultChatDeploymentName { get; set; }

    public string DefaultUtilityDeploymentName { get; set; }

    public string DefaultEmbeddingDeploymentName { get; set; }

    public string DefaultImageDeploymentName { get; set; }

    public string DefaultVisionDeploymentName { get; set; }

    public string DefaultSpeechToTextDeploymentName { get; set; }

    public string DefaultTextToSpeechDeploymentName { get; set; }

    public string DefaultTextToSpeechVoiceId { get; set; }

    public string DefaultRealtimeDeploymentName { get; set; }

    public string DefaultRealtimeVoiceId { get; set; }

    // Copilot settings.
    public CopilotAuthenticationType CopilotAuthenticationType { get; set; }

    public string CopilotClientId { get; set; }

    public string CopilotClientSecret { get; set; }

    public bool CopilotHasSecret { get; set; }

    public string CopilotProviderType { get; set; }

    public string CopilotBaseUrl { get; set; }

    public string CopilotApiKey { get; set; }

    public bool CopilotHasApiKey { get; set; }

    public string CopilotWireApi { get; set; } = "completions";

    public string CopilotDefaultModel { get; set; }

    public string CopilotAzureApiVersion { get; set; }

    // Claude settings.
    public ClaudeAuthenticationType AnthropicAuthenticationType { get; set; }

    public string AnthropicBaseUrl { get; set; } = "https://api.anthropic.com";

    public string AnthropicApiKey { get; set; }

    public bool AnthropicHasApiKey { get; set; }

    public string AnthropicDefaultModel { get; set; }

    // Pagination settings.
    public int AdminPageSize { get; set; } = 25;

    public string AdminWidgetProfileId { get; set; }

    public string AdminWidgetPrimaryColor { get; set; }

    public AIChatAdminWidgetDisplayMode AdminWidgetDisplayMode { get; set; } = AIChatAdminWidgetDisplayMode.Floating;

    public int AdminWidgetMessageCount { get; set; } = AIChatSessionMessagePage.DefaultMessageCount;

    // Prompt security settings.
    public bool SecurityEnabled { get; set; } = true;

    public bool SecurityEnableInjectionDetection { get; set; } = true;

    public bool SecurityEnableOutputFiltering { get; set; } = true;

    public bool SecurityEnableSecurityPreamble { get; set; } = true;

    public bool SecurityEnableInputDelimiters { get; set; } = true;

    public bool SecurityEnableAuditLogging { get; set; } = true;

    public int SecurityMaxPromptLength { get; set; } = 8000;

    public PromptRiskLevel SecurityBlockingThreshold { get; set; } = PromptRiskLevel.High;

    public int SecurityMaxMessagesPerWindow { get; set; } = 20;

    public int SecurityRateLimitWindowSeconds { get; set; } = 60;

    public string SecurityAnonymousMessageRateLimitTiers { get; set; }

    public int SecurityMaxAnonymousSessionsPerWindow { get; set; } = 20;

    public int SecurityAnonymousSessionRateLimitWindowSeconds { get; set; } = 600;

    public string SecurityAnonymousSessionStartRateLimitTiers { get; set; }

    public RemoteAddressStorageMode SecurityRemoteAddressMode { get; set; } = RemoteAddressStorageMode.Hashed;

    [BindNever]
    public string CopilotCallbackUrl { get; set; }

    // Dropdown items - never bound from form data.
    [BindNever]
    public IEnumerable<SelectListItem> ChatDeployments { get; set; } = [];

    [BindNever]
    public IEnumerable<SelectListItem> UtilityDeployments { get; set; } = [];

    [BindNever]
    public IEnumerable<SelectListItem> EmbeddingDeployments { get; set; } = [];

    [BindNever]
    public IEnumerable<SelectListItem> ImageDeployments { get; set; } = [];

    [BindNever]
    public IEnumerable<SelectListItem> VisionDeployments { get; set; } = [];

    [BindNever]
    public IEnumerable<SelectListItem> SpeechToTextDeployments { get; set; } = [];

    [BindNever]
    public IEnumerable<SelectListItem> TextToSpeechDeployments { get; set; } = [];

    [BindNever]
    public IEnumerable<SelectListItem> RealtimeDeployments { get; set; } = [];

    [BindNever]
    public IEnumerable<SelectListItem> ChatInteractionModes { get; set; } = [];

    [BindNever]
    public IEnumerable<SelectListItem> DocumentIndexProfiles { get; set; } = [];

    [BindNever]
    public IEnumerable<SelectListItem> MemoryIndexProfiles { get; set; } = [];

    [BindNever]
    public IEnumerable<SelectListItem> AdminWidgetProfiles { get; set; } = [];

    [BindNever]
    public IEnumerable<SelectListItem> AnthropicAvailableModels { get; set; } = [];

    [BindNever]
    public IEnumerable<SelectListItem> BlockingThresholds { get; set; } = [];
}
