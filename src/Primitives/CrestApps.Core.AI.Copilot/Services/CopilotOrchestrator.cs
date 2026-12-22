using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using CrestApps.Core.AI.Completions;
using CrestApps.Core.AI.Copilot.Models;
using CrestApps.Core.AI.Handlers;
using CrestApps.Core.AI.Mcp.Models;
using CrestApps.Core.AI.Models;
using CrestApps.Core.AI.Orchestration;
using CrestApps.Core.AI.Tooling;
using CrestApps.Core.Security;
using CrestApps.Core.Services;
using CrestApps.Core.Support;
using Cysharp.Text;
using GitHub.Copilot;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrestApps.Core.AI.Copilot.Services;

/// <summary>
/// An orchestrator that delegates planning, tool selection, and execution to the
/// GitHub Copilot SDK. Copilot handles all agentic behavior including tool invocation,
/// while this orchestrator bridges the tool registry and MCP connections
/// into the Copilot session.
/// </summary>
public sealed class CopilotOrchestrator : IOrchestrator
{
    public const string OrchestratorName = "copilot";

    /// <summary>
    /// The name of the named <see cref="System.Net.Http.HttpClient"/> used by Copilot services.
    /// </summary>
    public const string HttpClientName = "CrestApps.Copilot";

    private const string TokenProtectorPurpose = "CrestApps.Core.AI.Copilot.GitHubTokens";

    private const string MissingGitHubTokenErrorType = "MissingGitHubToken";

    private const string SessionDirectoryPrefix = "crestapps-copilot-";

    private const string MissingGitHubTokenMessage = "Copilot is not signed in to GitHub for this request, so it cannot run. Connect your GitHub account to Copilot, or ask an administrator to connect a GitHub account to this AI profile.";

    /// <summary>
    /// The longest a Copilot session may run, from its start until the runtime reports it idle or failed. After that the
    /// run fails with a <see cref="TimeoutException"/>, which is counted and answered like any other failure, and the
    /// runtime process and the session's folder are cleaned up.
    /// </summary>
    internal static readonly TimeSpan DefaultSessionTimeout = CopilotOptionsDefaults.SessionTimeout;

    /// <summary>
    /// The environment variables the Copilot runtime process gets from the site's process, with their values. Every
    /// other variable is left out, so no GitHub token (<c>GITHUB_TOKEN</c>, <c>GH_TOKEN</c>,
    /// <c>COPILOT_GITHUB_TOKEN</c>) or other secret of the server reaches the runtime.
    /// </summary>
    /// <remarks>
    /// The proxy, certificate and <c>COPILOT_CLI_PATH</c> variables are passed on as the operator set them (a proxy
    /// address may carry a user name and password), so they are trusted configuration of the host.
    /// <c>GH_HOST</c> is not passed on: the GitHub sign-in of this orchestrator is made against github.com, so a host
    /// name of the <c>gh</c> CLI's must not send the tokens of github.com accounts to another host.
    /// </remarks>
    private static readonly string[] _inheritedEnvironmentVariables =
    [
        "PATH",

        // The locale and time zone. The standard locale categories are named one by one: a prefix match would let
        // through any LC_ variable a client can set, for example over SSH (AcceptEnv LC_*).
        "LANG",
        "LANGUAGE",
        "LC_ALL",
        "LC_CTYPE",
        "LC_COLLATE",
        "LC_MESSAGES",
        "LC_MONETARY",
        "LC_NUMERIC",
        "LC_TIME",
        "TZ",

        // Windows. The home folder variables HOMEDRIVE and HOMEPATH are left out: they point at the real home folder.
        "SystemRoot",
        "windir",
        "SystemDrive",
        "ComSpec",
        "PATHEXT",
        "ProgramData",
        "ProgramFiles",
        "ProgramFiles(x86)",
        "CommonProgramFiles",
        "PROCESSOR_ARCHITECTURE",
        "NUMBER_OF_PROCESSORS",
        "USERNAME",
        "COMPUTERNAME",

        // A runtime of the host's choice, which the SDK reads from the runtime's environment once one is given.
        "COPILOT_CLI_PATH",

        // Network access of hosts behind a proxy or with their own certificate authority.
        "HTTP_PROXY",
        "HTTPS_PROXY",
        "NO_PROXY",
        "http_proxy",
        "https_proxy",
        "no_proxy",
        "ALL_PROXY",
        "all_proxy",
        "NODE_USE_ENV_PROXY",
        "NODE_USE_SYSTEM_CA",
        "NODE_EXTRA_CA_CERTS",
        "SSL_CERT_FILE",
        "SSL_CERT_DIR",
    ];

    /// <summary>
    /// The environment variables the Copilot runtime process gets with the session's own directory as their value, so
    /// the runtime reads and writes nothing in the home or temporary folder of the account the site runs as, and what it
    /// writes there is deleted with the session's directory.
    /// </summary>
    private static readonly string[] _sessionDirectoryEnvironmentVariables =
    [
        "HOME",
        "USERPROFILE",
        "APPDATA",
        "LOCALAPPDATA",
        "XDG_CONFIG_HOME",
        "XDG_CACHE_HOME",
        "XDG_DATA_HOME",
        "XDG_STATE_HOME",
        "TEMP",
        "TMP",
        "TMPDIR",
    ];

    private readonly IToolRegistry _toolRegistry;
    private readonly IToolMaterializer _toolMaterializer;
    private readonly GitHubOAuthService _oauthService;
    private readonly ICopilotCredentialStore _credentialStore;
    private readonly IOptionsMonitor<CopilotOptions> _options;
    private readonly IDataProtectionProvider _dataProtectionProvider;
    private readonly ILogger<CopilotOrchestrator> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="CopilotOrchestrator"/> class.
    /// </summary>
    /// <param name="toolRegistry">The tool registry.</param>
    /// <param name="toolMaterializer">The shared scoped-entries-to-tools materializer.</param>
    /// <param name="oauthService">The oauth service.</param>
    /// <param name="credentialStore">The credential store.</param>
    /// <param name="options">The options.</param>
    /// <param name="dataProtectionProvider">The data protection provider.</param>
    /// <param name="logger">The logger.</param>
    public CopilotOrchestrator(
        IToolRegistry toolRegistry,
        IToolMaterializer toolMaterializer,
        GitHubOAuthService oauthService,
        ICopilotCredentialStore credentialStore,
        IOptionsMonitor<CopilotOptions> options,
        IDataProtectionProvider dataProtectionProvider,
        ILogger<CopilotOrchestrator> logger)
    {
        _toolRegistry = toolRegistry;
        _toolMaterializer = toolMaterializer;
        _oauthService = oauthService;
        _credentialStore = credentialStore;
        _options = options;
        _dataProtectionProvider = dataProtectionProvider;
        _logger = logger;
    }

