using System.Runtime.CompilerServices;
using System.Text.Json;
using CrestApps.Core.AI;
using CrestApps.Core.AI.AzureAIInference;
using CrestApps.Core.AI.AzureAIInference.Services;
using CrestApps.Core.AI.Clients;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Deployments;
using CrestApps.Core.AI.Handlers;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Ollama;
using CrestApps.Core.AI.Ollama.Services;
using CrestApps.Core.AI.OpenAI;
using CrestApps.Core.AI.OpenAI.Services;
using CrestApps.Core.AI.Services;
using CrestApps.Core.Templates.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace CrestApps.Core.Tests.Core.Services;

/// <summary>
/// Covers what the response cache of <see cref="NamedAICompletionClient"/> keys an answer by and how long it keeps it.
/// Every test runs the real completion client over a real in-memory distributed cache; only the provider and the cache's
/// clock are faked.
/// </summary>
public sealed class AICompletionResponseCachingTests
{
    private static readonly Dictionary<string, ChatResponse> _failedAnswers = new()
    {
        ["error"] = CreateAnswer(null, new ErrorContent("The server had an error.")),
        ["error after text"] = CreateAnswer(ChatFinishReason.Stop, new TextContent("I am"), new ErrorContent("The server had an error.")),
        ["content filter"] = CreateAnswer(ChatFinishReason.ContentFilter, new TextContent("I am")),
        ["no content"] = CreateAnswer(ChatFinishReason.Stop),
        ["blank text"] = CreateAnswer(ChatFinishReason.Stop, new TextContent(" ")),
        ["reasoning only"] = CreateAnswer(ChatFinishReason.Length, new TextReasoningContent("thinking")),
    };

    private readonly TestClock _clock = new();
    private readonly MemoryDistributedCache _cache;
    private readonly CountingChatClient _provider = new();
    private DefaultAIOptions _options = new();

