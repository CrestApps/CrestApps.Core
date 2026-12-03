using CrestApps.Core.AI;
using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.Chat;
using CrestApps.Core.AI.Chat.Services;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.DataSources;
using CrestApps.Core.AI.Documents;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Memory;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Security;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Builders;
using CrestApps.Core.Data.YesSql.Indexes;
using CrestApps.Core.Data.YesSql.Indexes.A2A;
using CrestApps.Core.Data.YesSql.Indexes.AI;
using CrestApps.Core.Data.YesSql.Indexes.AIChat;
using CrestApps.Core.Data.YesSql.Indexes.AIMemory;
using CrestApps.Core.Data.YesSql.Indexes.ChatInteractions;
using CrestApps.Core.Data.YesSql.Indexes.DataSources;
using CrestApps.Core.Data.YesSql.Indexes.FileSources;
using CrestApps.Core.Data.YesSql.Indexes.Indexing;
using CrestApps.Core.Data.YesSql.Indexes.Knowledge;
using CrestApps.Core.Data.YesSql.Indexes.Mcp;
using CrestApps.Core.Data.YesSql.Indexes.Tooling;
using CrestApps.Core.Data.YesSql.Indexes.WebCrawlers;
using CrestApps.Core.Data.YesSql.Services;
using CrestApps.Core.Infrastructure.Indexing;
using CrestApps.Core.Models;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using YesSql;
using YesSql.Indexes;
using ISession = YesSql.ISession;

