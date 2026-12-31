using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Models;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Services;

internal static class AIUsageTrackingChatOptionsExtensions
{
    /// <summary>
    /// Adds usage tracking.
    /// </summary>
    /// <param name="options">The options.</param>
    /// <param name="completionContext">The completion context.</param>
    /// <param name="session">The session.</param>
    /// <param name="interaction">The interaction.</param>
    /// <param name="clientName">The client name.</param>
    /// <param name="purpose">The usage purpose of the request, which takes precedence over any <see cref="AIUsageScope"/>.</param>
    /// <param name="defaultPurpose">The usage purpose to record only when neither the request nor an <see cref="AIUsageScope"/> names one.</param>
    public static ChatOptions AddUsageTracking(
        this ChatOptions options,
        AICompletionContext completionContext = null,
        AIChatSession session = null,
        ChatInteraction interaction = null,
        string clientName = null,
        string purpose = null,
        string defaultPurpose = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (completionContext != null)
        {
            options.AdditionalProperties ??= [];
            options.AdditionalProperties[AICompletionContextKeys.CompletionContext] = completionContext;
        }

        if (session != null)
        {
            options.AdditionalProperties ??= [];
            options.AdditionalProperties[AICompletionContextKeys.Session] = session;
        }

        if (interaction != null)
        {
            options.AdditionalProperties ??= [];
            options.AdditionalProperties[AICompletionContextKeys.Interaction] = interaction;
            options.AdditionalProperties[AICompletionContextKeys.InteractionId] = interaction.ItemId;
        }

        if (!string.IsNullOrEmpty(clientName))
        {
            options.AdditionalProperties ??= [];
            options.AdditionalProperties[AICompletionContextKeys.ClientName] = clientName;
        }

        if (!string.IsNullOrEmpty(purpose))
        {
            options.AdditionalProperties ??= [];
            options.AdditionalProperties[AICompletionContextKeys.UsagePurpose] = purpose;
        }

        if (!string.IsNullOrEmpty(defaultPurpose))
        {
            options.AdditionalProperties ??= [];
            options.AdditionalProperties[AICompletionContextKeys.DefaultUsagePurpose] = defaultPurpose;
        }

        return options;
    }

    /// <summary>
    /// Returns a copy of the options without the values <see cref="AddUsageTracking"/> adds and without any other usage
    /// label, or the same instance when they carry no additional properties. The given options are not changed.
    /// </summary>
    /// <param name="options">The options, or <see langword="null"/>.</param>
    public static ChatOptions WithoutUsageTracking(this ChatOptions options)
    {
        if (options?.AdditionalProperties is null)
        {
            return options;
        }

        // Cloning the options clones their additional properties too.
        var stripped = options.Clone();
        stripped.AdditionalProperties.Remove(AICompletionContextKeys.CompletionContext);
        stripped.AdditionalProperties.Remove(AICompletionContextKeys.Session);
        stripped.AdditionalProperties.Remove(AICompletionContextKeys.Interaction);
        stripped.AdditionalProperties.Remove(AICompletionContextKeys.InteractionId);
        stripped.AdditionalProperties.Remove(AICompletionContextKeys.ClientName);
        stripped.AdditionalProperties = AIUsageLabels.Remove(stripped.AdditionalProperties);

        return stripped;
    }
}
