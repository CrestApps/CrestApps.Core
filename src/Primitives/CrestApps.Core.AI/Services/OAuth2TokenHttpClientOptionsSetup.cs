using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Services;

/// <summary>
/// Turns off redirects on the primary handler of the <see cref="DefaultOAuth2TokenService.HttpClientName"/> client, whose
/// requests carry the client credential.
/// </summary>
internal sealed class OAuth2TokenHttpClientOptionsSetup : NoRedirectHttpClientOptionsSetup
{
    /// <summary>
    /// Initializes a new instance of the <see cref="OAuth2TokenHttpClientOptionsSetup"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    public OAuth2TokenHttpClientOptionsSetup(ILogger<OAuth2TokenHttpClientOptionsSetup> logger)
        : base(DefaultOAuth2TokenService.HttpClientName, turnOffCookies: false, "OAuth2 token requests carry the client credential", logger)
    {
    }
}