namespace CrestApps.Core.Data.YesSql;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Adds core yes sql data store.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">The delegate used to configure.</param>
    public static IServiceCollection AddCoreYesSqlDataStore(this IServiceCollection services, Func<Configuration, IConfiguration> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        services.AddOptions<YesSqlStoreOptions>();

        services.AddSingleton(sp =>
        {
            var config = configure(new Configuration());

            var store = StoreFactory.CreateAndInitializeAsync(config).GetAwaiter().GetResult();
            var options = sp.GetRequiredService<IOptions<YesSqlStoreOptions>>().Value;
            var indexGroups = sp.GetServices<IIndexProvider>()
                .GroupBy(index => index.CollectionName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var initializedCollections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(options.AICollectionName))
            {
                store.InitializeCollectionAsync(options.AICollectionName).GetAwaiter().GetResult();
                initializedCollections.Add(options.AICollectionName);
            }

            if (!string.IsNullOrWhiteSpace(options.AIDocsCollectionName))
            {
                store.InitializeCollectionAsync(options.AIDocsCollectionName).GetAwaiter().GetResult();
                initializedCollections.Add(options.AIDocsCollectionName);
            }

            if (!string.IsNullOrWhiteSpace(options.AIMemoryCollectionName))
            {
                store.InitializeCollectionAsync(options.AIMemoryCollectionName).GetAwaiter().GetResult();
                initializedCollections.Add(options.AIMemoryCollectionName);
            }

            if (!string.IsNullOrWhiteSpace(options.DefaultCollectionName))
            {
                store.InitializeCollectionAsync(options.DefaultCollectionName).GetAwaiter().GetResult();
                initializedCollections.Add(options.DefaultCollectionName);
            }

            foreach (var group in indexGroups)
            {
                if (!string.IsNullOrWhiteSpace(group.Key) && initializedCollections.Add(group.Key))
                {
                    store.InitializeCollectionAsync(group.Key).GetAwaiter().GetResult();
                }

                store.RegisterIndexes(group, string.IsNullOrWhiteSpace(group.Key) ? null : group.Key);
            }

            return store;
        });

        services.AddScoped(sp => sp.GetRequiredService<IStore>().CreateSession());
        services.AddScoped<IStoreCommitter, YesSqlStoreCommitter>();
        services.Replace(ServiceDescriptor.Singleton<IKeyedHashKeyStore, YesSqlKeyedHashKeyStore>());
        services.AddCatalogManagers();

        return services;
    }

    /// <summary>
    /// Adds yes sql data store.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">The configure.</param>
    public static CrestAppsCoreBuilder AddYesSqlDataStore(this CrestAppsCoreBuilder builder, Func<Configuration, IConfiguration> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        builder.Services.AddCoreYesSqlDataStore(configure);

        return builder;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the core AI services feature on the AI suite builder.
    /// This includes catalogs for <see cref="AIProfile"/>, <see cref="AIProfileTemplate"/>,
    /// multi-source binding sources for <see cref="AIProviderConnection"/> and <see cref="AIDeployment"/>,
    /// and the chat session stores (<see cref="IAIChatSessionManager"/> and <see cref="IAIChatSessionPromptStore"/>).
    /// </summary>
    /// <param name="builder">The builder.</param>
    public static CrestAppsAISuiteBuilder AddYesSqlStores(this CrestAppsAISuiteBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddCoreAIServicesStoresYesSql();
        builder.Services.AddCoreAIProfileTemplateStoresYesSql();
        builder.Services.AddCoreAIChatSessionStoresYesSql();

        return builder;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the AI persona feature on the persona builder.
    /// This includes a catalog for <see cref="AIPersona"/>.
    /// </summary>
    /// <param name="builder">The builder.</param>
    public static CrestAppsAIPersonasBuilder AddYesSqlStores(this CrestAppsAIPersonasBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddCoreAIPersonaStoresYesSql();

        return builder;
    }

    /// <summary>
    /// Registers the YesSql-backed store for the AI profile versions feature on its builder.
    /// </summary>
    /// <param name="builder">The builder.</param>
    public static CrestAppsAIProfileVersionsBuilder AddYesSqlStores(this CrestAppsAIProfileVersionsBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddCoreAIProfileVersionStoresYesSql();

        return builder;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the A2A client feature on the A2A client builder.
    /// This includes a catalog for <see cref="A2AConnection"/>.
    /// </summary>
    /// <param name="builder">The builder.</param>
    public static CrestAppsA2AClientBuilder AddYesSqlStores(this CrestAppsA2AClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddCoreAIA2AClientStoresYesSql();

        return builder;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the MCP client feature on the MCP client builder.
    /// This includes a catalog for <see cref="McpConnection"/>.
    /// </summary>
    /// <param name="builder">The builder.</param>
    public static CrestAppsMcpClientBuilder AddYesSqlStores(this CrestAppsMcpClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddCoreAIMcpClientStoresYesSql();

        return builder;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the MCP server feature on the MCP server builder.
    /// This includes catalogs for <see cref="McpPrompt"/> and <see cref="McpResource"/>.
    /// </summary>
    /// <param name="builder">The builder.</param>
    public static CrestAppsMcpServerBuilder AddYesSqlStores(this CrestAppsMcpServerBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddCoreAIMcpServerStoresYesSql();

        return builder;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the chat interactions feature on the chat interactions builder.
    /// This includes a catalog for <see cref="ChatInteraction"/> and <see cref="IChatInteractionPromptStore"/>.
    /// </summary>
    /// <param name="builder">The builder.</param>
    public static CrestAppsChatInteractionsBuilder AddYesSqlStores(this CrestAppsChatInteractionsBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddCoreAIChatInteractionStoresYesSql();

        return builder;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the document processing feature on the document processing builder.
    /// This includes <see cref="IAIDocumentStore"/>, <see cref="IAIDocumentChunkStore"/>,
    /// and <see cref="IAIDataSourceStore"/>.
    /// </summary>
    /// <param name="builder">The builder.</param>
    public static CrestAppsDocumentProcessingBuilder AddYesSqlStores(this CrestAppsDocumentProcessingBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddCoreAIDocumentProcessingStoresYesSql();
        builder.Services.AddCoreAIDataSourceStoresYesSql();

        return builder;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the AI memory feature on the AI memory builder.
    /// This includes <see cref="IAIMemoryStore"/>.
    /// </summary>
    /// <param name="builder">The builder.</param>
    public static CrestAppsAIMemoryBuilder AddYesSqlStores(this CrestAppsAIMemoryBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddCoreAIMemoryStoresYesSql();

        return builder;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the indexing services feature on the indexing builder.
    /// This includes <see cref="ISearchIndexProfileStore"/> and the <see cref="SearchIndexProfileIndexProvider"/>.
    /// </summary>
    /// <param name="builder">The builder.</param>
    public static CrestAppsIndexingBuilder AddYesSqlStores(this CrestAppsIndexingBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddCoreIndexingStoresYesSql();

        return builder;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the AI tool instances feature on the tool instances builder.
    /// This includes a named-source document catalog for <see cref="AIToolInstance"/> and its index provider.
    /// </summary>
    /// <param name="builder">The builder.</param>
    public static CrestAppsAIToolInstancesBuilder AddYesSqlStores(this CrestAppsAIToolInstancesBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddCoreAIToolInstanceStoresYesSql();

        return builder;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the AI tool instances feature.
    /// This includes a named-source document catalog for <see cref="AIToolInstance"/> and its index provider.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIToolInstanceStoresYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        AddYesSqlNamedSourceDocumentCatalog<AIToolInstance, AIToolInstanceIndex>(services, static o => o.AICollectionName);

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, AIToolInstanceIndexProvider>());

        return services;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the core AI services feature.
    /// This includes a catalog for <see cref="AIProfile"/>
    /// and multi-source binding sources for <see cref="AIProviderConnection"/> and <see cref="AIDeployment"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIServicesStoresYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.RemoveAll<IAIProfileStore>();
        services.RemoveAll<ICatalog<AIProfile>>();
        services.RemoveAll<INamedCatalog<AIProfile>>();
        services.RemoveAll<ISourceCatalog<AIProfile>>();
        services.RemoveAll<INamedSourceCatalog<AIProfile>>();

        services.AddScoped<YesSqlAIProfileStore>();
        services.AddScoped<IAIProfileStore>(sp => sp.GetRequiredService<YesSqlAIProfileStore>());
        services.AddScoped<ICatalog<AIProfile>>(sp => sp.GetRequiredService<YesSqlAIProfileStore>());
        services.AddScoped<INamedCatalog<AIProfile>>(sp => sp.GetRequiredService<YesSqlAIProfileStore>());
        services.AddScoped<ISourceCatalog<AIProfile>>(sp => sp.GetRequiredService<YesSqlAIProfileStore>());
        services.AddScoped<INamedSourceCatalog<AIProfile>>(sp => sp.GetRequiredService<YesSqlAIProfileStore>());
        AddYesSqlNamedSourceBindingSource<AIProviderConnection, AIProviderConnectionIndex>(services, static o => o.AICollectionName);
        AddYesSqlNamedSourceBindingSource<AIDeployment, AIDeploymentIndex>(services, static o => o.AICollectionName);

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, AIProfileIndexProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, AIProviderConnectionIndexProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, AIDeploymentIndexProvider>());

        return services;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the AI profile template feature.
    /// This includes a catalog for <see cref="AIProfileTemplate"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIProfileTemplateStoresYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        AddYesSqlNamedSourceDocumentCatalog<AIProfileTemplate, AIProfileTemplateIndex>(services, static o => o.AICollectionName);

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, AIProfileTemplateIndexProvider>());

        return services;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the AI persona feature.
    /// This includes a catalog for <see cref="AIPersona"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIPersonaStoresYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        AddYesSqlNamedDocumentCatalog<AIPersona, AIPersonaIndex>(services, static o => o.AICollectionName);

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, AIPersonaIndexProvider>());

        return services;
    }

    /// <summary>
    /// Registers the YesSql-backed <see cref="IAIProfileVersionStore"/> and the
    /// <see cref="AIProfileVersionIndexProvider"/>. Create the index table with
    /// <see cref="AIProfileVersionIndexSchemaBuilderExtensions.CreateAIProfileVersionIndexSchemaAsync"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIProfileVersionStoresYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.Replace(ServiceDescriptor.Scoped<IAIProfileVersionStore, YesSqlAIProfileVersionStore>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, AIProfileVersionIndexProvider>());

        return services;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the indexing services feature.
    /// This includes <see cref="ISearchIndexProfileStore"/> and the <see cref="SearchIndexProfileIndexProvider"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreIndexingStoresYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.Replace(ServiceDescriptor.Scoped<ISearchIndexProfileStore, YesSqlSearchIndexProfileStore>());

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, SearchIndexProfileIndexProvider>());

        return services;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the A2A client feature.
    /// This includes a catalog for <see cref="A2AConnection"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIA2AClientStoresYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        AddYesSqlDocumentCatalog<A2AConnection, A2AConnectionIndex>(services, static o => o.AICollectionName);

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, A2AConnectionIndexProvider>());

        return services;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the MCP client feature.
    /// This includes a catalog for <see cref="McpConnection"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIMcpClientStoresYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        AddYesSqlSourceDocumentCatalog<McpConnection, McpConnectionIndex>(services, static o => o.AICollectionName);

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, McpConnectionIndexProvider>());

        return services;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the MCP server feature.
    /// This includes catalogs for <see cref="McpPrompt"/> and <see cref="McpResource"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIMcpServerStoresYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        AddYesSqlNamedDocumentCatalog<McpPrompt, McpPromptIndex>(services, static o => o.AICollectionName);
        AddYesSqlSourceDocumentCatalog<McpResource, McpResourceIndex>(services, static o => o.AICollectionName);

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, McpPromptIndexProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, McpResourceIndexProvider>());

        return services;
    }

    /// <summary>
    /// Registers all YesSql-backed stores for the AI chat sessions feature.
    /// This is a convenience method that registers the core chat session stores
    /// (<see cref="IAIChatSessionManager"/> and <see cref="IAIChatSessionPromptStore"/>)
    /// plus the optional metrics, completion usage, and extracted data index providers.
    /// Implementations that need finer-grained control (e.g., Orchard Core) can call
    /// the individual extension methods instead.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIChatSessionStoresYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddCoreAIChatSessionBaseStoresYesSql();
        services.AddCoreAIChatSessionMetricsStoresYesSql();
        services.AddCoreAICompletionUsageStoresYesSql();
        services.AddCoreAIChatSessionExtractedDataStoresYesSql();

        return services;
    }

    /// <summary>
    /// Registers the core YesSql-backed chat session stores:
    /// <see cref="IAIChatSessionManager"/> and <see cref="IAIChatSessionPromptStore"/>,
    /// along with the <see cref="AIChatSessionIndexProvider"/> and <see cref="AIChatSessionPromptIndexProvider"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIChatSessionBaseStoresYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IAIVisitorIdentityResolver, NullAIVisitorIdentityResolver>();
        services.AddScoped<IAIChatSessionManager, YesSqlAIChatSessionManager>();
        services.AddScoped<IAIChatSessionStore, YesSqlAIChatSessionStore>();
        services.AddScoped<IAIChatSessionPromptStore, YesSqlAIChatSessionPromptStore>();

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, AIChatSessionIndexProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, AIChatSessionPromptIndexProvider>());

        return services;
    }

    /// <summary>
    /// Registers the YesSql <see cref="AIChatSessionMetricsIndexProvider"/> for the chat session analytics feature.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIChatSessionMetricsStoresYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.Replace(ServiceDescriptor.Scoped<IAIChatSessionEventStore, YesSqlAIChatSessionEventStore>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, AIChatSessionMetricsIndexProvider>());

        return services;
    }

    /// <summary>
    /// Registers the YesSql <see cref="AICompletionUsageIndexProvider"/> for the AI completion usage tracking feature.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAICompletionUsageStoresYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.Replace(ServiceDescriptor.Scoped<IAICompletionUsageStore, YesSqlAICompletionUsageStore>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, AICompletionUsageIndexProvider>());

        return services;
    }

    /// <summary>
    /// Registers the YesSql <see cref="AIChatSessionExtractedDataIndexProvider"/> for the chat session extracted data feature.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIChatSessionExtractedDataStoresYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.Replace(ServiceDescriptor.Scoped<IAIChatSessionExtractedDataStore, YesSqlAIChatSessionExtractedDataStore>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAIChatSessionExtractedDataRecorder, DefaultAIChatSessionExtractedDataRecorder>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, AIChatSessionExtractedDataIndexProvider>());

        return services;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the document processing feature.
    /// This includes <see cref="IAIDocumentStore"/> and <see cref="IAIDocumentChunkStore"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIDocumentProcessingStoresYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddScoped<IAIDocumentStore, YesSqlAIDocumentStore>();
        services.AddScoped<IAIDocumentChunkStore, YesSqlAIDocumentChunkStore>();

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, AIDocumentIndexProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, AIDocumentChunkIndexProvider>());

        return services;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the data source RAG feature.
    /// This includes <see cref="IAIDataSourceStore"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIDataSourceStoresYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<IAIDataSourceStore, YesSqlAIDataSourceStore>();
        services.AddScoped<ICatalog<AIDataSource>>(sp => sp.GetRequiredService<IAIDataSourceStore>());
        services.AddScoped<ISourceCatalog<AIDataSource>>(sp => sp.GetRequiredService<IAIDataSourceStore>());

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, AIDataSourceIndexProvider>());

        return services;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the knowledge objects an ingestion run produces.
    /// This includes <see cref="IKnowledgeObjectStore"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <remarks>
    /// Knowledge objects are where ingested text, figures, charts and tables land, so every feature that
    /// runs the ingestion pipeline needs this store: both the web crawlers and the file sources call it.
    /// It is safe to call twice, which is why the catalog registrations go through <c>TryAdd</c>.
    /// </remarks>
    public static IServiceCollection AddCoreKnowledgeStoresYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<IKnowledgeObjectStore, YesSqlKnowledgeObjectStore>();
        services.TryAddScoped<ICatalog<KnowledgeObject>>(sp => sp.GetRequiredService<IKnowledgeObjectStore>());
        services.TryAddScoped<ISourceCatalog<KnowledgeObject>>(sp => sp.GetRequiredService<IKnowledgeObjectStore>());

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, KnowledgeObjectIndexProvider>());

        return services;
    }

    /// <summary>
    /// Registers the YesSql-backed per-item state an ingestion run keeps.
    /// This includes <see cref="IIngestionItemStateStore"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <remarks>
    /// The ingestion run service records what it read from a source here, whichever feature owns the source,
    /// so both the web crawlers and the file sources call it. It is safe to call twice, which is why the
    /// catalog registrations go through <c>TryAdd</c>.
    /// </remarks>
    public static IServiceCollection AddCoreIngestionItemStateStoreYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<IIngestionItemStateStore, YesSqlIngestionItemStateStore>();
        services.TryAddScoped<ICatalog<IngestionItemState>>(sp => sp.GetRequiredService<IIngestionItemStateStore>());
        services.TryAddScoped<ISourceCatalog<IngestionItemState>>(sp => sp.GetRequiredService<IIngestionItemStateStore>());

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, IngestionItemStateIndexProvider>());

        return services;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the web-crawlers feature.
    /// This includes <see cref="IWebCrawlerStore"/>, <see cref="IWebCrawlStateStore"/> and
    /// <see cref="IIngestionItemStateStore"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <remarks>
    /// A crawler that feeds an ingested data source is read by the shared ingestion run service, which keeps
    /// its progress as per-item state. That store is registered here as well as by the file sources, so a
    /// host with web crawlers alone can build the run service.
    /// </remarks>
    public static IServiceCollection AddCoreWebCrawlerStoresYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<IWebCrawlerStore, YesSqlWebCrawlerStore>();
        services.AddScoped<ICatalog<WebCrawler>>(sp => sp.GetRequiredService<IWebCrawlerStore>());
        services.AddScoped<ISourceCatalog<WebCrawler>>(sp => sp.GetRequiredService<IWebCrawlerStore>());

        services.TryAddScoped<IWebCrawlStateStore, YesSqlWebCrawlStateStore>();
        services.AddScoped<ICatalog<WebCrawlState>>(sp => sp.GetRequiredService<IWebCrawlStateStore>());
        services.AddScoped<ISourceCatalog<WebCrawlState>>(sp => sp.GetRequiredService<IWebCrawlStateStore>());

        services.AddCoreIngestionItemStateStoreYesSql();
        services.AddCoreKnowledgeStoresYesSql();

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, WebCrawlerIndexProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, WebCrawlStateIndexProvider>());

        return services;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the file-sources feature.
    /// This includes <see cref="IFileSourceStore"/> and <see cref="IIngestionItemStateStore"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <remarks>
    /// File sources are their own records in their own tables. They were once stored beside web crawlers and
    /// told apart by whether their source happened to name a registered connector, so a host that has run an
    /// older build owns moving those records across.
    /// </remarks>
    public static IServiceCollection AddCoreFileSourceStoresYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<IFileSourceStore, YesSqlFileSourceStore>();
        services.AddScoped<ICatalog<FileSource>>(sp => sp.GetRequiredService<IFileSourceStore>());
        services.AddScoped<ISourceCatalog<FileSource>>(sp => sp.GetRequiredService<IFileSourceStore>());

        services.AddCoreIngestionItemStateStoreYesSql();
        services.AddCoreKnowledgeStoresYesSql();

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, FileSourceIndexProvider>());

        return services;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the AI memory feature.
    /// This includes <see cref="IAIMemoryStore"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIMemoryStoresYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddScoped<IAIMemoryStore, YesSqlAIMemoryStore>();

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, AIMemoryEntryIndexProvider>());

        return services;
    }

    /// <summary>
    /// Registers YesSql-backed stores for the chat interactions feature.
    /// This includes a catalog for <see cref="ChatInteraction"/>
    /// and <see cref="IChatInteractionPromptStore"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIChatInteractionStoresYesSql(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        AddYesSqlDocumentCatalog<ChatInteraction, ChatInteractionIndex>(services, static o => o.AICollectionName);
        services.AddScoped<IChatInteractionPromptStore, YesSqlChatInteractionPromptStore>();

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, ChatInteractionIndexProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIndexProvider, ChatInteractionPromptIndexProvider>());

        return services;
    }

    /// <summary>
    /// Adds yes sql document catalogs.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddYesSqlDocumentCatalogs(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped(typeof(ICatalog<>), typeof(DocumentCatalog<,>));
        services.TryAddScoped(typeof(INamedCatalog<>), typeof(NamedDocumentCatalog<,>));
        services.TryAddScoped(typeof(ISourceCatalog<>), typeof(SourceDocumentCatalog<,>));
        services.TryAddScoped(typeof(INamedSourceCatalog<>), typeof(NamedSourceDocumentCatalog<,>));

        return services;
    }

    /// <summary>
    /// Registers a YesSql-backed <see cref="DocumentCatalog{TModel,TIndex}"/> using
    /// the <see cref="YesSqlStoreOptions.DefaultCollectionName"/>.
    /// </summary>
    public static IServiceCollection AddYesSqlDocumentCatalog<TModel, TIndex>(this IServiceCollection services)
        where TModel : CatalogItem
        where TIndex : CatalogItemIndex
    {
        ArgumentNullException.ThrowIfNull(services);

        return AddYesSqlDocumentCatalog<TModel, TIndex>(services, static o => o.DefaultCollectionName);
    }

    /// <summary>
    /// Registers a YesSql-backed <see cref="DocumentCatalog{TModel,TIndex}"/> using
    /// the specified <paramref name="collection"/> name.
    /// </summary>
    public static IServiceCollection AddYesSqlDocumentCatalog<TModel, TIndex>(this IServiceCollection services, string collection = null)
        where TModel : CatalogItem
        where TIndex : CatalogItemIndex
    {
        ArgumentNullException.ThrowIfNull(services);

        services.RemoveAll<ICatalog<TModel>>();
        services.AddScoped<ICatalog<TModel>>(sp =>
        {
            var session = sp.GetRequiredService<ISession>();

            return new DocumentCatalog<TModel, TIndex>(session, collection);
        });

        return services;
    }

    /// <summary>
    /// Registers a YesSql-backed <see cref="NamedDocumentCatalog{TModel,TIndex}"/> using
    /// the <see cref="YesSqlStoreOptions.DefaultCollectionName"/>.
    /// </summary>
    public static IServiceCollection AddYesSqlNamedDocumentCatalog<TModel, TIndex>(this IServiceCollection services)
        where TModel : CatalogItem, INameAwareModel
        where TIndex : CatalogItemIndex, INameAwareIndex
    {
        ArgumentNullException.ThrowIfNull(services);

        return AddYesSqlNamedDocumentCatalog<TModel, TIndex>(services, static o => o.DefaultCollectionName);
    }

    /// <summary>
    /// Registers a YesSql-backed <see cref="NamedDocumentCatalog{TModel,TIndex}"/> using
    /// the specified <paramref name="collection"/> name.
    /// </summary>
    public static IServiceCollection AddYesSqlNamedDocumentCatalog<TModel, TIndex>(this IServiceCollection services, string collection = null)
        where TModel : CatalogItem, INameAwareModel
        where TIndex : CatalogItemIndex, INameAwareIndex
    {
        ArgumentNullException.ThrowIfNull(services);

        services.RemoveAll<ICatalog<TModel>>();
        services.RemoveAll<INamedCatalog<TModel>>();

        services.AddScoped<ICatalog<TModel>>(sp =>
        {
            var session = sp.GetRequiredService<ISession>();

            return new NamedDocumentCatalog<TModel, TIndex>(session, collection);
        });

        services.AddScoped(sp => (INamedCatalog<TModel>)sp.GetRequiredService<ICatalog<TModel>>());

        return services;
    }

    /// <summary>
    /// Registers a YesSql-backed <see cref="SourceDocumentCatalog{TModel,TIndex}"/> using
    /// the <see cref="YesSqlStoreOptions.DefaultCollectionName"/>.
    /// </summary>
    public static IServiceCollection AddYesSqlSourceDocumentCatalog<TModel, TIndex>(this IServiceCollection services)
        where TModel : CatalogItem, ISourceAwareModel
        where TIndex : CatalogItemIndex, ISourceAwareIndex
    {
        ArgumentNullException.ThrowIfNull(services);

        return AddYesSqlSourceDocumentCatalog<TModel, TIndex>(services, static o => o.DefaultCollectionName);
    }

    /// <summary>
    /// Registers a YesSql-backed <see cref="SourceDocumentCatalog{TModel,TIndex}"/> using
    /// the specified <paramref name="collection"/> name.
    /// </summary>
    public static IServiceCollection AddYesSqlSourceDocumentCatalog<TModel, TIndex>(this IServiceCollection services, string collection = null)
        where TModel : CatalogItem, ISourceAwareModel
        where TIndex : CatalogItemIndex, ISourceAwareIndex
    {
        ArgumentNullException.ThrowIfNull(services);

        services.RemoveAll<ICatalog<TModel>>();
        services.RemoveAll<ISourceCatalog<TModel>>();

        services.AddScoped<ICatalog<TModel>>(sp =>
        {
            var session = sp.GetRequiredService<ISession>();

            return new SourceDocumentCatalog<TModel, TIndex>(session, collection);
        });

        services.AddScoped(sp => (ISourceCatalog<TModel>)sp.GetRequiredService<ICatalog<TModel>>());

        return services;
    }

    /// <summary>
    /// Registers a YesSql-backed <see cref="NamedSourceDocumentCatalog{TModel,TIndex}"/> using
    /// the <see cref="YesSqlStoreOptions.DefaultCollectionName"/>.
    /// </summary>
    public static IServiceCollection AddYesSqlNamedSourceDocumentCatalog<TModel, TIndex>(this IServiceCollection services)
        where TModel : CatalogItem, INameAwareModel, ISourceAwareModel
        where TIndex : CatalogItemIndex, INameAwareIndex, ISourceAwareIndex
    {
        ArgumentNullException.ThrowIfNull(services);

        return AddYesSqlNamedSourceDocumentCatalog<TModel, TIndex>(services, static o => o.DefaultCollectionName);
    }

    /// <summary>
    /// Registers a YesSql-backed <see cref="NamedSourceDocumentCatalog{TModel,TIndex}"/> using
    /// the specified <paramref name="collection"/> name.
    /// </summary>
    public static IServiceCollection AddYesSqlNamedSourceDocumentCatalog<TModel, TIndex>(this IServiceCollection services, string collection = null)
        where TModel : CatalogItem, INameAwareModel, ISourceAwareModel
        where TIndex : CatalogItemIndex, INameAwareIndex, ISourceAwareIndex
    {
        ArgumentNullException.ThrowIfNull(services);

        services.RemoveAll<ICatalog<TModel>>();
        services.RemoveAll<INamedCatalog<TModel>>();
        services.RemoveAll<ISourceCatalog<TModel>>();
        services.RemoveAll<INamedSourceCatalog<TModel>>();

        services.AddScoped<ICatalog<TModel>>(sp =>
        {
            var session = sp.GetRequiredService<ISession>();

            return new NamedSourceDocumentCatalog<TModel, TIndex>(session, collection);
        });

        services.AddScoped(sp => (INamedCatalog<TModel>)sp.GetRequiredService<ICatalog<TModel>>());
        services.AddScoped(sp => (ISourceCatalog<TModel>)sp.GetRequiredService<ICatalog<TModel>>());
        services.AddScoped(sp => (INamedSourceCatalog<TModel>)sp.GetRequiredService<ICatalog<TModel>>());

        return services;
    }

    /// <summary>
    /// Adds yes sql named document catalog.
    /// </summary>
    public static IServiceCollection AddYesSqlNamedDocumentCatalog<TModel, TIndex, TService>(this IServiceCollection services)
        where TModel : CatalogItem, INameAwareModel
        where TIndex : CatalogItemIndex, INameAwareIndex
        where TService : class, ICatalog<TModel>
    {
        ArgumentNullException.ThrowIfNull(services);

        services
            .RemoveAll<ICatalog<TModel>>();

        services.TryAddScoped<TService>();

        services
            .AddScoped<ICatalog<TModel>>(sp => sp.GetRequiredService<TService>());

        return services;
    }

    /// <summary>
    /// Adds yes sql document catalog.
    /// </summary>
    public static IServiceCollection AddYesSqlDocumentCatalog<TModel, TIndex, TService>(this IServiceCollection services)
        where TModel : CatalogItem
        where TIndex : CatalogItemIndex
        where TService : class, ICatalog<TModel>
    {
        ArgumentNullException.ThrowIfNull(services);

        services
            .RemoveAll<ICatalog<TModel>>();

        services.TryAddScoped<TService>();

        services.AddScoped<ICatalog<TModel>>(sp => sp.GetRequiredService<TService>());

        return services;
    }

    /// <summary>
    /// Adds yes sql source document catalog.
    /// </summary>
    public static IServiceCollection AddYesSqlSourceDocumentCatalog<TModel, TIndex, TService>(this IServiceCollection services)
        where TModel : CatalogItem, ISourceAwareModel
        where TIndex : CatalogItemIndex, ISourceAwareIndex
        where TService : class, ISourceCatalog<TModel>
    {
        ArgumentNullException.ThrowIfNull(services);

        services
            .RemoveAll<ICatalog<TModel>>()
            .RemoveAll<ISourceCatalog<TModel>>();

        services.TryAddScoped<TService>();

        services
            .AddScoped<ICatalog<TModel>>(sp => sp.GetRequiredService<TService>())
            .AddScoped<ISourceCatalog<TModel>>(sp => sp.GetRequiredService<TService>());

        return services;
    }

    /// <summary>
    /// Adds yes sql named source document catalog.
    /// </summary>
    public static IServiceCollection AddYesSqlNamedSourceDocumentCatalog<TModel, TIndex, TService>(this IServiceCollection services)
        where TModel : CatalogItem, INameAwareModel, ISourceAwareModel
        where TIndex : CatalogItemIndex, INameAwareIndex, ISourceAwareIndex
        where TService : class, INamedSourceCatalog<TModel>
    {
        ArgumentNullException.ThrowIfNull(services);

        services
            .RemoveAll<ICatalog<TModel>>()
            .RemoveAll<INamedCatalog<TModel>>()
            .RemoveAll<ISourceCatalog<TModel>>()
            .RemoveAll<INamedSourceCatalog<TModel>>();

        services.TryAddScoped<TService>();

        services
            .AddScoped<ICatalog<TModel>>(sp => sp.GetRequiredService<TService>())
            .AddScoped<INamedCatalog<TModel>>(sp => sp.GetRequiredService<TService>())
            .AddScoped<ISourceCatalog<TModel>>(sp => sp.GetRequiredService<TService>())
            .AddScoped<INamedSourceCatalog<TModel>>(sp => sp.GetRequiredService<TService>());

        return services;
    }

    /// <summary>
    /// Registers a YesSql-backed <see cref="NamedSourceDocumentCatalog{TModel,TIndex}"/>
    /// as an <see cref="INamedSourceCatalogSource{TModel}"/> binding source for the
    /// multi-source store pattern.
    /// </summary>
    public static IServiceCollection AddYesSqlNamedSourceBindingSource<TModel, TIndex>(this IServiceCollection services)
        where TModel : CatalogItem, INameAwareModel, ISourceAwareModel
        where TIndex : CatalogItemIndex, INameAwareIndex, ISourceAwareIndex
    {
        ArgumentNullException.ThrowIfNull(services);

        return AddYesSqlNamedSourceBindingSource<TModel, TIndex>(services, static o => o.DefaultCollectionName);
    }

    /// <summary>
    /// Registers a YesSql-backed <see cref="NamedSourceDocumentCatalog{TModel,TIndex}"/>
    /// as an <see cref="INamedSourceCatalogSource{TModel}"/> binding source for the
    /// multi-source store pattern, using the specified <paramref name="collection"/> name.
    /// </summary>
    public static IServiceCollection AddYesSqlNamedSourceBindingSource<TModel, TIndex>(this IServiceCollection services, string collection = null)
        where TModel : CatalogItem, INameAwareModel, ISourceAwareModel
        where TIndex : CatalogItemIndex, INameAwareIndex, ISourceAwareIndex
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddScoped(sp =>
        {
            var session = sp.GetRequiredService<ISession>();

            return new NamedSourceDocumentCatalog<TModel, TIndex>(session, collection);
        });
        services.AddScoped<INamedSourceCatalogSource<TModel>>(sp =>
            new WritableCatalogBindingSource<TModel>(sp.GetRequiredService<NamedSourceDocumentCatalog<TModel, TIndex>>()));

        return services;
    }

    /// <summary>
    /// Registers a YesSql-backed <see cref="NamedDocumentCatalog{TModel,TIndex}"/>
    /// as an <see cref="INamedCatalogSource{TModel}"/> binding source for the
    /// multi-source store pattern.
    /// </summary>
    public static IServiceCollection AddYesSqlNamedBindingSource<TModel, TIndex>(this IServiceCollection services)
        where TModel : CatalogItem, INameAwareModel
        where TIndex : CatalogItemIndex, INameAwareIndex
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddScoped<NamedDocumentCatalog<TModel, TIndex>>();
        services.AddScoped<INamedCatalogSource<TModel>>(sp =>
            new WritableNamedCatalogBindingSource<TModel>(sp.GetRequiredService<NamedDocumentCatalog<TModel, TIndex>>()));

        return services;
    }

    /// <summary>
    /// Registers a YesSql-backed <see cref="NamedDocumentCatalog{TModel,TIndex}"/>
    /// as an <see cref="INamedCatalogSource{TModel}"/> binding source for the
    /// multi-source store pattern, using the specified collection.
    /// </summary>
    public static IServiceCollection AddYesSqlNamedBindingSource<TModel, TIndex>(this IServiceCollection services, string collection = null)
        where TModel : CatalogItem, INameAwareModel
        where TIndex : CatalogItemIndex, INameAwareIndex
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddScoped(sp =>
        {
            var session = sp.GetRequiredService<ISession>();

            return new NamedDocumentCatalog<TModel, TIndex>(session, collection);
        });

        services.AddScoped<INamedCatalogSource<TModel>>(sp =>
            new WritableNamedCatalogBindingSource<TModel>(sp.GetRequiredService<NamedDocumentCatalog<TModel, TIndex>>()));

        return services;
    }

    // -- Private catalog helpers with collection selector ----------------------

    private static IServiceCollection AddYesSqlDocumentCatalog<TModel, TIndex>(IServiceCollection services, Func<YesSqlStoreOptions, string> collectionSelector)
        where TModel : CatalogItem
        where TIndex : CatalogItemIndex
    {
        services.RemoveAll<ICatalog<TModel>>();
        services.AddScoped<ICatalog<TModel>>(sp =>
        {
            var session = sp.GetRequiredService<ISession>();
            var options = sp.GetRequiredService<IOptions<YesSqlStoreOptions>>().Value;

            return new DocumentCatalog<TModel, TIndex>(session, collectionSelector(options));
        });

        return services;
    }

    private static IServiceCollection AddYesSqlNamedDocumentCatalog<TModel, TIndex>(IServiceCollection services, Func<YesSqlStoreOptions, string> collectionSelector)
        where TModel : CatalogItem, INameAwareModel
        where TIndex : CatalogItemIndex, INameAwareIndex
    {
        services.RemoveAll<ICatalog<TModel>>();
        services.RemoveAll<INamedCatalog<TModel>>();

        services.AddScoped<ICatalog<TModel>>(sp =>
        {
            var session = sp.GetRequiredService<ISession>();
            var options = sp.GetRequiredService<IOptions<YesSqlStoreOptions>>().Value;

            return new NamedDocumentCatalog<TModel, TIndex>(session, collectionSelector(options));
        });

        services.AddScoped(sp => (INamedCatalog<TModel>)sp.GetRequiredService<ICatalog<TModel>>());

        return services;
    }

    private static IServiceCollection AddYesSqlSourceDocumentCatalog<TModel, TIndex>(IServiceCollection services, Func<YesSqlStoreOptions, string> collectionSelector)
        where TModel : CatalogItem, ISourceAwareModel
        where TIndex : CatalogItemIndex, ISourceAwareIndex
    {
        services.RemoveAll<ICatalog<TModel>>();
        services.RemoveAll<ISourceCatalog<TModel>>();

        services.AddScoped<ICatalog<TModel>>(sp =>
        {
            var session = sp.GetRequiredService<ISession>();
            var options = sp.GetRequiredService<IOptions<YesSqlStoreOptions>>().Value;

            return new SourceDocumentCatalog<TModel, TIndex>(session, collectionSelector(options));
        });

        services.AddScoped(sp => (ISourceCatalog<TModel>)sp.GetRequiredService<ICatalog<TModel>>());

        return services;
    }

    private static IServiceCollection AddYesSqlNamedSourceDocumentCatalog<TModel, TIndex>(IServiceCollection services, Func<YesSqlStoreOptions, string> collectionSelector)
        where TModel : CatalogItem, INameAwareModel, ISourceAwareModel
        where TIndex : CatalogItemIndex, INameAwareIndex, ISourceAwareIndex
    {
        services.RemoveAll<ICatalog<TModel>>();
        services.RemoveAll<INamedCatalog<TModel>>();
        services.RemoveAll<ISourceCatalog<TModel>>();
        services.RemoveAll<INamedSourceCatalog<TModel>>();

        services.AddScoped<ICatalog<TModel>>(sp =>
        {
            var session = sp.GetRequiredService<ISession>();
            var options = sp.GetRequiredService<IOptions<YesSqlStoreOptions>>().Value;

            return new NamedSourceDocumentCatalog<TModel, TIndex>(session, collectionSelector(options));
        });

        services.AddScoped(sp => (INamedCatalog<TModel>)sp.GetRequiredService<ICatalog<TModel>>());
        services.AddScoped(sp => (ISourceCatalog<TModel>)sp.GetRequiredService<ICatalog<TModel>>());
        services.AddScoped(sp => (INamedSourceCatalog<TModel>)sp.GetRequiredService<ICatalog<TModel>>());

        return services;
    }

    private static IServiceCollection AddYesSqlNamedSourceBindingSource<TModel, TIndex>(IServiceCollection services, Func<YesSqlStoreOptions, string> collectionSelector)
        where TModel : CatalogItem, INameAwareModel, ISourceAwareModel
        where TIndex : CatalogItemIndex, INameAwareIndex, ISourceAwareIndex
    {
        services.AddScoped(sp =>
        {
            var session = sp.GetRequiredService<ISession>();
            var options = sp.GetRequiredService<IOptions<YesSqlStoreOptions>>().Value;

            return new NamedSourceDocumentCatalog<TModel, TIndex>(session, collectionSelector(options));
        });

        services.AddScoped<INamedSourceCatalogSource<TModel>>(sp =>
            new WritableCatalogBindingSource<TModel>(sp.GetRequiredService<NamedSourceDocumentCatalog<TModel, TIndex>>()));

        services.RemoveAll<ICatalog<TModel>>();
        services.RemoveAll<INamedCatalog<TModel>>();
        services.RemoveAll<ISourceCatalog<TModel>>();
        services.RemoveAll<INamedSourceCatalog<TModel>>();

        services.AddScoped<ICatalog<TModel>>(sp => sp.GetRequiredService<NamedSourceDocumentCatalog<TModel, TIndex>>());
        services.AddScoped<INamedCatalog<TModel>>(sp => sp.GetRequiredService<NamedSourceDocumentCatalog<TModel, TIndex>>());
        services.AddScoped<ISourceCatalog<TModel>>(sp => sp.GetRequiredService<NamedSourceDocumentCatalog<TModel, TIndex>>());
        services.AddScoped<INamedSourceCatalog<TModel>>(sp => sp.GetRequiredService<NamedSourceDocumentCatalog<TModel, TIndex>>());

        return services;
    }
}
