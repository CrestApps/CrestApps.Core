using System.Security.Claims;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Handlers;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using CrestApps.Core.Tests.Tooling;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CrestApps.Core.Tests.Core.Orchestration;

public sealed class FunctionInvocationAICompletionServiceHandlerTests
{
    [Fact]
    public async Task ConfigureAsync_StablyPrioritizesTheApplicationsEntriesOverRemoteOnesAndPreservesDuplicatePrecedence()
    {
        // The application's tools come first, in their order; remote tools (MCP tools and A2A skills) follow, in theirs.
        var expectedTools = new AITool[]
        {
            new TestAIFunction("local-first-tool"),
            new TestAIFunction("system-shared-tool"),
            new TestAIFunction("agent-tool"),
            new TestAIFunction("local-last-tool"),
            new TestAIFunction("mcp-first-tool"),
            new TestAIFunction("mcp-second-tool"),
            new TestAIFunction("a2a-tool"),
        };
        IReadOnlyList<ToolRegistryEntry> entries =
        [
            CreateEntry("mcp-shared", "shared", ToolRegistryEntrySource.McpServer, new TestAIFunction("mcp-shared-tool")),
            CreateEntry("local-first", "local-first", ToolRegistryEntrySource.Local, expectedTools[0]),
            CreateEntry("mcp-first", "mcp-first", ToolRegistryEntrySource.McpServer, expectedTools[4]),
            CreateEntry("system-shared", "shared", ToolRegistryEntrySource.System, expectedTools[1]),
            CreateEntry("agent", "agent", ToolRegistryEntrySource.Agent, expectedTools[2]),
            CreateEntry("mcp-second", "mcp-second", ToolRegistryEntrySource.McpServer, expectedTools[5]),
            CreateEntry("a2a", "a2a", ToolRegistryEntrySource.A2AAgent, expectedTools[6]),
            CreateEntry("local-last", "local-last", ToolRegistryEntrySource.Local, expectedTools[3]),
        ];
        var context = CreateContext(entries);
        var handler = CreateHandler();

        await handler.ConfigureAsync(context, TestContext.Current.CancellationToken);

        // Each tool is wrapped in its access check, so the names are compared.
        Assert.Equal(expectedTools.Select(tool => tool.Name), context.ChatOptions.Tools.Select(tool => tool.Name));
    }

