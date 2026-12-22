using System.Net;
using CrestApps.Core.AI.Crawling;
using CrestApps.Core.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Tooling.Instances.Documentation;

/// <summary>
/// Convenience registration for the built-in documentation search tool instance sources. Each source is a
/// developer-authored blueprint that users configure one or more times as <see cref="Tooling.AIToolInstance"/>
/// catalog entries, producing one callable documentation search function per configured site. The sources
/// are registered on the tool instances builder so they can be persisted and managed through a store or UI.
/// </summary>
public static class DocumentationToolInstanceServiceCollectionExtensions
{
    /// <summary>
    /// Registers all built-in documentation search sources (sitemap crawling, prebuilt JSON search index,
    /// and Algolia DocSearch) on the tool instances builder.
    /// </summary>
    /// <param name="builder">The tool instances builder.</param>
    /// <returns>The tool instances builder, for chaining.</returns>
    public static CrestAppsAIToolInstancesBuilder AddDocumentationSearchSources(this CrestAppsAIToolInstancesBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder
            .AddSitemapDocumentationSource()
            .AddSearchIndexDocumentationSource()
            .AddAlgoliaDocumentationSource()
            .AddWebsiteSearchSource();

        return builder;
    }

    /// <summary>
    /// Registers the sitemap crawling documentation search source on the tool instances builder so users
    /// can create configured instances that search a public site through its <c>sitemap.xml</c>.
    /// </summary>
    /// <param name="builder">The tool instances builder.</param>
    /// <param name="configure">An optional delegate used to override the source display metadata.</param>
    /// <returns>The tool instances builder, for chaining.</returns>
    public static CrestAppsAIToolInstancesBuilder AddSitemapDocumentationSource(
        this CrestAppsAIToolInstancesBuilder builder,
        Action<AIToolInstanceSourceEntry> configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        AddSharedServices(builder);

        builder.AddSource<SitemapDocumentationToolSource>(DocumentationToolConstants.SitemapSourceName, entry =>
        {
            entry.DisplayName = new LocalizedString(DocumentationToolConstants.SitemapSourceName, "Documentation search (sitemap)");
            entry.Description = new LocalizedString(
                DocumentationToolConstants.SitemapSourceName,
                "Searches a documentation site by crawling its sitemap.xml (for example a public Docusaurus site).");
            entry.Category = new LocalizedString(DocumentationToolConstants.Category, DocumentationToolConstants.Category);

            // Documentation search reads public pages, so a person may open it to anyone.
            entry.Access = new AIToolInstanceSourceAccess
            {
                MinimumKind = AIToolKind.Read,
                AllowsAnyone = true,
            };

            configure?.Invoke(entry);
        });

        return builder;
    }

    /// <summary>
    /// Registers the prebuilt JSON search index documentation search source on the tool instances builder
    /// so users can create configured instances that search a site publishing a <c>search_index.json</c>.
    /// </summary>
    /// <param name="builder">The tool instances builder.</param>
    /// <param name="configure">An optional delegate used to override the source display metadata.</param>
    /// <returns>The tool instances builder, for chaining.</returns>
    public static CrestAppsAIToolInstancesBuilder AddSearchIndexDocumentationSource(
        this CrestAppsAIToolInstancesBuilder builder,
        Action<AIToolInstanceSourceEntry> configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        AddSharedServices(builder);

        builder.AddSource<SearchIndexDocumentationToolSource>(DocumentationToolConstants.SearchIndexSourceName, entry =>
        {
            entry.DisplayName = new LocalizedString(DocumentationToolConstants.SearchIndexSourceName, "Documentation search (search index)");
            entry.Description = new LocalizedString(
                DocumentationToolConstants.SearchIndexSourceName,
                "Searches a documentation site that publishes a prebuilt JSON search index. MkDocs and Docusaurus (Lunr) " +
                "indexes are both understood, and which one a site publishes is detected, so there is no format to choose.");
            entry.Category = new LocalizedString(DocumentationToolConstants.Category, DocumentationToolConstants.Category);

            // Documentation search reads public pages, so a person may open it to anyone.
            entry.Access = new AIToolInstanceSourceAccess
            {
                MinimumKind = AIToolKind.Read,
                AllowsAnyone = true,
            };

            configure?.Invoke(entry);
        });

        return builder;
    }

    /// <summary>
    /// Registers the Algolia DocSearch documentation search source on the tool instances builder so users
    /// can create configured instances that query the hosted Algolia DocSearch API.
    /// </summary>
    /// <param name="builder">The tool instances builder.</param>
    /// <param name="configure">An optional delegate used to override the source display metadata.</param>
    /// <returns>The tool instances builder, for chaining.</returns>
    public static CrestAppsAIToolInstancesBuilder AddAlgoliaDocumentationSource(
        this CrestAppsAIToolInstancesBuilder builder,
        Action<AIToolInstanceSourceEntry> configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        AddSharedServices(builder);

        builder.AddSource<AlgoliaDocumentationToolSource>(DocumentationToolConstants.AlgoliaSourceName, entry =>
        {
            entry.DisplayName = new LocalizedString(DocumentationToolConstants.AlgoliaSourceName, "Documentation search (Algolia DocSearch)");
            entry.Description = new LocalizedString(
                DocumentationToolConstants.AlgoliaSourceName,
                "Searches a documentation site through the hosted Algolia DocSearch query API.");
            entry.Category = new LocalizedString(DocumentationToolConstants.Category, DocumentationToolConstants.Category);

            // Documentation search reads public pages, so a person may open it to anyone.
            entry.Access = new AIToolInstanceSourceAccess
            {
                MinimumKind = AIToolKind.Read,
                AllowsAnyone = true,
            };

            configure?.Invoke(entry);
        });

        return builder;
    }

