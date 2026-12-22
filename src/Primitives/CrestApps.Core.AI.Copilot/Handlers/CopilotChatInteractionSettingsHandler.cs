using System.Text.Json;
using CrestApps.Core.AI.Chat;
using CrestApps.Core.AI.Copilot.Models;
using CrestApps.Core.AI.Copilot.Services;
using CrestApps.Core.AI.Models;

namespace CrestApps.Core.AI.Copilot.Handlers;

/// <summary>
/// Handles Copilot-specific settings (model and flags) when a
/// <see cref="ChatInteraction"/> is saved via the SignalR hub.
/// </summary>
internal sealed class CopilotChatInteractionSettingsHandler : IChatInteractionSettingsHandler
{
    /// <summary>
    /// Updatings the operation.
    /// </summary>
    /// <param name="interaction">The interaction.</param>
    /// <param name="settings">The settings.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public Task UpdatingAsync(ChatInteraction interaction, JsonElement settings, CancellationToken cancellationToken = default)
    {
        var orchestratorName = GetString(settings, "orchestratorName") ?? interaction.OrchestratorName;
        if (!string.Equals(orchestratorName, CopilotOrchestrator.OrchestratorName, StringComparison.OrdinalIgnoreCase))
        {
            interaction.Remove<CopilotSessionMetadata>();

            return Task.CompletedTask;
        }

        var copilotModel = GetString(settings, "copilotModel");
        interaction.Alter<CopilotSessionMetadata>(metadata =>
        {
            metadata.CopilotModel = copilotModel;

            // The user of an interaction must not be able to approve every permission request of the session, so the
            // "isAllowAll" setting the client sends is ignored.
            metadata.IsAllowAll = false;
            metadata.ReasoningEffort = GetEnum<CopilotReasoningEffort>(settings, "copilotReasoningEffort");
        });

        return Task.CompletedTask;
    }

    /// <summary>
    /// Updateds the operation.
    /// </summary>
    /// <param name="interaction">The interaction.</param>
    /// <param name="settings">The settings.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public Task UpdatedAsync(ChatInteraction interaction, JsonElement settings, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    private static string GetString(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private static T GetEnum<T>(JsonElement element, string propertyName) where T : struct, Enum
    {
        if (element.TryGetProperty(propertyName, out var prop))
        {
            if (prop.ValueKind == JsonValueKind.Number && Enum.IsDefined(typeof(T), prop.GetInt32()))
            {
                return (T)(object)prop.GetInt32();
            }

            if (prop.ValueKind == JsonValueKind.String && Enum.TryParse<T>(prop.GetString(), true, out var result))
            {
                return result;
            }
        }

        return default;
    }
}
