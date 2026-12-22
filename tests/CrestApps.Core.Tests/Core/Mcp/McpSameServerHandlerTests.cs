using System.Net;
using System.Net.Http.Json;
using CrestApps.Core.AI.Mcp.Services;

namespace CrestApps.Core.Tests.Core.Mcp;

/// <summary>
/// The requests of an MCP connection carry its credentials, so they stay on the connection's server.
/// </summary>
public sealed class McpSameServerHandlerTests
{
    private static readonly Uri _endpoint = new("https://mcp.example.test/mcp");

    /// <summary>
    /// Verifies that a redirect to another host, port or scheme is refused, and nothing is sent there.
    /// </summary>
    [Theory]
    [InlineData("https://other.example.test/mcp", HttpStatusCode.TemporaryRedirect)]
    [InlineData("https://other.example.test/mcp", HttpStatusCode.Found)]
    [InlineData("https://mcp.example.test:8443/mcp", HttpStatusCode.PermanentRedirect)]
    [InlineData("http://mcp.example.test/mcp", HttpStatusCode.TemporaryRedirect)]
    [InlineData("http://169.254.169.254/latest/meta-data", HttpStatusCode.MovedPermanently)]
    [InlineData("//other.example.test/mcp", HttpStatusCode.TemporaryRedirect)]
    public async Task ARedirectToAnotherServer_IsRefused(string location, HttpStatusCode statusCode)
    {
        var inner = new RecordingHandler(_ => Redirect(location, statusCode));
        using var client = new HttpClient(new McpSameServerHandler(_endpoint, inner));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => SendAsync(client));

        Assert.Equal(statusCode, exception.StatusCode);
        Assert.Contains("which is another server", exception.Message, StringComparison.Ordinal);
        Assert.Equal("POST https://mcp.example.test/mcp", Assert.Single(inner.Requests).Line);
    }

    /// <summary>
    /// Verifies that a redirect on the same server is followed: the request is repeated with its body and credentials.
    /// </summary>
    [Theory]
    [InlineData("/v2/mcp", HttpStatusCode.TemporaryRedirect)]
    [InlineData("https://MCP.example.test:443/v2/mcp", HttpStatusCode.MovedPermanently)]
    public async Task ARedirectOnTheSameServer_IsFollowed(string location, HttpStatusCode statusCode)
    {
        var inner = new RecordingHandler(request => request.RequestUri.AbsolutePath == "/mcp"
            ? Redirect(location, statusCode)
            : new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(new McpSameServerHandler(_endpoint, inner));

        using var response = await SendAsync(client);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, inner.Requests.Count);
        Assert.Equal("POST https://mcp.example.test/v2/mcp", inner.Requests[1].Line);
        Assert.Equal("secret", inner.Requests[1].ApiKey);
        Assert.Equal(inner.Requests[0].Body, inner.Requests[1].Body);
        Assert.NotEmpty(inner.Requests[1].Body);
    }

    /// <summary>
    /// Verifies that a server that redirects without end gets a limited number of requests.
    /// </summary>
    [Fact]
    public async Task EndlessRedirects_Stop()
    {
        var inner = new RecordingHandler(_ => Redirect("/mcp", HttpStatusCode.TemporaryRedirect));
        using var client = new HttpClient(new McpSameServerHandler(_endpoint, inner));

        using var response = await SendAsync(client);

        Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
        Assert.Equal(McpSameServerHandler.MaxRedirects + 1, inner.Requests.Count);
    }

    /// <summary>
    /// Verifies that a request to another server is refused without a redirect too: the older SSE transport posts its
    /// messages to the address the server names.
    /// </summary>
    [Fact]
    public async Task AMessageAddressOnAnotherServer_IsRefused()
    {
        var inner = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(new McpSameServerHandler(_endpoint, inner));

        await Assert.ThrowsAsync<HttpRequestException>(() => SendAsync(client, "https://other.example.test/messages"));
        Assert.Empty(inner.Requests);

        using var response = await SendAsync(client, "https://mcp.example.test/messages?session=1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>
    /// Verifies that an address an administrator chose is reached whatever it is, a private one included.
    /// </summary>
    [Theory]
    [InlineData("http://localhost:5010/mcp")]
    [InlineData("http://10.0.0.5/mcp")]
    public async Task APrivateEndpoint_IsReached(string endpoint)
    {
        var inner = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var client = new HttpClient(new McpSameServerHandler(new Uri(endpoint), inner));

        using var response = await SendAsync(client, endpoint);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>
    /// Verifies that a server's cookies, such as a load balancer's, come back to it with the connection's own cookie
    /// header, and never through another connection to the same server.
    /// </summary>
    [Fact]
    public async Task ACookie_IsSentBack_ForTheSameConnectionOnly()
    {
        var inner = new RecordingHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.TryAddWithoutValidation("Set-Cookie", "affinity=node-1; Path=/; HttpOnly");

            return response;
        });
        using var client = new HttpClient(new McpSameServerHandler(_endpoint, inner), disposeHandler: false);
        using var otherConnection = new HttpClient(new McpSameServerHandler(_endpoint, inner), disposeHandler: false);

        using var first = await SendAsync(client);
        using var second = await SendAsync(client);
        using var withOwnCookie = await SendAsync(client, cookie: "tenant=a");
        using var other = await SendAsync(otherConnection);

        Assert.Equal(4, inner.Requests.Count);
        Assert.Null(inner.Requests[0].Cookie);
        Assert.Equal("affinity=node-1", inner.Requests[1].Cookie);
        Assert.Equal("tenant=a; affinity=node-1", inner.Requests[2].Cookie);
        Assert.Null(inner.Requests[3].Cookie);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string address = null, string cookie = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, address is null ? _endpoint : new Uri(address))
        {
            Content = JsonContent.Create(new { method = "tools/call" }),
        };
        request.Headers.Add("X-Api-Key", "secret");

        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
    }

    private static HttpResponseMessage Redirect(string location, HttpStatusCode statusCode)
    {
        var response = new HttpResponseMessage(statusCode);
        response.Headers.TryAddWithoutValidation("Location", location);

        return response;
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        {
            _respond = respond;
        }

        public List<(string Line, string ApiKey, string Cookie, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content.ReadAsStringAsync(cancellationToken);

            Requests.Add((
                $"{request.Method} {request.RequestUri}",
                request.Headers.TryGetValues("X-Api-Key", out var keys) ? keys.Single() : null,
                request.Headers.TryGetValues("Cookie", out var cookies) ? cookies.Single() : null,
                body));

            return _respond(request);
        }
    }
}
