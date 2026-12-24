namespace CrestApps.Core.AI.Orchestration;

/// <summary>
/// A message the user sent for the turn that is running, to change what the assistant does next.
/// </summary>
/// <param name="Id">The id the client gave the message.</param>
/// <param name="Text">The message, as the user wrote it.</param>
/// <param name="ModelText">The message as the model reads it, for example between the delimiters of user input.</param>
public sealed record SteerMessage(string Id, string Text, string ModelText);