    /// <summary>
    /// Gets the name.
    /// </summary>
    public string Name => OrchestratorName;

    /// <summary>
    /// Executes streaming.
    /// </summary>
    /// <param name="context">The context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async IAsyncEnumerable<ChatResponseUpdate> ExecuteStreamingAsync(OrchestrationContext context, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(context.CompletionContext);
        context.SourceName ??= Name;

        var settings = _options.CurrentValue;
        if (!IsConfigured(settings))
        {
            yield return CreateTextResponse("Copilot is not configured and cannot be used until it has been configured.");
            yield break;
        }

        // Read Copilot-specific metadata from the orchestration context.
        CopilotSessionMetadata metadata = null;
        if (context.Properties.TryGetValue(nameof(CopilotSessionMetadata), out var metadataObj) && metadataObj is CopilotSessionMetadata md)
        {
            metadata = md;
        }

        // The sign-in is resolved before any tool is loaded, so a run that is refused reads no tool registry, creates no
        // tool and names no MCP server. A refusal or failure is answered after the try block, because C# does not allow
        // yield return inside a try block that has a catch clause.
        CopilotClientOptions clientOptions = null;
        ChatResponseUpdate refusal = null;
        try
        {
            // Build client options with authentication settings. The credential store is read here, so its failure is
            // handled like any other.
            clientOptions = await BuildClientOptionsAsync(context, metadata, settings);

            if (settings.AuthenticationType == CopilotAuthenticationType.GitHubOAuth && string.IsNullOrEmpty(clientOptions.GitHubToken))
            {
                // Without a token of the profile or of the person the run acts as, the runtime is not started at all,
                // so it can never sign in with a GitHub identity of the server.
                CountFailure(MissingGitHubTokenErrorType);

                _logger.LogWarning("CopilotOrchestrator: The run was refused because no GitHub access token was found for the AI profile or for the user the run acts as.");
                refusal = CreateMissingGitHubTokenResponse();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            refusal = CreateTextResponse(HandleFailure(ex));
        }

        if (refusal is not null)
        {
            yield return refusal;
            yield break;
        }

        // Get the full tool registry for this context. A request with its tools disabled gives the session none, as the
        // other orchestrators do.
        var allTools = context.DisableTools || context.CompletionContext.DisableTools
            ? []
            : await _toolRegistry.GetAllAsync(context.CompletionContext, cancellationToken);
        // Store scoped entries so the FunctionInvocationHandler can resolve tool factories.
        context.CompletionContext.ToolNames = allTools.Select(e => e.Name).ToArray();
        context.CompletionContext.AdditionalProperties[FunctionInvocationAICompletionServiceHandler.ScopedEntriesKey] = allTools;
        var tools = await CreateToolsAsync(_toolMaterializer, allTools, context.CompletionContext.GetToolApprovalPolicy(), context.ServiceProvider, cancellationToken);

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("CopilotOrchestrator: Resolved {ToolCount} tool(s): [{Tools}]", tools.Count, string.Join(", ", tools.Select(t => t.Name)));
        }

        // Tools that describe other tools to the model (findToolsForTask) name only these.
        context.CompletionContext.SetOfferedToolEntries(allTools, tools);

        // Build the session configuration.
        var sessionConfig = CreateSessionConfig(tools, metadata, _logger);

        if (settings.AuthenticationType == CopilotAuthenticationType.ApiKey)
        {
            // BYOK mode - configure provider on the session config.
            // The GitHub token is NOT used in this mode; instead, the API key
            // is passed via SessionConfig.Provider (see ConfigureByokProvider).
            ConfigureByokProvider(sessionConfig, settings);
        }

        // For GitHub OAuth mode, the access token was resolved and set on
        // CopilotClientOptions.GitHubToken by BuildClientOptionsAsync above.
        // The system message is fully built by the orchestration context handler pipeline
        // (including any RAG/document context). Keep it clean (system instructions only).
        var systemMessage = context.CompletionContext.SystemMessage;
        if (!string.IsNullOrWhiteSpace(systemMessage))
        {
            sessionConfig.SystemMessage = new SystemMessageConfig
            {
                Content = systemMessage,
            };
        }

        // Configure MCP servers so Copilot can manage MCP tools natively.
        await ConfigureMcpServersAsync(context, sessionConfig, allTools);

        string responseText;
        try
        {
            responseText = await RunCopilotSessionAsync(clientOptions, sessionConfig, context, metadata?.IsAllowAll == true, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            responseText = HandleFailure(ex);
        }

        yield return CreateTextResponse(responseText);
    }

    /// <summary>
    /// Counts and logs a failure of a Copilot run and returns the answer the user gets for it, which does not reveal the
    /// failure's details.
    /// </summary>
    /// <param name="exception">The failure.</param>
    /// <returns>The answer.</returns>
    private string HandleFailure(Exception exception)
    {
        CountFailure(exception.GetType().FullName);

        if (exception is IOException)
        {
            _logger.LogError(exception, "CopilotOrchestrator: CLI process error. The Copilot CLI may have crashed or failed to start.");

            return "The Copilot service encountered an error and could not process your request. Please try again.";
        }

        _logger.LogError(exception, "CopilotOrchestrator: Unexpected error during Copilot session.");

        return "An unexpected error occurred while communicating with Copilot. Please try again.";
    }

    /// <summary>
    /// Creates the answer of a run refused because no GitHub token was found. It carries the message as text, so a
    /// person in a chat reads it, and as an <see cref="ErrorContent"/> with the error code
    /// <c>MissingGitHubToken</c>, so a caller that runs Copilot without a person, such as a workflow, can tell the
    /// refusal from an answer of the model.
    /// </summary>
    /// <returns>The update.</returns>
    private static ChatResponseUpdate CreateMissingGitHubTokenResponse()
    {
        return new ChatResponseUpdate
        {
            Role = ChatRole.Assistant,
            Contents =
            [
                new TextContent(MissingGitHubTokenMessage),
                new ErrorContent(MissingGitHubTokenMessage)
                {
                    ErrorCode = MissingGitHubTokenErrorType,
                },
            ],
        };
    }

