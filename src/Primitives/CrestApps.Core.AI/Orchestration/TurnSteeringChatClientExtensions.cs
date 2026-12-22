using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Orchestration;

/// <summary>
/// Lets the user steer the tool-calling loop of a chat client (<see cref="TurnSteering"/>).
/// </summary>
public static class TurnSteeringChatClientExtensions
{
    /// <summary>
    /// Adds what puts the user's messages into the rounds of the pipeline. Call it right after the function-invoking client
    /// is added, and <see cref="ClaimTurnSteering"/> before each streaming request.
    /// </summary>
    /// <param name="builder">The pipeline.</param>
    /// <returns>The pipeline.</returns>
    public static ChatClientBuilder UseTurnSteering(this ChatClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.Use(innerClient => new TurnSteeringChatClient(innerClient));
    }

    /// <summary>
    /// Lets the next streaming request of a client take the messages the user sends while it runs. Does nothing when no turn
    /// that can be steered is running, when the client has no tool-calling loop, or when the request has no tools.
    /// </summary>
    /// <param name="client">The client, built for this request.</param>
    /// <param name="options">The options of the request.</param>
    public static void ClaimTurnSteering(this IChatClient client, ChatOptions options)
    {
        ArgumentNullException.ThrowIfNull(client);

        if (options?.Tools is { Count: > 0 })
        {
            client.GetService<TurnSteeringChatClient>()?.Claim();
        }
    }
}
