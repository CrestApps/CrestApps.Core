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

#pragma warning disable MEAI001 // Tool approvals are a preview API of Microsoft.Extensions.AI.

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

        var result = await scope.ServiceProvider.GetRequiredService<IToolMaterializer>().MaterializeAsync(
            [guarded, CreateEntry("open", "open", ToolRegistryEntrySource.Local, new TestAIFunction("open"))],
            new ToolMaterializationOptions { SupportsToolApproval = true },
            TestContext.Current.CancellationToken);

#pragma warning disable CS0618 // The obsolete list stays empty: a denied tool leaves no trace.
        Assert.Empty(result.DeniedToolNames);
#pragma warning restore CS0618
        Assert.Equal(offered, result.Tools.Any(tool => tool.Name == "guarded"));
        Assert.Contains(result.Tools, tool => tool.Name == "open");
    }

    [Fact]
    public async Task MaterializeAsync_WrapsEveryFunctionInTheAccessCheckOfItsSubject()
    {
        var instance = CreateEntry("instance", "instance", ToolRegistryEntrySource.Local, new TestAIFunction("instance"));

        var result = await TestAccessSubjects.Materializer().MaterializeAsync([instance], ToolMaterializationOptions.Default, TestContext.Current.CancellationToken);

        var wrapped = Assert.IsType<AccessCheckedAIFunction>(Assert.Single(result.Tools));
        Assert.Same(instance.AccessSubject, wrapped.Subject);
    }

    [Fact]
    public async Task MaterializeAsync_ACallTheCallerMayNotMake_IsRefusedBeforeTheTool()
    {
        // A subject whose rule changes between the offer and the call is refused at the call.
        var tool = new TestAIFunction("guarded");
        var guarded = CreateEntry("guarded", "guarded", ToolRegistryEntrySource.Local, tool);
        guarded.AccessSubject = TestAccessSubjects.ForRole("guarded", "Editor");

        using var provider = BuildToolServices(_ => { }, User("Editor"));
        using var scope = provider.CreateScope();

        var result = await scope.ServiceProvider.GetRequiredService<IToolMaterializer>().MaterializeAsync([guarded], ToolMaterializationOptions.Default, TestContext.Current.CancellationToken);
        var function = Assert.IsAssignableFrom<AIFunction>(Assert.Single(result.Tools));

        // The caller changes between the offer and the call.
        scope.ServiceProvider.GetRequiredService<IUserAccessor>().User = User("Other");

        var answer = await function.InvokeAsync(new AIFunctionArguments { Services = scope.ServiceProvider }, TestContext.Current.CancellationToken);

        Assert.Equal(0, tool.Calls);
        Assert.Contains("was not run", answer?.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MaterializeAsync_ACodeToolIsCheckedOncePerCall_AndAHandedOnCallIsCheckedAgain()
    {
        var policy = new CountingPolicy();

        using var provider = BuildToolServices(
            services =>
            {
                services.AddSingleton(policy);
                services.AddCoreAITool<RegistrationTestTool>("guarded").RequirePolicy<CountingPolicy>();
            },
            User("Editor"));

        using var scope = provider.CreateScope();
        var definition = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<AIToolDefinitionOptions>>().Value.Tools["guarded"];
        var result = await scope.ServiceProvider.GetRequiredService<IToolMaterializer>().MaterializeAsync(
            [CreateCodeEntry("guarded", definition)],
            ToolMaterializationOptions.Default,
            TestContext.Current.CancellationToken);

        var function = Assert.IsAssignableFrom<AIFunction>(Assert.Single(result.Tools));
        var arguments = new AIFunctionArguments { Services = scope.ServiceProvider };

        Assert.Equal("registration-test-tool", await function.InvokeAsync(arguments, TestContext.Current.CancellationToken));
        Assert.Equal(1, policy.Calls);

        // The same arguments handed to the registered tool again carry no mark: the call is checked again.
        await scope.ServiceProvider.GetRequiredKeyedService<AITool>("guarded").GetService<AIFunction>().InvokeAsync(arguments, TestContext.Current.CancellationToken);

        Assert.Equal(2, policy.Calls);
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
        var refusing = result.Tools[0].GetService<ApprovalUnavailableAIFunction>();
        Assert.NotNull(refusing);
        Assert.Equal("delete-tool", result.Tools[0].Name);
        Assert.Equal("read-tool", result.Tools[1].Name);

        var answer = await refusing.InvokeAsync(new AIFunctionArguments(), TestContext.Current.CancellationToken);

        Assert.Equal(ApprovalUnavailableAIFunction.GetMessage("delete-tool"), answer?.ToString());
    }

    [Fact]
    public async Task MaterializeAsync_WithApprovalSupport_PutsTheApprovalInsideTheAccessCheck()
    {
        var delete = CreateEntry("delete", "delete", ToolRegistryEntrySource.Local, new TestAIFunction("delete-tool"));
        delete.RequiresApproval = true;

        var result = await TestAccessSubjects.Materializer().MaterializeAsync(
            [delete],
            new ToolMaterializationOptions { SupportsToolApproval = true },
            TestContext.Current.CancellationToken);

        // The function invocation finds the approval through the access check, and the access check runs first.
        var outer = Assert.IsType<AccessCheckedAIFunction>(Assert.Single(result.Tools));
        Assert.NotNull(outer.GetService<ApprovalRequiredAIFunction>());
        Assert.IsType<ApprovalRequiredAIFunction>(outer.WrappedFunction);
    }

    [Theory]
    [InlineData("Editor", 1)]
    [InlineData("Other", 0)]
    public async Task AResumedApproval_RunsTheToolThroughTheAccessCheck(string roleAtResume, int runs)
    {
        // The approval card is asked for a tool the caller was offered. When the approval comes back, the access check
        // runs again, for the caller of the resumed request, before the approved call reaches the tool.
        var tool = new TestAIFunction("delete");
        var entry = CreateEntry("delete", "delete", ToolRegistryEntrySource.Local, tool);
        entry.RequiresApproval = true;
        entry.AccessSubject = TestAccessSubjects.ForRole("delete", "Editor");

        using var provider = BuildToolServices(_ => { }, User("Editor"));
        using var scope = provider.CreateScope();

        var result = await scope.ServiceProvider.GetRequiredService<IToolMaterializer>().MaterializeAsync(
            [entry],
            new ToolMaterializationOptions { SupportsToolApproval = true },
            TestContext.Current.CancellationToken);
        var options = new ChatOptions { Tools = [.. result.Tools] };
        var model = new ScriptedChatClient(
            new ChatResponse(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call-1", "delete")])),
            new ChatResponse(new ChatMessage(ChatRole.Assistant, "Done.")));
        using var client = new FunctionInvokingChatClient(model, functionInvocationServices: scope.ServiceProvider);
        var history = new List<ChatMessage> { new(ChatRole.User, "Delete it.") };

        var first = await client.GetResponseAsync(history, options, TestContext.Current.CancellationToken);
        var approval = Assert.Single(first.Messages.SelectMany(message => message.Contents).OfType<ToolApprovalRequestContent>());

        Assert.Equal(0, tool.Calls);

        scope.ServiceProvider.GetRequiredService<IUserAccessor>().User = User(roleAtResume);
        history.AddRange(first.Messages);
        history.Add(new ChatMessage(ChatRole.User, [approval.CreateResponse(approved: true, reason: null)]));

        await client.GetResponseAsync(history, options, TestContext.Current.CancellationToken);

        Assert.Equal(runs, tool.Calls);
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

    /// <summary>
    /// Verifies that a tool its provider already wrapped with an access check of another, possibly looser, subject is
    /// wrapped again with its entry's subject, while one wrapped with the entry's own subject is kept as it is.
    /// </summary>
    [Fact]
    public void WrapForAccess_AToolWrappedWithAnotherSubject_IsCheckedAgainstItsEntrysSubject()
    {
        var entry = CreateEntry("strict", "strict", ToolRegistryEntrySource.Local, new TestAIFunction("strict"));
        entry.AccessSubject = TestAccessSubjects.ForRole("strict", "Administrator");

        var looser = new TestAIFunction("strict").WithAccessCheck(TestAccessSubjects.Open("strict"));
        var wrapped = Assert.IsType<AccessCheckedAIFunction>(DefaultToolMaterializer.WrapForAccess(looser, entry));

        Assert.NotSame(looser, wrapped);
        Assert.Same(entry.AccessSubject, wrapped.Subject);

        var same = new TestAIFunction("strict").WithAccessCheck(entry.AccessSubject);

        Assert.Same(same, DefaultToolMaterializer.WrapForAccess(same, entry));
    }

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

    private sealed class ScriptedChatClient : IChatClient
    {
        private readonly Queue<ChatResponse> _responses;

        public ScriptedChatClient(params ChatResponse[] responses)
        {
            _responses = new Queue<ChatResponse>(responses);
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(_responses.Dequeue());

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object GetService(Type serviceType, object serviceKey = null) => null;

        public void Dispose()
        {
        }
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
