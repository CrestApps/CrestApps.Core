using System.Net;

namespace CrestApps.Core.AI.Mcp.Services;

/// <summary>
/// Keeps the requests of one MCP connection on its own server. Each request carries the connection's credentials, so a
/// request to another scheme, host or port is refused, whether a redirect or the server's own message address names it. A
/// redirect to another path of the same server is followed.
/// </summary>
/// <remarks>
/// The inner handler is shared by every connection, so it must neither follow redirects nor keep cookies (see
/// <see cref="McpHttpClientOptionsSetup"/>). The cookies a server sets, such as those a load balancer uses to keep a
/// session on one machine, are kept here, for this connection only.
/// </remarks>
internal sealed class McpSameServerHandler : DelegatingHandler
{
    internal const int MaxRedirects = 10;

    private const string CookieHeader = "Cookie";

    private readonly Uri _endpoint;
    private readonly CookieContainer _cookies = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="McpSameServerHandler"/> class.
    /// </summary>
    /// <param name="endpoint">The endpoint of the connection.</param>
    /// <param name="innerHandler">The handler that sends the requests.</param>
    public McpSameServerHandler(
        Uri endpoint,
        HttpMessageHandler innerHandler)
        : base(innerHandler)
    {
        _endpoint = endpoint;
    }

    /// <inheritdoc />
    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // The MCP client only sends asynchronously. A synchronous request would skip the checks below.
        throw new NotSupportedException("MCP requests are sent asynchronously.");
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!McpServerAddress.IsSameServer(_endpoint, request.RequestUri))
        {
            throw new HttpRequestException($"The MCP server at '{Describe(_endpoint)}' asked for its messages to be sent to '{Describe(request.RequestUri)}', which is another server. The message was not sent, because it carries the connection's credentials.");
        }

        var ownCookies = request.Headers.TryGetValues(CookieHeader, out var values)
            ? string.Join("; ", values)
            : string.Empty;

        for (var redirects = 0; ; redirects++)
        {
            AddCookies(request, ownCookies);

            var response = await base.SendAsync(request, cancellationToken);

            KeepCookies(request.RequestUri, response);

            var target = redirects < MaxRedirects
                ? GetRedirectTarget(request, response)
                : null;

            if (target is null)
            {
                return response;
            }

            var statusCode = response.StatusCode;
            response.Dispose();

            if (!McpServerAddress.IsSameServer(_endpoint, target))
            {
                throw new HttpRequestException(
                    $"The MCP server at '{Describe(_endpoint)}' redirected the request to '{Describe(target)}', which is another server. The redirect was not followed, because the request carries the connection's credentials. If that is the right server, set it as the connection's endpoint.",
                    inner: null,
                    statusCode);
            }

            request.RequestUri = target;
        }
    }

    private static Uri GetRedirectTarget(HttpRequestMessage request, HttpResponseMessage response)
    {
        // The request is repeated as it was. A 303 asks for another request than the one sent, so it is followed only
        // when that is the same: for a GET.
        var isRedirect = response.StatusCode is
            HttpStatusCode.MovedPermanently or
            HttpStatusCode.Found or
            HttpStatusCode.TemporaryRedirect or
            HttpStatusCode.PermanentRedirect ||
            (response.StatusCode == HttpStatusCode.SeeOther && request.Method == HttpMethod.Get);

        if (!isRedirect || response.Headers.Location is not { } location)
        {
            return null;
        }

        var text = location.OriginalString;

        // A path alone, such as "/v2/mcp", may be parsed as the address of a local file on Linux.
        if (text.StartsWith('/') &&
            !text.StartsWith("//", StringComparison.Ordinal) &&
            Uri.TryCreate(text, UriKind.Relative, out var path))
        {
            location = path;
        }

        if (location.IsAbsoluteUri)
        {
            return location;
        }

        return Uri.TryCreate(request.RequestUri, location, out var target)
            ? target
            : null;
    }

    private void AddCookies(HttpRequestMessage request, string ownCookies)
    {
        var cookies = _cookies.GetCookieHeader(request.RequestUri);

        if (string.IsNullOrEmpty(cookies))
        {
            cookies = ownCookies;
        }
        else if (!string.IsNullOrEmpty(ownCookies))
        {
            cookies = $"{ownCookies}; {cookies}";
        }

        request.Headers.Remove(CookieHeader);

        if (!string.IsNullOrEmpty(cookies))
        {
            request.Headers.TryAddWithoutValidation(CookieHeader, cookies);
        }
    }

    private void KeepCookies(Uri address, HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            return;
        }

        foreach (var value in values)
        {
            try
            {
                _cookies.SetCookies(address, value);
            }
            catch (CookieException)
            {
                // A cookie that is not valid is ignored, as HttpClient does.
            }
        }
    }

    // Leaves out what may be secret in an address: the user name, the password and the query.
    private static string Describe(Uri address)
    {
        return address.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
    }
}
