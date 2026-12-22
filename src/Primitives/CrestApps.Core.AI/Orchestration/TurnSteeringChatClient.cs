using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Orchestration;

/// <summary>
/// Adds the messages the user sent for the turn that is running (<see cref="TurnSteering"/>) to the rounds of a
/// <see cref="FunctionInvokingChatClient"/>. It goes right under that client, where it sees the request of every round.
/// </summary>
internal sealed class TurnSteeringChatClient : DelegatingChatClient
{
    private TurnSteering _steering;

    /// <summary>
    /// Initializes a new instance of the <see cref="TurnSteeringChatClient"/> class.
    /// </summary>
    /// <param name="innerClient">The client that sends the request of a round.</param>
    public TurnSteeringChatClient(IChatClient innerClient)
        : base(innerClient)
    {
    }

    /// <summary>
    /// Takes the messages of the turn that is running, when this is the assistant's own loop.
    /// </summary>
    public void Claim()
    {
        _steering = TurnSteering.TryClaim(this);
    }

    /// <summary>
    /// Streams the reply to a round, after adding the messages of the turn to its request.
    /// </summary>
    /// <param name="messages">The messages of the request.</param>
    /// <param name="options">The options of the request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The parts of the reply. There are none when the turn ends before this round.</returns>
    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (_steering is not null)
        {
            messages = await _steering.PrepareRequestAsync(messages as IReadOnlyList<ChatMessage> ?? messages.ToList());

            if (messages is null)
            {
                yield break;
            }
        }

        await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
        {
            yield return update;
        }
    }
}
