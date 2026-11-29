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

    private void TurnOffRedirects(HttpMessageHandler primaryHandler)
    {
        switch (primaryHandler)
        {
            case SocketsHttpHandler socketsHttpHandler:
                socketsHttpHandler.AllowAutoRedirect = false;
                break;
            case HttpClientHandler httpClientHandler:
                httpClientHandler.AllowAutoRedirect = false;
                break;
            default:
                _logger.LogWarning("The primary handler of the '{HttpClientName}' HTTP client is a '{HandlerType}', so its redirects could not be turned off. Configure it not to follow redirects, because OAuth2 token requests carry the client credential.", DefaultOAuth2TokenService.HttpClientName, primaryHandler.GetType().FullName);
                break;
        }
    }
}
