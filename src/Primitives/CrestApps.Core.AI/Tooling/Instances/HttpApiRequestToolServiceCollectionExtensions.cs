using CrestApps.Core.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Tooling.Instances;

/// <summary>
/// Convenience registration for the built-in <see cref="HttpApiRequestToolInstanceSource"/>, a generic
/// "call any HTTP API" tool that users configure per instance (endpoint, HTTP method, authentication, and
/// static headers). The AI model only supplies the open arguments the instance's settings allow.
/// </summary>
public static class HttpApiRequestToolServiceCollectionExtensions
{
    /// <summary>
    /// Registers the named <see cref="System.Net.Http.HttpClient"/> and the built-in HTTP API request
    /// source on the tool instances builder so users can create configured instances from it. The client's
    /// requests carry each instance's credential, so it neither follows redirects nor keeps cookies, whatever
    /// primary handler a host sets for it.
    /// </summary>
    /// <param name="builder">The tool instances builder.</param>
    /// <param name="configure">
    /// An optional delegate used to override the source display metadata (display name, description,
    /// category). Sensible defaults are applied when not overridden.
    /// </param>
    /// <returns>The tool instances builder, for chaining.</returns>
    public static CrestAppsAIToolInstancesBuilder AddHttpApiRequestSource(
        this CrestAppsAIToolInstancesBuilder builder,
        Action<AIToolInstanceSourceEntry> configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddHttpClient(HttpApiRequestToolConstants.HttpClientName);
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<HttpClientFactoryOptions>, HttpApiRequestHttpClientOptionsSetup>());

        builder.AddSource<HttpApiRequestToolInstanceSource>(HttpApiRequestToolConstants.SourceName, entry =>
        {
            entry.DisplayName = new LocalizedString(HttpApiRequestToolConstants.SourceName, "HTTP API Request");
            entry.Description = new LocalizedString(
                HttpApiRequestToolConstants.SourceName,
                "Calls an external HTTP API using preconfigured settings (endpoint, authentication, headers).");
            entry.Category = new LocalizedString("Integrations", "Integrations");

            // Advertise the placements this source knows how to honor, which is what enables the
            // parameter editor for instances built from it.
            entry.Parameters = HttpApiRequestParameterBindings.CreateCapabilities();

            // A request leaves the site with stored credentials, so it reaches the outside world at least, and a DELETE
            // destroys data. Nobody may open an instance to anyone unless the host allows it here, on purpose.
            entry.Access = new AIToolInstanceSourceAccess
            {
                MinimumKind = AIToolKind.External,
                MinimumKindResolver = GetMinimumKind,
                AllowsAnyone = false,
            };

            configure?.Invoke(entry);
        });

        return builder;
    }

    /// <summary>
    /// Gets the kind an HTTP API request instance is at least, from its HTTP method: <see cref="AIToolKind.Destructive"/>
    /// for <c>DELETE</c>, otherwise <see cref="AIToolKind.External"/> (a request that changes data, such as <c>POST</c>,
    /// <c>PUT</c> or <c>PATCH</c>, also writes, and <see cref="AIToolKind.External"/> ranks above
    /// <see cref="AIToolKind.Write"/>).
    /// </summary>
    /// <param name="instance">The instance.</param>
    /// <returns>The kind.</returns>
    public static AIToolKind GetMinimumKind(AIToolInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);

        var method = instance.GetOrCreate<HttpApiRequestToolSettings>().HttpMethod;

        return string.Equals(method?.Trim(), "DELETE", StringComparison.OrdinalIgnoreCase)
            ? AIToolKind.Destructive
            : AIToolKind.External;
    }
}
