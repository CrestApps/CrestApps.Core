using System.Text.Json;
using CrestApps.Core.AI.Copilot.Handlers;
using CrestApps.Core.AI.Copilot.Models;
using CrestApps.Core.AI.Copilot.Services;
using CrestApps.Core.AI.Models;
using GitHub.Copilot;
using GitHub.Copilot.Rpc;

namespace CrestApps.Core.Tests.Core.Services;

/// <summary>
/// Keeps a Copilot session to the tools the orchestrator hands over, and keeps the approval of every permission request
/// to what an administrator configures.
/// </summary>
public sealed class CopilotOrchestratorSecurityTests
{
    [Fact]
    public void RestrictToProvidedTools_AllowsOnlyTheToolsTheOrchestratorGives()
    {
        var sessionConfig = new SessionConfig();

        CopilotOrchestrator.RestrictToProvidedTools(sessionConfig);

        Assert.Equal(new ToolSet().AddCustom("*"), sessionConfig.AvailableTools);
        Assert.Equal(new ToolSet().AddBuiltIn("*").AddMcp("*"), sessionConfig.ExcludedTools);
    }

    [Fact]
    public async Task PermissionRequestHandler_DeniesByDefault()
    {
#pragma warning disable GHCP001
        var handler = CopilotOrchestrator.CreatePermissionRequestHandler();

        var decision = await handler(new PermissionRequest(), new PermissionInvocation());

        Assert.Equal(PermissionDecision.UserNotAvailable().Kind, decision.Kind);
#pragma warning restore GHCP001
    }

    [Fact]
    public async Task PermissionRequestHandler_ApprovesACallOfAHandedOverTool()
    {
#pragma warning disable GHCP001
        var handler = CopilotOrchestrator.CreatePermissionRequestHandler(allowAll: false, ["search_docs"]);

        var decision = await handler(
            new PermissionRequestCustomTool { ToolName = "search_docs", ToolDescription = "Searches the docs.", ToolCallId = "call-1" },
            new PermissionInvocation());

        Assert.Equal(PermissionDecision.ApproveOnce().Kind, decision.Kind);
#pragma warning restore GHCP001
    }

    [Fact]
    public async Task PermissionRequestHandler_DeniesEverythingElse()
    {
#pragma warning disable GHCP001
        var handler = CopilotOrchestrator.CreatePermissionRequestHandler(allowAll: false, ["search_docs"]);
        PermissionRequest[] requests =
        [
            CustomTool("other_tool"),
            CustomTool("SEARCH_DOCS"),
            new PermissionRequestShell
            {
                CanOfferSessionApproval = true,
                Commands = [],
                FullCommandText = "rm -rf /",
                HasWriteFileRedirection = false,
                Intention = "Delete files",
                PossiblePaths = [],
                PossibleUrls = [],
            },
            new PermissionRequestWrite
            {
                CanOfferSessionApproval = true,
                Diff = "+secret",
                FileName = "web.config",
                Intention = "Edit a file",
            },
            new PermissionRequestUrl { Intention = "Fetch a page", Url = "https://example.com" },
        ];

        foreach (var request in requests)
        {
            var decision = await handler(request, new PermissionInvocation());

            Assert.Equal(PermissionDecision.UserNotAvailable().Kind, decision.Kind);
        }
#pragma warning restore GHCP001
    }

    private static PermissionRequestCustomTool CustomTool(string name)
    {
        return new PermissionRequestCustomTool { ToolName = name, ToolDescription = "A tool." };
    }

    [Fact]
    public void SessionMetadata_DoesNotAllowAllByDefault()
    {
        Assert.False(new CopilotSessionMetadata().IsAllowAll);
    }

    [Fact]
    public async Task InteractionSettings_IgnoreAnAllowAllTheClientSends()
    {
        var interaction = new ChatInteraction();
        var handler = new CopilotChatInteractionSettingsHandler();

        using var settings = JsonDocument.Parse("""{"orchestratorName":"copilot","copilotModel":"gpt-5","isAllowAll":true}""");

        await handler.UpdatingAsync(interaction, settings.RootElement, TestContext.Current.CancellationToken);

        Assert.True(interaction.TryGet<CopilotSessionMetadata>(out var metadata));
        Assert.Equal("gpt-5", metadata.CopilotModel);
        Assert.False(metadata.IsAllowAll);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task OrchestrationContext_HonorsAllowAllOnlyForAProfile(bool isProfile, bool expected)
    {
        ExtensibleEntity resource = isProfile
            ? new AIProfile()
            : new ChatInteraction();

        // An interaction saved before allow-all was refused for interactions may still carry it.
        resource.Put(new CopilotSessionMetadata { IsAllowAll = true });

        var context = new OrchestrationContext();

        await new CopilotOrchestrationContextHandler().BuildingAsync(
            new OrchestrationContextBuildingContext(resource, context),
            TestContext.Current.CancellationToken);

        var metadata = Assert.IsType<CopilotSessionMetadata>(context.Properties[nameof(CopilotSessionMetadata)]);

        Assert.Equal(expected, metadata.IsAllowAll);
    }
}
