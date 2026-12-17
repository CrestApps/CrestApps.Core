using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CrestApps.Core.DataIngestion;

/// <summary>
/// Registration helpers for the data ingestion primitives.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="HtmlToMarkdownConverter"/> as the singleton <see cref="IHtmlToMarkdownConverter"/>.
    /// Registration is idempotent and keeps a converter registered earlier.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection.</returns>
    public static IServiceCollection AddCoreHtmlToMarkdownConverter(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IHtmlToMarkdownConverter, HtmlToMarkdownConverter>();

        return services;
    }
}
