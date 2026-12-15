using CrestApps.Core.AI.Tooling.Instances.Documentation;
using CrestApps.Core.Builders;
using Microsoft.Extensions.DependencyInjection;

namespace CrestApps.Core.Tests.Core.Tools;

/// <summary>
/// Covers the HTTP client the built-in documentation sources use to download search indexes, sitemaps and
/// pages.
/// </summary>
public sealed class DocumentationHttpClientTests
{
    /// <summary>
    /// Verifies that the client presents a User-Agent and a bounded timeout.
    /// </summary>
    /// <remarks>
    /// Cloudflare and other WAFs answer 403 to a request without a User-Agent when it comes from a hosting
    /// provider such as Azure, and the source reads the rejected index as an empty corpus. That reaches the
    /// caller as "No documentation results were found", which is also what a site without a matching page
    /// produces, so the header is part of the contract rather than a detail.
    /// </remarks>
    [Fact]
    public void DocumentationClient_PresentsAUserAgentAndATimeout()
    {
        var services = new ServiceCollection();

        new CrestAppsAIToolInstancesBuilder(services).AddSearchIndexDocumentationSource();

        using var provider = services.BuildServiceProvider();

        using var client = provider
            .GetRequiredService<IHttpClientFactory>()
            .CreateClient(DocumentationToolConstants.HttpClientName);

        var userAgent = Assert.Single(client.DefaultRequestHeaders.UserAgent, product => product.Product != null);

        Assert.Equal("CrestApps-DocumentationBot", userAgent.Product.Name);
        Assert.Equal(TimeSpan.FromSeconds(30), client.Timeout);
    }
}
