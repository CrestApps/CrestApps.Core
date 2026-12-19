using System.Security.Claims;
using System.Text.Json;
using CrestApps.Core.AI;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using CrestApps.Core.Tests.Tooling;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CrestApps.Core.Tests.Core.Orchestration;

public sealed class DefaultToolMaterializerTests
{
    [Fact]
    public async Task MaterializeAsync_StablyPrioritizesNonMcpEntriesAndDropsDuplicateNames()
    {
        IReadOnlyList<ToolRegistryEntry> entries =
        [
            CreateEntry("mcp-first", "mcp-first-tool", ToolRegistryEntrySource.McpServer, new TestAIFunction("mcp-first-tool")),
            CreateEntry("local-first", "local-first-tool", ToolRegistryEntrySource.Local, new TestAIFunction("local-first-tool")),
            CreateEntry("system-shared", "system-shared-tool", ToolRegistryEntrySource.System, new TestAIFunction("system-shared-tool")),
            CreateEntry("mcp-dup", "system-shared-tool", ToolRegistryEntrySource.McpServer, new TestAIFunction("system-shared-tool")),
            CreateEntry("local-last", "local-last-tool", ToolRegistryEntrySource.Local, new TestAIFunction("local-last-tool")),
        ];

        var result = await TestAccessSubjects.Materializer().MaterializeAsync(entries, ToolMaterializationOptions.Default, TestContext.Current.CancellationToken);

        // Local/system first (registration order), then MCP; the duplicate MCP name is dropped.
        Assert.Equal(["local-first-tool", "system-shared-tool", "local-last-tool", "mcp-first-tool"], result.Tools.Select(tool => tool.Name));
    }

    [Fact]
    public async Task MaterializeAsync_LeavesOutAnEntryWithoutAnAccessSubject()
    {
        var bare = CreateEntry("bare", "bare", ToolRegistryEntrySource.Local, new TestAIFunction("bare"));
        bare.AccessSubject = null;

        var result = await TestAccessSubjects.Materializer().MaterializeAsync(
            [bare, CreateEntry("open", "open", ToolRegistryEntrySource.Local, new TestAIFunction("open"))],
            ToolMaterializationOptions.Default,
            TestContext.Current.CancellationToken);

        Assert.Equal(["open"], result.Tools.Select(tool => tool.Name));
    }

    [Fact]
    public async Task MaterializeAsync_LeavesOutACodeToolWithoutAnAccessRule()
    {
        using var provider = BuildToolServices(services =>
        {
            services.AddCoreAITool<RegistrationTestTool>("bare").Selectable();
            services.AddCoreAITool<RegistrationTestTool>("declared").AnonymousSafe();
        });

        using var scope = provider.CreateScope();
        var definitions = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<AIToolDefinitionOptions>>().Value;

        var result = await scope.ServiceProvider.GetRequiredService<IToolMaterializer>().MaterializeAsync(
            [
                CreateCodeEntry("bare", definitions.Tools["bare"]),
                CreateCodeEntry("declared", definitions.Tools["declared"]),
            ],
            ToolMaterializationOptions.Default,
            TestContext.Current.CancellationToken);

        // The bare tool would refuse every call, so it is not offered.
        Assert.Equal(["registration-test-tool"], result.Tools.Select(tool => tool.Name));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("Other", false)]
    [InlineData("Editor", true)]
    public async Task MaterializeAsync_OffersOnlyWhatTheGateOffersToTheCaller_WhateverTheOptions(string role, bool offered)
    {
        var guarded = CreateEntry("guarded", "guarded", ToolRegistryEntrySource.Local, new TestAIFunction("guarded"));
        guarded.AccessSubject = TestAccessSubjects.ForRole("guarded", "Editor");

        using var provider = BuildToolServices(_ => { }, role is null ? null : User(role));
        using var scope = provider.CreateScope();

#pragma warning disable CS0618 // The obsolete switches must not turn the check off.
        var result = await scope.ServiceProvider.GetRequiredService<IToolMaterializer>().MaterializeAsync(
            [guarded, CreateEntry("open", "open", ToolRegistryEntrySource.Local, new TestAIFunction("open"))],
            new ToolMaterializationOptions { EnforceListableAccess = false, User = User("Editor") },
            TestContext.Current.CancellationToken);

        Assert.Empty(result.DeniedToolNames);
#pragma warning restore CS0618
        Assert.Equal(offered, result.Tools.Any(tool => tool.Name == "guarded"));
        Assert.Contains(result.Tools, tool => tool.Name == "open");
    }

