namespace CrestApps.Core.AI.Chat;

/// <summary>
/// The tokens that the AI calls of a chat turn used for one chat session.
/// </summary>
/// <param name="SessionId">The chat session identifier.</param>
/// <param name="InputTokens">The number of input tokens.</param>
/// <param name="OutputTokens">The number of output tokens.</param>
public readonly record struct AIChatSessionTokenUsage(string SessionId, int InputTokens, int OutputTokens);
