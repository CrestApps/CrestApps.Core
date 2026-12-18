using CrestApps.Core.AI.Models;
using CrestApps.Core.Services;

namespace CrestApps.Core.AI;

/// <summary>
/// Represents a store for AI chat session prompts.
/// </summary>
public interface IAIChatSessionPromptStore : ICatalog<AIChatSessionPrompt>
{
    /// <summary>
    /// Gets all prompts for a specific session, ordered by creation time.
    /// </summary>
    /// <param name="sessionId">The session ID.</param>
    /// <returns>A collection of prompts ordered by CreatedUtc.</returns>
    Task<IReadOnlyList<AIChatSessionPrompt>> GetPromptsAsync(string sessionId);

    /// <summary>
    /// Gets some of a session's prompts, ordered by creation time: the newest ones, or the ones right before another.
    /// This implementation reads the whole session and returns a part of it. A store that can order the prompts in the
    /// database should read only the ones it returns.
    /// </summary>
    /// <param name="sessionId">The session ID.</param>
    /// <param name="beforePromptId">
    /// The ID of the prompt to stop before, or <see langword="null"/> for the newest prompts.
    /// </param>
    /// <param name="count">The most prompts to return.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>
    /// The prompts ordered by CreatedUtc. Empty when the session has no prompt with the ID <paramref name="beforePromptId"/>.
    /// </returns>
    async Task<IReadOnlyList<AIChatSessionPrompt>> GetPromptsBeforeAsync(string sessionId, string beforePromptId, int count, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);

        var prompts = await GetPromptsAsync(sessionId);

        if (!string.IsNullOrEmpty(beforePromptId))
        {
            var earlierPrompts = prompts.TakeWhile(prompt => prompt.ItemId != beforePromptId).ToArray();

            prompts = earlierPrompts.Length < prompts.Count
                ? earlierPrompts
                : [];
        }

        return prompts.Skip(prompts.Count - count).ToArray();
    }

    /// <summary>
    /// Deletes all prompts for a specific session.
    /// </summary>
    /// <param name="sessionId">The session ID.</param>
    /// <returns>The number of prompts deleted.</returns>
    Task<int> DeleteAllPromptsAsync(string sessionId);

    /// <summary>
    /// Counts the number of prompts for a specific session.
    /// </summary>
    /// <param name="sessionId">The session ID.</param>
    /// <returns>The number of prompts.</returns>
    Task<int> CountAsync(string sessionId);
}
