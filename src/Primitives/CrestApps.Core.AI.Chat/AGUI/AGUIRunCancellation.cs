namespace CrestApps.Core.AI.Chat.AGUI;

/// <summary>
/// The cancellation of an AG-UI run, or of an answer in Chat Interactions. A stop the user asks for ends the run at once;
/// a dropped connection (the page closed, was reloaded or opened another page) lets the run go on for a while, so its
/// answer is still saved. A page that took over keeps it going for as long as it shows the chat.
/// </summary>
internal sealed class AGUIRunCancellation : IDisposable
{
    /// <summary>
    /// How long to wait, after the stream was cancelled, for the connection to report that it dropped. SignalR cancels
    /// both, in no fixed order.
    /// </summary>
    public static readonly TimeSpan DisconnectGrace = TimeSpan.FromMilliseconds(250);

    // How long a run goes on, at least, after a page last asked about it. A page asks every ten seconds, or about once a
    // minute when its tab is in the background.
    private static readonly TimeSpan _watchedRunTimeout = TimeSpan.FromSeconds(90);

    private readonly CancellationTokenSource _source = new();
    private readonly CancellationTokenRegistration _registration;
    private readonly TimeSpan _disconnectedRunTimeout;
    private readonly CancellationToken _connectionAborted;

    /// <summary>
    /// Initializes a new instance of the <see cref="AGUIRunCancellation"/> class for a run with no connection: the
    /// run ends when <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    /// <param name="cancellationToken">The token that ends the run.</param>
    public AGUIRunCancellation(CancellationToken cancellationToken)
    {
        Token = _source.Token;
        _registration = cancellationToken.Register(static state => ((CancellationTokenSource)state).Cancel(), _source);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AGUIRunCancellation"/> class for a run on a connection.
    /// </summary>
    /// <param name="disconnectedRunTimeout">How long the run goes on after the connection dropped.</param>
    /// <param name="streamToken">The token of the stream, cancelled by a stop and by a dropped connection.</param>
    /// <param name="connectionAborted">The token cancelled when the connection drops.</param>
    public AGUIRunCancellation(
        TimeSpan disconnectedRunTimeout,
        CancellationToken streamToken,
        CancellationToken connectionAborted)
    {
        Token = _source.Token;
        _disconnectedRunTimeout = disconnectedRunTimeout;
        _connectionAborted = connectionAborted;
        _registration = streamToken.Register(() => _ = OnStreamCancelledAsync());
    }

    /// <summary>
    /// Gets the token of the run. It can still be read once the run has ended.
    /// </summary>
    public CancellationToken Token { get; }

    /// <summary>
    /// Gets a value indicating whether the connection the run started on has dropped.
    /// </summary>
    public bool ConnectionLost => _connectionAborted.IsCancellationRequested;

    /// <summary>
    /// Ends the run at once, for a user who stops it from the page that took over.
    /// </summary>
    public void Stop()
    {
        try
        {
            // The run saves what it had. That work is not done on the caller's time.
            _ = _source.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // The run ended already.
        }
    }

    /// <summary>
    /// Gives a run whose connection dropped more time, because a page shows its chat again.
    /// </summary>
    public void KeepGoing()
    {
        if (_disconnectedRunTimeout <= TimeSpan.Zero)
        {
            return;
        }

        EndAfter(_disconnectedRunTimeout > _watchedRunTimeout ? _disconnectedRunTimeout : _watchedRunTimeout);
    }

    /// <summary>
    /// Releases the registration and the token source.
    /// </summary>
    public void Dispose()
    {
        _registration.Dispose();
        _source.Dispose();
    }

    private async Task OnStreamCancelledAsync()
    {
        try
        {
            if (!ConnectionLost)
            {
                await Task.Delay(DisconnectGrace, _connectionAborted);
            }
        }
        catch (OperationCanceledException)
        {
            // The connection dropped while waiting.
        }

        if (ConnectionLost && _disconnectedRunTimeout > TimeSpan.Zero)
        {
            EndAfter(_disconnectedRunTimeout);

            return;
        }

        try
        {
            _source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The run ended already.
        }
    }

    private void EndAfter(TimeSpan timeout)
    {
        try
        {
            _source.CancelAfter(timeout);
        }
        catch (ObjectDisposedException)
        {
            // The run ended already.
        }
    }
}
