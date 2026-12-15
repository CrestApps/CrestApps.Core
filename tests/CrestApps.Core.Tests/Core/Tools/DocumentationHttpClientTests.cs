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
    /// Verifies that the client presents the library's neutral User-Agent and a bounded timeout by default.
    /// </summary>
    /// <remarks>
    /// Cloudflare and other WAFs answer 403 to a request without a User-Agent when it comes from a hosting
    /// provider such as Azure, and the source reads the rejected index as an empty corpus. That reaches the
    /// caller as "No documentation results were found", which is also what a site without a matching page
    /// produces, so the header is part of the contract rather than a detail. The default names the library and
    /// carries no contact URL: the header identifies whoever runs the crawler, which the library cannot know.
    /// </remarks>
    [Fact]
    public void DocumentationClient_ByDefault_PresentsTheLibraryUserAgentAndATimeout()
    {
        using var provider = BuildProvider();
        using var client = CreateClient(provider);

        Assert.Equal(DocumentationSearchOptions.DefaultUserAgent, client.DefaultRequestHeaders.UserAgent.ToString());
        Assert.DoesNotContain("http", client.DefaultRequestHeaders.UserAgent.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(TimeSpan.FromSeconds(30), client.Timeout);
    }

    /// <summary>
    /// Verifies that an application names itself through <see cref="DocumentationSearchOptions.UserAgent"/>.
    /// </summary>
    [Fact]
    public void DocumentationClient_WithConfiguredUserAgent_PresentsIt()
    {
        using var provider = BuildProvider(options => options.UserAgent = "MySite-DocsSearch/2.0 (+https://example.com)");
        using var client = CreateClient(provider);

        Assert.Equal("MySite-DocsSearch/2.0 (+https://example.com)", client.DefaultRequestHeaders.UserAgent.ToString());
    }

    /// <summary>
    /// Verifies that an empty or malformed User-Agent falls back to the default instead of sending none or
    /// failing the request.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a (valid user agent")]
    public void DocumentationClient_WithUnusableUserAgent_FallsBackToTheDefault(string userAgent)
    {
        using var provider = BuildProvider(options => options.UserAgent = userAgent);
        using var client = CreateClient(provider);

        Assert.Equal(DocumentationSearchOptions.DefaultUserAgent, client.DefaultRequestHeaders.UserAgent.ToString());
    }

    private static ServiceProvider BuildProvider(Action<DocumentationSearchOptions> configure = null)
    {
        var services = new ServiceCollection();

        if (configure != null)
        {
            services.Configure(configure);
        }

        new CrestAppsAIToolInstancesBuilder(services).AddSearchIndexDocumentationSource();

        return services.BuildServiceProvider();
    }

    private static HttpClient CreateClient(ServiceProvider provider)
        => provider
            .GetRequiredService<IHttpClientFactory>()
            .CreateClient(DocumentationToolConstants.HttpClientName);
}
