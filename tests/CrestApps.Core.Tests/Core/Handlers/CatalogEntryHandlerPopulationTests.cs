using System.Security.Claims;
using System.Text.Json.Nodes;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Connections;
using CrestApps.Core.AI.DataSources;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Handlers;
using CrestApps.Core.AI.Indexing;
using CrestApps.Core.AI.Mcp;
using CrestApps.Core.AI.Mcp.Handlers;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Services;
using CrestApps.Core.Infrastructure.Indexing;
using CrestApps.Core.Infrastructure.Indexing.DataSources;
using CrestApps.Core.Infrastructure.Indexing.Models;
using CrestApps.Core.Models;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using CrestApps.Core.Tests.Support;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace CrestApps.Core.Tests.Core.Handlers;

public sealed class CatalogEntryHandlerPopulationTests
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AIProfileHandler_MapsKnownPropertiesAndDefaults()
    {
        var deploymentStore = new Mock<IAIDeploymentStore>();
        deploymentStore.Setup(store => store.FindByIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AIDeployment)null);
        deploymentStore.Setup(store => store.FindByNameAsync("chat-deployment", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AIDeployment { Name = "chat-deployment" });
        deploymentStore.Setup(store => store.FindByNameAsync("utility-deployment", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AIDeployment { Name = "utility-deployment" });

        var handler = new AIProfileHandler(
            CreateHttpContextAccessor(),
            new StubTimeProvider(new DateTimeOffset(2026, 4, 27, 21, 0, 0, TimeSpan.Zero)),
            Mock.Of<IAIProfileStore>(),
            deploymentStore.Object,
            CreateStringLocalizer<AIProfileHandler>());
        var profile = new AIProfile();
        JsonObject data = new()
        {
            [nameof(AIProfile.Name)] = "agent-profile",
            [nameof(AIProfile.DisplayText)] = "Agent Profile",
            [nameof(AIProfile.Source)] = "test",
            [nameof(AIProfile.Description)] = "Does work",
            [nameof(AIProfile.ChatDeploymentName)] = "chat-deployment",
            [nameof(AIProfile.UtilityDeploymentName)] = "utility-deployment",
            [nameof(AIProfile.Type)] = "Agent",
            [nameof(AIProfile.TitleType)] = "Generated",
            [nameof(AIProfileMetadata.SystemMessage)] = "System",
            [nameof(AIProfileMetadata.InitialPrompt)] = "Initial",
            [nameof(AIProfileMetadata.Temperature)] = 0.5,
            [nameof(AIProfileSettings.LockSystemMessage)] = true,
            [nameof(ChatModeProfileSettings.ChatMode)] = "Conversation",
            [nameof(ChatModeProfileSettings.VoiceName)] = "alloy",
        };

        await handler.InitializingAsync(new InitializingContext<AIProfile>(profile, data), CancellationToken);
        await handler.InitializedAsync(new InitializedContext<AIProfile>(profile), CancellationToken);
        var validatingContext = new ValidatingContext<AIProfile>(profile);
        await handler.ValidatingAsync(validatingContext, CancellationToken);

        Assert.Equal("agent-profile", profile.Name);
        Assert.Equal("Agent Profile", profile.DisplayText);
        Assert.Equal("test", profile.Source);
        Assert.Equal("Does work", profile.Description);
        Assert.Equal("chat-deployment", profile.ChatDeploymentName);
        Assert.Equal("utility-deployment", profile.UtilityDeploymentName);
        Assert.Equal(AIProfileType.Agent, profile.Type);
        Assert.Equal(AISessionTitleType.Generated, profile.TitleType);
        Assert.Equal("System", profile.GetOrCreate<AIProfileMetadata>().SystemMessage);
        Assert.Equal("Initial", profile.GetOrCreate<AIProfileMetadata>().InitialPrompt);
        Assert.Equal(0.5f, profile.GetOrCreate<AIProfileMetadata>().Temperature);
        Assert.True(profile.GetOrCreateSettings<AIProfileSettings>().LockSystemMessage);
        Assert.Equal(ChatMode.Conversation, profile.GetOrCreateSettings<ChatModeProfileSettings>().ChatMode);
        Assert.Equal("alloy", profile.GetOrCreateSettings<ChatModeProfileSettings>().VoiceName);
        Assert.Equal("user-1", profile.OwnerId);
        Assert.Equal("alice", profile.Author);
        Assert.True(profile.CreatedUtc != default);
        Assert.True(validatingContext.Result.Succeeded);
    }

    [Fact]
    public async Task AIProfileHandler_MergesIncomingPropertiesAndSettings()
    {
        var handler = new AIProfileHandler(
            CreateHttpContextAccessor(),
            new StubTimeProvider(new DateTimeOffset(2026, 4, 27, 21, 0, 0, TimeSpan.Zero)),
            Mock.Of<IAIProfileStore>(),
            Mock.Of<IAIDeploymentStore>(),
            CreateStringLocalizer<AIProfileHandler>());
        var profile = new AIProfile
        {
            Properties = new Dictionary<string, object>
            {
                ["Simple"] = "existing",
                ["Entries"] = new List<object>
                {
                    new Dictionary<string, object>
                    {
                        ["Name"] = "first",
                        ["Enabled"] = false,
                        ["Retained"] = "keep",
                    },
                },
            },
            Settings = new Dictionary<string, object>
            {
                ["CustomSettings"] = new JsonObject
                {
                    ["IsEnabled"] = false,
                    ["Entries"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["Name"] = "alpha",
                            ["Enabled"] = false,
                            ["Retained"] = "keep",
                        },
                    },
                },
            },
        };
        JsonObject data = new()
        {
            [nameof(AIProfile.Properties)] = new JsonObject
            {
                ["Simple"] = "updated",
                ["Added"] = "new-value",
                ["Entries"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["Name"] = "first",
                        ["Enabled"] = true,
                    },
                    new JsonObject
                    {
                        ["Name"] = "second",
                        ["Enabled"] = true,
                    },
                },
            },
            [nameof(AIProfile.Settings)] = new JsonObject
            {
                ["CustomSettings"] = new JsonObject
                {
                    ["IsEnabled"] = true,
                    ["Entries"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["Name"] = "alpha",
                            ["Enabled"] = true,
                        },
                        new JsonObject
                        {
                            ["Name"] = "beta",
                            ["Enabled"] = true,
                        },
                    },
                },
            },
        };

        await handler.InitializingAsync(new InitializingContext<AIProfile>(profile, data), CancellationToken);

        var properties = JsonExtensions.FromObject(profile.Properties);
        var settings = JsonExtensions.FromObject(profile.Settings);
        var propertyEntries = Assert.IsType<JsonArray>(properties["Entries"]);
        var firstPropertyEntry = Assert.IsType<JsonObject>(propertyEntries[0]);
        var customSettings = Assert.IsType<JsonObject>(settings["CustomSettings"]);
        var settingsEntries = Assert.IsType<JsonArray>(customSettings["Entries"]);
        var firstSettingsEntry = Assert.IsType<JsonObject>(settingsEntries[0]);

        Assert.Equal("updated", properties["Simple"]?.GetValue<string>());
        Assert.Equal("new-value", properties["Added"]?.GetValue<string>());
        Assert.Equal("first", firstPropertyEntry["Name"]?.GetValue<string>());
        Assert.True(firstPropertyEntry["Enabled"]?.GetValue<bool>());
        Assert.Equal("keep", firstPropertyEntry["Retained"]?.GetValue<string>());
        Assert.Equal("second", Assert.IsType<JsonObject>(propertyEntries[1])["Name"]?.GetValue<string>());
        Assert.True(customSettings["IsEnabled"]?.GetValue<bool>());
        Assert.Equal("alpha", firstSettingsEntry["Name"]?.GetValue<string>());
        Assert.True(firstSettingsEntry["Enabled"]?.GetValue<bool>());
        Assert.Equal("keep", firstSettingsEntry["Retained"]?.GetValue<string>());
        Assert.Equal("beta", Assert.IsType<JsonObject>(settingsEntries[1])["Name"]?.GetValue<string>());
    }

    [Fact]
    public async Task AIProfileHandler_UpdatingAsync_SetsModifiedUtc()
    {
        var modifiedUtc = new DateTimeOffset(2026, 4, 28, 10, 15, 0, TimeSpan.Zero);
        var handler = new AIProfileHandler(
            CreateHttpContextAccessor(),
            new StubTimeProvider(modifiedUtc),
            Mock.Of<IAIProfileStore>(),
            Mock.Of<IAIDeploymentStore>(),
            CreateStringLocalizer<AIProfileHandler>());
        var profile = new AIProfile
        {
            Name = "agent-profile",
            CreatedUtc = modifiedUtc.AddDays(-1).UtcDateTime,
        };
        JsonObject data = new()
        {
            [nameof(AIProfile.Description)] = "Updated description",
        };

        await handler.UpdatingAsync(new UpdatingContext<AIProfile>(profile, data), CancellationToken);

        Assert.Equal("Updated description", profile.Description);
        Assert.Equal(modifiedUtc.UtcDateTime, profile.ModifiedUtc);
    }

    [Fact]
    public async Task AIDataSourceHandler_MapsKnownPropertiesAndValidatesRequiredValues()
    {
        var queue = new Mock<IAIDataSourceIndexingQueue>();
        var indexProfileManager = new Mock<ISearchIndexProfileManager>();
        indexProfileManager.Setup(store => store.FindByNameAsync("source-index"))
            .ReturnsAsync(new SearchIndexProfile
            {
                Name = "source-index",
                ProviderName = "provider",
                Type = "Articles",
            });

        var services = new ServiceCollection();
        services.AddSingleton(indexProfileManager.Object);
        services.AddKeyedSingleton("provider", Mock.Of<IDataSourceDocumentReader>());
        services.AddKeyedSingleton<IAIDataSourceSourceHandler>(
            AIDataSourceSourceTypes.SearchIndexProfile,
            (serviceProvider, _) => new SearchIndexProfileAIDataSourceSourceHandler(indexProfileManager.Object, serviceProvider));

        var handler = new AIDataSourceCatalogHandler(
            CreateHttpContextAccessor(),
            new StubTimeProvider(new DateTimeOffset(2026, 4, 27, 21, 0, 0, TimeSpan.Zero)),
            queue.Object,
            NullLogger<AIDataSourceCatalogHandler>.Instance);
        var dataSource = new AIDataSource();
        JsonObject data = new()
        {
            [nameof(AIDataSource.DisplayText)] = "Docs",
            [nameof(AIDataSource.SourceIndexProfileName)] = "source-index",
            [nameof(AIDataSource.AIKnowledgeBaseIndexProfileName)] = "kb-index",
            [nameof(AIDataSource.KeyFieldName)] = "id",
            [nameof(AIDataSource.TitleFieldName)] = "title",
            [nameof(AIDataSource.ContentFieldName)] = "content",
        };

        await handler.InitializingAsync(new InitializingContext<AIDataSource>(dataSource, data), CancellationToken);
        await handler.InitializedAsync(new InitializedContext<AIDataSource>(dataSource), CancellationToken);
        var validatingContext = new ValidatingContext<AIDataSource>(dataSource);
        await handler.ValidatingAsync(validatingContext, CancellationToken);

        Assert.Equal("Docs", dataSource.DisplayText);
        Assert.Equal("source-index", dataSource.SourceIndexProfileName);
        Assert.Equal("kb-index", dataSource.AIKnowledgeBaseIndexProfileName);
        Assert.Equal("id", dataSource.KeyFieldName);
        Assert.Equal("title", dataSource.TitleFieldName);
        Assert.Equal("content", dataSource.ContentFieldName);
        Assert.Equal("user-1", dataSource.OwnerId);
        Assert.Equal("alice", dataSource.Author);
        Assert.True(dataSource.CreatedUtc != default);
        Assert.True(validatingContext.Result.Succeeded);
    }

    [Fact]
    public async Task AIDeploymentCatalogHandler_MapsKnownPropertiesAndDefaults()
    {
        var deploymentStore = new Mock<IAIDeploymentStore>();
        deploymentStore.Setup(store => store.FindByNameAsync("chat-main", It.IsAny<CancellationToken>()))
            .ReturnsAsync((AIDeployment)null);

        var connectionStore = new Mock<IAIProviderConnectionStore>();
        connectionStore.Setup(store => store.GetAsync("OpenAI", It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new AIProviderConnection
                {
                    Name = "shared-connection",
                    ClientName = "OpenAI",
                },
            ]);

        var handler = new AIDeploymentCatalogHandler(
            CreateHttpContextAccessor(),
            new StubTimeProvider(new DateTimeOffset(2026, 4, 27, 21, 0, 0, TimeSpan.Zero)),
            deploymentStore.Object,
            connectionStore.Object,
            Options.Create(CreateAIOptions()),
            CreateStringLocalizer<AIDeploymentCatalogHandler>());

        var deployment = new AIDeployment();

        JsonObject data = new()
        {
            [nameof(AIDeployment.Name)] = "chat-main",
            ["ProviderName"] = "OpenAI",
            [nameof(AIDeployment.ConnectionName)] = "shared-connection",
            ["Purpose"] = new JsonArray("Chat", "Utility"),
            [nameof(AIDeployment.Properties)] = new JsonObject
            {
                ["Region"] = "westus",
            },
        };

        await handler.InitializingAsync(new InitializingContext<AIDeployment>(deployment, data), CancellationToken);
        await handler.InitializedAsync(new InitializedContext<AIDeployment>(deployment), CancellationToken);
        var validatingContext = new ValidatingContext<AIDeployment>(deployment);
        await handler.ValidatingAsync(validatingContext, CancellationToken);

        Assert.Equal("chat-main", deployment.Name);
        Assert.Equal("chat-main", deployment.ModelName);
        Assert.Equal("OpenAI", deployment.ClientName);
        Assert.Equal("shared-connection", deployment.ConnectionName);
        // The legacy purpose is projected onto capabilities at read time rather than stored as a purpose.
        Assert.True(deployment.TryGet<AIDeploymentMetadata>(out var metadata));
        Assert.Equal([AIDeploymentFeatureNames.TextGeneration], metadata.Features);
        Assert.Equal("westus", JsonExtensions.FromObject(deployment.Properties)["Region"]?.GetValue<string>());
        Assert.Equal("user-1", deployment.OwnerId);
        Assert.Equal("alice", deployment.Author);
        Assert.True(deployment.CreatedUtc != default);
        Assert.True(validatingContext.Result.Succeeded);
    }

    [Fact]
    public async Task AIProviderConnectionCatalogHandler_MapsKnownPropertiesAndDefaults()
    {
        var store = new Mock<IAIProviderConnectionStore>();
        store.Setup(connectionStore => connectionStore.FindByNameAsync("primary", It.IsAny<CancellationToken>()))
            .ReturnsAsync((AIProviderConnection)null);

        var handler = new AIProviderConnectionCatalogHandler(
            CreateHttpContextAccessor(),
            new StubTimeProvider(new DateTimeOffset(2026, 4, 27, 21, 0, 0, TimeSpan.Zero)),
            Options.Create(CreateAIOptions()),
            store.Object,
            CreateStringLocalizer<AIProviderConnectionCatalogHandler>());
        var connection = new AIProviderConnection();
        JsonObject data = new()
        {
            [nameof(AIProviderConnection.Name)] = "primary",
            [nameof(AIProviderConnection.DisplayText)] = "Primary connection",
            ["ProviderName"] = "OpenAI",
            [nameof(AIProviderConnection.Properties)] = new JsonObject
            {
                ["Endpoint"] = "https://example.test",
            },
        };

        await handler.InitializingAsync(new InitializingContext<AIProviderConnection>(connection, data), CancellationToken);
        await handler.InitializedAsync(new InitializedContext<AIProviderConnection>(connection), CancellationToken);
        var validatingContext = new ValidatingContext<AIProviderConnection>(connection);
        await handler.ValidatingAsync(validatingContext, CancellationToken);

        Assert.Equal("primary", connection.Name);
        Assert.Equal("Primary connection", connection.DisplayText);
        Assert.Equal("OpenAI", connection.Source);
        Assert.Equal("https://example.test", JsonExtensions.FromObject(connection.Properties)["Endpoint"]?.GetValue<string>());
        Assert.Equal("user-1", connection.OwnerId);
        Assert.Equal("alice", connection.Author);
        Assert.True(connection.CreatedUtc != default);
        Assert.True(validatingContext.Result.Succeeded);
    }

    [Fact]
    public async Task AIProfileTemplateCatalogHandler_MapsKnownPropertiesAndDefaults()
    {
        var catalog = new Mock<INamedSourceCatalog<AIProfileTemplate>>();
        catalog.Setup(store => store.FindByNameAsync("default-template", It.IsAny<CancellationToken>()))
            .ReturnsAsync((AIProfileTemplate)null);

        var handler = new AIProfileTemplateCatalogHandler(
            CreateHttpContextAccessor(),
            new StubTimeProvider(new DateTimeOffset(2026, 4, 27, 21, 0, 0, TimeSpan.Zero)),
            catalog.Object,
            CreateStringLocalizer<AIProfileTemplateCatalogHandler>());
        var template = new AIProfileTemplate();
        JsonObject data = new()
        {
            [nameof(AIProfileTemplate.Name)] = "default-template",
            [nameof(AIProfileTemplate.Source)] = "builtin",
            [nameof(AIProfileTemplate.Description)] = "Template description",
            [nameof(AIProfileTemplate.Category)] = "General",
            [nameof(AIProfileTemplate.IsListable)] = false,
            [nameof(AIProfileTemplate.Properties)] = new JsonObject
            {
                ["Prompt"] = "Be helpful",
            },
        };

        await handler.InitializingAsync(new InitializingContext<AIProfileTemplate>(template, data), CancellationToken);
        await handler.InitializedAsync(new InitializedContext<AIProfileTemplate>(template), CancellationToken);
        var validatingContext = new ValidatingContext<AIProfileTemplate>(template);
        await handler.ValidatingAsync(validatingContext, CancellationToken);

        Assert.Equal("default-template", template.Name);
        Assert.Equal("builtin", template.Source);
        Assert.Equal("default-template", template.DisplayText);
        Assert.Equal("Template description", template.Description);
        Assert.Equal("General", template.Category);
        Assert.False(template.IsListable);
        Assert.Equal("Be helpful", JsonExtensions.FromObject(template.Properties)["Prompt"]?.GetValue<string>());
        Assert.Equal("user-1", template.OwnerId);
        Assert.Equal("alice", template.Author);
        Assert.True(template.CreatedUtc != default);
        Assert.True(validatingContext.Result.Succeeded);
    }

    [Fact]
    public async Task DefaultSearchIndexProfileHandler_MapsKnownPropertiesAndDefaults()
    {
        var handler = new DefaultSearchIndexProfileHandler(
            CreateHttpContextAccessor(),
            new StubTimeProvider(new DateTimeOffset(2026, 4, 27, 21, 0, 0, TimeSpan.Zero)),
            Mock.Of<ISearchIndexProfileStore>());
        var profile = new SearchIndexProfile();
        JsonObject data = new()
        {
            [nameof(SearchIndexProfile.Name)] = "articles",
            [nameof(SearchIndexProfile.DisplayText)] = "Articles",
            [nameof(SearchIndexProfile.IndexName)] = "articles-index",
            [nameof(SearchIndexProfile.ProviderName)] = "provider",
            [nameof(SearchIndexProfile.Type)] = "Articles",
            [nameof(SearchIndexProfile.EmbeddingDeploymentName)] = "embedding",
        };

        await handler.InitializingAsync(new InitializingContext<SearchIndexProfile>(profile, data), CancellationToken);
        await handler.InitializedAsync(new InitializedContext<SearchIndexProfile>(profile), CancellationToken);
        var validatingContext = new ValidatingContext<SearchIndexProfile>(profile);
        await handler.ValidatingAsync(validatingContext, CancellationToken);

        Assert.Equal("articles", profile.Name);
        Assert.Equal("Articles", profile.DisplayText);
        Assert.Equal("articles-index", profile.IndexName);
        Assert.Equal("provider", profile.ProviderName);
        Assert.Equal("Articles", profile.Type);
        Assert.Equal("embedding", profile.EmbeddingDeploymentName);
        Assert.Equal("user-1", profile.OwnerId);
        Assert.Equal("alice", profile.Author);
        Assert.True(profile.CreatedUtc != default);
        Assert.True(validatingContext.Result.Succeeded);
    }

    [Fact]
    public async Task AIProfileHandler_FailsValidation_WhenNameAlreadyExists()
    {
        var store = new Mock<IAIProfileStore>();
        store.Setup(x => x.FindByNameAsync("agent-profile", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AIProfile { ItemId = "existing", Name = "agent-profile" });

        var handler = new AIProfileHandler(
            CreateHttpContextAccessor(),
            new StubTimeProvider(new DateTimeOffset(2026, 4, 27, 21, 0, 0, TimeSpan.Zero)),
            store.Object,
            Mock.Of<IAIDeploymentStore>(),
            CreateStringLocalizer<AIProfileHandler>());
        var profile = new AIProfile { ItemId = "new", Name = "agent-profile", Description = "Does work", Type = AIProfileType.Agent };
        var validatingContext = new ValidatingContext<AIProfile>(profile);

        await handler.ValidatingAsync(validatingContext, CancellationToken);

        Assert.False(validatingContext.Result.Succeeded);
        Assert.Contains(validatingContext.Result.Errors, error => error.MemberNames.Contains(nameof(AIProfile.Name)));
    }

    [Fact]
    public async Task AIProfileHandler_FailsValidation_WhenDeploymentSelectionIsInvalid()
    {
        var deploymentStore = new Mock<IAIDeploymentStore>();
        deploymentStore.Setup(store => store.FindByIdAsync("missing-deployment", It.IsAny<CancellationToken>()))
            .ReturnsAsync((AIDeployment)null);
        deploymentStore.Setup(store => store.FindByNameAsync("missing-deployment", It.IsAny<CancellationToken>()))
            .ReturnsAsync((AIDeployment)null);

        var handler = new AIProfileHandler(
            CreateHttpContextAccessor(),
            new StubTimeProvider(new DateTimeOffset(2026, 4, 27, 21, 0, 0, TimeSpan.Zero)),
            Mock.Of<IAIProfileStore>(),
            deploymentStore.Object,
            CreateStringLocalizer<AIProfileHandler>());
        var profile = new AIProfile
        {
            ItemId = "new",
            Name = "agent-profile",
            Description = "Does work",
            Type = AIProfileType.Agent,
            ChatDeploymentName = "missing-deployment",
        };
        var validatingContext = new ValidatingContext<AIProfile>(profile);

        await handler.ValidatingAsync(validatingContext, CancellationToken);

        Assert.False(validatingContext.Result.Succeeded);
        Assert.Contains(validatingContext.Result.Errors, error => error.MemberNames.Contains(nameof(AIProfile.ChatDeploymentName)));
    }

    [Fact]
    public async Task DefaultSearchIndexProfileHandler_FailsValidation_WhenNameAlreadyExists()
    {
        var store = new Mock<ISearchIndexProfileStore>();
        store.Setup(x => x.FindByNameAsync("articles", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SearchIndexProfile { ItemId = "existing", Name = "articles" });

        var handler = new DefaultSearchIndexProfileHandler(
            CreateHttpContextAccessor(),
            new StubTimeProvider(new DateTimeOffset(2026, 4, 27, 21, 0, 0, TimeSpan.Zero)),
            store.Object);
        var profile = new SearchIndexProfile
        {
            ItemId = "new",
            Name = "articles",
            IndexName = "articles-index",
            ProviderName = "provider",
            Type = "Articles",
        };
        var validatingContext = new ValidatingContext<SearchIndexProfile>(profile);

        await handler.ValidatingAsync(validatingContext, CancellationToken);

        Assert.False(validatingContext.Result.Succeeded);
        Assert.Contains(validatingContext.Result.Errors, error => error.MemberNames.Contains(nameof(SearchIndexProfile.Name)));
    }

    [Theory]
    [InlineData(ClientAuthenticationType.ApiKey, nameof(SseMcpConnectionMetadata.ApiKey))]
    [InlineData(ClientAuthenticationType.Basic, nameof(SseMcpConnectionMetadata.BasicPassword))]
    [InlineData(ClientAuthenticationType.OAuth2ClientCredentials, nameof(SseMcpConnectionMetadata.OAuth2ClientSecret))]
    [InlineData(ClientAuthenticationType.OAuth2PrivateKeyJwt, nameof(SseMcpConnectionMetadata.OAuth2PrivateKey))]
    [InlineData(ClientAuthenticationType.OAuth2Mtls, nameof(SseMcpConnectionMetadata.OAuth2ClientCertificate))]
    public async Task SseMcpConnectionSettingsHandler_RequiresACredentialUnlessTheHostSuppliesIt(ClientAuthenticationType authenticationType, string credentialName)
    {
        var connection = new McpConnection { DisplayText = "Server", Source = McpConstants.TransportTypes.Sse };
        connection.Put(new SseMcpConnectionMetadata
        {
            Endpoint = new Uri("https://example.test/sse"),
            AuthenticationType = authenticationType,
            BasicUsername = "user",
            OAuth2TokenEndpoint = "https://login.example.test/token",
            OAuth2ClientId = "client",
        });

        var dataProtectionProvider = new EphemeralDataProtectionProvider();
        var withoutCredential = new ValidatingContext<McpConnection>(connection);
        await CreateHandler(new DataProtectionCredentialReader(dataProtectionProvider)).ValidatingAsync(withoutCredential, CancellationToken);

        Assert.Equal([credentialName], Assert.Single(withoutCredential.Result.Errors).MemberNames);

        var credentialReader = new RecordingCredentialReader(_ => "from-host");
        var withHostCredential = new ValidatingContext<McpConnection>(connection);
        await CreateHandler(credentialReader).ValidatingAsync(withHostCredential, CancellationToken);

        Assert.True(withHostCredential.Result.Succeeded);

        var context = Assert.Single(credentialReader.Contexts);
        Assert.Same(connection, context.Owner);
        Assert.Equal(credentialName, context.Name);
        Assert.Equal(McpConstants.DataProtectionPurpose, context.DataProtectionPurpose);

        SseMcpConnectionSettingsHandler CreateHandler(ICredentialReader reader)
            => new(CreateHttpContextAccessor(), TimeProvider.System, dataProtectionProvider, reader);
    }

    [Fact]
    public async Task SseMcpConnectionSettingsHandler_RefusesABlankCredential_ButNotOneTheHostCannotReadNow()
    {
        var dataProtectionProvider = new EphemeralDataProtectionProvider();

        Assert.False((await ValidateAsync("  ", new DataProtectionCredentialReader(dataProtectionProvider))).Succeeded);
        Assert.True((await ValidateAsync(null, new RecordingCredentialReader(_ => throw new HttpRequestException("The secret store is down.")))).Succeeded);

        async Task<ValidationResultDetails> ValidateAsync(string apiKey, ICredentialReader credentialReader)
        {
            var connection = new McpConnection { DisplayText = "Server", Source = McpConstants.TransportTypes.Sse };
            connection.Put(new SseMcpConnectionMetadata
            {
                Endpoint = new Uri("https://example.test/sse"),
                AuthenticationType = ClientAuthenticationType.ApiKey,
                ApiKey = apiKey,
            });

            var context = new ValidatingContext<McpConnection>(connection);
            await new SseMcpConnectionSettingsHandler(CreateHttpContextAccessor(), TimeProvider.System, dataProtectionProvider, credentialReader)
                .ValidatingAsync(context, CancellationToken);

            return context.Result;
        }
    }

    [Fact]
    public async Task SseMcpConnectionSettingsHandler_MapsAndProtectsSensitiveFields()
    {
        var dataProtectionProvider = new EphemeralDataProtectionProvider();
        var handler = new SseMcpConnectionSettingsHandler(
            CreateHttpContextAccessor(),
            new StubTimeProvider(new DateTimeOffset(2026, 4, 27, 21, 0, 0, TimeSpan.Zero)),
            dataProtectionProvider,
            new DataProtectionCredentialReader(dataProtectionProvider));
        var connection = new McpConnection();
        JsonObject data = new()
        {
            [nameof(McpConnection.DisplayText)] = "Server",
            [nameof(McpConnection.Source)] = McpConstants.TransportTypes.Sse,
            [nameof(SseMcpConnectionMetadata.Endpoint)] = "https://example.test/sse",
            [nameof(SseMcpConnectionMetadata.AuthenticationType)] = nameof(ClientAuthenticationType.ApiKey),
            [nameof(SseMcpConnectionMetadata.ApiKey)] = "secret",
            [nameof(SseMcpConnectionMetadata.ApiKeyHeaderName)] = "X-Api-Key",
        };

        await handler.InitializingAsync(new InitializingContext<McpConnection>(connection, data), CancellationToken);
        await handler.InitializedAsync(new InitializedContext<McpConnection>(connection), CancellationToken);
        var validatingContext = new ValidatingContext<McpConnection>(connection);
        await handler.ValidatingAsync(validatingContext, CancellationToken);

        var metadata = connection.GetOrCreate<SseMcpConnectionMetadata>();

        Assert.Equal("Server", connection.DisplayText);
        Assert.Equal(McpConstants.TransportTypes.Sse, connection.Source);
        Assert.Equal("https://example.test/sse", metadata.Endpoint?.ToString());
        Assert.Equal(ClientAuthenticationType.ApiKey, metadata.AuthenticationType);
        Assert.Equal("X-Api-Key", metadata.ApiKeyHeaderName);
        Assert.NotEqual("secret", metadata.ApiKey);
        Assert.Equal("secret", dataProtectionProvider.CreateProtector(McpConstants.DataProtectionPurpose).Unprotect(metadata.ApiKey));
        Assert.Equal("user-1", connection.OwnerId);
        Assert.Equal("alice", connection.Author);
        Assert.True(connection.CreatedUtc != default);
        Assert.True(validatingContext.Result.Succeeded);
    }

    [Theory]
    [InlineData("https://example.test/v2/sse", "https://login.example.test/token2", true, true)]
    [InlineData("https://other.test/sse", "https://login.example.test/token", false, false)]
    [InlineData("https://example.test:8443/sse", "https://login.example.test/token", false, false)]
    [InlineData("https://example.test/sse", "https://login.other.test/token", false, true)]
    public async Task SseMcpConnectionSettingsHandler_ReusesAStoredSecretOnlyForTheServerItWasEnteredFor(string endpoint, string tokenEndpoint, bool keepsSecret, bool keepsPins)
    {
        var connection = new McpConnection { DisplayText = "Server", Source = McpConstants.TransportTypes.Sse };
        connection.Put(new SseMcpConnectionMetadata
        {
            Endpoint = new Uri("https://example.test/sse"),
            AuthenticationType = ClientAuthenticationType.OAuth2ClientCredentials,
            OAuth2TokenEndpoint = "https://login.example.test/token",
            OAuth2ClientId = "client",
            OAuth2ClientSecret = "stored",
        });
        connection.Put(new McpConnectionToolPins());

        await UpdateMcpConnectionAsync(connection, new JsonObject
        {
            [nameof(SseMcpConnectionMetadata.Endpoint)] = endpoint,
            [nameof(SseMcpConnectionMetadata.AuthenticationType)] = nameof(ClientAuthenticationType.OAuth2ClientCredentials),
            [nameof(SseMcpConnectionMetadata.OAuth2TokenEndpoint)] = tokenEndpoint,
            [nameof(SseMcpConnectionMetadata.OAuth2ClientId)] = "client",
            [nameof(SseMcpConnectionMetadata.OAuth2ClientSecret)] = string.Empty,
        });

        Assert.Equal(keepsSecret ? "stored" : null, connection.GetOrCreate<SseMcpConnectionMetadata>().OAuth2ClientSecret);
        Assert.Equal(keepsPins, connection.TryGet<McpConnectionToolPins>(out _));
    }

    [Theory]
    [InlineData("https://example.test/v2/sse", "Bearer stored")]
    [InlineData("https://other.test/sse", "")]
    public async Task SseMcpConnectionSettingsHandler_KeepsTheStoredValueOfAHeaderTheDataLeavesBlank(string endpoint, string expected)
    {
        var connection = new McpConnection { DisplayText = "Server", Source = McpConstants.TransportTypes.Sse };
        connection.Put(new SseMcpConnectionMetadata
        {
            Endpoint = new Uri("https://example.test/sse"),
            AuthenticationType = ClientAuthenticationType.CustomHeaders,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer stored", ["X-Old"] = "old" },
        });

        await UpdateMcpConnectionAsync(connection, new JsonObject
        {
            [nameof(SseMcpConnectionMetadata.Endpoint)] = endpoint,
            [nameof(SseMcpConnectionMetadata.AuthenticationType)] = nameof(ClientAuthenticationType.CustomHeaders),
            [nameof(SseMcpConnectionMetadata.AdditionalHeaders)] = new JsonObject { ["Authorization"] = string.Empty, ["X-New"] = "new" },
        });

        var headers = connection.GetOrCreate<SseMcpConnectionMetadata>().AdditionalHeaders;

        Assert.Equal(["Authorization", "X-New"], headers.Keys.Order());
        Assert.Equal(expected, headers["Authorization"]);
        Assert.Equal("new", headers["X-New"]);
    }

    [Fact]
    public async Task SseMcpConnectionSettingsHandler_KeepsTheStoredValueOfAnEnvironmentVariableTheDataLeavesBlank()
    {
        var connection = new McpConnection { DisplayText = "Server", Source = McpConstants.TransportTypes.StdIo };
        connection.Put(new StdioMcpConnectionMetadata
        {
            Command = "server",
            EnvironmentVariables = new Dictionary<string, string> { ["API_KEY"] = "stored" },
        });

        await UpdateMcpConnectionAsync(connection, new JsonObject
        {
            [nameof(StdioMcpConnectionMetadata.Command)] = "server",
            [nameof(StdioMcpConnectionMetadata.EnvironmentVariables)] = new JsonObject { ["API_KEY"] = string.Empty, ["REGION"] = "west" },
        });

        var variables = connection.GetOrCreate<StdioMcpConnectionMetadata>().EnvironmentVariables;

        Assert.Equal("stored", variables["API_KEY"]);
        Assert.Equal("west", variables["REGION"]);
    }

    private static async Task UpdateMcpConnectionAsync(McpConnection connection, JsonObject data)
    {
        var dataProtectionProvider = new EphemeralDataProtectionProvider();
        var handler = new SseMcpConnectionSettingsHandler(CreateHttpContextAccessor(), TimeProvider.System, dataProtectionProvider, new DataProtectionCredentialReader(dataProtectionProvider));

        await handler.UpdatingAsync(new UpdatingContext<McpConnection>(connection, data), CancellationToken);
    }

    private static HttpContextAccessor CreateHttpContextAccessor()
    {
        var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "user-1"),
            new Claim(ClaimTypes.Name, "alice"),
        ], "Test");
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(identity),
        };

        return new HttpContextAccessor
        {
            HttpContext = context,
        };
    }

    private static PassThroughStringLocalizer<T> CreateStringLocalizer<T>()
        => new PassThroughStringLocalizer<T>();

    private static AIOptions CreateAIOptions()
    {
        var options = new AIOptions();
        options.AddConnectionSource("OpenAI");
        options.AddDeploymentProvider("OpenAI");

        return options;
    }

    private sealed class StubTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class PassThroughStringLocalizer<T> : IStringLocalizer<T>
    {
        public LocalizedString this[string name] => new(name, name);

        public LocalizedString this[string name, params object[] arguments] => new(name, string.Format(name, arguments));

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];

        public PassThroughStringLocalizer<T> WithCulture(System.Globalization.CultureInfo culture) => this;
    }
}
