using System.Globalization;
using System.Text.RegularExpressions;
using CrestApps.Core.AI.Capabilities;
using CrestApps.Core.AI.Chat.Models;
using CrestApps.Core.AI.Claude.Models;
using CrestApps.Core.AI.Claude.Services;
using CrestApps.Core.AI.Copilot.Models;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Documents.Models;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Memory;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Security;
using CrestApps.Core.AI.Speech;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.AI.WebMcp.Models;
using CrestApps.Core.Infrastructure.Indexing;
using CrestApps.Core.Mvc.Web.Areas.Admin.ViewModels;
using CrestApps.Core.Mvc.Web.Areas.AIChat.Models;
using CrestApps.Core.Mvc.Web.Areas.AIChat.Services;
using CrestApps.Core.Mvc.Web.Areas.ChatInteractions.Models;
using CrestApps.Core.Mvc.Web.Models;
using CrestApps.Core.Services;
using CrestApps.Core.Startup.Shared.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.Mvc.Web.Areas.Admin.Controllers;

[Area("Admin")]
[Authorize(Policy = "Admin")]
public sealed class SettingsController : Controller
{
    private const string CopilotProtectorPurpose = "CrestApps.Core.Mvc.Web.CopilotSettings";
    private const string AnthropicProtectorPurpose = "CrestApps.Core.Mvc.Web.ClaudeSettings";
    private const string MemoryIndexProfileType = "AIMemory";

    private readonly SiteSettingsStore _siteSettings;
    private readonly IAIDeploymentManager _deploymentManager;
    private readonly IAIProfileManager _profileManager;
    private readonly ISearchIndexProfileStore _indexProfileStore;
    private readonly IDataProtectionProvider _dataProtectionProvider;
    private readonly ISpeechVoiceResolver _speechVoiceResolver;
    private readonly IRealtimeVoiceResolver _realtimeVoiceResolver;
    private readonly ClaudeClientService _anthropicClientService;
    private readonly AIToolDefinitionOptions _toolOptions;
    private readonly ISourceCatalog<AIToolInstance> _toolInstanceCatalog;
    private readonly IAIDeploymentCapabilityService _capabilityService;

    public SettingsController(
        SiteSettingsStore siteSettings,
        IAIDeploymentManager deploymentManager,
        IAIProfileManager profileManager,
        ISearchIndexProfileStore indexProfileStore,
        IDataProtectionProvider dataProtectionProvider,
        ISpeechVoiceResolver speechVoiceResolver,
        IRealtimeVoiceResolver realtimeVoiceResolver,
        ClaudeClientService anthropicClientService,
        IOptions<AIToolDefinitionOptions> toolOptions,
        ISourceCatalog<AIToolInstance> toolInstanceCatalog,
        IAIDeploymentCapabilityService capabilityService)
    {
        _siteSettings = siteSettings;
        _deploymentManager = deploymentManager;
        _profileManager = profileManager;
        _indexProfileStore = indexProfileStore;
        _dataProtectionProvider = dataProtectionProvider;
        _speechVoiceResolver = speechVoiceResolver;
        _realtimeVoiceResolver = realtimeVoiceResolver;
        _anthropicClientService = anthropicClientService;
        _toolOptions = toolOptions.Value;
        _toolInstanceCatalog = toolInstanceCatalog;
        _capabilityService = capabilityService;
    }