    [Fact]
    public async Task ConfigureAsync_SnapshotsEntriesBeforeInvokingFactories()
    {
        var firstTool = new TestAIFunction("first-tool");
        var secondTool = new TestAIFunction("second-tool");
        List<ToolRegistryEntry> entries = null;
        var firstEntry = CreateEntry("first", "first", ToolRegistryEntrySource.Local, firstTool);
        firstEntry.CreateAsync = _ =>
        {
            entries.Add(CreateEntry("added", "added", ToolRegistryEntrySource.Local, new TestAIFunction("added-tool")));

            return new ValueTask<AITool>(firstTool);
        };
        entries =
        [
            CreateEntry("second", "second", ToolRegistryEntrySource.McpServer, secondTool),
            firstEntry,
        ];
        var context = CreateContext(entries);
        var handler = CreateHandler();

        await handler.ConfigureAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal([firstTool.Name, secondTool.Name], context.ChatOptions.Tools.Select(tool => tool.Name));
        Assert.Equal(3, entries.Count);
    }

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(false, "Other", false)]
    [InlineData(false, "Editor", true)]
    [InlineData(true, null, false)]
    [InlineData(true, "Other", false)]
    [InlineData(true, "Editor", true)]
    public async Task ConfigureAsync_GivesTheModelOnlyTheToolsTheCallerMayUse_ForSessionsAndInteractionsAlike(bool isChatInteraction, string role, bool getsGuarded)
    {
        // An AI session no longer runs every tool of its profile: a visitor, or a user without the permission, does not
        // get a guarded tool, whatever kind of request it is.
        var guarded = CreateEntry("guarded", "guarded", ToolRegistryEntrySource.Local, new TestAIFunction("guarded-tool"));
        guarded.AccessSubject = TestAccessSubjects.ForRole("guarded", "Editor");
        IReadOnlyList<ToolRegistryEntry> entries =
        [
            guarded,
            CreateEntry("open", "open", ToolRegistryEntrySource.Local, new TestAIFunction("open-tool")),
            CreateEntry("mcp", "mcp", ToolRegistryEntrySource.McpServer, new TestAIFunction("mcp-tool")),
        ];
        var context = CreateContext(entries, isChatInteraction);

        using var services = BuildGateServices(role);
        using var scope = services.CreateScope();
        var handler = new FunctionInvocationAICompletionServiceHandler(
            scope.ServiceProvider.GetRequiredService<IToolMaterializer>(),
            NullLogger<FunctionInvocationAICompletionServiceHandler>.Instance);

        await handler.ConfigureAsync(context, TestContext.Current.CancellationToken);

        var names = context.ChatOptions.Tools.Select(tool => tool.Name).ToArray();

        Assert.Equal(getsGuarded, names.Contains("guarded-tool"));
        Assert.Contains("open-tool", names);
        Assert.Contains("mcp-tool", names);
    }

    [Fact]
    public async Task ConfigureAsync_AnEntryWithoutAnAccessSubject_IsNotGiven()
    {
        var bare = CreateEntry("bare", "bare", ToolRegistryEntrySource.Local, new TestAIFunction("bare-tool"));
        bare.AccessSubject = null;
        var context = CreateContext([bare, CreateEntry("open", "open", ToolRegistryEntrySource.Local, new TestAIFunction("open-tool"))]);
        var handler = CreateHandler();

        await handler.ConfigureAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal(["open-tool"], context.ChatOptions.Tools.Select(tool => tool.Name));
    }

    private static FunctionInvocationAICompletionServiceHandler CreateHandler(
        ILogger<FunctionInvocationAICompletionServiceHandler> logger = null)
    {
        return new FunctionInvocationAICompletionServiceHandler(
            TestAccessSubjects.Materializer(),
            logger ?? NullLogger<FunctionInvocationAICompletionServiceHandler>.Instance);
    }

    private static ServiceProvider BuildGateServices(string role)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddAuthorizationCore();
        services.AddSingleton(TestAccessSubjects.Caller(role is null
            ? null
            : new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "test-user"), new Claim(ClaimTypes.Role, role)], "Test"))));
        services.AddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>();
        services.AddScoped<IToolMaterializer>(sp => new DefaultToolMaterializer(
            sp.GetRequiredService<IAIToolAccessGate>(),
            sp,
            NullLogger<DefaultToolMaterializer>.Instance,
            sp.GetRequiredService<IUserAccessor>()));

        return services.BuildServiceProvider(validateScopes: true);
    }

    private static CompletionServiceConfigureContext CreateContext(
        IReadOnlyList<ToolRegistryEntry> entries,
        bool isChatInteraction = false)
    {
        var completionContext = new AICompletionContext();
        completionContext.AdditionalProperties[FunctionInvocationAICompletionServiceHandler.ScopedEntriesKey] = entries;

        if (isChatInteraction)
        {
            completionContext.AdditionalProperties[AICompletionContextKeys.Interaction] = new object();
        }

        return new CompletionServiceConfigureContext(new ChatOptions(), completionContext, true);
    }

    private static ToolRegistryEntry CreateEntry(
        string id,
        string name,
        ToolRegistryEntrySource source,
        AITool tool)
    {
        return new ToolRegistryEntry
        {
            Id = id,
            Name = name,
            Source = source,
            AccessSubject = TestAccessSubjects.Open(name),
            CreateAsync = _ => new ValueTask<AITool>(tool),
        };
    }

    private sealed class TestAIFunction : AIFunction
    {
        public TestAIFunction(string name)
        {
            Name = name;
        }

        public override string Name { get; }

        public override string Description => Name;

        public override System.Text.Json.JsonElement JsonSchema
        {
            get
            {
                return System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>("{}");
            }
        }

        protected override ValueTask<object> InvokeCoreAsync(
            AIFunctionArguments arguments,
            CancellationToken cancellationToken)
        {
            return new ValueTask<object>(Name);
        }
    }
}
