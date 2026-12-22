using CrestApps.Core.AI;
using CrestApps.Core.AI.Documents.Handlers;
using CrestApps.Core.AI.Documents.Pdf;
using CrestApps.Core.AI.Documents.Pdf.Services;
using CrestApps.Core.AI.Documents.Presentations;
using CrestApps.Core.AI.Documents.Services;
using CrestApps.Core.AI.Documents.Word;
using CrestApps.Core.AI.Documents.Word.Services;
using CrestApps.Core.AI.Ingestion;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Profiles;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Templates.Services;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace CrestApps.Core.Tests.Tooling;

/// <summary>
/// The built-in agents that work on a conversation's documents are open to everyone who can use the chat, and the
/// system prompt sends work to one of them only when the caller gets it.
/// </summary>
public sealed class DocumentAgentAccessTests
{
    public static TheoryData<string> AgentNames =>
    [
        TabularDataAgentProvider.AgentName,
        PresentationAgentProvider.AgentName,
        WordAgentProvider.AgentName,
        PdfAgentProvider.AgentName,
    ];

    /// <summary>
    /// The agent carries an explicit rule the access gate accepts for a visitor, so no permission nobody can grant is
    /// asked for.
    /// </summary>
    /// <param name="agentName">The name of the agent.</param>
    [Theory]
    [MemberData(nameof(AgentNames))]
    public async Task ABuiltInAgent_IsOfferedToAVisitor(string agentName)
    {
        var agent = await CreateAgentAsync(agentName);

        await using var services = CreateServices(agent, closedTools: []);

        Assert.True(agent.TryGet<AIAgentAccessMetadata>(out var access));
        Assert.Equal(AIToolCallers.Anyone, access.Callers);
        Assert.True(await services.IsAIAgentOfferedAsync(agent, TestContext.Current.CancellationToken));

        var entries = await new AgentToolRegistryProvider(services.GetRequiredService<IAIProfileManager>(), services)
            .GetToolsAsync(new AICompletionContext(), TestContext.Current.CancellationToken);

        Assert.Equal([agentName], entries.Select(entry => entry.Name));
    }

    /// <summary>
    /// An open agent opens none of its tools: one the caller may not use is refused at its own call, and an agent whose
    /// tools are all withheld is not offered.
    /// </summary>
    /// <param name="agentName">The name of the agent.</param>
    [Theory]
    [MemberData(nameof(AgentNames))]
    public async Task AnOpenAgent_OpensNoneOfItsTools(string agentName)
    {
        var agent = await CreateAgentAsync(agentName);

        Assert.True(agent.TryGet<FunctionInvocationMetadata>(out var functions));

        var closedTool = functions.Names[0];

        await using var oneClosed = CreateServices(agent, closedTools: [closedTool]);
        await using var allClosed = CreateServices(agent, closedTools: functions.Names);

        var gate = oneClosed.GetRequiredService<IAIToolAccessGate>();

        Assert.True(oneClosed.GetRequiredService<IOptions<AIToolDefinitionOptions>>().Value.TryGetTool(closedTool, out var definition));

        var decision = await gate.CanCallAsync(
            AIToolAccessSubject.ForDefinition(definition),
            AIToolCaller.Visitor,
            new AIFunctionArguments { Services = oneClosed },
            TestContext.Current.CancellationToken);

        Assert.True(await oneClosed.IsAIAgentOfferedAsync(agent, TestContext.Current.CancellationToken));
        Assert.False(decision.IsAllowed);
        Assert.False(await allClosed.IsAIAgentOfferedAsync(agent, TestContext.Current.CancellationToken));
    }

    [Theory]
    [MemberData(nameof(AgentNames))]
    public async Task ThePrompt_SendsWorkToTheAgent_WhenAVisitorGetsIt(string agentName)
    {
        var agent = await CreateAgentAsync(agentName);

        await using var services = CreateServices(agent, closedTools: []);

        Assert.Contains($"[delegate to {agentName}]", await BuildPromptAsync(agentName, services), StringComparison.Ordinal);
    }

