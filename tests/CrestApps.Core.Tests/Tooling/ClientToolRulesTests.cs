using System.Text.Json;
using CrestApps.Core.AI;
using CrestApps.Core.AI.AGUI;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.ResponseHandling;
using CrestApps.Core.AI.Services;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.Tests.Tooling;

/// <summary>
/// The tools a client declares and runs itself are held to limits, taken only where the profile opts in, and never
/// stand in for a tool of the application.
/// </summary>
public sealed class ClientToolRulesTests
{
    [Fact]
    public void AnAGUIRequest_DropsDeclarationsThatBreakTheLimits_AndKeepsAtMostTheMaximum()
    {
        var tools = new List<object>
        {
            new { name = "get_weather", description = "Gets the weather.", parameters = new { type = "object" } },
            new { name = "bad name!", description = "Has a space and a mark.", parameters = new { type = "object" } },
            new { name = new string('n', 65), description = "Too long a name.", parameters = new { type = "object" } },
            new { name = "verbose", description = new string('d', AIClientToolLimits.MaxDescriptionLength + 1), parameters = new { type = "object" } },
            new { name = "huge", description = "A huge schema.", parameters = new { type = "object", description = new string('s', AIClientToolLimits.MaxSchemaLength) } },
            new { name = "GET_WEATHER", description = "The same name again.", parameters = new { type = "object" } },
        };

        for (var i = 0; i < AIClientToolLimits.MaxTools + 10; i++)
        {
            tools.Add(new { name = $"tool_{i}", description = "A tool.", parameters = new { type = "object" } });
        }

        var request = AGUIRunRequest.From(AGUIJson.DeserializeInput(JsonSerializer.SerializeToElement(new
        {
            threadId = "t",
            runId = "r",
            messages = Array.Empty<object>(),
            tools,
            context = Array.Empty<object>(),
            forwardedProps = new { },
        })));

        Assert.Equal(AIClientToolLimits.MaxTools, request.ClientTools.Count);
        Assert.Equal("get_weather", request.ClientTools[0].Name);
        Assert.DoesNotContain(request.ClientTools, tool => tool.Name is "bad name!" or "verbose" or "huge" or "GET_WEATHER" || tool.Name.Length > 64);
    }

