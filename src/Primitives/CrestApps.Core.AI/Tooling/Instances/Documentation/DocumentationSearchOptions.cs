namespace CrestApps.Core.AI.Tooling.Instances.Documentation;

/// <summary>
/// Runtime limits that control how a built-in documentation search source crawls and ranks a single
/// documentation site. A fresh instance with sensible defaults is created for each configured
/// documentation search tool instance.
/// </summary>
public sealed class DocumentationSearchOptions
{
    /// <summary>
    /// Gets or sets the default maximum number of results a single site contributes to a search.
    /// </summary>
    public int MaxResultsPerSite { get; set; } = 5;

    /// <summary>
    /// Gets or sets the default maximum number of pages the crawler indexes per site.
    /// </summary>
    public int MaxPagesPerSite { get; set; } = 200;

    /// <summary>
    /// Gets or sets the maximum number of concurrent page requests the crawler issues per site.
    /// </summary>
    public int MaxConcurrentRequests { get; set; } = 4;

    /// <summary>
    /// Gets or sets how long a crawled site corpus is cached before it is refreshed.
    /// </summary>
    public TimeSpan CacheDuration { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Gets or sets the longest a single search waits for a not-yet-built corpus before it reports the
    /// index as still pending. The corpus keeps building in the background, so a subsequent search returns
    /// results from the warmed cache. This keeps a slow first crawl from blocking the caller — and, in a
    /// tool-calling loop, from being retried until the model exhausts its iteration budget. A site whose
    /// crawl finishes within this budget still returns results on the very first search.
    /// </summary>
    public TimeSpan FirstSearchWaitBudget { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>
    /// The <c>User-Agent</c> the documentation sources send when they download a search index, a sitemap or a
    /// page, unless <see cref="UserAgent"/> is set.
    /// </summary>
    public const string DefaultUserAgent = "CrestApps-DocumentationBot/1.0";

    /// <summary>
    /// Gets or sets the <c>User-Agent</c> the documentation sources send. Many hosts (Cloudflare and other
    /// WAFs) answer 403 to a request without one when it comes from a hosting provider such as Azure, and the
    /// rejected response reads as a site without a matching page. The header names whoever runs the crawler,
    /// so an application should set its own product token, and a contact URL in the usual
    /// <c>Name/1.0 (+https://example.com)</c> form, to let a site owner reach the right party. The default
    /// names only the library. A value that is not a valid <c>User-Agent</c> falls back to
    /// <see cref="DefaultUserAgent"/>.
    /// </summary>
    public string UserAgent { get; set; } = DefaultUserAgent;
}
