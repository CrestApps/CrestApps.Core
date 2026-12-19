using System.Security.Claims;
using CrestApps.Core.AI.Copilot.Models;
using CrestApps.Core.AI.Copilot.Services;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using CrestApps.Core.Tests.Tooling;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace CrestApps.Core.Tests.Core.Services;

public sealed class CopilotOrchestratorToolAccessTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("Other", false)]
    [InlineData("Admin", true)]
    public async Task CreateToolsAsync_GivesTheSessionOnlyTheToolsTheCallerMayUse(string role, bool getsGuarded)
    {
        using var provider = BuildServices(role);
        using var scope = provider.CreateScope();

        var tools = await CopilotOrchestrator.CreateToolsAsync(
            scope.ServiceProvider.GetRequiredService<IToolMaterializer>(),
            [
                Entry("open_tool", TestAccessSubjects.Open("open_tool")),
                Entry("guarded_tool", TestAccessSubjects.ForRole("guarded_tool", "Admin")),
                Entry("remote_tool", TestAccessSubjects.Open("remote_tool"), ToolRegistryEntrySource.McpServer),
            ],
            approvalPolicy: null,
            scope.ServiceProvider,
            TestContext.Current.CancellationToken);

        var names = tools.Select(tool => tool.Name).ToArray();

        Assert.Contains("open_tool", names);
        Assert.Equal(getsGuarded, names.Contains("guarded_tool"));

        // Copilot reaches MCP servers itself.
        Assert.DoesNotContain("remote_tool", names);
    }

    [Fact]
    public async Task CreateToolsAsync_ACallTheCallerMayNoLongerMake_IsRefused()
    {
        using var provider = BuildServices("Admin");
        using var scope = provider.CreateScope();

        var tools = await CopilotOrchestrator.CreateToolsAsync(
            scope.ServiceProvider.GetRequiredService<IToolMaterializer>(),
            [Entry("guarded_tool", TestAccessSubjects.ForRole("guarded_tool", "Admin"))],
            approvalPolicy: null,
            scope.ServiceProvider,
            TestContext.Current.CancellationToken);

        // The caller lost the role after the tool was offered: each call is checked again.
        var identity = scope.ServiceProvider.GetRequiredService<IUserAccessor>().User.Identities.Single();
        identity.RemoveClaim(identity.FindFirst(ClaimTypes.Role));

        // The Copilot SDK sets no services on the arguments; the tool gets the request's own.
        var answer = await Assert.Single(tools).InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken);

        Assert.Contains("was not run", answer?.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateToolsAsync_ACallArrivingOnAnotherExecutionContext_RunsAsTheCallerOfTheRequest(bool suppressFlow)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddAuthorizationCore();
        services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        services.AddSingleton<IUserAccessor, UserAccessor>();
        services.AddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>();
        services.AddScoped<IToolMaterializer>(sp => new DefaultToolMaterializer(
            sp.GetRequiredService<IAIToolAccessGate>(),
            sp,
            NullLogger<DefaultToolMaterializer>.Instance,
            sp.GetRequiredService<IUserAccessor>()));

        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var scope = provider.CreateScope();

        var userAccessor = scope.ServiceProvider.GetRequiredService<IUserAccessor>();
        var entry = new ToolRegistryEntry
        {
            Id = "guarded_tool",
            Name = "guarded_tool",
            Source = ToolRegistryEntrySource.Local,
            AccessSubject = TestAccessSubjects.ForRole("guarded_tool", "Admin"),
            CreateAsync = _ => ValueTask.FromResult<AITool>(AIFunctionFactory.Create(() => userAccessor.User?.Identity?.Name ?? "nobody", "guarded_tool")),
        };

        List<AIFunction> tools;

        using (userAccessor.BeginScope(Principal("admin", "Admin")))
        {
            tools = await CopilotOrchestrator.CreateToolsAsync(
                scope.ServiceProvider.GetRequiredService<IToolMaterializer>(),
                [entry],
                approvalPolicy: null,
                scope.ServiceProvider,
                TestContext.Current.CancellationToken);
        }

        var tool = Assert.Single(tools);

        // The Copilot SDK calls the tool from its JSON-RPC reader, whose execution context need not be the request's:
        // one that names nobody, or one that names someone else.
        Task<object> call;

        if (suppressFlow)
        {
            using (ExecutionContext.SuppressFlow())
            {
                call = Task.Run(() => tool.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken).AsTask());
            }
        }
        else
        {
            using (userAccessor.BeginScope(Principal("intruder", "Other")))
            {
                call = Task.Run(() => tool.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken).AsTask());
            }
        }

        var answer = await call;

        Assert.Equal("admin", answer?.ToString());
    }

    [Fact]
    public async Task ExecuteStreamingAsync_WithToolsDisabled_GivesTheSessionNoTools()
    {
        var entry = Entry("open_tool", TestAccessSubjects.Open("open_tool"));
        var registry = new Mock<IToolRegistry>();
        var materializer = new Mock<IToolMaterializer>();
        var options = new Mock<IOptionsMonitor<CopilotOptions>>();

        registry
            .Setup(r => r.GetAllAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([entry]);
        options.SetupGet(o => o.CurrentValue).Returns(new CopilotOptions());
        materializer
            .Setup(m => m.MaterializeAsync(It.IsAny<IReadOnlyList<ToolRegistryEntry>>(), It.IsAny<ToolMaterializationOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ToolMaterializationResult());

        var orchestrator = new CopilotOrchestrator(
            registry.Object,
            materializer.Object,
            oauthService: null,
            credentialStore: null,
            options.Object,
            dataProtectionProvider: null,
            NullLogger<CopilotOrchestrator>.Instance);

        var context = new OrchestrationContext
        {
            CompletionContext = new AICompletionContext(),
            DisableTools = true,
        };

        await foreach (var _ in orchestrator.ExecuteStreamingAsync(context, TestContext.Current.CancellationToken))
        {
        }

        Assert.Empty(context.CompletionContext.ToolNames ?? []);
        materializer.Verify(
            m => m.MaterializeAsync(It.IsAny<IReadOnlyList<ToolRegistryEntry>>(), It.IsAny<ToolMaterializationOptions>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private static ClaimsPrincipal Principal(string name, string role)
    {
        return new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, name), new Claim(ClaimTypes.Role, role)], "test"));
    }

    private static ServiceProvider BuildServices(string role)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddAuthorizationCore();
        services.AddSingleton(TestAccessSubjects.Caller(role is null
            ? null
            : new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], "test"))));
        services.AddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>();
        services.AddScoped<IToolMaterializer>(sp => new DefaultToolMaterializer(
            sp.GetRequiredService<IAIToolAccessGate>(),
            sp,
            NullLogger<DefaultToolMaterializer>.Instance,
            sp.GetRequiredService<IUserAccessor>()));

        return services.BuildServiceProvider(validateScopes: true);
    }

    [Fact]
    public void TheSystemMessage_NamesOnlyTheMcpServersWithAToolOfferedToTheCaller()
    {
        // The registry left out every tool of "hidden" for this caller, so the system message must not name it.
        var offered = new[]
        {
            new ToolRegistryEntry { Id = "mcp:shown:a", Name = "a", Source = ToolRegistryEntrySource.McpServer, SourceId = "shown" },
            new ToolRegistryEntry { Id = "local", Name = "local", Source = ToolRegistryEntrySource.Local, SourceId = "hidden" },
        };

        var ids = CopilotOrchestrator.GetOfferedMcpConnectionIds(["hidden", "shown"], offered);

        Assert.Equal(["shown"], ids);
    }

    private static ToolRegistryEntry Entry(string name, AIToolAccessSubject subject, ToolRegistryEntrySource source = ToolRegistryEntrySource.Local)
    {
        return new ToolRegistryEntry
        {
            Id = name,
            Name = name,
            Source = source,
            AccessSubject = subject,
            CreateAsync = _ => ValueTask.FromResult<AITool>(AIFunctionFactory.Create(() => "ran", name)),
        };
    }
}