    /// <summary>
    /// Builds client options from the metadata and context, using the SDK's <c>GitHubToken</c> property for GitHub
    /// OAuth and the session's provider for BYOK authentication.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The runtime never signs in as the GitHub login of the account the site runs as (stored Copilot tokens or the
    /// <c>gh</c> CLI): <c>UseLoggedInUser</c> is always <see langword="false"/>, because the settings offer no
    /// authentication choice that means that login. In GitHub OAuth mode, without a token of the profile or of the
    /// person the run acts as, <see cref="CopilotClientOptions.GitHubToken"/> stays empty and the run is refused before
    /// the runtime starts. A service identity never uses a person's token.
    /// </para>
    /// <para>
    /// When the host registers a <c>CopilotRequestHandler</c>, the Copilot CLI sends its model requests through it
    /// instead of making them itself, so the host chooses their transport. Without one, the CLI makes them itself.
    /// </para>
    /// </remarks>
    /// <param name="context">The orchestration context.</param>
    /// <param name="metadata">The Copilot metadata of the request, or <see langword="null"/>.</param>
    /// <param name="settings">The Copilot options.</param>
    /// <returns>The client options.</returns>
    internal async Task<CopilotClientOptions> BuildClientOptionsAsync(OrchestrationContext context, CopilotSessionMetadata metadata, CopilotOptions settings)
    {
#pragma warning disable GHCP001 // The request handler API of the Copilot SDK is experimental.
        var clientOptions = new CopilotClientOptions
        {
            RequestHandler = context.ServiceProvider?.GetService<CopilotRequestHandler>(),

            // Only the token given here is used, never the login of the account the site runs as.
            UseLoggedInUser = false,
        };
#pragma warning restore GHCP001

        if (settings.AuthenticationType == CopilotAuthenticationType.ApiKey)
        {
            // BYOK mode - no GitHub token needed; provider config is on SessionConfig.
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("CopilotOrchestrator: Using BYOK (API Key) authentication with provider '{ProviderType}'.", settings.ProviderType);
            }
        }
        else
        {
            // GitHub OAuth mode - resolve access token.
            string accessToken = null;
            // First, try profile-level credentials from the metadata.
            if (metadata is not null && !string.IsNullOrEmpty(metadata.ProtectedAccessToken))
            {
                accessToken = _oauthService.UnprotectAccessToken(metadata);
                if (!string.IsNullOrEmpty(accessToken) && _logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("CopilotOrchestrator: Using profile-level credential from {Username}", metadata.GitHubUsername);
                }
            }

            // Fall back to the credentials of the user the run acts as, via ICopilotCredentialStore. A service identity
            // is not a person, even one that wraps a signed-in user's principal and claims, so it never uses a user's
            // token: a service run signs in only with the profile's token.
            if (string.IsNullOrEmpty(accessToken) && context.ServiceProvider is not null)
            {
                var user = GetRunUser(context.ServiceProvider);
                if (user?.Identity?.IsAuthenticated == true && !AIServiceIdentity.IsServicePrincipal(user))
                {
                    var userId = user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                    if (!string.IsNullOrEmpty(userId))
                    {
                        var credential = await _credentialStore.GetProtectedCredentialAsync(userId);
                        if (credential is not null && !string.IsNullOrEmpty(credential.ProtectedAccessToken))
                        {
                            try
                            {
                                var protector = _dataProtectionProvider.CreateProtector(TokenProtectorPurpose);
                                accessToken = protector.Unprotect(credential.ProtectedAccessToken);
                                if (!string.IsNullOrEmpty(accessToken) && _logger.IsEnabled(LogLevel.Debug))
                                {
                                    _logger.LogDebug("CopilotOrchestrator: Using user-level credential for user {UserId}", userId);
                                }
                            }
                            catch (Exception ex)
                            {
                                _logger.LogError(ex, "CopilotOrchestrator: Failed to unprotect access token for user {UserId}.", userId);
                            }
                        }
                    }
                }
            }

            if (!string.IsNullOrEmpty(accessToken))
            {
                clientOptions.GitHubToken = accessToken;
            }
        }

