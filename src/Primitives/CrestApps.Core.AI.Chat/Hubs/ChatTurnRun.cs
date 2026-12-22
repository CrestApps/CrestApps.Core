using CrestApps.Core.AI.Chat.AGUI;
using CrestApps.Core.AI.Orchestration;

namespace CrestApps.Core.AI.Chat.Hubs;

/// <summary>
/// A turn that is running in this process for a chat session or a chat interaction. It knows whether the user stopped
/// it, and lets the next turn of the same conversation wait until a stopped turn has saved what it had.
/// </summary>
internal sealed class ChatTurnRun : IDisposable
{
    // The longest a new turn waits for a stopped one. It covers the check of the stopped answer, which can call a
    // guardrail model; after that the new turn goes on without what the stopped one had.
    private static readonly TimeSpan _maxWaitForStopped = TimeSpan.FromSeconds(20);

    // The runs by conversation. A conversation can have several: one for each tab the user chats in. Ignoring case, like
    // the session lookup.
    private static readonly Dictionary<string, List<ChatTurnRun>> _runs = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lock _runsLock = new();

    private readonly string _connectionId;
    private readonly CancellationToken _streamToken;
    private readonly CancellationToken _connectionAborted;
    private readonly CancellationTokenRegistration _registration;
    private readonly TaskCompletionSource<bool> _stopDecision = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private string _conversationId;
    private volatile TurnSteering _steering;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChatTurnRun"/> class.
    /// </summary>
    /// <param name="conversationId">The id of the session or interaction, or <see langword="null"/> when the turn is the
    /// first of a new session.</param>
    /// <param name="connectionId">The connection the turn streams to.</param>
    /// <param name="streamToken">The token of the turn's stream, cancelled by a stop and by a dropped connection.</param>
    /// <param name="connectionAborted">The token cancelled when the connection drops.</param>
    public ChatTurnRun(string conversationId, string connectionId, CancellationToken streamToken, CancellationToken connectionAborted)
    {
        _connectionId = connectionId;
        _streamToken = streamToken;
        _connectionAborted = connectionAborted;
        SetConversation(conversationId);
        _registration = streamToken.Register(() => _ = DecideWhetherStoppedAsync());
    }

    /// <summary>
    /// Gets a value indicating whether the stream was cancelled and the connection is still there, which is how a stop
    /// arrives.
    /// </summary>
    private bool IsStopping => _streamToken.IsCancellationRequested && !_connectionAborted.IsCancellationRequested;

    /// <summary>
    /// Waits for the turns of a conversation that the user stopped, until they saved what they had. Turns that go on, and
    /// turns whose connection dropped, are not waited for.
    /// </summary>
    /// <param name="conversationId">The id of the session or interaction.</param>
    /// <param name="cancellationToken">The cancellation token of the caller.</param>
    /// <returns>A task that completes when the stopped turns ended, or took too long.</returns>
    public static async Task WaitForStoppedAsync(string conversationId, CancellationToken cancellationToken)
    {
        foreach (var run in GetRuns(conversationId))
        {
            if (!run.IsStopping)
            {
                continue;
            }

            using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, run._connectionAborted);
            giveUp.CancelAfter(_maxWaitForStopped);

            try
            {
                await run._completion.Task.WaitAsync(giveUp.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The connection dropped after all, or the stopped turn takes too long to save.
            }
        }
    }

    /// <summary>
    /// Finds the steering of the turn that streams to a connection.
    /// </summary>
    /// <param name="conversationId">The id of the session or interaction.</param>
    /// <param name="connectionId">The connection. The turn of another tab is not found: its page shows that answer.</param>
    /// <returns>The steering, or <see langword="null"/> when no turn is running there that takes a message now.</returns>
    public static TurnSteering FindOpenSteering(string conversationId, string connectionId)
    {
        return GetRuns(conversationId)
            .Where(run => run._connectionId == connectionId && !run._streamToken.IsCancellationRequested)
            .Select(run => run._steering)
            .FirstOrDefault(steering => steering?.IsOpen == true);
    }

    /// <summary>
    /// Takes back a message a turn of the conversation accepted and has not used yet.
    /// </summary>
    /// <param name="conversationId">The id of the session or interaction.</param>
    /// <param name="steerId">The id of the message.</param>
    /// <param name="cancellationToken">The cancellation token of the caller.</param>
    /// <returns><see langword="true"/> when the message was taken back, <see langword="false"/> when it is part of the
    /// conversation, and <see langword="null"/> when no turn that is running has it.</returns>
    public static async Task<bool?> WithdrawSteerAsync(string conversationId, string steerId, CancellationToken cancellationToken)
    {
        // Not only the caller's connection: a page that loaded again asks about the turn the page before it started.
        foreach (var run in GetRuns(conversationId))
        {
            if (run._steering is { } steering && await steering.WithdrawAsync(steerId).WaitAsync(cancellationToken) is { } isWithdrawn)
            {
                return isWithdrawn;
            }
        }

        return null;
    }

    /// <summary>
    /// Sets what takes the messages the user sends while the turn runs.
    /// </summary>
    /// <param name="steering">The steering of the turn.</param>
    public void SetSteering(TurnSteering steering)
    {
        _steering = steering;
    }

    /// <summary>
    /// Sets the conversation the turn runs in, once a new session has its id.
    /// </summary>
    /// <param name="conversationId">The id of the session or interaction.</param>
    public void SetConversation(string conversationId)
    {
        lock (_runsLock)
        {
            if (string.Equals(_conversationId, conversationId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Remove();

            if (string.IsNullOrEmpty(conversationId))
            {
                return;
            }

            if (!_runs.TryGetValue(conversationId, out var runs))
            {
                runs = [];
                _runs[conversationId] = runs;
            }

            runs.Add(this);
            _conversationId = conversationId;
        }
    }

    /// <summary>
    /// Checks whether the user stopped the turn. A dropped connection cancels the stream too, so this waits a moment for
    /// the connection to report that it dropped.
    /// </summary>
    /// <returns><see langword="true"/> when the user stopped the turn; <see langword="false"/> when it was not cancelled,
    /// or its connection dropped.</returns>
    public Task<bool> WasStoppedAsync()
    {
        return _streamToken.IsCancellationRequested
            ? _stopDecision.Task
            : Task.FromResult(false);
    }

    /// <summary>
    /// Ends the turn, and lets the turns that wait for it go on.
    /// </summary>
    public void Dispose()
    {
        _registration.Dispose();

        lock (_runsLock)
        {
            Remove();
        }

        _stopDecision.TrySetResult(false);
        _completion.TrySetResult();
    }

    private static ChatTurnRun[] GetRuns(string conversationId)
    {
        if (string.IsNullOrEmpty(conversationId))
        {
            return [];
        }

        lock (_runsLock)
        {
            return _runs.TryGetValue(conversationId, out var runs)
                ? [.. runs]
                : [];
        }
    }

    private void Remove()
    {
        if (_conversationId is null || !_runs.TryGetValue(_conversationId, out var runs))
        {
            return;
        }

        runs.Remove(this);

        if (runs.Count == 0)
        {
            _runs.Remove(_conversationId);
        }

        _conversationId = null;
    }

    private async Task DecideWhetherStoppedAsync()
    {
        if (!_connectionAborted.IsCancellationRequested)
        {
            await Task.Delay(AGUIRunCancellation.DisconnectGrace, _connectionAborted).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        _stopDecision.TrySetResult(!_connectionAborted.IsCancellationRequested);
    }
}
