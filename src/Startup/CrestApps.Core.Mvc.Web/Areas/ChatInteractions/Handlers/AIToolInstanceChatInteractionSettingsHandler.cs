using System.Text.Json;
using CrestApps.Core.AI.Chat;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Services;

namespace CrestApps.Core.Mvc.Web.Areas.ChatInteractions.Handlers;

/// <summary>
/// Persists AI tool instance selections from chat interaction settings updates.
/// </summary>
public sealed class AIToolInstanceChatInteractionSettingsHandler : IChatInteractionSettingsHandler
{
    private readonly ISourceCatalog<AIToolInstance> _toolInstanceCatalog;
    private readonly IServiceProvider _services;

    /// <summary>
    /// Initializes a new instance of the <see cref="AIToolInstanceChatInteractionSettingsHandler"/> class.
    /// </summary>
    /// <param name="toolInstanceCatalog">The AI tool instance catalog.</param>
    /// <param name="services">The services of the request, whose caller is the user.</param>
    public AIToolInstanceChatInteractionSettingsHandler(ISourceCatalog<AIToolInstance> toolInstanceCatalog, IServiceProvider services)
    {
        _toolInstanceCatalog = toolInstanceCatalog;
        _services = services;
    }

    /// <summary>
    /// Applies selected AI tool instance names to the interaction metadata.
    /// </summary>
    /// <param name="interaction">The interaction being updated.</param>
    /// <param name="settings">The raw settings payload from the client.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    public async Task UpdatingAsync(
        ChatInteraction interaction,
        JsonElement settings,
        CancellationToken cancellationToken = default)
    {
        var saved = interaction.TryGet<AIToolInstanceMetadata>(out var metadata) ? metadata.ToolInstanceNames : null;

        // The shared picker rule: an instance the user may not pick is neither added nor removed.
        var toolInstanceNames = await AIToolPickerSelection.ApplyToolInstanceNamesAsync(
            _services,
            await _toolInstanceCatalog.GetAllAsync(cancellationToken),
            saved,
            GetStringArray(settings, "toolInstanceNames"),
            cancellationToken);

        interaction.Alter<AIToolInstanceMetadata>(metadata =>
        {
            metadata.ToolInstanceNames = toolInstanceNames;
        });
    }

    /// <summary>
    /// Handles post-save chat interaction settings updates.
    /// </summary>
    /// <param name="interaction">The updated interaction.</param>
    /// <param name="settings">The raw settings payload from the client.</param>
    /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
    public Task UpdatedAsync(
        ChatInteraction interaction,
        JsonElement settings,
        CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// Reads a string array from the settings payload.
    /// </summary>
    /// <param name="settings">The raw settings payload from the client.</param>
    /// <param name="propertyName">The property name to read.</param>
    /// <returns>The string array value, or an empty array when the property is absent.</returns>
    private static string[] GetStringArray(JsonElement settings, string propertyName)
    {
        if (!settings.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return property.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToArray();
    }
}