        return clientOptions;
    }

    /// <summary>
    /// Gets the user a run acts as: the principal of <see cref="IUserAccessor"/>, the same one its tools run as. Inside a
    /// scope of a service identity or of a visitor, that is the scope's principal and never the user of the HTTP request,
    /// so the run cannot use the request user's GitHub token. Only a host that registers no <see cref="IUserAccessor"/>,
    /// where no such scope can exist, falls back to the user of the HTTP request.
    /// </summary>
    /// <param name="services">The service provider of the run.</param>
    /// <returns>The principal, or <see langword="null"/> when the run names nobody.</returns>
    private static ClaimsPrincipal GetRunUser(IServiceProvider services)
    {
        var userAccessor = services.GetService<IUserAccessor>();

        if (userAccessor is not null)
        {
            return userAccessor.User;
        }

        return services.GetService<IHttpContextAccessor>()?.HttpContext?.User;
    }

    /// <summary>
    /// Creates an empty directory of its own for one Copilot runtime, which serves as the runtime's base directory
    /// (<c>COPILOT_HOME</c>) and working directory, so nothing the runtime discovers on disk comes from the host.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The directory gets a random name directly under the temporary folder. There is no shared parent folder another
    /// local account could create first, or read.
    /// </para>
    /// <para>
    /// On Linux and macOS it is created in one step that fails if the name exists, with mode 700, so only the account
    /// the site runs as can open it. On Windows a folder created the usual way would inherit the permissions of the
    /// temporary folder, so it is created in one step with an access list of its own: inheritance turned off and full
    /// control for the account the site runs as only. Its name carries 128 random bits, a name that exists already is
    /// refused, and the new folder is checked to be empty and to have that access list; otherwise it is deleted and the
    /// run fails.
    /// </para>
    /// </remarks>
    /// <returns>The full path of the new, empty directory.</returns>
    internal static string CreateSessionDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return CreatePrivateWindowsDirectory(Path.GetTempPath());
        }

        return Directory.CreateTempSubdirectory(SessionDirectoryPrefix).FullName;
    }

    /// <summary>
    /// Creates a directory with a random name under <paramref name="parent"/>, with an access list that does not inherit
    /// from the parent and gives full control to the account the site runs as and to nobody else. The access list is set
    /// when the directory is created, so the directory never has the parent's permissions.
    /// </summary>
    /// <param name="parent">The folder to create the directory in.</param>
    /// <returns>The full path of the new, empty directory.</returns>
    [SupportedOSPlatform("windows")]
    private static string CreatePrivateWindowsDirectory(string parent)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User
            ?? throw new InvalidOperationException("The account the site runs as has no security identifier.");

        var security = new DirectorySecurity();

        // Protect the list from inheritance and keep none of the inherited rules.
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            user,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));

        var path = Path.Combine(
            Path.GetFullPath(parent),
            SessionDirectoryPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));
        var directory = new DirectoryInfo(path);

        // FileSystemAclExtensions.Create succeeds on a directory that exists, so a name in use is refused first. With
        // 128 random bits, nobody can create the folder first on purpose.
        if (directory.Exists || File.Exists(path))
        {
            throw new IOException($"The directory of a Copilot session already exists: {path}");
        }

        FileSystemAclExtensions.Create(directory, security);

        try
        {
            directory.Refresh();

            if (!directory.Exists)
            {
                throw new IOException($"The directory of a Copilot session was not created: {path}");
            }

            if (directory.EnumerateFileSystemInfos().Any())
            {
                throw new IOException($"The new directory of a Copilot session is not empty: {path}");
            }

            var created = directory.GetAccessControl();
            var rules = created
                .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .ToList();

            if (!created.AreAccessRulesProtected || rules.Count == 0 || rules.Any(rule => rule.IsInherited || !user.Equals(rule.IdentityReference)))
            {
                throw new IOException($"The new directory of a Copilot session is not private to the account the site runs as: {path}");
            }
        }
        catch
        {
            // The folder must not be used. Whatever is in it was not put there by this runtime.
            DeleteSessionDirectory(path, logger: null);

            throw;
        }

        return path;
    }

    /// <summary>
    /// Keeps a Copilot client from loading anything from the host's disk, using the host's GitHub login or seeing the
    /// host's environment: it runs in the SDK's <see cref="CopilotClientMode.Empty"/> mode, with
    /// <paramref name="directory"/> as its base and working directory, in a runtime process of its own that gets only
    /// the environment of <see cref="CreateRuntimeEnvironment(string)"/>, and signs in only with the token it is given.
    /// </summary>
    /// <remarks>
    /// The runtime always runs as a child process over stdio, whatever the <c>COPILOT_SDK_DEFAULT_CONNECTION</c>
    /// environment variable says: the in-process transport would share one runtime, one <c>COPILOT_HOME</c>, one token
    /// and the site's whole environment across the users of the site.
    /// </remarks>
    /// <param name="clientOptions">The Copilot client options.</param>
    /// <param name="directory">The empty directory of the runtime, from <see cref="CreateSessionDirectory"/>.</param>
    internal static void IsolateClientFromHost(CopilotClientOptions clientOptions, string directory)
    {
        ArgumentNullException.ThrowIfNull(clientOptions);
        ArgumentException.ThrowIfNullOrEmpty(directory);

        clientOptions.Mode = CopilotClientMode.Empty;
        clientOptions.BaseDirectory = directory;
        clientOptions.UseLoggedInUser = false;

        // The runtime process starts in the runtime's directory, not in the site's.
        clientOptions.WorkingDirectory = directory;

        // The connection's environment replaces the inherited one. The SDK adds the token it is given
        // (COPILOT_SDK_AUTH_TOKEN) and COPILOT_HOME on top. The client options' own environment must stay empty: the SDK
        // refuses both together.
        var connection = RuntimeConnection.ForStdio();
        connection.Environment = CreateRuntimeEnvironment(directory);
        clientOptions.Connection = connection;
        clientOptions.Environment = null;
    }

    /// <summary>
    /// Creates the environment of a Copilot runtime process from the environment of the site's process.
    /// </summary>
    /// <param name="directory">The directory of the runtime, from <see cref="CreateSessionDirectory"/>.</param>
    /// <returns>The environment variables of the runtime process.</returns>
    internal static Dictionary<string, string> CreateRuntimeEnvironment(string directory)
    {
        return CreateRuntimeEnvironment(directory, Environment.GetEnvironmentVariable);
    }

    /// <summary>
    /// Creates the environment of a Copilot runtime process: the allow-listed variables of the host with their values
    /// (the search path, the locale and time zone, the variables Windows needs, the proxy and certificate settings and
    /// <c>COPILOT_CLI_PATH</c>), and the home, application-data and temporary folders set to the runtime's own
    /// directory. No other variable is passed on, so no GitHub token of the server (<c>GITHUB_TOKEN</c>,
    /// <c>GH_TOKEN</c>, <c>COPILOT_GITHUB_TOKEN</c>), no <c>NODE_OPTIONS</c> and no other secret reaches the runtime.
    /// </summary>
    /// <param name="directory">The directory of the runtime, from <see cref="CreateSessionDirectory"/>.</param>
    /// <param name="getVariable">Gets the value of a variable of the host, or <see langword="null"/>.</param>
    /// <returns>The environment variables of the runtime process.</returns>
    internal static Dictionary<string, string> CreateRuntimeEnvironment(string directory, Func<string, string> getVariable)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentNullException.ThrowIfNull(getVariable);

        var environment = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var name in _inheritedEnvironmentVariables)
        {
            var value = getVariable(name);

            if (!string.IsNullOrEmpty(value))
            {
                environment.TryAdd(name, value);
            }
        }

        foreach (var name in _sessionDirectoryEnvironmentVariables)
        {
            environment[name] = directory;
        }

        return environment;
    }

    /// <summary>
    /// Keeps a Copilot session from loading anything from the host's disk or from the GitHub organization: custom
    /// instructions, file hooks, custom agents, skills, plugins, configuration, git context and other sessions' state.
    /// With allow-all on, the permission handler approves whatever those would ask for, so none is loaded.
    /// </summary>
    /// <remarks>
    /// The client runs in the SDK's <see cref="CopilotClientMode.Empty"/> mode, its mode for servers, which turns the
    /// ambient behavior of the Copilot CLI off and installs no plugins. The flags the SDK defaults in that mode are set
    /// here as well, so a change of its defaults cannot turn them back on.
    /// </remarks>
    /// <param name="clientOptions">The Copilot client options.</param>
    /// <param name="sessionConfig">The Copilot session configuration.</param>
    /// <param name="directory">The empty directory of the session, from <see cref="CreateSessionDirectory"/>.</param>
    internal static void IsolateFromHost(CopilotClientOptions clientOptions, SessionConfig sessionConfig, string directory)
    {
        ArgumentNullException.ThrowIfNull(clientOptions);
        ArgumentNullException.ThrowIfNull(sessionConfig);
        ArgumentException.ThrowIfNullOrEmpty(directory);

        IsolateClientFromHost(clientOptions, directory);

        sessionConfig.WorkingDirectory = directory;
        sessionConfig.SkipCustomInstructions = true;
        sessionConfig.CustomAgentsLocalOnly = true;
        sessionConfig.EnableConfigDiscovery = false;
        sessionConfig.EnableFileHooks = false;
        sessionConfig.EnableOnDemandInstructionDiscovery = false;
        sessionConfig.EnableSkills = false;
        sessionConfig.EnableHostGitOperations = false;
        sessionConfig.EnableSessionStore = false;

        // The embedding cache of a runtime is shared across its sessions.
        sessionConfig.SkipEmbeddingRetrieval = true;
    }

    /// <summary>
    /// Deletes the directory of a Copilot session once the session has ended. A directory that cannot be deleted, for
    /// example because the runtime process still holds a file, is left behind and logged.
    /// </summary>
    /// <param name="directory">The directory from <see cref="CreateSessionDirectory"/>.</param>
    /// <param name="logger">The logger, or <see langword="null"/>.</param>
    /// <remarks>Also deletes the directory of a runtime started only to list models.</remarks>
    internal static void DeleteSessionDirectory(string directory, ILogger logger)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "CopilotOrchestrator: The directory of a Copilot session could not be deleted: {Directory}", directory);
        }
    }

    private static bool IsConfigured(CopilotOptions settings)
    {
        return settings.AuthenticationType switch
        {
            CopilotAuthenticationType.GitHubOAuth => !string.IsNullOrWhiteSpace(settings.ClientId) && !string.IsNullOrWhiteSpace(settings.ClientSecret),
            CopilotAuthenticationType.ApiKey => !string.IsNullOrWhiteSpace(settings.ProviderType) && !string.IsNullOrWhiteSpace(settings.BaseUrl) && !string.IsNullOrWhiteSpace(settings.DefaultModel) && (!string.Equals(settings.ProviderType, "azure", StringComparison.OrdinalIgnoreCase) || (!string.IsNullOrWhiteSpace(settings.AzureApiVersion) && !string.IsNullOrWhiteSpace(settings.ApiKey))),
            _ => false,
        };
    }

    /// <summary>
    /// Limits a Copilot session to the tools given in <see cref="SessionConfigBase.Tools"/>: the runtime's built-in
    /// tools, such as its shell, file and fetch tools, are neither available nor allowed to run, and neither are tools
    /// of MCP servers the runtime discovers on its own.
    /// </summary>
    /// <param name="sessionConfig">The Copilot session configuration.</param>
    internal static void RestrictToProvidedTools(SessionConfig sessionConfig)
    {
        ArgumentNullException.ThrowIfNull(sessionConfig);

        sessionConfig.AvailableTools = new ToolSet().AddCustom("*");
        sessionConfig.ExcludedTools = new ToolSet().AddBuiltIn("*").AddMcp("*");
    }

    /// <summary>
    /// Creates the configuration of a Copilot session that runs the given tools and no other: the tools, the
    /// restriction of the session to them, the permission handler that approves calls of them, and the model and
    /// reasoning effort of the metadata.
    /// </summary>
    /// <param name="tools">The tools the orchestrator hands over to the session.</param>
    /// <param name="metadata">The Copilot metadata of the request, or <see langword="null"/>.</param>
    /// <param name="logger">The logger that records denied permission requests.</param>
    /// <returns>The session configuration.</returns>
    internal static SessionConfig CreateSessionConfig(IReadOnlyList<AIFunction> tools, CopilotSessionMetadata metadata, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(tools);

        var sessionConfig = new SessionConfig
        {
            Streaming = true,
            OnPermissionRequest = CreatePermissionRequestHandler(metadata?.IsAllowAll == true, tools.Select(tool => tool.Name), logger),
        };

        // The Copilot runtime has built-in tools (a shell, file reads and writes, web fetch and more) that act on the
        // host. Only the tools this orchestrator hands over may run in the site's process.
        RestrictToProvidedTools(sessionConfig);

        if (metadata is not null)
        {
            sessionConfig.Model = metadata.CopilotModel;
            sessionConfig.ReasoningEffort = GetReasoningEffortValue(metadata.ReasoningEffort);
        }

        if (tools.Count > 0)
        {
            sessionConfig.Tools = [.. tools];
        }

        return sessionConfig;
    }

    /// <summary>
    /// Creates the handler that answers the permission requests of a Copilot session.
    /// </summary>
    /// <param name="allowAll">
    /// Whether every request is approved. Only an AI profile, which an administrator configures, can ask for it.
    /// </param>
    /// <param name="providedToolNames">The names of the tools the orchestrator hands over to the session.</param>
    /// <param name="logger">
    /// The logger that records each denied request at warning level, with its kind and tool name, so a tool the
    /// runtime names differently from the tool handed over shows up.
    /// </param>
    /// <returns>
    /// The handler. Unless <paramref name="allowAll"/> is set, it approves a call of a tool the orchestrator handed
    /// over, which checks its own access rule and approval before it runs, and denies every other request, because
    /// no person is there to answer it.
    /// </returns>
