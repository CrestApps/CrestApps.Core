using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using CrestApps.Core.AI.Chat;
using CrestApps.Core.AI.Chat.Handlers;
using CrestApps.Core.AI.Chat.Hubs;
using CrestApps.Core.AI.Chat.Models;
using CrestApps.Core.AI.Chat.Services;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.DataSources;
using CrestApps.Core.AI.Exceptions;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.ResponseHandling;
using CrestApps.Core.AI.Services;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Mvc.Web.Areas.ChatInteractions.Hubs;
using CrestApps.Core.Services;
using CrestApps.Core.Startup.Shared.Services;
using CrestApps.Core.Tests.Core.Orchestration;
using CrestApps.Core.Tests.Support;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CrestApps.Core.Tests.Framework.Mvc;

public sealed class ChatInteractionHubTests
{
    [Fact]
    public async Task SaveSettings_PersistsCoreAndTemplateSettings()
    {
        // Arrange
        var interaction = new ChatInteraction
        {
            ItemId = "chat-1",
            Title = "Original title",
        };

        var managerMock = new Mock<ICatalogManager<ChatInteraction>>();
        managerMock.Setup(manager => manager
            .FindByIdAsync(interaction.ItemId))
            .Returns(new ValueTask<ChatInteraction>(interaction));
        managerMock.Setup(manager => manager.UpdateAsync(interaction, null))
            .Returns(ValueTask.CompletedTask);

        var callerMock = new Mock<IChatInteractionHubClient>();
        callerMock.Setup(client => client
            .SettingsSaved(interaction.ItemId, "Updated title"))
            .Returns(Task.CompletedTask);

        var clientsMock = new Mock<IHubCallerClients<IChatInteractionHubClient>>();
        clientsMock.SetupGet(clients => clients.Caller).Returns(callerMock.Object);

        var toolOptions = new AIToolDefinitionOptions();
        toolOptions.SetTool("selectable-tool", new AIToolDefinitionEntry(typeof(object)));
        toolOptions.SetTool("hidden-tool", new AIToolDefinitionEntry(typeof(object)) { Hidden = true });
        var profileManagerMock = new Mock<IAIProfileManager>();
        profileManagerMock.Setup(manager => manager.GetAsync(AIProfileType.Agent, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                BuildAgent("agent-a", "Agent A"),
                BuildAgent("agent-b", "Agent B"),
            ]);

        var serviceProvider = new ServiceCollection()
            .AddSingleton(managerMock.Object)
            .AddSingleton(new Mock<IChatInteractionPromptStore>(MockBehavior.Strict).Object)
            .AddSingleton<IChatInteractionSettingsHandler>(new PromptTemplateChatInteractionSettingsHandler())
            .AddSingleton(profileManagerMock.Object)
            .AddSingleton(Microsoft.Extensions.Options.Options.Create(toolOptions))
            .BuildServiceProvider();

        var siteSettings = CreateSiteSettingsStore();

        var hub = new ChatInteractionHub(
            serviceProvider,
            TimeProvider.System,
            CreateCitationCollector(),
            siteSettings,
            NullLogger<ChatInteractionHub>.Instance)
        {
            Clients = clientsMock.Object,
        };

        using var json = JsonDocument.Parse("""
            {
              "title":"Updated title",
              "toolNames":["selectable-tool","hidden-tool"],
              "agentNames":["agent-a","agent-b"],
              "promptTemplates":[
                {
                  "templateId":"template-1",
                  "promptParameters":"{\"topic\":\"embeddings\"}"
                }
              ]
            }
            """);

        // Act
        await hub.SaveSettings(interaction.ItemId, json.RootElement.Clone());

        // Assert
        Assert.Equal("Updated title", interaction.Title);
        Assert.Equal(["selectable-tool"], interaction.ToolNames);
        Assert.Equal(["agent-a", "agent-b"], interaction.AgentNames);
        var promptTemplateMetadata = interaction.GetOrCreate<PromptTemplateMetadata>();
        var template = Assert.Single(promptTemplateMetadata.Templates);
        Assert.Equal("template-1", template.TemplateId);
        Assert.NotNull(template.Parameters);
        Assert.Equal("embeddings", Assert.IsType<string>(template.Parameters["topic"]));

        managerMock.Verify(manager => manager.FindByIdAsync(interaction.ItemId), Times.Once);
        managerMock.Verify(manager => manager.UpdateAsync(interaction, null), Times.Once);
        callerMock.Verify(client => client.SettingsSaved(interaction.ItemId, "Updated title"), Times.Once);
    }

