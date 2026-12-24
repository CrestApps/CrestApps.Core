using CrestApps.Core.AI.Chat.AGUI;
using CrestApps.Core.AI.Orchestration;

namespace CrestApps.Core.AI.Chat.Hubs;

/// <summary>
/// A turn that is running in this process for a chat session or a chat interaction. It knows whether the user stopped
/// it, and lets the next turn of the same conversation wait until a stopped turn has saved what it had. A turn that goes
/// on after its page was gone can be found, kept going and stopped from the page that took over.
/// </summary>
internal sealed class ChatTurnRun : IDisposable
{
    // The longest a new turn waits for one that was cancelled. It covers the check of the stopped answer, which can call a
    // guardrail model; after that the new turn goes on without what the stopped one had. A turn whose answer is complete
    // is waited for longer: see CompleteAnswer.
    private static readonly TimeSpan _maxWaitForStopped = TimeSpan.FromSeconds(20);

    // How often a waiting turn keeps the one before it going. A run goes on for longer than that.
    private static readonly TimeSpan _keepGoingInterval = TimeSpan.FromSeconds(30);

    // The runs by conversation. A conversation can have several: one for each tab the user chats in. Ignoring case, like
    // the session lookup.
    private static readonly Dictionary<string, List<ChatTurnRun>> _runs = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lock _runsLock = new();

    private readonly string _connectionId;
    private readonly CancellationToken _streamToken;
    private readonly CancellationToken _connectionAborted;
    private readonly AGUIRunCancellation _cancellation;
    private readonly CancellationTokenRegistration _registration;
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private string _conversationId;
    private volatile TurnSteering _steering;
    private volatile bool _isAnswerComplete;
    private volatile bool _isAnswerOver;
    private volatile bool _isStreamStopped;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChatTurnRun"/> class.
    /// </summary>
    /// <param name="conversationId">The id of the session or interaction, or <see langword="null"/> when the turn is the
    /// first of a new session.</param>
    /// <param name="connectionId">The connection the turn streams to.</param>
    /// <param name="streamToken">The token of the turn's stream, cancelled by a stop and by a dropped connection.</param>
    /// <param name="connectionAborted">The token cancelled when the connection drops.</param>
    /// <param name="cancellation">The cancellation of a turn that goes on for a while after its connection dropped, or
    /// <see langword="null"/> when the turn ends with its connection.</param>
    public ChatTurnRun(
        string conversationId,
        string connectionId,
        CancellationToken streamToken,
        CancellationToken connectionAborted,
        AGUIRunCancellation cancellation = null)
    {
        _connectionId = connectionId;
        _streamToken = streamToken;
        _connectionAborted = connectionAborted;
        _cancellation = cancellation;
        SetConversation(conversationId);
        _registration = streamToken.Register(() => _isStreamStopped = IsStopping);
    }

    /// <summary>
    /// Gets a value indicating whether the stream was cancelled and the connection is still there, which is how a stop
    /// arrives.
    /// </summary>
    private bool IsStopping => _streamToken.IsCancellationRequested && !_connectionAborted.IsCancellationRequested;

    /// <summary>
    /// Gets a value indicating whether the turn was stopped, so what it had is to be saved: by the user, or because its
    /// page was gone for too long. For a turn that ends with its connection, a dropped connection is no stop.
    /// </summary>
    public bool WasStopped => _cancellation?.Token.IsCancellationRequested ?? (_isStreamStopped || IsStopping);

    /// <summary>
    /// Gets a value indicating whether the turn goes on although its connection dropped.
    /// </summary>
    public bool HasLostPage => _cancellation?.ConnectionLost == true;

