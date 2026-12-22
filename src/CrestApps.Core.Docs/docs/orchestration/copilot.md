---
sidebar_label: Copilot
sidebar_position: 16
title: Copilot Orchestrator
description: An alternative IOrchestrator implementation that uses the GitHub Copilot Extensions SDK for AI completions, supporting GitHub OAuth and Bring Your Own Key (BYOK) authentication modes.
---

# Copilot Orchestrator

> An alternative orchestrator that uses the GitHub Copilot Extensions SDK instead of the default orchestration pipeline, supporting both GitHub OAuth and BYOK authentication modes.

## Quick Start

```csharp
builder.Services
    .AddCoreAIServices()
    .AddCoreAIOrchestration()
    .AddCoreAICopilotOrchestrator();
```

Then resolve and use it by name:

```csharp
public class MyController(IOrchestratorResolver resolver)
{
    public async IAsyncEnumerable<string> StreamAsync(OrchestrationContext context)
    {
        var orchestrator = resolver.Resolve("copilot");

        await foreach (var update in orchestrator.ExecuteStreamingAsync(context))
        {
            yield return update.Text;
        }
    }
}
```

## Copilot CLI Acquisition

The Copilot orchestrator runs on top of the GitHub Copilot CLI. Referencing `CrestApps.Core.AI.Copilot` is the only thing a host has to do — there is nothing to install, configure, or add to your project files. The package re-imports the `GitHub.Copilot.SDK` build targets, which download the CLI for the current runtime identifier during build and copy it to `runtimes/<rid>/native/` in the output folder.

The package layers two improvements on top of the SDK's default acquisition, both of which apply automatically.

**A machine-wide CLI cache.** The SDK caches the CLI under the intermediate output path, which is per project *and* per configuration, so a solution with several referencing projects downloads the same large tarball once per project, and again for every fresh clone, worktree, or CI agent. The package redirects that to a shared cache under the NuGet global packages folder, so the CLI is downloaded once and reused everywhere. That folder is already restored per machine and is commonly cached by CI pipelines, so build agents benefit as well.

**Automatic npm registry resolution.** The SDK downloads the CLI tarball from `https://registry.npmjs.org`, and MSBuild's `DownloadFile` task cannot read npm configuration. Machines and build agents behind a corporate proxy or an artifact mirror usually block that host, so the build fails with a connectivity error even though npm itself is configured correctly. The package resolves the effective registry from the `NPM_CONFIG_REGISTRY` environment variable, falling back to `npm config get registry`, and uses that instead. The lookup only runs when a download is actually about to happen, and silently falls back to the SDK default when npm is unavailable or reports something that is not a URL.

Both behaviors are on by default and require no configuration. The properties below exist only for hosts that need to override them, and none of them has to be set for a normal build.

| Property | Default | Description |
| --- | --- | --- |
| `CopilotUseSharedCliCache` | `true` | Set to `false` to keep the SDK's per-project cache. |
| `CopilotCliCacheDir` | `<nuget-packages>/.crestapps/copilot-cli/` | Location of the shared cache. Point this at a pre-seeded directory to build without network access. |
| `CopilotResolveNpmRegistry` | `true` | Set to `false` to always use the SDK default registry. |
| `CopilotNpmRegistryUrl` | resolved from npm | Pin a registry explicitly. An explicit value always wins over resolution. |

These are ordinary MSBuild properties. When you do want to override one across a solution, set it in `Directory.Build.props` — for example, to keep the cache inside the repository instead of the NuGet global packages folder:

```xml
<Project>
  <PropertyGroup>
    <CopilotCliCacheDir>$(MSBuildThisFileDirectory).copilot-cli\</CopilotCliCacheDir>
  </PropertyGroup>
</Project>
```

The SDK's own `CopilotCliBinaryPath` (use an already-downloaded binary) and `CopilotSkipCliDownload` (skip acquisition entirely) properties continue to work and take precedence over everything above.

## Problem & Solution

The [default orchestrator](./index.md) manages the full agentic pipeline — tool calling, progressive scoping, RAG injection, and streaming — using `Microsoft.Extensions.AI`. This works well when you control the provider connection and model selection.