    [Fact]
    public async Task SaveSettings_FiltersHiddenToolsAndSystemAgents()
    {
        var interaction = new ChatInteraction
        {
            ItemId = "chat-visibility",
            Title = "Visibility test",
        };

        var managerMock = new Mock<ICatalogManager<ChatInteraction>>();
        managerMock.Setup(manager => manager.FindByIdAsync(interaction.ItemId))
            .Returns(new ValueTask<ChatInteraction>(interaction));
        managerMock.Setup(manager => manager.UpdateAsync(interaction, null))
            .Returns(ValueTask.CompletedTask);

        var toolOptions = new AIToolDefinitionOptions();
        toolOptions.SetTool("selectable-tool", new AIToolDefinitionEntry(typeof(object)));
        toolOptions.SetTool("system-tool", new AIToolDefinitionEntry(typeof(object)) { IsSystemTool = true });
        toolOptions.SetTool("hidden-tool", new AIToolDefinitionEntry(typeof(object)) { Hidden = true });

        var profileManagerMock = new Mock<IAIProfileManager>();
        profileManagerMock.Setup(manager => manager.GetAsync(AIProfileType.Agent, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                BuildAgent("selectable-agent", "Selectable Agent"),
                BuildAgent("system-agent", "System Agent", isSystem: true),
                BuildAgent("always-agent", "Always Agent", availability: AgentAvailability.AlwaysAvailable),
            ]);

        var callerMock = new Mock<IChatInteractionHubClient>();
        callerMock.Setup(client => client.SettingsSaved(interaction.ItemId, interaction.Title))
            .Returns(Task.CompletedTask);

        var clientsMock = new Mock<IHubCallerClients<IChatInteractionHubClient>>();
        clientsMock.SetupGet(clients => clients.Caller).Returns(callerMock.Object);

        var serviceProvider = new ServiceCollection()
            .AddSingleton(managerMock.Object)
            .AddSingleton(new Mock<IChatInteractionPromptStore>(MockBehavior.Strict).Object)
            .AddSingleton(profileManagerMock.Object)
            .AddSingleton(Microsoft.Extensions.Options.Options.Create(toolOptions))
            .BuildServiceProvider();

        var hub = new ChatInteractionHub(
            serviceProvider,
            TimeProvider.System,
            CreateCitationCollector(),
            CreateSiteSettingsStore(),
            NullLogger<ChatInteractionHub>.Instance)
        {
            Clients = clientsMock.Object,
        };

        using var json = JsonDocument.Parse("""
            {
              "toolNames":["selectable-tool","system-tool","hidden-tool"],
              "agentNames":["selectable-agent","system-agent","always-agent"]
            }
            """);

        await hub.SaveSettings(interaction.ItemId, json.RootElement.Clone());

        Assert.Equal(["selectable-tool"], interaction.ToolNames);
        Assert.Equal(["selectable-agent"], interaction.AgentNames);
    }

