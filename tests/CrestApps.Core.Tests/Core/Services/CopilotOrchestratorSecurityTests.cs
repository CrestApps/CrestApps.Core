using System.Security.Claims;
using System.Text.Json;
using CrestApps.Core.AI.Copilot;
using CrestApps.Core.AI.Copilot.Handlers;
using CrestApps.Core.AI.Copilot.Models;
using CrestApps.Core.AI.Copilot.Services;
using CrestApps.Core.AI.Models;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using GitHub.Copilot;
using GitHub.Copilot.Rpc;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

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

    [Fact]
    public async Task PermissionRequestHandler_LogsEachDeniedRequest_WithItsKindAndToolName()
    {
#pragma warning disable GHCP001
        var logger = new Mock<ILogger>();
        var handler = CopilotOrchestrator.CreatePermissionRequestHandler(allowAll: false, ["search_docs"], logger.Object);
        var request = CustomTool("Search_Docs");

        await handler(CustomTool("search_docs"), new PermissionInvocation());
        await handler(request, new PermissionInvocation());

        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state.ToString().Contains("Search_Docs") && state.ToString().Contains(request.Kind)),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception, string>>()),
            Times.Once);
#pragma warning restore GHCP001
    }

    [Fact]
    public async Task SessionConfig_ApprovesCallsOfTheToolsTheOrchestratorHandsOver()
    {
#pragma warning disable GHCP001
        AIFunction[] tools =
        [
            AIFunctionFactory.Create(() => "ok", "search_docs"),
            AIFunctionFactory.Create(() => "ok", "send_email"),
        ];

        var sessionConfig = CopilotOrchestrator.CreateSessionConfig(tools, new CopilotSessionMetadata(), logger: null);

        Assert.Equal(["search_docs", "send_email"], sessionConfig.Tools.Select(tool => tool.Name));
        Assert.Equal(new ToolSet().AddCustom("*"), sessionConfig.AvailableTools);
        Assert.Equal(PermissionDecision.ApproveOnce().Kind, (await sessionConfig.OnPermissionRequest(CustomTool("send_email"), new PermissionInvocation())).Kind);
        Assert.Equal(PermissionDecision.UserNotAvailable().Kind, (await sessionConfig.OnPermissionRequest(CustomTool("delete_files"), new PermissionInvocation())).Kind);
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
    public async Task IsolateFromHost_LoadsNothingFromTheHostDiskOrTheOrganization()
    {
        var directory = CopilotOrchestrator.CreateSessionDirectory();

        try
        {
            Assert.True(Directory.Exists(directory));
            Assert.Empty(Directory.EnumerateFileSystemEntries(directory));

            var other = CopilotOrchestrator.CreateSessionDirectory();
            CopilotOrchestrator.DeleteSessionDirectory(other, logger: null);
            Assert.NotEqual(directory, other, StringComparer.OrdinalIgnoreCase);

            var clientOptions = new CopilotClientOptions();
            var sessionConfig = CopilotOrchestrator.CreateSessionConfig([], new CopilotSessionMetadata(), logger: null);

            CopilotOrchestrator.IsolateFromHost(clientOptions, sessionConfig, directory);

            // The SDK's mode for servers: no ambient CLI behavior, nothing installed, every tool opted into.
            Assert.Equal(CopilotClientMode.Empty, clientOptions.Mode);
            Assert.Equal(directory, clientOptions.BaseDirectory);
            Assert.Equal(directory, sessionConfig.WorkingDirectory);

            Assert.True(sessionConfig.SkipCustomInstructions);
            Assert.True(sessionConfig.CustomAgentsLocalOnly);
            Assert.False(sessionConfig.EnableConfigDiscovery);
            Assert.False(sessionConfig.EnableFileHooks);
            Assert.False(sessionConfig.EnableOnDemandInstructionDiscovery);
            Assert.False(sessionConfig.EnableSkills);
            Assert.False(sessionConfig.EnableHostGitOperations);
            Assert.False(sessionConfig.EnableSessionStore);
            Assert.NotNull(sessionConfig.AvailableTools);

            // The client accepts the options: the empty mode requires a base directory.
            await using var client = new CopilotClient(clientOptions);
        }
        finally
        {
            CopilotOrchestrator.DeleteSessionDirectory(directory, logger: null);
        }

        Assert.False(Directory.Exists(directory));
    }

    [Theory]
    [InlineData(CopilotAuthenticationType.GitHubOAuth)]
    [InlineData(CopilotAuthenticationType.ApiKey)]
    public async Task ClientOptions_WithoutAUserToken_NeverBorrowTheServerLogin(CopilotAuthenticationType authenticationType)
    {
        // No profile credential and no signed-in user: the session must fail rather than fall back to the GitHub login
        // of the account the site runs as (stored Copilot tokens or the gh CLI).
        var clientOptions = await CreateOrchestrator().BuildClientOptionsAsync(
            new OrchestrationContext(),
            metadata: null,
            new CopilotOptions { AuthenticationType = authenticationType });

        Assert.Null(clientOptions.GitHubToken);
        Assert.False(clientOptions.UseLoggedInUser);
    }

    [Fact]
    public async Task ClientOptions_WithTheUsersToken_UseOnlyThatToken()
    {
        var dataProtectionProvider = new EphemeralDataProtectionProvider();
        var credentialStore = new Mock<ICopilotCredentialStore>();

        credentialStore
            .Setup(store => store.GetProtectedCredentialAsync("user-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CopilotProtectedCredential
            {
                ProtectedAccessToken = dataProtectionProvider.CreateProtector("CrestApps.Core.AI.Copilot.GitHubTokens").Protect("user-token"),
            });

        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user-1")], "test")),
        };
        var services = new ServiceCollection()
            .AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = httpContext })
            .BuildServiceProvider();

        var clientOptions = await CreateOrchestrator(credentialStore.Object, dataProtectionProvider).BuildClientOptionsAsync(
            new OrchestrationContext { ServiceProvider = services },
            metadata: null,
            new CopilotOptions { AuthenticationType = CopilotAuthenticationType.GitHubOAuth });

        Assert.Equal("user-token", clientOptions.GitHubToken);
        Assert.False(clientOptions.UseLoggedInUser);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClientOptions_InTheScopeOfAnotherPrincipal_NeverUseTheHttpUsersToken(bool serviceIdentity)
    {
        // The HTTP user has a stored token, but the run acts as a service identity or as a visitor, which its tools run
        // as too. The run must not sign in to GitHub as the HTTP user.
        var dataProtectionProvider = new EphemeralDataProtectionProvider();
        var credentialStore = CreateCredentialStore(dataProtectionProvider, ("user-1", "user-token"));
        var services = CreateServicesWithHttpUser(out var userAccessor);
        var principal = serviceIdentity
            ? new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "service-1")], "service"))
            : null;

        using var scope = userAccessor.BeginScope(principal);

        var clientOptions = await CreateOrchestrator(credentialStore.Object, dataProtectionProvider).BuildClientOptionsAsync(
            new OrchestrationContext { ServiceProvider = services },
            metadata: null,
            new CopilotOptions { AuthenticationType = CopilotAuthenticationType.GitHubOAuth });

        Assert.Null(clientOptions.GitHubToken);
        Assert.False(clientOptions.UseLoggedInUser);
    }

    [Fact]
    public async Task ClientOptions_InTheScopeOfAnotherUser_UseThatUsersToken()
    {
        var dataProtectionProvider = new EphemeralDataProtectionProvider();
        var credentialStore = CreateCredentialStore(dataProtectionProvider, ("user-1", "user-token"), ("user-2", "other-token"));
        var services = CreateServicesWithHttpUser(out var userAccessor);

        using var scope = userAccessor.BeginScope(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user-2")], "test")));

        var clientOptions = await CreateOrchestrator(credentialStore.Object, dataProtectionProvider).BuildClientOptionsAsync(
            new OrchestrationContext { ServiceProvider = services },
            metadata: null,
            new CopilotOptions { AuthenticationType = CopilotAuthenticationType.GitHubOAuth });

        Assert.Equal("other-token", clientOptions.GitHubToken);
    }

    [Fact]
    public async Task ClientOptions_OutsideAScope_UseTheHttpUsersTokenThroughTheUserAccessor()
    {
        var dataProtectionProvider = new EphemeralDataProtectionProvider();
        var credentialStore = CreateCredentialStore(dataProtectionProvider, ("user-1", "user-token"));
        var services = CreateServicesWithHttpUser(out _);

        var clientOptions = await CreateOrchestrator(credentialStore.Object, dataProtectionProvider).BuildClientOptionsAsync(
            new OrchestrationContext { ServiceProvider = services },
            metadata: null,
            new CopilotOptions { AuthenticationType = CopilotAuthenticationType.GitHubOAuth });

        Assert.Equal("user-token", clientOptions.GitHubToken);
    }

    [Fact]
    public void CreateSessionDirectory_IsAPrivateFolderOfItsOwnDirectlyUnderTheTempFolder()
    {
        var directory = CopilotOrchestrator.CreateSessionDirectory();

        try
        {
            // No shared parent folder that another local account could create first or read.
            Assert.Equal(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())),
                Path.TrimEndingDirectorySeparator(Directory.GetParent(directory).FullName),
                StringComparer.OrdinalIgnoreCase);
            Assert.StartsWith("crestapps-copilot-", Path.GetFileName(directory), StringComparison.Ordinal);

            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));
            }
        }
        finally
        {
            CopilotOrchestrator.DeleteSessionDirectory(directory, logger: null);
        }

        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public async Task ModelListingClientOptions_KeepTheClientFromTheHost()
    {
        var directory = CopilotOrchestrator.CreateSessionDirectory();

        try
        {
            var clientOptions = GitHubOAuthService.CreateModelListingClientOptions("user-token", directory, logger: null);

            Assert.Equal("user-token", clientOptions.GitHubToken);
            Assert.False(clientOptions.UseLoggedInUser);
            Assert.Equal(CopilotClientMode.Empty, clientOptions.Mode);
            Assert.Equal(directory, clientOptions.BaseDirectory);

            if (!string.Equals(Environment.GetEnvironmentVariable("COPILOT_SDK_DEFAULT_CONNECTION"), "inprocess", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Equal(directory, clientOptions.WorkingDirectory);
            }

            // The client accepts the options: the empty mode requires a base directory.
            await using var client = new CopilotClient(clientOptions);
        }
        finally
        {
            CopilotOrchestrator.DeleteSessionDirectory(directory, logger: null);
        }
    }

    private static Mock<ICopilotCredentialStore> CreateCredentialStore(EphemeralDataProtectionProvider dataProtectionProvider, params (string UserId, string Token)[] credentials)
    {
        var protector = dataProtectionProvider.CreateProtector("CrestApps.Core.AI.Copilot.GitHubTokens");
        var credentialStore = new Mock<ICopilotCredentialStore>();

        foreach (var (userId, token) in credentials)
        {
            credentialStore
                .Setup(store => store.GetProtectedCredentialAsync(userId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CopilotProtectedCredential { ProtectedAccessToken = protector.Protect(token) });
        }

        return credentialStore;
    }

    private static ServiceProvider CreateServicesWithHttpUser(out IUserAccessor userAccessor)
    {
        var httpContextAccessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user-1")], "test")),
            },
        };

        userAccessor = new UserAccessor(httpContextAccessor);

        return new ServiceCollection()
            .AddSingleton<IHttpContextAccessor>(httpContextAccessor)
            .AddSingleton(userAccessor)
            .BuildServiceProvider();
    }

    private static CopilotOrchestrator CreateOrchestrator(ICopilotCredentialStore credentialStore = null, IDataProtectionProvider dataProtectionProvider = null)
    {
        return new CopilotOrchestrator(
            toolRegistry: null,
            toolMaterializer: null,
            oauthService: null,
            credentialStore,
            Mock.Of<IOptionsMonitor<CopilotOptions>>(),
            dataProtectionProvider,
            NullLogger<CopilotOrchestrator>.Instance);
    }

    [Fact]
    public void SessionMetadata_IgnoresAnAllowAllStoredByAnEarlierVersion()
    {
        // Earlier versions allowed all by default and stored "IsAllowAll": true on every profile. That value must not
        // carry over: an administrator turns allow-all on again.
        var profile = JsonSerializer.Deserialize<AIProfile>("""{"Properties":{"CopilotSessionMetadata":{"CopilotModel":"gpt-5","IsAllowAll":true}}}""");

        Assert.True(profile.TryGet<CopilotSessionMetadata>(out var metadata));
        Assert.Equal("gpt-5", metadata.CopilotModel);
        Assert.False(metadata.IsAllowAll);
    }

    [Fact]
    public void SessionMetadata_KeepsAnAllowAllSavedByThisVersion()
    {
        var profile = new AIProfile();

        profile.Put(new CopilotSessionMetadata { CopilotModel = "gpt-5", IsAllowAll = true });

        var json = JsonSerializer.Serialize(profile);
        var stored = JsonSerializer.Deserialize<AIProfile>(json);

        Assert.DoesNotContain("\"IsAllowAll\"", json, StringComparison.Ordinal);
        Assert.Contains("\"AllowAllPermissions\":true", json, StringComparison.Ordinal);
        Assert.True(stored.TryGet<CopilotSessionMetadata>(out var metadata));
        Assert.True(metadata.IsAllowAll);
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