However, some scenarios require a different execution model:

- **GitHub Copilot subscribers** want to use their existing Copilot subscription without managing API keys.
- **GitHub OAuth flows** delegate authentication and model access to GitHub, requiring a dedicated SDK integration.
- **BYOK (Bring Your Own Key)** mode lets tenant admins configure any OpenAI-compatible provider while still using the Copilot SDK's session management and streaming.

The Copilot orchestrator addresses all of these by wrapping the GitHub Copilot Extensions SDK behind the same `IOrchestrator` interface.

## Authentication Modes

The orchestrator supports three authentication states, controlled by the `CopilotOptions.AuthenticationType` property:

| Mode | Value | Who Provides Credentials | Use Case |
|------|-------|--------------------------|----------|
| **Not configured** | `NotConfigured` | Nobody yet | Keep Copilot disabled until the host finishes configuration |
| **GitHub OAuth** | `GitHubOAuth` | Each user authenticates via GitHub | Users with Copilot subscriptions |
| **BYOK (API Key)** | `ApiKey` | Tenant admin configures a shared API key | Any OpenAI-compatible provider |

Hosts should treat `NotConfigured` as an intentionally disabled state. Admin UIs can save other settings first, then enable a real Copilot authentication mode later without accidentally showing Copilot as ready.

When a host exposes admin editors for AI profiles, templates, or chat interactions, those screens should also respect the configured state. If Copilot is selected while still `NotConfigured`, show a warning instead of Copilot-specific fields; in GitHub OAuth mode, show the same sign-in / connected-as state consistently anywhere the Copilot orchestrator can be selected.

### GitHub OAuth Mode

Users authenticate through a standard GitHub OAuth flow. The framework exchanges the authorization code for an access token and stores it encrypted via `ICopilotCredentialStore`. No refresh token and no expiry are stored, and nothing refreshes the token: when it stops working, the user connects their GitHub account again. Each user's Copilot subscription determines which models are available.

An administrator can also connect a GitHub account to an AI profile: its encrypted token is stored in the profile's `CopilotSessionMetadata.ProtectedAccessToken`. Each run picks its token this way:

1. The profile's token, when it has one, for every caller.
2. Otherwise the token of the person the run acts as (`IUserAccessor.User`, the principal its tools run as), read from `ICopilotCredentialStore`. A run under a service identity (workflows, post-session processing, an API key client mapped to one) or as a visitor never uses a person's token, even one whose principal carries a signed-in user's claims: it signs in only with the profile's token.
3. Otherwise the run is refused before any tool is loaded and before the Copilot runtime starts: no tool registry is read, no tool is created and no MCP server is named. The chat gets this answer: "Copilot is not signed in to GitHub for this request, so it cannot run. Connect your GitHub account to Copilot, or ask an administrator to connect a GitHub account to this AI profile." The answer's update carries that text as a `TextContent` and as an `ErrorContent` with the `ErrorCode` `MissingGitHubToken`, so a caller that runs Copilot without a person, such as a workflow, can tell the refusal from an answer of the model. The refusal is logged at Warning and counted as a failure of type `MissingGitHubToken`.

The runtime never signs in with the GitHub login of the account the site runs as (`UseLoggedInUser` is always `false`), and no GitHub token in the site's environment reaches it (see [Isolation from the host](#isolation-from-the-host)).

### BYOK (API Key) Mode

The tenant admin configures a provider type, base URL, and API key. All users share the same credentials — no per-user authentication is needed. This mode supports OpenAI-compatible endpoints such as OpenAI, Azure OpenAI, Google Gemini compatibility endpoints, Groq, OpenRouter, or self-hosted OpenAI-style servers.

## Configuration

### `CopilotOptions`

```csharp
public sealed class CopilotOptions
{
    public CopilotAuthenticationType AuthenticationType { get; set; }

    // GitHub OAuth fields
    public string ClientId { get; set; }
    public string ClientSecret { get; set; }
    public string[] Scopes { get; set; } = ["user:email", "read:org"];

    // BYOK fields
    public string ProviderType { get; set; }   // "openai", "azure", "anthropic"
    public string BaseUrl { get; set; }
    public string ApiKey { get; set; }
    public string WireApi { get; set; } = "completions";
    public string DefaultModel { get; set; }
    public string AzureApiVersion { get; set; }

    // How long a session may run (default 15 minutes, at most one day)
    public TimeSpan SessionTimeout { get; set; } = TimeSpan.FromMinutes(15);
}
```

