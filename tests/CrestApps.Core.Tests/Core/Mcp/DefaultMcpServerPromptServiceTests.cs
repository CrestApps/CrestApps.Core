using System.Text.Json;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Mcp.Services;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Services;
using CrestApps.Core.Tests.Tooling;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Moq;

namespace CrestApps.Core.Tests.Core.Mcp;

public sealed class DefaultMcpServerPromptServiceTests
{
    [Fact]
    public async Task ListAsync_MergesPromptsInPrecedenceOrderAndRemovesDuplicateNames()
    {
        var catalogPrompts = new[]
        {
            CreateCatalogPrompt("catalog"),
            CreateCatalogPrompt("duplicate"),
        };
        var providerPrompts = new[]
        {
            CreateServerPrompt("duplicate"),
            CreateServerPrompt("provider"),
        };
        var sdkPrompts = new[]
        {
            CreateServerPrompt("provider"),
            CreateServerPrompt("sdk"),
        };

        var service = CreateService(catalogPrompts, providerPrompts, sdkPrompts);

        var prompts = await service.ListAsync();

        Assert.Equal(
            ["catalog", "duplicate", "provider", "sdk"],
            prompts.Select(prompt => prompt.Name));
    }

    [Fact]
    public async Task ListAsync_TreatsPromptNamesAsCaseSensitive()
    {
        var service = CreateService(
            [CreateCatalogPrompt("prompt")],
            [CreateServerPrompt("Prompt")],
            []);

        var prompts = await service.ListAsync();

        Assert.Equal(["prompt", "Prompt"], prompts.Select(prompt => prompt.Name));
    }

    [Fact]
    public async Task GetAsync_CatalogPrompt_ReturnsMessagesWithArgumentSubstitutionAndRoles()
    {
        var prompt = CreateCatalogPrompt("catalog");
        prompt.Messages =
        [
            new McpPromptMessage { Role = "user", Content = "Summarize {{topic}}" },
            new McpPromptMessage { Role = "Assistant", Content = "Sure, about {{topic}}." },
        ];

        var service = CreateService([prompt], [], []);

        var result = await service.GetAsync(CreateRequest("catalog", new Dictionary<string, JsonElement>
        {
            ["topic"] = JsonSerializer.SerializeToElement("cats"),
        }), TestContext.Current.CancellationToken);

        Assert.Equal(2, result.Messages.Count);

        Assert.Equal(Role.User, result.Messages[0].Role);
        Assert.Equal("Summarize cats", Assert.IsType<TextContentBlock>(result.Messages[0].Content).Text);

        Assert.Equal(Role.Assistant, result.Messages[1].Role);
        Assert.Equal("Sure, about cats.", Assert.IsType<TextContentBlock>(result.Messages[1].Content).Text);
    }

    [Fact]
    public async Task GetAsync_CatalogPrompt_LeavesUnmatchedPlaceholdersAndDefaultsUnknownRoleToUser()
    {
        var prompt = CreateCatalogPrompt("catalog");
        prompt.Messages =
        [
            new McpPromptMessage { Role = "system", Content = "Hello {{missing}}" },
        ];

        var service = CreateService([prompt], [], []);

        var result = await service.GetAsync(CreateRequest("catalog", arguments: null), TestContext.Current.CancellationToken);

        var message = Assert.Single(result.Messages);
        Assert.Equal(Role.User, message.Role);
        Assert.Equal("Hello {{missing}}", Assert.IsType<TextContentBlock>(message.Content).Text);
    }

    [Fact]
    public async Task GetAsync_CatalogPrompt_WithoutMessages_ReturnsEmptyMessages()
    {
        var prompt = CreateCatalogPrompt("catalog");
        prompt.Messages = [];

        var service = CreateService([prompt], [], []);

        var result = await service.GetAsync(CreateRequest("catalog", arguments: null), TestContext.Current.CancellationToken);

        Assert.Empty(result.Messages);
    }

    private static RequestContext<GetPromptRequestParams> CreateRequest(
        string name,
        IDictionary<string, JsonElement> arguments)
    {
        var server = new Mock<McpServer>().Object;

        return new RequestContext<GetPromptRequestParams>(
            server,
            new JsonRpcRequest { Method = "prompts/get" },
            new GetPromptRequestParams
            {
                Name = name,
                Arguments = arguments,
            });
    }

    [Fact]
    public async Task NothingIsExposed_UntilTheSettingsExposeIt()
    {
        var service = CreateService([CreateCatalogPrompt("catalog")], [CreateServerPrompt("provider")], [CreateServerPrompt("sdk")], McpExposureTestServices.Create(_ => { }));

        Assert.Empty(await service.ListAsync());

        var refused = await Assert.ThrowsAsync<McpException>(async () =>
            await service.GetAsync(CreateRequest("catalog", arguments: null), TestContext.Current.CancellationToken));

        Assert.Equal("Prompt 'catalog' not found.", refused.Message);
    }