    [Fact]
    public async Task MaterializeAsync_WithApprovalSupport_WrapsToolsThatRequireApproval()
    {
        var delete = CreateEntry("delete", "delete", ToolRegistryEntrySource.Local, new TestAIFunction("delete-tool"));
        delete.RequiresApproval = true;

        var result = await TestAccessSubjects.Materializer().MaterializeAsync(
            [delete],
            new ToolMaterializationOptions { SupportsToolApproval = true },
            TestContext.Current.CancellationToken);

#pragma warning disable MEAI001 // ApprovalRequiredAIFunction is a preview API of Microsoft.Extensions.AI.
        Assert.IsType<ApprovalRequiredAIFunction>(Assert.Single(result.Tools));
#pragma warning restore MEAI001
    }

    [Fact]
    public async Task MaterializeAsync_SkipsEntriesWithoutFactory()
    {
        var missing = CreateEntry("missing", "missing", ToolRegistryEntrySource.Local, new TestAIFunction("missing-tool"));
        missing.CreateAsync = null;

        var result = await TestAccessSubjects.Materializer().MaterializeAsync(
            [missing, CreateEntry("has-factory", "has-factory", ToolRegistryEntrySource.Local, new TestAIFunction("has-factory-tool"))],
            ToolMaterializationOptions.Default,
            TestContext.Current.CancellationToken);

        Assert.Equal(["has-factory-tool"], result.Tools.Select(tool => tool.Name));
    }

    [Fact]
    public async Task MaterializeAsync_WithoutApprovalSupport_OffersToolsThatRequireApprovalAsToolsThatDoNotRun()
    {
        var delete = CreateEntry("delete", "delete", ToolRegistryEntrySource.Local, new TestAIFunction("delete-tool"));
        delete.RequiresApproval = true;

        // Agents, realtime sessions and background requests have nobody to ask; running the tool unasked would
        // bypass the approval it requires. The model still sees the tool, and a call tells it why nothing ran.
        var result = await TestAccessSubjects.Materializer().MaterializeAsync(
            [delete, CreateEntry("read", "read", ToolRegistryEntrySource.Local, new TestAIFunction("read-tool"))],
            ToolMaterializationOptions.Default,
            TestContext.Current.CancellationToken);

        Assert.Equal(2, result.Tools.Count);
        var refusing = Assert.IsType<ApprovalUnavailableAIFunction>(result.Tools[0]);
        Assert.Equal("delete-tool", result.Tools[0].Name);
        Assert.Equal("read-tool", result.Tools[1].Name);

        var answer = await refusing.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken);

        Assert.Equal(ApprovalUnavailableAIFunction.GetMessage("delete-tool"), answer?.ToString());
    }

    private static ServiceProvider BuildToolServices(Action<IServiceCollection> configure, ClaimsPrincipal user = null)
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddAuthorizationCore();
        services.AddCoreAIToolServices<RegistrationTestTool>("unused");
        services.AddScoped<IToolMaterializer>(sp => new DefaultToolMaterializer(
            sp.GetRequiredService<IAIToolAccessGate>(),
            sp,
            NullLogger<DefaultToolMaterializer>.Instance,
            sp.GetRequiredService<IUserAccessor>()));
        services.AddSingleton(TestAccessSubjects.Caller(user));
        configure(services);

        return services.BuildServiceProvider(validateScopes: true);
    }

    private static ClaimsPrincipal User(string role)
        => new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "test-user"), new Claim(ClaimTypes.Role, role)], "Test"));

    private static ToolRegistryEntry CreateEntry(string id, string name, ToolRegistryEntrySource source, AITool tool)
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

    private static ToolRegistryEntry CreateCodeEntry(string name, AIToolDefinitionEntry definition)
    {
        return new ToolRegistryEntry
        {
            Id = name,
            Name = name,
            Source = ToolRegistryEntrySource.Local,
            AccessSubject = AIToolAccessSubject.ForDefinition(definition),
            CreateAsync = sp => new ValueTask<AITool>(sp.GetKeyedService<AITool>(name)),
        };
    }

    private sealed class CountingPolicy : IAIToolAccessPolicy
    {
        public int Calls { get; private set; }

        public ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default)
        {
            Calls++;

            return ValueTask.FromResult(AIToolAccessDecision.Allow());
        }
    }

    private sealed class RegistrationTestTool : AIFunction
    {
        public override string Name => "registration-test-tool";

        public override string Description => Name;

        public override JsonElement JsonSchema => JsonSerializer.Deserialize<JsonElement>("{}");

        protected override ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
            => new(Name);
    }

    private sealed class TestAIFunction : AIFunction
    {
        public TestAIFunction(string name)
        {
            Name = name;
        }

        public int Calls { get; private set; }

        public override string Name { get; }

        public override string Description => Name;

        public override JsonElement JsonSchema => JsonSerializer.Deserialize<JsonElement>("{}");

        protected override ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            Calls++;

            return new(Name);
        }
    }
}
