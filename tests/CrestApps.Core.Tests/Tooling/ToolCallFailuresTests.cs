using CrestApps.Core.AI.A2A.Services;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.AI.Tooling.Instances;
using CrestApps.Core.AI.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.Tests.Tooling;

/// <summary>
/// Checks that the results of tool calls that failed are marked, whatever made the call fail, and that the rest are not.
/// </summary>
public sealed class ToolCallFailuresTests
{
    /// <summary>
    /// Verifies the chat's tool-calling loop marks each call that failed and leaves the one that worked alone.
    /// </summary>
    /// <param name="streaming">Whether the response is streamed.</param>
    /// <param name="textResults">Whether the client hands the results to the model as text.</param>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task UseToolInvocation_MarksTheResultsOfTheCallsThatFailed(bool streaming, bool textResults)
    {
        // Arrange
        AITool[] tools =
        [
            AIFunctionFactory.Create(() => "done", "works"),
            AIFunctionFactory.Create(() => Refuse(), "refuses"),
            AIFunctionFactory.Create(string () => throw new InvalidOperationException("Broken."), "throws"),
        ];

        // Act
        var results = await CallToolsAsync(tools, ["works", "refuses", "throws", "missing"], streaming, textResults);

        // Assert
        Assert.False(ToolCallFailures.IsFailure(results["works"]));
        Assert.True(ToolCallFailures.IsFailure(results["refuses"]));
        Assert.True(ToolCallFailures.IsFailure(results["throws"]));
        Assert.True(ToolCallFailures.IsFailure(results["missing"]));

        // What the model reads does not change, and only a tool that threw has an exception: the loop counts those.
        Assert.Equal("done", results["works"].Result?.ToString());
        Assert.Equal("The tool was not run.", results["refuses"].Result?.ToString());
        Assert.Contains("\"missing\" not found", results["missing"].Result?.ToString(), StringComparison.Ordinal);
        Assert.Null(results["refuses"].Exception);
        Assert.Null(results["missing"].Exception);
    }

    /// <summary>
    /// Verifies a result counts as a failure when it is marked or its tool threw, and only then.
    /// </summary>
    [Fact]
    public void IsFailure_ReadsTheMarkAndTheException()
    {
        Assert.False(ToolCallFailures.IsFailure(new FunctionResultContent("c1", "Error: this is only text.")));
        Assert.True(ToolCallFailures.IsFailure(ToolCallFailures.Mark(new FunctionResultContent("c1", "Refused."))));
        Assert.True(ToolCallFailures.IsFailure(new FunctionResultContent("c1", "Error.") { Exception = new InvalidOperationException() }));
    }

    /// <summary>
    /// Verifies the built-in tools that answer the model with an error of their own report the failure.
    /// </summary>
    /// <param name="toolName">The name of the tool.</param>
    [Theory]
    [InlineData("http_api")]
    [InlineData("image")]
    [InlineData("agent")]
    [InlineData("remote_agent")]
    public async Task BuiltInTools_ReportTheErrorsTheyAnswerWith(string toolName)
    {
        // Arrange
        AIFunction tool = toolName switch
        {
            "http_api" => new HttpApiRequestToolFunction(toolName, "Calls an API.", new HttpApiRequestToolSettings()),
            "image" => new GenerateImageTool(),
            "agent" => new AgentProxyTool(toolName, "Answers."),
            _ => new A2AAgentProxyTool(toolName, "Answers.", "https://agent.example", "connection", toolName),
        };
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();

        // Act: the call has no arguments, and the HTTP API tool has no address.
        var outcome = await AIToolInvocation.InvokeWithOutcomeAsync(tool, new AIFunctionArguments { Services = services }, "local", TestContext.Current.CancellationToken);

        // Assert
        Assert.True(outcome.Failed);
        Assert.False(string.IsNullOrEmpty(outcome.Result?.ToString()));
    }

    private static string Refuse()
    {
        AIToolInvocation.ReportFailure();

        return "The tool was not run.";
    }

    private static async Task<Dictionary<string, FunctionResultContent>> CallToolsAsync(AITool[] tools, string[] calls, bool streaming, bool textResults)
    {
        using var client = new ChatClientBuilder(new CallsToolsOnceChatClient(calls))
            .UseToolInvocation(configure: textResults ? invocation => invocation.UseTextToolResults() : null)
            .Build(new ServiceCollection().BuildServiceProvider());
        var options = new ChatOptions { Tools = tools };
        IEnumerable<AIContent> contents;

        if (streaming)
        {
            contents = (await client.GetStreamingResponseAsync("Call the tools.", options, TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken))
                .SelectMany(update => update.Contents);
        }
        else
        {
            contents = (await client.GetResponseAsync("Call the tools.", options, TestContext.Current.CancellationToken)).Messages
                .SelectMany(message => message.Contents);
        }

        // Each call has the name of its tool as its id.
        return contents.OfType<FunctionResultContent>().ToDictionary(result => result.CallId);
    }

    /// <summary>
    /// Stands in for a model that calls tools once and then answers.
    /// </summary>
    private sealed class CallsToolsOnceChatClient : IChatClient
    {
        private readonly string[] _calls;

        /// <summary>
        /// Initializes a new instance of the <see cref="CallsToolsOnceChatClient"/> class.
        /// </summary>
        /// <param name="calls">The names of the tools to call.</param>
        public CallsToolsOnceChatClient(string[] calls)
        {
            _calls = calls;
        }

        /// <inheritdoc />
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions options = null, CancellationToken cancellationToken = default)
        {
            var hasResults = messages.Any(message => message.Role == ChatRole.Tool);

            return Task.FromResult(new ChatResponse(hasResults
                ? new ChatMessage(ChatRole.Assistant, "Finished.")
                : new ChatMessage(ChatRole.Assistant, [.. _calls.Select(name => (AIContent)new FunctionCallContent(name, name))])));
        }

        /// <inheritdoc />
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken);

            foreach (var update in response.ToChatResponseUpdates())
            {
                yield return update;
            }
        }

        /// <inheritdoc />
        public object GetService(Type serviceType, object serviceKey = null)
        {
            return null;
        }

        /// <inheritdoc />
        public void Dispose()
        {
        }
    }
}
