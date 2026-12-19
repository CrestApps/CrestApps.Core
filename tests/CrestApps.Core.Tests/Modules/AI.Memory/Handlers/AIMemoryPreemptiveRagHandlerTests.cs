using System.Security.Claims;
using CrestApps.Core.AI.Handlers;
using CrestApps.Core.AI.Memory;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tools;
using CrestApps.Core.Templates.Models;
using CrestApps.Core.Templates.Services;
using CrestApps.Core.Tests.Support;
using CrestApps.Core.Tests.Tooling;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

#pragma warning disable MEAI001
namespace CrestApps.Core.Tests.Modules.AI.Memory.Handlers;

public sealed class AIMemoryPreemptiveRagHandlerTests
{
    [Fact]
    public async Task CanHandleAsync_AuthenticatedProfileWithMemoryEnabled_ReturnsTrue()
    {
        var handler = CreateHandler();
        var profile = new AIProfile();
        profile.Alter<MemoryMetadata>(settings => settings.EnableUserMemory = true);

        var canHandle = await handler.CanHandleAsync(new OrchestrationContextBuiltContext(profile, new OrchestrationContext()));

        Assert.True(canHandle);
    }

    [Fact]
    public async Task CanHandleAsync_PreemptiveMemoryRetrievalDisabled_ReturnsFalse()
    {
        var handler = CreateHandler(enablePreemptiveMemoryRetrieval: false);
        var profile = new AIProfile();
        profile.Alter<MemoryMetadata>(settings => settings.EnableUserMemory = true);

        var canHandle = await handler.CanHandleAsync(new OrchestrationContextBuiltContext(profile, new OrchestrationContext()));

        Assert.False(canHandle);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleAsync_RelevantMemoriesFound_AppendsMemoryContext(bool searchToolOffered)
    {
        using var services = TestToolOffers.CreateServices(searchToolOffered, SearchUserMemoriesTool.TheName);

        var handler = CreateHandler(
        [
            new AIMemorySearchResult
            {
                MemoryId = "memory-1",
                Name = "preferred_name",
                Description = "The user's preferred name.",
                Content = "Mike",
                UpdatedUtc = new DateTime(2026, 3, 21, 0, 0, 0, DateTimeKind.Utc),
                Score = 0.98f,
            },
        ],
        services: services);

        var context = new OrchestrationContext
        {
            DisableTools = false,
            CompletionContext = new AICompletionContext(),
        };

        await handler.HandleAsync(new PreemptiveRagContext(context, new AIProfile(), ["What is my preferred name?"]));

        var systemMessage = context.SystemMessageBuilder.ToString();
        Assert.Contains("[Retrieved User Memory]", systemMessage);

        // The search tool is named only to a caller it is offered to.
        if (searchToolOffered)
        {
            Assert.Contains(SearchUserMemoriesTool.TheName, systemMessage);
        }
        else
        {
            Assert.DoesNotContain(SearchUserMemoriesTool.TheName, systemMessage);
        }

        Assert.Contains("Memory: preferred_name", systemMessage);
        Assert.Contains("Description: The user's preferred name.", systemMessage);
        Assert.Contains("Content: Mike", systemMessage);
    }

    private static AIMemoryPreemptiveRagHandler CreateHandler(
        IEnumerable<AIMemorySearchResult> results = null,
        string userId = "user-1",
        bool enableChatInteractionMemory = true,
        bool enablePreemptiveMemoryRetrieval = true,
        IServiceProvider services = null)
    {
        var memorySearchService = new Mock<IAIMemorySearchService>();
        memorySearchService
            .Setup(service => service.SearchAsync(
                "user-1",
                It.IsAny<IEnumerable<string>>(),
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(results ?? []);

        var httpContextAccessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = string.IsNullOrEmpty(userId)
                    ? new ClaimsPrincipal(new ClaimsIdentity())
                    : new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.NameIdentifier, userId),
                    ], "TestAuth")),
            },
        };

        return new AIMemoryPreemptiveRagHandler(
                    memorySearchService.Object,
                    new FakeAITemplateService(),
                    new TestOptionsMonitor<GeneralAIOptions>
                    {
                        CurrentValue = new GeneralAIOptions
                        {
                            EnablePreemptiveMemoryRetrieval = enablePreemptiveMemoryRetrieval,
                        },
                    },
                    new TestOptionsMonitor<ChatInteractionMemoryOptions>
                    {
                        CurrentValue = new ChatInteractionMemoryOptions
                        {
                            EnableUserMemory = enableChatInteractionMemory,
                        },
                    },
                    httpContextAccessor,
                    services ?? new ServiceCollection().BuildServiceProvider(),
                    NullLogger<AIMemoryPreemptiveRagHandler>.Instance);
    }

    private sealed class FakeAITemplateService : ITemplateService
    {
        public Task<IReadOnlyList<Template>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<Template>>([]);

        public Task<Template> GetAsync(string id, CancellationToken cancellationToken = default)
            => Task.FromResult<Template>(null);

        public Task<string> RenderAsync(string id, IDictionary<string, object> arguments = null, CancellationToken cancellationToken = default)
        {
            if (id == MemoryConstants.TemplateIds.MemoryContextHeader)
            {
                var results = arguments["results"] as IEnumerable<object>;
                var lines = new List<string>
                {
                    "[Retrieved User Memory]",
                };

                if (arguments.TryGetValue("searchToolName", out var toolName))
                {
                    lines.Add(toolName?.ToString());
                }

                foreach (IDictionary<string, object> result in results)
                {
                    lines.Add($"Memory: {result["Name"]}");
                    lines.Add($"Description: {result["Description"]}");
                    lines.Add($"Content: {result["Content"]}");
                }

                return Task.FromResult(string.Join(Environment.NewLine, lines));
            }

            return Task.FromResult(string.Empty);
        }

        public Task<string> MergeAsync(IEnumerable<string> ids, IDictionary<string, object> arguments = null, string separator = null, CancellationToken cancellationToken = default)
            => Task.FromResult(string.Empty);
    }
}
