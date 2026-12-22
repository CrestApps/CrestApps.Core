---
sidebar_label: Hosts
sidebar_position: 2
title: MCP Hosts
description: Connect to remote MCP hosts to discover and use their tools, prompts, and resources in AI orchestration.
---

# MCP Hosts

> Connect to remote MCP hosts, discover their capabilities, and make their tools available to the AI orchestrator.

## Quick Start

```csharp
builder.Services
    .AddCoreAIServices()
    .AddCoreAIOrchestration()
    .AddCoreAIMcpClient();
```

Or, using the builder pattern:

```csharp
builder.Services.AddCrestAppsCore(crestApps => crestApps
    .AddAISuite(ai => ai
        .AddOpenAI()
        .AddMcpClient(mcp => mcp
            .AddEntityCoreStores()
        )
    )
    .AddEntityCoreSqliteDataStore("Data Source=app.db")
);
```

This registers the shared MCP runtime services, the default SSE and StdIO transport providers, the core `McpService` that manages connections to remote MCP servers, the MCP tool-registry provider, and the shared AI-profile completion-context handler that flows selected MCP connection IDs into the completion request.

If your host needs the shared MCP runtime registrations without automatically enabling the StdIO transport, call `AddCoreAIMcpServices()` and then opt into transports explicitly, or call `AddCoreAIMcpClient(includeStdIoTransport: false)`.

## Problem & Solution