#pragma warning disable GHCP001
    internal static Func<PermissionRequest, PermissionInvocation, Task<GitHub.Copilot.Rpc.PermissionDecision>> CreatePermissionRequestHandler(
        bool allowAll = false,
        IEnumerable<string> providedToolNames = null,
        ILogger logger = null)
    {
        if (allowAll)
        {
            // Every request is approved by the profile's policy, not by a person: each one is written to the log, so
            // what the session was allowed to do, the runtime's own tools included, can be traced.
            return async (request, invocation) =>
            {
                if (logger?.IsEnabled(LogLevel.Warning) == true)
                {
                    logger.LogWarning(
                        "CopilotOrchestrator: Approved a Copilot permission request of kind '{Kind}' for the tool '{ToolName}' without asking, because the AI profile allows every request (approval: {Approval}).",
                        request?.Kind.SanitizeForLog(),
                        (request as PermissionRequestCustomTool)?.ToolName.SanitizeForLog(),
                        AIToolApproval.Policy);
                }

                return await PermissionHandler.ApproveAll(request, invocation);
            };
        }

        var toolNames = new HashSet<string>(providedToolNames ?? [], StringComparer.Ordinal);

        return (request, invocation) =>
        {
            var customTool = request as PermissionRequestCustomTool;

            if (customTool?.ToolName is not null && toolNames.Contains(customTool.ToolName))
            {
                return Task.FromResult(GitHub.Copilot.Rpc.PermissionDecision.ApproveOnce());
            }

            logger?.LogWarning(
                "CopilotOrchestrator: Denied a Copilot permission request of kind '{Kind}' for the tool '{ToolName}'. Only calls of the tools the orchestrator hands over are approved.",
                request?.Kind.SanitizeForLog(),
                customTool?.ToolName.SanitizeForLog());

            return Task.FromResult(GitHub.Copilot.Rpc.PermissionDecision.UserNotAvailable());
        };
    }
