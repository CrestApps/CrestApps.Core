using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using CrestApps.Core.AI.Claude.Models;
using CrestApps.Core.AI.Claude.Services;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using CrestApps.Core.Tests.Tooling;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace CrestApps.Core.Tests.Framework.Chat.Claude;

/// <summary>
/// Verifies the <see cref="ClaudeOrchestrator"/> sends the scoped tools to Anthropic. The orchestrator calls the
/// Anthropic chat client directly rather than through the AI completion service, so it materializes the tools
/// itself instead of relying on the function-invocation completion handler.
/// </summary>
public sealed class ClaudeOrchestratorToolTests
{
    private const string StreamingResponse = """
        event: message_start
        data: {"type":"message_start","message":{"id":"msg_test","type":"message","role":"assistant","model":"claude-test","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":1,"output_tokens":1}}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"ok"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":0}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":1}}

        event: message_stop
        data: {"type":"message_stop"}


        """;

    /// <summary>
    /// Verifies the request body carries every scoped tool, with the cache breakpoint on the last one.
    /// </summary>
    [Fact]
    public async Task ExecuteStreamingAsync_WithScopedTools_SendsToolsWithCacheBreakpointOnLast()
    {
        var harness = new Harness(["first_tool", "second_tool"]);

        await harness.RunAsync(new AICompletionContext());

        var tools = Assert.IsType<JsonArray>(harness.Body["tools"]);
        Assert.Equal(2, tools.Count);
        Assert.Equal("first_tool", (string)tools[0]["name"]);
        Assert.Equal("second_tool", (string)tools[1]["name"]);
        Assert.Null(tools[0]["cache_control"]);
        Assert.Equal("ephemeral", (string)tools[1]["cache_control"]["type"]);
    }

