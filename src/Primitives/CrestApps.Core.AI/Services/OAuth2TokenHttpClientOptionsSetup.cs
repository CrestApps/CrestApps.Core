using System.Collections.Concurrent;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Services;

/// <summary>
/// Turns off redirects on the primary handler of the <see cref="DefaultOAuth2TokenService.HttpClientName"/> client.
/// It runs as a post-configure step, after every step a host adds for that client, so a primary handler the host sets
/// before or after the token service is registered is kept, with its redirects turned off.
/// </summary>
internal sealed class OAuth2TokenHttpClientOptionsSetup : IPostConfigureOptions<HttpClientFactoryOptions>
{
    private readonly ConcurrentDictionary<Type, byte> _unsupportedHandlerTypes = new();
    private readonly ConcurrentDictionary<Type, byte> _startedHandlerTypes = new();
    private readonly ILogger<OAuth2TokenHttpClientOptionsSetup> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="OAuth2TokenHttpClientOptionsSetup"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    public OAuth2TokenHttpClientOptionsSetup(ILogger<OAuth2TokenHttpClientOptionsSetup> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Adds the step that turns off redirects on the primary handler when <paramref name="name"/> is the token client.
    /// </summary>
    /// <param name="name">The name of the client being configured.</param>
    /// <param name="options">The options of the client being configured.</param>
    public void PostConfigure(string name, HttpClientFactoryOptions options)
    {
        if (!string.Equals(name, DefaultOAuth2TokenService.HttpClientName, StringComparison.Ordinal))
        {
            return;
        }

        options.HttpMessageHandlerBuilderActions.Add(builder => TurnOffRedirects(builder.PrimaryHandler));
    }

    /// <summary>
    /// Turns off redirects on the handler that sends the request: the primary handler, or the innermost handler when the
    /// primary handler is a <see cref="DelegatingHandler"/>. The factory runs this each time it builds the client's
    /// handler, so a handler instance the host reuses is only changed while it still follows redirects, and each warning
    /// is logged once per handler type.
    /// </summary>
    /// <param name="primaryHandler">The primary handler of the token client.</param>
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
                case SocketsHttpHandler socketsHttpHandler when socketsHttpHandler.AllowAutoRedirect:
                    socketsHttpHandler.AllowAutoRedirect = false;
                    break;
                case HttpClientHandler httpClientHandler when httpClientHandler.AllowAutoRedirect:
                    httpClientHandler.AllowAutoRedirect = false;
                    break;
                case SocketsHttpHandler:
                case HttpClientHandler:
                    break;
                default:
                    if (_unsupportedHandlerTypes.TryAdd(handler.GetType(), 0))
                    {
                        _logger.LogWarning("The primary handler of the '{HttpClientName}' HTTP client is a '{HandlerType}', so its redirects could not be turned off. Configure it not to follow redirects, because OAuth2 token requests carry the client credential.", DefaultOAuth2TokenService.HttpClientName, handler.GetType().FullName);
                    }

                    break;
            }
        }
        catch (InvalidOperationException exception) when (exception is not ObjectDisposedException)
        {
            // A handler that has already sent a request can no longer change its settings.
            if (_startedHandlerTypes.TryAdd(handler.GetType(), 0))
            {
                _logger.LogWarning(exception, "The primary handler of the '{HttpClientName}' HTTP client, a '{HandlerType}', already sent a request with redirects turned on, so its redirects could not be turned off. Return a new handler instance for that client, because OAuth2 token requests carry the client credential.", DefaultOAuth2TokenService.HttpClientName, handler.GetType().FullName);
            }
        }
    }
}
