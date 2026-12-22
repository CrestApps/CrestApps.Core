using System.Reflection;
using CrestApps.Core.AI.Agents;
using CrestApps.Core.AI.Capabilities;
using CrestApps.Core.AI.Chat;
using CrestApps.Core.AI.Clients;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Connections;
using CrestApps.Core.AI.DataSources;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Guardrails;
using CrestApps.Core.AI.Handlers;
using CrestApps.Core.AI.Indexing;
using CrestApps.Core.AI.Memory;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.ResponseHandling;
using CrestApps.Core.AI.Security;
using CrestApps.Core.AI.Services;
using CrestApps.Core.AI.Speech;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.AI.Tooling.SharedState;
using CrestApps.Core.AI.Tools;
using CrestApps.Core.Builders;
using CrestApps.Core.Infrastructure.Indexing;
using CrestApps.Core.Services;
using CrestApps.Core.Templates;
using CrestApps.Core.Templates.Extensions;
using CrestApps.Core.Templates.Parsing;
using CrestApps.Core.Templates.Providers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI;

/// <summary>
/// Provides extension methods for service Collection.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Adds the reusable templating services plus the built-in AI template source definitions.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">The action used to configure.</param>
    public static IServiceCollection AddCoreAITemplating(
        this IServiceCollection services,
        Action<TemplateOptions> configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services
            .AddTemplating(configure)
            .AddCoreAITemplateSource(AITemplateSources.Profile, entry =>
            {
                entry.DisplayName = new LocalizedString(AITemplateSources.Profile, "Profile");
                entry.Description = new LocalizedString(AITemplateSources.Profile, "Create a template that can be applied to AI profiles.");
            })
            .AddCoreAITemplateSource(AITemplateSources.SystemPrompt, entry =>
            {
                entry.DisplayName = new LocalizedString(AITemplateSources.SystemPrompt, "System Prompt");
                entry.Description = new LocalizedString(AITemplateSources.SystemPrompt, "Create a reusable system prompt template.");
            });

        services.TryAddScoped<IAIProfileTemplateManager, DefaultAIProfileTemplateManager>();
        services.TryAddScoped<ISourceCatalogManager<AIProfileTemplate>>(sp => (ISourceCatalogManager<AIProfileTemplate>)sp.GetRequiredService<IAIProfileTemplateManager>());
        services.TryAddScoped<INamedSourceCatalogManager<AIProfileTemplate>>(sp => sp.GetRequiredService<IAIProfileTemplateManager>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ICatalogEntryHandler<AIProfileTemplate>, AIProfileTemplateCatalogHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITemplateProvider, AIProfileSystemPromptTemplateProvider>());

        return services;
    }

    /// <summary>
    /// Registers an AI tool with the builder pattern for fluent configuration.
    /// By default, tools are registered as system tools (hidden from UI).
    /// Call <see cref="AIToolBuilder{TTool}.Selectable"/> to make the tool visible for user selection.
    /// </summary>
    /// <typeparam name="TTool">The tool type implementing <see cref="AITool"/>.</typeparam>
    /// <returns>A builder for fluent configuration of the tool.</returns>
    public static AIToolBuilder<TTool> AddCoreAITool<TTool>(this IServiceCollection services, string name)
        where TTool : AITool
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(name);

        services.AddCoreAIToolServices<TTool>(name);

        var entry = new AIToolDefinitionEntry(typeof(TTool))
        {
            Name = name,
            IsSystemTool = true,
        };

        services.Configure<AIToolDefinitionOptions>(o =>
        {
            if (string.IsNullOrEmpty(entry.Title))
            {
                entry.Title = name;
            }

            if (string.IsNullOrEmpty(entry.Description))
            {
                entry.Description = name;
            }

            o.SetTool(name, entry);
        });

        return new AIToolBuilder<TTool>(entry);
    }

    /// <summary>
    /// Registers the core DI services for an AI tool (singleton and keyed singleton)
    /// without adding it to the tool definition options. Use this for tools that
    /// should only be resolved programmatically (e.g., MCP invoke function).
    /// </summary>
    /// <remarks>
    /// The keyed service asks the <see cref="IAIToolAccessGate"/> before each call. A tool that is not in the tool
    /// definition options has no rule, so it never runs. Register it with <see cref="AddCoreAITool{TTool}"/> to give it
    /// one.
    /// </remarks>
    /// <typeparam name="TTool">The tool type.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="name">The name of the tool.</param>
    public static IServiceCollection AddCoreAIToolServices<TTool>(this IServiceCollection services, string name)
        where TTool : AITool
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(name);

        services.AddOptions();
        services.TryAddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>();
        services.TryAddSingleton<IAIToolAuditSink, LoggingAIToolAuditSink>();
        services.TryAddSingleton<IAIToolAccessChangeSink, LoggingAIToolAccessChangeSink>();
        services.TryAddScoped<AIToolOfferNotes>();
        services.TryAddScoped<IAIToolPermissionResolver, DefaultAIToolPermissionResolver>();
        services.TryAddScoped<IAIServiceIdentityProvider, DefaultAIServiceIdentityProvider>();
#pragma warning disable CS0618 // IAIToolCallAuthorizer is obsolete; the default hands each call to the gate.
        services.TryAddSingleton<IAIToolCallAuthorizer, DefaultAIToolCallAuthorizer>();
