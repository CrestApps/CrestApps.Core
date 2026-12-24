using System.Runtime.CompilerServices;
using CrestApps.Core.AI.Orchestration;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.Tests.Support;

/// <summary>
/// A model that answers each round of a tool-calling loop with what the test set up, and keeps every request.
/// </summary>
internal sealed class RoundsChatClient : IChatClient
{
    private readonly Queue<AIContent[]> _rounds;

    public RoundsChatClient(params AIContent[][] rounds)
    {
        _rounds = new Queue<AIContent[]>(rounds);
    }

    /// <summary>
    /// Gets the messages of each request.
    /// </summary>
    public List<List<ChatMessage>> Requests { get; } = [];

    /// <summary>
    /// Creates the pipeline a completion client builds, with this model as the provider.
    /// </summary>
    /// <param name="options">The options of the request that is about to be sent.</param>
    public IChatClient CreatePipeline(ChatOptions options)
    {
        var client = new ChatClientBuilder(this)
            .UseFunctionInvocation()
            .UseTurnSteering()
            .Build();

        client.ClaimTurnSteering(options);

        return client;
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        Requests.Add(messages.ToList());

        yield return new ChatResponseUpdate(ChatRole.Assistant, _rounds.Dequeue());
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions options = null, CancellationToken cancellationToken = default)
    {
        Requests.Add(messages.ToList());

        return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, _rounds.Dequeue())));
    }

    public object GetService(Type serviceType, object serviceKey = null)
    {
        return null;
    }

    public void Dispose()
    {
    }
}