    /// <summary>
    /// A saved profile that replaces the built-in agent decides with its own rule.
    /// </summary>
    /// <param name="agentName">The name of the agent.</param>
    [Theory]
    [MemberData(nameof(AgentNames))]
    public async Task ThePrompt_DoesNotNameTheAgent_WhenItsRuleRefusesTheCaller(string agentName)
    {
        var agent = await CreateAgentAsync(agentName);

        agent.Put(new AIAgentAccessMetadata { Callers = AIToolCallers.SignedInUsers });

        await using var services = CreateServices(agent, closedTools: []);

        Assert.DoesNotContain(agentName, await BuildPromptAsync(agentName, services), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(AgentNames))]
    public async Task ThePrompt_DoesNotNameTheAgent_WhenNoneOfItsToolsIsOfferedToTheCaller(string agentName)
    {
        var agent = await CreateAgentAsync(agentName);

        Assert.True(agent.TryGet<FunctionInvocationMetadata>(out var functions));

        await using var services = CreateServices(agent, closedTools: functions.Names);

        Assert.DoesNotContain(agentName, await BuildPromptAsync(agentName, services), StringComparison.Ordinal);
    }

    /// <summary>
    /// Without the tabular agent, the files stay in the prompt with the other documents, so the model still knows them.
    /// </summary>
    [Fact]
    public async Task WithoutTheTabularAgent_TabularFilesAreListedWithTheOtherDocuments()
    {
        var agent = await CreateAgentAsync(TabularDataAgentProvider.AgentName);

        agent.Put(new AIAgentAccessMetadata { Callers = AIToolCallers.SignedInUsers });

        await using var services = CreateServices(agent, closedTools: []);

        Assert.Contains("[document survey.csv]", await BuildPromptAsync(TabularDataAgentProvider.AgentName, services), StringComparison.Ordinal);
    }

    [Fact]
    public async Task InsideAnAgent_NoAgentIsOffered()
    {
        var agent = await CreateAgentAsync(WordAgentProvider.AgentName);

        await using var services = CreateServices(agent, closedTools: []);

        var context = new OrchestrationContext
        {
            CompletionContext = new AICompletionContext(),
            ServiceProvider = services,
        };

        using var scope = AIInvocationScope.Begin();

        Assert.True(await context.OffersAgentToCallerAsync(WordAgentProvider.AgentName, TestContext.Current.CancellationToken));

        scope.Context.AgentInvocationDepth = 1;

        Assert.False(await context.OffersAgentToCallerAsync(WordAgentProvider.AgentName, TestContext.Current.CancellationToken));
    }

    private static async Task<AIProfile> CreateAgentAsync(string agentName)
    {
        var templates = Mock.Of<ITemplateService>();

        IAIProfileProvider provider = agentName switch
        {
            TabularDataAgentProvider.AgentName => new TabularDataAgentProvider(templates),
            PresentationAgentProvider.AgentName => new PresentationAgentProvider(templates, Options.Create(new PresentationAgentOptions())),
            WordAgentProvider.AgentName => new WordAgentProvider(templates, Options.Create(new WordAgentOptions())),
            _ => new PdfAgentProvider(templates, Options.Create(new PdfAgentOptions())),
        };

        return Assert.Single(await provider.GetProfilesAsync(AIProfileType.Agent, TestContext.Current.CancellationToken));
    }

