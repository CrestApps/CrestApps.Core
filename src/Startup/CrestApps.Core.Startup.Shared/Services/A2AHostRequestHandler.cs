using A2A;

namespace CrestApps.Core.Startup.Shared.Services;

/// <summary>
/// The A2A request handler of the sample A2A hosts. It hands new messages to the SDK's <see cref="A2AServer"/> and
/// refuses every method that reads, lists, cancels, follows or continues a task by its id.
/// </summary>
/// <remarks>
/// <para>
/// The <see cref="A2AServer"/> keeps every task in one store and serves <c>tasks/get</c>, <c>tasks/list</c>,
/// <c>tasks/cancel</c> and <c>tasks/subscribe</c> from it without asking who created the task. Served as they are, they
/// would let any client read, list or cancel the tasks of every other client, answers of agents it may not call
/// included, and a message naming another client's task id would continue that task. The hosts answer each message in
/// one task that ends with the answer, so none of these methods is needed: they are refused, as the Orchard Core A2A
/// host refuses them, and <c>tasks/list</c> lists no task.
/// </para>
/// <para>
/// A message that names a task id is answered as if no task had that id, whether one does or not, so a client cannot
/// learn the ids of other clients' tasks either.
/// </para>
/// </remarks>
public sealed class A2AHostRequestHandler : IA2ARequestHandler, IAsyncDisposable
{
    private readonly IA2ARequestHandler _inner;

    /// <summary>
    /// Initializes a new instance of the <see cref="A2AHostRequestHandler"/> class.
    /// </summary>
    /// <param name="inner">The handler that answers new messages, usually an <see cref="A2AServer"/>.</param>
    public A2AHostRequestHandler(IA2ARequestHandler inner)
    {
        ArgumentNullException.ThrowIfNull(inner);

        _inner = inner;
    }

    /// <inheritdoc/>
    public Task<SendMessageResponse> SendMessageAsync(SendMessageRequest request, A2ARequestContext requestContext, CancellationToken cancellationToken = default)
    {
        EnsureStartsANewTask(request);

        return _inner.SendMessageAsync(request, requestContext, cancellationToken);
    }

    /// <inheritdoc/>
    public IAsyncEnumerable<StreamResponse> SendStreamingMessageAsync(SendMessageRequest request, A2ARequestContext requestContext, CancellationToken cancellationToken = default)
    {
        EnsureStartsANewTask(request);

        return _inner.SendStreamingMessageAsync(request, requestContext, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<AgentTask> GetTaskAsync(GetTaskRequest request, A2ARequestContext requestContext, CancellationToken cancellationToken = default)
        => throw new A2AException("Task retrieval is not supported by this A2A host.", A2AErrorCode.UnsupportedOperation);

    /// <inheritdoc/>
    public Task<ListTasksResponse> ListTasksAsync(ListTasksRequest request, A2ARequestContext requestContext, CancellationToken cancellationToken = default)
        => Task.FromResult(new ListTasksResponse
        {
            Tasks = [],
        });

    /// <inheritdoc/>
    public Task<AgentTask> CancelTaskAsync(CancelTaskRequest request, A2ARequestContext requestContext, CancellationToken cancellationToken = default)
        => throw new A2AException("Task cancellation is not supported by this A2A host.", A2AErrorCode.UnsupportedOperation);

    /// <inheritdoc/>
    public IAsyncEnumerable<StreamResponse> SubscribeToTaskAsync(SubscribeToTaskRequest request, A2ARequestContext requestContext, CancellationToken cancellationToken = default)
        => throw new A2AException("Task subscription is not supported by this A2A host.", A2AErrorCode.UnsupportedOperation);

    /// <inheritdoc/>
    public Task<TaskPushNotificationConfig> CreateTaskPushNotificationConfigAsync(TaskPushNotificationConfig config, A2ARequestContext requestContext, CancellationToken cancellationToken = default)
        => throw new A2AException("Push notifications are not supported by this A2A host.", A2AErrorCode.PushNotificationNotSupported);

    /// <inheritdoc/>
    public Task<TaskPushNotificationConfig> GetTaskPushNotificationConfigAsync(GetTaskPushNotificationConfigRequest request, A2ARequestContext requestContext, CancellationToken cancellationToken = default)
        => throw new A2AException("Push notifications are not supported by this A2A host.", A2AErrorCode.PushNotificationNotSupported);

    /// <inheritdoc/>
    public Task<ListTaskPushNotificationConfigsResponse> ListTaskPushNotificationConfigsAsync(ListTaskPushNotificationConfigsRequest request, A2ARequestContext requestContext, CancellationToken cancellationToken = default)
        => throw new A2AException("Push notifications are not supported by this A2A host.", A2AErrorCode.PushNotificationNotSupported);

    /// <inheritdoc/>
    public Task DeleteTaskPushNotificationConfigAsync(DeleteTaskPushNotificationConfigRequest request, A2ARequestContext requestContext, CancellationToken cancellationToken = default)
        => throw new A2AException("Push notifications are not supported by this A2A host.", A2AErrorCode.PushNotificationNotSupported);

    /// <inheritdoc/>
    public Task<AgentCard> GetExtendedAgentCardAsync(GetExtendedAgentCardRequest request, A2ARequestContext requestContext, CancellationToken cancellationToken = default)
        => _inner.GetExtendedAgentCardAsync(request, requestContext, cancellationToken);

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        return _inner is IAsyncDisposable disposable
            ? disposable.DisposeAsync()
            : ValueTask.CompletedTask;
    }

    private static void EnsureStartsANewTask(SendMessageRequest request)
    {
        // A message that names a task would continue it, whoever created it: it is answered as if no task had the id.
        if (request?.Message?.TaskId is { } taskId)
        {
            throw new A2AException($"Task '{taskId}' not found.", A2AErrorCode.TaskNotFound);
        }
    }
}