    [Fact]
    public async Task TheSettings_ExposeOnlyTheNamedPrompts()
    {
        var service = CreateService(
            [CreateCatalogPrompt("catalog"), CreateCatalogPrompt("hidden")],
            [CreateServerPrompt("provider")],
            [],
            McpExposureTestServices.Create(options => options.Prompts = ["catalog", "PROVIDER"], signedIn: true));

        Assert.Equal(["catalog", "provider"], (await service.ListAsync()).Select(prompt => prompt.Name));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACatalogPrompt_IsListedAndGottenOnlyForTheCallersItsRuleLetsIn(bool signedIn)
    {
        var prompt = CreateCatalogPrompt("catalog");
        prompt.Put(new McpCapabilityAccessMetadata { Callers = AIToolCallers.SignedInUsers });

        var service = CreateService([prompt], [CreateServerPrompt("catalog")], [], McpExposureTestServices.Create(signedIn: signedIn));

        Assert.Equal(signedIn, (await service.ListAsync()).Any(listed => listed.Name == "catalog"));

        if (signedIn)
        {
            Assert.NotNull(await service.GetAsync(CreateRequest("catalog", arguments: null), TestContext.Current.CancellationToken));
        }
        else
        {
            // A provider prompt of the same name never stands in for the catalog prompt the caller may not use.
            await Assert.ThrowsAsync<McpException>(async () =>
                await service.GetAsync(CreateRequest("catalog", arguments: null), TestContext.Current.CancellationToken));
        }
    }

    /// <summary>
    /// Verifies that a prompt registered in code (by a provider or the MCP C# SDK), which carries no rule of its own, is
    /// listed and gotten only for an authenticated client, a person or a service identity (an API-key client mapped to
    /// one): a visitor neither sees it nor gets it by guessing its name.
    /// </summary>
    [Theory]
    [InlineData("visitor")]
    [InlineData("user")]
    [InlineData("service")]
    public async Task APromptRegisteredInCode_IsListedAndGottenOnlyForAnAuthenticatedClient(string caller)
    {
        var signedIn = caller != "visitor";
        var service = CreateService([], [CreateServerPrompt("provider")], [CreateServerPrompt("sdk")], McpExposureTestServices.Create(McpExposureTestServices.Principal(caller)));

        var listed = (await service.ListAsync()).Select(prompt => prompt.Name).ToArray();

        Assert.Equal(signedIn ? ["provider", "sdk"] : [], listed);

        foreach (var name in new[] { "provider", "sdk" })
        {
            if (signedIn)
            {
                Assert.NotNull(await service.GetAsync(CreateRequest(name, arguments: null), TestContext.Current.CancellationToken));
            }
            else
            {
                var refused = await Assert.ThrowsAsync<McpException>(async () =>
                    await service.GetAsync(CreateRequest(name, arguments: null), TestContext.Current.CancellationToken));

                Assert.Equal($"Prompt '{name}' not found.", refused.Message);
            }
        }
    }

    /// <summary>
    /// Verifies that one listing records the prompts it left out in one entry, not one entry per prompt, so a client that
    /// lists often does not multiply the audit trail.
    /// </summary>
    [Fact]
    public async Task AListing_RecordsThePromptsItLeftOut_InOneEntry()
    {
        var sink = new RecordingAIToolAuditSink();
        var service = CreateService([], [CreateServerPrompt("provider")], [CreateServerPrompt("sdk")], McpExposureTestServices.Create(McpExposureTestServices.Principal("visitor"), auditSink: sink));

        Assert.Empty(await service.ListAsync());

        var record = Assert.Single(sink.Records);
        Assert.Equal(AIToolAuditOutcome.NotOffered, record.Outcome);
        Assert.Equal(["provider", "sdk"], record.DeniedTools.Order(StringComparer.Ordinal));
        Assert.Equal(AIToolCallPath.Mcp, record.Path);
    }

    [Fact]
    public async Task ACatalogPromptWithoutRules_NeedsItsDefaultPermission()
    {
        var prompt = CreateCatalogPrompt("catalog");
        prompt.Remove<McpCapabilityAccessMetadata>();

        var service = CreateService([prompt], [], [], McpExposureTestServices.Create(signedIn: true));

        Assert.Empty(await service.ListAsync());
    }

    private static DefaultMcpServerPromptService CreateService(
        IReadOnlyCollection<McpPrompt> catalogPrompts,
        IReadOnlyList<McpServerPrompt> providerPrompts,
        IReadOnlyList<McpServerPrompt> sdkPrompts,
        IServiceProvider services = null)
    {
        var catalog = new Mock<INamedCatalog<McpPrompt>>();
        catalog
            .Setup(instance => instance.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(catalogPrompts);

        var provider = new Mock<IMcpPromptProvider>();
        provider
            .Setup(instance => instance.GetPromptsAsync())
            .ReturnsAsync(providerPrompts);

        // Unless a test says otherwise, the client is signed in: prompts registered in code are never offered to a visitor.
        return new DefaultMcpServerPromptService(catalog.Object, [provider.Object], sdkPrompts, services ?? McpExposureTestServices.Create(signedIn: true));
    }

    private static McpPrompt CreateCatalogPrompt(string name)
    {
        var prompt = new McpPrompt
        {
            ItemId = name,
            Name = name,
            Prompt = new Prompt
            {
                Name = name,
            },
        };

        // Unless a test says otherwise, anyone may use the prompt, so the tests are about the merge and the settings.
        prompt.Put(new McpCapabilityAccessMetadata { Callers = AIToolCallers.Anyone });

        return prompt;
    }

    private static McpServerPrompt CreateServerPrompt(string name)
    {
        return McpServerPrompt.Create(
            (Func<string>)(() => string.Empty),
            new McpServerPromptCreateOptions
            {
                Name = name,
            });
    }
}
