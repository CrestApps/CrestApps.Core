using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Orchestration;

namespace CrestApps.Core.Tests.Support;

/// <summary>
/// Steers a turn the way a chat hub does, without a hub.
/// </summary>
internal sealed class TurnSteeringProbe
{
    /// <summary>
    /// Initializes a new instance of the <see cref="TurnSteeringProbe"/> class and attaches it to a turn, in the middle of
    /// its tool work.
    /// </summary>
    /// <param name="context">The invocation context of the turn.</param>
    /// <param name="applies">Whether the messages may reach the model.</param>
    public TurnSteeringProbe(AIInvocationContext context, bool applies = true)
    {
        Steering = new TurnSteering(messages =>
        {
            Applied.AddRange(messages.Select(message => message.Id));

            return Task.FromResult(applies);
        });
        Steering.BeginToolWork();
        context.Items[AICompletionContextKeys.TurnSteering] = Steering;
    }

    public TurnSteering Steering { get; }

    /// <summary>
    /// Gets the ids of the messages the loop asked to save, in order.
    /// </summary>
    public List<string> Applied { get; } = [];

    public bool Add(string id, string text)
    {
        return Steering.TryAdd(new SteerMessage(id, text, $"<{text}>"));
    }
}
