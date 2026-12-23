using CrestApps.Core.AI.A2A.Functions;
using CrestApps.Core.AI.A2A.Handlers;
using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.A2A.Services;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Connections;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Builders;
using CrestApps.Core.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.A2A;

/// <summary>
/// Provides extension methods for service Collection.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Adds core 2 a client.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIA2AClient(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // A remote host's answer is read into memory: its size is capped, so a host cannot exhaust the application's
        // memory with an agent card or a reply. Streamed replies are read event by event and are not buffered whole.
        services.AddHttpClient(A2AConstants.HttpClientName, client => client.MaxResponseContentBufferSize = A2AConstants.MaxResponseContentBytes)
            .AddStandardResilienceHandler();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<HttpClientFactoryOptions>, A2AHttpClientOptionsSetup>());

        services.AddMemoryCache();
        services.TryAddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAICompletionContextBuilderHandler, A2AAICompletionContextBuilderHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IToolRegistryProvider, A2AToolRegistryProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ICatalogEntryHandler<A2AConnection>, A2AConnectionAccessCatalogHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAIConnectionSelectionFilter, A2AConnectionSelectionFilter>());
        services.TryAddSingleton<IA2AAgentCardCacheService, DefaultA2AAgentCardCacheService>();
        services.TryAddScoped<IA2AConnectionAuthService, DefaultA2AConnectionAuthService>();

        // The discovery tools tell of the agents, A2A connections and tools the request offers, so they are offered only
        // when it has A2A connections or names agents, and each call reads that request's selection.
        services.AddCoreAITool<ListAvailableAgentsFunction>(ListAvailableAgentsFunction.TheName)
            .WithPurpose(AIToolPurposes.AgentDiscovery)
            .AnonymousSafe();

        services.AddCoreAITool<FindAgentForTaskFunction>(FindAgentForTaskFunction.TheName)
            .WithPurpose(AIToolPurposes.AgentDiscovery)
            .AnonymousSafe();

        services.AddCoreAITool<FindToolsForTaskFunction>(FindToolsForTaskFunction.TheName)
            .WithPurpose(AIToolPurposes.AgentDiscovery)
            .AnonymousSafe();

        return services;
    }

    /// <summary>
    /// Adds 2 a client.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">The configure.</param>
    public static CrestAppsAISuiteBuilder AddA2AClient(this CrestAppsAISuiteBuilder builder, Action<CrestAppsA2AClientBuilder> configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddCoreAIA2AClient();

        if (configure is not null)
        {
            configure(new CrestAppsA2AClientBuilder(builder.Services));
        }

        return builder;
    }
}
