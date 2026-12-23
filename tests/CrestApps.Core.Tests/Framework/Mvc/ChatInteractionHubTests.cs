using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using CrestApps.Core.AI.A2A.Models;
using CrestApps.Core.AI.A2A.Services;
using CrestApps.Core.AI.Chat;
using CrestApps.Core.AI.Chat.AGUI;
using CrestApps.Core.AI.Chat.Handlers;
using CrestApps.Core.AI.Chat.Hubs;
using CrestApps.Core.AI.Chat.Models;
using CrestApps.Core.AI.Chat.Services;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Connections;
using CrestApps.Core.AI.DataSources;
using CrestApps.Core.AI.Exceptions;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Mcp.Services;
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
using CrestApps.Core.Tests.Tooling;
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
            .AddSingleton(CreateAllowingEvaluator())
            .AddSingleton(CreateOfferingGate())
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
            .AddSingleton(CreateAllowingEvaluator())
            .AddSingleton(CreateOfferingGate())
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

    /// <summary>
    /// Verifies that the settings a user saves add only the tools the user may pick, as the editors do, and keep the
    /// tools already on the interaction that someone with more access chose, whether or not the user posts them.
    /// </summary>
    [Fact]
    public async Task SaveSettings_AddsOnlyToolsTheUserMayPick_AndKeepsTheOnesAlreadyChosen()
    {
        var interaction = new ChatInteraction
        {
            ItemId = "chat-tool-picks",
            Title = "Tool picks",
            ToolNames = ["kept-tool", "removed-tool"],
        };

        var managerMock = new Mock<ICatalogManager<ChatInteraction>>();
        managerMock.Setup(manager => manager.FindByIdAsync(interaction.ItemId))
            .Returns(new ValueTask<ChatInteraction>(interaction));
        managerMock.Setup(manager => manager.UpdateAsync(interaction, null))
            .Returns(ValueTask.CompletedTask);

        var toolOptions = new AIToolDefinitionOptions();
        toolOptions.SetTool("kept-tool", new AIToolDefinitionEntry(typeof(object)));
        toolOptions.SetTool("removed-tool", new AIToolDefinitionEntry(typeof(object)));
        toolOptions.SetTool("allowed-tool", new AIToolDefinitionEntry(typeof(object)));
        toolOptions.SetTool("denied-tool", new AIToolDefinitionEntry(typeof(object)));

        var profileManagerMock = new Mock<IAIProfileManager>();
        profileManagerMock.Setup(manager => manager.GetAsync(AIProfileType.Agent, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var evaluator = new Mock<IAIToolAccessEvaluator>();
        evaluator.Setup(e => e.IsAuthorizedAsync(It.IsAny<System.Security.Claims.ClaimsPrincipal>(), It.IsAny<string>()))
            .ReturnsAsync((System.Security.Claims.ClaimsPrincipal _, string name) => name == "allowed-tool");

        var callerMock = new Mock<IChatInteractionHubClient>();
        callerMock.Setup(client => client.SettingsSaved(interaction.ItemId, interaction.Title))
            .Returns(Task.CompletedTask);

        var clientsMock = new Mock<IHubCallerClients<IChatInteractionHubClient>>();
        clientsMock.SetupGet(clients => clients.Caller).Returns(callerMock.Object);

        var serviceProvider = new ServiceCollection()
            .AddSingleton(managerMock.Object)
            .AddSingleton(new Mock<IChatInteractionPromptStore>(MockBehavior.Strict).Object)
            .AddSingleton(profileManagerMock.Object)
            .AddSingleton(evaluator.Object)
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
              "toolNames":["kept-tool","allowed-tool","denied-tool"]
            }
            """);

        await hub.SaveSettings(interaction.ItemId, json.RootElement.Clone());

        // "removed-tool" is not one the user may pick, so the user's picker does not show it: leaving it out of the post
        // does not remove it.
        Assert.Equal(["kept-tool", "removed-tool", "allowed-tool"], interaction.ToolNames);
    }

    /// <summary>
    /// Verifies that a lower user's save keeps the tools, agents and connections an administrator chose that the lower
    /// user may not pick, and that a settings handler changing the saved selection before the core settings are applied
    /// does not change what is kept.
    /// </summary>
    /// <param name="handlerClearsTheSelection">Whether a settings handler clears the selection while the settings are saved.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveSettings_ByALowerUser_KeepsTheAdministratorsChoices(bool handlerClearsTheSelection)
    {
        var interaction = new ChatInteraction
        {
            ItemId = "chat-admin-choices",
            Title = "Admin choices",
            ToolNames = ["admin-tool", "user-tool"],
            AgentNames = ["system-agent", "selectable-agent"],
            McpConnectionIds = ["mcp-admin"],
            A2AConnectionIds = ["a2a-admin"],
        };

        var managerMock = new Mock<ICatalogManager<ChatInteraction>>();
        managerMock.Setup(manager => manager.FindByIdAsync(interaction.ItemId))
            .Returns(new ValueTask<ChatInteraction>(interaction));
        managerMock.Setup(manager => manager.UpdateAsync(interaction, null))
            .Returns(ValueTask.CompletedTask);

        var toolOptions = new AIToolDefinitionOptions();
        toolOptions.SetTool("admin-tool", new AIToolDefinitionEntry(typeof(object)));
        toolOptions.SetTool("user-tool", new AIToolDefinitionEntry(typeof(object)));
        toolOptions.SetTool("other-user-tool", new AIToolDefinitionEntry(typeof(object)));

        var profileManagerMock = new Mock<IAIProfileManager>();
        profileManagerMock.Setup(manager => manager.GetAsync(AIProfileType.Agent, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                BuildAgent("selectable-agent", "Selectable Agent"),
                BuildAgent("other-agent", "Other Agent"),
                BuildAgent("system-agent", "System Agent", isSystem: true),
                BuildAgent("restricted-agent", "Restricted Agent"),
            ]);

        var evaluator = new Mock<IAIToolAccessEvaluator>();
        evaluator.Setup(e => e.IsAuthorizedAsync(It.IsAny<System.Security.Claims.ClaimsPrincipal>(), It.IsAny<string>()))
            .ReturnsAsync((System.Security.Claims.ClaimsPrincipal _, string name) => name is "user-tool" or "other-user-tool");

        // The real connection filters decide: the administrator's connections need their default permission, which
        // the signed-in lower user does not hold; "mcp-user" is open to every signed-in user.
        var mcpStore = CreateMcpStore(
            McpConnectionFor("mcp-admin", null),
            McpConnectionFor("mcp-user", new McpConnectionAccessMetadata { Callers = AIToolCallers.SignedInUsers, Kind = AIToolKind.Read }));
        var a2aStore = CreateA2AStore(A2AConnectionFor("a2a-admin", null));

        var callerMock = new Mock<IChatInteractionHubClient>();
        callerMock.Setup(client => client.SettingsSaved(interaction.ItemId, It.IsAny<string>()))
            .Returns(Task.CompletedTask);

        var clientsMock = new Mock<IHubCallerClients<IChatInteractionHubClient>>();
        clientsMock.SetupGet(clients => clients.Caller).Returns(callerMock.Object);

        var services = new ServiceCollection()
            .AddSingleton(managerMock.Object)
            .AddSingleton(new Mock<IChatInteractionPromptStore>(MockBehavior.Strict).Object)
            .AddSingleton(profileManagerMock.Object)
            .AddSingleton(evaluator.Object)
            .AddSingleton(mcpStore)
            .AddSingleton(a2aStore)

            // The real gate decides the connections; agents are offered except the one the lower user may not access.
            .AddScoped<DefaultAIToolAccessGate>()
            .AddScoped<IAIToolAccessGate>(provider => new AgentRefusingGate(provider.GetRequiredService<DefaultAIToolAccessGate>(), "restricted-agent"))
            .AddScoped<IAIConnectionSelectionFilter, McpConnectionSelectionFilter>()
            .AddScoped<IAIConnectionSelectionFilter, A2AConnectionSelectionFilter>()
            .AddSingleton(Microsoft.Extensions.Options.Options.Create(toolOptions));

        services.AddTestCaller(signedIn: true);

        if (handlerClearsTheSelection)
        {
            services.AddSingleton<IChatInteractionSettingsHandler>(new ClearingSettingsHandler());
        }

        var hub = new ChatInteractionHub(
            services.BuildServiceProvider(),
            TimeProvider.System,
            CreateCitationCollector(),
            CreateSiteSettingsStore(),
            NullLogger<ChatInteractionHub>.Instance)
        {
            Clients = clientsMock.Object,
            Context = CreateSignedInContext(),
        };

        // The lower user's pickers show neither the administrator's tool nor the administrator's connections; the user
        // unticks "user-tool" and "selectable-agent", picks others, and posts names they may not pick, among them a
        // user-selectable agent the access gate does not offer them.
        using var json = JsonDocument.Parse("""
            {
              "toolNames":["other-user-tool","made-up-tool"],
              "agentNames":["other-agent","made-up-agent","restricted-agent"],
              "mcpConnectionIds":["mcp-user","mcp-made-up"],
              "a2aConnectionIds":["a2a-made-up"]
            }
            """);

        await hub.SaveSettings(interaction.ItemId, json.RootElement.Clone());

        Assert.Equal(["admin-tool", "other-user-tool"], interaction.ToolNames);
        Assert.Equal(["system-agent", "other-agent"], interaction.AgentNames);
        Assert.Equal(["mcp-admin", "mcp-user"], interaction.McpConnectionIds);
        Assert.Equal(["a2a-admin"], interaction.A2AConnectionIds);
    }

    /// <summary>
    /// Verifies that without an evaluator no tool is added, while the saved tools are kept.
    /// </summary>
    [Fact]
    public async Task SaveSettings_WithoutAnEvaluator_AddsNoToolAndKeepsTheSavedOnes()
    {
        var interaction = new ChatInteraction
        {
            ItemId = "chat-no-evaluator",
            Title = "No evaluator",
            ToolNames = ["saved-tool"],
        };

        var managerMock = new Mock<ICatalogManager<ChatInteraction>>();
        managerMock.Setup(manager => manager.FindByIdAsync(interaction.ItemId))
            .Returns(new ValueTask<ChatInteraction>(interaction));
        managerMock.Setup(manager => manager.UpdateAsync(interaction, null))
            .Returns(ValueTask.CompletedTask);

        var toolOptions = new AIToolDefinitionOptions();
        toolOptions.SetTool("saved-tool", new AIToolDefinitionEntry(typeof(object)));
        toolOptions.SetTool("posted-tool", new AIToolDefinitionEntry(typeof(object)));

        var profileManagerMock = new Mock<IAIProfileManager>();
        profileManagerMock.Setup(manager => manager.GetAsync(AIProfileType.Agent, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var callerMock = new Mock<IChatInteractionHubClient>();
        callerMock.Setup(client => client.SettingsSaved(interaction.ItemId, It.IsAny<string>()))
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
              "toolNames":["posted-tool"]
            }
            """);

        await hub.SaveSettings(interaction.ItemId, json.RootElement.Clone());

        Assert.Equal(["saved-tool"], interaction.ToolNames);
    }

    [Fact]
    public async Task SaveSettings_KeepsOnlyConnectionsThatExistAndTheUserMayUse()
    {
        var interaction = new ChatInteraction
        {
            ItemId = "chat-connections",
            Title = "Connections test",
        };

        var managerMock = new Mock<ICatalogManager<ChatInteraction>>();
        managerMock.Setup(manager => manager.FindByIdAsync(interaction.ItemId))
            .Returns(new ValueTask<ChatInteraction>(interaction));
        managerMock.Setup(manager => manager.UpdateAsync(interaction, null))
            .Returns(ValueTask.CompletedTask);

        var profileManagerMock = new Mock<IAIProfileManager>();
        profileManagerMock.Setup(manager => manager.GetAsync(AIProfileType.Agent, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        // "mcp-guarded" needs its default permission, which the signed-in user does not hold: a crafted post that
        // names it must not attach it, or the server would be asked for its tools with the connection's credentials.
        var mcpStore = CreateMcpStore(
            McpConnectionFor("mcp-existing", new McpConnectionAccessMetadata { Callers = AIToolCallers.SignedInUsers, Kind = AIToolKind.Read }),
            McpConnectionFor("mcp-guarded", null));

        var callerMock = new Mock<IChatInteractionHubClient>();
        callerMock.Setup(client => client.SettingsSaved(interaction.ItemId, interaction.Title))
            .Returns(Task.CompletedTask);

        var clientsMock = new Mock<IHubCallerClients<IChatInteractionHubClient>>();
        clientsMock.SetupGet(clients => clients.Caller).Returns(callerMock.Object);

        // The MCP client feature is on and has a store; the A2A client feature is off.
        var serviceCollection = new ServiceCollection()
            .AddSingleton(managerMock.Object)
            .AddSingleton(new Mock<IChatInteractionPromptStore>(MockBehavior.Strict).Object)
            .AddSingleton(profileManagerMock.Object)
            .AddSingleton(Microsoft.Extensions.Options.Options.Create(new AIToolDefinitionOptions()))
            .AddSingleton(mcpStore)
            .AddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>()
            .AddScoped<IAIConnectionSelectionFilter, McpConnectionSelectionFilter>();

        serviceCollection.AddTestCaller(signedIn: true);

        var serviceProvider = serviceCollection.BuildServiceProvider();

        var hub = new ChatInteractionHub(
            serviceProvider,
            TimeProvider.System,
            CreateCitationCollector(),
            CreateSiteSettingsStore(),
            NullLogger<ChatInteractionHub>.Instance)
        {
            Clients = clientsMock.Object,
            Context = CreateSignedInContext(),
        };

        using var json = JsonDocument.Parse("""
            {
              "mcpConnectionIds":["mcp-existing","mcp-made-up","mcp-guarded"],
              "a2aConnectionIds":["a2a-made-up"]
            }
            """);

        await hub.SaveSettings(interaction.ItemId, json.RootElement.Clone());

        Assert.Equal(["mcp-existing"], interaction.McpConnectionIds);
        Assert.Empty(interaction.A2AConnectionIds);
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

    [Fact]
    public async Task SendMessage_WhenThePageIsGone_GoesOnAndTellsThePageThatTookOver()
    {
        await using var turn = new LeftTurn();

        turn.Answer.Write("Hello");
        Assert.Equal("Hello", (await turn.Reader.ReadAsync(TestContext.Current.CancellationToken)).Content);
        Assert.False(await turn.CreateHub().WatchAnswer(turn.Interaction.ItemId));

        turn.LeavePage();
        Assert.True(await turn.CreateHub().WatchAnswer(turn.Interaction.ItemId));
        Assert.False(await turn.CreateHub(mayUse: false).WatchAnswer(turn.Interaction.ItemId));

        turn.Answer.Write(" there.");
        turn.Answer.Complete();
        await turn.WaitUntilPagesAreToldAsync();

        Assert.Equal(["user:Hi", "assistant:Hello there."], turn.SavedPrompts.Select(prompt => $"{prompt.Role}:{prompt.Text}"));
        Assert.False(turn.SavedPrompts[^1].IsStopped);
        Assert.False(await turn.CreateHub().WatchAnswer(turn.Interaction.ItemId));

        // Nobody reads the parts written after the page was gone.
        Assert.Empty(await turn.Reader.ReadAllAsync(TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StopAnswer_FromThePageThatTookOver_SavesWhatTheAnswerHad()
    {
        await using var turn = new LeftTurn();

        turn.Answer.Write("Hello");
        await turn.Reader.ReadAsync(TestContext.Current.CancellationToken);
        turn.LeavePage();

        await turn.CreateHub(mayUse: false).StopAnswer(turn.Interaction.ItemId);
        Assert.True(await turn.CreateHub().WatchAnswer(turn.Interaction.ItemId));

        await turn.CreateHub().StopAnswer(turn.Interaction.ItemId);
        await turn.WaitUntilPagesAreToldAsync();

        Assert.Equal("Hello", turn.SavedPrompts[^1].Text);
        Assert.True(turn.SavedPrompts[^1].IsStopped);
    }

    [Fact]
    public async Task SendMessage_WhenNoPageTakesOver_EndsAndSavesWhatTheAnswerHad()
    {
        await using var turn = new LeftTurn(TimeSpan.FromMilliseconds(100));

        turn.Answer.Write("Hello");
        await turn.Reader.ReadAsync(TestContext.Current.CancellationToken);
        turn.LeavePage();
        await turn.WaitUntilPagesAreToldAsync();

        Assert.True(turn.SavedPrompts[^1].IsStopped);
        Assert.False(await turn.CreateHub().WatchAnswer(turn.Interaction.ItemId));
    }

    [Fact]
    public async Task ClearHistory_WhileAnAnswerGoesOnWithoutItsPage_StopsItAndWaitsUntilItIsSaved()
    {
        await using var turn = new LeftTurn();

        turn.Answer.Write("Hello");
        await turn.Reader.ReadAsync(TestContext.Current.CancellationToken);
        turn.LeavePage();

        await turn.CreateHub().ClearHistory(turn.Interaction.ItemId);

        Assert.Equal(2, turn.SavedWhenCleared);
        Assert.Equal(2, turn.SavedPrompts.Count);
    }

    [Fact]
    public async Task SendMessage_WhenTheInteractionIsDeletedAfterThePageWasGone_SavesNothing()
    {
        await using var turn = new LeftTurn();

        turn.Answer.Write("Hello");
        await turn.Reader.ReadAsync(TestContext.Current.CancellationToken);
        turn.LeavePage();
        turn.IsDeleted = true;
        turn.Answer.Complete();
        await turn.WaitUntilPagesAreToldAsync();

        Assert.Equal([ChatRole.User], turn.SavedPrompts.Select(prompt => prompt.Role));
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

    /// <summary>
    /// A turn of an interaction whose page can go away. The test writes the answer.
    /// </summary>
    private sealed class LeftTurn : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly CancellationTokenSource _connection = new();
        private readonly CancellationTokenSource _stream = new();
        private readonly Channel<string> _endedAnswers = Channel.CreateUnbounded<string>();
        private readonly TaskCompletionSource<TestAnswer> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public LeftTurn(TimeSpan? timeWithoutPage = null)
        {
            var handlerMock = new Mock<IChatResponseHandler>();
            handlerMock
                .Setup(handler => handler.HandleAsync(It.IsAny<ChatResponseHandlerContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ChatResponseHandlerContext context, CancellationToken _) =>
                {
                    var answer = new TestAnswer(context);

                    _answer.TrySetResult(answer);

                    return ChatResponseHandlerResult.Streaming(answer.ReadAsync(CancellationToken.None));
                });
            var handlerResolverMock = new Mock<IChatResponseHandlerResolver>();
            handlerResolverMock
                .Setup(resolver => resolver.Resolve(It.IsAny<string>(), It.IsAny<ChatMode>()))
                .Returns(handlerMock.Object);

            _services = new ServiceCollection()
                .AddSingleton(handlerResolverMock.Object)
                .AddSingleton<TestStoreDatabase>()
                .AddScoped<TestStoreSession>()
                .AddScoped<IStoreCommitter>(services => services.GetRequiredService<TestStoreSession>())
                .AddScoped(services => CreateStagingInteractionManager(services.GetRequiredService<TestStoreSession>(), Interaction, () => IsDeleted))
                .AddScoped(services => CreateStagingPromptStore(services.GetRequiredService<TestStoreSession>(), () => SavedWhenCleared = SavedPrompts.Count))
                .Configure<AGUIChatOptions>(options => options.DisconnectedRunTimeout = timeWithoutPage ?? options.DisconnectedRunTimeout)
                .BuildServiceProvider();

            Reader = CreateHub(connection: _connection).SendMessage(Interaction.ItemId, "Hi", _stream.Token);
            Answer = _answer.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
        }

        public ChatInteraction Interaction { get; } = new() { ItemId = Guid.NewGuid().ToString("n"), Title = "Existing title" };

        public ChannelReader<CompletionPartialMessage> Reader { get; }

        public TestAnswer Answer { get; }

        public bool IsDeleted { get; set; }

        public int SavedWhenCleared { get; private set; }

        public List<ChatInteractionPrompt> SavedPrompts => _services.GetRequiredService<TestStoreDatabase>().Committed
            .OfType<ChatInteractionPrompt>()
            .Distinct()
            .ToList();

        public TestChatInteractionHub CreateHub(bool mayUse = true, CancellationTokenSource connection = null)
        {
            var contextMock = new Mock<HubCallerContext>();
            contextMock.SetupGet(context => context.ConnectionId).Returns(connection is null ? "new-page" : "page");
            contextMock.SetupGet(context => context.ConnectionAborted).Returns(connection?.Token ?? CancellationToken.None);

            var pages = new Mock<IChatInteractionHubClient>();
            pages
                .Setup(client => client.AnswerEnded(It.IsAny<string>()))
                .Returns<string>(itemId => _endedAnswers.Writer.WriteAsync(itemId).AsTask());

            var clientsMock = new Mock<IHubCallerClients<IChatInteractionHubClient>>();
            clientsMock.SetupGet(clients => clients.Caller).Returns(new Mock<IChatInteractionHubClient>().Object);
            clientsMock.Setup(clients => clients.Group(It.IsAny<string>())).Returns(pages.Object);

            var hub = new TestChatInteractionHub(_services)
            {
                Clients = clientsMock.Object,
                Context = contextMock.Object,
                Groups = new Mock<IGroupManager>().Object,
                MayUse = mayUse,
            };

            // As SignalR does as soon as the stream of a client that is gone was cancelled.
            connection?.Token.Register(hub.Dispose);

            return hub;
        }

        public void LeavePage()
        {
            _connection.Cancel();
            _stream.Cancel();
        }

        public async Task WaitUntilPagesAreToldAsync()
        {
            Assert.Equal(Interaction.ItemId, await _endedAnswers.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        }

        public async ValueTask DisposeAsync()
        {
            Answer.Complete();
            _connection.Dispose();
            _stream.Dispose();
            await _services.DisposeAsync();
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

    private static ICatalogManager<ChatInteraction> CreateStagingInteractionManager(TestStoreSession storeSession, ChatInteraction interaction, Func<bool> isDeleted = null)
    {
        var interactionManagerMock = new Mock<ICatalogManager<ChatInteraction>>();
        interactionManagerMock
            .Setup(manager => manager.FindByIdAsync(interaction.ItemId, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                storeSession.MarkRead();

                return new ValueTask<ChatInteraction>(isDeleted?.Invoke() == true ? null : interaction);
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

    private static IChatInteractionPromptStore CreateStagingPromptStore(TestStoreSession storeSession, Action onDeleteAll = null)
    {
        var promptStoreMock = new Mock<IChatInteractionPromptStore>();
        promptStoreMock
            .Setup(store => store.DeleteAllPromptsAsync(It.IsAny<string>()))
            .Callback(() => onDeleteAll?.Invoke())
            .ReturnsAsync(0);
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

    /// <summary>
    /// Creates an access gate that offers every tool and agent to the caller, except the named ones.
    /// </summary>
    /// <param name="refused">The names of the tools and agents the gate does not offer.</param>
    /// <returns>The gate.</returns>
    /// <summary>
    /// Offers every agent except the refused ones, and decides everything else as the gate it wraps does.
    /// </summary>
    private sealed class AgentRefusingGate : IAIToolAccessGate
    {
        private readonly IAIToolAccessGate _inner;
        private readonly string[] _refusedAgents;

        public AgentRefusingGate(IAIToolAccessGate inner, params string[] refusedAgents)
        {
            _inner = inner;
            _refusedAgents = refusedAgents;
        }

        public ValueTask<bool> CanOfferAsync(AIToolAccessSubject tool, AIToolCaller caller, CancellationToken cancellationToken = default)
            => tool.Type == AIToolAccessSubjectType.AgentProfile
                ? ValueTask.FromResult(!_refusedAgents.Contains(tool.Name, StringComparer.OrdinalIgnoreCase))
                : _inner.CanOfferAsync(tool, caller, cancellationToken);

        public ValueTask<AIToolAccessDecision> CanCallAsync(AIToolAccessSubject tool, AIToolCaller caller, AIFunctionArguments arguments, CancellationToken cancellationToken = default)
            => _inner.CanCallAsync(tool, caller, arguments, cancellationToken);
    }

    private static IAIToolAccessGate CreateOfferingGate(params string[] refused)
    {
        var gate = new Mock<IAIToolAccessGate>();
        gate.Setup(g => g.CanOfferAsync(It.IsAny<AIToolAccessSubject>(), It.IsAny<AIToolCaller>(), It.IsAny<CancellationToken>()))
            .Returns((AIToolAccessSubject subject, AIToolCaller _, CancellationToken _) => ValueTask.FromResult(!refused.Contains(subject.Name, StringComparer.OrdinalIgnoreCase)));

        return gate.Object;
    }

    private static IAIToolAccessEvaluator CreateAllowingEvaluator()
    {
        var evaluator = new Mock<IAIToolAccessEvaluator>();
        evaluator.Setup(e => e.IsAuthorizedAsync(It.IsAny<System.Security.Claims.ClaimsPrincipal>(), It.IsAny<string>()))
            .ReturnsAsync(true);

        return evaluator.Object;
    }

    /// <summary>
    /// A settings handler that clears the tools, agents and connections of the interaction while its settings are saved.
    /// </summary>
    /// <summary>
    /// Creates the hub context of a signed-in user who holds no permission; the hub hands its principal to
    /// <see cref="CrestApps.Core.Security.IUserAccessor"/>, which the connection filters read.
    /// </summary>
    private static HubCallerContext CreateSignedInContext()
    {
        var context = new Mock<HubCallerContext>();
        context.SetupGet(callerContext => callerContext.User)
            .Returns(new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity("test")));

        return context.Object;
    }

    private static ISourceCatalog<McpConnection> CreateMcpStore(params McpConnection[] connections)
    {
        var store = new Mock<ISourceCatalog<McpConnection>>();
        store.Setup(catalog => catalog.GetAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<string> ids, CancellationToken _) => new ValueTask<IReadOnlyCollection<McpConnection>>(
                connections.Where(connection => ids.Contains(connection.ItemId)).ToArray()));

        return store.Object;
    }

    private static ICatalog<A2AConnection> CreateA2AStore(params A2AConnection[] connections)
    {
        var store = new Mock<ICatalog<A2AConnection>>();
        store.Setup(catalog => catalog.GetAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<string> ids, CancellationToken _) => new ValueTask<IReadOnlyCollection<A2AConnection>>(
                connections.Where(connection => ids.Contains(connection.ItemId)).ToArray()));

        return store.Object;
    }

    private static McpConnection McpConnectionFor(string id, McpConnectionAccessMetadata access)
    {
        var connection = new McpConnection { ItemId = id, DisplayText = id };

        if (access is not null)
        {
            connection.Put(access);
        }

        return connection;
    }

    private static A2AConnection A2AConnectionFor(string id, A2AConnectionAccessMetadata access)
    {
        var connection = new A2AConnection { ItemId = id, DisplayText = id };

        if (access is not null)
        {
            connection.Put(access);
        }

        return connection;
    }

    private sealed class ClearingSettingsHandler : IChatInteractionSettingsHandler
    {
        public Task UpdatingAsync(ChatInteraction interaction, JsonElement settings, CancellationToken cancellationToken = default)
        {
            interaction.ToolNames = [];
            interaction.AgentNames = [];
            interaction.McpConnectionIds = [];
            interaction.A2AConnectionIds = [];

            return Task.CompletedTask;
        }

        public Task UpdatedAsync(ChatInteraction interaction, JsonElement settings, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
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

    [Theory]
    [InlineData("chat-1", true, true)]
    [InlineData("chat-1", false, false)]
    [InlineData("unknown", true, false)]
    public async Task HandleNotificationAction_RunsOnlyForAnInteractionTheCallerMayUse(string sessionId, bool mayUse, bool expected)
    {
        // Arrange
        var interaction = new ChatInteraction { ItemId = "chat-1" };
        var manager = new Mock<ICatalogManager<ChatInteraction>>();
        manager.Setup(m => m.FindByIdAsync("chat-1", It.IsAny<CancellationToken>())).ReturnsAsync(interaction);

        var handler = new Mock<IChatNotificationActionHandler>();
        using var services = new ServiceCollection()
            .AddSingleton(manager.Object)
            .AddKeyedSingleton("end-session", handler.Object)
            .BuildServiceProvider();

        var hubContext = new Mock<HubCallerContext>();
        hubContext.SetupGet(context => context.ConnectionId).Returns("connection-1");

        using var hub = new TestChatInteractionHub(services)
        {
            Context = hubContext.Object,
            MayUse = mayUse,
        };

        // Act
        await hub.HandleNotificationAction(sessionId, "conversation-ended", "end-session");

        // Assert
        handler.Verify(
            h => h.HandleAsync(It.Is<ChatNotificationActionContext>(context => context.SessionId == "chat-1"), It.IsAny<CancellationToken>()),
            expected ? Times.Once : Times.Never);
    }

    private sealed class TestChatInteractionHub : ChatInteractionHubBase
    {
        public TestChatInteractionHub(IServiceProvider services)
            : base(services, TimeProvider.System, NullLogger.Instance)
        {
        }

        public bool MayUse { get; init; } = true;

        /// <inheritdoc />
        protected override Task<bool> AuthorizeAsync(IServiceProvider services, ChatInteraction interaction)
        {
            return Task.FromResult(MayUse);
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
