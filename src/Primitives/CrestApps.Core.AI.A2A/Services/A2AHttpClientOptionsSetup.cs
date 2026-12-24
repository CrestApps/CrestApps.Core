using CrestApps.Core.AI.Services;
using Microsoft.Extensions.Logging;

namespace CrestApps.Core.AI.A2A.Services;

/// <summary>
/// Turns off redirects and cookies on the primary handler of the <see cref="A2AConstants.HttpClientName"/> client,
/// whatever handler a host sets for it. The handler is shared by every A2A connection, and each request carries the
/// credential of one of them: a redirect would take it to another address, and a cookie would take the session of one
/// connection to another.
/// </summary>
internal sealed class A2AHttpClientOptionsSetup : NoRedirectHttpClientOptionsSetup
{
    /// <summary>
    /// Initializes a new instance of the <see cref="A2AHttpClientOptionsSetup"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    public A2AHttpClientOptionsSetup(ILogger<A2AHttpClientOptionsSetup> logger)
        : base(A2AConstants.HttpClientName, turnOffCookies: true, "A2A requests carry the connection's credentials", logger)
    {
    }
}
