using CrestApps.Core.AI.Chat.Models;
using CrestApps.Core.AI.Claude.Models;
using CrestApps.Core.AI.Copilot.Models;
using CrestApps.Core.AI.Documents.Models;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Security;
using CrestApps.Core.Blazor.Web.Models;
using CrestApps.Core.Security;

namespace CrestApps.Core.Blazor.Web.ViewModels;

public sealed class SettingsViewModel
{
    public bool EnablePreemptiveMemoryRetrieval { get; set; } = true;

    public int MaximumIterationsPerRequest { get; set; } = 30;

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

    public List<McpServerToolSelectionItem> McpServerAvailableTools { get; set; } = [];

    public List<McpServerToolInstanceSelectionItem> McpServerAvailableToolInstances { get; set; } = [];

    public bool McpServerExposeAllAgents { get; set; }

    public string[] McpServerSelectedAgentNames { get; set; } = [];

    public List<McpServerAgentSelectionItem> McpServerAvailableAgents { get; set; } = [];

    // WebMCP: the tools given to AI agents in the browser.
    public bool WebMcpExposeAllTools { get; set; }

    public string[] WebMcpSelectedToolNames { get; set; } = [];

    public List<McpServerToolSelectionItem> WebMcpAvailableTools { get; set; } = [];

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

    public int AdminWidgetInitialMessageCount { get; set; } = AIChatSessionMessagePage.DefaultMessageCount;

    public int AdminWidgetEarlierMessageCount { get; set; } = AIChatSessionMessagePage.DefaultEarlierMessageCount;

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

    // Dropdown items populated at load time.
    public List<KeyValuePair<string, string>> ChatDeployments { get; set; } = [];

    public List<KeyValuePair<string, string>> UtilityDeployments { get; set; } = [];

    public List<KeyValuePair<string, string>> EmbeddingDeployments { get; set; } = [];

    public List<KeyValuePair<string, string>> ImageDeployments { get; set; } = [];

    public List<KeyValuePair<string, string>> VisionDeployments { get; set; } = [];

    public List<KeyValuePair<string, string>> SpeechToTextDeployments { get; set; } = [];

    public List<KeyValuePair<string, string>> TextToSpeechDeployments { get; set; } = [];

    public List<KeyValuePair<string, string>> ChatInteractionModes { get; set; } = [];

    public List<KeyValuePair<string, string>> DocumentIndexProfiles { get; set; } = [];

    public List<KeyValuePair<string, string>> MemoryIndexProfiles { get; set; } = [];

    public List<KeyValuePair<string, string>> AdminWidgetProfiles { get; set; } = [];

    public List<KeyValuePair<string, string>> AnthropicAvailableModels { get; set; } = [];
}
