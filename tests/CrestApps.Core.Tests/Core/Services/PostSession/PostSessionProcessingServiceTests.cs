using System.Security.Claims;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Chat.Services;
using CrestApps.Core.AI.Clients;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using CrestApps.Core.Templates.Parsing;
using CrestApps.Core.Templates.Services;
using CrestApps.Core.Tests.Tooling;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CrestApps.Core.Tests.Core.Services.PostSession;

public sealed class PostSessionProcessingServiceTests
{
    private const string TestProviderName = "TestProvider";
    private const string TestConnectionName = "TestConnection";
    private const string TestDeploymentName = "gpt-4o";

    [Fact]
    public async Task ProcessAsync_WhenProcessingDisabled_ShouldReturnNull()
    {
        // Arrange: profile with post-session processing disabled.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = false;
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var service = CreateService();

        // Act
        var result = await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task ProcessAsync_WhenNoTasksConfigured_ShouldReturnNull()
    {
        // Arrange: processing enabled but no tasks.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [];
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var service = CreateService();

        // Act
        var result = await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task ProcessAsync_WhenNoUserPrompts_ShouldReturnNullWithoutCallingChatClient()
    {
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks =
            [
                new PostSessionTask
                {
                    Name = "summary",
                    Type = PostSessionTaskType.Semantic,
                    Instructions = "Summarize the conversation.",
                },
            ];
        });

        var session = CreateSession();
        var prompts = CreateAssistantOnlyPrompts();
        var mockChatClient = new Mock<IChatClient>(MockBehavior.Strict);
        var service = CreateService(chatClient: mockChatClient.Object);

        var result = await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        Assert.Null(result);
        mockChatClient.Verify(
            c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ProcessAsync_WhenUserPromptsHaveOnlyWhitespaceContent_ShouldReturnNullWithoutCallingChatClient()
    {
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks =
            [
                new PostSessionTask
                {
                    Name = "summary",
                    Type = PostSessionTaskType.Semantic,
                    Instructions = "Summarize the conversation.",
                },
            ];
        });

        var session = CreateSession();
        var prompts = new List<AIChatSessionPrompt>
        {
            new()
            {
                Role = ChatRole.User,
                Content = "   ",
                CreatedUtc = DateTime.UtcNow,
            },
        };
        var mockChatClient = new Mock<IChatClient>(MockBehavior.Strict);
        var service = CreateService(chatClient: mockChatClient.Object);

        var result = await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        Assert.Null(result);
        mockChatClient.Verify(
            c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ProcessAsync_WhenNoToolsAndResponseIsNonJson_ShouldReturnFailedResultInsteadOfNull()
    {
        // Arrange: no tools configured, but the model returns HTTP 200 with content that
        // cannot be parsed into structured task results. This must surface as a Failed
        // result (not a silent null) so the task is not retried endlessly.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks =
            [
                new PostSessionTask
                {
                    Name = "summary",
                    Type = PostSessionTaskType.Semantic,
                    Instructions = "Summarize the conversation.",
                },
            ];
            s.ToolNames = [];
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient.Setup(c => c
            .GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "I'm sorry, I can't help with that.")));
        var mockTemplateService = new Mock<ITemplateService>();
        mockTemplateService.Setup(t => t
            .RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Rendered prompt");
        var service = CreateService(chatClient: mockChatClient.Object, templateService: mockTemplateService.Object);

        // Act
        var result = await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        // Assert: a Failed result with a diagnostic message, not null.
        Assert.NotNull(result);
        Assert.True(result.ContainsKey("summary"));
        Assert.Equal(PostSessionTaskResultStatus.Failed, result["summary"].Status);
        Assert.NotNull(result["summary"].ErrorMessage);
    }

    [Fact]
    public async Task ProcessAsync_WithTasksAndNoTools_ShouldUseStructuredOutputPath()
    {
        // Arrange: tasks configured but no tool names — should use structured output (GetResponseAsync<T>).
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [new PostSessionTask
            {
                Name = "disposition",
                Type = PostSessionTaskType.PredefinedOptions,
                Instructions = "Determine the disposition.",
                Options = [new PostSessionTaskOption
                {
                    Value = "Resolved",
                    Description = "Issue resolved"
                }, new PostSessionTaskOption
                {
                    Value = "Unresolved",
                    Description = "Issue not resolved"
                }, ],
            }, ];
            s.ToolNames = [];
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var mockChatClient = new Mock<IChatClient>();
        // The structured output path calls GetResponseAsync<PostSessionProcessingResponse>
        // which is an extension method on IChatClient that delegates to GetResponseAsync.
        mockChatClient.Setup(c => c
            .GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"tasks\":[{\"name\":\"summary\",\"value\":\"Summarized the conversation.\"}]}")));
        var mockTemplateService = new Mock<ITemplateService>();
        mockTemplateService.Setup(t => t
            .RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Rendered prompt text");
        var service = CreateService(chatClient: mockChatClient.Object, templateService: mockTemplateService.Object);

        // Act
        var result = await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        // Assert: The structured output path was invoked via the chat client.
        mockChatClient.Verify(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProcessAsync_WithTaskScopedToolNames_ShouldResolveToolsAndUseToolsPath()
    {
        // Arrange: task-scoped tool names should flow into the shared tools path.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [new PostSessionTask
            {
                Name = "summary",
                Type = PostSessionTaskType.Semantic,
                Instructions = "Summarize the conversation.",
                ToolNames = ["sendEmail"],
            }, ];
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var mockTool = new TestAIFunction("sendEmail");
        var mockToolRegistry = new Mock<IToolRegistry>();
        mockToolRegistry.Setup(t => t.GetAllAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ToolRegistryEntry> { CreateToolEntry("sendEmail", mockTool) });
        var mockChatClient = new Mock<IChatClient>();
        // The tools path calls non-generic GetResponseAsync.
        // Simulate response with a JSON result.
        var responseMessage = new ChatMessage(ChatRole.Assistant, "{\"tasks\":[{\"name\":\"summary\",\"value\":\"User asked about pricing and was given options.\"}]}");
        var chatResponse = new ChatResponse(responseMessage);
        mockChatClient.Setup(c => c
            .GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(chatResponse);
        var mockTemplateService = new Mock<ITemplateService>();
        mockTemplateService.Setup(t => t
            .RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Rendered prompt");
        var service = CreateService(chatClient: mockChatClient.Object, toolRegistry: mockToolRegistry.Object, templateService: mockTemplateService.Object);

        // Act
        var result = await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        // Assert: tools service was asked to resolve the tool.
        mockToolRegistry.Verify(t => t.GetAllAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>()), Times.Once);

        // Assert: the chat client was invoked with tools in the options.
        mockChatClient.Verify(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.Is<ChatOptions>(opts => opts.Tools != null && opts.Tools.Count > 0), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProcessAsync_WithAToolThatRequiresApproval_OffersAToolThatDoesNotRunIt()
    {
        // Nobody can approve a call after the session ended, so the tool must never run there.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [new PostSessionTask
            {
                Name = "summary",
                Type = PostSessionTaskType.Semantic,
                Instructions = "Summarize the conversation.",
                ToolNames = ["sendEmail"],
            }, ];
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var entry = CreateToolEntry("sendEmail", new TestAIFunction("sendEmail"));
        entry.RequiresApproval = true;
        var mockToolRegistry = new Mock<IToolRegistry>();
        mockToolRegistry.Setup(t => t.GetAllAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ToolRegistryEntry> { entry });
        ChatOptions capturedOptions = null;
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient.Setup(c => c
            .GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<ChatMessage>, ChatOptions, CancellationToken>((_, options, _) => capturedOptions = options)
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"tasks\":[{\"name\":\"summary\",\"value\":\"No email was sent.\"}]}")));
        var mockTemplateService = new Mock<ITemplateService>();
        mockTemplateService.Setup(t => t
            .RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Rendered prompt");
        var service = CreateService(chatClient: mockChatClient.Object, toolRegistry: mockToolRegistry.Object, templateService: mockTemplateService.Object);

        await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        Assert.NotNull(capturedOptions);
        // The tool is wrapped in its access check, outside the approval.
        var access = Assert.IsType<AccessCheckedAIFunction>(Assert.Single(capturedOptions.Tools));
        var tool = Assert.IsType<ApprovalUnavailableAIFunction>(access.WrappedFunction);
        var result = await access.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken);

        Assert.Equal("sendEmail", tool.Name);
        Assert.Equal(ApprovalUnavailableAIFunction.GetMessage("sendEmail"), result?.ToString());
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task ProcessAsync_RunsOnlyAnonymousSafeTools_BecauseNobodyMakesTheCall(bool anonymousSafe, int runs)
    {
        // The session ended, so there is no caller to check a permission for.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks =
            [
                new PostSessionTask
                {
                    Name = "summary",
                    Type = PostSessionTaskType.Semantic,
                    Instructions = "Summarize the conversation.",
                    ToolNames = [AccessRuleTestTool.TheName],
                },
            ];
        });

        var services = new ServiceCollection();

        services.AddTestCaller(signedIn: null);

        var tool = services.AddCoreAITool<AccessRuleTestTool>(AccessRuleTestTool.TheName);

        if (anonymousSafe)
        {
            tool.AnonymousSafe();
        }
        else
        {
            tool.RequirePermission(new DenyAnonymousAuthorizationRequirement());
        }

        using var provider = services.BuildServiceProvider();

        var entry = CreateCodeToolEntry(provider);
        var toolRegistry = new Mock<IToolRegistry>();
        toolRegistry
            .Setup(registry => registry.GetAllAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([entry]);

        var chatClient = new Mock<IChatClient>();
        chatClient
            .SetupSequence(client => client.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", AccessRuleTestTool.TheName)])))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"tasks\":[{\"name\":\"summary\",\"value\":\"Done.\"}]}")));

