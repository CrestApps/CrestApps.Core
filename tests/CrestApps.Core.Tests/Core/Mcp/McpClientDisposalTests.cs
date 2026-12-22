using System.IO.Pipelines;
using System.Text.Json;
using System.Threading.Channels;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Functions;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Mcp.Services;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Services;
using CrestApps.Core.Tests.Tooling;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Moq;
using SdkServerOptions = ModelContextProtocol.Server.McpServerOptions;

namespace CrestApps.Core.Tests.Core.Mcp;

/// <summary>
/// The client of a remote tool call, or of a server listing, is closed when the work is finished, however it ends.
/// Otherwise every call leaves an HTTP session open or a local process running.
/// </summary>
public sealed class McpClientDisposalTests
{
    private const string ConnectionId = "conn-1";

    /// <summary>
    /// Verifies that a remote tool's client is closed after its call, and that the result is still complete.
    /// </summary>
    [Fact]
    public async Task ARemoteTool_ClosesItsClient_AndReturnsItsResult()
    {
        await using var server = new InProcessServer();

        var result = await InvokeToolAsync(server, TestContext.Current.CancellationToken);

        Assert.Contains("Account found.", result, StringComparison.Ordinal);
        await server.WaitUntilClosedAsync();
    }

    /// <summary>
    /// Verifies that the client is closed when the call fails.
    /// </summary>
    [Fact]
    public async Task ARemoteToolThatFails_ClosesItsClient()
    {
        await using var server = new InProcessServer(failingMethod: "tools/call");

        var result = await InvokeToolAsync(server, TestContext.Current.CancellationToken);

        Assert.Contains("Error invoking MCP tool", result, StringComparison.Ordinal);
        await server.WaitUntilClosedAsync();
    }

    /// <summary>
    /// Verifies that the client is closed when the call is stopped while the server still works on it.
    /// </summary>
    [Fact]
    public async Task ARemoteToolThatIsStopped_ClosesItsClient()
    {
        await using var server = new InProcessServer(waitForever: true);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var call = InvokeToolAsync(server, stopping.Token);
        await server.ToolStarted.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await stopping.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        await server.WaitUntilClosedAsync();
    }

    /// <summary>
    /// Verifies that <c>mcp_invoke</c> closes its client, and that the content is still complete.
    /// </summary>
    [Fact]
    public async Task McpInvoke_ClosesItsClient_AndReturnsItsContent()
    {
        await using var server = new InProcessServer();
        await using var services = CreateServices(server);
        var arguments = new AIFunctionArguments
        {
            Services = services,
            ["clientId"] = ConnectionId,
            ["type"] = "prompt",
            ["id"] = "summary",
        };
        arguments.SetOfferedCompletionContext(new AICompletionContext { McpConnectionIds = [ConnectionId] });

        var result = (await new McpInvokeFunction().InvokeAsync(arguments, TestContext.Current.CancellationToken))?.ToString();

        Assert.Contains("Summarize the account.", result, StringComparison.Ordinal);
        await server.WaitUntilClosedAsync();
    }

    /// <summary>
    /// Verifies that a call the remote server answers with an error is recorded as failed, and reported to whoever
    /// tracks the call.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task McpInvoke_RecordsWhatTheServerAnswered(bool answersWithAnError)
    {
        // Arrange
        await using var server = new InProcessServer(answersWithAnError: answersWithAnError);
        var sink = new RecordingAIToolAuditSink();
        await using var services = CreateServices(server, sink);
        var offered = new AICompletionContext { McpConnectionIds = [ConnectionId] };
        var approvals = new AIToolApprovalSettings();
        approvals.Kinds[nameof(AIToolKind.External)] = new ToolApprovalRule { Mode = ToolApprovalMode.Never };
        offered.SetToolApprovalPolicy(ToolApprovalPolicy.FromSettings(approvals));
        var arguments = new AIFunctionArguments
        {
            Services = services,
            ["clientId"] = ConnectionId,
            ["type"] = "tool",
            ["id"] = "lookup_account",
        };
        arguments.SetOfferedCompletionContext(offered);

        // Act
        var (result, failed, _) = await AIToolInvocation.InvokeTrackingFailureAsync(() => new McpInvokeFunction().InvokeAsync(arguments, TestContext.Current.CancellationToken));

        // Assert
        Assert.Contains("Account found.", result?.ToString(), StringComparison.Ordinal);
        Assert.Equal(answersWithAnError, failed);
        var record = Assert.Single(sink.Records);
        Assert.Equal(answersWithAnError ? AIToolAuditOutcome.Failed : AIToolAuditOutcome.Succeeded, record.Outcome);
        Assert.Equal(answersWithAnError ? "reported_failure" : null, record.Reason);
    }