    public async Task<IActionResult> Index()
    {
        var settings = _siteSettings.Get<GeneralAISettings>();
        var chatInteractionSettings = _siteSettings.Get<ChatInteractionSettings>();
        var defaultOrchestratorSettings = _siteSettings.Get<DefaultOrchestratorSettings>();
        var deploymentDefaults = _siteSettings.Get<DefaultAIDeploymentSettings>();
        var memorySettings = _siteSettings.Get<AIMemoryOptions>();
        var documentSettings = _siteSettings.Get<InteractionDocumentSettings>();
        var dataSourceSettings = _siteSettings.Get<AIDataSourceSettings>();
        var mcpServerSettings = _siteSettings.Get<McpServerOptions>();
        var webMcpSettings = _siteSettings.Get<WebMcpOptions>();
        var chatInteractionMemorySettings = _siteSettings.Get<MemoryMetadata>();
        var copilotSettings = _siteSettings.Get<CopilotSettings>();
        var anthropicSettings = _siteSettings.Get<ClaudeSettings>();
        var paginationSettings = _siteSettings.Get<PaginationSettings>();
        var adminWidgetSettings = _siteSettings.Get<AIChatAdminWidgetSettings>();
        var chatSessionProcessingSettings = _siteSettings.Get<AIChatSessionProcessingOptions>();
        var promptSecuritySettings = _siteSettings.Get<PromptSecurityOptions>();
        var visitorIdentitySettings = _siteSettings.Get<AIVisitorIdentityOptions>();

        var model = new SettingsViewModel
        {
            EnablePreemptiveMemoryRetrieval = settings.EnablePreemptiveMemoryRetrieval,
            MaximumIterationsPerRequest = settings.MaximumIterationsPerRequest,
            MaxPostCloseAttempts = chatSessionProcessingSettings.MaxPostCloseAttempts,
            EnableDistributedCaching = settings.EnableDistributedCaching,
            EnableOpenTelemetry = settings.EnableOpenTelemetry,
            EnableSensitiveData = settings.EnableSensitiveData,
            ChatInteractionChatMode = chatInteractionSettings.ChatMode,
            ChatInteractionEnableTextToSpeechPlayback = chatInteractionSettings.EnableTextToSpeechPlayback,
            DefaultOrchestratorEnablePreemptiveRag = defaultOrchestratorSettings.EnablePreemptiveRag,
            MemoryIndexProfileName = memorySettings.IndexProfileName,
            MemoryTopN = memorySettings.TopN,
            EnableUserMemoryByDefault = chatInteractionMemorySettings.EnableUserMemory ?? true,
            EnableSessionMemoryByDefault = chatInteractionMemorySettings.EnableSessionMemory ?? true,
            DefaultChatDeploymentName = deploymentDefaults.DefaultChatDeploymentName,
            DefaultUtilityDeploymentName = deploymentDefaults.DefaultUtilityDeploymentName,
            DefaultEmbeddingDeploymentName = deploymentDefaults.DefaultEmbeddingDeploymentName,
            DefaultImageDeploymentName = deploymentDefaults.DefaultImageDeploymentName,
            DefaultVisionDeploymentName = deploymentDefaults.DefaultVisionDeploymentName,
            DefaultSpeechToTextDeploymentName = deploymentDefaults.DefaultSpeechToTextDeploymentName,
            DefaultTextToSpeechDeploymentName = deploymentDefaults.DefaultTextToSpeechDeploymentName,
            DefaultTextToSpeechVoiceId = deploymentDefaults.DefaultTextToSpeechVoiceId,
            DefaultRealtimeDeploymentName = deploymentDefaults.DefaultRealtimeDeploymentName,
            DefaultRealtimeVoiceId = deploymentDefaults.DefaultRealtimeVoiceId,
            DocumentIndexProfileName = documentSettings.IndexProfileName,
            DocumentTopN = documentSettings.TopN,
            MaxIndexableCharacters = documentSettings.MaxIndexableCharacters,
            DescribeFiguresInUploads = documentSettings.DescribeFiguresInUploads,
            DocumentRetrievalMode = documentSettings.RetrievalMode,
            AllowInteractionImageUploads = documentSettings.AllowImageUploads,
            AllowInteractionDocumentUploads = documentSettings.AllowDocumentUploads,
            DataSourceDefaultStrictness = dataSourceSettings.DefaultStrictness,
            DataSourceDefaultTopNDocuments = dataSourceSettings.DefaultTopNDocuments,
            McpServerAuthenticationType = mcpServerSettings.AuthenticationType,
            McpServerApiKey = mcpServerSettings.ApiKey,
            McpServerRequireAccessPermission = mcpServerSettings.RequireAccessPermission,
            McpServerExposeAllTools = mcpServerSettings.ExposeAllTools,
            McpServerSelectedToolNames = mcpServerSettings.Tools?.ToArray() ?? [],
            McpServerExposeAllAgents = mcpServerSettings.ExposeAllAgents,
            McpServerSelectedAgentNames = mcpServerSettings.Agents?.ToArray() ?? [],
            WebMcpExposeAllTools = webMcpSettings.ExposeAllTools,
            WebMcpSelectedToolNames = webMcpSettings.Tools?.ToArray() ?? [],
            CopilotAuthenticationType = copilotSettings.AuthenticationType,
            CopilotClientId = copilotSettings.ClientId,
            CopilotHasSecret = !string.IsNullOrWhiteSpace(copilotSettings.ProtectedClientSecret),
            CopilotProviderType = copilotSettings.ProviderType,
            CopilotBaseUrl = copilotSettings.BaseUrl,
            CopilotHasApiKey = !string.IsNullOrWhiteSpace(copilotSettings.ProtectedApiKey),
            CopilotWireApi = copilotSettings.WireApi ?? "completions",
            CopilotDefaultModel = copilotSettings.DefaultModel,
            CopilotAzureApiVersion = copilotSettings.AzureApiVersion,
            CopilotCallbackUrl = Url.Action("OAuthCallback", "CopilotAuth", new { area = "AIChat" }, Request.Scheme),
            AnthropicAuthenticationType = anthropicSettings.AuthenticationType,
            AnthropicBaseUrl = anthropicSettings.BaseUrl,
            AnthropicHasApiKey = !string.IsNullOrWhiteSpace(anthropicSettings.ProtectedApiKey),
            AnthropicDefaultModel = anthropicSettings.DefaultModel,
            AdminPageSize = paginationSettings.AdminPageSize,
            AdminWidgetProfileId = adminWidgetSettings.ProfileId,
            AdminWidgetPrimaryColor = string.IsNullOrWhiteSpace(adminWidgetSettings.PrimaryColor)
                ? AIChatAdminWidgetSettings.DefaultSecondaryColor
                : adminWidgetSettings.PrimaryColor,
            AdminWidgetDisplayMode = adminWidgetSettings.DisplayMode,
            AdminWidgetInitialMessageCount = adminWidgetSettings.GetInitialMessageCountAttributeValue(),
            AdminWidgetEarlierMessageCount = adminWidgetSettings.GetEarlierMessageCountAttributeValue(),
            SecurityEnabled = promptSecuritySettings.EnableInjectionDetection || promptSecuritySettings.EnableOutputFiltering || promptSecuritySettings.EnableSecurityPreamble || promptSecuritySettings.EnableInputDelimiters,
            SecurityEnableInjectionDetection = promptSecuritySettings.EnableInjectionDetection,
            SecurityEnableOutputFiltering = promptSecuritySettings.EnableOutputFiltering,
            SecurityEnableSecurityPreamble = promptSecuritySettings.EnableSecurityPreamble,
            SecurityEnableInputDelimiters = promptSecuritySettings.EnableInputDelimiters,
            SecurityEnableAuditLogging = promptSecuritySettings.EnableAuditLogging,
            SecurityMaxPromptLength = promptSecuritySettings.MaxPromptLength,
            SecurityBlockingThreshold = promptSecuritySettings.BlockingThreshold,
            SecurityMaxMessagesPerWindow = promptSecuritySettings.MaxMessagesPerWindow,
            SecurityRateLimitWindowSeconds = (int)Math.Round(promptSecuritySettings.RateLimitWindow.TotalSeconds),
            SecurityAnonymousMessageRateLimitTiers = ChatRateLimitTierTextFormatter.Format(promptSecuritySettings.AnonymousMessageRateLimitTiers),
            SecurityMaxAnonymousSessionsPerWindow = promptSecuritySettings.MaxAnonymousSessionsPerWindow,
            SecurityAnonymousSessionRateLimitWindowSeconds = (int)Math.Round(promptSecuritySettings.AnonymousSessionRateLimitWindow.TotalSeconds),
            SecurityAnonymousSessionStartRateLimitTiers = ChatRateLimitTierTextFormatter.Format(promptSecuritySettings.AnonymousSessionStartRateLimitTiers),
            SecurityRemoteAddressMode = visitorIdentitySettings.RemoteAddressMode,
        };

        await NormalizeDeploymentSelectorsAsync(model);
        await PopulateDeploymentDropdownsAsync(model);
        await PopulateAdminWidgetProfilesAsync(model);
        await PopulateMcpServerToolsAsync(model);
        await PopulateWebMcpToolsAsync(model);
        await PopulateClaudeModelsAsync(model);
        PopulateBlockingThresholds(model);

        return View(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Save(SettingsViewModel model)
    {
        if (model.MaximumIterationsPerRequest < 1)
        {
            ModelState.AddModelError(nameof(model.MaximumIterationsPerRequest), "Must be at least 1.");
        }

        if (model.MaxPostCloseAttempts < 1)
        {
            ModelState.AddModelError(nameof(model.MaxPostCloseAttempts), "Must be at least 1.");
        }

        if (model.MaxIndexableCharacters < 0)
        {
            ModelState.AddModelError(nameof(model.MaxIndexableCharacters), "Must be zero or more; zero means no limit.");
        }

        if (model.DocumentTopN < 1)
        {
            ModelState.AddModelError(nameof(model.DocumentTopN), "Must be at least 1.");
        }

        if (model.MemoryTopN < 1 || model.MemoryTopN > 20)
        {
            ModelState.AddModelError(nameof(model.MemoryTopN), "Must be between 1 and 20.");
        }

        if (model.DataSourceDefaultStrictness < AIDataSourceSettings.MinStrictness || model.DataSourceDefaultStrictness > AIDataSourceSettings.MaxStrictness)
        {
            ModelState.AddModelError(nameof(model.DataSourceDefaultStrictness), $"Must be between {AIDataSourceSettings.MinStrictness} and {AIDataSourceSettings.MaxStrictness}.");
        }

        if (model.DataSourceDefaultTopNDocuments < AIDataSourceSettings.MinTopNDocuments || model.DataSourceDefaultTopNDocuments > AIDataSourceSettings.MaxTopNDocuments)
        {
            ModelState.AddModelError(nameof(model.DataSourceDefaultTopNDocuments), $"Must be between {AIDataSourceSettings.MinTopNDocuments} and {AIDataSourceSettings.MaxTopNDocuments}.");
        }

        if (model.McpServerAuthenticationType == McpServerAuthenticationType.ApiKey &&
            string.IsNullOrWhiteSpace(model.McpServerApiKey))
        {
            ModelState.AddModelError(nameof(model.McpServerApiKey), "API key is required when the MCP server uses API key authentication.");
        }

        var existingAnthropic = _siteSettings.Get<ClaudeSettings>();
        if (model.AnthropicAuthenticationType == ClaudeAuthenticationType.ApiKey &&
            string.IsNullOrWhiteSpace(model.AnthropicApiKey) &&
            string.IsNullOrWhiteSpace(existingAnthropic.ProtectedApiKey))
        {
            ModelState.AddModelError(nameof(model.AnthropicApiKey), "API key is required when Claude uses API key authentication.");
        }

        if (model.AdminPageSize < 1 || model.AdminPageSize > 200)
        {
            ModelState.AddModelError(nameof(model.AdminPageSize), "Page size must be between 1 and 200.");
        }

        if (model.SecurityMaxPromptLength < 100 || model.SecurityMaxPromptLength > 100000)
        {
            ModelState.AddModelError(nameof(model.SecurityMaxPromptLength), "Must be between 100 and 100,000.");
        }

        if (model.SecurityMaxMessagesPerWindow < 0 || model.SecurityMaxMessagesPerWindow > 1000)
        {
            ModelState.AddModelError(nameof(model.SecurityMaxMessagesPerWindow), "Must be between 0 and 1,000.");
        }

        if (model.SecurityRateLimitWindowSeconds < 1 || model.SecurityRateLimitWindowSeconds > 86400)
        {
            ModelState.AddModelError(nameof(model.SecurityRateLimitWindowSeconds), "Must be between 1 and 86,400 seconds.");
        }

        if (model.SecurityMaxAnonymousSessionsPerWindow < 0 || model.SecurityMaxAnonymousSessionsPerWindow > 500)
        {
            ModelState.AddModelError(nameof(model.SecurityMaxAnonymousSessionsPerWindow), "Must be between 0 and 500.");
        }

        if (model.SecurityAnonymousSessionRateLimitWindowSeconds < 1 || model.SecurityAnonymousSessionRateLimitWindowSeconds > 86400)
        {
            ModelState.AddModelError(nameof(model.SecurityAnonymousSessionRateLimitWindowSeconds), "Must be between 1 and 86,400 seconds.");
        }

        if (!ChatRateLimitTierTextFormatter.TryParse(model.SecurityAnonymousMessageRateLimitTiers, out var anonymousMessageTiers, out var anonymousMessageTiersError))
        {
            ModelState.AddModelError(nameof(model.SecurityAnonymousMessageRateLimitTiers), anonymousMessageTiersError);
        }

        if (!ChatRateLimitTierTextFormatter.TryParse(model.SecurityAnonymousSessionStartRateLimitTiers, out var anonymousSessionTiers, out var anonymousSessionTiersError))
        {
            ModelState.AddModelError(nameof(model.SecurityAnonymousSessionStartRateLimitTiers), anonymousSessionTiersError);
        }

        if (!string.IsNullOrWhiteSpace(model.AdminWidgetPrimaryColor) &&
            !Regex.IsMatch(
                model.AdminWidgetPrimaryColor,
                "^#(?:[0-9a-fA-F]{3}){1,2}$",
                RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(100)))
        {
            ModelState.AddModelError(nameof(model.AdminWidgetPrimaryColor), "Color must be a valid hex value such as #6c757d.");
        }

        if (!AIChatAdminWidgetSettings.IsValidMessageCount(model.AdminWidgetInitialMessageCount))
        {
            ModelState.AddModelError(nameof(model.AdminWidgetInitialMessageCount), $"Enter a number from 1 to {AIChatSessionMessagePage.MaxMessageCount}.");
        }

        if (!AIChatAdminWidgetSettings.IsValidMessageCount(model.AdminWidgetEarlierMessageCount))
        {
            ModelState.AddModelError(nameof(model.AdminWidgetEarlierMessageCount), $"Enter a number from 1 to {AIChatSessionMessagePage.MaxMessageCount}.");
        }

        if (!string.IsNullOrWhiteSpace(model.AdminWidgetProfileId))
        {
            var profile = await _profileManager.FindByIdAsync(model.AdminWidgetProfileId);

            if (profile is null || profile.Type != AIProfileType.Chat)
            {
                ModelState.AddModelError(nameof(model.AdminWidgetProfileId), "Invalid admin widget profile.");
            }
        }

        if (!string.IsNullOrWhiteSpace(model.MemoryIndexProfileName))
        {
            var indexProfile = await _indexProfileStore.FindByNameAsync(model.MemoryIndexProfileName);

            if (indexProfile is null || !string.Equals(indexProfile.Type, MemoryIndexProfileType, StringComparison.OrdinalIgnoreCase))
            {
                ModelState.AddModelError(nameof(model.MemoryIndexProfileName), "Invalid memory index profile.");
            }
        }

        if (!ModelState.IsValid)
        {
            await PopulateDeploymentDropdownsAsync(model);
            await PopulateAdminWidgetProfilesAsync(model);
            await PopulateMcpServerToolsAsync(model);
            await PopulateWebMcpToolsAsync(model);
            await PopulateClaudeModelsAsync(model);
            PopulateBlockingThresholds(model);

            return View(nameof(Index), model);
        }

        // Save general AI settings.
        _siteSettings.Set<GeneralAISettings>(settings =>
        {
            settings.EnablePreemptiveMemoryRetrieval = model.EnablePreemptiveMemoryRetrieval;
            settings.MaximumIterationsPerRequest = model.MaximumIterationsPerRequest;
            settings.EnableDistributedCaching = model.EnableDistributedCaching;

            // The override flags make the saved values win over configuration; without them the toggles had no effect.
            settings.OverrideEnableOpenTelemetry = true;
            settings.EnableOpenTelemetry = model.EnableOpenTelemetry;
            settings.OverrideEnableSensitiveData = true;
            settings.EnableSensitiveData = model.EnableSensitiveData;
        });

        _siteSettings.Set(new AIChatSessionProcessingOptions
        {
            MaxPostCloseAttempts = model.MaxPostCloseAttempts,
        });

        _siteSettings.Set<ChatInteractionSettings>(settings =>
        {
            settings.ChatMode = model.ChatInteractionChatMode;
            settings.EnableTextToSpeechPlayback = model.ChatInteractionEnableTextToSpeechPlayback;
        });

        _siteSettings.Set(new DefaultOrchestratorSettings
        {
            EnablePreemptiveRag = model.DefaultOrchestratorEnablePreemptiveRag,
        });

        _siteSettings.Set(new DefaultAIDeploymentSettings
        {
            DefaultChatDeploymentName = model.DefaultChatDeploymentName,
            DefaultUtilityDeploymentName = model.DefaultUtilityDeploymentName,
            DefaultEmbeddingDeploymentName = model.DefaultEmbeddingDeploymentName,
            DefaultImageDeploymentName = model.DefaultImageDeploymentName,
            DefaultVisionDeploymentName = model.DefaultVisionDeploymentName,
            DefaultSpeechToTextDeploymentName = model.DefaultSpeechToTextDeploymentName,
            DefaultTextToSpeechDeploymentName = model.DefaultTextToSpeechDeploymentName,
            DefaultTextToSpeechVoiceId = model.DefaultTextToSpeechVoiceId?.Trim(),
            DefaultRealtimeDeploymentName = model.DefaultRealtimeDeploymentName,
            DefaultRealtimeVoiceId = model.DefaultRealtimeVoiceId?.Trim(),
        });

        _siteSettings.Set(new AIMemoryOptions
        {
            IndexProfileName = string.IsNullOrWhiteSpace(model.MemoryIndexProfileName)
                ? null
                : model.MemoryIndexProfileName.Trim(),
            TopN = model.MemoryTopN,
        });

        _siteSettings.Set(new InteractionDocumentSettings
        {
            IndexProfileName = model.DocumentIndexProfileName?.Trim(),
            TopN = model.DocumentTopN,
            MaxIndexableCharacters = model.MaxIndexableCharacters,
            DescribeFiguresInUploads = model.DescribeFiguresInUploads,
            RetrievalMode = model.DocumentRetrievalMode,
            AllowDocumentUploads = model.AllowInteractionDocumentUploads,
            AllowImageUploads = model.AllowInteractionImageUploads,
        });

        _siteSettings.Set(new AIDataSourceSettings
        {
            DefaultStrictness = model.DataSourceDefaultStrictness,
            DefaultTopNDocuments = model.DataSourceDefaultTopNDocuments,
        });

        _siteSettings.Set(new WebMcpOptions
        {
            ExposeAllTools = model.WebMcpExposeAllTools,
            Tools = model.WebMcpExposeAllTools
                ? []
                : (model.WebMcpSelectedToolNames ?? [])
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Select(name => name.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
        });

        _siteSettings.Set(new McpServerOptions
        {
            AuthenticationType = model.McpServerAuthenticationType,
            ApiKey = model.McpServerApiKey?.Trim(),
            RequireAccessPermission = model.McpServerRequireAccessPermission,
            ExposeAllTools = model.McpServerExposeAllTools,
            Tools = model.McpServerExposeAllTools
                ? []
                : (model.McpServerSelectedToolNames ?? [])
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Select(name => name.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
            ExposeAllAgents = model.McpServerExposeAllAgents,
            Agents = model.McpServerExposeAllAgents
                ? []
                : (model.McpServerSelectedAgentNames ?? [])
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Select(name => name.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
        });

        _siteSettings.Set(new MemoryMetadata
        {
            EnableUserMemory = model.EnableUserMemoryByDefault,
            EnableSessionMemory = model.EnableSessionMemoryByDefault,
        });

        // Save Copilot settings, preserving existing protected secrets.
        var existingCopilot = _siteSettings.Get<CopilotSettings>();
        var protector = _dataProtectionProvider.CreateProtector(CopilotProtectorPurpose);

        var copilotSettings = new CopilotSettings
        {
            AuthenticationType = model.CopilotAuthenticationType,
            ClientId = model.CopilotClientId?.Trim(),
            ProtectedClientSecret = existingCopilot.ProtectedClientSecret,
            ProviderType = model.CopilotProviderType,
            BaseUrl = model.CopilotBaseUrl?.Trim(),
            ProtectedApiKey = existingCopilot.ProtectedApiKey,
            WireApi = model.CopilotWireApi,
            DefaultModel = model.CopilotDefaultModel?.Trim(),
            AzureApiVersion = model.CopilotAzureApiVersion?.Trim(),
        };

        if (!string.IsNullOrWhiteSpace(model.CopilotClientSecret))
        {
            copilotSettings.ProtectedClientSecret = protector.Protect(model.CopilotClientSecret.Trim());
        }

        if (!string.IsNullOrWhiteSpace(model.CopilotApiKey))
        {
            copilotSettings.ProtectedApiKey = protector.Protect(model.CopilotApiKey.Trim());
        }

        _siteSettings.Set(copilotSettings);

        var anthropicProtector = _dataProtectionProvider.CreateProtector(AnthropicProtectorPurpose);
        var anthropicSettings = new ClaudeSettings
        {
            AuthenticationType = model.AnthropicAuthenticationType,
            BaseUrl = string.IsNullOrWhiteSpace(model.AnthropicBaseUrl)
                ? "https://api.anthropic.com"
                : model.AnthropicBaseUrl.Trim(),
            ProtectedApiKey = existingAnthropic.ProtectedApiKey,
            DefaultModel = model.AnthropicDefaultModel?.Trim(),
        };

        if (!string.IsNullOrWhiteSpace(model.AnthropicApiKey))
        {
            anthropicSettings.ProtectedApiKey = anthropicProtector.Protect(model.AnthropicApiKey.Trim());
        }

        _siteSettings.Set(anthropicSettings);

        _siteSettings.Set(new PaginationSettings
        {
            AdminPageSize = model.AdminPageSize,
        });

        _siteSettings.Set(new AIChatAdminWidgetSettings
        {
            ProfileId = string.IsNullOrWhiteSpace(model.AdminWidgetProfileId) ? null : model.AdminWidgetProfileId.Trim(),
            PrimaryColor = string.IsNullOrWhiteSpace(model.AdminWidgetPrimaryColor)
                ? AIChatAdminWidgetSettings.DefaultSecondaryColor
                : model.AdminWidgetPrimaryColor.Trim(),
            DisplayMode = Enum.IsDefined(model.AdminWidgetDisplayMode)
                ? model.AdminWidgetDisplayMode
                : AIChatAdminWidgetDisplayMode.Floating,
            InitialMessageCount = model.AdminWidgetInitialMessageCount,
            EarlierMessageCount = model.AdminWidgetEarlierMessageCount,
        });

        _siteSettings.Set(new PromptSecurityOptions
        {
            EnableInjectionDetection = model.SecurityEnabled && model.SecurityEnableInjectionDetection,
            EnableOutputFiltering = model.SecurityEnabled && model.SecurityEnableOutputFiltering,
            EnableSecurityPreamble = model.SecurityEnabled && model.SecurityEnableSecurityPreamble,
            EnableInputDelimiters = model.SecurityEnabled && model.SecurityEnableInputDelimiters,
            EnableAuditLogging = model.SecurityEnabled && model.SecurityEnableAuditLogging,
            MaxPromptLength = model.SecurityMaxPromptLength,
            BlockingThreshold = model.SecurityBlockingThreshold,
            MaxMessagesPerWindow = model.SecurityMaxMessagesPerWindow,
            RateLimitWindow = TimeSpan.FromSeconds(model.SecurityRateLimitWindowSeconds),
            AnonymousMessageRateLimitTiers = anonymousMessageTiers,
            MaxAnonymousSessionsPerWindow = model.SecurityMaxAnonymousSessionsPerWindow,
            AnonymousSessionRateLimitWindow = TimeSpan.FromSeconds(model.SecurityAnonymousSessionRateLimitWindowSeconds),
            AnonymousSessionStartRateLimitTiers = anonymousSessionTiers,
        });

        var visitorIdentitySettings = _siteSettings.Get<AIVisitorIdentityOptions>();
        visitorIdentitySettings.RemoteAddressMode = model.SecurityRemoteAddressMode;
        _siteSettings.Set(visitorIdentitySettings);

        // Persist everything to disk in a single atomic file write.
        await _siteSettings.SaveChangesAsync();

        TempData["SuccessMessage"] = "Settings saved successfully.";

        return RedirectToAction(nameof(Index));
    }

    private async Task PopulateDeploymentDropdownsAsync(SettingsViewModel model)
    {
        model.ChatDeployments = BuildGroupedDeploymentItems(
            await _deploymentManager.GetAllBySlotAsync(AIDeploymentSlotNames.Chat));

        model.UtilityDeployments = BuildGroupedDeploymentItems(
            await _deploymentManager.GetAllBySlotAsync(AIDeploymentSlotNames.Utility));

        model.EmbeddingDeployments = BuildGroupedDeploymentItems(
            await _deploymentManager.GetAllBySlotAsync(AIDeploymentSlotNames.Embedding));

        model.ImageDeployments = BuildGroupedDeploymentItems(
            await _deploymentManager.GetAllBySlotAsync(AIDeploymentSlotNames.Image));

        model.VisionDeployments = BuildGroupedDeploymentItems(
            await _deploymentManager.GetAllBySlotAsync(AIDeploymentSlotNames.Vision));

        model.SpeechToTextDeployments = BuildGroupedDeploymentItems(
            await _deploymentManager.GetAllBySlotAsync(AIDeploymentSlotNames.SpeechToText));

        model.TextToSpeechDeployments = BuildGroupedDeploymentItems(
            await _deploymentManager.GetAllBySlotAsync(AIDeploymentSlotNames.TextToSpeech));

        model.RealtimeDeployments = BuildGroupedDeploymentItems(
            await _deploymentManager.GetAllBySlotAsync(AIDeploymentSlotNames.Realtime));

        model.ChatInteractionModes =
        [
            new SelectListItem("Text input", nameof(ChatMode.TextInput)),
            new SelectListItem("Audio input", nameof(ChatMode.AudioInput)),
            new SelectListItem("Conversation", nameof(ChatMode.Conversation)),
        ];

        model.DocumentIndexProfiles = (await _indexProfileStore.GetByTypeAsync(IndexProfileTypes.AIDocuments))
            .OrderBy(profile => profile.DisplayText ?? profile.Name, StringComparer.OrdinalIgnoreCase)
            .Select(profile => new SelectListItem(profile.DisplayText ?? profile.Name, profile.Name));

        model.MemoryIndexProfiles = (await _indexProfileStore.GetByTypeAsync(MemoryIndexProfileType))
            .OrderBy(profile => profile.DisplayText ?? profile.Name, StringComparer.OrdinalIgnoreCase)
            .Select(profile => new SelectListItem(profile.DisplayText ?? profile.Name, profile.Name));
    }

    private async Task PopulateAdminWidgetProfilesAsync(SettingsViewModel model)
    {
        model.AdminWidgetProfiles = (await _profileManager.GetAsync(AIProfileType.Chat))
            .OrderBy(profile => profile.DisplayText ?? profile.Name, StringComparer.OrdinalIgnoreCase)
            .Select(profile => new SelectListItem(
                profile.DisplayText ?? profile.Name,
                profile.ItemId,
                profile.ItemId == model.AdminWidgetProfileId));
    }

    private async Task PopulateMcpServerToolsAsync(SettingsViewModel model)
    {
        var selectedNames = new HashSet<string>(model.McpServerSelectedToolNames ?? [], StringComparer.OrdinalIgnoreCase);

        model.McpServerAvailableTools = _toolOptions.Tools
            .Where(tool => !tool.Value.Hidden)
            .Select(tool => new McpServerToolSelectionItem
            {
                Name = tool.Key,
                Title = tool.Value.Title ?? tool.Key,
                Description = tool.Value.Description,
                Category = tool.Value.Category ?? "Miscellaneous",
                IsSelected = selectedNames.Contains(tool.Key) || tool.Value.IsNamedIn(selectedNames),
            })
            .OrderBy(tool => tool.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(tool => tool.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        model.McpServerAvailableToolInstances = (await _toolInstanceCatalog.GetAllAsync())
            .Where(instance => !string.IsNullOrWhiteSpace(instance.Name))
            .OrderBy(instance => instance.Name, StringComparer.OrdinalIgnoreCase)
            .Select(instance => new McpServerToolInstanceSelectionItem
            {
                ItemId = instance.ItemId,
                Name = instance.Name,
                Description = instance.Description,
                Source = instance.Source,
                IsSelected = selectedNames.Contains(instance.Name),
            })
            .ToList();

        var selectedAgentNames = new HashSet<string>(model.McpServerSelectedAgentNames ?? [], StringComparer.OrdinalIgnoreCase);

        // An agent without a description is skipped: the description is all an MCP client has to tell one
        // agent from another, so exposing an undescribed one only adds noise.
        model.McpServerAvailableAgents = (await _profileManager.GetAsync(AIProfileType.Agent))
            .Where(agent => !string.IsNullOrWhiteSpace(agent.Name) && !string.IsNullOrWhiteSpace(agent.Description))
            .OrderBy(agent => agent.Name, StringComparer.OrdinalIgnoreCase)
            .Select(agent => new McpServerAgentSelectionItem
            {
                Name = agent.Name,
                Description = agent.Description,
                IsSelected = selectedAgentNames.Contains(agent.Name),
            })
            .ToList();
    }

    private async Task PopulateWebMcpToolsAsync(SettingsViewModel model)
    {
        var selectedNames = new HashSet<string>(model.WebMcpSelectedToolNames ?? [], StringComparer.OrdinalIgnoreCase);

        // Only selectable tools can be given to browser agents; system and hidden tools never are.
        model.WebMcpAvailableTools = _toolOptions.GetSelectableTools()
            .Select(tool => new McpServerToolSelectionItem
            {
                Name = tool.Key,
                Title = tool.Value.Title ?? tool.Key,
                Description = tool.Value.Description,
                Category = tool.Value.Category ?? "Miscellaneous",
                IsSelected = selectedNames.Contains(tool.Key) || tool.Value.IsNamedIn(selectedNames),
            })
            .OrderBy(tool => tool.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(tool => tool.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        model.WebMcpAvailableToolInstances = (await _toolInstanceCatalog.GetAllAsync())
            .Where(instance => !string.IsNullOrWhiteSpace(instance.Name))
            .OrderBy(instance => instance.Name, StringComparer.OrdinalIgnoreCase)
            .Select(instance => new McpServerToolInstanceSelectionItem
            {
                ItemId = instance.ItemId,
                Name = instance.Name,
                Description = instance.Description,
                Source = instance.Source,
                IsSelected = selectedNames.Contains(instance.Name),
            })
            .ToList();
    }

    private async Task PopulateClaudeModelsAsync(SettingsViewModel model)
    {
        var settings = _siteSettings.Get<ClaudeSettings>();
        if (!settings.IsConfigured())
        {
            model.AnthropicAvailableModels = ClaudeModelSelectListFactory.Build([], model.AnthropicDefaultModel);

            return;
        }

        var models = await _anthropicClientService.ListModelsAsync();
        model.AnthropicAvailableModels = ClaudeModelSelectListFactory.Build(models, model.AnthropicDefaultModel, settings.DefaultModel);
    }

    private static IEnumerable<SelectListItem> BuildGroupedDeploymentItems(IEnumerable<AIDeployment> deployments)
    {
        var groups = new Dictionary<string, SelectListGroup>(StringComparer.OrdinalIgnoreCase);

        return deployments
                    .OrderBy(d => d.ConnectionName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(d =>
                    {
                        SelectListGroup group = null;
                        var groupKey = d.ConnectionName;

                        if (!string.IsNullOrEmpty(groupKey) && !groups.TryGetValue(groupKey, out group))
                        {
                            group = new SelectListGroup { Name = groupKey };

                            groups[groupKey] = group;
                        }

                        var label = string.Equals(d.Name, d.ModelName, StringComparison.OrdinalIgnoreCase)
                            ? d.Name
                            : $"{d.Name} ({d.ModelName})";

                        return new SelectListItem(label, d.Name)
                        {
                            Group = group,
                        };
                    });
    }

    private async Task NormalizeDeploymentSelectorsAsync(SettingsViewModel model)
    {
        model.DefaultChatDeploymentName = await NormalizeDeploymentSelectorAsync(model.DefaultChatDeploymentName);
        model.DefaultUtilityDeploymentName = await NormalizeDeploymentSelectorAsync(model.DefaultUtilityDeploymentName);
        model.DefaultEmbeddingDeploymentName = await NormalizeDeploymentSelectorAsync(model.DefaultEmbeddingDeploymentName);
        model.DefaultImageDeploymentName = await NormalizeDeploymentSelectorAsync(model.DefaultImageDeploymentName);
        model.DefaultVisionDeploymentName = await NormalizeDeploymentSelectorAsync(model.DefaultVisionDeploymentName);
        model.DefaultSpeechToTextDeploymentName = await NormalizeDeploymentSelectorAsync(model.DefaultSpeechToTextDeploymentName);
        model.DefaultTextToSpeechDeploymentName = await NormalizeDeploymentSelectorAsync(model.DefaultTextToSpeechDeploymentName);
        model.DefaultRealtimeDeploymentName = await NormalizeDeploymentSelectorAsync(model.DefaultRealtimeDeploymentName);
    }

    private async Task<string> NormalizeDeploymentSelectorAsync(string selector)
    {
        if (string.IsNullOrWhiteSpace(selector))
        {
            return selector;
        }

        var deployment = await _deploymentManager.FindByIdAsync(selector);

        return deployment?.Name ?? selector;
    }

    [HttpGet]
    public async Task<IActionResult> GetVoices(string deploymentName)
    {
        if (string.IsNullOrWhiteSpace(deploymentName))
        {
            return Json(new { voices = Array.Empty<object>() });
        }

        var deployment = await _deploymentManager.FindByNameAsync(deploymentName);

        if (deployment is null)
        {
            return Json(new { voices = Array.Empty<object>() });
        }

        var voices = (await _speechVoiceResolver.GetSpeechVoicesAsync(deployment))
            .OrderBy(voice => voice.Language, StringComparer.OrdinalIgnoreCase)
            .ThenBy(voice => voice.Name, StringComparer.OrdinalIgnoreCase)
            .Select(voice => new
            {
                voice.Id,
                voice.Name,
                voice.Language,
                LanguageDisplayName = GetCultureDisplayName(voice.Language),
                Gender = voice.Gender.ToString(),
            });

        return Json(new { voices });
    }

    [HttpGet]
    public async Task<IActionResult> GetRealtimeVoices(string deploymentName)
    {
        if (string.IsNullOrWhiteSpace(deploymentName))
        {
            return Json(new { voices = Array.Empty<object>() });
        }

        var deployment = await _deploymentManager.FindByNameAsync(deploymentName);

        if (deployment is null)
        {
            return Json(new { voices = Array.Empty<object>() });
        }

        var voices = (await _realtimeVoiceResolver.GetVoicesAsync(deployment))
            .OrderBy(voice => voice.Name, StringComparer.OrdinalIgnoreCase)
            .Select(voice => new
            {
                voice.Id,
                voice.Name,
                Gender = voice.Gender.ToString(),
            });

        return Json(new { voices });
    }

    private static string GetCultureDisplayName(string language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return "Unknown";
        }

        try
        {
            return CultureInfo.GetCultureInfo(language).DisplayName;
        }
        catch (CultureNotFoundException)
        {
            return language;
        }
    }

    private static void PopulateBlockingThresholds(SettingsViewModel model)
    {
        model.BlockingThresholds =
        [
            new SelectListItem("Low — Block low-risk and above", nameof(PromptRiskLevel.Low)),
            new SelectListItem("Medium — Block medium-risk and above", nameof(PromptRiskLevel.Medium)),
            new SelectListItem("High — Block high-risk only (Recommended)", nameof(PromptRiskLevel.High)),
            new SelectListItem("Critical — Block critical only", nameof(PromptRiskLevel.Critical)),
        ];
    }
}
