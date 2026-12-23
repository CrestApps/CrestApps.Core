using CrestApps.Core.AI.Services;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.Tooling.Instances;

/// <summary>
/// Turns off redirects and cookies on the primary handler of the <see cref="HttpApiRequestToolConstants.HttpClientName"/> client,
/// whatever handler a host sets for it. The handler is shared by every HTTP API tool, and each
/// request, for a token too, carries the credential of one of them: a redirect would take it to another address, and a
/// cookie would take the session of one tool to another.
/// </summary>
internal sealed class HttpApiRequestHttpClientOptionsSetup : NoRedirectHttpClientOptionsSetup
{
    /// <summary>
    /// Initializes a new instance of the <see cref="HttpApiRequestHttpClientOptionsSetup"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    public HttpApiRequestHttpClientOptionsSetup(ILogger<HttpApiRequestHttpClientOptionsSetup> logger)
        : base(HttpApiRequestToolConstants.HttpClientName, turnOffCookies: true, "HTTP API tool requests carry the tool's credential", logger)
    {
    }
}