    /// <summary>
    /// Registers the live website search source on the tool instances builder so users can create
    /// configured instances that query a site's own search API (for example the WordPress REST
    /// <c>wp-json/wp/v2/search</c> endpoint) instead of crawling the site.
    /// </summary>
    /// <param name="builder">The tool instances builder.</param>
    /// <param name="configure">An optional delegate used to override the source display metadata.</param>
    /// <returns>The tool instances builder, for chaining.</returns>
    public static CrestAppsAIToolInstancesBuilder AddWebsiteSearchSource(
        this CrestAppsAIToolInstancesBuilder builder,
        Action<AIToolInstanceSourceEntry> configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        AddSharedServices(builder);

        builder.AddSource<WebsiteSearchToolSource>(DocumentationToolConstants.WebsiteSearchSourceName, entry =>
        {
            entry.DisplayName = new LocalizedString(DocumentationToolConstants.WebsiteSearchSourceName, "Website search (live API)");
            entry.Description = new LocalizedString(
                DocumentationToolConstants.WebsiteSearchSourceName,
                "Searches a site through its own search API (defaults to the WordPress REST search endpoint) instead of crawling it.");
            entry.Category = new LocalizedString(DocumentationToolConstants.Category, DocumentationToolConstants.Category);

            // Documentation search reads public pages, so a person may open it to anyone.
            entry.Access = new AIToolInstanceSourceAccess
            {
                MinimumKind = AIToolKind.Read,
                AllowsAnyone = true,
            };

            configure?.Invoke(entry);
        });

        return builder;
    }

    private static void AddSharedServices(CrestAppsAIToolInstancesBuilder builder)
    {
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<IDocumentationSourceMaterializer, DefaultDocumentationSourceMaterializer>();
        builder.Services.TryAddSingleton<ISitemapCrawler, SitemapCrawler>();

        builder.Services
            .AddHttpClient(DocumentationToolConstants.HttpClientName, (services, client) =>
            {
                // Many hosts (Cloudflare and other WAFs) reject requests without a User-Agent, usually when
                // they come from a hosting provider such as Azure rather than a residential address. The
                // rejected index or page then reads as an empty corpus, and every search returns no results.
                // The client always presents one, which the application can set through
                // DocumentationSearchOptions. A 30 second timeout keeps a slow or unresponsive site from
                // stalling a search indefinitely.
                //
                // Every documentation source registers this client, and each registration adds this action
                // again, so it runs once per source. A User-Agent that is already there is kept rather than
                // repeated.
                if (client.DefaultRequestHeaders.UserAgent.Count == 0)
                {
                    var userAgent = services.GetService<IOptions<DocumentationSearchOptions>>()?.Value.UserAgent;

                    if (string.IsNullOrWhiteSpace(userAgent) || !client.DefaultRequestHeaders.UserAgent.TryParseAdd(userAgent))
                    {
                        client.DefaultRequestHeaders.UserAgent.ParseAdd(DocumentationSearchOptions.DefaultUserAgent);
                    }
                }

                client.Timeout = TimeSpan.FromSeconds(30);
            })
            .ConfigurePrimaryHttpMessageHandler((handler, _) => ConfigurePrimaryHandler(handler));
    }

    /// <summary>
    /// Turns on automatic decompression and redirects on the documentation client's primary handler.
    /// </summary>
    /// <param name="handler">The primary handler the factory built for the client.</param>
    /// <remarks>
    /// Search indexes, sitemaps and pages are commonly served compressed, and sites redirect requests such as
    /// <c>/sitemap.xml</c>. The handler the factory already built is adjusted rather than replaced, so settings a
    /// host applies to every client through <c>ConfigureHttpClientDefaults</c>, such as a proxy, still apply here.
    /// A handler type other than the two built-in ones is left as the host made it.
    /// </remarks>
    private static void ConfigurePrimaryHandler(HttpMessageHandler handler)
    {
        const DecompressionMethods decompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli;

        switch (handler)
        {
            case SocketsHttpHandler socketsHandler:
                socketsHandler.AutomaticDecompression = decompression;
                socketsHandler.AllowAutoRedirect = true;
                break;

            case HttpClientHandler clientHandler:
                clientHandler.AutomaticDecompression = decompression;
                clientHandler.AllowAutoRedirect = true;
                break;
        }
    }
}