### `appsettings.json` Example — GitHub OAuth

```json
{
  "CopilotOptions": {
    "AuthenticationType": "GitHubOAuth",
    "ClientId": "Iv1.abc123",
    "ClientSecret": "your-client-secret",
    "Scopes": ["user:email", "read:org"]
  }
}
```

### `appsettings.json` Example — BYOK

```json
{
  "CopilotOptions": {
    "AuthenticationType": "ApiKey",
    "ProviderType": "openai",
    "BaseUrl": "https://api.openai.com/v1",
    "ApiKey": "sk-...",
    "DefaultModel": "gpt-4o",
    "WireApi": "completions"
  }
}
```

For Azure OpenAI BYOK:

```json
{
  "CopilotOptions": {
    "AuthenticationType": "ApiKey",
    "ProviderType": "azure",
    "BaseUrl": "https://my-resource.openai.azure.com",
    "ApiKey": "your-azure-key",
    "DefaultModel": "gpt-4o",
    "AzureApiVersion": "2024-12-01-preview"
  }
}
```

## Services Registered by `AddCoreAICopilotOrchestrator()`

| Service | Implementation | Lifetime | Purpose |
|---------|---------------|----------|---------|
| `HttpClient` | Via `AddHttpClient()` | Transient | HTTP calls for OAuth token exchange and API requests |
| `IOrchestrator` | `CopilotOrchestrator` (name: `"copilot"`) | Scoped | Copilot SDK-based agentic execution |
| `GitHubOAuthService` | `GitHubOAuthService` | Scoped | GitHub OAuth token lifecycle |
| `IChatInteractionSettingsHandler` | `CopilotChatInteractionSettingsHandler` | Scoped | Adjusts chat settings for Copilot sessions |
| `IOrchestrationContextBuilderHandler` | `CopilotOrchestrationContextHandler` | Scoped | Injects Copilot metadata into orchestration context |

### Model requests through the host's transport

