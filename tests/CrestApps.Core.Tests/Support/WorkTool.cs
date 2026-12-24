using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.Tests.Support;

/// <summary>
/// A tool that runs until the test finishes it.
/// </summary>
internal sealed class WorkTool
{
    private const string Name = "work";

    private readonly Channel<bool> _calls = Channel.CreateUnbounded<bool>();
    private readonly Channel<string> _results = Channel.CreateUnbounded<string>();

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    public static FunctionCallContent Call(string callId)
    {
        return new FunctionCallContent(callId, Name, new Dictionary<string, object>());
    }

    public async Task WaitForCallAsync()
    {
        await _calls.Reader.ReadAsync(TestToken).AsTask().WaitAsync(TimeSpan.FromSeconds(10), TestToken);
    }

    public void Finish(string result)
    {
        _results.Writer.TryWrite(result);
    }

    /// <summary>
    /// Streams the model's answer through the tool-calling loop, the way a completion client does.
    /// </summary>
    /// <param name="model">The model.</param>
    /// <param name="history">The messages of the turn.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async IAsyncEnumerable<ChatResponseUpdate> StreamAsync(RoundsChatClient model, IEnumerable<ChatMessage> history, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var options = new ChatOptions
        {
            Tools = [AIFunctionFactory.Create(RunAsync, Name)],
        };

        await foreach (var update in model.CreatePipeline(options).GetStreamingResponseAsync(history, options, cancellationToken))
        {
            yield return update;
        }
    }

    private async Task<string> RunAsync(CancellationToken cancellationToken)
    {
        _calls.Writer.TryWrite(true);

        return await _results.Reader.ReadAsync(cancellationToken);
    }
}