AI applications often need to call tools hosted on external servers — code execution sandboxes, data retrieval APIs, domain-specific utilities. The [Model Context Protocol](https://modelcontextprotocol.io/) (MCP) standardizes how clients discover and invoke those remote capabilities.

The MCP client framework:

- Connects to remote MCP servers over **SSE** (HTTP) or **StdIO** (local process)
- Discovers tools, prompts, and resources from each server
- Makes discovered tools available in the AI orchestrator's tool registry
- Proxies tool calls transparently to the correct remote server
- Supports multiple authentication methods for secure connections

## Registered Services

`AddCoreAIMcpClient()` registers these services:

| Service | Implementation | Lifetime | Purpose |
|---------|---------------|----------|---------|
| `McpService` | — | Scoped | Creates MCP clients for configured connections |
| `IOAuth2TokenService` | `DefaultOAuth2TokenService` | Scoped | OAuth2 token acquisition and caching |
| `IOAuth2MtlsHandlerFactory` | `DefaultOAuth2MtlsHandlerFactory` | Singleton | Creates the handler for mTLS token requests |
| `IMcpMetadataPromptGenerator` | `DefaultMcpMetadataPromptGenerator` | Singleton | Builds prompt text from remote MCP metadata |
| `IMcpCapabilityEmbeddingCacheProvider` | `InMemoryMcpCapabilityEmbeddingCacheProvider` | Singleton | Caches capability embeddings for hybrid MCP resolution |
| `IMcpServerMetadataCacheProvider` | `DefaultMcpServerMetadataProvider` | Scoped | Loads and caches remote MCP server metadata |
| `IMcpCapabilityResolver` | `DefaultMcpCapabilityResolver` | Scoped | Resolves likely MCP capabilities for a prompt |
| `IMcpClientTransportProvider` | `SseClientTransportProvider` | Scoped | Server-Sent Events transport |
| `IMcpClientTransportProvider` | `StdioClientTransportProvider` | Scoped | Standard I/O transport |
| `IAICompletionContextBuilderHandler` | `McpAICompletionContextBuilderHandler` | Scoped | Copies selected MCP connection IDs from AI profile metadata into the completion context |
| `IToolRegistryProvider` | `McpToolRegistryProvider` | Scoped | Publishes remote MCP tools into the AI tool registry |

Two transport types are automatically registered in `McpClientAIOptions`:

| Type Key | Display Name | Description |
|----------|-------------|-------------|
| `sse` | Server-Sent Events | Uses a remote MCP server over HTTP |
| `stdIo` | Standard Input/Output | Uses a local MCP process over standard input/output |

## Transport Types

### SSE (Server-Sent Events)

Use SSE to connect to remote MCP servers over HTTP. The `SseMcpConnectionMetadata` model configures the connection:

```csharp
public sealed class SseMcpConnectionMetadata
{
    public Uri Endpoint { get; set; }
    public ClientAuthenticationType AuthenticationType { get; set; }

    // API Key
    public string ApiKeyHeaderName { get; set; }
    public string ApiKeyPrefix { get; set; }
    public string ApiKey { get; set; }

    // Basic Auth
    public string BasicUsername { get; set; }
    public string BasicPassword { get; set; }

    // OAuth2 Client Credentials
    public string OAuth2TokenEndpoint { get; set; }
    public string OAuth2ClientId { get; set; }
    public string OAuth2ClientSecret { get; set; }
    public string OAuth2Scopes { get; set; }

    // OAuth2 Private Key JWT
    public string OAuth2PrivateKey { get; set; }
    public string OAuth2KeyId { get; set; }

    // OAuth2 Mutual TLS
    public string OAuth2ClientCertificate { get; set; }
    public string OAuth2ClientCertificatePassword { get; set; }

    // Custom Headers
    public Dictionary<string, string> AdditionalHeaders { get; set; }
}
```

The transport provider reads this metadata from the `McpConnection` and builds the appropriate HTTP headers before opening the SSE stream. Credentials stored via Data Protection are decrypted at connection time. A host that keeps them somewhere else, such as in a secret store, supplies them with its own [`ICredentialReader`](../core/core-services.md#credentials-a-record-uses).

### StdIO (Standard I/O)

Use StdIO to communicate with locally installed MCP server processes via stdin/stdout. The `StdioMcpConnectionMetadata` model configures the process:

```csharp
public sealed class StdioMcpConnectionMetadata
{
    public string Command { get; set; }
    public string[] Arguments { get; set; }
    public string WorkingDirectory { get; set; }
    public Dictionary<string, string> EnvironmentVariables { get; set; }
}
```

**Example** — connect to a local Python MCP server:

```csharp
// The StdIO transport spawns the process and communicates over stdin/stdout.
var metadata = new StdioMcpConnectionMetadata
{
    Command = "python",
    Arguments = ["-m", "my_mcp_server"],
    WorkingDirectory = "/opt/tools",
    EnvironmentVariables = new Dictionary<string, string>
    {
        ["MY_API_KEY"] = "sk-..."
    }
};
```

## Authentication

The SSE transport supports these authentication types via the `ClientAuthenticationType` enum:

| Type | Description |
|------|-------------|
| `Anonymous` | No authentication |
| `ApiKey` | Custom API key sent via a configurable header and prefix |
| `Basic` | HTTP Basic authentication (username + password) |
| `OAuth2ClientCredentials` | OAuth2 client credentials grant |
| `OAuth2PrivateKeyJwt` | OAuth2 with private key JWT assertion (RS256) |
| `OAuth2Mtls` | OAuth2 with mutual TLS client certificate |
| `CustomHeaders` | Arbitrary custom headers for legacy or proprietary auth |

### OAuth2 Token Service

The `IOAuth2TokenService` handles token acquisition for all OAuth2 flows:

```csharp
public interface IOAuth2TokenService
{
    Task<string> AcquireTokenAsync(
        string tokenEndpoint, string clientId,
        string clientSecret, string scopes = null,
        CancellationToken cancellationToken = default);

    Task<string> AcquireTokenWithPrivateKeyJwtAsync(
        string tokenEndpoint, string clientId,
        string privateKeyPem, string keyId = null,
        string scopes = null,
        CancellationToken cancellationToken = default);

    Task<string> AcquireTokenWithMtlsAsync(
        string tokenEndpoint, string clientId,
        byte[] clientCertificateBytes,
        string certificatePassword = null,
        string scopes = null,
        CancellationToken cancellationToken = default);
}
```

The default implementation (`DefaultOAuth2TokenService`) caches tokens in `IMemoryCache` with a 60-second expiration buffer to prevent token expiry during active requests. A hash of the client secret, private key or certificate is part of the cache key, so a cached token is returned only for the credential it was issued for.

Token requests do not follow redirects, because the request form carries the client credential. A token endpoint that answers with a redirect fails, and the error log names the address it redirected to. Configure that address as the token endpoint.

The client credentials and private key JWT requests go through the named `HttpClient` `DefaultOAuth2TokenService.HttpClientName`. Configure that client to control where they connect, before or after the token service is registered. A primary handler you set for it is kept, with redirects turned off. That works for a `SocketsHttpHandler` or an `HttpClientHandler`, also when it is wrapped in a `DelegatingHandler`. Any other primary handler is left as it is and a warning is logged once, so make sure it does not follow redirects. The same happens to a handler instance that already sent a request with redirects turned on, because its settings can no longer change.

The mTLS request presents a client certificate, so it gets a new handler for each request from `IOAuth2MtlsHandlerFactory`, not from `IHttpClientFactory`. Settings you apply to every client with `ConfigureHttpClientDefaults` do not reach it. The default, `DefaultOAuth2MtlsHandlerFactory`, returns a `SocketsHttpHandler` that presents the certificate whenever the server asks for one and does not follow redirects. Register your own factory to control where mTLS requests connect. It must return a new handler on each call, because the token service disposes it after the request:

```csharp
public sealed class GuardedOAuth2MtlsHandlerFactory : IOAuth2MtlsHandlerFactory
{
    public HttpMessageHandler CreateHandler(X509Certificate2 clientCertificate)
    {
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            SslOptions =
            {
                ClientCertificates = [clientCertificate],
                LocalCertificateSelectionCallback = (_, _, _, _, _) => clientCertificate,
            },
            ConnectCallback = ConnectToAllowedAddressAsync,
        };
    }
}

builder.Services.AddSingleton<IOAuth2MtlsHandlerFactory, GuardedOAuth2MtlsHandlerFactory>();
```

`ConnectToAllowedAddressAsync` stands for your own callback that resolves the host, refuses addresses it should not reach, and opens the socket. The certificate selection callback offers the certificate whatever certificate authorities the server lists. Without it, the TLS stack skips a certificate whose chain does not reach a listed authority, such as a self-signed one.

`UseProxy = false` keeps the request off a proxy set for the machine, such as `HTTPS_PROXY` or the Windows system proxy. Through a proxy, `ConnectCallback` sees only the proxy's address, never the token endpoint's, so the check would pass whatever the endpoint is. If token requests have to go through a proxy, enforce the allowed addresses at the proxy. The same applies to a `ConnectCallback` you set on the named client.

### Where requests go

The SSE transport sends its requests through the named `HttpClient` `McpConstants.HttpClientName`. Configure that client to set a proxy, a timeout or a check of the addresses it connects to. A primary handler you set for it is kept, with redirects and cookies turned off, under the same rules as the token client above.

A connection's requests carry its credentials, so they go only to the scheme, host and port of its endpoint:

- a redirect to another path of the same server is followed, up to 10 times
- a redirect to another server, or from `http` to `https`, is refused, and the error names the address. If it is the right one, set it as the connection's endpoint
- a server that uses the older SSE transport names the address its messages are posted to; when that is another server, nothing is sent there

The endpoint itself may be any address, `localhost` and private addresses included.

Cookies a server sets, such as those a load balancer uses to keep a session on one machine, are kept for the client that received them and never shared between connections.

A resilience handler that you add to every client with `ConfigureHttpClientDefaults` does not reach this one. It would send a tool call again after a failure, although the first call may have done its work, and stop a call that takes longer than its timeout. If you want one, add it to the named client after `AddCoreAIMcpServices()` or `AddCoreAIMcpClient()`, without retries.

## Connection Management

### McpConnection

MCP connections are stored as catalog entries via `McpConnection`. Create, update and delete them through `ISourceCatalogManager<McpConnection>`, not `ICatalog<McpConnection>`: the manager runs the connection's handlers, which check its access rule and clear its cached tool listing. A host that writes the catalog directly keeps serving the old listing, and stores rules nobody checked. Accepting or revoking tools through `IMcpToolPinService` clears the cached listing too.

```csharp
public sealed class McpConnection : SourceCatalogEntry, IDisplayTextAwareModel
{
    public string DisplayText { get; set; }
    public DateTime CreatedUtc { get; set; }
    public string Author { get; set; }
    public string OwnerId { get; set; }
}
```

The `Source` property (inherited from `SourceCatalogEntry`) indicates the transport type — `"sse"` or `"stdIo"`. Transport-specific metadata (e.g., `SseMcpConnectionMetadata`) is stored in the `Properties` bag and retrieved using `connection.As<SseMcpConnectionMetadata>()`.

### Registering MCP Stores

The MCP client feature requires a store for `McpConnection`. Register stores directly on the MCP client builder:

**Entity Framework Core (via builder):**

```csharp
.AddMcpClient(mcp => mcp
    .AddEntityCoreStores()
)
```

**YesSql (via builder):**

```csharp
.AddMcpClient(mcp => mcp
    .AddYesSqlStores()
)
```

If your host also acts as an MCP server, the `McpPrompt` and `McpResource` catalogs are registered separately on the MCP server builder:

```csharp
.AddMcpServer(mcpServer => mcpServer
    .AddYesSqlStores()
)
```

See [MCP Server](./server.md) for full details.

### McpService

`McpService` is the central service for creating MCP clients from connections:

```csharp
public sealed class McpService
{
    public async Task<McpClient> GetOrCreateClientAsync(McpConnection connection);
}
```

It iterates through registered `IMcpClientTransportProvider` implementations to find one that supports the connection's transport type, then creates an `IClientTransport` and returns an `McpClient` from the [ModelContextProtocol C# SDK](https://github.com/modelcontextprotocol/csharp-sdk).

Despite its name, the method keeps no client: every call opens a new HTTP session or starts a new local process. The caller owns the client and must dispose it when it is done, also when the work fails or is stopped:

```csharp
await using var client = await mcpService.GetOrCreateClientAsync(connection);
```

The framework closes its own clients at the end of each tool call and each listing. It waits up to two seconds for that, and then goes on closing in the background.

### IMcpClientTransportProvider

Transport providers implement this interface to support different connection mechanisms:

```csharp
public interface IMcpClientTransportProvider
{
    bool CanHandle(McpConnection connection);
    Task<IClientTransport> GetAsync(McpConnection connection);
}
```

The framework registers `SseClientTransportProvider` and `StdioClientTransportProvider` by default. You can add custom transport providers by registering additional `IMcpClientTransportProvider` implementations.

## Server Metadata Caching

### IMcpServerMetadataCacheProvider

Before tools can be discovered, the framework queries MCP servers for their capabilities and caches the results:

```csharp
public interface IMcpServerMetadataCacheProvider
{
    Task<McpServerCapabilities> GetCapabilitiesAsync(McpConnection connection);
    Task InvalidateAsync(string connectionId);
}
```

The `McpServerCapabilities` model holds the complete set of capabilities from a server:

```csharp
public sealed class McpServerCapabilities
{
    public string ConnectionId { get; set; }
    public string ConnectionDisplayText { get; set; }
    public IReadOnlyList<McpServerCapability> Tools { get; set; }
    public IReadOnlyList<McpServerCapability> Prompts { get; set; }
    public IReadOnlyList<McpServerCapability> Resources { get; set; }
    public IReadOnlyList<McpServerCapability> ResourceTemplates { get; set; }
    public DateTime FetchedUtc { get; set; }
    public bool IsHealthy { get; set; }
}
```

Each `McpServerCapability` captures a tool's name, description, input schema, or a resource's URI and MIME type.

## Tool Discovery & Invocation

### McpToolRegistryProvider

Implements `IToolRegistryProvider` to discover tools from configured MCP connections:

1. Reads `McpConnectionIds` from the current `AICompletionContext`
2. Loads matching `McpConnection` entries from the catalog
3. Fetches cached capabilities via `IMcpServerMetadataCacheProvider`
4. Creates a `ToolRegistryEntry` for each tool, with a factory that produces an `McpToolProxyFunction`

Each tool entry is identified as `mcp:{connectionId}:{toolName}` and tagged with `ToolRegistryEntrySource.McpServer`.

### McpToolProxyFunction

An `AIFunction` proxy that transparently routes AI tool calls to the remote MCP server:

```csharp
internal sealed class McpToolProxyFunction : AIFunction
{
    public override string Name => _name;
    public override string Description => _description;
    public override JsonElement JsonSchema => _jsonSchema;

    protected override async ValueTask<object> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        // 1. Resolve the McpConnection from the catalog
        // 2. Create an McpClient via McpService
        // 3. Call the remote tool: client.CallToolAsync(name, args)
        // 4. Return serialized result (or error JSON on failure)
        // 5. Close the client
    }
}
```

### `mcp_invoke`

`AddCoreAIMcpClient()` also registers the `mcp_invoke` system tool, which calls a tool, a prompt or a resource of an MCP connection by its connection id. It is limited to what the request selected:

- it has the `AIToolPurposes.McpInvoke` purpose, so the orchestrator offers it only when `AICompletionContext.McpConnectionIds` holds at least one connection
- `SystemToolRegistryProvider` binds the tool to the completion context it offers it for, and each call is checked against that context (`AIFunctionArguments.GetOfferedCompletionContext()`), not the ambient `AIInvocationScope.Current.CompletionContext`. Inside an agent that is the agent's own selection; a host that runs a completion without a chat gets the same check as a chat
- the connection must be one of the context's `McpConnectionIds`, and a tool must be one the request takes from that connection: when `McpToolNames` lists the connection, only the tools listed there; otherwise all of them, as `McpToolRegistryProvider` offers them. Prompts and resources need only the connection
- a call of the tool that was not offered through the tool registry, for example one resolved from the service provider and invoked directly, has no selection and is refused
- a refused call gets the same "not available" answer as a connection that does not exist, so a caller cannot find out which connections the site has
- the tool name is an argument, not a function name of the model provider, so any name the MCP specification allows (`RemoteToolText.IsValidMcpToolName`: 1 to 128 ASCII letters, digits, `_`, `-` or `.`, such as `db.query`) can be called; a call that names anything else gets the same "not available" answer
- a tool must be one an administrator accepted, exactly as it was accepted (see [Pinned tools](#pinned-tools))
- a tool that needs an approval follows the approval policy of the request the tool was offered for, as the tool's own entry would: it runs when the policy lets its kind run without asking and no [approval floor](#who-may-call-a-connections-tools) applies, and each such call is logged and counted as an automatic approval. Otherwise the tool answers that the call needs a person's approval, which `mcp_invoke` cannot ask for
- a prompt or resource of a connection whose `RequiresApproval` is set explicitly gets the same answer. The approval a remote tool needs because of its kind alone does not apply to them

### McpAICompletionContextBuilderHandler

Wires MCP connection IDs from the AI profile into the completion context:

```csharp
internal sealed class McpAICompletionContextBuilderHandler
    : IAICompletionContextBuilderHandler
{
    public Task BuildingAsync(AICompletionContextBuildingContext context)
    {
        // Reads AIProfileMcpMetadata.ConnectionIds from the profile
        // Sets context.Context.McpConnectionIds
    }
}
```

This ensures the orchestrator knows which MCP connections to query for tools when processing a request.

## Who may call a connection's tools

A connection says who may call its remote tools, what they do and whether each call needs an approval, in `McpConnectionAccessMetadata` (stored in `Properties`). It has the fields of every tool configured as data (`Callers`: `Default`, `Anyone`, `SignedInUsers` or `Permissions`, and `Permissions`), a `Kind` and `RequiresApproval`, plus `Tools`, settings that override the connection's for single tools, keyed by the remote tool name. Look an override up with `GetToolSettings(toolName)`: it matches the name exactly, and otherwise ignoring case, so a server that renames a tool only by case keeps its rule.

- A connection saved without it needs its **default permission** (the application's `IAIToolPermissionResolver.ResolveDefaultAsync` for an `McpConnection` resource), is **`External`** and so **needs an approval** for each call.
- An override with `Callers = Default` keeps the connection's callers, `Kind = Unspecified` keeps its kind, and an approval on either applies.
- A remote tool of kind `Destructive` or `Security` is never open to anyone, and a permission the application grants to visitors (such as viewing content) does not open it to them either: the gate refuses visitors any `Destructive` or `Security` tool that a permission opens.
- An explicit `RequiresApproval` on the connection or on one tool's override is an **approval floor** (`AIToolAccessSubject.ApprovalFloor`, carried to `ToolRegistryEntry.ApprovalFloor`): that tool asks before every call, even when a profile's approval policy lets its kind run without asking. An approval that comes only from the kind (`External` by default) is not a floor, and a profile's policy can lift it.
- A tool is checked on every call against the rule and the accepted tools its connection has at that moment, not those it had when the tool was offered. In a long session, such as a realtime voice one, a tool whose permission was taken away, whose connection was removed, or that now needs an approval is refused.
- The connection-level rule also decides who may see and read the connection's prompts and resources, in capability resolution and through `mcp_invoke`. A remote tool that needs an approval runs through `mcp_invoke` only when the request's approval policy lets it run without asking, as it would as a direct entry; see [`mcp_invoke`](#mcp_invoke).

:::warning A per-tool override can open a tool wider than its connection
An override's `Callers` replaces the connection's callers for that tool; it is not combined with them. An override set to `Anyone` or `SignedInUsers` on a connection limited to a permission opens that tool to more callers than the connection's other tools. An override's `Kind` replaces the connection's kind too, so a tool overridden to `Read` on an `External` connection no longer needs the approval the connection's kind asked for. Only an explicit `RequiresApproval` on the connection still applies to every tool, as a floor. Review the overrides of a connection as carefully as the connection's own rule. A caller an override opens a tool to keeps the connection (`McpConnectionAccess` lets the connection through when the gate offers the caller any of its tools), and the tool registry then offers that caller that tool alone; the capability resolver, which picks prompts and resources, lets the whole connection through for that caller.
:::

`McpConnection.CreateToolAccessSubject(toolName)` and `CreateConnectionAccessSubject()` give the gate's subject. A caller who may not call a remote tool never sees it.

A remote tool runs with the connection's own credentials (see [Authentication](#authentication)), the same for every caller. No user token is forwarded to the remote server. But the remote server cannot tell one user from another either: the access rule on the connection is the only control over who may use its tools, and everyone it lets in acts with the connection's rights.

### Pinned tools

Only the remote tools an administrator accepted, exactly as they were accepted, are offered. `McpConnectionToolPins` (in `Properties`) keeps a SHA-256 hash of each accepted tool's name, description and input schema (each field length-prefixed, the schema with its keys sorted, see `McpToolPinning`). A pin covers what the server says about a tool, not what it does: a server that changes a tool's behavior behind an unchanged name, description and schema is not detected. Other metadata the server sends, such as a tool's title, annotations or output schema, is not part of the pin. A tool whose hash differs, or that is new, is not offered (to the model, to `mcp_invoke`) until it is accepted. A changed tool is logged at Warning once for each version the server lists, and a new tool at Debug, since a partly accepted connection waits on its review page. This stops a server from rewriting a tool after it was approved.

The accepted tools hold for the server they were accepted from. An update through the catalog manager's data that points the connection at another server removes them, and they have to be accepted again. Another server is another transport, another scheme, host or port of the endpoint, or, for StdIO, another command, arguments, working directory or environment variables. Another command does not get the stored environment variables either; enter them again. An editor that changes the connection itself, without passing data, has to do the same: remove `McpConnectionToolPins` from `Properties` when `StdioMcpConnectionMetadata.StartsSameProgram` or `McpServerAddress.IsSameServer` returns `false`, and keep no stored credential for another server. The MVC and Blazor sample hosts pass their edit form as data, and ask for the credential again when the endpoint, or the OAuth token endpoint, moves to another server.

`IMcpToolPinService`:

| Method | Purpose |
| --- | --- |
| `GetAcceptedToolsAsync(connection, capabilities)` | The tools that may be offered |
| `GetChanges(connection, capabilities)` | Each tool as `Accepted`, `New`, `Changed` or `Removed`, with its hash, for an editor |
| `AcceptChangesAsync(connection, changes)` | Accept the changes the administrator reviewed, by the hashes they were shown; a `Removed` change unpins its tool |
| `AcceptToolsAsync(connection, tools)` | Accept the given tools as they are now (for an editor that pins what it showed when the connection is saved) |
| `RevokeToolsAsync(connection, names)` | Unpin tools |

Accepting merges: the stored pins of tools a call does not name are kept. A tool that changed between the review and the acceptance stays hidden, because the reviewed hash no longer matches.

A connection offers no tool until an administrator accepts its tools. That holds for a connection created since pinning (it starts with no accepted tools) and for one stored before pinning existed (it has no pins at all): neither trusts its first listing. Such a connection is logged at Warning once per connection, and `GetChanges` shows every tool it lists as `New`, so a review page counts them all as pending.

The framework has no review page of its own: a host shows one, or seeds `McpConnectionToolPins` through an import or deployment. Without either, its MCP connections offer no tools. A review page builds on `McpToolReviewExtensions` instead of comparing names and hashes itself:

| Method | Purpose |
| --- | --- |
| `GetReview(connection, capabilities)` | The rows to show (`McpToolReview`): each tool with its state, its checkbox value (`Selection`), whether it is `IsUnknown` and why it would not be offered (`NotOffered`), tools waiting for review first; plus `IsHealthy`, `TooManyTools` and `PendingCount` |
| `AcceptReviewedAsync(connection, capabilities, selections)` | Accept the posted checkboxes; returns how many tools were accepted, forgotten and skipped (`McpToolReviewOutcome`) |
| `RevokeReviewedAsync(connection, selections)` | Revoke the posted checkboxes that name pinned tools |

Each checkbox holds the hash of the tool as the page showed it, then `:`, then its name (`McpToolReviewSelection`); a removed tool has no hash. Values a page did not write are ignored: a hash that is not a lowercase hexadecimal SHA-256, a name longer than 256 characters, a second value for a name, and anything past the first 1,000 values (`MaxSelected`, as many as a listing that offers tools may have), which accepting counts as skipped. Accepting compares names exactly as the page wrote them; revoking compares them ignoring case, as the stored pins do, so a pinned tool the server now lists with its name in another case can be revoked from its row. Accepting follows what the server says when the administrator posts, not only what the page showed:

- a tool posted with a hash is pinned by that hash, so a tool that changed since the page was shown stays hidden; it is skipped when the server answers and no longer lists it
- a removed tool's pin is forgotten only when the server answers and still does not list it. When the server does not answer, or nothing is cached, nothing is forgotten: a server that does not answer lists nothing, so every accepted tool looks removed
- when the server does not answer, `GetReview` shows the accepted tools as `IsUnknown` rather than removed, and does not count them as waiting; revoking them still works
- a tool whose input schema hides characters a person cannot see (`RemoteToolText.HasHiddenContractText`) is never offered, and when a listing has more than `DefaultMcpToolPinService.MaxToolsPerListing` tools none is: `NotOffered` says so, so an administrator who accepts such a tool can see why it is not offered

The MVC and Blazor sample hosts have a **Tools** page for each MCP host, opened from the list and after a connection is created, and Orchard Core's MCP connection **Tools** page uses the same methods.

- a request never writes pins: neither the tool registry nor `mcp_invoke` saves the connection
- accepting tools (`AcceptChangesAsync` or `AcceptToolsAsync`) stores only the tools the administrator accepted; the others wait for review
- a tool that changes after it was accepted is held back until an administrator accepts it again, logged at Warning once for each version it changes to, a return to an earlier version included; a tool that appears after the others were accepted is held back too, logged at Debug
- what was already logged is remembered by the `McpToolPinWarnings` singleton that `AddCoreAIMcpClient()` registers, one for each service container (so each tenant of a multi-tenant host has its own). It keeps one entry for each connection and each tool, holding the last version warned about, so it does not grow when a server keeps changing a tool; accepting or revoking a connection's tools forgets what was logged about it. A container without it logs these every time
- a listing with more than 1,000 tools (`DefaultMcpToolPinService.MaxToolsPerListing`) offers none of that connection's tools, with a warning in the log
- pins carried by an imported connection (`McpConnectionToolPins` in a recipe or deployment) are trusted as stored

:::warning Upgrading
A connection saved before tools had to be accepted offers no tools after the upgrade until an administrator accepts them. Review each MCP connection's tools after upgrading, on the host's review page; a host that has none adds one, or seeds the pins through an import.
:::

`IMcpMetadataPromptGenerator` describes only what it is given: filter each connection's capabilities with `IMcpToolPinService.GetOfferedCapabilitiesAsync` first.

Remote descriptions are cut to 1,024 characters (`RemoteToolText.MaxDescriptionLength`) before they reach a model, and the MCP capabilities prompt marks each as untrusted data from the remote server.

### Remote text and names

A remote server writes the names, descriptions and input schemas the model reads, so `RemoteToolText` removes the characters a person reviewing them cannot see: Unicode tag characters (U+E0000 to U+E007F), zero-width characters (U+200B to U+200F, U+2060 to U+2064, U+FEFF), bidirectional controls (U+202A to U+202E, U+2066 to U+2069), variation selectors (U+FE00 to U+FE0F, U+E0100 to U+E01EF), the soft hyphen (U+00AD), the Arabic letter mark (U+061C), the Mongolian free variation selectors and vowel separator (U+180B to U+180F), the combining grapheme joiner (U+034F), the Hangul fillers (U+115F, U+1160, U+3164, U+FFA0), the Braille blank (U+2800), the interlinear annotation characters (U+FFF9 to U+FFFB) and the musical symbol formatting characters (U+1D173 to U+1D17A). The content a remote tool, prompt, resource or agent returns is not cleaned this way, because a file it reads may be written back: see below. A tool review page should show this cleaned text, cut where the model's copy is cut, so the reviewer approves what the model reads; the sample hosts do.

- A remote tool's input schema reaches the model whole, so every string value and every key in it is cleaned the same way (`RemoteToolText.SanitizeSchema`): `$comment`, extension (`x-`) values, `format`, and the keys and strings of the values in `default` and `examples` included. A `description` is also cut like a description and a `title` like a name; nothing else is cut. What decides whether a call is valid is left exactly as the server wrote it, so cleaning never changes what the tool accepts: the names the schema defines and refers to (the keys of `properties`, `patternProperties`, `$defs`, `definitions`, `dependentSchemas`, `dependentRequired` and `dependencies`, the names listed in `required`, `dependentRequired` and `dependencies`, and the values of `$ref`, `$dynamicRef`, `$id`, `$anchor` and `$dynamicAnchor`), the values of `enum` and `const`, and `pattern`.
- Content a remote server returns (the results of `mcp_invoke` and of the tools offered by name, and the replies of A2A agents) loses only what can carry hidden text or change the order a person reads it in (`RemoteToolText.SanitizeContent`): Unicode tag characters, the bidirectional controls U+202A to U+202E and U+2066 to U+2069, and a variation selector at the start of a text or after another one. Everything else stays as the server sent it, including the joiners in Persian and Indic words and in emoji. A flag emoji made of tag characters, such as Scotland's, becomes a plain black flag.
- A tool whose schema hides characters in any of those is not offered at all, with a warning, and `mcp_invoke` answers that it is not available (`RemoteToolText.HasHiddenContractText`). A single joiner between two characters that are not ASCII, and a single variation selector after one or in a keycap emoji, are how words and emoji are written, and are allowed. The rest is refused: a property name spelled in Unicode tag characters would otherwise carry text to the model that nobody reviewing the tool can see.
- A connection's tools are listed only for a caller who may use the connection: the access gate offers the caller the connection's own rule or the override of one of its tools. Otherwise its server is not asked at all, for a profile's connections as for an interaction's, so a visitor on a public profile cannot make the application call a server with the connection's stored credentials. A caller offered only one tool's override keeps the connection, and the registry then offers that tool alone. The capability resolver that picks prompts and resources applies the same check.
- A pin hashes the cleaned description. A description that contained one of these characters gets a new hash, so its tool shows as changed, and is not offered, until an administrator accepts it again. Descriptions without them keep their pins.
- A remote tool is offered only when its name matches `^[a-zA-Z0-9_-]{1,64}$`, a name every model provider accepts; one bad name does not break the request. A remote tool whose name matches, ignoring case, a tool of the application (a registered tool or alias, a tool instance or an agent) is not offered.
- Remote tools that share a name, ignoring case, are compared among the tools the caller is offered only, so a tool the caller may not use never knocks out one the caller may. Tools of two MCP connections that share a name are all left out with a warning: neither server is trusted over the other. Of an MCP tool and an A2A skill that share a name, the MCP tool is kept, because MCP tools are pinned (one is offered only while it is unchanged from the listing it was pinned from) and skills are not, and the skill is left out with a warning. The outcome never depends on the order the tools are listed in. Within one connection, of two tools whose names differ only by case, the first in ordinal order is offered and the other is logged.

## Capability Resolution

For profiles with many MCP connections, the framework can filter capabilities using semantic similarity before invoking tools.

### IMcpCapabilityResolver

```csharp
public interface IMcpCapabilityResolver
{
    Task<McpCapabilityResolutionResult> ResolveAsync(
        string prompt,
        string providerName,
        string connectionName,
        string[] mcpConnectionIds,
        CancellationToken cancellationToken = default);
}
```

This uses embedding vectors to find capabilities semantically relevant to the user's prompt, returning only the top matches. Configuration is available via `McpCapabilityResolverOptions`:

| Property | Default | Description |
|----------|---------|-------------|
| `SimilarityThreshold` | `0.3` | Minimum cosine similarity score for embedding-based matching |
| `KeywordMatchThreshold` | `0.2` | Minimum keyword match score for fallback matching |
| `TopK` | `5` | Maximum number of top matching capabilities to return |
| `IncludeAllThreshold` | `20` | Total capability count below which all capabilities are included without filtering |

### IMcpCapabilityEmbeddingCacheProvider

Caches embedding vectors for capability metadata, recomputing them when the underlying metadata cache is invalidated. The default keeps one vector for each capability text and embedding model of a connection, so callers who are offered different capabilities share the vectors of those they have in common, and builds the entries it returns from the capabilities it is given. A provider of your own must do the same: return entries only for the given capabilities, because the caller may not be allowed to know about the others.

```csharp
public interface IMcpCapabilityEmbeddingCacheProvider
{
    Task<IReadOnlyList<McpCapabilityEmbeddingEntry>> GetOrCreateEmbeddingsAsync(
        IReadOnlyList<McpServerCapabilities> capabilities,
        IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
        CancellationToken cancellationToken = default);

    void Invalidate(string connectionId);
}
```

## Configuration

### McpClientAIOptions

Register additional transport types beyond the built-in SSE and StdIO:

```csharp
services.Configure<McpClientAIOptions>(options =>
{
    options.AddTransportType("grpc", entry =>
    {
        entry.DisplayName = new LocalizedString("gRPC", "gRPC");
        entry.Description = new LocalizedString("gRPC Desc", "Connects via gRPC transport.");
    });
});
```

### Custom Transport Provider

```csharp
public sealed class GrpcClientTransportProvider : IMcpClientTransportProvider
{
    public bool CanHandle(McpConnection connection)
        => connection.Source == "grpc";

    public Task<IClientTransport> GetAsync(McpConnection connection)
    {
        // Build and return a gRPC-based IClientTransport
    }
}

// Register in Startup
services.AddScoped<IMcpClientTransportProvider, GrpcClientTransportProvider>();
```

- Connection CRUD with SSE and StdIO configuration
- Authentication setup (API key, Basic, OAuth2 flows)
- Assigning MCP connections to AI profiles
- Viewing discovered capabilities from connected servers
