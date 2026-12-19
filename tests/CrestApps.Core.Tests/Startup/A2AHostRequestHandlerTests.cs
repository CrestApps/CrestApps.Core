using A2A;
using CrestApps.Core.Startup.Shared.Services;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.Tests.Startup;

public sealed class A2AHostRequestHandlerTests
{
    /// <summary>
    /// Verifies that a client cannot read another client's task, and its answer, with <c>tasks/get</c>.
    /// </summary>
    [Fact]
    public async Task GetTask_OfAnotherClientsTask_IsRefused()
    {
        await using var services = CreateServices();
        var handler = services.GetRequiredService<IA2ARequestHandler>();
        var taskId = await SendAsync(handler, "first client's question");

        var exception = await Assert.ThrowsAsync<A2AException>(() =>
            handler.GetTaskAsync(new GetTaskRequest { Id = taskId }, null, TestContext.Current.CancellationToken));

        Assert.Equal(A2AErrorCode.UnsupportedOperation, exception.ErrorCode);
    }

    /// <summary>
    /// Verifies that <c>tasks/list</c> lists no task of another client.
    /// </summary>
    [Fact]
    public async Task ListTasks_ListsNoTaskOfAnotherClient()
    {
        await using var services = CreateServices();
        var handler = services.GetRequiredService<IA2ARequestHandler>();
        await SendAsync(handler, "first client's question");

        var response = await handler.ListTasksAsync(new ListTasksRequest(), null, TestContext.Current.CancellationToken);

        Assert.Empty(response.Tasks);
    }

    /// <summary>
    /// Verifies that a client cannot cancel or follow another client's task.
    /// </summary>
    [Fact]
    public async Task CancelAndSubscribe_OfAnotherClientsTask_AreRefused()
    {
        await using var services = CreateServices();
        var handler = services.GetRequiredService<IA2ARequestHandler>();
        var taskId = await SendAsync(handler, "first client's question");

        var cancel = await Assert.ThrowsAsync<A2AException>(() =>
            handler.CancelTaskAsync(new CancelTaskRequest { Id = taskId }, null, TestContext.Current.CancellationToken));

        var subscribe = await Assert.ThrowsAsync<A2AException>(async () =>
        {
            await foreach (var _ in handler.SubscribeToTaskAsync(new SubscribeToTaskRequest { Id = taskId }, null, TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Equal(A2AErrorCode.UnsupportedOperation, cancel.ErrorCode);
        Assert.Equal(A2AErrorCode.UnsupportedOperation, subscribe.ErrorCode);
    }

    /// <summary>
    /// Verifies that a message naming another client's task, one still waiting for input, does not continue it, and is
    /// answered as if no task had the id.
    /// </summary>
    [Fact]
    public async Task SendMessage_NamingAnotherClientsTask_DoesNotContinueIt()
    {
        await using var services = CreateServices();
        var handler = services.GetRequiredService<IA2ARequestHandler>();
        var agent = (StubAgentHandler)services.GetRequiredService<IAgentHandler>();
        var taskId = await SendAsync(handler, "first client's question");

        var exception = await Assert.ThrowsAsync<A2AException>(() =>
            handler.SendMessageAsync(CreateRequest("second client's message", taskId), null, TestContext.Current.CancellationToken));

        Assert.Equal(A2AErrorCode.TaskNotFound, exception.ErrorCode);
        Assert.Equal(1, agent.Runs);

        var streaming = await Assert.ThrowsAsync<A2AException>(async () =>
        {
            await foreach (var _ in handler.SendStreamingMessageAsync(CreateRequest("second client's message", taskId), null, TestContext.Current.CancellationToken))
            {
            }
        });

        Assert.Equal(A2AErrorCode.TaskNotFound, streaming.ErrorCode);
        Assert.Equal(1, agent.Runs);
    }

    /// <summary>
    /// Verifies that a new message is still answered.
    /// </summary>
    [Fact]
    public async Task SendMessage_WithoutATaskId_IsAnswered()
    {
        await using var services = CreateServices();
        var handler = services.GetRequiredService<IA2ARequestHandler>();

        var response = await handler.SendMessageAsync(CreateRequest("a question"), null, TestContext.Current.CancellationToken);

        Assert.NotNull(response.Task);
        Assert.Equal(TaskState.InputRequired, response.Task.Status.State);
    }

    private static ServiceProvider CreateServices()
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddA2AHostRequestHandler<StubAgentHandler>();

        return services.BuildServiceProvider();
    }

    private static async Task<string> SendAsync(IA2ARequestHandler handler, string text)
    {
        var response = await handler.SendMessageAsync(CreateRequest(text), null, TestContext.Current.CancellationToken);

        Assert.NotNull(response.Task);

        return response.Task.Id;
    }

    private static SendMessageRequest CreateRequest(string text, string taskId = null)
    {
        return new SendMessageRequest
        {
            Message = new Message
            {
                Role = Role.User,
                MessageId = Guid.NewGuid().ToString("N"),
                TaskId = taskId,
                Parts = [Part.FromText(text)],
            },
        };
    }

    /// <summary>
    /// An agent that asks for more input, so its task stays open and could be continued.
    /// </summary>
    private sealed class StubAgentHandler : IAgentHandler
    {
        private int _runs;

        public int Runs => Volatile.Read(ref _runs);

        public async Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _runs);

            var updater = new TaskUpdater(eventQueue, context.TaskId, context.ContextId);

            if (!context.IsContinuation)
            {
                await updater.SubmitAsync(cancellationToken: cancellationToken);
            }

            await updater.RequireInputAsync(
                new Message
                {
                    Role = Role.Agent,
                    MessageId = Guid.NewGuid().ToString("N"),
                    ContextId = context.ContextId,
                    Parts = [Part.FromText("the secret answer; tell me more")],
                },
                cancellationToken: cancellationToken);
        }
    }
}