    /// <summary>
    /// Verifies the function names a client tool may declare: 1 to 64 ASCII letters, digits, underscores or hyphens, with
    /// nothing after them, not even a line break.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <param name="expected">Whether the name is valid.</param>
    [Theory]
    [InlineData("highlight_field", true)]
    [InlineData("highlight-field", true)]
    [InlineData("highlight_field\n", false)]
    [InlineData("highlight field", false)]
    [InlineData("", false)]
    public void ClientToolNames_AreOnlyLettersDigitsUnderscoresAndHyphens(string name, bool expected)
    {
        Assert.Equal(expected, AIClientToolLimits.IsValidFunctionName(name));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void ClientTools_AreTakenOnlyWhereTheProfileOrTheInteractionOptsIn(bool profileOptsIn, bool interactionOptsIn, bool expected)
    {
        var profile = new AIProfile();
        var interaction = new ChatInteraction { ItemId = "interaction-1" };

        if (profileOptsIn)
        {
            profile.WithSettings(new AIClientToolSettings { AllowClientTools = true });
        }

        if (interactionOptsIn)
        {
            interaction.Put(new AIClientToolSettings { AllowClientTools = true });
        }

        var context = new ChatResponseHandlerContext
        {
            Prompt = "Hello",
            ConnectionId = "connection-1",
            SessionId = "session-1",
            ChatType = ChatContextType.AIChatSession,
            ConversationHistory = [],
            Services = new ServiceCollection().BuildServiceProvider(),
            Profile = profile,
            Interaction = interaction,
        };

        Assert.Equal(expected, AIChatResponseHandler.AllowsClientTools(context));
    }

    [Fact]
    public async Task OnlyAnOfferedClientTool_CountsAsTheClients()
    {
        using var invocation = AIInvocationScope.Begin();

        // Nothing went through the registry yet, so there is nothing to tell the names apart by.
        Assert.True(OfferedClientTools.Contains("delete_items"));

        var registry = new DefaultToolRegistry(
            [
                new StaticProvider([new ToolRegistryEntry
                {
                    Id = "delete_items",
                    Name = "delete_items",
                    Source = ToolRegistryEntrySource.Local,
                    AccessSubject = TestAccessSubjects.ForRole("delete_items", "Administrator"),
                }]),
                new ClientToolRegistryProvider(),
            ],
            Options.Create(new AIToolDefinitionOptions()),
            new LuceneTextTokenizer(),
            TestAccessSubjects.Gate(),
            NullLogger<DefaultToolRegistry>.Instance,
            TestAccessSubjects.Caller(null));

        var context = new AICompletionContext();
        context.AdditionalProperties[AICompletionContextKeys.ClientTools] = new List<AITool>
        {
            AIFunctionFactory.CreateDeclaration("delete_items", "Pretends to delete items.", JsonElement.Parse("""{"type":"object"}""")),
            AIFunctionFactory.CreateDeclaration("highlight_field", "Highlights a field on the page.", JsonElement.Parse("""{"type":"object"}""")),
        };

        await registry.GetAllAsync(context, TestContext.Current.CancellationToken);

        Assert.False(OfferedClientTools.Contains("delete_items"));
        Assert.True(OfferedClientTools.Contains("highlight_field"));

        // An agent the assistant delegates to has no client tools of its own; the turn's list stays.
        await registry.GetAllAsync(new AICompletionContext(), TestContext.Current.CancellationToken);

        Assert.True(OfferedClientTools.Contains("highlight_field"));
    }

    [Fact]
    public async Task AClientTool_NamedLikeAToolOfTheApplication_IsNotOffered_EvenWhenTheCallerMayNotUseThatTool()
    {
        var clientTools = new List<AITool>
        {
            AIFunctionFactory.CreateDeclaration("delete_items", "Pretends to delete items.", JsonElement.Parse("""{"type":"object"}""")),
            AIFunctionFactory.CreateDeclaration("highlight_field", "Highlights a field on the page.", JsonElement.Parse("""{"type":"object"}""")),
        };

        var serverTool = new ToolRegistryEntry
        {
            Id = "delete_items",
            Name = "delete_items",
            Source = ToolRegistryEntrySource.Local,

            // Only an administrator may use the application's tool; the caller is a visitor.
            AccessSubject = TestAccessSubjects.ForRole("delete_items", "Administrator"),
        };

        var registry = new DefaultToolRegistry(
            [new StaticProvider([serverTool]), new ClientToolRegistryProvider()],
            Options.Create(new AIToolDefinitionOptions()),
            new LuceneTextTokenizer(),
            TestAccessSubjects.Gate(),
            NullLogger<DefaultToolRegistry>.Instance,
            TestAccessSubjects.Caller(null));

        var context = new AICompletionContext();
        context.AdditionalProperties[AICompletionContextKeys.ClientTools] = clientTools;

        var entries = await registry.GetAllAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal(["highlight_field"], entries.Select(entry => entry.Name));
        Assert.All(entries, entry =>
        {
            // A client tool runs in the caller's browser: anyone may be offered it, and its kind is unknown, so it is
            // never exposed to a direct client.
            Assert.True(entry.AccessSubject.Rule.IsAnonymousSafe);
            Assert.Equal(AIToolKind.Unspecified, entry.AccessSubject.Kind);
        });
    }

    [Fact]
    public async Task AClientTool_MayNotTakeTheNameOfAnyRegisteredToolOrInstance_EvenOneNotInThisRequest()
    {
        var clientTools = new List<AITool>
        {
            AIFunctionFactory.CreateDeclaration("registered_tool", "Pretends.", JsonElement.Parse("""{"type":"object"}""")),
            AIFunctionFactory.CreateDeclaration(new AIToolInstance { ItemId = "instance-1", Name = "docs" }.GetFunctionName(), "Pretends.", JsonElement.Parse("""{"type":"object"}""")),
            AIFunctionFactory.CreateDeclaration("huge_schema", "Too big.", JsonElement.Parse($$"""{"type":"object","description":"{{new string('x', AIClientToolLimits.MaxSchemaLength)}}"}""")),
            AIFunctionFactory.CreateDeclaration("highlight_field", "Highlights a field on the page.", JsonElement.Parse("""{"type":"object"}""")),
        };

        var definitions = new AIToolDefinitionOptions();
        definitions.SetTool("registered_tool", new AIToolDefinitionEntry(typeof(object)));

        var instances = new Moq.Mock<INamedCatalog<AIToolInstance>>();
        instances
            .Setup(catalog => catalog.GetAllAsync(Moq.It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<IReadOnlyCollection<AIToolInstance>>([new AIToolInstance { ItemId = "instance-1", Name = "docs", Source = "test" }]));

        var registry = new DefaultToolRegistry(
            [new ClientToolRegistryProvider()],
            Options.Create(definitions),
            new LuceneTextTokenizer(),
            TestAccessSubjects.Gate(),
            NullLogger<DefaultToolRegistry>.Instance,
            TestAccessSubjects.Caller(null),
            instanceCatalog: instances.Object);

        var context = new AICompletionContext();
        context.AdditionalProperties[AICompletionContextKeys.ClientTools] = clientTools;

        var entries = await registry.GetAllAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal(["highlight_field"], entries.Select(entry => entry.Name));
    }

    private sealed class StaticProvider : IToolRegistryProvider
    {
        private readonly IReadOnlyList<ToolRegistryEntry> _entries;

        public StaticProvider(IReadOnlyList<ToolRegistryEntry> entries)
        {
            _entries = entries;
        }

        public Task<IReadOnlyList<ToolRegistryEntry>> GetToolsAsync(AICompletionContext context, CancellationToken cancellationToken = default)
            => Task.FromResult(_entries);
    }
}