    /// <summary>
    /// Creates the services of a visitor's request: the real gate, the agent, and its tools, open to anyone except the
    /// ones given.
    /// </summary>
    private static ServiceProvider CreateServices(AIProfile agent, string[] closedTools)
    {
        var manager = new Mock<IAIProfileManager>();

        manager
            .Setup(service => service.GetAsync(AIProfileType.Agent, It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<IEnumerable<AIProfile>>([agent]));

        var services = new ServiceCollection();

        services.AddLogging();
        services.AddAuthorizationCore();
        services.AddScoped<IAIToolAccessGate, DefaultAIToolAccessGate>();
        services.AddSingleton(TestAccessSubjects.Caller(null));
        services.AddSingleton(manager.Object);
        services.Configure<AIToolDefinitionOptions>(options =>
        {
            foreach (var name in agent.TryGet<FunctionInvocationMetadata>(out var functions) ? functions.Names : [])
            {
                options.SetTool(name, new AIToolDefinitionEntry(typeof(object))
                {
                    Name = name,
                    Kind = AIToolKind.Read,
                    AccessRule = closedTools.Contains(name)
                        ? AIToolAccessRule.ForPermission(new RolesAuthorizationRequirement(["Administrator"]))
                        : AIToolAccessRule.AnonymousSafe,
                });
            }
        });

        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Runs the handler that writes the agent's section for a chat with a file the agent works on.
    /// </summary>
    private static async Task<string> BuildPromptAsync(string agentName, IServiceProvider services)
    {
        var templates = CreateTemplates();
        var documentOptions = new ChatDocumentsOptions();

        documentOptions.Add(new ExtractorExtension(".csv", embeddable: false, isTabular: true));

        var presentationOptions = new PresentationWorkspaceOptions();

        presentationOptions.AddExtension(".pptx");

        (IOrchestrationContextBuilderHandler Handler, string FileName) target = agentName switch
        {
            TabularDataAgentProvider.AgentName => (new DocumentOrchestrationHandler(
                Options.Create(new AIToolDefinitionOptions()),
                Options.Create(documentOptions),
                templates,
                NullLogger<DocumentOrchestrationHandler>.Instance), "survey.csv"),
            PresentationAgentProvider.AgentName => (new PresentationDocumentOrchestrationHandler(
                templates,
                Options.Create(presentationOptions),
                Options.Create(new PresentationAgentOptions())), "deck.pptx"),
            WordAgentProvider.AgentName => (new WordDocumentOrchestrationHandler(templates, Options.Create(new WordAgentOptions())), "letter.docx"),
            _ => (new PdfDocumentOrchestrationHandler(templates, workspaceStore: null, services), "report.pdf"),
        };

        var interaction = new ChatInteraction
        {
            ItemId = "interaction-1",
            Documents = [new ChatDocumentInfo { DocumentId = "document-1", FileName = target.FileName }],
        };
        var context = new OrchestrationContext
        {
            CompletionContext = new AICompletionContext(),
            ServiceProvider = services,
        };

        await target.Handler.BuiltAsync(new OrchestrationContextBuiltContext(interaction, context), TestContext.Current.CancellationToken);

        return context.SystemMessageBuilder.ToString();
    }

    /// <summary>
    /// Creates templates that write what the real ones write from: the agent the arguments name, when there is a file for
    /// it, and the other documents.
    /// </summary>
    private static ITemplateService CreateTemplates()
    {
        var templates = new Mock<ITemplateService>();

        templates
            .Setup(service => service.RenderAsync(It.IsAny<string>(), It.IsAny<IDictionary<string, object>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, IDictionary<string, object> arguments, CancellationToken _) =>
            {
                if (id != AITemplateIds.DocumentAvailability)
                {
                    return $"[delegate to {arguments.Single(argument => argument.Key.EndsWith("AgentName", StringComparison.Ordinal)).Value}]";
                }

                var tabular = (IEnumerable<ChatDocumentInfo>)arguments["tabularUserSuppliedDocuments"];
                var others = (IEnumerable<ChatDocumentInfo>)arguments["userSuppliedDocuments"];
                var section = tabular.Any()
                    ? $"[delegate to {arguments["tabularAgentName"]}]"
                    : string.Empty;

                return section + string.Concat(others.Select(document => $"[document {document.FileName}]"));
            });

        return templates.Object;
    }
}