The Copilot CLI makes its own model requests. Register a `CopilotRequestHandler` to have them sent through an
`HttpClient` you choose; see [the host's own transport](../providers/index.md#copilot).

## Implementing `ICopilotCredentialStore`

When using GitHub OAuth mode, the host application **must** provide an implementation of `ICopilotCredentialStore`. This interface is responsible for persisting and retrieving encrypted OAuth credentials per user.

```csharp
public interface ICopilotCredentialStore
{
    Task<CopilotProtectedCredential> GetProtectedCredentialAsync(
        string userId);

    Task SaveProtectedCredentialAsync(
        string userId,
        CopilotProtectedCredential credential);

    Task ClearCredentialAsync(string userId);
}
```

### What the Host Must Do

1. **Encrypt at rest** — The `CopilotProtectedCredential` fields arrive already protected with ASP.NET Core Data Protection; store them as they are, in a store only the site can read.
2. **Scope to user** — Credentials are keyed by `userId`. Multi-tenant hosts should also scope by tenant.
3. **Return what was saved** — The orchestrator calls `GetProtectedCredentialAsync` for the person a run acts as when the profile has no token of its own, and uses the stored access token as it is. It does not check `ExpiresAt` or refresh the token, and `ExchangeCodeForTokenAsync` leaves `ProtectedRefreshToken` and `ExpiresAt` empty.

### Example Implementation

```csharp
public sealed class DatabaseCredentialStore(
    IDataProtectionProvider dataProtection,
    ISession session) : ICopilotCredentialStore
{
    private readonly IDataProtector _protector =
        dataProtection.CreateProtector("CopilotCredentials");

    public async Task<CopilotProtectedCredential> GetProtectedCredentialAsync(
        string userId)
    {
        var record = await session.Query<CopilotCredentialRecord, CopilotCredentialIndex>(
            x => x.UserId == userId).FirstOrDefaultAsync();

        if (record == null)
        {
            return null;
        }

        return new CopilotProtectedCredential
        {
            ProtectedAccessToken = record.EncryptedAccessToken,
            ProtectedRefreshToken = record.EncryptedRefreshToken,
            ExpiresAt = record.ExpiresAt,
        };
    }

    public async Task SaveProtectedCredentialAsync(
        string userId,
        CopilotProtectedCredential credential)
    {
        var record = await session.Query<CopilotCredentialRecord, CopilotCredentialIndex>(
            x => x.UserId == userId).FirstOrDefaultAsync();

        record ??= new CopilotCredentialRecord { UserId = userId };

        record.EncryptedAccessToken = credential.ProtectedAccessToken;
        record.EncryptedRefreshToken = credential.ProtectedRefreshToken;
        record.ExpiresAt = credential.ExpiresAt;

        await session.SaveAsync(record);
    }

    public async Task ClearCredentialAsync(string userId)
    {
        var record = await session.Query<CopilotCredentialRecord, CopilotCredentialIndex>(
            x => x.UserId == userId).FirstOrDefaultAsync();

        if (record != null)
        {
            session.Delete(record);
        }
    }
}
```

Register your implementation:

```csharp
services.AddScoped<ICopilotCredentialStore, DatabaseCredentialStore>();
```

## `GitHubOAuthService`

The `GitHubOAuthService` manages the full GitHub OAuth lifecycle. It is registered automatically by `AddCoreAICopilotOrchestrator()` and is only relevant in `GitHubOAuth` authentication mode.

### Methods

| Method | Description |
|--------|-------------|
| `GetAuthorizationUrl(callbackUrl, returnUrl)` | Builds the GitHub OAuth authorization URL with the configured `ClientId` and `Scopes` |
| `ExchangeCodeForTokenAsync(code, userId)` | Exchanges the authorization code for an access token and stores it, encrypted, via `ICopilotCredentialStore` |
| `GetCredentialAsync(userId)` | Returns credential metadata (expiry, username) without decrypting the token |
| `GetValidAccessTokenAsync(userId)` | Returns the user's decrypted access token, or `null` when none is stored or it cannot be decrypted. It does not refresh the token |
| `ListModelsAsync(userId)` | Lists Copilot models available to the authenticated user. The runtime it starts is isolated from the host like a session's (see [Isolation from the host](#isolation-from-the-host)) |
| `IsAuthenticatedAsync(userId)` | Returns `true` if the user has a stored, non-expired credential |
| `DisconnectAsync(userId)` | Clears the stored credential for the user |

### Building an OAuth Controller

```csharp
public sealed class CopilotAuthController(
    GitHubOAuthService oauthService) : Controller
{
    [HttpGet("connect")]
    public IActionResult Connect(string returnUrl = "/")
    {
        var callbackUrl = Url.Action(nameof(Callback), null, null, Request.Scheme);
        var authUrl = oauthService.GetAuthorizationUrl(callbackUrl, returnUrl);

        return Redirect(authUrl);
    }

    [HttpGet("callback")]
    public async Task<IActionResult> Callback(string code, string state)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        await oauthService.ExchangeCodeForTokenAsync(code, userId);

        // state contains the returnUrl
        return Redirect(state ?? "/");
    }

    [HttpPost("disconnect")]
    public async Task<IActionResult> Disconnect()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);

        await oauthService.DisconnectAsync(userId);

        return Ok();
    }

    [HttpGet("models")]
    public async Task<IActionResult> Models()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var models = await oauthService.ListModelsAsync(userId);

        return Ok(models);
    }
}
```

## BYOK Setup

In BYOK (API Key) mode, no per-user authentication is required. The tenant admin configures the provider connection once and all users share it.

### Steps

1. Set `AuthenticationType` to `ApiKey` in configuration.
2. Configure the provider type, base URL, API key, and default model.
3. Optionally set `WireApi` to control the API format (defaults to `"completions"`).
4. For Azure OpenAI, also set `AzureApiVersion`.

```csharp
services.Configure<CopilotOptions>(options =>
{
    options.AuthenticationType = CopilotAuthenticationType.ApiKey;
    options.ProviderType = "openai";
    options.BaseUrl = "https://api.openai.com/v1";
    options.ApiKey = "sk-...";
    options.DefaultModel = "gpt-4o";
});
```

:::tip
BYOK mode does **not** require an `ICopilotCredentialStore` implementation. The API key is read directly from configuration.
:::

## Session Metadata

`CopilotSessionMetadata` carries Copilot-specific session state and is attached to the `AIProfile` or `ChatInteraction`.

```csharp
public sealed class CopilotSessionMetadata
{
    public string CopilotModel { get; set; }

    [JsonPropertyName("AllowAllPermissions")]
    public bool IsAllowAll { get; set; }

    public string GitHubUsername { get; set; }
    public string ProtectedAccessToken { get; set; }
    public string ProtectedRefreshToken { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public CopilotReasoningEffort ReasoningEffort { get; set; }
}
```

| Property | Description |
|----------|-------------|
| `CopilotModel` | The model identifier to use for this session (e.g., `"gpt-4o"`, `"claude-sonnet-4"`) |
| `IsAllowAll` | When `true`, the session approves every permission request it makes (the CLI's `--allow-all`). Defaults to `false`: the session approves calls of the tools the orchestrator handed over and denies every other request, because no person is there to answer it. Honored only on an `AIProfile`, which an administrator configures; ignored on a `ChatInteraction`, whose user cannot turn it on. Stored as `AllowAllPermissions` |
| `GitHubUsername` | The GitHub username of the account whose token is stored on the profile (OAuth mode only) |
| `ProtectedAccessToken` | The encrypted GitHub access token of the profile (OAuth mode only). When set, every run of the profile signs in with it, whoever the caller is |
| `ProtectedRefreshToken` | Not used: no refresh token is stored or used |
| `ExpiresAt` | Not read by the orchestrator |
| `ReasoningEffort` | The reasoning effort level for the session |

:::warning Recipes and stored JSON use `AllowAllPermissions`
The property is serialized as `AllowAllPermissions`, not `IsAllowAll`. A recipe, a migration or any JSON written by hand sets `"AllowAllPermissions": true`. Earlier versions stored it as `IsAllowAll` and turned it on by default, so that key is no longer read: an administrator turns allow-all on again where it is wanted.
:::

## Execution Flow

The `CopilotOrchestrator` follows this pipeline when `ExecuteStreamingAsync` is called. Before the first step, it checks that Copilot is configured and, in GitHub OAuth mode, resolves the GitHub token (see [GitHub OAuth Mode](#github-oauth-mode)): a run without one is refused there, so no tool is loaded for it.

### 1. Build Tools

Tools are loaded from `IToolRegistry`, which merges tools from all registered `IToolRegistryProvider` instances (system tools, profile tools, agent tools) and keeps the ones the [access gate](../core/tools.md#tool-access-control) offers to the caller. A request with `DisableTools` set on the orchestration or the completion context gets no tools. **MCP tool entries are left out** of the tools handed to the session: the session reaches MCP servers only through the `mcp_invoke` system tool (see [Describe MCP Servers](#5-describe-mcp-servers)). The rest go through `IToolMaterializer`, as in the default orchestrator, which wraps each tool in its access check and prepares the tools that require an approval: this orchestrator cannot pause for one, so such a tool does not run unless the profile lets it run without asking.

### 2. Wrap Tools for DI

Each tool is wrapped in a `ServiceInjectedAIFunction` to ensure dependency injection works correctly when the Copilot SDK invokes tool functions.

### 3. Build Session Configuration

A `SessionConfig` is assembled with:

- **Streaming** enabled
- **Model** from `CopilotSessionMetadata.CopilotModel` or `CopilotOptions.DefaultModel`
- **Tools** from the wrapped tool list
- **Tool filters** that keep the session to those tools: `AvailableTools` allows only the tools the orchestrator hands over (`custom:*`), and `ExcludedTools` excludes every built-in tool of the Copilot runtime (`builtin:*`) and every MCP tool the runtime would discover on its own (`mcp:*`)
- **Permission handler** that approves a call of a tool the orchestrator handed over (the tool checks its own access rule and approval before it runs) and denies every other request, unless the profile sets `IsAllowAll`. Each denied request is logged at warning level with its kind and tool name, so a tool the runtime names differently from the one handed over shows up in the log
- **System message** from the orchestration context

:::warning
The Copilot runtime comes with built-in tools that act on the machine it runs on: a shell, file reads and writes, web fetch and more. Run in a web application, they would run in the site's process for any chat user. The orchestrator therefore never makes them available, whatever `IsAllowAll` says.
:::

### 4. Configure Provider

- **BYOK mode**: The provider type, base URL, and API key are set on the session config from `CopilotOptions`.
- **OAuth mode**: The GitHub access token is the profile's, or else the stored token of the person the run acts as; a service identity or a visitor gets only the profile's. It was resolved before the tools were loaded: without one, the run was refused then, and neither the tools nor the runtime were started (see [GitHub OAuth Mode](#github-oauth-mode)).

### 5. Describe MCP Servers

If MCP server connections are present in the orchestration context, their names are added to the system message. Their endpoints, commands and arguments are never written there. The connections are not configured on the Copilot session itself: the session reaches them through the `mcp_invoke` system tool, which is limited to the connections and tools the request selected.

### 6. Create Client and Session

A `CopilotClient` and `Session` are created using the GitHub Copilot Extensions SDK with the assembled configuration, isolated from the host as described below.

#### Isolation from the host

Every Copilot runtime the orchestrator starts, for a session or for listing models, is kept apart from the site and from other requests:

- **Server mode.** The client runs in the SDK's `CopilotClientMode.Empty` mode. Custom instructions, file hooks, custom agents, skills, plugins, config discovery, git context and the cross-session store are never loaded from the host or the organization, and the session skips embedding retrieval, whose cache a runtime shares across its sessions.
- **A folder per request.** Each request gets a new, empty folder with a random `crestapps-copilot-*` name directly under the temporary folder, created in one step. On Linux and macOS it is created with mode 700, and creating it fails if the name exists. On Windows a folder created the usual way would inherit the temporary folder's permissions, so it is created with its own access list in the same step: inheritance is turned off and only the account the site runs as has access (full control). Its name carries 128 random bits, a name that exists already is refused, and the new folder is checked to be empty and to have that access list; otherwise it is deleted and the run fails. It is the runtime's base directory (`COPILOT_HOME`), working directory and temporary folder, and it is deleted afterwards, also when the run fails or is cancelled (a folder that cannot be deleted is left behind and logged).
- **A separate process over stdio.** The runtime always runs as a child process over stdio. The `COPILOT_SDK_DEFAULT_CONNECTION=inprocess` environment variable has no effect: the in-process transport would share one runtime, one `COPILOT_HOME`, one token and the site's whole environment across the users of the site.
- **An allow-listed environment.** The runtime process does not inherit the site's environment. It gets only these variables of the host, with their values: `PATH`; the locale and time zone `LANG`, `LANGUAGE`, `LC_ALL`, `LC_CTYPE`, `LC_COLLATE`, `LC_MESSAGES`, `LC_MONETARY`, `LC_NUMERIC`, `LC_TIME` and `TZ` (other `LC_*` variables, which a client can set over SSH, are left out); the Windows variables `SystemRoot`, `windir`, `SystemDrive`, `ComSpec`, `PATHEXT`, `ProgramData`, `ProgramFiles`, `ProgramFiles(x86)`, `CommonProgramFiles`, `PROCESSOR_ARCHITECTURE`, `NUMBER_OF_PROCESSORS`, `USERNAME` and `COMPUTERNAME`; `COPILOT_CLI_PATH`; and the proxy and certificate settings `HTTP_PROXY`, `HTTPS_PROXY`, `NO_PROXY`, `http_proxy`, `https_proxy`, `no_proxy`, `ALL_PROXY`, `all_proxy`, `NODE_USE_ENV_PROXY`, `NODE_USE_SYSTEM_CA`, `NODE_EXTRA_CA_CERTS`, `SSL_CERT_FILE` and `SSL_CERT_DIR`. `HOME`, `USERPROFILE`, `APPDATA`, `LOCALAPPDATA`, `XDG_CONFIG_HOME`, `XDG_CACHE_HOME`, `XDG_DATA_HOME`, `XDG_STATE_HOME`, `TEMP`, `TMP` and `TMPDIR` point at the request's folder, so what the runtime writes there is deleted with it. `HOMEDRIVE` and `HOMEPATH`, which point at the real home folder, are left out, and so is `GH_HOST`: the GitHub sign-in is made against github.com, so a `gh` CLI host setting must not send the tokens of github.com accounts to another host. The SDK adds the token it is given and `COPILOT_HOME`. No other variable reaches the runtime, so `GITHUB_TOKEN`, `GH_TOKEN`, `COPILOT_GITHUB_TOKEN`, `NODE_OPTIONS` and the site's other secrets never do.
- **Operator settings are trusted.** The proxy variables (`HTTP_PROXY`, `HTTPS_PROXY`, `ALL_PROXY` and their lower-case forms, whose addresses may carry a user name and password), `COPILOT_CLI_PATH`, `NODE_EXTRA_CA_CERTS`, `SSL_CERT_FILE` and `SSL_CERT_DIR` are passed to the runtime as the operator set them. They are trusted configuration of the host: whoever can set them for the site's process decides which runtime runs, which proxy sees its traffic and which certificate authorities it trusts.
- **Only the token it is given.** `UseLoggedInUser` is always `false`, so the runtime never signs in with stored Copilot tokens or the `gh` CLI login of the account the site runs as.

### 7. Execute Streaming

The session is executed and streaming updates are yielded back through the `IAsyncEnumerable<StreamingChatCompletionUpdate>` return type, matching the standard `IOrchestrator` contract.

A session that the runtime has not reported idle or failed within `CopilotOptions.SessionTimeout` (15 minutes unless you set it; more than zero and at most one day) of its start fails with a `TimeoutException`, which is logged, counted as a failure and answered with the generic error message, and the runtime process and the request's folder are cleaned up.

```
┌──────────────────────────────────────────────────┐
│              OrchestrationContext                 │
└──────────────┬───────────────────────────────────┘
               │
               ▼
┌──────────────────────────────────────────────────┐
│  0. Resolve the OAuth token                      │
│     (none in OAuth mode → refused, no tool read) │
│  1. IToolRegistry → Load offered tools           │
│     (MCP tools only through mcp_invoke)          │
│  2. Wrap in ServiceInjectedAIFunction            │
│  3. Build SessionConfig (model, tools, system)   │
│     (custom:* only; builtin:*, mcp:* excluded)   │
│  4. Configure provider (BYOK)                    │
│  5. Name MCP servers in the system message       │
│  6. Create CopilotClient + Session               │
│  7. Execute streaming → yield updates            │
└──────────────────────────────────────────────────┘
```

## Messages during an answer

A message the user sends with **Send now** while Copilot works stops the answer and starts a new turn. It cannot join the running answer as it does with the other orchestrators, because the Copilot SDK runs the tools itself and its answer reaches the chat in one piece. See [Messages sent while the AI answers](../core/chat.md#messages-sent-while-the-ai-answers).

## MCP Integration

The Copilot orchestrator handles MCP differently from the [default orchestrator](./index.md):

| Aspect | Default Orchestrator | Copilot Orchestrator |
|--------|---------------------|---------------------|
| **MCP tool discovery** | Framework resolves MCP tools through `McpToolRegistryProvider` | The model finds them through the `mcp_invoke` system tool |
| **MCP tool invocation** | Framework invokes MCP tools through the tool registry | Through `mcp_invoke`; MCP tools the runtime discovers itself are excluded |
| **Tool registry** | MCP tools appear in `IToolRegistry` | MCP tools are **excluded** from the tools handed to the session |
| **MCP server config** | Managed by framework | Only the connection names are written in the system message |

This means:

- The Copilot orchestrator reaches MCP servers only through `mcp_invoke`, never through MCP servers of its own.
- The AI Profile configuration decides which tools and MCP connections a request could use; the access gate keeps the ones its caller may use, and checks each call again.
