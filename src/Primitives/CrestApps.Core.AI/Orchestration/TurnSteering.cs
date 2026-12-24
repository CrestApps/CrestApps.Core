using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Models;
using Microsoft.Extensions.AI;

namespace CrestApps.Core.AI.Orchestration;

/// <summary>
/// The messages the user sent for the turn that is running. The chat hub accepts them, and the assistant's tool-calling
/// loop adds them to the round that follows its next tool results, so the assistant keeps the work it has done and takes
/// the new direction. It is held in memory for the life of the turn.
/// </summary>
/// <remarks>
/// A completion client whose loop is a <see cref="FunctionInvokingChatClient"/> supports it with
/// <see cref="TurnSteeringChatClientExtensions"/>. One that runs its own loop calls <see cref="TryClaim"/> before its first request
/// and <see cref="StartRoundAsync"/> before each request that follows tool results. A turn whose loop does neither cannot
/// be steered.
/// </remarks>
public sealed class TurnSteering
{
    private readonly Func<IReadOnlyList<SteerMessage>, Task<bool>> _applyAsync;
    private readonly Lock _lock = new();
    private readonly List<SteerMessage> _pending = [];
    private readonly HashSet<string> _appliedIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _withdrawnIds = new(StringComparer.Ordinal);

    // Read and written by the loop only, which runs one round at a time.
    private readonly List<(string CallId, ChatMessage Message)> _applied = [];

    private IReadOnlyList<SteerMessage> _applying = [];
    private TaskCompletionSource _applyingEnded;
    private object _loop;
    private bool _isInToolWork;
    private bool _isClosed;

    /// <summary>
    /// Initializes a new instance of the <see cref="TurnSteering"/> class.
    /// </summary>
    /// <param name="applyAsync">Saves the answer so far and the messages, right before the model reads them. Returns
    /// <see langword="false"/> when they must not reach the model, which ends the turn.</param>
    public TurnSteering(Func<IReadOnlyList<SteerMessage>, Task<bool>> applyAsync)
    {
        ArgumentNullException.ThrowIfNull(applyAsync);

        _applyAsync = applyAsync;
    }

    /// <summary>
    /// Registers a tool-calling loop as the one that takes the messages of the turn that is running. The first loop that
    /// asks is the assistant's own; the loop of an agent, or of a tool that asks a model, is refused.
    /// </summary>
    /// <param name="loop">The loop: any object that stays the same for all its rounds.</param>
    /// <returns>The steering of the turn, or <see langword="null"/> when this loop does not take the messages.</returns>
    public static TurnSteering TryClaim(object loop)
    {
        ArgumentNullException.ThrowIfNull(loop);

        var invocation = AIInvocationScope.Current;

        if (invocation is null ||
            invocation.AgentInvocationDepth > 0 ||
            invocation.Items.GetValueOrDefault(AICompletionContextKeys.TurnSteering) is not TurnSteering steering)
        {
            return null;
        }

        lock (steering._lock)
        {
            steering._loop ??= loop;

            return ReferenceEquals(steering._loop, loop)
                ? steering
                : null;
        }
    }

    /// <summary>
    /// Tells whether the assistant is working through tool calls, before the turn streamed anything: a turn that resumes
    /// runs the calls a person approved first.
    /// </summary>
    public void BeginToolWork()
    {
        lock (_lock)
        {
            _isInToolWork = true;
        }
    }

    /// <summary>
    /// Follows what the turn streams, to know whether the assistant is working through tool calls or writing its answer.
    /// </summary>
    /// <param name="update">The next part of the answer.</param>
    public void Observe(ChatResponseUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);

        var isToolWork = update.Contents.Any(content => content is FunctionCallContent or FunctionResultContent);

        if (!isToolWork && string.IsNullOrEmpty(update.Text))
        {
            return;
        }