    public AICompletionResponseCachingTests()
    {
        _cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions
        {
            Clock = _clock,
        }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RepeatedRequest_WithScopedToolEntriesAndNoTools_IsAnsweredFromTheCache(bool streaming)
    {
        // The orchestrator leaves the scoped entries, with their factory delegates, on the context even when the model
        // supports no tool calling and the request therefore has no tools.
        var first = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"), streaming);
        var second = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-2"), streaming);

        Assert.Equal("answer 1", first);
        Assert.Equal("answer 1", second);
        Assert.Equal(1, _provider.Calls);
    }

    [Fact]
    public async Task RequestToTheProvider_StillCarriesTheCompletionContext()
    {
        var context = CreateOrchestratedContext("session-1");

        await AskAsync(CreateDeployment(), context, streaming: true);

        // Usage tracking sits under the cache and reads the session and the profile from this context.
        Assert.Same(context, _provider.LastOptions.AdditionalProperties[AICompletionContextKeys.CompletionContext]);
    }

    [Theory]
    [InlineData(nameof(AIDeployment.ClientName))]
    [InlineData(nameof(AIDeployment.Name))]
    [InlineData(nameof(AIDeployment.ModelName))]
    [InlineData(nameof(AIDeployment.ConnectionName))]
    [InlineData(nameof(AIDeployment.ModifiedUtc))]
    public async Task SameRequest_ToAnotherOrAnEditedDeployment_IsNotAnsweredFromTheCache(string changedProperty)
    {
        var other = CreateDeployment();

        switch (changedProperty)
        {
            case nameof(AIDeployment.ClientName):
                other.ClientName = "other-provider";
                break;

            case nameof(AIDeployment.Name):
                other.Name = "other-deployment";
                break;

            case nameof(AIDeployment.ModelName):
                other.ModelName = "other-model";
                break;

            case nameof(AIDeployment.ConnectionName):
                other.ConnectionName = "other-connection";
                break;

            case nameof(AIDeployment.ModifiedUtc):
                other.ModifiedUtc = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
                break;
        }

        // Neither context names a deployment, as when both profiles use the default one and the default changes.
        var first = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"));
        var second = await AskAsync(other, CreateOrchestratedContext("session-1"));

        Assert.Equal("answer 1", first);
        Assert.Equal("answer 2", second);
    }

    [Theory]
    [InlineData("Endpoint", "https://other.example.com/")]
    [InlineData("ApiKey", "other-key")]
    [InlineData("AddedProperty", "value")]
    public async Task SameRequest_ToADeploymentEditedWithoutAModificationTime_IsNotAnsweredFromTheCache(string property, string value)
    {
        // The sample hosts save through the store, which does not set the modification time.
        var deployment = CreateDeploymentWithProperties();
        var edited = CreateDeploymentWithProperties();
        edited.Properties[property] = value;

        var first = await AskAsync(deployment, CreateOrchestratedContext("session-1"));
        var second = await AskAsync(edited, CreateOrchestratedContext("session-1"));

        Assert.Null(edited.ModifiedUtc);
        Assert.Equal("answer 1", first);
        Assert.Equal("answer 2", second);
    }

    [Fact]
    public async Task SameRequest_ToADeploymentWithAnotherCapability_IsNotAnsweredFromTheCache()
    {
        var deployment = CreateDeploymentWithProperties();
        var edited = CreateDeploymentWithProperties();
        edited.Put(new AIDeploymentMetadata
        {
            Features = [AIDeploymentFeatureNames.TextGeneration, AIDeploymentFeatureNames.Streaming],
        });

        var first = await AskAsync(deployment, CreateOrchestratedContext("session-1"));
        var second = await AskAsync(edited, CreateOrchestratedContext("session-1"));

        Assert.Equal("answer 1", first);
        Assert.Equal("answer 2", second);
    }

    [Fact]
    public async Task SameRequest_ToADeploymentReadBackFromAStore_IsAnsweredFromTheCache()
    {
        // The properties are typed objects when they are set and JSON nodes when they are read back.
        var deployment = CreateDeploymentWithProperties();
        var stored = JsonSerializer.Deserialize<AIDeployment>(JsonSerializer.Serialize(deployment));

        var first = await AskAsync(deployment, CreateOrchestratedContext("session-1"));
        var second = await AskAsync(stored, CreateOrchestratedContext("session-1"));

        Assert.Equal("answer 1", first);
        Assert.Equal("answer 1", second);
    }

    [Fact]
    public async Task SameRequest_ToAConfiguredDeployment_IsAnsweredFromTheCacheUntilItsConfigurationChanges()
    {
        var first = await AskAsync(await ReadConfiguredDeploymentAsync("https://one.example.com/"), CreateOrchestratedContext("session-1"));
        var second = await AskAsync(await ReadConfiguredDeploymentAsync("https://one.example.com/"), CreateOrchestratedContext("session-1"));
        var changed = await AskAsync(await ReadConfiguredDeploymentAsync("https://two.example.com/"), CreateOrchestratedContext("session-1"));

        Assert.Equal("answer 1", first);
        Assert.Equal("answer 1", second);
        Assert.Equal("answer 2", changed);
    }

    [Fact]
    public async Task SameRequest_AfterTheConnectionPointsToAnotherEndpoint_IsNotAnsweredFromTheCache()
    {
        // The deployment names its connection and stays the same when the connection is edited.
        _provider.Endpoint = new Uri("https://one.example.com/v1");
        var first = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"));
        var second = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"));

        _provider.Endpoint = new Uri("https://two.example.com/v1");
        var changed = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"));

        Assert.Equal("answer 1", first);
        Assert.Equal("answer 1", second);
        Assert.Equal("answer 2", changed);
    }

    [Theory]
    [InlineData(typeof(OpenAIClientProvider))]
    [InlineData(typeof(OllamaAIClientProvider))]
    [InlineData(typeof(AzureAIInferenceClientProvider))]
    public async Task ClientOfAProviderThatCaches_ReportsTheEndpointOfItsConnection(Type providerType)
    {
        // The cache key takes the endpoint from here. Without it, an edited connection would keep its old answers.
        using var services = new ServiceCollection()
            .AddCoreAIOpenAI()
            .AddCoreAIOllama()
            .AddCoreAIAzureAIInference()
            .BuildServiceProvider();

        var provider = (IAIClientProvider)ActivatorUtilities.CreateInstance(services, providerType);
        var connection = new AIProviderConnectionEntry(new Dictionary<string, object>
        {
            ["Endpoint"] = "https://one.example.com/v1",
            ["ApiKey"] = "test-key",
            ["AuthenticationType"] = "ApiKey",
        });

        using var client = await provider.GetChatClientAsync(connection, "test-model");

        Assert.Equal(new Uri("https://one.example.com/v1"), client.GetService<ChatClientMetadata>()?.ProviderUri);
    }

    public static TheoryData<string, bool> FailedAnswers()
    {
        var data = new TheoryData<string, bool>();

        foreach (var failure in _failedAnswers.Keys)
        {
            data.Add(failure, true);
            data.Add(failure, false);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(FailedAnswers))]
    public async Task FailedAnswer_IsNotServedToTheNextRequest(string failure, bool streaming)
    {
        _provider.FirstAnswer = _failedAnswers[failure];

        await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"), streaming);
        var second = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-2"), streaming);
        var third = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-3"), streaming);

        // The provider recovered, and its first usable answer is the one that is cached.
        Assert.Equal("answer 2", second);
        Assert.Equal("answer 2", third);
        Assert.Equal(2, _provider.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnswerOfAConversationTheProviderKeeps_IsNotServedToAnotherSession(bool streaming)
    {
        _provider.FirstAnswer = CreateAnswer(ChatFinishReason.Stop, new TextContent("answer of user one"));
        _provider.FirstAnswer.ConversationId = "conversation-of-user-one";

        var first = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"), streaming);
        var second = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-2"), streaming);

        Assert.Equal("answer of user one", first);
        Assert.Equal("answer 2", second);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnswerWithReasoningOrWithoutText_IsAnsweredFromTheCache(bool streaming)
    {
        _provider.FirstAnswer = CreateAnswer(ChatFinishReason.Stop, new TextReasoningContent("thinking"), new DataContent("data:image/png;base64,AAAA"));

        await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"), streaming);
        await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-2"), streaming);

        Assert.Equal(1, _provider.Calls);
    }

    [Theory]
    [InlineData(nameof(AICompletionContext.SystemMessage))]
    [InlineData(nameof(AICompletionContext.Temperature))]
    [InlineData(nameof(AICompletionContext.TopP))]
    [InlineData(nameof(AICompletionContext.FrequencyPenalty))]
    [InlineData(nameof(AICompletionContext.PresencePenalty))]
    [InlineData(nameof(AICompletionContext.MaxTokens))]
    public async Task RequestWithAnotherSetting_IsNotAnsweredFromTheCache(string changedProperty)
    {
        var other = CreateOrchestratedContext("session-1");

        switch (changedProperty)
        {
            case nameof(AICompletionContext.SystemMessage):
                other.SystemMessage = "Answer in French.";
                break;

            case nameof(AICompletionContext.Temperature):
                other.Temperature = 0.9f;
                break;

            case nameof(AICompletionContext.TopP):
                other.TopP = 0.9f;
                break;

            case nameof(AICompletionContext.FrequencyPenalty):
                other.FrequencyPenalty = 0.9f;
                break;

            case nameof(AICompletionContext.PresencePenalty):
                other.PresencePenalty = 0.9f;
                break;

            case nameof(AICompletionContext.MaxTokens):
                other.MaxTokens = 9;
                break;
        }

        var first = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"));
        var second = await AskAsync(CreateDeployment(), other);

        Assert.Equal("answer 1", first);
        Assert.Equal("answer 2", second);
    }

    [Fact]
    public async Task RequestWithAnotherMessage_IsNotAnsweredFromTheCache()
    {
        var first = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"), message: "one");
        var second = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"), message: "two");

        Assert.Equal("answer 1", first);
        Assert.Equal("answer 2", second);
    }

    [Fact]
    public async Task RequestWithAnotherModelParameter_IsNotAnsweredFromTheCache()
    {
        // A model parameter without a binder reaches the provider through the options' additional properties, next to
        // the usage tracking values the key leaves out.
        var first = await AskAsync(
            CreateDeployment(),
            CreateOrchestratedContext("session-1"),
            configure: options => (options.AdditionalProperties ??= [])["verbosity"] = "low");
        var second = await AskAsync(
            CreateDeployment(),
            CreateOrchestratedContext("session-1"),
            configure: options => (options.AdditionalProperties ??= [])["verbosity"] = "high");

        Assert.Equal("answer 1", first);
        Assert.Equal("answer 2", second);
    }

    [Fact]
    public async Task RequestWithARawRepresentationFactory_IsNeverCached()
    {
        // The key cannot see what the factory adds to the provider's request.
        static void Configure(ChatOptions options) => options.RawRepresentationFactory = _ => new object();

        var first = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"), configure: Configure);
        var second = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"), configure: Configure);

        Assert.Equal("answer 1", first);
        Assert.Equal("answer 2", second);
    }

    [Fact]
    public async Task RequestWithTools_IsNeverCached()
    {
        static void Configure(ChatOptions options) => options.Tools = [AIFunctionFactory.Create(() => "result", "tool")];

        var first = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"), configure: Configure);
        var second = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"), configure: Configure);

        Assert.Equal("answer 1", first);
        Assert.Equal("answer 2", second);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CachedAnswer_ExpiresAnHourAfterItWasGiven_AlsoWhenItIsUsed(bool streaming)
    {
        var first = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"), streaming);

        _clock.UtcNow += TimeSpan.FromMinutes(59);
        var beforeExpiration = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"), streaming);

        // Only two minutes after its last use, which a sliding expiration would still answer from the cache.
        _clock.UtcNow += TimeSpan.FromMinutes(2);
        var afterExpiration = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"), streaming);

        Assert.Equal("answer 1", first);
        Assert.Equal("answer 1", beforeExpiration);
        Assert.Equal("answer 2", afterExpiration);
    }

    [Fact]
    public async Task CachedAnswer_ExpiresAfterTheConfiguredTime()
    {
        _options.DistributedCacheExpiration = TimeSpan.FromMinutes(5);

        var first = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"));

        _clock.UtcNow += TimeSpan.FromMinutes(6);
        var second = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"));

        Assert.Equal("answer 1", first);
        Assert.Equal("answer 2", second);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VeryLongConfiguredExpiration_StillCachesTheAnswer(bool streaming)
    {
        // Resolved the way the container does it, which lowers the value to one the cache can store.
        _options = new DefaultAIOptions
        {
            DistributedCacheExpiration = TimeSpan.MaxValue,
        }.ApplySiteOverrides(null);

        var first = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"), streaming);
        var second = await AskAsync(CreateDeployment(), CreateOrchestratedContext("session-1"), streaming);

        Assert.Equal("answer 1", first);
        Assert.Equal("answer 1", second);
    }

    private static AIDeployment CreateDeployment()
    {
        return new AIDeployment
        {
            Name = "test-deployment",
            ClientName = TestProviderMarker.ClientName,
            ConnectionName = "test-connection",
            ModelName = "test-model",
            ModifiedUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
        };
    }

    private static AIDeployment CreateDeploymentWithProperties()
    {
        var deployment = CreateDeployment();
        deployment.ModifiedUtc = null;
        deployment.Properties["Endpoint"] = "https://one.example.com/";
        deployment.Properties["ApiKey"] = "test-key";
        deployment.Put(new AIDeploymentMetadata
        {
            Features = [AIDeploymentFeatureNames.TextGeneration],
        });

        return deployment;
    }

    private static async Task<AIDeployment> ReadConfiguredDeploymentAsync(string endpoint)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["CrestApps:AI:Deployments:0:ClientName"] = TestProviderMarker.ClientName,
                ["CrestApps:AI:Deployments:0:Name"] = "configured-deployment",
                ["CrestApps:AI:Deployments:0:Purpose"] = "Chat",
                ["CrestApps:AI:Deployments:0:Endpoint"] = endpoint,
            })
            .Build();

        var aiOptions = new AIOptions();
        aiOptions.AddDeploymentProvider(TestProviderMarker.ClientName);

        var source = new ConfigurationAIDeploymentSource(
            configuration,
            TimeProvider.System,
            Options.Create(aiOptions),
            Options.Create(new AIDeploymentCatalogOptions()),
            Options.Create(new AIProviderConnectionCatalogOptions()),
            NullLogger<ConfigurationAIDeploymentSource>.Instance);

        return Assert.Single(await source.GetEntriesAsync([], TestContext.Current.CancellationToken));
    }

    private static ChatResponse CreateAnswer(ChatFinishReason? finishReason, params AIContent[] contents)
    {
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            FinishReason = finishReason,
        };
    }

    private static AICompletionContext CreateOrchestratedContext(string sessionId)
    {
        var context = new AICompletionContext
        {
            SystemMessage = "Answer in English.",
            ToolNames = ["tool"],
        };

        context.AdditionalProperties[AICompletionContextKeys.Session] = new AIChatSession
        {
            SessionId = sessionId,
        };
        context.AdditionalProperties[FunctionInvocationAICompletionServiceHandler.ScopedEntriesKey] = new List<ToolRegistryEntry>
        {
            new()
            {
                Id = "tool",
                Name = "tool",
                CreateAsync = _ => ValueTask.FromResult<AITool>(AIFunctionFactory.Create(() => "result", "tool")),
            },
        };

        return context;
    }

    private async Task<string> AskAsync(
        AIDeployment deployment,
        AICompletionContext context,
        bool streaming = true,
        string message = "hello",
        Action<ChatOptions> configure = null)
    {
        var clientFactory = new Mock<IAIClientFactory>(MockBehavior.Strict);
        clientFactory
            .Setup(factory => factory.CreateChatClientAsync(deployment))
            .ReturnsAsync(_provider);

        var deploymentManager = new Mock<IAIDeploymentManager>(MockBehavior.Strict);
        deploymentManager
            .Setup(manager => manager.ResolveSlotAsync(
                AIDeploymentSlotNames.Chat,
                It.IsAny<string>(),
                TestProviderMarker.ClientName,
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(deployment);

        IAICompletionServiceHandler[] handlers = configure is null
            ? []
            : [new ConfigureOptionsHandler(configure)];

        using var services = new ServiceCollection().BuildServiceProvider();

        var client = new ProviderAICompletionClient<TestProviderMarker>(
            clientFactory.Object,
            NullLoggerFactory.Instance,
            _cache,
            services,
            handlers,
            _options,
            Mock.Of<ITemplateService>(),
            deploymentManager.Object);

        ChatMessage[] messages = [new(ChatRole.User, message)];

        if (!streaming)
        {
            var response = await client.CompleteAsync(messages, context, TestContext.Current.CancellationToken);

            return response?.Text;
        }

        var updates = new List<ChatResponseUpdate>();

        await foreach (var update in client.CompleteStreamingAsync(messages, context, TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        return updates.ToChatResponse().Text;
    }

    private sealed class CountingChatClient : IChatClient
    {
        public int Calls { get; private set; }

        public ChatOptions LastOptions { get; private set; }

        public ChatResponse FirstAnswer { get; set; }

        public Uri Endpoint { get; set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions options = null,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            LastOptions = options;

            if (Calls == 1 && FirstAnswer is not null)
            {
                return Task.FromResult(FirstAnswer);
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, $"answer {Calls}")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls++;
            LastOptions = options;

            await Task.Yield();

            if (Calls == 1 && FirstAnswer is not null)
            {
                foreach (var update in FirstAnswer.ToChatResponseUpdates())
                {
                    yield return update;
                }

                yield break;
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, "answer ");
            yield return new ChatResponseUpdate(ChatRole.Assistant, $"{Calls}");
        }

        public object GetService(Type serviceType, object serviceKey = null)
        {
            if (serviceKey is null && serviceType == typeof(ChatClientMetadata) && Endpoint is not null)
            {
                return new ChatClientMetadata(TestProviderMarker.ClientName, Endpoint);
            }

            return serviceKey is null && serviceType.IsInstanceOfType(this)
                ? this
                : null;
        }

        public void Dispose()
        {
        }
    }

    private sealed class TestClock : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class ConfigureOptionsHandler : IAICompletionServiceHandler
    {
        private readonly Action<ChatOptions> _configure;

        public ConfigureOptionsHandler(Action<ChatOptions> configure)
        {
            _configure = configure;
        }

        public Task ConfigureAsync(CompletionServiceConfigureContext context, CancellationToken cancellationToken = default)
        {
            _configure(context.ChatOptions);

            return Task.CompletedTask;
        }
    }

    private sealed class TestProviderMarker : IAIClientMarker
    {
        public static string ClientName => "test-provider";
    }
}