    [Fact]
    public async Task SaveSettings_WithDataSourceSettings_PersistsRagMetadata()
    {
        // Arrange
        var interaction = new ChatInteraction
        {
            ItemId = "chat-2",
            Title = "Knowledge chat",
        };

        var managerMock = new Mock<ICatalogManager<ChatInteraction>>();
        managerMock.Setup(manager => manager
            .FindByIdAsync(interaction.ItemId))
            .Returns(new ValueTask<ChatInteraction>(interaction));
        managerMock.Setup(manager => manager.UpdateAsync(interaction, null))
            .Returns(ValueTask.CompletedTask);
        var dataSourceCatalog = new Mock<IAIDataSourceStore>();
        dataSourceCatalog.Setup(catalog => catalog
            .FindByIdAsync("datasource-1"))
            .ReturnsAsync(new AIDataSource { ItemId = "datasource-1" });
        var toolOptions = new AIToolDefinitionOptions();
        var profileManagerMock = new Mock<IAIProfileManager>();
        profileManagerMock.Setup(manager => manager.GetAsync(AIProfileType.Agent, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var services = new ServiceCollection()
            .AddSingleton(managerMock.Object)
            .AddSingleton(new Mock<IChatInteractionPromptStore>(MockBehavior.Strict).Object)
            .AddSingleton(dataSourceCatalog.Object)
            .AddSingleton<IChatInteractionSettingsHandler, DataSourceChatInteractionSettingsHandler>()
            .AddSingleton(profileManagerMock.Object)
            .AddSingleton(Microsoft.Extensions.Options.Options.Create(toolOptions))
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        var serviceProvider = services.BuildServiceProvider();

        var callerMock = new Mock<IChatInteractionHubClient>();
        callerMock.Setup(client => client
            .SettingsSaved(interaction.ItemId, interaction.Title))
            .Returns(Task.CompletedTask);

        var clientsMock = new Mock<IHubCallerClients<IChatInteractionHubClient>>();
        clientsMock.SetupGet(clients => clients.Caller).Returns(callerMock.Object);

        var siteSettings = CreateSiteSettingsStore();

        var hub = new ChatInteractionHub(
            serviceProvider,
            TimeProvider.System,
            CreateCitationCollector(),
            siteSettings,
            NullLogger<ChatInteractionHub>.Instance)
        {
            Clients = clientsMock.Object,
        };

        using var json = JsonDocument.Parse("""
            {
              "dataSourceId":"datasource-1",
              "strictness":4,
              "topNDocuments":7,
              "isInScope":false,
              "filter":"category eq 'docs'"
            }
            """);

        // Act
        await hub.SaveSettings(interaction.ItemId, json.RootElement.Clone());

        // Assert
        var dataSourceMetadata = interaction.GetOrCreate<DataSourceMetadata>();
        Assert.Equal("datasource-1", dataSourceMetadata.DataSourceId);
        var ragMetadata = interaction.GetOrCreate<AIDataSourceRagMetadata>();
        Assert.Equal(4, ragMetadata.Strictness);
        Assert.Equal(7, ragMetadata.TopNDocuments);
        Assert.False(ragMetadata.IsInScope);
        Assert.Equal("category eq 'docs'", ragMetadata.Filter);

        managerMock.Verify(manager => manager.FindByIdAsync(interaction.ItemId), Times.Once);
        managerMock.Verify(manager => manager.UpdateAsync(interaction, null), Times.Once);
        callerMock.Verify(client => client.SettingsSaved(interaction.ItemId, interaction.Title), Times.Once);
    }

    [Fact]
    public async Task SaveSettings_WithInvalidFilter_ReturnsAnErrorAndSavesNothing()
    {
        // Arrange
        var interaction = new ChatInteraction
        {
            ItemId = "chat-3",
            Title = "Knowledge chat",
        };

        interaction.Put(new AIDataSourceRagMetadata { Filter = "category eq 'news'" });

        var managerMock = new Mock<ICatalogManager<ChatInteraction>>();
        managerMock.Setup(manager => manager
            .FindByIdAsync(interaction.ItemId))
            .Returns(new ValueTask<ChatInteraction>(interaction));

        var serviceProvider = new ServiceCollection()
            .AddSingleton(managerMock.Object)
            .AddSingleton(new Mock<IChatInteractionPromptStore>(MockBehavior.Strict).Object)
            .AddSingleton<IODataValidator, ODataFilterValidator>()
            .AddSingleton<IChatInteractionSettingsHandler, DataSourceChatInteractionSettingsHandler>()
            .AddSingleton(typeof(ILogger<>), typeof(NullLogger<>))
            .BuildServiceProvider();

        var callerMock = new Mock<IChatInteractionHubClient>();
        callerMock.Setup(client => client
            .ReceiveError(It.IsAny<string>()))
            .Returns(Task.CompletedTask);

        var clientsMock = new Mock<IHubCallerClients<IChatInteractionHubClient>>();
        clientsMock.SetupGet(clients => clients.Caller).Returns(callerMock.Object);

        var hub = new ChatInteractionHub(
            serviceProvider,
            TimeProvider.System,
            CreateCitationCollector(),
            CreateSiteSettingsStore(),
            NullLogger<ChatInteractionHub>.Instance)
        {
            Clients = clientsMock.Object,
        };

        using var json = JsonDocument.Parse("""
            {
              "title":"Renamed",
              "filter":"category eq 'docs"
            }
            """);

        // Act
        await hub.SaveSettings(interaction.ItemId, json.RootElement.Clone());

        // Assert
        callerMock.Verify(client => client.ReceiveError("Invalid filter value. It must be a valid OData filter."), Times.Once);
        callerMock.Verify(client => client.SettingsSaved(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        managerMock.Verify(manager => manager.UpdateAsync(It.IsAny<ChatInteraction>(), It.IsAny<JsonNode>()), Times.Never);
        Assert.Equal("Knowledge chat", interaction.Title);
        Assert.Equal("category eq 'news'", interaction.GetOrCreate<AIDataSourceRagMetadata>().Filter);
    }

    [Fact]
    public void GetFriendlyErrorMessage_WithInvalidChatModelSettings_ReturnsInteractionGuidance()
    {
        var hub = new TestChatInteractionHub(new ServiceCollection().BuildServiceProvider())
        {
            Clients = new Mock<IHubCallerClients<IChatInteractionHubClient>>().Object,
        };

        var message = hub.GetFriendlyErrorMessageForTest(new AIDeploymentNotFoundException("Unable to resolve a chat deployment for the profile."));

        Assert.Equal("The chat model settings are missing or invalid. Update the Chat model in this chat interaction, the linked AI Profile, or the global AI settings.", message);
    }

    [Fact]
    public void GetFriendlyErrorMessage_WithProviderNotFound_ReturnsModelOrEndpointGuidance()
    {
        var hub = new TestChatInteractionHub(new ServiceCollection().BuildServiceProvider())
        {
            Clients = new Mock<IHubCallerClients<IChatInteractionHubClient>>().Object,
        };

        var notFound = new HttpRequestException(
            "Response status code does not indicate success: 404 (Not Found).",
            inner: null,
            statusCode: HttpStatusCode.NotFound);

        var message = hub.GetFriendlyErrorMessageForTest(notFound);

        Assert.Equal("The AI provider could not find the requested model or endpoint (404). Verify that the deployment's model name exists on the provider and that the connection endpoint is correct. If you are using Ollama, make sure the model has been pulled first.", message);
    }

    [Fact]
    public async Task SynthesizeSpeech_WithTextOverTheCap_IsRefusedBeforeAnythingIsLoaded()
    {
        var managerMock = new Mock<ICatalogManager<ChatInteraction>>();
        var serviceProvider = new ServiceCollection()
            .AddSingleton(managerMock.Object)
            .BuildServiceProvider();
        var callerMock = new Mock<IChatInteractionHubClient>();
        var clientsMock = new Mock<IHubCallerClients<IChatInteractionHubClient>>();
        clientsMock.SetupGet(clients => clients.Caller).Returns(callerMock.Object);
        var hub = new TestChatInteractionHub(serviceProvider)
        {
            Clients = clientsMock.Object,
        };

        await hub.SynthesizeSpeech("chat-1", new string('a', 10_001));

        callerMock.Verify(client => client.ReceiveError("The text is too long to read aloud."), Times.Once);
        managerMock.Verify(manager => manager.FindByIdAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ClearHistory_DeletesPromptsAndInvokesHistoryHandlers()
    {
        // Arrange
        var interaction = new ChatInteraction
        {
            ItemId = "chat-3",
            Title = "Chat with generated files",
        };

        var managerMock = new Mock<ICatalogManager<ChatInteraction>>();
        managerMock.Setup(manager => manager
            .FindByIdAsync(interaction.ItemId))
            .Returns(new ValueTask<ChatInteraction>(interaction));

        var prompts = new List<ChatInteractionPrompt>
        {
            new()
            {
                ItemId = "prompt-1",
                ChatInteractionId = interaction.ItemId,
                References = new Dictionary<string, AICompletionReference>
                {
                    ["[doc:1]"] = new() { ReferenceId = "gen-1", IsGenerated = true },
                },
            },
        };

        var promptStoreMock = new Mock<IChatInteractionPromptStore>();
        promptStoreMock
            .Setup(store => store.GetPromptsAsync(interaction.ItemId))
            .ReturnsAsync(prompts);
        promptStoreMock
            .Setup(store => store.DeleteAllPromptsAsync(interaction.ItemId))
            .ReturnsAsync(prompts.Count);

        var historyHandlerMock = new Mock<IChatInteractionHistoryHandler>();

        var serviceProvider = new ServiceCollection()
            .AddSingleton(managerMock.Object)
            .AddSingleton(promptStoreMock.Object)
            .AddSingleton(historyHandlerMock.Object)
            .BuildServiceProvider();

        var callerMock = new Mock<IChatInteractionHubClient>();
        callerMock.Setup(client => client.HistoryCleared(interaction.ItemId))
            .Returns(Task.CompletedTask);

        var clientsMock = new Mock<IHubCallerClients<IChatInteractionHubClient>>();
        clientsMock.SetupGet(clients => clients.Caller).Returns(callerMock.Object);

        var hub = new ChatInteractionHub(
            serviceProvider,
            TimeProvider.System,
            CreateCitationCollector(),
            CreateSiteSettingsStore(),
            NullLogger<ChatInteractionHub>.Instance)
        {
            Clients = clientsMock.Object,
        };

        // Act
        await hub.ClearHistory(interaction.ItemId);

        // Assert
        promptStoreMock.Verify(store => store.GetPromptsAsync(interaction.ItemId), Times.Once);
        promptStoreMock.Verify(store => store.DeleteAllPromptsAsync(interaction.ItemId), Times.Once);
        historyHandlerMock.Verify(
            handler => handler.HistoryClearedAsync(interaction, prompts, It.IsAny<CancellationToken>()),
            Times.Once);
        callerMock.Verify(client => client.HistoryCleared(interaction.ItemId), Times.Once);
    }

    /// <summary>
    /// Verifies prompt persistence, group membership, and handler dispatch retain the caller's
    /// cancellation token around conversation-history construction.
    /// </summary>
    [Fact]
    public async Task HandlePromptAsync_PropagatesCancellationTokenAroundHistoryConstruction()
    {
        using var cancellationSource = new CancellationTokenSource();
        var cancellationToken = cancellationSource.Token;
        var interaction = new ChatInteraction
        {
            ItemId = "interaction",
            Title = "Existing title",
        };
        var interactionManagerMock = new Mock<ICatalogManager<ChatInteraction>>();
        interactionManagerMock
            .Setup(manager => manager.FindByIdAsync(interaction.ItemId, cancellationToken))
            .Returns(new ValueTask<ChatInteraction>(interaction));
        var promptStoreMock = new Mock<IChatInteractionPromptStore>();
        promptStoreMock
            .Setup(store => store.CreateAsync(
                It.Is<ChatInteractionPrompt>(prompt => prompt.ItemId == "new-prompt"),
                cancellationToken))
            .Returns(ValueTask.CompletedTask);
        promptStoreMock
            .Setup(store => store.GetPromptsAsync(interaction.ItemId))
            .ReturnsAsync([]);
        ChatResponseHandlerContext handlerContext = null;
        var handlerMock = new Mock<IChatResponseHandler>();
        handlerMock
            .Setup(handler => handler.HandleAsync(
                It.IsAny<ChatResponseHandlerContext>(),
                cancellationToken))
            .Callback<ChatResponseHandlerContext, CancellationToken>(
                (context, _) => handlerContext = context)
            .ReturnsAsync(ChatResponseHandlerResult.Deferred());
        var handlerResolverMock = new Mock<IChatResponseHandlerResolver>();
        handlerResolverMock
            .Setup(resolver => resolver.Resolve(null, ChatMode.TextInput))
            .Returns(handlerMock.Object);
        var services = new ServiceCollection()
            .AddSingleton(interactionManagerMock.Object)
            .AddSingleton(promptStoreMock.Object)
            .AddSingleton(handlerResolverMock.Object)
            .BuildServiceProvider();
        var contextMock = new Mock<HubCallerContext>();
        contextMock.SetupGet(context => context.ConnectionId).Returns("connection");
        contextMock.SetupGet(context => context.ConnectionAborted).Returns(cancellationToken);
        var groupsMock = new Mock<IGroupManager>();
        groupsMock
            .Setup(groups => groups.AddToGroupAsync(
                "connection",
                ChatInteractionHubBase.GetInteractionGroupName(interaction.ItemId),
                cancellationToken))
            .Returns(Task.CompletedTask);
        var hub = new TestChatInteractionHub(services)
        {
            Context = contextMock.Object,
            Groups = groupsMock.Object,
        };
        var channel = Channel.CreateUnbounded<CompletionPartialMessage>();

        await hub.HandlePromptForTestAsync(
            channel.Writer,
            services,
            interaction.ItemId,
            "prompt",
            cancellationToken);

        Assert.NotNull(handlerContext);
        var historyMessage = Assert.Single(handlerContext.ConversationHistory);
        Assert.Equal(ChatRole.User, historyMessage.Role);
        Assert.Equal("prompt", historyMessage.Text);
        interactionManagerMock.Verify(
            manager => manager.FindByIdAsync(interaction.ItemId, cancellationToken),
            Times.Once);
        promptStoreMock.Verify(
            store => store.CreateAsync(It.IsAny<ChatInteractionPrompt>(), cancellationToken),
            Times.Once);
        groupsMock.Verify(
            groups => groups.AddToGroupAsync(
                "connection",
                ChatInteractionHubBase.GetInteractionGroupName(interaction.ItemId),
                cancellationToken),
            Times.Once);
        handlerMock.Verify(
            handler => handler.HandleAsync(
                It.IsAny<ChatResponseHandlerContext>(),
                cancellationToken),
            Times.Once);
    }

    /// <summary>
    /// A Stop click once the answer has streamed cancels the stream, and SignalR then disposes the hub and
    /// its invocation scope while the assistant prompt is still being completed. The turn must be committed
    /// anyway: the user prompt, the full answer and the interaction's new title.
    /// </summary>
    [Fact]
    public async Task SendMessage_WhenStoppedAfterTheAnswerStreamed_StillCommitsTheTurn()
    {
        var interaction = new ChatInteraction
        {
            ItemId = "interaction",
        };
        var completionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handlerMock = new Mock<IChatResponseHandler>();
        handlerMock
            .Setup(handler => handler.HandleAsync(It.IsAny<ChatResponseHandlerContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ChatResponseHandlerResult.Streaming(StreamAnswerAsync("Hello", " there")));
        var handlerResolverMock = new Mock<IChatResponseHandlerResolver>();
        handlerResolverMock
            .Setup(resolver => resolver.Resolve(It.IsAny<string>(), It.IsAny<ChatMode>()))
            .Returns(handlerMock.Object);

        var rootServices = new ServiceCollection()
            .AddSingleton(handlerResolverMock.Object)
            .AddSingleton<TestStoreDatabase>()
            .AddScoped<TestStoreSession>()
            .AddScoped<IStoreCommitter>(services => services.GetRequiredService<TestStoreSession>())
            .AddScoped(services => CreateStagingInteractionManager(services.GetRequiredService<TestStoreSession>(), interaction))
            .AddScoped(services => CreateStagingPromptStore(services.GetRequiredService<TestStoreSession>()))
            .BuildServiceProvider();

        // SignalR creates the hub in an invocation scope and disposes both when the stream ends.
        var invocationScope = rootServices.CreateAsyncScope();
        var contextMock = new Mock<HubCallerContext>();
        contextMock.SetupGet(context => context.ConnectionId).Returns("connection");
        var hub = new TestChatInteractionHub(invocationScope.ServiceProvider)
        {
            Context = contextMock.Object,
            Groups = new Mock<IGroupManager>().Object,
            AssistantPromptCreated = async () =>
            {
                completionStarted.TrySetResult();
                await releaseCompletion.Task;
            },
        };
        using var stop = new CancellationTokenSource();

        var reader = hub.SendMessage(interaction.ItemId, "Hi", stop.Token);

        await completionStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        stop.Cancel();
        await invocationScope.DisposeAsync();
        hub.Dispose();
        releaseCompletion.SetResult();

        var streamed = new List<string>();

        await foreach (var message in reader.ReadAllAsync(TestContext.Current.CancellationToken))
        {
            streamed.Add(message.Content);
        }

        Assert.Equal(["Hello", " there"], streamed);

        var committed = rootServices.GetRequiredService<TestStoreDatabase>().Committed.ToList();
        var prompts = committed.OfType<ChatInteractionPrompt>().ToList();

        Assert.Collection(
            prompts,
            prompt =>
            {
                Assert.Equal(ChatRole.User, prompt.Role);
                Assert.Equal("Hi", prompt.Text);
            },
            prompt =>
            {
                Assert.Equal(ChatRole.Assistant, prompt.Role);
                Assert.Equal("Hello there", prompt.Text);
            });
        Assert.Contains(interaction, committed);
        Assert.Equal("Hi", interaction.Title);
    }

    /// <summary>
    /// A message the user sends for the running answer joins it at the next step, and splits it where it did.
    /// </summary>
    [Fact]
    public async Task SteerRun_DuringAToolCall_SavesTheAnswerSoFarThenTheMessageThenTheRest()
    {
        var token = TestContext.Current.CancellationToken;
        var interaction = new ChatInteraction
        {
            ItemId = "steered-interaction",
            Title = "Existing title",
        };
        var work = new WorkTool();
        var model = new RoundsChatClient(
            [new TextContent("Let me look."), WorkTool.Call("c1")],
            [WorkTool.Call("c2")],
            [new TextContent("Went left.")]);

        var handlerMock = new Mock<IChatResponseHandler>();
        handlerMock
            .Setup(handler => handler.HandleAsync(It.IsAny<ChatResponseHandlerContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ChatResponseHandlerContext context, CancellationToken _) =>
                ChatResponseHandlerResult.Streaming(work.StreamAsync(model, context.ConversationHistory, token)));
        var handlerResolverMock = new Mock<IChatResponseHandlerResolver>();
        handlerResolverMock
            .Setup(resolver => resolver.Resolve(It.IsAny<string>(), It.IsAny<ChatMode>()))
            .Returns(handlerMock.Object);

        await using var rootServices = new ServiceCollection()
            .AddSingleton(handlerResolverMock.Object)
            .AddSingleton<TestStoreDatabase>()
            .AddScoped<TestStoreSession>()
            .AddScoped<IStoreCommitter>(services => services.GetRequiredService<TestStoreSession>())
            .AddScoped(services => CreateStagingInteractionManager(services.GetRequiredService<TestStoreSession>(), interaction))
            .AddScoped(services => CreateStagingPromptStore(services.GetRequiredService<TestStoreSession>()))
            .BuildServiceProvider();

        TestChatInteractionHub CreateHub(string connectionId = "connection")
        {
            var contextMock = new Mock<HubCallerContext>();
            contextMock.SetupGet(context => context.ConnectionId).Returns(connectionId);

            return new TestChatInteractionHub(rootServices)
            {
                Context = contextMock.Object,
                Groups = new Mock<IGroupManager>().Object,
            };
        }

        // No answer is being written.
        Assert.False((await CreateHub().SteerRun(interaction.ItemId, "card-1", "Go left.")).IsAccepted);

        var reader = CreateHub().SendMessage(interaction.ItemId, "Find the way.", token);

        await work.WaitForCallAsync();
        Assert.False((await CreateHub("other-tab").SteerRun(interaction.ItemId, "card-0", "Go right.")).IsAccepted);
        Assert.True((await CreateHub().SteerRun(interaction.ItemId, "card-1", "Go left.")).IsAccepted);
        work.Finish("A fork.");

        // The message joined the answer. The next one is too late: the answer ends without another step.
        await work.WaitForCallAsync();
        work.Finish("A door.");

        var chunks = await reader.ReadAllAsync(token).ToListAsync(token);

        Assert.Equal(["user:Find the way.", "call:c1", "result:c1", "user:Go left."], TurnSteeringTests.Describe(model.Requests[1]));

        var saved = rootServices.GetRequiredService<TestStoreDatabase>().Committed.OfType<ChatInteractionPrompt>().Distinct().OrderBy(prompt => prompt.CreatedUtc).ToList();

        Assert.Equal(["user:Find the way.", "assistant:Let me look.", "user:Go left.", "assistant:Went left."], saved.Select(prompt => $"{prompt.Role}:{prompt.Text}"));

        var applied = Assert.Single(Assert.Single(chunks, chunk => chunk.AppliedSteers is not null).AppliedSteers);

        Assert.Equal(("card-1", saved[2].ItemId, "Go left."), (applied.SteerId, applied.MessageId, applied.Content));
        Assert.Equal([saved[1].ItemId, saved[3].ItemId], chunks.Where(chunk => !string.IsNullOrEmpty(chunk.Content)).Select(chunk => chunk.MessageId));
        Assert.DoesNotContain(chunks, chunk => chunk.NotAppliedSteerIds is not null);
    }

    /// <summary>
    /// A turn must not hold the store's connection or transaction while it waits on a model: the user's message and the
    /// new title are committed before the handler runs, and the reads the handler makes to build its context are
    /// released before the answer streams.
    /// </summary>
    [Fact]
    public async Task SendMessage_ReleasesTheStoreWhileTheModelRuns()
    {
        var interaction = new ChatInteraction
        {
            ItemId = "interaction",
        };
        TestStoreSession storeSession = null;
        bool? heldWhenHandlerRan = null;
        bool? heldWhenAnswerStreamed = null;
        List<object> committedBeforeHandler = null;
        var rootServices = default(ServiceProvider);

        var handlerMock = new Mock<IChatResponseHandler>();
        handlerMock
            .Setup(handler => handler.HandleAsync(It.IsAny<ChatResponseHandlerContext>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                heldWhenHandlerRan = storeSession.HoldsConnection;
                committedBeforeHandler = rootServices.GetRequiredService<TestStoreDatabase>().Committed.ToList();

                // Building the context reads deployments and data sources from the store.
                storeSession.MarkRead();

                return Task.FromResult(ChatResponseHandlerResult.Streaming(StreamAnswerAsync(() => heldWhenAnswerStreamed ??= storeSession.HoldsConnection, "Hello")));
            });
        var handlerResolverMock = new Mock<IChatResponseHandlerResolver>();
        handlerResolverMock
            .Setup(resolver => resolver.Resolve(It.IsAny<string>(), It.IsAny<ChatMode>()))
            .Returns(handlerMock.Object);

        rootServices = new ServiceCollection()
            .AddSingleton(handlerResolverMock.Object)
            .AddSingleton<TestStoreDatabase>()
            .AddScoped(services => storeSession = new TestStoreSession(services.GetRequiredService<TestStoreDatabase>()))
            .AddScoped<IStoreCommitter>(services => services.GetRequiredService<TestStoreSession>())
            .AddScoped(services => CreateStagingInteractionManager(services.GetRequiredService<TestStoreSession>(), interaction))
            .AddScoped(services => CreateStagingPromptStore(services.GetRequiredService<TestStoreSession>()))
            .BuildServiceProvider();

        await using var invocationScope = rootServices.CreateAsyncScope();
        var contextMock = new Mock<HubCallerContext>();
        contextMock.SetupGet(context => context.ConnectionId).Returns("connection");
        var hub = new TestChatInteractionHub(invocationScope.ServiceProvider)
        {
            Context = contextMock.Object,
            Groups = new Mock<IGroupManager>().Object,
        };

        var reader = hub.SendMessage(interaction.ItemId, "Hi", TestContext.Current.CancellationToken);
        var streamed = new List<string>();

        await foreach (var message in reader.ReadAllAsync(TestContext.Current.CancellationToken))
        {
            streamed.Add(message.Content);
        }

        Assert.Equal(["Hello"], streamed);
        Assert.False(heldWhenHandlerRan);
        Assert.False(heldWhenAnswerStreamed);
        Assert.Contains(committedBeforeHandler, entry => entry is ChatInteractionPrompt { Role.Value: "user", Text: "Hi" });
        Assert.Contains(interaction, committedBeforeHandler);
        Assert.Contains(rootServices.GetRequiredService<TestStoreDatabase>().Committed, entry => entry is ChatInteractionPrompt { Role.Value: "assistant", Text: "Hello" });
        Assert.False(storeSession.HoldsConnection);
    }

    /// <summary>
    /// The interaction is committed before the model runs, so the copy the turn read is no longer tracked by the store.
    /// A handler that changes it leaves the save to the hub, which reads the interaction again after the answer and
    /// saves the change on that copy. Saving the old copy would add a second interaction.
    /// </summary>
    [Fact]
    public async Task HandlePromptAsync_WhenAHandlerChangesTheInteraction_SavesTheChangeOnTheInteractionReadAgain()
    {
        var interaction = new ChatInteraction
        {
            ItemId = "interaction",
            Title = "Existing title",
        };
        var storedInteraction = new ChatInteraction
        {
            ItemId = "interaction",
            Title = "Existing title",
        };
        storedInteraction.Properties["Other"] = "kept";
        var findCount = 0;
        var interactionManagerMock = new Mock<ICatalogManager<ChatInteraction>>();
        interactionManagerMock
            .Setup(manager => manager.FindByIdAsync(interaction.ItemId, It.IsAny<CancellationToken>()))
            .Returns(() => new ValueTask<ChatInteraction>(findCount++ == 0 ? interaction : storedInteraction));
        var promptStoreMock = new Mock<IChatInteractionPromptStore>();
        promptStoreMock
            .Setup(store => store.GetPromptsAsync(interaction.ItemId))
            .ReturnsAsync([]);
        var handlerMock = new Mock<IChatResponseHandler>();
        handlerMock
            .Setup(handler => handler.HandleAsync(It.IsAny<ChatResponseHandlerContext>(), It.IsAny<CancellationToken>()))
            .Returns<ChatResponseHandlerContext, CancellationToken>((context, _) =>
            {
                // As the conversation memory handler does when it summarizes older messages.
                context.Interaction.Properties["Memory"] = "summary";
                AIInvocationScope.Current.Items[AICompletionContextKeys.SaveInteractionAfterTurn] = true;

                return Task.FromResult(ChatResponseHandlerResult.Streaming(StreamAnswerAsync("Hello")));
            });
        var handlerResolverMock = new Mock<IChatResponseHandlerResolver>();
        handlerResolverMock
            .Setup(resolver => resolver.Resolve(It.IsAny<string>(), It.IsAny<ChatMode>()))
            .Returns(handlerMock.Object);
        var committerMock = new Mock<IStoreCommitter>();
        committerMock
            .Setup(committer => committer.CommitAsync(It.IsAny<CancellationToken>()))
            .Returns(ValueTask.CompletedTask);
        var services = new ServiceCollection()
            .AddSingleton(interactionManagerMock.Object)
            .AddSingleton(promptStoreMock.Object)
            .AddSingleton(handlerResolverMock.Object)
            .AddSingleton(committerMock.Object)
            .BuildServiceProvider();
        var contextMock = new Mock<HubCallerContext>();
        contextMock.SetupGet(context => context.ConnectionId).Returns("connection");
        var hub = new TestChatInteractionHub(services)
        {
            Context = contextMock.Object,
            Groups = new Mock<IGroupManager>().Object,
        };
        var channel = Channel.CreateUnbounded<CompletionPartialMessage>();

        await hub.HandlePromptForTestAsync(channel.Writer, services, interaction.ItemId, "prompt", TestContext.Current.CancellationToken);

        Assert.Equal("summary", storedInteraction.Properties["Memory"]);
        Assert.Equal("kept", storedInteraction.Properties["Other"]);
        interactionManagerMock.Verify(manager => manager.UpdateAsync(storedInteraction, null, It.IsAny<CancellationToken>()), Times.Once);
        interactionManagerMock.Verify(manager => manager.UpdateAsync(interaction, It.IsAny<JsonNode>(), It.IsAny<CancellationToken>()), Times.Never);
        committerMock.Verify(committer => committer.CommitAsync(It.IsAny<CancellationToken>()), Times.AtLeast(2));
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamAnswerAsync(Func<bool> onFirstChunk, params string[] chunks)
    {
        onFirstChunk();

        foreach (var chunk in chunks)
        {
            await Task.Yield();

            yield return new ChatResponseUpdate(ChatRole.Assistant, chunk);
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamAnswerAsync(params string[] chunks)
    {
        foreach (var chunk in chunks)
        {
            await Task.Yield();

            yield return new ChatResponseUpdate(ChatRole.Assistant, chunk);
        }
    }

    private static ICatalogManager<ChatInteraction> CreateStagingInteractionManager(TestStoreSession storeSession, ChatInteraction interaction)
    {
        var interactionManagerMock = new Mock<ICatalogManager<ChatInteraction>>();
        interactionManagerMock
            .Setup(manager => manager.FindByIdAsync(interaction.ItemId, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                storeSession.MarkRead();

                return new ValueTask<ChatInteraction>(interaction);
            });
        interactionManagerMock
            .Setup(manager => manager.UpdateAsync(It.IsAny<ChatInteraction>(), It.IsAny<JsonNode>(), It.IsAny<CancellationToken>()))
            .Returns<ChatInteraction, JsonNode, CancellationToken>((entry, _, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                storeSession.Stage(entry);

                return ValueTask.CompletedTask;
            });

        return interactionManagerMock.Object;
    }

    private static IChatInteractionPromptStore CreateStagingPromptStore(TestStoreSession storeSession)
    {
        var promptStoreMock = new Mock<IChatInteractionPromptStore>();
        promptStoreMock
            .Setup(store => store.CreateAsync(It.IsAny<ChatInteractionPrompt>(), It.IsAny<CancellationToken>()))
            .Returns<ChatInteractionPrompt, CancellationToken>((prompt, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                storeSession.Stage(prompt);

                return ValueTask.CompletedTask;
            });
        promptStoreMock
            .Setup(store => store.GetPromptsAsync(It.IsAny<string>()))
            .ReturnsAsync(() => storeSession.GetStaged<ChatInteractionPrompt>());

        return promptStoreMock.Object;
    }

    private static CitationReferenceCollector CreateCitationCollector()
    {
        return new(new CompositeAIReferenceLinkResolver(new ServiceCollection().BuildServiceProvider()));
    }

    private static SiteSettingsStore CreateSiteSettingsStore()
    {
        var appDataPath = Path.Combine(Path.GetTempPath(), "copilot-chatinteractionhubtests", Guid.NewGuid().ToString("N"));

        return new SiteSettingsStore(appDataPath);
    }

    private static AIProfile BuildAgent(
        string name,
        string description,
        AgentAvailability availability = AgentAvailability.OnDemand,
        bool isSystem = false)
    {
        var profile = new AIProfile
        {
            Name = name,
            Description = description,
            Type = AIProfileType.Agent,
        };

        profile.Put(new AgentMetadata
        {
            Availability = availability,
            IsSystem = isSystem,
        });

        return profile;
    }

    private sealed class TestChatInteractionHub : ChatInteractionHubBase
    {
        public TestChatInteractionHub(IServiceProvider services)
            : base(services, TimeProvider.System, NullLogger.Instance)
        {
        }

        public Func<Task> AssistantPromptCreated { get; init; }

        public string GetFriendlyErrorMessageForTest(Exception ex)
        {
            return GetFriendlyErrorMessage(ex);
        }

        /// <summary>
        /// Invokes prompt handling for tests.
        /// </summary>
        /// <param name="writer">The output channel writer.</param>
        /// <param name="services">The service provider.</param>
        /// <param name="itemId">The interaction identifier.</param>
        /// <param name="prompt">The prompt text.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task representing prompt handling.</returns>
        public Task HandlePromptForTestAsync(
            ChannelWriter<CompletionPartialMessage> writer,
            IServiceProvider services,
            string itemId,
            string prompt,
            CancellationToken cancellationToken)
        {
            return HandlePromptAsync(
                writer,
                services,
                itemId,
                prompt,
                cancellationToken);
        }

        /// <inheritdoc />
        protected override string GenerateId()
        {
            return "new-prompt";
        }

        /// <inheritdoc />
        protected override Task OnAssistantPromptCreatedAsync(IServiceProvider services, ChatInteractionPrompt prompt, HashSet<string> contentItemIds)
        {
            return AssistantPromptCreated?.Invoke() ?? Task.CompletedTask;
        }
    }
}
