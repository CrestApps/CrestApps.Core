using System.Security.Claims;
using CrestApps.Core.AI.Copilot.Services;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using CrestApps.Core.Tests.Tooling;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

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

        scope.ServiceProvider.GetRequiredService<IUserAccessor>().User = null;

        // The Copilot SDK sets no services on the arguments; the tool gets the request's own.
        var answer = await Assert.Single(tools).InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken);

        Assert.Contains("was not run", answer?.ToString(), StringComparison.Ordinal);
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
