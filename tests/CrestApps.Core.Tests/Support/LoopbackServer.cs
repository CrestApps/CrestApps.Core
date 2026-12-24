using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.Tests.Support;

/// <summary>
/// A server on the loopback address that records the requests it gets, so a test can tell what a real HTTP client sends
/// and where.
/// </summary>
internal sealed class LoopbackServer : IAsyncDisposable
{
    private readonly WebApplication _application;

    private LoopbackServer(WebApplication application)
    {
        _application = application;
    }

    /// <summary>
    /// Gets the address of the server, without a trailing slash.
    /// </summary>
    public string Address => _application.Urls.Single();

    /// <summary>
    /// Gets the requests the server got: the method, the path as it was sent, and the headers.
    /// </summary>
    public ConcurrentQueue<(string Request, Dictionary<string, string> Headers)> Requests { get; } = new();

    /// <summary>
    /// Starts a server.
    /// </summary>
    /// <param name="answer">Answers a request.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The server.</returns>
    public static async Task<LoopbackServer> StartAsync(RequestDelegate answer, CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var application = builder.Build();
        var server = new LoopbackServer(application);

        application.Run(async context =>
        {
            server.Requests.Enqueue((
                $"{context.Request.Method} {context.Request.Path}{context.Request.QueryString}",
                context.Request.Headers.ToDictionary(header => header.Key, header => header.Value.ToString(), StringComparer.OrdinalIgnoreCase)));

            await answer(context);
        });

        await application.StartAsync(cancellationToken);

        return server;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        return _application.DisposeAsync();
    }
}
