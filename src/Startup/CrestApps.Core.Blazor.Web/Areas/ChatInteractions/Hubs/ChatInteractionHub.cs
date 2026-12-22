using System.Text.Json;
using CrestApps.Core.AI.Chat.Hubs;
using CrestApps.Core.AI.Chat.Services;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.ResponseHandling;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Blazor.Web.Areas.ChatInteractions.Models;
using CrestApps.Core.Services;
using CrestApps.Core.Startup.Shared.Services;
using Microsoft.AspNetCore.Authorization;

namespace CrestApps.Core.Blazor.Web.Areas.ChatInteractions.Hubs;

/// <summary>
/// The hub of the chat interactions, which only administrators may use, as the pages that show them.
/// </summary>
[Authorize(Policy = "Admin")]
public sealed class ChatInteractionHub : ChatInteractionHubBase
{
    private readonly CitationReferenceCollector _citationCollector;
    private readonly SiteSettingsStore _siteSettings;

    public ChatInteractionHub(
        IServiceProvider serviceProvider,
        TimeProvider timeProvider,
        CitationReferenceCollector citationCollector,
        SiteSettingsStore siteSettings,
        ILogger<ChatInteractionHub> logger)
        : base(serviceProvider, timeProvider, logger)
    {
        _citationCollector = citationCollector;
        _siteSettings = siteSettings;
    }

    protected override void CollectStreamingReferences(
        IServiceProvider services,
        ChatResponseHandlerContext handlerContext,
        Dictionary<string, AICompletionReference> references,
        HashSet<string> contentItemIds)
    {
        if (handlerContext.Properties.TryGetValue("OrchestrationContext", out var ctxObj) &&
            ctxObj is OrchestrationContext orchestrationContext)
        {
            _citationCollector.CollectPreemptiveReferences(orchestrationContext, references, contentItemIds);
            handlerContext.Properties.Remove("OrchestrationContext");
        }

        _citationCollector.CollectToolReferences(references, contentItemIds);
    }

    protected override Task<ChatMode> GetChatModeAsync(IServiceProvider services)
    {
        var settings = _siteSettings.Get<ChatInteractionSettings>();

        return Task.FromResult(settings.ChatMode);
    }

    protected override Task<bool> IsTextToSpeechPlaybackEnabledAsync(IServiceProvider services)
    {
        var settings = _siteSettings.Get<ChatInteractionSettings>();

        return Task.FromResult(settings.EnableTextToSpeechPlayback);
    }

    protected override async Task ApplyCoreSettingsAsync(
        IServiceProvider services,
        ChatInteraction interaction,
        JsonElement settings)
    {
        await base.ApplyCoreSettingsAsync(services, interaction, settings);

        var saved = interaction.TryGet<AIToolInstanceMetadata>(out var savedMetadata) ? savedMetadata.ToolInstanceNames : null;

        // The shared picker rule: an instance the user may not pick is neither added nor removed.
        var toolInstanceNames = await AIToolPickerSelection.ApplyToolInstanceNamesAsync(
            services,
            await services.GetRequiredService<ISourceCatalog<AIToolInstance>>().GetAllAsync(),
            saved,
            JsonHelper.GetStringArray(settings, "toolInstanceNames"),
            Context.ConnectionAborted);

        interaction.Alter<AIToolInstanceMetadata>(metadata =>
        {
            metadata.ToolInstanceNames = toolInstanceNames;
        });
    }

    protected override Task<DefaultAIDeploymentSettings> GetDeploymentSettingsAsync(IServiceProvider services)
    {
        return Task.FromResult(_siteSettings.Get<DefaultAIDeploymentSettings>());
    }
}