#pragma warning restore GHCP001

    private static string GetReasoningEffortValue(CopilotReasoningEffort reasoningEffort)
    {
        return reasoningEffort switch
        {
            CopilotReasoningEffort.Low => "low",
            CopilotReasoningEffort.Medium => "medium",
            CopilotReasoningEffort.High => "high",
            _ => null,
        };
    }

    /// <summary>
    /// Configures the BYOK provider on the session config using the options.
    /// </summary>
    private void ConfigureByokProvider(SessionConfig sessionConfig, CopilotOptions settings)
    {
        // Use model from metadata if set, otherwise fall back to site default.
        if (string.IsNullOrEmpty(sessionConfig.Model))
        {
            sessionConfig.Model = settings.DefaultModel;
        }

        var providerConfig = new GitHub.Copilot.ProviderConfig
        {
            Type = settings.ProviderType ?? "openai",
            BaseUrl = settings.BaseUrl,
        };
        // CopilotOptions stores unprotected secrets, so use ApiKey directly.
        if (!string.IsNullOrEmpty(settings.ApiKey))
        {
            providerConfig.ApiKey = settings.ApiKey;
        }

        if (!string.IsNullOrEmpty(settings.WireApi))
        {
            providerConfig.WireApi = settings.WireApi;
        }

        if (string.Equals(settings.ProviderType, "azure", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(settings.AzureApiVersion))
        {
            providerConfig.Azure = new AzureOptions
            {
                ApiVersion = settings.AzureApiVersion,
            };
        }

        sessionConfig.Provider = providerConfig;
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("CopilotOrchestrator: Configured BYOK provider type='{Type}', baseUrl='{BaseUrl}', model='{Model}'.", providerConfig.Type, providerConfig.BaseUrl, sessionConfig.Model);
        }
    }

    /// <summary>
    /// Runs a Copilot session and returns the complete response text.
    /// Isolated into its own method so the caller can wrap with error handling.
    /// </summary>
    /// <param name="clientOptions">The Copilot client options.</param>
    /// <param name="sessionConfig">The Copilot session configuration.</param>
    /// <param name="context">The orchestration context.</param>
    /// <param name="allowAll">Whether allow-all permissions should be enabled for the session.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    internal async Task<string> RunCopilotSessionAsync(CopilotClientOptions clientOptions, SessionConfig sessionConfig, OrchestrationContext context, bool allowAll, CancellationToken cancellationToken)
    {
        var directory = CreateSessionDirectory();

        try
        {
            IsolateFromHost(clientOptions, sessionConfig, directory);

            return await RunIsolatedCopilotSessionAsync(clientOptions, sessionConfig, context, allowAll, cancellationToken);
        }
        finally
        {
            DeleteSessionDirectory(directory, _logger);
        }
    }

    private async Task<string> RunIsolatedCopilotSessionAsync(CopilotClientOptions clientOptions, SessionConfig sessionConfig, OrchestrationContext context, bool allowAll, CancellationToken cancellationToken)
    {
        // A runtime that never reports the session idle or failed must not hold the request, its runtime process and its
        // folder forever.
        var sessionTimeout = GetSessionTimeout(_options.CurrentValue);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(sessionTimeout);

        try
        {
            return await RunIsolatedCopilotSessionCoreAsync(clientOptions, sessionConfig, context, allowAll, timeoutSource.Token);
        }
        catch (OperationCanceledException ex) when (timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The Copilot session did not finish within {sessionTimeout.TotalMinutes} minutes.", ex);
        }
    }

    /// <summary>
    /// Gets how long a session may run: the configured <see cref="CopilotOptions.SessionTimeout"/>, or the default when it
    /// is out of range (the options validator refuses such a value where validation runs).
    /// </summary>
    /// <param name="settings">The options.</param>
    /// <returns>The session timeout.</returns>
    internal static TimeSpan GetSessionTimeout(CopilotOptions settings)
    {
        var timeout = settings?.SessionTimeout ?? DefaultSessionTimeout;

        return timeout > TimeSpan.Zero && timeout <= CopilotOptionsDefaults.MaxSessionTimeout
            ? timeout
            : DefaultSessionTimeout;
    }

    private async Task<string> RunIsolatedCopilotSessionCoreAsync(CopilotClientOptions clientOptions, SessionConfig sessionConfig, OrchestrationContext context, bool allowAll, CancellationToken cancellationToken)
    {
        await using var client = new CopilotClient(clientOptions);
        await using var session = await client.CreateSessionAsync(sessionConfig, cancellationToken);

        await ApplyAllowAllPermissionsAsync(session, allowAll, cancellationToken);

        var responseBuilder = new StringBuilder();

        // The session's events arrive on the SDK's reader; the run continues on a thread of its own, not on that reader.
        var completionSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string errorMessage = null;
        using var subscription = session.On<SessionEvent>(ev =>
        {
            if (ev is AssistantMessageDeltaEvent deltaEvent)
            {
                responseBuilder.Append(deltaEvent.Data.DeltaContent);
            }
            else if (ev is SessionIdleEvent)
            {
                completionSource.TrySetResult(true);
            }
            else if (ev is SessionErrorEvent errorEvent)
            {
                var data = errorEvent.Data;
                CountFailure(data?.ErrorType ?? nameof(SessionErrorEvent));
                _logger.LogError("CopilotOrchestrator: Session error - {ErrorType}: {Message} (StatusCode: {StatusCode})", data?.ErrorType, data?.Message, data?.StatusCode);
                errorMessage = BuildErrorMessage(data);
                completionSource.TrySetResult(false);
            }
        });
        // The Copilot SDK accepts a single prompt string per SendAsync call.
        // Since each request creates a new stateless session, include conversation
        // history in the prompt so Copilot has multi-turn awareness.
        var prompt = BuildPromptWithHistory(context);
        await session.SendAsync(new MessageOptions { Prompt = prompt, }, cancellationToken);
        await completionSource.Task.WaitAsync(cancellationToken);
        if (!string.IsNullOrEmpty(errorMessage))
        {
            return errorMessage;
        }

        var responseText = responseBuilder.ToString();
        if (string.IsNullOrWhiteSpace(responseText))
        {
            responseText = "AI drew blank and no message was generated!";
        }

        return responseText;
    }

    /// <summary>
    /// Counts a Copilot failure that reaches the user as a text reply, which would otherwise read as a successful turn.
    /// </summary>
    /// <param name="errorType">The exception type, or the error type the Copilot session reported.</param>
    private static void CountFailure(string errorType)
    {
        AITelemetry.CompletionErrors.Add(
            1,
            new KeyValuePair<string, object>(AITelemetry.ClientTag, OrchestratorName),
            new KeyValuePair<string, object>(CrestAppsTelemetry.ErrorTypeTag, errorType));
    }

    /// <summary>
    /// Applies the requested allow-all permission posture to the Copilot session.
    /// </summary>
    /// <param name="session">The active Copilot session.</param>
    /// <param name="allowAll">Whether allow-all permissions should be enabled.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
