using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Services;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;

namespace CrestApps.Core.AI.Mcp.Services;

/// <summary>
/// Represents the sse Client Transport Provider. Requests go through the named <see cref="McpConstants.HttpClientName"/>
/// HTTP client, so a host configures there how they connect, and only to the server of the connection: each request
/// carries the connection's credentials.
/// </summary>
public sealed class SseClientTransportProvider : IMcpClientTransportProvider
{
    private readonly IConnectionAuthHeaderBuilder _authHeaderBuilder;
    private readonly IHttpMessageHandlerFactory _handlerFactory;
    private readonly IOptionsMonitor<HttpClientFactoryOptions> _httpClientOptions;

    /// <summary>
    /// Initializes a new instance of the <see cref="SseClientTransportProvider"/> class.
    /// </summary>
    /// <param name="authHeaderBuilder">The auth header builder.</param>
    /// <param name="handlerFactory">The factory of the handlers of the named HTTP clients.</param>
    /// <param name="httpClientOptions">The settings of the named HTTP clients.</param>
    public SseClientTransportProvider(
        IConnectionAuthHeaderBuilder authHeaderBuilder,
        IHttpMessageHandlerFactory handlerFactory,
        IOptionsMonitor<HttpClientFactoryOptions> httpClientOptions)
    {
        _authHeaderBuilder = authHeaderBuilder;
        _handlerFactory = handlerFactory;
        _httpClientOptions = httpClientOptions;
    }

    /// <summary>
    /// Determines whether handle.
    /// </summary>
    /// <param name="connection">The connection.</param>
    public bool CanHandle(McpConnection connection)
    {
        return connection.Source == McpConstants.TransportTypes.Sse;
    }

    /// <summary>
    /// Gets the operation.
    /// </summary>
    /// <param name="connection">The connection.</param>
    public async Task<IClientTransport> GetAsync(McpConnection connection)
    {
        if (!connection.TryGet<SseMcpConnectionMetadata>(out var metadata))
        {
            return null;
        }

        var headers = await _authHeaderBuilder.BuildHeadersAsync(connection, metadata, McpConstants.DataProtectionPurpose);

        var options = new HttpClientTransportOptions
        {
            Endpoint = metadata.Endpoint,
            AdditionalHeaders = headers,
        };

        return new HttpClientTransport(options, CreateHttpClient(options.Endpoint));
    }

    /// <summary>
    /// Creates the client the way the HTTP client factory does, with a handler of the connection's own in front of the
    /// shared one, which keeps the requests on the connection's server. The SDK's default client would follow a redirect
    /// to any other server and send it the request with its custom headers.
    /// </summary>
    /// <param name="endpoint">The endpoint of the connection.</param>
    private HttpClient CreateHttpClient(Uri endpoint)
    {
        var handler = new McpSameServerHandler(endpoint, _handlerFactory.CreateHandler(McpConstants.HttpClientName));

        // The factory owns the shared handler, so there is nothing to dispose with the client.
        var client = new HttpClient(handler, disposeHandler: false);

        foreach (var configure in _httpClientOptions.Get(McpConstants.HttpClientName).HttpClientActions)
        {
            configure(client);
        }

        return client;
    }
}
