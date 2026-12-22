using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Mcp.Services;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using ModelContextProtocol.Client;

namespace CrestApps.Core.Tests.Core.Mcp;

/// <summary>
/// The HTTP client MCP connections use: a host can configure it, and it never takes a connection's credentials to
/// another server.
/// </summary>
public sealed class McpHttpClientTests
{
    /// <summary>
    /// Verifies, against servers on the loopback address, that a server that redirects its client to another server does
    /// not get the request and the connection's credential sent there.
    /// </summary>
    [Fact]
    public async Task AServerThatRedirectsToAnotherServer_DoesNotGetTheRequestSentThere()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var stopListening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var otherServer = StartListening();
        using var server = StartListening();
        var otherRequests = new ConcurrentQueue<string>();
        var requests = new ConcurrentQueue<string>();
        var answering = Task.WhenAll(
            AnswerAsync(otherServer, "HTTP/1.1 500 Internal Server Error\r\n", otherRequests, stopListening.Token),
            AnswerAsync(server, $"HTTP/1.1 307 Temporary Redirect\r\nLocation: {AddressOf(otherServer)}\r\n", requests, stopListening.Token));

        await using var services = CreateServices();
        await using var scope = services.CreateAsyncScope();
        var transport = await GetTransportAsync(scope.ServiceProvider, AddressOf(server));

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await using var client = await McpClient.CreateAsync(transport, cancellationToken: cancellationToken);
        });
        await stopListening.CancelAsync();
        await answering;

        Assert.Contains(requests, request => request.Contains("X-Api-Key: secret", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(otherRequests);
    }

    /// <summary>
    /// Verifies that the requests go through the named client, with the primary handler and the settings of the host.
    /// </summary>
    [Fact]
    public async Task TheHostsNamedClient_SendsTheRequests()
    {
        var hostHandler = new RefusingHandler();
        var configured = false;
        await using var services = CreateServices(collection => collection
            .AddHttpClient(McpConstants.HttpClientName, _ => configured = true)
            .ConfigurePrimaryHttpMessageHandler(() => hostHandler));
        await using var scope = services.CreateAsyncScope();
        var transport = await GetTransportAsync(scope.ServiceProvider, "https://mcp.example.test/mcp");

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await using var client = await McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
        });

        Assert.True(configured);
        Assert.NotEmpty(hostHandler.Addresses);
        Assert.All(hostHandler.Addresses, address => Assert.Equal("https://mcp.example.test/mcp", address));
    }

    /// <summary>
    /// Verifies that a handler the host sets keeps its other settings, such as a proxy, but neither follows redirects nor
    /// keeps cookies: it is shared by every connection.
    /// </summary>
    [Fact]
    public async Task AHostsHandler_IsKept_WithRedirectsAndCookiesTurnedOff()
    {
        var proxy = new WebProxy("http://proxy.example.test:8080");
        await using var services = CreateServices(collection => collection
            .AddHttpClient(McpConstants.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { Proxy = proxy }));

        var handler = Assert.IsType<HttpClientHandler>(GetHandlers(services, McpConstants.HttpClientName)[^1]);

        Assert.Same(proxy, handler.Proxy);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
    }

    /// <summary>
    /// Verifies that the default handler neither follows redirects nor keeps cookies, and that the token requests of a
    /// connection still go through a client of their own, which does not follow redirects either.
    /// </summary>
    [Fact]
    public async Task TheDefaultHandlers_DoNotFollowRedirects()
    {
        await using var services = CreateServices();

        var handler = Assert.IsType<SocketsHttpHandler>(GetHandlers(services, McpConstants.HttpClientName)[^1]);
        var tokenHandler = Assert.IsType<SocketsHttpHandler>(GetHandlers(services, DefaultOAuth2TokenService.HttpClientName)[^1]);

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.False(tokenHandler.AllowAutoRedirect);
        Assert.True(tokenHandler.UseCookies);
    }

    /// <summary>
    /// Verifies that a resilience handler for every client does not reach MCP requests, where it would run a tool twice or
    /// stop a long call, while one the host adds to the MCP client itself is kept.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AResilienceHandler_IsUsed_OnlyWhenTheHostAddsItToTheMcpClient(bool addedToTheMcpClient)
    {
        await using var services = CreateServices(
            configureAfter: collection =>
            {
                if (addedToTheMcpClient)
                {
                    collection.AddHttpClient(McpConstants.HttpClientName).AddStandardResilienceHandler();
                }
            },
            configureBefore: collection => collection.ConfigureHttpClientDefaults(builder => builder.AddStandardResilienceHandler()));

        Assert.Equal(addedToTheMcpClient, GetHandlers(services, McpConstants.HttpClientName).Exists(handler => handler is ResilienceHandler));
    }

    private static ServiceProvider CreateServices(Action<IServiceCollection> configureAfter = null, Action<IServiceCollection> configureBefore = null)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddScoped<IConnectionAuthHeaderBuilder, DefaultConnectionAuthHeaderBuilder>();
        configureBefore?.Invoke(services);
        services.AddCoreAIMcpServices();
        configureAfter?.Invoke(services);

        return services.BuildServiceProvider();
    }

    private static Task<IClientTransport> GetTransportAsync(IServiceProvider services, string endpoint)
    {
        var connection = new McpConnection { ItemId = "conn-1", Source = McpConstants.TransportTypes.Sse };
        connection.Put(new SseMcpConnectionMetadata
        {
            Endpoint = new Uri(endpoint),
            AuthenticationType = ClientAuthenticationType.CustomHeaders,
            AdditionalHeaders = new Dictionary<string, string> { ["X-Api-Key"] = "secret" },
        });

        var provider = Assert.IsType<SseClientTransportProvider>(Assert.Single(services.GetServices<IMcpClientTransportProvider>()));

        return provider.GetAsync(connection);
    }

    private static List<HttpMessageHandler> GetHandlers(IServiceProvider services, string name)
    {
        var handlers = new List<HttpMessageHandler>();
        var handler = services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(name);

        while (handler is DelegatingHandler delegatingHandler)
        {
            handlers.Add(handler);
            handler = delegatingHandler.InnerHandler;
        }

        handlers.Add(handler);

        return handlers;
    }

    private static TcpListener StartListening()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        return listener;
    }

    private static string AddressOf(TcpListener listener)
    {
        return $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/mcp";
    }

    /// <summary>
    /// Gives every request the same answer, and records its head.
    /// </summary>
    private static async Task AnswerAsync(TcpListener listener, string answer, ConcurrentQueue<string> requests, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var socket = await listener.AcceptSocketAsync(cancellationToken);
                await using var stream = new NetworkStream(socket);
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);

                requests.Enqueue(await ReadRequestAsync(reader, cancellationToken));
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"{answer}Content-Length: 0\r\nConnection: close\r\n\r\n"), cancellationToken);
                await stream.FlushAsync(cancellationToken);
                socket.Shutdown(SocketShutdown.Send);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException)
            {
                // The test is over, or the client closed this connection.
            }
        }
    }

    /// <summary>
    /// Reads a whole request, so closing the connection does not reset it before the client reads the answer.
    /// </summary>
    private static async Task<string> ReadRequestAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        var head = new StringBuilder();
        var isChunked = false;
        var length = 0;

        while (await reader.ReadLineAsync(cancellationToken) is { Length: > 0 } line)
        {
            head.AppendLine(line);
            isChunked |= line.StartsWith("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase);

            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                length = int.Parse(line["Content-Length:".Length..].Trim(), CultureInfo.InvariantCulture);
            }
        }

        if (isChunked)
        {
            // The JSON body has no line breaks, so a line that is only "0" is the end of the last chunk.
            while (await reader.ReadLineAsync(cancellationToken) is { } line && line != "0")
            {
            }

            await reader.ReadLineAsync(cancellationToken);
        }
        else if (length > 0)
        {
            await reader.ReadBlockAsync(new char[length], cancellationToken);
        }

        return head.ToString();
    }

    private sealed class RefusingHandler : HttpMessageHandler
    {
        public ConcurrentQueue<string> Addresses { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Addresses.Enqueue(request.RequestUri.AbsoluteUri);

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }
    }
}