#pragma warning disable GHCP001
    private static async Task ApplyAllowAllPermissionsAsync(CopilotSession session, bool allowAll, CancellationToken cancellationToken)
    {
        if (!allowAll)
        {
            return;
        }

        await session.Rpc.Permissions.SetModeAsync(PermissionMode.AllowAll, source: GitHub.Copilot.Rpc.PermissionModeSource.Rpc, cancellationToken: cancellationToken);
    }
#pragma warning restore GHCP001

    /// <summary>
    /// Builds a user-facing error message from the Copilot session error data.
    /// </summary>
    private static string BuildErrorMessage(SessionErrorData data)
    {
        if (data is null)
        {
            return "The Copilot service encountered an error. Please try again.";
        }

        using var sb = ZString.CreateStringBuilder();
        if (data.StatusCode.HasValue)
        {
            var statusCode = (int)data.StatusCode.Value;
            sb.Append(statusCode switch
            {
                401 => "**Copilot Authentication failed.** The API key may be invalid or expired. Please verify your API key in the Copilot settings.",
                403 => "**Copilot Access denied.** The API key does not have permission to access this resource. Please check your API key permissions.",
                404 => "**Copilot Endpoint not found.** The base URL may be incorrect. Please verify the provider URL in the Copilot settings.",
                429 => "**Copilot Rate limit exceeded.** Too many requests were sent. Please wait a moment and try again.",
                >= 500 => $"**Copilot Provider service error (HTTP {statusCode}).** The model provider is experiencing issues. Please try again later.",
                _ => $"**Copilot Request failed (HTTP {statusCode}).**",
            });
        }
        else
        {
            sb.Append("**Copilot session error.**");
        }

        if (!string.IsNullOrEmpty(data.Message))
        {
            sb.Append(' ');
            sb.Append(data.Message);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Combines conversation history with the current user message so Copilot
    /// has full multi-turn context within a single stateless session.
    /// </summary>
    /// <param name="context">The orchestration context.</param>
    /// <returns>The complete Copilot prompt.</returns>
    internal static string BuildPromptWithHistory(OrchestrationContext context)
    {
        if (context.ConversationHistory is not { Count: > 0 })
        {
            return context.UserMessage;
        }

        using var sb = ZString.CreateStringBuilder();
        sb.AppendLine("[Conversation History]");

        foreach (var message in context.ConversationHistory)
        {
            var text = message.Text;

            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            if (message.Role == ChatRole.User)
            {
                sb.Append("User: ");
            }
            else if (message.Role == ChatRole.Assistant)
            {
                sb.Append("Assistant: ");
            }
            else
            {
                continue;
            }

            sb.AppendLine(text);
        }

        sb.AppendLine();
        sb.AppendLine("[Current Message]");
        sb.Append(context.UserMessage);

        return sb.ToString();
    }

    /// <summary>
    /// Retrieves MCP connection metadata from the connection store and configures
    /// them on the Copilot session so that Copilot can manage MCP tools natively.
    /// Only the connections with a tool offered to the caller are named.
    /// </summary>
    private async Task ConfigureMcpServersAsync(OrchestrationContext context, SessionConfig sessionConfig, IEnumerable<ToolRegistryEntry> offeredEntries)
    {
        var mcpConnectionIds = GetOfferedMcpConnectionIds(context.CompletionContext.McpConnectionIds, offeredEntries);
        if (mcpConnectionIds is not { Length: > 0 })
        {
            return;
        }

        // Resolve the MCP connection store from the service provider.
        // This is optional - if the MCP module isn't enabled, no connections are configured.
        var connectionStore = context.ServiceProvider?.GetService<IReadCatalog<McpConnection>>();
        if (connectionStore is null)
        {
            _logger.LogDebug("CopilotOrchestrator: MCP connection store not available; skipping MCP configuration.");

            return;
        }

        var connections = await connectionStore.GetAsync(mcpConnectionIds);
        if (connections is not { Count: > 0 })
        {
            return;
        }

        AppendMcpServerDescription(sessionConfig, connections);

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("CopilotOrchestrator: Configured {Count} MCP connection(s): [{Connections}]", connections.Count, string.Join(", ", connections.Select(c => c.DisplayText ?? c.ItemId)));
        }
    }

    /// <summary>
    /// Keeps the MCP connections that have a tool among the entries the tool registry offered to the caller, so the
    /// system message never names a server the caller may use no tool of.
    /// </summary>
    /// <param name="connectionIds">The MCP connections of the request.</param>
    /// <param name="offeredEntries">The tool entries offered to the caller.</param>
    /// <returns>The connections to name, in their order.</returns>
    internal static string[] GetOfferedMcpConnectionIds(IEnumerable<string> connectionIds, IEnumerable<ToolRegistryEntry> offeredEntries)
    {
        if (connectionIds is null)
        {
            return [];
        }

        var offered = (offeredEntries ?? [])
            .Where(entry => entry.Source == ToolRegistryEntrySource.McpServer && !string.IsNullOrEmpty(entry.SourceId))
            .Select(entry => entry.SourceId)
            .ToHashSet(StringComparer.Ordinal);

        return connectionIds.Where(offered.Contains).ToArray();
    }

    /// <summary>
    /// Appends the names of the available MCP servers to the Copilot system message. Their endpoints, commands and
    /// arguments are left out: the model does not need them, and the system message must not reveal them.
    /// </summary>
    /// <param name="sessionConfig">The Copilot session configuration.</param>
    /// <param name="connections">The MCP connections to describe.</param>
    internal static void AppendMcpServerDescription(
        SessionConfig sessionConfig,
        IReadOnlyCollection<McpConnection> connections)
    {
        // TODO: When the Copilot SDK adds native McpServers support on SessionConfig,
        // configure each connection directly. For now, describe available MCP servers
        // in the system message so Copilot is aware of them.
        using var mcpDescription = ZString.CreateStringBuilder();
        mcpDescription.AppendLine();
        mcpDescription.AppendLine("[Available MCP Servers]");

        foreach (var connection in connections)
        {
            mcpDescription.Append("- ");
            mcpDescription.Append(connection.DisplayText ?? connection.ItemId);
            mcpDescription.AppendLine();
        }

        // Append MCP server information to the system message.
        if (sessionConfig.SystemMessage is not null)
        {
            sessionConfig.SystemMessage.Content += mcpDescription.ToString();
        }
        else
        {
            sessionConfig.SystemMessage = new SystemMessageConfig
            {
                Content = mcpDescription.ToString(),
            };
        }
    }

    /// <summary>
    /// Creates the functions the Copilot session gets from the registry entries of the request. MCP tools are left out
    /// because Copilot manages MCP connections natively. The materializer offers each entry to the caller again and wraps
    /// each tool in the access check. This orchestrator cannot pause for an approval, so a tool that requires one is
    /// replaced with a tool that does not run it and tells the model why, unless the approval policy lets it run without
    /// asking, in which case each call is logged and counted.
    /// </summary>
    /// <param name="toolMaterializer">The materializer.</param>
    /// <param name="entries">The registry entries of the request, offered to its caller.</param>
    /// <param name="approvalPolicy">The approval policy of the request, or <see langword="null"/>.</param>
    /// <param name="services">
    /// The services given to each call, which the Copilot SDK does not set. Each call runs as the caller their
    /// <see cref="IUserAccessor"/> names when the functions are created.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The functions.</returns>
    internal static async Task<List<AIFunction>> CreateToolsAsync(
        IToolMaterializer toolMaterializer,
        IReadOnlyList<ToolRegistryEntry> entries,
        ToolApprovalPolicy approvalPolicy,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        var tools = new List<AIFunction>();
        var localEntries = entries.Where(entry => entry.Source != ToolRegistryEntrySource.McpServer).ToList();

        if (localEntries.Count == 0)
        {
            return tools;
        }

        // The caller the tools are offered to. Each call runs as this caller, whatever execution context the Copilot SDK
        // calls the tool from.
        var caller = services?.GetService<IUserAccessor>()?.User;

        var materialized = await toolMaterializer.MaterializeAsync(
            localEntries,
            new ToolMaterializationOptions { ApprovalPolicy = approvalPolicy },
            cancellationToken);

        foreach (var aiTool in materialized.Tools)
        {
            if (aiTool is AIFunction function)
            {
                // Wrap the function so that arguments.Services is always set when the Copilot SDK invokes the tool.
                // The SDK does not populate AIFunctionArguments.Services, but tools rely on it to resolve scoped
                // services.
                tools.Add(new ServiceInjectedAIFunction(function, services, caller));
            }
        }

        return tools;
    }

    /// <summary>
    /// A thin wrapper around an <see cref="AIFunction"/> that runs each call with the services and as the caller of the
    /// request. The Copilot SDK sets no <see cref="AIFunctionArguments.Services"/>, which tools need to resolve scoped
    /// services, and calls the tool from its JSON-RPC reader, whose execution context is not necessarily the request's,
    /// so the caller the tools were offered to is made the caller of each call.
    /// </summary>
    private sealed class ServiceInjectedAIFunction : AIFunction
    {
        private readonly AIFunction _inner;
        private readonly IServiceProvider _services;
        private readonly ClaimsPrincipal _caller;

        /// <summary>
        /// Initializes a new instance of the <see cref="ServiceInjectedAIFunction"/> class.
        /// </summary>
        /// <param name="inner">The function.</param>
        /// <param name="services">The services of the request.</param>
        /// <param name="caller">The caller of the request, or <see langword="null"/> for a visitor.</param>
        public ServiceInjectedAIFunction(
            AIFunction inner,
            IServiceProvider services,
            ClaimsPrincipal caller)
        {
            _inner = inner;
            _services = services;
            _caller = caller;
        }

        public override string Name => _inner.Name;
        public override string Description => _inner.Description;
        public override JsonElement JsonSchema => _inner.JsonSchema;
        public override JsonElement? ReturnJsonSchema => _inner.ReturnJsonSchema;

        public override IReadOnlyDictionary<string, object> AdditionalProperties
        {
            get
            {
                return _inner.AdditionalProperties;
            }
        }

        public override JsonSerializerOptions JsonSerializerOptions
        {
            get
            {
                return _inner.JsonSerializerOptions;
            }
        }

        public override MethodInfo UnderlyingMethod
        {
            get
            {
                return _inner.UnderlyingMethod;
            }
        }

        /// <summary>
        /// Invokes core.
        /// </summary>
        /// <param name="arguments">The arguments.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        protected override async ValueTask<object> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            arguments.Services ??= _services;

            // The caller lives in an AsyncLocal, so the scope is begun here, in the method that runs the call.
            using var callerScope = arguments.Services?.GetService<IUserAccessor>()?.BeginScope(_caller);

            // Through the shared invoker, so the tools Copilot calls are traced and timed like every other client's.
            return await AIToolInvocation.InvokeAsync(_inner, arguments, cancellationToken);
        }
    }

    private static ChatResponseUpdate CreateTextResponse(string responseText)
    {
        return new()
        {
            Role = ChatRole.Assistant,
            Contents = [new TextContent(responseText)],
        };
    }
}
