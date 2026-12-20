using System.Security.AccessControl;
using System.Security.Claims;
using System.Security.Principal;
using System.Text.Json;
using CrestApps.Core.AI.Copilot;
using CrestApps.Core.AI.Copilot.Handlers;
using CrestApps.Core.AI.Copilot.Models;
using CrestApps.Core.AI.Copilot.Services;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Tooling;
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
            Assert.True(sessionConfig.SkipEmbeddingRetrieval);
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
            Assert.Equal(directory, clientOptions.WorkingDirectory);
            Assert.NotNull(Assert.IsType<StdioRuntimeConnection>(clientOptions.Connection).Environment);

            // The client accepts the options: the empty mode requires a base directory.
            await using var client = new CopilotClient(clientOptions);
        }
        finally
        {
            CopilotOrchestrator.DeleteSessionDirectory(directory, logger: null);
        }
    }

    [Fact]
    public async Task ClientOptions_ForAServiceRunBuiltFromAUser_NeverUseThatUsersToken()
    {
        // A service identity that wraps a signed-in administrator keeps the administrator's identities and claims, but
        // the run is not that person and must not sign in to GitHub with the administrator's token.
        var dataProtectionProvider = new EphemeralDataProtectionProvider();
        var credentialStore = CreateCredentialStore(dataProtectionProvider, ("user-1", "user-token"));
        var services = CreateServicesWithHttpUser(out var userAccessor);
        var administrator = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user-1")], "test"));

        using var scope = userAccessor.BeginScope(AIServiceIdentity.EnsureServicePrincipal(administrator, "Workflow"));

        var clientOptions = await CreateOrchestrator(credentialStore.Object, dataProtectionProvider).BuildClientOptionsAsync(
            new OrchestrationContext { ServiceProvider = services },
            metadata: null,
            new CopilotOptions { AuthenticationType = CopilotAuthenticationType.GitHubOAuth });

        Assert.Null(clientOptions.GitHubToken);
        Assert.False(clientOptions.UseLoggedInUser);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteStreaming_InGitHubOAuthModeWithoutAToken_RefusesTheRun(bool serviceRun)
    {
        // No profile token and no token of a person the run acts as: the run is refused, so the runtime never starts and
        // cannot fall back to a token in the server's environment.
        var dataProtectionProvider = new EphemeralDataProtectionProvider();
        var credentialStore = CreateCredentialStore(dataProtectionProvider, ("user-1", "user-token"));
        var services = CreateServicesWithHttpUser(out var userAccessor);
        var principal = serviceRun
            ? AIServiceIdentity.EnsureServicePrincipal(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user-1")], "test")), "Workflow")
            : null;

        using var scope = userAccessor.BeginScope(principal);

        var updates = await RunAsync(CreateOrchestrator(credentialStore.Object, dataProtectionProvider, ConfiguredGitHubOAuth()), services);

        var update = Assert.Single(updates);
        Assert.Contains("not signed in to GitHub", update.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteStreaming_WhenTheCredentialStoreFails_RepliesWithAnErrorInsteadOfThrowing()
    {
        var credentialStore = new Mock<ICopilotCredentialStore>();

        credentialStore
            .Setup(store => store.GetProtectedCredentialAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The store is down."));

        var services = CreateServicesWithHttpUser(out _);

        var updates = await RunAsync(CreateOrchestrator(credentialStore.Object, new EphemeralDataProtectionProvider(), ConfiguredGitHubOAuth()), services);

        var update = Assert.Single(updates);
        Assert.False(string.IsNullOrWhiteSpace(update.Text));
        Assert.DoesNotContain("The store is down.", update.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IsolateClientFromHost_StartsTheRuntimeOverStdioWithAnAllowListedEnvironment()
    {
        var directory = CopilotOrchestrator.CreateSessionDirectory();

        try
        {
            var clientOptions = new CopilotClientOptions { GitHubToken = "user-token" };

            CopilotOrchestrator.IsolateClientFromHost(clientOptions, directory);

            // An explicit child-process connection: the COPILOT_SDK_DEFAULT_CONNECTION variable cannot switch the runtime
            // to the in-process transport, which shares one runtime, COPILOT_HOME and token across users.
            var connection = Assert.IsType<StdioRuntimeConnection>(clientOptions.Connection);
            Assert.Null(clientOptions.Environment);
            Assert.Equal(directory, clientOptions.WorkingDirectory);

            // The runtime gets the allow-listed variables only, never the server's GitHub tokens or other secrets.
            Assert.NotNull(connection.Environment);
            Assert.Equal(directory, connection.Environment["HOME"]);
            Assert.DoesNotContain(connection.Environment.Keys, key => key.Contains("TOKEN", StringComparison.OrdinalIgnoreCase));

            if (OperatingSystem.IsWindows())
            {
                Assert.Equal(directory, connection.Environment["USERPROFILE"]);
            }

            // The client accepts the options.
            await using var client = new CopilotClient(clientOptions);
        }
        finally
        {
            CopilotOrchestrator.DeleteSessionDirectory(directory, logger: null);
        }
    }

    [Fact]
    public void CreateRuntimeEnvironment_KeepsOnlyTheAllowListedVariables()
    {
        var host = new Dictionary<string, string>
        {
            ["PATH"] = "/usr/bin",
            ["SystemRoot"] = @"C:\Windows",
            ["TEMP"] = "/tmp",
            ["LANG"] = "en_US.UTF-8",
            ["LC_ALL"] = "en_US.UTF-8",
            ["HTTPS_PROXY"] = "http://proxy:8080",
            ["HOME"] = "/home/site",
            ["USERPROFILE"] = @"C:\Users\site",
            ["GITHUB_TOKEN"] = "server-token-1",
            ["GH_TOKEN"] = "server-token-2",
            ["COPILOT_GITHUB_TOKEN"] = "server-token-3",
            ["NODE_OPTIONS"] = "--require /evil.js",
            ["ConnectionStrings__Default"] = "Server=db;Password=secret",
            ["AZURE_CLIENT_SECRET"] = "secret",
        };

        var environment = CopilotOrchestrator.CreateRuntimeEnvironment("/sessions/one", name => host.GetValueOrDefault(name));

        Assert.Equal("/usr/bin", environment["PATH"]);
        Assert.Equal(@"C:\Windows", environment["SystemRoot"]);
        Assert.Equal("en_US.UTF-8", environment["LANG"]);
        Assert.Equal("en_US.UTF-8", environment["LC_ALL"]);
        Assert.Equal("http://proxy:8080", environment["HTTPS_PROXY"]);
        Assert.Equal("/sessions/one", environment["HOME"]);
        Assert.Equal("/sessions/one", environment["USERPROFILE"]);

        foreach (var name in new[] { "GITHUB_TOKEN", "GH_TOKEN", "COPILOT_GITHUB_TOKEN", "NODE_OPTIONS", "ConnectionStrings__Default", "AZURE_CLIENT_SECRET" })
        {
            Assert.False(environment.ContainsKey(name), name);
        }

        Assert.DoesNotContain(environment.Values, value => value.Contains("secret", StringComparison.OrdinalIgnoreCase) || value.Contains("server-token", StringComparison.Ordinal));
    }

    [Fact]
    public void CreateRuntimeEnvironment_PointsTheTemporaryFoldersAtTheSessionFolder()
    {
        // What the runtime writes to its temporary folder is deleted with the session's folder.
        var host = new Dictionary<string, string>
        {
            ["TEMP"] = @"C:\Users\site\AppData\Local\Temp",
            ["TMP"] = @"C:\Users\site\AppData\Local\Temp",
            ["TMPDIR"] = "/tmp",
        };

        var environment = CopilotOrchestrator.CreateRuntimeEnvironment("/sessions/one", name => host.GetValueOrDefault(name));

        Assert.Equal("/sessions/one", environment["TEMP"]);
        Assert.Equal("/sessions/one", environment["TMP"]);
        Assert.Equal("/sessions/one", environment["TMPDIR"]);
    }

    [Fact]
    public void CreateRuntimeEnvironment_LeavesOutGhHostAndUnknownLocaleVariables()
    {
        // The GitHub sign-in is made against github.com, so a gh CLI host must not receive its tokens. Only the standard
        // locale categories pass, not any LC_ variable a client may set (for example over SSH with AcceptEnv LC_*).
        var host = new Dictionary<string, string>
        {
            ["GH_HOST"] = "github.example.com",
            ["LC_ALL"] = "en_US.UTF-8",
            ["LC_TIME"] = "en_GB.UTF-8",
            ["LC_SECRET"] = "secret",
            ["LC_TERMINAL"] = "iTerm2",
            ["HOMEDRIVE"] = "C:",
            ["HOMEPATH"] = @"\Users\site",
        };

        var environment = CopilotOrchestrator.CreateRuntimeEnvironment("/sessions/one", name => host.GetValueOrDefault(name));

        Assert.Equal("en_US.UTF-8", environment["LC_ALL"]);
        Assert.Equal("en_GB.UTF-8", environment["LC_TIME"]);

        foreach (var name in new[] { "GH_HOST", "LC_SECRET", "LC_TERMINAL", "HOMEDRIVE", "HOMEPATH" })
        {
            Assert.False(environment.ContainsKey(name), name);
        }
    }

    [Fact]
    public void CreateRuntimeEnvironment_KeepsTheTimeZoneLanguageSystemCertificatesAndWindowsFolders()
    {
        var host = new Dictionary<string, string>
        {
            ["TZ"] = "America/Los_Angeles",
            ["LANGUAGE"] = "en_US:en",
            ["NODE_USE_SYSTEM_CA"] = "1",
            ["ProgramData"] = @"C:\ProgramData",
            ["ProgramFiles"] = @"C:\Program Files",
            ["ProgramFiles(x86)"] = @"C:\Program Files (x86)",
            ["CommonProgramFiles"] = @"C:\Program Files\Common Files",
            ["PROCESSOR_ARCHITECTURE"] = "AMD64",
            ["NUMBER_OF_PROCESSORS"] = "8",
            ["USERNAME"] = "site",
            ["COMPUTERNAME"] = "WEB01",
        };

        var environment = CopilotOrchestrator.CreateRuntimeEnvironment("/sessions/one", name => host.GetValueOrDefault(name));

        foreach (var (name, value) in host)
        {
            Assert.Equal(value, environment.GetValueOrDefault(name));
        }
    }

    [Fact]
    public async Task RunCopilotSession_DeletesTheSessionFolderWhenTheRunIsCancelled()
    {
        var clientOptions = new CopilotClientOptions { GitHubToken = "user-token" };
        var sessionConfig = CopilotOrchestrator.CreateSessionConfig([], new CopilotSessionMetadata(), logger: null);

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateOrchestrator().RunCopilotSessionAsync(
            clientOptions,
            sessionConfig,
            new OrchestrationContext { UserMessage = "hello" },
            allowAll: false,
            cancellation.Token));

        Assert.False(string.IsNullOrEmpty(sessionConfig.WorkingDirectory));
        Assert.False(Directory.Exists(sessionConfig.WorkingDirectory));
    }

    [Fact]
    public void CreateSessionDirectory_OnWindows_GrantsAccessOnlyToTheCurrentUserWithoutInheritance()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The access list of a folder is a Windows feature.");

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = CopilotOrchestrator.CreateSessionDirectory();

        try
        {
            var security = new DirectoryInfo(directory).GetAccessControl();
            var rules = security
                .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .ToList();

            using var identity = WindowsIdentity.GetCurrent();

            // The folder is created with its own access list in one step, under a name with 128 random bits.
            var name = Path.GetFileName(directory);
            Assert.StartsWith("crestapps-copilot-", name, StringComparison.Ordinal);
            Assert.Matches("^[0-9a-f]{32}$", name["crestapps-copilot-".Length..]);

            // Nothing comes from the temporary folder's access list: only the account the site runs as may open it.
            Assert.True(security.AreAccessRulesProtected);
            var rule = Assert.Single(rules);
            Assert.False(rule.IsInherited);
            Assert.Equal(identity.User, rule.IdentityReference);
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
            Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights & FileSystemRights.FullControl);
        }
        finally
        {
            CopilotOrchestrator.DeleteSessionDirectory(directory, logger: null);
        }

        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public async Task ExecuteStreaming_InGitHubOAuthModeWithoutAToken_RefusesBeforeLoadingAnyTool()
    {
        // A refused run reads no tool registry, so it creates no tool and names no MCP server.
        var toolRegistry = new Mock<IToolRegistry>(MockBehavior.Strict);
        var toolMaterializer = new Mock<IToolMaterializer>(MockBehavior.Strict);
        var services = CreateServicesWithHttpUser(out _);
        var orchestrator = new CopilotOrchestrator(
            toolRegistry.Object,
            toolMaterializer.Object,
            oauthService: null,
            new Mock<ICopilotCredentialStore>().Object,
            ConfiguredGitHubOAuth(),
            new EphemeralDataProtectionProvider(),
            NullLogger<CopilotOrchestrator>.Instance);
        var context = new OrchestrationContext
        {
            UserMessage = "hello",
            CompletionContext = new AICompletionContext { McpConnectionIds = ["mcp-1"] },
            ServiceProvider = services,
        };

        var updates = new List<ChatResponseUpdate>();

        await foreach (var update in orchestrator.ExecuteStreamingAsync(context, TestContext.Current.CancellationToken))
        {
            updates.Add(update);
        }

        Assert.Contains("not signed in to GitHub", Assert.Single(updates).Text, StringComparison.Ordinal);
        toolRegistry.VerifyNoOtherCalls();
        toolMaterializer.VerifyNoOtherCalls();
        Assert.Null(context.CompletionContext.ToolNames);
    }

    [Fact]
    public async Task ExecuteStreaming_InGitHubOAuthModeWithoutAToken_MarksTheRefusalAsAnError()
    {
        // A workflow or another run without a person can tell the refusal from an answer of the model.
        var services = CreateServicesWithHttpUser(out _);

        var updates = await RunAsync(CreateOrchestrator(new Mock<ICopilotCredentialStore>().Object, new EphemeralDataProtectionProvider(), ConfiguredGitHubOAuth()), services);

        var update = Assert.Single(updates);
        var error = Assert.Single(update.Contents.OfType<ErrorContent>());
        Assert.Equal("MissingGitHubToken", error.ErrorCode);
        Assert.Contains("not signed in to GitHub", update.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunCopilotSession_DeletesTheSessionFolderWhenTheSessionFails()
    {
        var clientOptions = new CopilotClientOptions { GitHubToken = "user-token" };
        var sessionConfig = CopilotOrchestrator.CreateSessionConfig([], new CopilotSessionMetadata(), logger: null);

        // The SDK refuses this configuration before it starts the runtime.
#pragma warning disable GHCP001
        sessionConfig.GitHubToken = "session-token";
        sessionConfig.GitHubTokenProvider = _ => Task.FromResult<GitHubTokenProviderResult>(null);
#pragma warning restore GHCP001

        await Assert.ThrowsAsync<ArgumentException>(() => CreateOrchestrator().RunCopilotSessionAsync(
            clientOptions,
            sessionConfig,
            new OrchestrationContext { UserMessage = "hello" },
            allowAll: false,
            TestContext.Current.CancellationToken));

        Assert.False(string.IsNullOrEmpty(sessionConfig.WorkingDirectory));
        Assert.False(Directory.Exists(sessionConfig.WorkingDirectory));
    }

    private static IOptionsMonitor<CopilotOptions> ConfiguredGitHubOAuth()
    {
        return Mock.Of<IOptionsMonitor<CopilotOptions>>(monitor => monitor.CurrentValue == new CopilotOptions
        {
            AuthenticationType = CopilotAuthenticationType.GitHubOAuth,
            ClientId = "client-id",
            ClientSecret = "client-secret",
        });
    }

    private static async Task<List<ChatResponseUpdate>> RunAsync(CopilotOrchestrator orchestrator, IServiceProvider services)
    {
        // Bounded, so a run that starts the runtime instead of being refused fails instead of hanging.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        var context = new OrchestrationContext
        {
            UserMessage = "hello",
            CompletionContext = new AICompletionContext(),
            DisableTools = true,
            ServiceProvider = services,
        };

        var updates = new List<ChatResponseUpdate>();

        await foreach (var update in orchestrator.ExecuteStreamingAsync(context, timeout.Token))
        {
            updates.Add(update);
        }

        return updates;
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

    private static CopilotOrchestrator CreateOrchestrator(ICopilotCredentialStore credentialStore = null, IDataProtectionProvider dataProtectionProvider = null, IOptionsMonitor<CopilotOptions> options = null)
    {
        return new CopilotOrchestrator(
            toolRegistry: null,
            toolMaterializer: null,
            oauthService: null,
            credentialStore,
            options ?? Mock.Of<IOptionsMonitor<CopilotOptions>>(),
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

    [Fact]
    public void TheSessionTimeout_DefaultsToFifteenMinutes_AndFollowsTheOptions()
    {
        Assert.Equal(TimeSpan.FromMinutes(15), new CopilotOptions().SessionTimeout);
        Assert.Equal(TimeSpan.FromMinutes(15), CopilotOrchestrator.GetSessionTimeout(null));
        Assert.Equal(TimeSpan.FromHours(2), CopilotOrchestrator.GetSessionTimeout(new CopilotOptions { SessionTimeout = TimeSpan.FromHours(2) }));
        Assert.Equal(TimeSpan.FromMinutes(3), CopilotOrchestrator.GetSessionTimeout(new CopilotOptions { SessionTimeout = TimeSpan.FromMinutes(3) }));

        // A value out of range never leaves a session without a limit.
        Assert.Equal(TimeSpan.FromMinutes(15), CopilotOrchestrator.GetSessionTimeout(new CopilotOptions { SessionTimeout = TimeSpan.Zero }));
        Assert.Equal(TimeSpan.FromMinutes(15), CopilotOrchestrator.GetSessionTimeout(new CopilotOptions { SessionTimeout = TimeSpan.FromDays(2) }));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(1, true)]
    [InlineData(24 * 60, true)]
    [InlineData(24 * 60 + 1, false)]
    public void TheOptionsValidator_RefusesASessionTimeoutOutOfRange(int minutes, bool valid)
    {
        var result = new CopilotOptionsValidator().Validate(null, new CopilotOptions { SessionTimeout = TimeSpan.FromMinutes(minutes) });

        Assert.Equal(valid, result.Succeeded);
    }
}