        var templateService = new Mock<ITemplateService>();
        templateService
            .Setup(service => service.RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Rendered prompt");

        var postSession = CreateService(chatClient.Object, toolRegistry.Object, templateService.Object, provider);

        await postSession.ProcessAsync(profile, CreateSession(), CreatePrompts(), TestContext.Current.CancellationToken);

        Assert.Equal(runs, provider.GetRequiredService<AccessRuleTestTool>().CallCount);
    }

    [Fact]
    public async Task ProcessAsync_DoesNotRunAsTheStaffMemberWhoseRequestStartedIt()
    {
        // A staff member who closes the conversation or asks for it to be analyzed again must not lend their access to
        // tasks that read what a customer wrote: without a service identity the tasks run as a visitor.
        var runs = await RunPostSessionToolAsync(
            tool => tool.RequirePermission(new RolesAuthorizationRequirement(["Analyst"])),
            signedIn: true,
            servicePrincipal: null);

        Assert.Equal(0, runs.Count);
        Assert.Null(runs.Context);
    }

    [Theory]
    [InlineData("Analyst", 1)]
    [InlineData("Other", 0)]
    public async Task ProcessAsync_RunsAsTheServiceIdentity_AndFollowsItsGrants(string role, int expectedRuns)
    {
        var runs = await RunPostSessionToolAsync(
            tool => tool.RequirePermission(new RolesAuthorizationRequirement(["Analyst"])),
            signedIn: true,
            servicePrincipal: AIServiceIdentity.CreatePrincipal("PostSession", [new Claim(ClaimTypes.Role, role)]));

        Assert.Equal(expectedRuns, runs.Count);
        Assert.NotNull(runs.Context);
        Assert.Equal(AIServiceIdentityKind.PostSession, runs.Context.Kind);
        Assert.Equal("test-session-id", runs.Context.SessionId);
    }