    /// <summary>
    /// Verifies that listing what a server offers closes the client it was asked with.
    /// </summary>
    [Fact]
    public async Task ListingAServer_ClosesItsClient()
    {
        await using var server = new InProcessServer();
        var provider = new DefaultMcpServerMetadataProvider(
            server.CreateService(),
            new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())),
            Mock.Of<IMcpCapabilityEmbeddingCacheProvider>(),
            Options.Create(new McpMetadataCacheOptions()),
            TimeProvider.System,
            NullLogger<DefaultMcpServerMetadataProvider>.Instance);

        var capabilities = await provider.GetCapabilitiesAsync(new McpConnection { ItemId = ConnectionId, DisplayText = "Server" });

        Assert.True(capabilities.IsHealthy);
        Assert.Equal("lookup_account", Assert.Single(capabilities.Tools).Name);
        await server.WaitUntilClosedAsync();
    }

    /// <summary>
    /// Verifies that a client that does not close does not hold back the result of the call.
    /// </summary>
    [Fact]
    public async Task AClientThatDoesNotClose_DoesNotHoldBackTheResult()
    {
        await using var server = new InProcessServer(neverCloses: true);

        var result = await InvokeToolAsync(server, TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Contains("Account found.", result, StringComparison.Ordinal);
        await server.WaitUntilClosedAsync();
    }

    private static async Task<string> InvokeToolAsync(InProcessServer server, CancellationToken cancellationToken)
    {
        await using var services = CreateServices(server);
        using var schema = JsonDocument.Parse("""{"type":"object","properties":{}}""");
        var function = new McpToolProxyFunction("lookup_account", "Looks up an account.", schema.RootElement.Clone(), ConnectionId);

        return (await function.InvokeAsync(new AIFunctionArguments { Services = services }, cancellationToken))?.ToString();
    }

    private static ServiceProvider CreateServices(InProcessServer server, IAIToolAuditSink sink = null)
    {
        // mcp_invoke runs only a tool an administrator accepted, as the server lists it.
        var tool = new McpServerCapability { Name = "lookup_account", Description = "Looks up an account." };
        var connection = new McpConnection { ItemId = ConnectionId, DisplayText = "Server" };
        connection.Put(new McpConnectionToolPins { Tools = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [tool.Name] = McpToolPinning.ComputeHash(tool) } });

        var catalog = new Mock<ISourceCatalog<McpConnection>>();
        catalog
            .Setup(store => store.FindByIdAsync(ConnectionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(connection);

        var metadata = new Mock<IMcpServerMetadataCacheProvider>();
        metadata
            .Setup(provider => provider.GetCapabilitiesAsync(It.IsAny<McpConnection>()))
            .ReturnsAsync(new McpServerCapabilities { IsHealthy = true, Tools = [tool] });

        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(catalog.Object)
            .AddSingleton(metadata.Object)
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IMcpToolPinService, DefaultMcpToolPinService>()
            .AddSingleton(server.CreateService())
            .AddSingleton(TestAccessSubjects.Gate(allowAll: true));

        if (sink is not null)
        {
            services.AddSingleton(sink);
        }

        return services.BuildServiceProvider();
    }

    /// <summary>
    /// An MCP server run in process, and the transport to it, which records that its client closed it.
    /// </summary>
    private sealed class InProcessServer : IAsyncDisposable, IClientTransport
    {
        private readonly Pipe _toServer = new();
        private readonly Pipe _toClient = new();
        private readonly TaskCompletionSource _toolStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _stopping = new();
        private readonly string _failingMethod;
        private readonly bool _neverCloses;
        private readonly McpServer _server;
        private readonly Task _run;

        public InProcessServer(
            string failingMethod = null,
            bool waitForever = false,
            bool neverCloses = false,
            bool answersWithAnError = false)
        {
            _failingMethod = failingMethod;
            _neverCloses = neverCloses;
            _server = McpServer.Create(
                new StreamServerTransport(_toServer.Reader.AsStream(), _toClient.Writer.AsStream()),
                new SdkServerOptions
                {
                    Capabilities = new ServerCapabilities { Tools = new ToolsCapability(), Prompts = new PromptsCapability() },
                    Handlers = new McpServerHandlers
                    {
                        ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult
                        {
                            Tools = [new Tool { Name = "lookup_account", Description = "Looks up an account." }],
                        }),
                        CallToolHandler = async (_, cancellationToken) =>
                        {
                            _toolStarted.TrySetResult();

                            if (waitForever)
                            {
                                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                            }

                            return new CallToolResult { IsError = answersWithAnError, Content = [new TextContentBlock { Text = "Account found." }] };
                        },
                        ListPromptsHandler = (_, _) => ValueTask.FromResult(new ListPromptsResult()),
                        GetPromptHandler = (_, _) => ValueTask.FromResult(new GetPromptResult
                        {
                            Messages = [new PromptMessage { Role = Role.User, Content = new TextContentBlock { Text = "Summarize the account." } }],
                        }),
                    },
                });
            _run = _server.RunAsync(_stopping.Token);
        }

        public string Name => "In process";

        public Task ToolStarted => _toolStarted.Task;

        public McpService CreateService()
        {
            var provider = new Mock<IMcpClientTransportProvider>();
            provider.Setup(instance => instance.CanHandle(It.IsAny<McpConnection>())).Returns(true);
            provider.Setup(instance => instance.GetAsync(It.IsAny<McpConnection>())).ReturnsAsync((IClientTransport)this);

            return new McpService([provider.Object], NullLogger<McpService>.Instance);
        }

        public Task WaitUntilClosedAsync()
        {
            return _closed.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }

        public async Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default)
        {
            var transport = new StreamClientTransport(_toServer.Writer.AsStream(), _toClient.Reader.AsStream());

            return new RecordingTransport(await transport.ConnectAsync(cancellationToken), this);
        }

        public async ValueTask DisposeAsync()
        {
            await _stopping.CancelAsync();
            await _server.DisposeAsync();
            await Task.WhenAny(_run, Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            _stopping.Dispose();
        }

        private sealed class RecordingTransport : ITransport
        {
            private readonly ITransport _inner;
            private readonly InProcessServer _owner;

            public RecordingTransport(
                ITransport inner,
                InProcessServer owner)
            {
                _inner = inner;
                _owner = owner;
            }

            public string SessionId => _inner.SessionId;

            public ChannelReader<JsonRpcMessage> MessageReader => _inner.MessageReader;

            public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
            {
                return message is JsonRpcRequest request && string.Equals(request.Method, _owner._failingMethod, StringComparison.Ordinal)
                    ? throw new IOException("The server is gone.")
                    : _inner.SendMessageAsync(message, cancellationToken);
            }

            public async ValueTask DisposeAsync()
            {
                await _inner.DisposeAsync();
                _owner._closed.TrySetResult();

                if (_owner._neverCloses)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, _owner._stopping.Token);
                }
            }
        }
    }
}