#pragma warning restore CS0618
        services.AddSingleton<TTool>();
        services.AddKeyedSingleton<AITool>(name, (sp, _) => CreateAccessCheckedTool(sp, sp.GetRequiredService<TTool>(), name));

        return services;
    }

    /// <summary>
    /// Makes a registered tool check its <see cref="AIToolAccessRule"/> before each call.
    /// </summary>
    /// <param name="serviceProvider">The service provider.</param>
    /// <param name="tool">The tool.</param>
    /// <param name="name">The name of the tool.</param>
    /// <returns>
    /// The tool to hand out, or <see langword="null"/> when the tool needs a check and is not a function, because
    /// nothing can run before such a tool does.
    /// </returns>
    private static AITool CreateAccessCheckedTool(IServiceProvider serviceProvider, AITool tool, string name)
    {
        var toolDefinitions = serviceProvider.GetRequiredService<IOptions<AIToolDefinitionOptions>>();
        var logger = serviceProvider.GetService<ILogger<AccessCheckedAIFunction>>() ?? NullLogger<AccessCheckedAIFunction>.Instance;

        if (tool is AIFunction function)
        {
            return new AccessCheckedAIFunction(name, function, toolDefinitions, logger);
        }

        var options = toolDefinitions.Value;
        var rule = options.TryGetTool(name, out var definition)
            ? definition.AccessRule
            : null;

        if (rule?.IsAnonymousSafe == true)
        {
            return tool;
        }

        logger.LogError("The AI tool '{ToolName}' is left out because it is not an AIFunction, so the access of its caller cannot be checked before it runs.", name);

        return null;
    }

    /// <summary>
    /// Adds core CrestApps AI services to the service collection.
    /// This is the main entry point for any ASP.NET Core application to use CrestApps AI.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIServices(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Ensure IHttpContextAccessor is available for services that need HTTP context.

        services.TryAddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        services.TryAddSingleton(TimeProvider.System);
        services
            .AddCoreAITemplating()
            .AddCoreIndexingServices()
            .AddCoreServices()
            .AddCoreCredentialReader()
            .AddOptions<AIProviderConnectionCatalogOptions>().Services
            .AddOptions<AIDeploymentCatalogOptions>().Services
            .AddScoped<IAIClientFactory, DefaultAIClientFactory>()
            .AddScoped<ISpeechVoiceResolver, DefaultSpeechVoiceResolver>()
            .AddScoped<IVoiceLibraryResolver, DefaultVoiceLibraryResolver>()
            .AddScoped<IRealtimeVoiceResolver, DefaultRealtimeVoiceResolver>();

        // Register the multi-source stores used for merged runtime lookups.
        services.TryAddScoped<IAIDeploymentStore, DefaultAIDeploymentStore>();

        services.TryAddScoped<IAIProviderConnectionStore, DefaultAIProviderConnectionStore>();

        // Register the configuration-backed sources (Order=100, lower priority than DB).
        services.TryAddEnumerable(ServiceDescriptor.Scoped<INamedSourceCatalogSource<AIDeployment>, ConfigurationAIDeploymentSource>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<INamedSourceCatalogSource<AIProviderConnection>, ConfigurationAIProviderConnectionSource>());

        services.TryAddSingleton<IAITextNormalizer, DefaultAITextNormalizer>();
        services.AddCoreAIOAuth2TokenService();
        services.TryAddScoped<IConnectionAuthHeaderBuilder, DefaultConnectionAuthHeaderBuilder>();
        services.TryAddScoped<IAIProfileManager, DefaultAIProfileManager>();
        services.TryAddScoped<INamedCatalogManager<AIProfile>>(sp => sp.GetRequiredService<IAIProfileManager>());

        // The agents defined in code with AddAIAgent are listed as On demand agent profiles.
        services.AddOptions<AIAgentOptions>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAIProfileProvider, CodeDefinedAIAgentProvider>());

        if (!services.Any(descriptor => descriptor.ServiceType == typeof(EmbeddedResourceAIProfileTemplateProvider)))
        {
            services.AddSingleton(sp =>
                new EmbeddedResourceAIProfileTemplateProvider(
                    typeof(ServiceCollectionExtensions).Assembly,
                    sp.GetServices<ITemplateParser>()));
            services.AddSingleton<IAIProfileTemplateProvider>(sp =>
                sp.GetRequiredService<EmbeddedResourceAIProfileTemplateProvider>());
        }

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAIProfileTemplateProvider, AIProfileFileSystemTemplateProvider>());

        services.TryAddScoped<IAICompletionService, DefaultAICompletionService>();
        services.TryAddScoped<IAICompletionContextBuilder, DefaultAICompletionContextBuilder>();

        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAICompletionContextBuilderHandler, AIProfileCompletionContextBuilderHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAICompletionContextBuilderHandler, AIProfileLanguageCompletionContextBuilderHandler>());
        services.TryAddScoped<IConversationLanguageService, DefaultConversationLanguageService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ICatalogEntryHandler<AIProfile>, AIProfileHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ICatalogEntryHandler<AIProfile>, AIAgentAccessCatalogHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ICatalogEntryHandler<AIDeployment>, AIDeploymentCatalogHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ICatalogEntryHandler<AIProviderConnection>, AIProviderConnectionCatalogHandler>());

        services.AddCoreAIDeploymentCapabilities();

        return services;
    }

    /// <summary>
    /// Adds the OAuth 2.0 token service that AI connections and MCP clients use to authenticate. Token requests do not
    /// follow redirects, because the request form carries the client credential. A host can configure the
    /// <see cref="DefaultOAuth2TokenService.HttpClientName"/> client before or after this call: a primary handler it sets
    /// is kept, with its redirects turned off. A host replaces <see cref="IOAuth2MtlsHandlerFactory"/> to control how
    /// mutual TLS token requests connect.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIOAuth2TokenService(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddMemoryCache();
        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient(DefaultOAuth2TokenService.HttpClientName);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<HttpClientFactoryOptions>, OAuth2TokenHttpClientOptionsSetup>());
        services.TryAddSingleton<IOAuth2MtlsHandlerFactory, DefaultOAuth2MtlsHandlerFactory>();
        services.TryAddScoped<IOAuth2TokenService, DefaultOAuth2TokenService>();

        return services;
    }

    /// <summary>
    /// Turns on AI usage tracking. Every client the AI client factory creates is metered, and each request is
    /// stored through <see cref="IAICompletionUsageStore"/> as an <see cref="AICompletionUsageRecord"/>. Without
    /// this call nothing is metered and nothing is recorded. The host must also register a usage store, which
    /// the YesSql and EntityCore store packages do.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIUsageTracking(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<IAICompletionUsageService, DefaultAICompletionUsageService>();
        services.TryAddScoped<IAICompletionUsageObserver>(sp => sp.GetRequiredService<IAICompletionUsageService>());

        // Registered after the store observer above, which TryAddScoped would otherwise skip.
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAICompletionUsageObserver, AIUsageTelemetryObserver>());

        return services;
    }

    /// <summary>
    /// Turns on AI usage tracking. See <see cref="AddCoreAIUsageTracking(IServiceCollection)"/>.
    /// </summary>
    /// <param name="builder">The builder.</param>
    public static CrestAppsAISuiteBuilder AddUsageTracking(this CrestAppsAISuiteBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddCoreAIUsageTracking();

        return builder;
    }

    /// <summary>
    /// Adds the metadata-driven model capability services along with the model features and
    /// model parameters that ship with the framework.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIDeploymentCapabilities(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<AIDeploymentCapabilityOptions>();
        services.AddCoreAIDeploymentSlots();
        services.TryAddScoped<IAIDeploymentCapabilityService, DefaultAIDeploymentCapabilityService>();
        services.TryAddScoped<IAIDeploymentParameterApplier, DefaultAIDeploymentParameterApplier>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAICompletionServiceHandler, ModelParametersAICompletionServiceHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAIDeploymentParameterBinder, ReasoningEffortModelParameterBinder>());

        services
            .AddAIDeploymentFeature(AIDeploymentFeatureNames.TextGeneration, new LocalizedString(AIDeploymentFeatureNames.TextGeneration, "Text conversation"), feature =>
            {
                feature.Description = new LocalizedString(AIDeploymentFeatureNames.TextGeneration, "The model can hold a text conversation. Clear this only for a speech-to-speech-only model that cannot handle text.");
                feature.Order = 5;
                feature.EnabledByDefault = true;
            })
            .AddAIDeploymentFeature(AIDeploymentFeatureNames.ToolCalling, new LocalizedString(AIDeploymentFeatureNames.ToolCalling, "Tool calling"), feature =>
            {
                feature.Description = new LocalizedString(AIDeploymentFeatureNames.ToolCalling, "The model can call tools and functions supplied with the request.");
                feature.Order = 10;
                feature.EnabledByDefault = true;
            })
            .AddAIDeploymentFeature(AIDeploymentFeatureNames.StructuredOutputs, new LocalizedString(AIDeploymentFeatureNames.StructuredOutputs, "Structured outputs"), feature =>
            {
                feature.Description = new LocalizedString(AIDeploymentFeatureNames.StructuredOutputs, "The model can return responses that follow a supplied JSON schema.");
                feature.Order = 20;
            })
            .AddAIDeploymentFeature(AIDeploymentFeatureNames.Streaming, new LocalizedString(AIDeploymentFeatureNames.Streaming, "Streaming"), feature =>
            {
                feature.Description = new LocalizedString(AIDeploymentFeatureNames.Streaming, "The model can stream response updates as they are produced.");
                feature.Order = 30;
                feature.EnabledByDefault = true;
            })
            .AddAIDeploymentFeature(AIDeploymentFeatureNames.Reasoning, new LocalizedString(AIDeploymentFeatureNames.Reasoning, "Reasoning"), feature =>
            {
                feature.Description = new LocalizedString(AIDeploymentFeatureNames.Reasoning, "The model performs internal reasoning before producing an answer.");
                feature.Order = 40;
            })
            .AddAIDeploymentFeature(AIDeploymentFeatureNames.ImageInput, new LocalizedString(AIDeploymentFeatureNames.ImageInput, "Image input (vision)"), feature =>
            {
                feature.Description = new LocalizedString(AIDeploymentFeatureNames.ImageInput, "The model can understand image inputs.");
                feature.Order = 50;
            })
            .AddAIDeploymentFeature(AIDeploymentFeatureNames.ImageOutput, new LocalizedString(AIDeploymentFeatureNames.ImageOutput, "Image output"), feature =>
            {
                feature.Description = new LocalizedString(AIDeploymentFeatureNames.ImageOutput, "The model can generate images.");
                feature.Order = 60;
            })
            .AddAIDeploymentFeature(AIDeploymentFeatureNames.AudioInput, new LocalizedString(AIDeploymentFeatureNames.AudioInput, "Audio input"), feature =>
            {
                feature.Description = new LocalizedString(AIDeploymentFeatureNames.AudioInput, "The model accepts audio input.");
                feature.Order = 70;
            })
            .AddAIDeploymentFeature(AIDeploymentFeatureNames.AudioOutput, new LocalizedString(AIDeploymentFeatureNames.AudioOutput, "Audio output"), feature =>
            {
                feature.Description = new LocalizedString(AIDeploymentFeatureNames.AudioOutput, "The model produces audio output.");
                feature.Order = 80;
            })
            .AddAIDeploymentFeature(AIDeploymentFeatureNames.VideoInput, new LocalizedString(AIDeploymentFeatureNames.VideoInput, "Video input"), feature =>
            {
                feature.Description = new LocalizedString(AIDeploymentFeatureNames.VideoInput, "The model can understand video inputs.");
                feature.Order = 90;
            })
            .AddAIDeploymentFeature(AIDeploymentFeatureNames.VideoOutput, new LocalizedString(AIDeploymentFeatureNames.VideoOutput, "Video output"), feature =>
            {
                feature.Description = new LocalizedString(AIDeploymentFeatureNames.VideoOutput, "The model can generate video.");
                feature.Order = 100;
            })
            .AddAIDeploymentFeature(AIDeploymentFeatureNames.Realtime, new LocalizedString(AIDeploymentFeatureNames.Realtime, "Realtime (speech-to-speech)"), feature =>
            {
                feature.Description = new LocalizedString(AIDeploymentFeatureNames.Realtime, "The model supports real-time, bidirectional speech-to-speech sessions.");
                feature.Order = 110;
            })
            .AddAIDeploymentFeature(AIDeploymentFeatureNames.TextEmbedding, new LocalizedString(AIDeploymentFeatureNames.TextEmbedding, "Text embedding"), feature =>
            {
                feature.Description = new LocalizedString(AIDeploymentFeatureNames.TextEmbedding, "The model generates text embedding vectors. Enable this only for a dedicated embedding model, not for a chat model.");
                feature.Order = 120;
            })
            .AddAIDeploymentFeature(AIDeploymentFeatureNames.SpeechToText, new LocalizedString(AIDeploymentFeatureNames.SpeechToText, "Speech to text (transcription)"), feature =>
            {
                feature.Description = new LocalizedString(AIDeploymentFeatureNames.SpeechToText, "The model transcribes audio into text. Enable this for a dedicated transcription model such as Whisper, not for a chat model that merely accepts audio input.");
                feature.Order = 130;
            })
            .AddAIDeploymentFeature(AIDeploymentFeatureNames.TextToSpeech, new LocalizedString(AIDeploymentFeatureNames.TextToSpeech, "Text to speech (synthesis)"), feature =>
            {
                feature.Description = new LocalizedString(AIDeploymentFeatureNames.TextToSpeech, "The model synthesizes speech from text. Enable this for a dedicated synthesis model, not for a chat model that merely emits audio output.");
                feature.Order = 140;
            });

        services.AddAIDeploymentParameter(AIDeploymentParameterNames.ReasoningEffort, new LocalizedString(AIDeploymentParameterNames.ReasoningEffort, "Reasoning effort"), parameter =>
        {
            parameter.Description = new LocalizedString(AIDeploymentParameterNames.ReasoningEffort, "Controls how much internal reasoning the model applies before answering. Higher values produce more thoughtful answers with increased latency and cost.");
            parameter.Kind = AIDeploymentParameterKind.Choice;
            parameter.DefaultValue = nameof(ReasoningEffort.Medium);
            parameter.RequiredFeature = AIDeploymentFeatureNames.Reasoning;
            parameter.Order = 10;
            parameter.AllowedValues =
            [
                new AIDeploymentParameterOption
                {
                    Value = nameof(ReasoningEffort.None),
                    DisplayName = new LocalizedString(nameof(ReasoningEffort.None), "Minimal"),
                },
                new AIDeploymentParameterOption
                {
                    Value = nameof(ReasoningEffort.Low),
                    DisplayName = new LocalizedString(nameof(ReasoningEffort.Low), "Low"),
                },
                new AIDeploymentParameterOption
                {
                    Value = nameof(ReasoningEffort.Medium),
                    DisplayName = new LocalizedString(nameof(ReasoningEffort.Medium), "Medium"),
                },
                new AIDeploymentParameterOption
                {
                    Value = nameof(ReasoningEffort.High),
                    DisplayName = new LocalizedString(nameof(ReasoningEffort.High), "High"),
                },
                new AIDeploymentParameterOption
                {
                    Value = nameof(ReasoningEffort.ExtraHigh),
                    DisplayName = new LocalizedString(nameof(ReasoningEffort.ExtraHigh), "Extra high"),
                },
            ];
        });

        return services;
    }

    /// <summary>
    /// Adds the deployment slots that ship with the framework.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <remarks>
    /// A slot is a named role this installation uses a deployment for — chat, utility, embedding, image,
    /// vision, speech to text, text to speech, realtime. It pairs the capability a deployment must declare
    /// with the site-wide default that fills it, and replaces the fixed purpose switch that used to drive
    /// deployment resolution.
    /// </remarks>
    public static IServiceCollection AddCoreAIDeploymentSlots(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<AIDeploymentSlotOptions>();

        var defaults = AIDeploymentSlotOptions.CreateDefault();

        return services.Configure<AIDeploymentSlotOptions>(options =>
        {
            foreach (var slot in defaults.Slots.Values)
            {
                options.AddSlot(slot.Name, slot.DisplayName, descriptor =>
                {
                    descriptor.RequiredFeature = slot.RequiredFeature;
                    descriptor.ExcludedFeature = slot.ExcludedFeature;
                    descriptor.GetDefaultDeploymentName = slot.GetDefaultDeploymentName;
                    descriptor.FallbackSlotName = slot.FallbackSlotName;
                    descriptor.AllowUnconstrained = slot.AllowUnconstrained;
                    descriptor.Order = slot.Order;
                });
            }
        });
    }

    /// <summary>
    /// Registers a deployment slot that deployments can be resolved for.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">The technical name of the slot.</param>
    /// <param name="displayName">The display text shown to operators.</param>
    /// <param name="configure">An optional delegate used to further configure the descriptor.</param>
    public static IServiceCollection AddAIDeploymentSlot(
        this IServiceCollection services,
        string name,
        LocalizedString displayName,
        Action<AIDeploymentSlotDescriptor> configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return services.Configure<AIDeploymentSlotOptions>(options => options.AddSlot(name, displayName, configure));
    }

    /// <summary>
    /// Registers a model feature that deployments can declare support for.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">The technical name of the feature.</param>
    /// <param name="displayName">The display text shown to operators.</param>
    /// <param name="configure">An optional delegate used to further configure the descriptor.</param>
    public static IServiceCollection AddAIDeploymentFeature(
        this IServiceCollection services,
        string name,
        LocalizedString displayName,
        Action<AIDeploymentFeatureDescriptor> configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return services.Configure<AIDeploymentCapabilityOptions>(options => options.AddFeature(name, displayName, configure));
    }

    /// <summary>
    /// Registers a model parameter that deployments can declare support for.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">The technical name of the parameter.</param>
    /// <param name="displayName">The display text shown to operators.</param>
    /// <param name="configure">An optional delegate used to further configure the descriptor.</param>
    public static IServiceCollection AddAIDeploymentParameter(
        this IServiceCollection services,
        string name,
        LocalizedString displayName,
        Action<AIDeploymentParameterDescriptor> configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return services.Configure<AIDeploymentCapabilityOptions>(options => options.AddParameter(name, displayName, configure));
    }

    /// <summary>
    /// Adds ai suite.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">The configure.</param>
    public static CrestAppsCoreBuilder AddAISuite(this CrestAppsCoreBuilder builder, Action<CrestAppsAISuiteBuilder> configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services
            .AddCoreServices()
            .AddCoreAIServices()
            .AddCoreAIOrchestration();

        if (configure is not null)
        {
            configure(new CrestAppsAISuiteBuilder(builder.Services));
        }

        return builder;
    }

    /// <summary>
    /// Adds a core AI completion client and its registration metadata.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="clientName">The client name.</param>
    /// <param name="configure">The configuration action.</param>
    public static IServiceCollection AddCoreAICompletionClient<TClient>(this IServiceCollection services, string clientName, Action<AICompletionClientEntry> configure = null)
        where TClient : class, IAICompletionClient
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(clientName);

        return services
                    .Configure<AIOptions>(o =>
                    {
                        o.AddCompletionClient(clientName, configure);
                    })
                    .AddCoreAICompletionClient<TClient>(clientName);
    }

    /// <summary>
    /// Adds core ai deployment provider.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="clientName">The client name.</param>
    /// <param name="configure">The configure.</param>
    public static IServiceCollection AddCoreAIDeploymentProvider(this IServiceCollection services, string clientName, Action<AIDeploymentProviderEntry> configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(clientName);

        services
            .Configure<AIOptions>(o =>
            {
                o.AddDeploymentProvider(clientName, configure);
            });

        return services;
    }

    /// <summary>
    /// Registers the named <see cref="HttpClient"/> an AI provider's SDK client sends its requests through. It has no
    /// timeout of its own, because the SDK applies its own network timeout and retries; it does not follow redirects,
    /// so the provider's API key header is never sent on to the host a redirect names; and it keeps no cookies.
    /// </summary>
    /// <remarks>
    /// A host gives the provider its own transport by configuring a client of the same name after registering the
    /// provider, for example with <c>ConfigurePrimaryHttpMessageHandler</c> to check the address of every connection
    /// the provider opens.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="name">The name of the client.</param>
    /// <returns>The builder of the named client.</returns>
    public static IHttpClientBuilder AddCoreAIProviderHttpClient(this IServiceCollection services, string name)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(name);

        return services
            .AddHttpClient(name, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler((handler, _) =>
            {
                if (handler is SocketsHttpHandler socketsHandler)
                {
                    socketsHandler.AllowAutoRedirect = false;
                    socketsHandler.UseCookies = false;
                }
            });
    }

    /// <summary>
    /// Adds a core AI completion client.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="clientName">The client name.</param>
    public static IServiceCollection AddCoreAICompletionClient<TClient>(
        this IServiceCollection services,
        string clientName)
        where TClient : class, IAICompletionClient
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(clientName);

        services.Configure<AIOptions>(o =>
        {
            o.AddClient<TClient>(clientName);
        });

        services.TryAddScoped<TClient>();
        services.AddScoped<IAICompletionClient>(sp => sp.GetService<TClient>());

        return services;
    }

    /// <summary>
    /// Adds core ai connection source.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="clientName">The client name.</param>
    /// <param name="configure">The configure.</param>
    public static IServiceCollection AddCoreAIConnectionSource(this IServiceCollection services, string clientName, Action<AIProviderConnectionOptionsEntry> configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(clientName);

        services.Configure<AIOptions>(o =>
        {
            o.AddConnectionSource(clientName, configure);
        });

        return services;
    }

    /// <summary>
    /// Adds core ai template source.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="sourceName">The source name.</param>
    /// <param name="configure">The configure.</param>
    public static IServiceCollection AddCoreAITemplateSource(this IServiceCollection services, string sourceName, Action<AITemplateSourceEntry> configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(sourceName);

        services.Configure<AIOptions>(o =>
        {
            o.AddTemplateSource(sourceName, configure);
        });

        return services;
    }

    /// <summary>
    /// Adds core ai data source rag.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIDataSourceRag(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<AIDataSourceIndexingQueue>();
        services.TryAddSingleton<IAIDataSourceIndexingQueue>(sp => sp.GetRequiredService<AIDataSourceIndexingQueue>());
        services.TryAddScoped<IAIDataSourceChangeNotifier, DefaultAIDataSourceChangeNotifier>();
        services.TryAddScoped<IAIDataSourceIndexingService, DefaultAIDataSourceIndexingService>();
        services.TryAddKeyedScoped<IAIDataSourceSourceHandler>(AIDataSourceSourceTypes.SearchIndexProfile, (sp, _)
            => new SearchIndexProfileAIDataSourceSourceHandler(sp.GetRequiredService<ISearchIndexProfileManager>(), sp));
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ICatalogEntryHandler<AIDataSource>, AIDataSourceCatalogHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ISearchDocumentHandler, AIDataSourceSearchDocumentHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, AIDataSourceIndexingBackgroundService>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, AIDataSourceAlignmentBackgroundService>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IOrchestrationContextBuilderHandler, DataSourceOrchestrationHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPreemptiveRagHandler, DataSourcePreemptiveRagHandler>());
        services.Configure<AIDataSourceSourceOptions>(options => options.AddOrUpdate(
            AIDataSourceSourceTypes.SearchIndexProfile,
            new LocalizedString("Search Index Profile", "Search Index Profile"),
            new LocalizedString("Search Index Profile Description", "Read source documents from a CrestApps search index profile managed by the framework.")));
        services.AddCoreAITool<DataSourceSearchTool>(DataSourceSearchTool.TheName)
            .WithPurpose(AIToolPurposes.DataSourceSearch)
            .AnonymousSafe();

        return services;
    }

    /// <summary>
    /// Adds core ai memory.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIMemory(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.AddCatalogManagers();
        services.AddOptions<AIMemoryOptions>();
        services.AddOptions<GeneralAIOptions>();
        services.AddOptions<ChatInteractionMemoryOptions>();
        services.TryAddScoped<AIMemoryIndexingService>();
        services.TryAddSingleton<ITextTokenizer, LuceneTextTokenizer>();
        services.TryAddScoped<IAIMemorySafetyService, DefaultAIMemorySafetyService>();
        services.TryAddScoped<IAIMemorySearchService, AIMemorySearchService>();
        services.TryAdd(ServiceDescriptor.Scoped<ICatalog<AIMemoryEntry>>(sp => sp.GetRequiredService<IAIMemoryStore>()));
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IOrchestrationContextBuilderHandler, AIMemoryOrchestrationHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPreemptiveRagHandler, AIMemoryPreemptiveRagHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IOrchestrationContextBuilderHandler, ConversationMemoryOrchestrationHandler>());

        services.AddCoreAITool<SearchConversationTool>(SearchConversationTool.TheName)
            .WithTitle("Search Conversation")
            .WithDescription("Search the earlier part of the current conversation that no longer fits the message history.")
            .WithPurpose(AIToolPurposes.ConversationMemory)
            .AnonymousSafe();

        services.AddCoreAITool<SearchPastConversationsTool>(SearchPastConversationsTool.TheName)
            .WithTitle("Search Past Conversations")
            .WithDescription("Search the signed-in user's earlier conversations with this assistant.")
            .WithPurpose(AIToolPurposes.PastConversations)
            .AnonymousSafe();

        services.AddCoreAITool<ListRecentConversationsTool>(ListRecentConversationsTool.TheName)
            .WithTitle("List Recent Conversations")
            .WithDescription("List the signed-in user's most recent earlier conversations with this assistant.")
            .WithPurpose(AIToolPurposes.PastConversations)
            .AnonymousSafe();

        services.AddCoreAITool<SearchUserMemoriesTool>(SearchUserMemoriesTool.TheName)
            .WithTitle("Search User Memories")
            .WithDescription("Search the current authenticated user's long-term memory for relevant preferences, active projects, recurring topics, interests, identity details, and other reusable background facts saved from prior conversations.")
            .WithPurpose(AIToolPurposes.Memory)
            .AnonymousSafe();

        services.AddCoreAITool<ListUserMemoriesTool>(ListUserMemoriesTool.TheName)
            .WithTitle("List User Memories")
            .WithDescription("List the current authenticated user's saved long-term memories when you need to review what durable preferences, projects, topics, interests, and other background facts are already known about them.")
            .WithPurpose(AIToolPurposes.Memory)
            .AnonymousSafe();

        services.AddCoreAITool<SaveUserMemoryTool>(SaveUserMemoryTool.TheName)
            .WithTitle("Save User Memory")
            .WithDescription("Create or update a long-term memory for the current authenticated user when they reveal durable context such as preferences, active projects, recurring topics, interests, or other facts that should persist across future conversations, even if they did not explicitly ask to save it.")
            .WithPurpose(AIToolPurposes.Memory)
            .AnonymousSafe();

        services.AddCoreAITool<RemoveUserMemoryTool>(RemoveUserMemoryTool.TheName)
            .WithTitle("Remove User Memory")
            .WithDescription("Remove a previously saved long-term memory for the current authenticated user when the user asks to forget it or when the memory should no longer be retained.")
            .WithPurpose(AIToolPurposes.Memory)
            .AnonymousSafe();

        return services;
    }

    /// <summary>
    /// Adds the catalog handler that fills in and validates memory entries, and keeps the configured AI Memory
    /// index in step with them: every saved or deleted memory is queued and written to the index by a hosted
    /// background service, off the request. <see cref="AddAIMemory"/> calls this. A host that registers its
    /// own <see cref="ICatalogEntryHandler{T}"/> for <see cref="AIMemoryEntry"/> to index memories should call
    /// <see cref="AddCoreAIMemory"/> alone instead, or each memory is indexed twice.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIMemoryIndexing(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<AIMemoryIndexingService>();
        services.TryAddSingleton<AIMemoryIndexingQueue>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, AIMemoryIndexingBackgroundService>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ICatalogEntryHandler<AIMemoryEntry>, AIMemoryEntryHandler>());

        return services;
    }

    /// <summary>
    /// Adds ai memory.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">The configure.</param>
    public static CrestAppsAISuiteBuilder AddAIMemory(this CrestAppsAISuiteBuilder builder, Action<CrestAppsAIMemoryBuilder> configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddCoreAIMemory();
        builder.Services.AddCoreAIMemoryIndexing();

        if (configure is not null)
        {
            configure(new CrestAppsAIMemoryBuilder(builder.Services));
        }

        return builder;
    }

    /// <summary>
    /// Adds the AI persona services: the persona manager, which merges saved personas with those of every
    /// <see cref="IAIPersonaProvider"/>, the <see cref="IAIPersonaResolver"/>, and the completion handler that places
    /// a linked persona's instructions at the top of the system message. Persona files in the content root's
    /// <c>Templates/Personas</c> folder are read too. Register the persona stores separately, for example with
    /// <c>AddYesSqlStores()</c> or <c>AddEntityCoreStores()</c> on the persona builder.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIPersonas(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        services.TryAddScoped<IAIPersonaManager, DefaultAIPersonaManager>();
        services.TryAddScoped<INamedCatalogManager<AIPersona>>(sp => sp.GetRequiredService<IAIPersonaManager>());
        services.TryAddScoped<IAIPersonaResolver, DefaultAIPersonaResolver>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ICatalogEntryHandler<AIPersona>, AIPersonaCatalogHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAICompletionContextBuilderHandler, AIPersonaCompletionContextBuilderHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAIPersonaProvider, AIPersonaFileSystemProvider>());

        return services;
    }

    /// <summary>
    /// Reads persona files embedded in an assembly under <c>Templates/Personas</c>. Each file is a persona whose
    /// front matter holds its fields and whose body holds its instructions.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="assembly">The assembly that embeds the persona files.</param>
    public static IServiceCollection AddCoreAIPersonasFromAssembly(this IServiceCollection services, Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(assembly);

        services.AddSingleton<IAIPersonaProvider>(sp => new EmbeddedResourceAIPersonaProvider(assembly, sp.GetServices<ITemplateParser>()));

        return services;
    }

    /// <summary>
    /// Adds AI personas: reusable characters that AI profiles and chat interactions link to. Personas are an
    /// opt-in feature; without it, persona links are ignored and chats run with the profile's own instructions.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">Configures the persona feature, for example its stores.</param>
    public static CrestAppsAISuiteBuilder AddPersonas(this CrestAppsAISuiteBuilder builder, Action<CrestAppsAIPersonasBuilder> configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddCoreAIPersonas();

        if (configure is not null)
        {
            configure(new CrestAppsAIPersonasBuilder(builder.Services));
        }

        return builder;
    }

    /// <summary>
    /// Reads persona files embedded in an assembly under <c>Templates/Personas</c>.
    /// </summary>
    /// <param name="builder">The persona builder.</param>
    /// <param name="assembly">The assembly that embeds the persona files.</param>
    public static CrestAppsAIPersonasBuilder AddEmbeddedPersonas(this CrestAppsAIPersonasBuilder builder, Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddCoreAIPersonasFromAssembly(assembly);

        return builder;
    }

    /// <summary>
    /// Registers the <see cref="IAISystemPromptTemplateSeeder"/>, which copies default System Prompt templates into
    /// the saved AI profile templates.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAISystemPromptTemplateSeeder(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<AISystemPromptTemplateDefaultsOptions>();
        services.TryAddScoped<IAISystemPromptTemplateSeeder, DefaultAISystemPromptTemplateSeeder>();

        return services;
    }

    /// <summary>
    /// Adds the Markdown templates an assembly embeds under <c>SystemPromptDefaults</c> to the defaults that
    /// <see cref="IAISystemPromptTemplateSeeder"/> seeds as editable System Prompt templates.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="assembly">The assembly that embeds the templates.</param>
    /// <param name="category">When set, only the templates of this category are read from the assembly.</param>
    public static IServiceCollection AddCoreAISystemPromptTemplateDefaults(this IServiceCollection services, Assembly assembly, string category = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(assembly);

        services.AddCoreAISystemPromptTemplateSeeder();
        services.Configure<AISystemPromptTemplateDefaultsOptions>(options =>
        {
            var source = new AISystemPromptTemplateDefaultsSource(assembly, category);

            if (!options.Sources.Contains(source))
            {
                options.Sources.Add(source);
            }
        });

        return services;
    }

    /// <summary>
    /// Registers speaking styles: the prompt sections an AI profile picks in <see cref="AIProfileSpeakingStyleSettings"/>
    /// are added to the end of its system message. Also registers the framework's default speaking styles with the
    /// <see cref="IAISystemPromptTemplateSeeder"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAISpeakingStyles(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAICompletionContextBuilderHandler, AISpeakingStyleCompletionContextBuilderHandler>());
        services.AddCoreAISystemPromptTemplateDefaults(typeof(ServiceCollectionExtensions).Assembly, AISpeakingStyles.Category);

        return services;
    }

    /// <summary>
    /// Registers guardrails: <see cref="AIGuardrailService"/> checks what the customer says, and the AI's replies,
    /// against the topics an AI profile refuses in <see cref="AIProfileGuardrailSettings"/>. Also registers the
    /// framework's default guardrail topics with the <see cref="IAISystemPromptTemplateSeeder"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIGuardrails(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<AIGuardrailService>();
        services.AddCoreAISystemPromptTemplateDefaults(typeof(ServiceCollectionExtensions).Assembly, AIGuardrailTopics.Category);

        return services;
    }

    /// <summary>
    /// Registers AI profile versions: each save of a profile is numbered and kept as an <see cref="AIProfileVersion"/>.
    /// A store for <see cref="IAIProfileVersionStore"/> must be registered too, for example with
    /// <c>AddYesSqlStores()</c> or <c>AddEntityCoreStores()</c> on the builder of
    /// <see cref="AddProfileVersions(CrestAppsAISuiteBuilder, Action{CrestAppsAIProfileVersionsBuilder})"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIProfileVersions(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ICatalogEntryHandler<AIProfile>, AIProfileVersionHandler>());

        return services;
    }

    /// <summary>
    /// Adds speaking styles: tested prompt sections, kept as System Prompt templates in the
    /// <see cref="AISpeakingStyles.Category"/> category, that an AI profile adds to the end of its system message.
    /// </summary>
    /// <param name="builder">The builder.</param>
    public static CrestAppsAISuiteBuilder AddSpeakingStyles(this CrestAppsAISuiteBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddCoreAISpeakingStyles();

        return builder;
    }

    /// <summary>
    /// Adds guardrails: topics, kept as System Prompt templates in the <see cref="AIGuardrailTopics.Category"/>
    /// category, that an AI profile refuses on top of prompt security. The chat hub checks typed messages and replies
    /// with them when this is added.
    /// </summary>
    /// <param name="builder">The builder.</param>
    public static CrestAppsAISuiteBuilder AddGuardrails(this CrestAppsAISuiteBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddCoreAIGuardrails();

        return builder;
    }

    /// <summary>
    /// Adds AI profile versions: every save of a profile is numbered and kept, so versions can be compared with
    /// <see cref="AIProfileVersionComparer"/> and restored with <see cref="AIProfileVersionRestorer"/>.
    /// </summary>
    /// <param name="builder">The builder.</param>
    /// <param name="configure">Configures the feature, for example its store.</param>
    public static CrestAppsAISuiteBuilder AddProfileVersions(this CrestAppsAISuiteBuilder builder, Action<CrestAppsAIProfileVersionsBuilder> configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddCoreAIProfileVersions();

        if (configure is not null)
        {
            configure(new CrestAppsAIProfileVersionsBuilder(builder.Services));
        }

        return builder;
    }

    /// <summary>
    /// Adds the AI tool instances feature: parameterized, user-configured tools built from
    /// developer-defined <see cref="IAIToolInstanceSource"/> blueprints. Registers the core services and,
    /// by default, the built-in registry provider that surfaces configured instances to every orchestrator.
    /// Use the supplied builder to register one or more sources with
    /// <c>AddSource&lt;TSource&gt;(name, configure)</c> or the built-in HTTP source with
    /// <c>AddHttpApiRequestSource()</c>, and to register the persistence stores with
    /// <c>AddYesSqlStores()</c> or <c>AddEntityCoreStores()</c>.
    /// </summary>
    /// <param name="builder">The AI suite builder.</param>
    /// <param name="configure">An optional delegate used to register tool instance sources and stores.</param>
    /// <param name="useDefaultRegistry">
    /// When <see langword="true"/> (the default), registers the built-in
    /// <see cref="ToolInstanceRegistryProvider"/>. Pass <see langword="false"/> to supply your own
    /// <see cref="IToolRegistryProvider"/> instead — for example to enforce per-user permissions.
    /// </param>
    public static CrestAppsAISuiteBuilder AddToolInstances(
        this CrestAppsAISuiteBuilder builder,
        Action<CrestAppsAIToolInstancesBuilder> configure = null,
        bool useDefaultRegistry = true)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddCoreAIToolInstances();

        if (useDefaultRegistry)
        {
            builder.Services.AddDefaultAIToolInstanceRegistryProvider();
        }

        if (configure is not null)
        {
            configure(new CrestAppsAIToolInstancesBuilder(builder.Services));
        }

        return builder;
    }

    /// <summary>
    /// Adds the orchestration services including the default progressive tool orchestrator,
    /// tool registry, orchestration context builder, and orchestrator resolver.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddCoreAIOrchestration(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Register embedded templates from this assembly so they are available
        // regardless of the host application.
        services.AddTemplatesFromAssembly(typeof(ServiceCollectionExtensions).Assembly);

        services.TryAddSingleton(TimeProvider.System);
        services.AddOptions<OrchestratorOptions>();
        services.AddOptions<DefaultOrchestratorOptions>();

        services.AddOptions<DefaultOrchestratorSettings>();
        services.AddOptions<DefaultAIDeploymentSettings>();
        services.AddOptions<AIDataSourceOptions>();

        // Register DefaultAIOptions as a scoped service that reads from IOptionsSnapshot
        // and applies the current GeneralAIOptions value. Host applications can replace
        // this with their own implementation when they resolve settings differently.
        services.TryAddScoped(sp =>
        {
            var snapshot = sp.GetRequiredService<IOptionsSnapshot<DefaultAIOptions>>();
            var settings = sp.GetRequiredService<IOptionsMonitor<GeneralAIOptions>>();

            return snapshot.Value.ApplySiteOverrides(settings.CurrentValue);
        });
        // Register the Framework-level deployment manager.
        services.TryAddScoped<IAIDeploymentManager, DefaultAIDeploymentManager>();
        services.TryAddScoped<IAIDeploymentManager, DefaultAIDeploymentManager>();
        services.TryAddScoped<ISourceCatalogManager<AIDeployment>>(sp => (ISourceCatalogManager<AIDeployment>)sp.GetRequiredService<IAIDeploymentManager>());
        services.TryAddScoped<INamedSourceCatalogManager<AIDeployment>>(sp => sp.GetRequiredService<IAIDeploymentManager>());

        services.TryAddSingleton<IExternalChatRelayManager, ExternalChatRelayConnectionManager>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IChatResponseHandler, AIChatResponseHandler>());
        services.TryAddScoped<IChatResponseHandlerResolver, DefaultChatResponseHandlerResolver>();

        services.TryAddScoped<IAIToolsService, DefaultAIToolsService>();
        services.TryAddSingleton<ITextTokenizer, LuceneTextTokenizer>();

        services.TryAddScoped<IAIToolAccessEvaluator, DefaultAIToolAccessEvaluator>();
        services.TryAddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>();
        services.TryAddSingleton<IAIToolAuditSink, LoggingAIToolAuditSink>();
        services.TryAddSingleton<IAIToolAccessChangeSink, LoggingAIToolAccessChangeSink>();
        services.TryAddScoped<AIToolOfferNotes>();
        services.TryAddScoped<IAIToolPermissionResolver, DefaultAIToolPermissionResolver>();
        services.TryAddScoped<IAIServiceIdentityProvider, DefaultAIServiceIdentityProvider>();
        services.TryAddScoped<PreemptiveSearchQueryProvider>();

        services.AddPromotSecurityLayer();

        services.TryAddEnumerable(ServiceDescriptor.Scoped<IToolRegistryProvider, SystemToolRegistryProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IToolRegistryProvider, ProfileToolRegistryProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IToolRegistryProvider, AgentToolRegistryProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IToolRegistryProvider, SharedStateToolRegistryProvider>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IToolRegistryProvider, ClientToolRegistryProvider>());
        services.TryAddScoped<IToolRegistry, DefaultToolRegistry>();
        services.TryAddScoped<IToolMaterializer, DefaultToolMaterializer>();
        services.TryAddSingleton(sp => new ToolRelevanceScoper(
            sp.GetRequiredService<ITextTokenizer>(),
            sp.GetRequiredService<IOptions<DefaultOrchestratorOptions>>().Value));

        services.TryAddEnumerable(ServiceDescriptor.Scoped<IOrchestrationContextBuilderHandler, CompletionContextOrchestrationHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IOrchestrationContextBuilderHandler, PreemptiveRagOrchestrationHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IOrchestrationContextBuilderHandler, RealtimeRagGuidanceHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IOrchestrationContextBuilderHandler, AIToolExecutionContextOrchestrationHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IOrchestrationContextBuilderHandler, ClientContextOrchestrationHandler>());

        services.TryAddScoped<CrestApps.Core.AI.Realtime.IRealtimeSessionConfigurator, DefaultRealtimeSessionConfigurator>();
        services.TryAddScoped<CrestApps.Core.AI.Realtime.IRealtimeTurnGrounding, DefaultRealtimeTurnGrounding>();
        services.TryAddScoped<CrestApps.Core.AI.Realtime.IRealtimeOrchestrator, DefaultRealtimeOrchestrator>();

        services.TryAddScoped<IOrchestrationContextBuilder, DefaultOrchestrationContextBuilder>();

        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAICompletionServiceHandler, FunctionInvocationAICompletionServiceHandler>());

        // Registered after the tool-adding handler so it can strip tools and other options that the
        // resolved deployment does not declare support for.
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAICompletionServiceHandler, ModelFeaturesAICompletionServiceHandler>());

        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAICompletionContextBuilderHandler, DataSourceAICompletionContextBuilderHandler>());

        services.AddOrchestrator<DefaultOrchestrator>(DefaultOrchestrator.OrchestratorName)
            .WithTitle("Default");

        services.AddScoped<IOrchestratorResolver, DefaultOrchestratorResolver>();

        // Register content generation system tools.
        services.AddCoreAITool<GenerateImageTool>(GenerateImageTool.TheName)
            .WithTitle("Generate Image")
            .WithDescription("Generates an image from a text description using an AI image generation model.")
            .WithPurpose(AIToolPurposes.ContentGeneration)
            .AnonymousSafe();

        services.AddCoreAITool<GenerateChartTool>(GenerateChartTool.TheName)
            .WithTitle("Generate Chart")
            .WithDescription("Generates a Chart.js configuration from a data description.")
            .WithPurpose(AIToolPurposes.ContentGeneration)
            .AnonymousSafe();

        services.AddCoreAITool<CurrentDateTimeTool>(CurrentDateTimeTool.TheName)
            .WithTitle("Current Date & Time")
            .WithDescription("Returns the current date and time, optionally in a specific timezone.")
            .WithCategory("Utilities")
            .AsRead()
            .Selectable()
            .AnonymousSafe();

        return services;
    }

    /// <summary>
    /// Registers an orchestrator implementation with the given name.
    /// </summary>
    public static OrchestratorBuilder<TOrchestrator> AddOrchestrator<TOrchestrator>(this IServiceCollection services, string name)
        where TOrchestrator : class, IOrchestrator
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(name);

        services.TryAddScoped<TOrchestrator>();

        var entry = new OrchestratorEntry
        {
            Type = typeof(TOrchestrator),
        };

        services.Configure<OrchestratorOptions>(options =>
        {
            options.Orchestrators[name] = entry;
        });

        return new OrchestratorBuilder<TOrchestrator>(entry);
    }

    private static void AddPromotSecurityLayer(this IServiceCollection services)
    {
        // Prompt security services.
        services.AddOptions<AIChatRateLimitingOptions>();
        services.AddOptions<PromptSecurityOptions>();
        services.TryAddSingleton<PromptSecurityRiskScoringEngine>();
        services.TryAddSingleton<IChatRateLimiter, DefaultChatRateLimiter>();
        services.TryAddSingleton<IChatSessionStartRateLimiter, DefaultChatSessionStartRateLimiter>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, SystemRoleInjectionRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, InstructionOverrideRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, PersonaJailbreakRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, PrivilegeEscalationRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, PromptLeakageRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, IndirectPromptProbeRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, HiddenContextDisclosureRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, ConversationHistoryExtractionRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, MemoryExtractionRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, ConfigurationDisclosureRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, ToolEnumerationRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, AgentOrchestrationDiscoveryRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, FunctionSchemaExtractionRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, DataExfiltrationRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, EncodedExfiltrationRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, DelimiterManipulationRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, RagDocumentInjectionRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, AuthorityImpersonationRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, HarmfulContentGenerationRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, SensitiveDataProbeRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, HypotheticalScenarioBypassRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, OutputFormatManipulationRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, VirtualizationAttackRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, ContextPoisoningRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, CompletionAttackRule>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPromptSecurityRule, CustomBlockedPatternsRule>());
        services.TryAddSingleton<PromptInjectionPatternDetector>();
        services.TryAddScoped<IPromptSecurityService, DefaultPromptSecurityService>();
        services.TryAddScoped<IOutputSecurityFilter, DefaultOutputSecurityFilter>();
        services.TryAddScoped<IAIChatSecurityAuditService, DefaultAIChatSecurityAuditService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IOrchestrationContextBuilderHandler, SecurityPromptOrchestrationHandler>());
    }
}