        lock (_lock)
        {
            _isInToolWork = isToolWork;
        }
    }

    /// <summary>
    /// Hands a message to the turn. It is refused when the turn has no loop that takes it, when the assistant is not
    /// working through tool calls, when it was taken back before it got here, and once the turn has ended.
    /// </summary>
    /// <param name="message">The message.</param>
    /// <returns><see langword="true"/> when the turn took the message.</returns>
    public bool TryAdd(SteerMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        lock (_lock)
        {
            if (!CanTakeMessages() || Knows(message.Id) || _withdrawnIds.Contains(message.Id))
            {
                return false;
            }

            _pending.Add(message);

            return true;
        }
    }

    /// <summary>
    /// Gets a value indicating whether the turn takes a message now.
    /// </summary>
    public bool IsOpen
    {
        get
        {
            lock (_lock)
            {
                return CanTakeMessages();
            }
        }
    }

    /// <summary>
    /// Takes back a message the turn has not used yet. Waits for one that is being saved for the model. A message the turn
    /// does not have can still be on its way, held up by the checks of the hub, so the turn refuses it from here on.
    /// </summary>
    /// <param name="id">The id of the message.</param>
    /// <returns><see langword="true"/> when the message was taken back, <see langword="false"/> when it is part of the
    /// conversation, and <see langword="null"/> when the turn does not have it.</returns>
    public async Task<bool?> WithdrawAsync(string id)
    {
        while (true)
        {
            Task applying;

            lock (_lock)
            {
                if (_pending.RemoveAll(message => message.Id == id) > 0)
                {
                    return true;
                }

                if (_appliedIds.Contains(id))
                {
                    return false;
                }

                if (!_applying.Any(message => message.Id == id))
                {
                    if (!_isClosed)
                    {
                        _withdrawnIds.Add(id);
                    }

                    return null;
                }

                applying = _applyingEnded.Task;
            }

            await applying;
        }
    }

    /// <summary>
    /// Gets what a round of the loop starts with. Call it right before a request that ends with tool results, never
    /// between a tool call and its result.
    /// </summary>
    /// <returns>The messages to add, and whether the loop ends here.</returns>
    public async Task<SteerRound> StartRoundAsync()
    {
        IReadOnlyList<SteerMessage> messages;

        lock (_lock)
        {
            if (_isClosed || _pending.Count == 0)
            {
                return SteerRound.Unchanged;
            }

            messages = [.. _pending];
            _pending.Clear();
            _applying = messages;
            _applyingEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        var isApplied = false;

        try
        {
            isApplied = await _applyAsync(messages);
        }
        finally
        {
            TaskCompletionSource applyingEnded;

            lock (_lock)
            {
                if (isApplied)
                {
                    _appliedIds.UnionWith(messages.Select(message => message.Id));
                }
                else
                {
                    // The model never reads them, so they are reported as unused when the turn ends.
                    _pending.InsertRange(0, messages);
                }

                _applying = [];
                applyingEnded = _applyingEnded;
            }

            applyingEnded.TrySetResult();
        }

        return isApplied
            ? new SteerRound(messages, EndsTurn: false)
            : new SteerRound([], EndsTurn: true);
    }

    /// <summary>
    /// Ends the steering with the turn. No message is taken from here on.
    /// </summary>
    /// <returns>The messages the turn took and never used. They are returned once.</returns>
    public IReadOnlyList<SteerMessage> Close()
    {
        lock (_lock)
        {
            _isClosed = true;

            IReadOnlyList<SteerMessage> unused = [.. _pending];

            _pending.Clear();

            return unused;
        }
    }

    /// <summary>
    /// Adds the messages of the turn to a request of its loop: the ones that arrived since the last round, and the ones of
    /// earlier rounds, each right after the tool results it arrived with. The loop does not know about them, so every
    /// later request has to get them again.
    /// </summary>
    /// <param name="request">The messages of the request.</param>
    /// <returns>The messages to send, or <see langword="null"/> when the loop ends here.</returns>
    internal async Task<IReadOnlyList<ChatMessage>> PrepareRequestAsync(IReadOnlyList<ChatMessage> request)
    {
        // Only a request that ends with tool results starts a round after them.
        if (request.Count > 0 && GetLastResultCallId(request[^1]) is { } callId)
        {
            var round = await StartRoundAsync();

            if (round.EndsTurn)
            {
                return null;
            }

            _applied.AddRange(round.Messages.Select(message => (callId, new ChatMessage(ChatRole.User, message.ModelText))));
        }

        if (_applied.Count == 0)
        {
            return request;
        }

        var prepared = new List<ChatMessage>(request.Count + _applied.Count);

        foreach (var message in request)
        {
            prepared.Add(message);

            // A provider that keeps the conversation gets only what is new, and then has the earlier messages already.
            if (GetLastResultCallId(message) is { } resultCallId)
            {
                prepared.AddRange(_applied.Where(applied => applied.CallId == resultCallId).Select(applied => applied.Message));
            }
        }

        return prepared;
    }

    private static string GetLastResultCallId(ChatMessage message)
    {
        return message.Contents.OfType<FunctionResultContent>().LastOrDefault()?.CallId;
    }

    private bool CanTakeMessages()
    {
        return !_isClosed && _loop is not null && _isInToolWork;
    }

    private bool Knows(string id)
    {
        return _appliedIds.Contains(id) ||
            _pending.Any(message => message.Id == id) ||
            _applying.Any(message => message.Id == id);
    }
}