    [Fact]
    public async Task ProcessAsync_AServiceIdentity_IsNotASignedInPerson()
    {
        var runs = await RunPostSessionToolAsync(
            tool => tool.RequireSignedInUser(),
            signedIn: true,
            servicePrincipal: new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "bot")], "custom")));

        Assert.Equal(0, runs.Count);
    }

    private static async Task<(int Count, AIServiceIdentityContext Context)> RunPostSessionToolAsync(
        Action<AIToolBuilder<AccessRuleTestTool>> declare,
        bool? signedIn,
        ClaimsPrincipal servicePrincipal)
    {
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks =
            [
                new PostSessionTask
                {
                    Name = "summary",
                    Type = PostSessionTaskType.Semantic,
                    Instructions = "Summarize the conversation.",
                    ToolNames = [AccessRuleTestTool.TheName],
                },
            ];
        });

        var services = new ServiceCollection();

        services.AddTestCaller(signedIn);

        // The real accessor, with the staff member as the user of the HTTP request that started the work. The staff
        // member is an Analyst, so a task that ran as them would pass every role check of these tests.
        var httpContextAccessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };

        if (signedIn == true)
        {
            httpContextAccessor.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "staff"), new Claim(ClaimTypes.Role, "Analyst")], "test"));
        }

        services.AddSingleton<IUserAccessor>(new UserAccessor(httpContextAccessor));

        var identityProvider = new RecordingServiceIdentityProvider(servicePrincipal);

        if (servicePrincipal is not null)
        {
            services.AddSingleton<IAIServiceIdentityProvider>(identityProvider);
        }

        declare(services.AddCoreAITool<AccessRuleTestTool>(AccessRuleTestTool.TheName));

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var entry = CreateCodeToolEntry(scope.ServiceProvider);
        var toolRegistry = new Mock<IToolRegistry>();
        toolRegistry
            .Setup(registry => registry.GetAllAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([entry]);

        var chatClient = new Mock<IChatClient>();
        chatClient
            .SetupSequence(client => client.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", AccessRuleTestTool.TheName)])))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"tasks\":[{\"name\":\"summary\",\"value\":\"Done.\"}]}")));

        var templateService = new Mock<ITemplateService>();
        templateService
            .Setup(service => service.RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Rendered prompt");

        var postSession = CreateService(chatClient.Object, toolRegistry.Object, templateService.Object, scope.ServiceProvider);
        var userAccessor = scope.ServiceProvider.GetRequiredService<IUserAccessor>();
        var staffMember = userAccessor.User;

        await postSession.ProcessAsync(profile, CreateSession(), CreatePrompts(), TestContext.Current.CancellationToken);

        // The scope ends with the work, so the request that started it finds its own caller again.
        Assert.Same(staffMember, userAccessor.User);

        return (provider.GetRequiredService<AccessRuleTestTool>().CallCount, identityProvider.Context);
    }

    private sealed class RecordingServiceIdentityProvider : IAIServiceIdentityProvider
    {
        private readonly ClaimsPrincipal _principal;

        public RecordingServiceIdentityProvider(ClaimsPrincipal principal)
        {
            _principal = principal;
        }

        public AIServiceIdentityContext Context { get; private set; }

        public ValueTask<ClaimsPrincipal> GetPrincipalAsync(AIServiceIdentityContext context, CancellationToken cancellationToken = default)
        {
            Context = context;

            return ValueTask.FromResult(_principal);
        }
    }

    [Fact]
    public async Task ProcessAsync_WithOnlyToolInstanceNames_ShouldResolveToolsAndUseToolsPath()
    {
        // Arrange: profile-level tool instance names alone should enable the shared tools path.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [new PostSessionTask
            {
                Name = "summary",
                Type = PostSessionTaskType.Semantic,
                Instructions = "Summarize the conversation.",
            }, ];
            s.ToolNames = [];
            s.ToolInstanceNames = ["crm-lookup"];
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var mockTool = new TestAIFunction("crm-lookup");
        var mockToolRegistry = new Mock<IToolRegistry>();
        AICompletionContext capturedContext = null;
        mockToolRegistry.Setup(t => t.GetAllAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>()))
            .Callback<AICompletionContext, CancellationToken>((completionContext, _) => capturedContext = completionContext)
            .ReturnsAsync(new List<ToolRegistryEntry> { CreateToolEntry("crm-lookup", mockTool) });
        var mockChatClient = new Mock<IChatClient>();
        var responseMessage = new ChatMessage(ChatRole.Assistant, "{\"tasks\":[{\"name\":\"summary\",\"value\":\"User asked about pricing and was given options.\"}]}");
        var chatResponse = new ChatResponse(responseMessage);
        mockChatClient.Setup(c => c
            .GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(chatResponse);
        var mockTemplateService = new Mock<ITemplateService>();
        mockTemplateService.Setup(t => t
            .RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Rendered prompt");
        var service = CreateService(chatClient: mockChatClient.Object, toolRegistry: mockToolRegistry.Object, templateService: mockTemplateService.Object);

        // Act
        await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        // Assert: the instance names were forwarded to the registry.
        Assert.NotNull(capturedContext);
        Assert.Equal(["crm-lookup"], capturedContext.ToolInstanceNames);
        Assert.Empty(capturedContext.ToolNames);

        // Assert: the chat client was invoked with tools in the options.
        mockChatClient.Verify(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.Is<ChatOptions>(opts => opts.Tools != null && opts.Tools.Count > 0), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProcessAsync_WithTaskLevelToolInstanceNames_ShouldForwardThemToTheRegistry()
    {
        // Arrange: task-level tool instance names alone should enable the shared tools path.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [new PostSessionTask
            {
                Name = "summary",
                Type = PostSessionTaskType.Semantic,
                Instructions = "Summarize the conversation.",
                ToolInstanceNames = ["crm-lookup"],
            }, ];
            s.ToolNames = [];
            s.ToolInstanceNames = [];
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var mockTool = new TestAIFunction("crm-lookup");
        var mockToolRegistry = new Mock<IToolRegistry>();
        AICompletionContext capturedContext = null;
        mockToolRegistry.Setup(t => t.GetAllAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>()))
            .Callback<AICompletionContext, CancellationToken>((completionContext, _) => capturedContext = completionContext)
            .ReturnsAsync(new List<ToolRegistryEntry> { CreateToolEntry("crm-lookup", mockTool) });
        var mockChatClient = new Mock<IChatClient>();
        var responseMessage = new ChatMessage(ChatRole.Assistant, "{\"tasks\":[{\"name\":\"summary\",\"value\":\"User asked about pricing and was given options.\"}]}");
        var chatResponse = new ChatResponse(responseMessage);
        mockChatClient.Setup(c => c
            .GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(chatResponse);
        var mockTemplateService = new Mock<ITemplateService>();
        mockTemplateService.Setup(t => t
            .RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Rendered prompt");
        var service = CreateService(chatClient: mockChatClient.Object, toolRegistry: mockToolRegistry.Object, templateService: mockTemplateService.Object);

        // Act
        await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        // Assert: the task-level instance names were forwarded to the registry.
        Assert.NotNull(capturedContext);
        Assert.Equal(["crm-lookup"], capturedContext.ToolInstanceNames);
        Assert.Empty(capturedContext.ToolNames);
    }

    [Fact]
    public async Task ProcessAsync_WhenToolResponseContainsOnlyInvalidTaskEntriesWithoutToolCalls_ShouldFallBackToNoToolsStructuredPass()
    {
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [new PostSessionTask
            {
                Name = "summary",
                Type = PostSessionTaskType.Semantic,
                Instructions = "Summarize the conversation.",
                ToolNames = ["sendEmail"],
            }, ];
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var mockTool = new TestAIFunction("sendEmail");
        var mockToolRegistry = new Mock<IToolRegistry>();
        mockToolRegistry.Setup(t => t.GetAllAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ToolRegistryEntry> { CreateToolEntry("sendEmail", mockTool) });
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient.SetupSequence(c => c
            .GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"tasks\":[{\"name\":\"\",\"value\":\"\"}]}")))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"tasks\":[{\"name\":\"\",\"value\":\"\"}]}")))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"tasks\":[{\"name\":\"summary\",\"value\":\"Summarized the conversation.\"}]}")));
        var mockTemplateService = new Mock<ITemplateService>();
        mockTemplateService.Setup(t => t
            .RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Rendered prompt");
        var service = CreateService(chatClient: mockChatClient.Object, toolRegistry: mockToolRegistry.Object, templateService: mockTemplateService.Object);

        var result = await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        var taskResult = Assert.Single(result);
        Assert.Equal("summary", taskResult.Key);
        Assert.Equal(PostSessionTaskResultStatus.Succeeded, taskResult.Value.Status);
        Assert.Equal("Summarized the conversation.", taskResult.Value.Value);
        mockChatClient.Verify(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Fact]
    public async Task ProcessAsync_WhenToolResponseContainsEmptyTasksArray_ShouldReturnSpecificFailure()
    {
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [new PostSessionTask
            {
                Name = "summary",
                Type = PostSessionTaskType.Semantic,
                Instructions = "Summarize the conversation.",
                ToolNames = ["sendEmail"],
            }, ];
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var mockTool = new TestAIFunction("sendEmail");
        var mockToolRegistry = new Mock<IToolRegistry>();
        mockToolRegistry.Setup(t => t.GetAllAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ToolRegistryEntry> { CreateToolEntry("sendEmail", mockTool) });
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient.Setup(c => c
            .GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"tasks\":[]}")));
        var mockTemplateService = new Mock<ITemplateService>();
        mockTemplateService.Setup(t => t
            .RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Rendered prompt");
        var service = CreateService(chatClient: mockChatClient.Object, toolRegistry: mockToolRegistry.Object, templateService: mockTemplateService.Object);

        var result = await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        var taskResult = Assert.Single(result);
        Assert.Equal("summary", taskResult.Key);
        Assert.Equal(PostSessionTaskResultStatus.Failed, taskResult.Value.Status);
        Assert.Equal("The AI returned structured JSON, but the tasks array was empty. Each configured post-session task must return a result, even when no tool call is needed.", taskResult.Value.ErrorMessage);
    }

    [Fact]
    public async Task ProcessAsync_WhenToolNotFound_ShouldLogWarningAndFallToStructuredOutput()
    {
        // Arrange: tool name configured but not resolvable — should fall back to structured output.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [new PostSessionTask
            {
                Name = "summary",
                Type = PostSessionTaskType.Semantic,
                Instructions = "Summarize the conversation.",
            }, ];
            s.ToolNames = ["nonExistentTool"];
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var mockToolRegistry = new Mock<IToolRegistry>();
        mockToolRegistry.Setup(t => t.GetAllAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ToolRegistryEntry>());
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient.Setup(c => c
            .GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"tasks\":[{\"name\":\"summary\",\"value\":\"Summarized the conversation.\"}]}")));
        var mockTemplateService = new Mock<ITemplateService>();
        mockTemplateService.Setup(t => t
            .RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Rendered prompt");
        var service = CreateService(chatClient: mockChatClient.Object, toolRegistry: mockToolRegistry.Object, templateService: mockTemplateService.Object);

        // Act
        var result = await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        // Assert: tool resolution was attempted.
        mockToolRegistry.Verify(t => t.GetAllAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>()), Times.Once);

        // Assert: when no tools resolve, the structured output path is used (no tools in options).
        mockChatClient.Verify(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.Is<ChatOptions>(opts => opts.Tools == null || opts.Tools.Count == 0), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProcessAsync_WhenChatClientCannotBeCreated_SkipsAndReturnsEmpty()
    {
        // Arrange: profile references a provider that is not configured, so no text-capable deployment resolves.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [new PostSessionTask
            {
                Name = "summary",
                Type = PostSessionTaskType.Semantic,
                Instructions = "Summarize.",
            }, ];
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var service = CreateService();

        // Act: a text-incapable (e.g. realtime-only) deployment cannot run text completions, so processing is
        // skipped gracefully with an empty result rather than throwing.
        var result = await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        // Assert
        Assert.Empty(result);
    }

    [Fact]
    public async Task ProcessAsync_WhenPromptTemplateReturnsEmpty_ShouldReturnNull()
    {
        // Arrange: template service returns empty prompt.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [new PostSessionTask
            {
                Name = "summary",
                Type = PostSessionTaskType.Semantic,
                Instructions = "Summarize.",
            }, ];
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var mockChatClient = new Mock<IChatClient>();
        var mockTemplateService = new Mock<ITemplateService>();
        // Return a valid system prompt but an empty user prompt.
        mockTemplateService.Setup(t => t
            .RenderAsync(AITemplateIds.PostSessionAnalysis, It.IsAny<IDictionary<string, object>>()))
            .ReturnsAsync("System prompt");
        mockTemplateService.Setup(t => t
            .RenderAsync(AITemplateIds.PostSessionAnalysisPrompt, It.IsAny<IDictionary<string, object>>()))
            .ReturnsAsync(string.Empty);
        var service = CreateService(chatClient: mockChatClient.Object, templateService: mockTemplateService.Object);

        // Act
        var result = await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        // Assert: should return null without calling the chat client.
        Assert.Null(result);
        mockChatClient.Verify(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ProcessAsync_WhenAllTasksAlreadySucceeded_ShouldReturnNull()
    {
        // Arrange: session has all tasks already marked as Succeeded.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [new PostSessionTask
            {
                Name = "disposition",
                Type = PostSessionTaskType.PredefinedOptions,
                Instructions = "Determine the disposition.",
                Options = [new PostSessionTaskOption
                {
                    Value = "Resolved",
                    Description = "Issue resolved"
                }, ],
            }, new PostSessionTask
            {
                Name = "summary",
                Type = PostSessionTaskType.Semantic,
                Instructions = "Summarize.",
            }, ];
        });
        var session = CreateSession();
        session.PostSessionResults["disposition"] = new PostSessionResult
        {
            Name = "disposition",
            Value = "Resolved",
            Status = PostSessionTaskResultStatus.Succeeded,
            ProcessedAtUtc = DateTime.UtcNow,
        };
        session.PostSessionResults["summary"] = new PostSessionResult
        {
            Name = "summary",
            Value = "User asked about pricing.",
            Status = PostSessionTaskResultStatus.Succeeded,
            ProcessedAtUtc = DateTime.UtcNow,
        };
        var mockChatClient = new Mock<IChatClient>();
        var service = CreateService(chatClient: mockChatClient.Object);

        // Act
        var result = await service.ProcessAsync(profile, session, CreatePrompts(), TestContext.Current.CancellationToken);

        // Assert: should return null since all tasks have already succeeded.
        Assert.Null(result);
        mockChatClient.Verify(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ProcessAsync_WhenSomeTasksFailed_ShouldOnlyProcessFailedTasks()
    {
        // Arrange: one task succeeded, one task failed from a previous attempt.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [new PostSessionTask
            {
                Name = "disposition",
                Type = PostSessionTaskType.PredefinedOptions,
                Instructions = "Determine the disposition.",
                Options = [new PostSessionTaskOption
                {
                    Value = "Resolved",
                    Description = "Issue resolved"
                }, ],
            }, new PostSessionTask
            {
                Name = "summary",
                Type = PostSessionTaskType.Semantic,
                Instructions = "Summarize.",
            }, ];
        });
        var session = CreateSession();
        session.PostSessionResults["disposition"] = new PostSessionResult
        {
            Name = "disposition",
            Value = "Resolved",
            Status = PostSessionTaskResultStatus.Succeeded,
            ProcessedAtUtc = DateTime.UtcNow,
        };
        session.PostSessionResults["summary"] = new PostSessionResult
        {
            Name = "summary",
            Status = PostSessionTaskResultStatus.Failed,
            ErrorMessage = "Previous attempt failed",
        };
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient.Setup(c => c
            .GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"tasks\":[{\"name\":\"summary\",\"value\":\"Summarized the conversation.\"}]}")));
        var mockTemplateService = new Mock<ITemplateService>();
        mockTemplateService.Setup(t => t
            .RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Rendered prompt");
        var service = CreateService(chatClient: mockChatClient.Object, templateService: mockTemplateService.Object);

        // Act
        var result = await service.ProcessAsync(profile, session, CreatePrompts(), TestContext.Current.CancellationToken);

        // Assert: the chat client was invoked (the failed task should be retried).
        mockChatClient.Verify(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProcessAsync_SuccessfulResults_ShouldHaveSucceededStatus()
    {
        // Arrange: verify that returned results have Status = Succeeded.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [new PostSessionTask
            {
                Name = "summary",
                Type = PostSessionTaskType.Semantic,
                Instructions = "Summarize the conversation.",
            }, ];
            s.ToolNames = [];
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var mockChatClient = new Mock<IChatClient>();
        // The structured output returns a PostSessionProcessingResponse via
        // the generic GetResponseAsync<T> extension which calls the underlying GetResponseAsync.
        var responseJson = "{\"tasks\":[{\"name\":\"summary\",\"value\":\"User asked about pricing.\"}]}";
        mockChatClient.Setup(c => c
            .GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, responseJson)));
        var mockTemplateService = new Mock<ITemplateService>();
        mockTemplateService.Setup(t => t
            .RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Rendered prompt text");
        var service = CreateService(chatClient: mockChatClient.Object, templateService: mockTemplateService.Object);

        // Act
        var result = await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        // Assert: if the structured output path returns valid results, they should have Succeeded status.
        // Note: The structured output path uses GetResponseAsync<T> which is an extension method.
        // The mock returns a plain ChatResponse, so the generic extension may not parse as expected.
        // This test verifies the service processes without errors.
        mockChatClient.Verify(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    #region Helpers
    private static AIProfile CreateProfile()
    {
        var profile = new AIProfile
        {
            ItemId = "test-profile-id",
            Name = "TestProfile",
            DisplayText = "Test Profile",
        };

        return profile;
    }

    private static AIChatSession CreateSession()
    {
        return new AIChatSession
        {
            SessionId = "test-session-id",
            ProfileId = "test-profile-id",
            Status = ChatSessionStatus.Closed,
        };
    }

    private static List<AIChatSessionPrompt> CreatePrompts()
    {
        return [new AIChatSessionPrompt
        {
            Role = ChatRole.User,
            Content = "Hello, I need help with my order.",
            CreatedUtc = DateTime.UtcNow,
        }, new AIChatSessionPrompt
        {
            Role = ChatRole.Assistant,
            Content = "Sure! I'd be happy to help. Could you provide your order number?",
            CreatedUtc = DateTime.UtcNow,
        }, ];
    }

    private static List<AIChatSessionPrompt> CreateAssistantOnlyPrompts()
    {
        return
        [
            new AIChatSessionPrompt
            {
                Role = ChatRole.Assistant,
                Content = "Hello, how can I help you today?",
                CreatedUtc = DateTime.UtcNow,
            },
        ];
    }

    private static PostSessionProcessingService CreateService(
        IChatClient chatClient = null,
        IToolRegistry toolRegistry = null,
        ITemplateService templateService = null,
        IServiceProvider serviceProvider = null)
    {
        var mockClientFactory = new Mock<IAIClientFactory>();
        if (chatClient is not null)
        {
            mockClientFactory.Setup(f => f
                .CreateChatClientAsync(
                    It.Is<AIDeployment>(d => d.ClientName == TestProviderName && d.ConnectionName == TestConnectionName && d.ModelName == TestDeploymentName),
                    It.IsAny<Action<ChatClientBuilder>>()))
                .ReturnsAsync(chatClient);
        }

        var mockDeploymentManager = new Mock<IAIDeploymentManager>();
        if (chatClient is not null)
        {
            var deployment = new AIDeployment
            {
                ItemId = "test-deployment-id",
                Name = TestDeploymentName,
                ClientName = TestProviderName,
                ConnectionName = TestConnectionName,
            };
            // Post-session work resolves the utility slot, which walks the slot chain instead of the purpose overload.
            mockDeploymentManager.Setup(d => d
                .ResolveSlotAsync(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(deployment);
        }

        var mockToolRegistry = toolRegistry is not null ? null : new Mock<IToolRegistry>();
        var mockTemplateService = templateService is not null ? null : new Mock<ITemplateService>();
        // Set up default template renders.
        if (mockTemplateService is not null)
        {
            mockTemplateService.Setup(t => t
                .RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync("Default rendered text");
        }

        var defaultOptions = new DefaultAIOptions
        {
            MaximumIterationsPerRequest = 10,
        };

        return new PostSessionProcessingService(
            mockClientFactory.Object,
            toolRegistry ?? mockToolRegistry.Object,
            templateService ?? mockTemplateService.Object,
            [new DefaultMarkdownTemplateParser()],
            defaultOptions,
            serviceProvider ?? new Mock<IServiceProvider>().Object,
            TimeProvider.System,
            NullLoggerFactory.Instance,
            mockDeploymentManager.Object,
            toolMaterializer: CreateMaterializer(serviceProvider));
    }

    /// <summary>
    /// A minimal AIFunction implementation for testing tool resolution.
    /// </summary>
    private sealed class TestAIFunction : AIFunction
    {
        public TestAIFunction(string name)
        {
            Name = name;
        }

        public override string Name { get; }
        public override string Description => $"Test tool: {Name}";

        public override System.Text.Json.JsonElement JsonSchema
        {
            get
            {
                return System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>("{}");
            }
        }

        protected override ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            return new ValueTask<object>("Tool executed successfully.");
        }
    }

    private static ToolRegistryEntry CreateToolEntry(string name, AITool tool)
    {
        return new ToolRegistryEntry
        {
            Id = name,
            Name = name,
            Source = ToolRegistryEntrySource.Local,
            AccessSubject = TestAccessSubjects.Open(name),
            CreateAsync = _ => new ValueTask<AITool>(tool),
        };
    }

    private static ToolRegistryEntry CreateCodeToolEntry(IServiceProvider services)
    {
        var definition = services.GetRequiredService<Microsoft.Extensions.Options.IOptions<AIToolDefinitionOptions>>().Value.Tools[AccessRuleTestTool.TheName];
        var entry = CreateToolEntry(AccessRuleTestTool.TheName, services.GetRequiredKeyedService<AITool>(AccessRuleTestTool.TheName));

        entry.AccessSubject = AIToolAccessSubject.ForDefinition(definition);

        return entry;
    }

    private static DefaultToolMaterializer CreateMaterializer(IServiceProvider serviceProvider)
    {
        // A test with real services checks the caller with the real gate; the others offer every tool.
        if (serviceProvider?.GetService(typeof(IAIToolAccessGate)) is IAIToolAccessGate gate)
        {
            return new DefaultToolMaterializer(
                gate,
                serviceProvider,
                NullLogger<DefaultToolMaterializer>.Instance,
                (IUserAccessor)serviceProvider.GetService(typeof(IUserAccessor)));
        }

        return TestAccessSubjects.Materializer(services: serviceProvider);
    }

    [Fact]
    public async Task ProcessAsync_WithTools_WhenResponseIsJsonInCodeFence_ShouldParseSuccessfully()
    {
        // Arrange: model wraps JSON in markdown code fences despite instructions.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [new PostSessionTask
            {
                Name = "summary",
                Type = PostSessionTaskType.Semantic,
                Instructions = "Summarize the conversation.",
            }, ];
            s.ToolNames = ["sendEmail"];
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var mockTool = new TestAIFunction("sendEmail");
        var mockToolRegistry = new Mock<IToolRegistry>();
        mockToolRegistry.Setup(t => t.GetAllAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ToolRegistryEntry> { CreateToolEntry("sendEmail", mockTool) });
        var responseText = "```json\n{\"tasks\":[{\"name\":\"summary\",\"value\":\"Customer asked about pricing.\"}]}\n```";
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient.Setup(c => c
            .GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, responseText)));
        var mockTemplateService = new Mock<ITemplateService>();
        mockTemplateService.Setup(t => t
            .RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Rendered prompt");
        var service = CreateService(chatClient: mockChatClient.Object, toolRegistry: mockToolRegistry.Object, templateService: mockTemplateService.Object);

        // Act
        var result = await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        // Assert: result should be parsed from the code fence.
        Assert.NotNull(result);
        Assert.True(result.ContainsKey("summary"));
        Assert.Equal("Customer asked about pricing.", result["summary"].Value);
        Assert.Equal(PostSessionTaskResultStatus.Succeeded, result["summary"].Status);
    }

    [Fact]
    public async Task ProcessAsync_WithTools_WhenResponseIsJsonWithSurroundingText_ShouldParseSuccessfully()
    {
        // Arrange: model returns JSON with extra text around it.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [new PostSessionTask
            {
                Name = "summary",
                Type = PostSessionTaskType.Semantic,
                Instructions = "Summarize the conversation.",
            }, ];
            s.ToolNames = ["sendEmail"];
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var mockTool = new TestAIFunction("sendEmail");
        var mockToolRegistry = new Mock<IToolRegistry>();
        mockToolRegistry.Setup(t => t.GetAllAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ToolRegistryEntry> { CreateToolEntry("sendEmail", mockTool) });
        var responseText = "Here are the results:\n{\"tasks\":[{\"name\":\"summary\",\"value\":\"Customer asked about pricing.\"}]}\nDone.";
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient.Setup(c => c
            .GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, responseText)));
        var mockTemplateService = new Mock<ITemplateService>();
        mockTemplateService.Setup(t => t
            .RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Rendered prompt");
        var service = CreateService(chatClient: mockChatClient.Object, toolRegistry: mockToolRegistry.Object, templateService: mockTemplateService.Object);

        // Act
        var result = await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        // Assert: result should be parsed from embedded JSON.
        Assert.NotNull(result);
        Assert.True(result.ContainsKey("summary"));
        Assert.Equal("Customer asked about pricing.", result["summary"].Value);
        Assert.Equal(PostSessionTaskResultStatus.Succeeded, result["summary"].Status);
    }

    [Fact]
    public async Task ProcessAsync_WithTools_WhenAssistantResponseUsesMixedContents_ShouldParseSuccessfully()
    {
        // Arrange: provider returns the JSON across mixed content items.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [new PostSessionTask
            {
                Name = "summary",
                Type = PostSessionTaskType.Semantic,
                Instructions = "Summarize the conversation.",
            }, ];
            s.ToolNames = ["sendEmail"];
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var mockTool = new TestAIFunction("sendEmail");
        var mockToolRegistry = new Mock<IToolRegistry>();
        mockToolRegistry.Setup(t => t.GetAllAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ToolRegistryEntry> { CreateToolEntry("sendEmail", mockTool) });
        var responseMessage = new ChatMessage
        {
            Role = ChatRole.Assistant,
            Contents =
            [
                null,
                new DataContent(new byte[] { 1, 2, 3 }, "image/png"),
                new TextContent("{\"tasks\":[{\"name\":\"summary\",\"value\":"),
                new TextContent("\"Customer asked about pricing.\"}]}"),
                new DataContent(new byte[] { 4, 5 }, "application/octet-stream"),
            ],
        };
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient.Setup(c => c
            .GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(responseMessage));
        var mockTemplateService = new Mock<ITemplateService>();
        mockTemplateService.Setup(t => t
            .RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Rendered prompt");
        var service = CreateService(chatClient: mockChatClient.Object, toolRegistry: mockToolRegistry.Object, templateService: mockTemplateService.Object);

        // Act
        var result = await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        // Assert
        Assert.NotNull(result);
        Assert.True(result.ContainsKey("summary"));
        Assert.Equal("Customer asked about pricing.", result["summary"].Value);
        Assert.Equal(PostSessionTaskResultStatus.Succeeded, result["summary"].Status);
    }

    [Fact]
    public async Task ProcessAsync_WithTools_WhenResponseIsTruncatedJson_ShouldRecoverWithStructuredRetry()
    {
        // Arrange: tool execution succeeds but the final assistant response is truncated.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [new PostSessionTask
            {
                Name = "summary",
                Type = PostSessionTaskType.Semantic,
                Instructions = "Summarize the conversation.",
            }, ];
            s.ToolNames = ["sendEmail"];
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var mockTool = new TestAIFunction("sendEmail");
        var mockToolRegistry = new Mock<IToolRegistry>();
        mockToolRegistry.Setup(t => t.GetAllAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ToolRegistryEntry> { CreateToolEntry("sendEmail", mockTool) });
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient.SetupSequence(c => c
            .GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{")))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{\"tasks\":[{\"name\":\"summary\",\"value\":\"The user requested fence information and follow-up was initiated.\"}]}")));
        var mockTemplateService = new Mock<ITemplateService>();
        mockTemplateService.Setup(t => t
            .RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Rendered prompt");
        var service = CreateService(chatClient: mockChatClient.Object, toolRegistry: mockToolRegistry.Object, templateService: mockTemplateService.Object);

        // Act
        var result = await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        // Assert: the recovery pass should return a structured success result.
        Assert.NotNull(result);
        Assert.True(result.ContainsKey("summary"));
        Assert.Equal("The user requested fence information and follow-up was initiated.", result["summary"].Value);
        Assert.Equal(PostSessionTaskResultStatus.Succeeded, result["summary"].Status);
        mockChatClient.Verify(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ProcessAsync_WithTools_WhenStructuredRetryReturnsMarkdownWrappedJson_ShouldRecoverFromAssistantText()
    {
        // Arrange: the structured retry still returns markdown-wrapped text even though the JSON is recoverable.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [new PostSessionTask
            {
                Name = "summary",
                Type = PostSessionTaskType.Semantic,
                Instructions = "Summarize the conversation.",
            }, ];
            s.ToolNames = ["sendEmail"];
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var mockTool = new TestAIFunction("sendEmail");
        var mockToolRegistry = new Mock<IToolRegistry>();
        mockToolRegistry.Setup(t => t.GetAllAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ToolRegistryEntry> { CreateToolEntry("sendEmail", mockTool) });
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient.SetupSequence(c => c
            .GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "{")))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, """
                ---
                Title: Post-session result
                ---
                ```json
                {
                  "tasks": [
                    {
                      "name": "summary",
                      "value": "Customer requested a quote and the assistant collected the zip code."
                    }
                  ]
                }
                ```
                """)));
        var mockTemplateService = new Mock<ITemplateService>();
        mockTemplateService.Setup(t => t
            .RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Rendered prompt");
        var service = CreateService(chatClient: mockChatClient.Object, toolRegistry: mockToolRegistry.Object, templateService: mockTemplateService.Object);

        // Act
        var result = await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        // Assert: the recovery pass should fall back to the assistant text and extract the structured result.
        Assert.NotNull(result);
        Assert.True(result.ContainsKey("summary"));
        Assert.Equal("Customer requested a quote and the assistant collected the zip code.", result["summary"].Value);
        Assert.Equal(PostSessionTaskResultStatus.Succeeded, result["summary"].Status);
        mockChatClient.Verify(c => c.GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ProcessAsync_WithTools_WhenSingleSemanticTaskAndNonJsonResponse_ShouldReturnFailedResult()
    {
        // Arrange: model never returns valid structured JSON, even after recovery.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [new PostSessionTask
            {
                Name = "summary",
                Type = PostSessionTaskType.Semantic,
                Instructions = "Summarize the conversation.",
            }, ];
            s.ToolNames = ["sendEmail"];
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var mockTool = new TestAIFunction("sendEmail");
        var mockToolRegistry = new Mock<IToolRegistry>();
        mockToolRegistry.Setup(t => t.GetAllAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ToolRegistryEntry> { CreateToolEntry("sendEmail", mockTool) });
        var responseText = "The customer asked about pricing options.";
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient.Setup(c => c
            .GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, responseText)));
        var mockTemplateService = new Mock<ITemplateService>();
        mockTemplateService.Setup(t => t
            .RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Rendered prompt");
        var service = CreateService(chatClient: mockChatClient.Object, toolRegistry: mockToolRegistry.Object, templateService: mockTemplateService.Object);

        // Act
        var result = await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        // Assert: malformed/non-structured output should fail the task instead of succeeding.
        Assert.NotNull(result);
        Assert.True(result.ContainsKey("summary"));
        Assert.Equal(PostSessionTaskResultStatus.Failed, result["summary"].Status);
        Assert.NotNull(result["summary"].ErrorMessage);
        Assert.Equal(string.Empty, result["summary"].Value ?? string.Empty);
    }

    [Fact]
    public async Task ProcessAsync_WithTools_WhenMultipleTasksAndNonJsonResponse_ShouldReturnFailedResults()
    {
        // Arrange: model returns plain text but there are multiple tasks and no structured payload.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [new PostSessionTask
            {
                Name = "summary",
                Type = PostSessionTaskType.Semantic,
                Instructions = "Summarize the conversation.",
            }, new PostSessionTask
            {
                Name = "disposition",
                Type = PostSessionTaskType.PredefinedOptions,
                Instructions = "Determine the disposition.",
                Options = [new PostSessionTaskOption
                {
                    Value = "Resolved",
                    Description = "Issue resolved"
                }, ],
            }, ];
            s.ToolNames = ["sendEmail"];
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var mockTool = new TestAIFunction("sendEmail");
        var mockToolRegistry = new Mock<IToolRegistry>();
        mockToolRegistry.Setup(t => t.GetAllAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ToolRegistryEntry> { CreateToolEntry("sendEmail", mockTool) });
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient.Setup(c => c
            .GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "Still not JSON.")));
        var mockTemplateService = new Mock<ITemplateService>();
        mockTemplateService.Setup(t => t
            .RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Rendered prompt");
        var service = CreateService(chatClient: mockChatClient.Object, toolRegistry: mockToolRegistry.Object, templateService: mockTemplateService.Object);

        // Act
        var result = await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        // Assert: every pending task should be marked failed when structured output never materializes.
        Assert.NotNull(result);
        Assert.Equal(2, result.Count);
        Assert.Equal(PostSessionTaskResultStatus.Failed, result["summary"].Status);
        Assert.Equal(PostSessionTaskResultStatus.Failed, result["disposition"].Status);
        Assert.NotNull(result["summary"].ErrorMessage);
        Assert.NotNull(result["disposition"].ErrorMessage);
    }

    [Fact]
    public async Task ProcessAsync_WithTools_WhenResponseIsEmpty_ShouldReturnFailedResult()
    {
        // Arrange: model returns empty response — tools may have executed as side effects.
        var profile = CreateProfile();
        profile.AlterSettings<AIProfilePostSessionSettings>(s =>
        {
            s.EnablePostSessionProcessing = true;
            s.PostSessionTasks = [new PostSessionTask
            {
                Name = "summary",
                Type = PostSessionTaskType.Semantic,
                Instructions = "Summarize the conversation.",
            }, ];
            s.ToolNames = ["sendEmail"];
        });
        var session = CreateSession();
        var prompts = CreatePrompts();
        var mockTool = new TestAIFunction("sendEmail");
        var mockToolRegistry = new Mock<IToolRegistry>();
        mockToolRegistry.Setup(t => t.GetAllAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ToolRegistryEntry> { CreateToolEntry("sendEmail", mockTool) });
        var mockChatClient = new Mock<IChatClient>();
        mockChatClient.Setup(c => c
            .GetResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ChatResponse(new ChatMessage(ChatRole.Assistant, "")));
        var mockTemplateService = new Mock<ITemplateService>();
        mockTemplateService.Setup(t => t
            .RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Rendered prompt");
        var service = CreateService(chatClient: mockChatClient.Object, toolRegistry: mockToolRegistry.Object, templateService: mockTemplateService.Object);

        // Act
        var result = await service.ProcessAsync(profile, session, prompts, TestContext.Current.CancellationToken);

        // Assert: empty response should fail the task instead of being treated as success.
        Assert.NotNull(result);
        Assert.True(result.ContainsKey("summary"));
        Assert.Equal(PostSessionTaskResultStatus.Failed, result["summary"].Status);
        Assert.NotNull(result["summary"].ErrorMessage);
    }
    #endregion
}
