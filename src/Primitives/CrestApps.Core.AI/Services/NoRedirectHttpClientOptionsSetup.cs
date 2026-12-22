using System.Collections.Concurrent;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Services;

/// <summary>
/// Turns off redirects on the primary handler of one named HTTP client, whose requests carry a credential. It runs as a
/// post-configure step, after every step a host adds for that client, so a primary handler the host sets before or after
/// the client is registered is kept, with its redirects turned off.
/// </summary>
internal abstract class NoRedirectHttpClientOptionsSetup : IPostConfigureOptions<HttpClientFactoryOptions>
{
    private readonly ConcurrentDictionary<Type, byte> _unsupportedHandlerTypes = new();
    private readonly ConcurrentDictionary<Type, byte> _startedHandlerTypes = new();
    private readonly string _clientName;
    private readonly bool _turnOffCookies;
    private readonly string _reason;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="NoRedirectHttpClientOptionsSetup"/> class.
    /// </summary>
    /// <param name="clientName">The name of the client.</param>
    /// <param name="turnOffCookies">Whether the handler must not keep cookies either.</param>
    /// <param name="reason">Why the client must not follow redirects, as the end of a sentence in a warning.</param>
    /// <param name="logger">The logger.</param>
    protected NoRedirectHttpClientOptionsSetup(
        string clientName,
        bool turnOffCookies,
        string reason,
        ILogger logger)
    {
        _clientName = clientName;
        _turnOffCookies = turnOffCookies;
        _reason = reason;
        _logger = logger;
    }

    /// <summary>
    /// Adds the step that turns off redirects on the primary handler when <paramref name="name"/> is the client.
    /// </summary>
    /// <param name="name">The name of the client being configured.</param>
    /// <param name="options">The options of the client being configured.</param>
    public void PostConfigure(string name, HttpClientFactoryOptions options)
    {
        if (!string.Equals(name, _clientName, StringComparison.Ordinal))
        {
            return;
        }

        options.HttpMessageHandlerBuilderActions.Add(builder => TurnOffRedirects(builder.PrimaryHandler));
    }

    /// <summary>
    /// Turns off redirects on the handler that sends the request: the primary handler, or the innermost handler when the
    /// primary handler is a <see cref="DelegatingHandler"/>. The factory runs this each time it builds the client's
    /// handler, so a handler instance the host reuses is only changed while it still needs it, and each warning is logged
    /// once per handler type.
    /// </summary>
    /// <param name="primaryHandler">The primary handler of the client.</param>
    private void TurnOffRedirects(HttpMessageHandler primaryHandler)
    {
        var handler = primaryHandler;

        while (handler is DelegatingHandler { InnerHandler: not null } delegatingHandler)
        {
            handler = delegatingHandler.InnerHandler;
        }

        try
        {
            switch (handler)
            {
                case SocketsHttpHandler socketsHttpHandler:
                    if (socketsHttpHandler.AllowAutoRedirect)
                    {
                        socketsHttpHandler.AllowAutoRedirect = false;
                    }

                    if (_turnOffCookies && socketsHttpHandler.UseCookies)
                    {
                        socketsHttpHandler.UseCookies = false;
                    }

                    break;
                case HttpClientHandler httpClientHandler:
                    if (httpClientHandler.AllowAutoRedirect)
                    {
                        httpClientHandler.AllowAutoRedirect = false;
                    }

                    if (_turnOffCookies && httpClientHandler.UseCookies)
                    {
                        httpClientHandler.UseCookies = false;
                    }

                    break;
                default:
                    if (_unsupportedHandlerTypes.TryAdd(handler.GetType(), 0))
                    {
                        _logger.LogWarning("The primary handler of the '{HttpClientName}' HTTP client is a '{HandlerType}', so its redirects could not be turned off. Configure it not to follow redirects, because {Reason}.", _clientName, handler.GetType().FullName, _reason);
                    }

                    break;
            }
        }
        catch (InvalidOperationException exception) when (exception is not ObjectDisposedException)
        {
            // A handler that has already sent a request can no longer change its settings.
            if (_startedHandlerTypes.TryAdd(handler.GetType(), 0))
            {
                _logger.LogWarning(exception, "The primary handler of the '{HttpClientName}' HTTP client, a '{HandlerType}', already sent a request with its own settings, so its redirects could not be turned off. Return a new handler instance for that client, because {Reason}.", _clientName, handler.GetType().FullName, _reason);
            }
        }
    }
}