    /// <summary>
    /// Waits for the earlier turns of a conversation that the next turn has to know: the ones the user stopped, until they
    /// saved what they had, and the ones that go on after their page was gone, until they ended. A turn that streams to an
    /// open page is not waited for, and neither is one that ends with its connection and lost it. While the page of the
    /// next turn is open, the turns it waits for are not cut off.
    /// </summary>
    /// <param name="conversationId">The id of the session or interaction.</param>
    /// <param name="next">The turn that waits, or <see langword="null"/>. Only the turns before it are waited for, so two
    /// turns never wait for each other.</param>
    /// <param name="timeProvider">The clock that limits the wait for a cancelled turn.</param>
    /// <param name="cancellationToken">The cancellation token of the caller.</param>
    /// <returns>A task that completes when the turns ended, or took too long to end once they were cancelled.</returns>
    public static async Task WaitForEarlierAsync(string conversationId, ChatTurnRun next, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        foreach (var run in GetRuns(conversationId).TakeWhile(run => run != next))
        {
            if (!run.WasStopped && !run.HasLostPage)
            {
                continue;
            }

            using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await using var limit = timeProvider.CreateTimer(_ => giveUp.Cancel(), state: null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            using var cancelled = (run._cancellation?.Token ?? run._streamToken).Register(() => limit.Change(_maxWaitForStopped, Timeout.InfiniteTimeSpan));

            try
            {
                while (!run._completion.Task.IsCompleted)
                {
                    if (next is { HasLostPage: false } && run.HasLostPage)
                    {
                        run._cancellation.KeepGoing();
                    }

                    await Task.WhenAny(run._completion.Task, Task.Delay(_keepGoingInterval, giveUp.Token));
                    giveUp.Token.ThrowIfCancellationRequested();
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The cancelled turn takes too long to end. With a complete answer it still changes the conversation, and what
                // the next turn loaded before that would be saved over it.
                if (run._isAnswerComplete)
                {
                    await run._completion.Task.WaitAsync(cancellationToken);
                }
            }
        }
    }

    /// <summary>
    /// Finds out whether an answer of the conversation goes on although its page is gone. It says nothing about who may
    /// know that.
    /// </summary>
    /// <param name="conversationId">The id of the session or interaction.</param>
    /// <returns><see langword="true"/> when such an answer is being written; otherwise, <see langword="false"/>.</returns>
    public static bool HasLeftAnswer(string conversationId)
    {
        return GetLeftRuns(conversationId).Length > 0;
    }

    /// <summary>
    /// Finds out whether an answer of the conversation goes on although its page is gone, and keeps it going, because a
    /// page that shows the conversation asks.
    /// </summary>
    /// <param name="conversationId">The id of the session or interaction.</param>
    /// <returns><see langword="true"/> when such an answer is being written; otherwise, <see langword="false"/>.</returns>
    public static bool KeepLeftAnswersGoing(string conversationId)
    {
        var runs = GetLeftRuns(conversationId);

        foreach (var run in runs)
        {
            run._cancellation.KeepGoing();
        }

        return runs.Length > 0;
    }

    /// <summary>
    /// Stops the answers of the conversation that go on although their page is gone.
    /// </summary>
    /// <param name="conversationId">The id of the session or interaction.</param>
    public static void StopLeftAnswers(string conversationId)
    {
        foreach (var run in GetLeftRuns(conversationId))
        {
            run._cancellation.Stop();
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
    /// Says that the answer is complete, and only the work that follows an answer is left, such as the data extraction. A
    /// stop does not end that work, and it changes the conversation, so the next turn waits until it is done.
    /// </summary>
    public void CompleteAnswer()
    {
        _isAnswerComplete = true;
    }

    /// <summary>
    /// Says that the answer is saved, or failed. A page that asks from here on is told that none is being written, so it is
    /// called before the pages are told that the answer ended: one that still found it is told afterwards.
    /// </summary>
    public void EndAnswer()
    {
        _isAnswerOver = true;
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

    private static ChatTurnRun[] GetLeftRuns(string conversationId)
    {
        return GetRuns(conversationId)
            .Where(run => run.HasLostPage && !run._isAnswerOver)
            .ToArray();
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
}