    /// <summary>
    /// Verifies the tools are sent without a cache breakpoint when prompt caching is turned off.
    /// </summary>
    [Fact]
    public async Task ExecuteStreamingAsync_WithPromptCachingOff_SendsToolsWithoutCacheControl()
    {
        var harness = new Harness(["first_tool"], enablePromptCaching: false);

        await harness.RunAsync(new AICompletionContext());

        var tool = Assert.Single(Assert.IsType<JsonArray>(harness.Body["tools"]));
        Assert.Equal("first_tool", (string)tool["name"]);
        Assert.DoesNotContain("cache_control", harness.Body.ToJsonString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies no tools are sent, and none are named on the completion context, when the completion context or the
    /// orchestration context turns tools off, as the default and Copilot orchestrators do.
    /// </summary>
    /// <param name="onOrchestration">Whether tools are turned off on the orchestration context instead.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteStreamingAsync_WithToolsDisabled_SendsAndNamesNoTools(bool onOrchestration)
    {
        var harness = new Harness(["first_tool"]);
        var completionContext = new AICompletionContext { DisableTools = !onOrchestration };

        await harness.RunAsync(completionContext, disableToolsOnOrchestration: onOrchestration);

        Assert.Null(harness.Body["tools"]);
        Assert.DoesNotContain("first_tool", harness.Body.ToJsonString(), StringComparison.Ordinal);
        Assert.Empty(completionContext.ToolNames ?? []);
    }

    /// <summary>
    /// Verifies that only the tools the caller may use are sent, for an AI session and a chat interaction alike, and
    /// that a caller who may use a tool gets it.
    /// </summary>
    /// <param name="isInteraction">Whether the request is a chat interaction.</param>
    /// <param name="role">The role of the caller, or <see langword="null"/> for a visitor.</param>
    /// <param name="sendsGuarded">Whether the guarded tool is sent.</param>
    [Theory]
    [InlineData(false, null, false)]
    [InlineData(false, "Other", false)]
    [InlineData(false, "Admin", true)]
    [InlineData(true, "Other", false)]
    [InlineData(true, "Admin", true)]
    public async Task ExecuteStreamingAsync_SendsOnlyTheToolsTheCallerMayUse(bool isInteraction, string role, bool sendsGuarded)
    {
        var harness = new Harness(["allowed_tool", "guarded_tool"], guardedToolNames: ["guarded_tool"], role: role);
        var context = new AICompletionContext();

        if (isInteraction)
        {
            context.AdditionalProperties[AICompletionContextKeys.Interaction] = new object();
        }

        await harness.RunAsync(context);

        var names = Assert.IsType<JsonArray>(harness.Body["tools"]).Select(tool => (string)tool["name"]).ToArray();

        Assert.Contains("allowed_tool", names);
        Assert.Equal(sendsGuarded, names.Contains("guarded_tool"));
        Assert.Equal(sendsGuarded, harness.Body.ToJsonString().Contains("guarded_tool", StringComparison.Ordinal));
    }

    private sealed class Harness
    {
        private readonly string[] _toolNames;
        private readonly string[] _guardedToolNames;
        private readonly bool _enablePromptCaching;
        private readonly CapturingHandler _handler = new();

        public Harness(string[] toolNames, bool enablePromptCaching = true, string[] guardedToolNames = null, string role = "Admin")
        {
            _toolNames = toolNames;
            _guardedToolNames = guardedToolNames ?? [];
            _enablePromptCaching = enablePromptCaching;
            User = role is null
                ? null
                : new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin"), new Claim(ClaimTypes.Role, role)], "test"));
        }

        public ClaimsPrincipal User { get; }

        public JsonNode Body { get; private set; }

        public async Task RunAsync(AICompletionContext completionContext, bool disableToolsOnOrchestration = false)
        {
            var entries = _toolNames
                .Select(name => new ToolRegistryEntry
                {
                    Id = name,
                    Name = name,
                    Description = $"{name} description",
                    Source = ToolRegistryEntrySource.Local,
                    AccessSubject = _guardedToolNames.Contains(name) ? TestAccessSubjects.ForRole(name, "Admin") : TestAccessSubjects.Open(name),
                    CreateAsync = _ => ValueTask.FromResult<AITool>(AIFunctionFactory.Create(() => "result", name, $"{name} description")),
                })
                .ToArray();

            var services = new ServiceCollection();

            services.AddLogging();
            services.AddAuthorizationCore();
            services.AddSingleton(TestAccessSubjects.Caller(User));
            services.AddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>();
            services.AddScoped<IToolMaterializer>(sp => new DefaultToolMaterializer(
                sp.GetRequiredService<IAIToolAccessGate>(),
                sp,
                NullLogger<DefaultToolMaterializer>.Instance,
                sp.GetRequiredService<IUserAccessor>()));

            await using var serviceProvider = services.BuildServiceProvider();
            await using var scope = serviceProvider.CreateAsyncScope();

            var provider = new Mock<IToolRegistryProvider>();
            provider
                .Setup(value => value.GetToolsAsync(It.IsAny<AICompletionContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(entries);

            var toolRegistry = new CrestApps.Core.AI.Orchestration.DefaultToolRegistry(
                [provider.Object],
                Options.Create(new AIToolDefinitionOptions()),
                new CrestApps.Core.AI.LuceneTextTokenizer(),
                scope.ServiceProvider.GetRequiredService<IAIToolAccessGate>(),
                NullLogger<CrestApps.Core.AI.Orchestration.DefaultToolRegistry>.Instance,
                scope.ServiceProvider.GetRequiredService<IUserAccessor>());

            var claudeOptions = Mock.Of<IOptionsSnapshot<ClaudeOptions>>(snapshot => snapshot.Value == new ClaudeOptions
            {
                ApiKey = "test-key",
                BaseUrl = "https://anthropic.test",
                DefaultModel = "claude-test",
                EnablePromptCaching = _enablePromptCaching,
            });

            using var httpClient = new HttpClient(_handler);
            var clientService = new ClaudeClientService(claudeOptions, NullLogger<ClaudeClientService>.Instance, httpClient);

            var orchestrator = new ClaudeOrchestrator(
                toolRegistry,
                scope.ServiceProvider.GetRequiredService<IToolMaterializer>(),
                clientService,
                claudeOptions,
                new DefaultAIOptions(),
                NullLoggerFactory.Instance,
                NullLogger<ClaudeOrchestrator>.Instance);

            var context = new OrchestrationContext
            {
                UserMessage = "hello",
                CompletionContext = completionContext,
                ServiceProvider = scope.ServiceProvider,
                DisableTools = disableToolsOnOrchestration,
            };

            await foreach (var _ in orchestrator.ExecuteStreamingAsync(context, TestContext.Current.CancellationToken))
            {
            }

            Body = JsonNode.Parse(Assert.Single(_handler.Bodies));
        }
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(StreamingResponse, Encoding.UTF8, "text/event-stream"),
            };
        }
    }
}
