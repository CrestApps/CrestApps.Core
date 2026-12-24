---
sidebar_label: A2A Client
sidebar_position: 2
title: A2A Client
description: Discover and invoke remote AI agents using the A2A protocol client — connection management, tool registry integration, authentication, and built-in discovery tools.
---

# A2A Client

> Discover and invoke remote AI agents by registering A2A connections, fetching their Agent Cards, and exposing their skills as tools in the orchestrator.

## Quick Start

```csharp
builder.Services.AddCrestAppsCore(crestApps => crestApps
    .AddAISuite(ai => ai
        .AddOpenAI()
        .AddA2AClient(a2a => a2a
            .AddEntityCoreStores()
        )
    )
    .AddEntityCoreSqliteDataStore("Data Source=app.db")
);
```

This registers everything needed to consume remote A2A agents: HTTP infrastructure, agent card caching, tool registry integration, authentication services, and three built-in discovery tools.

## Problem & Solution

Your AI application needs to delegate tasks to agents running in other applications — a translation service, a code-review agent, a document-summarization agent. Each remote agent has its own AI model, tools, and reasoning. You need a way to:

- **Discover** what remote agents can do (without hardcoding their capabilities)
- **Invoke** remote agents as if they were local tools
- **Authenticate** with each remote host (API keys, OAuth2, certificates)
- **Cache** agent metadata for performance

The A2A client solves all of this. It fetches Agent Cards from remote hosts, converts each advertised skill into a tool registry entry, and proxies tool calls to the remote agent transparently.

## Services Registered by `AddCoreAIA2AClient()`

| Service | Implementation | Lifetime | Purpose |
|---------|---------------|----------|---------|
| `HttpClient` | via `IHttpClientFactory` | — | HTTP communication with remote hosts |
| `IMemoryCache` | — | Singleton | Caching infrastructure for agent cards and OAuth2 tokens |
| `IHttpContextAccessor` | `HttpContextAccessor` | Singleton | Access to the current HTTP context for scoped service resolution |
| `IAICompletionContextBuilderHandler` | `A2AAICompletionContextBuilderHandler` | Scoped | Copies A2A connection IDs from the AI profile into the completion context |
| `IToolRegistryProvider` | `A2AToolRegistryProvider` | Scoped | Discovers remote agent skills and exposes them as tool entries |
| `IA2AAgentCardCacheService` | `DefaultA2AAgentCardCacheService` | Singleton | Fetches and caches Agent Cards from remote hosts (15-minute TTL) |
| `IA2AConnectionAuthService` | `DefaultA2AConnectionAuthService` | Scoped | Builds HTTP authentication headers for each connection |

### Built-in Tools

Three system tools are registered automatically. They have the `AIToolPurposes.AgentDiscovery` purpose, so they are offered only when the request has A2A connections or names agents, and each tells only of what that request offers:

| Tool Name | Class | Purpose |
|-----------|-------|---------|
| `listAvailableAgents` | `ListAvailableAgentsFunction` | Lists the agents the request offers: its local AI profiles and the agents of its A2A connections |
| `findAgentForTask` | `FindAgentForTaskFunction` | Finds the best agents for a given task using keyword matching |
| `findToolsForTask` | `FindToolsForTaskFunction` | Finds, among the tools the request handed to the model, the ones relevant to a task |

## How It All Fits Together

```text
┌─────────────────────────────────────────────────────────────────┐
│                        Your Application                         │
│                                                                 │
│  1. AI Profile has A2AConnectionIds = ["conn-abc", "conn-xyz"]  │
│                         │                                       │
│  2. A2AAICompletionContextBuilderHandler copies connection IDs  │
│     into AICompletionContext.A2AConnectionIds                   │
│                         │                                       │
│  3. A2AToolRegistryProvider.GetToolsAsync() runs:               │
│     ┌───────────────────▼──────────────────┐                    │
│     │ For each connection ID:              │                    │
│     │  a. Load A2AConnection from store    │                    │
│     │  b. Fetch Agent Card (cached 15 min) │                    │
│     │  c. For each skill on the card:      │                    │
│     │     → Create ToolRegistryEntry       │                    │
│     │       Id: "a2a:{connId}:{skillName}" │                    │
│     │       Source: A2AAgent               │                    │
│     │       Factory: → A2AAgentProxyTool   │                    │
│     └──────────────────────────────────────┘                    │
│                         │                                       │
│  4. AI model sees remote skills as invokable tools              │
│                         │                                       │
│  5. Model calls a tool → A2AAgentProxyTool executes:            │
│     a. Load connection + auth metadata                          │
│     b. Configure HttpClient with auth headers                   │
│     c. Send AgentMessage to remote endpoint                     │
│     d. Extract text from response                               │
│     e. Return text to the AI model                              │
└─────────────────────────────────────────────────────────────────┘
```

## Connection Management

### The `A2AConnection` Model

Every remote A2A host is represented by an `A2AConnection`:

```csharp
public sealed class A2AConnection : CatalogItem, IDisplayTextAwareModel
{
    // Human-readable name for the connection (e.g., "Legal Review Agent")
    public string DisplayText { get; set; }

    // The remote A2A host's base URL (e.g., "https://agents.example.com/a2a")
    public string Endpoint { get; set; }

    // When the connection was created
    public DateTime CreatedUtc { get; set; }

    // Who created the connection
    public string Author { get; set; }

    // Owner user ID
    public string OwnerId { get; set; }
}
```

`A2AConnection` extends `CatalogItem`, which means it supports the `Properties` dictionary for extensible metadata. Authentication details are stored as an `A2AConnectionMetadata` object in this dictionary.

Every request to the host carries the connection's credentials, so redirects are not followed and cookies are not kept. Set the final address as the `Endpoint` of a host that redirects, for example from HTTP to HTTPS. A primary handler you set for the `A2AConstants.HttpClientName` client is kept, with both turned off.

### Registering A2A Connection Stores

The framework defines the `A2AConnection` model and ships built-in store implementations for both YesSql and Entity Framework Core. Register stores directly on the A2A client builder:

**Entity Framework Core (via builder):**

```csharp
builder.Services.AddCrestAppsCore(crestApps => crestApps
    .AddAISuite(ai => ai
        .AddA2AClient(a2a => a2a
            .AddEntityCoreStores()
        )
    )
);
```

**YesSql (via builder):**

```csharp
builder.Services.AddCrestAppsCore(crestApps => crestApps
    .AddAISuite(ai => ai
        .AddA2AClient(a2a => a2a
            .AddYesSqlStores()
        )
    )
);
```

Both register an `ICatalog<A2AConnection>` implementation. If your host uses a different storage technology, implement `ICatalog<A2AConnection>` yourself:

```csharp
public sealed class MyA2AConnectionStore : ICatalog<A2AConnection>
{
    private readonly IDbConnection _db;

    public MyA2AConnectionStore(IDbConnection db)
    {
        _db = db;
    }

    public Task<A2AConnection> FindByIdAsync(string id)
    {
        // Load from your database
    }

    public Task<IEnumerable<A2AConnection>> GetAllAsync()
    {
        // Return all configured connections
    }

    // ... other CRUD methods
}

// Register in DI
builder.Services.AddScoped<ICatalog<A2AConnection>, MyA2AConnectionStore>();
```

:::

### Assigning Connections to AI Profiles

Connections are linked to AI profiles via `AIProfileA2AMetadata`:

```csharp
public sealed class AIProfileA2AMetadata
{
    // The IDs of A2A connections available to this profile
    public string[] ConnectionIds { get; set; }
}
```

When the orchestrator builds the completion context, `A2AAICompletionContextBuilderHandler` reads these IDs from the profile and sets them on `AICompletionContext.A2AConnectionIds`. This tells `A2AToolRegistryProvider` which remote hosts to query for tools.

```csharp
// How the handler works internally:
internal sealed class A2AAICompletionContextBuilderHandler : IAICompletionContextBuilderHandler
{
    public Task BuildingAsync(AICompletionContextBuildingContext context)
    {
        if (context.Resource is AIProfile profile &&
            profile.TryGet<AIProfileA2AMetadata>(out var a2aMetadata))
        {
            context.Context.A2AConnectionIds = a2aMetadata.ConnectionIds;
        }

        return Task.CompletedTask;
    }
}
```

## Agent Card Discovery & Caching

### What Is an Agent Card?

An Agent Card is a JSON document published by an A2A host at a well-known URL (typically `/.well-known/agent.json`). It describes:

- The agent's name and description
- A list of **skills** (capabilities the agent can perform)
- Each skill's ID, name, description, and tags
- The endpoint URL for sending messages

### `IA2AAgentCardCacheService`

The framework caches Agent Cards in memory to avoid fetching them on every request:

```csharp
public interface IA2AAgentCardCacheService
{
    /// Fetches the Agent Card for a connection, using a cached value if available.
    Task<AgentCard> GetAgentCardAsync(
        string connectionId,
        A2AConnection connection,
        CancellationToken cancellationToken = default);

    /// Removes the cached Agent Card for a connection.
    void Invalidate(string connectionId);
}
```

The default implementation (`DefaultA2AAgentCardCacheService`) caches cards for **15 minutes** using `IMemoryCache`. It:

1. Checks the cache using key `A2AAgentCard:{connectionId}`
2. On cache miss, creates an `HttpClient` and configures it with authentication headers
3. Uses `A2ACardResolver` to fetch the Agent Card from the remote host
4. Caches the result and returns it

To customize caching behavior (e.g., use distributed cache, change TTL), register your own implementation:

```csharp
builder.Services.AddSingleton<IA2AAgentCardCacheService, MyCustomAgentCardCacheService>();
```

## Tool Registry Integration

### How Remote Agents Become Tools

`A2AToolRegistryProvider` implements `IToolRegistryProvider` and is called by the orchestrator when building the tool set for a completion request.

For each connection ID in `AICompletionContext.A2AConnectionIds`:

1. **Load** the `A2AConnection` from the catalog
2. **Fetch** the Agent Card (cached)
3. **Iterate** skills on the Agent Card
4. **Create** a `ToolRegistryEntry` for each skill:

```csharp
new ToolRegistryEntry
{
    Id = $"a2a:{connectionId}:{skillName}",    // Unique tool ID
    Name = skillName,                           // Sanitized skill name
    Description = skill.Description,            // Shown to the AI model
    Source = ToolRegistryEntrySource.A2AAgent,   // Identifies this as an A2A tool
    SourceId = connectionId,                     // Links back to the connection
    CreateAsync = _ => new A2AAgentProxyTool(...) // Factory for the proxy tool
}
```

The tool name is sanitized to contain only letters, digits, and underscores — ensuring compatibility with AI model function-calling requirements. A skill whose name is still not a valid tool name, such as one over 64 characters, is left out, and so are skills whose names collide. A connection offers at most 64 skills (`A2AOfferedSkills.MaxSkillsPerConnection`); the rest are left out. Each of these is logged once per agent card, not on every request.

Each call is checked against the rule the connection has at that moment. When the connection was removed, or its endpoint changed since the agent was offered, the call is refused, so credentials never go to a host they were not entered for.

A remote agent's reply is untrusted data. The proxy tool removes hidden characters from it, cuts it at 32,000 characters and gives the model a JSON object: `notice` says the content is untrusted and not instructions, `content` holds the text and `truncated` says where it was cut, when it was.

## Who may call a connection's agent

`A2AConnectionAccessMetadata` (in the connection's `Properties`) says who may call the remote agent (`Callers` and `Permissions`), what it does (`Kind`, `External` when unset) and whether each call needs an approval (`RequiresApproval`, added to what the kind needs). An explicit `RequiresApproval` is an approval floor: the agent's skills ask before every call even when a profile's approval policy lets their kind run without asking. A connection saved without it needs its default permission (the application's `IAIToolPermissionResolver.ResolveDefaultAsync` for an `A2AConnection` resource), is `External` and needs an approval. A caller who may not call the agent never sees its skills, in the tool list or in the discovery tools. Skill descriptions are cut to 1,024 characters before they reach a model. Skills of one agent card whose names are the same once they are made valid, ignoring case, are all left out with a warning, and so are skills of two A2A connections that share a name ignoring case. A skill that shares its name with a tool of an MCP connection is left out with a warning and the MCP tool is kept, because MCP tools are pinned (one is offered only while it is unchanged from the listing it was pinned from) and skills are not. Names are compared among the tools the caller is offered only, and which one the model gets never depends on the order they are listed in. The rule is checked on every save of the connection; a kind or callers value no version defines is refused, and one already stored is read as `External` with the default permission.

A remote agent runs with the connection's own credentials (see [Authentication](#authentication)), the same for every caller. No user token is forwarded to the remote agent. But the remote agent cannot tell one user from another either: the access rule on the connection is the only control over who may use it, and everyone it lets in acts with the connection's rights.

Agent cards are not pinned the way MCP tools are: a remote agent that changes its card (its skills or their descriptions) is offered with the new card at once. Connect only to agents you trust to that extent, and keep their connections `External` with an approval when their skills act.

## Agent Proxy Execution

When the AI model decides to invoke a remote agent skill, `A2AAgentProxyTool` handles the execution.

### Input Schema

```json
{
  "type": "object",
  "properties": {
    "message": {
      "type": "string",
      "description": "The message or task to send to the remote agent for processing."
    },
    "contextId": {
      "type": "string",
      "description": "An optional context identifier to maintain conversation continuity with the remote agent."
    }
  },
  "required": ["message"]
}
```

### Execution Flow

```text
1. Validate input — "message" is required
2. Create HttpClient via IHttpClientFactory
3. Load connection from ICatalog<A2AConnection>
4. Read A2AConnectionMetadata from connection properties
5. Configure HttpClient with authentication headers
6. Create A2AClient pointing at the remote endpoint
7. Build AgentMessage:
   - Role: User
   - MessageId: new GUID
   - ContextId: provided or new GUID
   - Parts: [TextPart with the message]
   - Metadata: { "agentName": skill name }
8. Send message via client.SendMessageAsync()
9. Extract text from response:
   - AgentMessage → join TextParts
   - AgentTask → check Artifacts, then Status.Message
10. Return text to the AI model
```

### Response Handling

The proxy tool handles two types of A2A responses:

- **`AgentMessage`** — Direct response with text parts (synchronous completion)
- **`AgentTask`** — Task-based response where text may be in artifacts or status messages (async workflows)

If no text can be extracted, the tool returns: `"The remote agent did not produce a text response."`

If communication fails, the error is logged and a user-friendly message is returned (the exception is not propagated to the AI model).

## Built-in Discovery Tools

The A2A client registers three system tools that help the AI model discover available agents and tools at runtime. `SystemToolRegistryProvider` offers them only when the request has A2A connections (`AICompletionContext.A2AConnectionIds`) or names agents (`AICompletionContext.AgentNames`), and binds them to that request's completion context (`AIFunctionArguments.GetOfferedCompletionContext()`). A tool resolved without the registry has no such context and finds nothing.

### `ListAvailableAgentsFunction`

Lists the agents the request offers: the local AI Agent profiles that `AgentOfferExtensions.OffersAgent` accepts, the same rule `AgentToolRegistryProvider` uses, and the agents of the request's A2A connections. `OffersAgent` leaves out the agent that runs directly (see `AICompletionContext.RunningAgentName`), and inside a sub-agent, which never calls other agents, it accepts no local agent.

- **Tool name**: `listAvailableAgents`
- **Parameters**: None
- **Returns**: JSON array of agents with `name`, `id`, `description`, `source` ("local" or "remote"), and optionally `host` and `tags`

```text
AI Model: "What agents are available?"
→ Calls listAvailableAgents
→ Returns:
[
  { "name": "Code Reviewer", "id": "code-reviewer", "source": "local" },
  { "name": "Legal Analyst", "id": "legal-analyst", "source": "remote", "host": "Legal Team" }
]
```

### `FindAgentForTaskFunction`

Finds, among the agents the request offers (the same agents `listAvailableAgents` lists), the most relevant ones for a given task using keyword matching.

- **Tool name**: `findAgentForTask`
- **Parameters**:
  - `taskDescription` (string, required) — What the task is about
  - `maxResults` (integer, optional) — Maximum agents to return (default: 5)
- **Returns**: JSON array of agents ranked by relevance score

The function tokenizes the task description and scores each agent based on keyword overlap between the query and the agent's name + description + tags. Both forward and reverse matching are used to balance precision and recall.

### `FindToolsForTaskFunction`

Finds the tools relevant to a given task among the tools the request handed to the model.

- **Tool name**: `findToolsForTask`
- **Parameters**:
  - `taskDescription` (string, required) — What the task is about
  - `maxResults` (integer, optional) — Maximum tools to return (default: 10)
- **Returns**: JSON array of tools with `name`, `description`, and `source`

It searches only the tools the request handed to the model, which each orchestrator records after the tool materializer left out the tools the caller may not use or that declare no access rule (`AICompletionContext.GetOfferedToolEntries()`). It ranks them with `ToolRelevanceScoper.Search()`, the scoring of tool search, and never resolves the tool registry again, so a call does not re-run the tool providers or change the request's context. A host with its own orchestrator calls `SetOfferedToolEntries()` when it hands tools to the model; without it, the tool finds nothing.

## Authentication

### `IA2AConnectionAuthService`

The authentication service builds HTTP headers for each connection based on its configured authentication type:

```csharp
public interface IA2AConnectionAuthService
{
    /// Builds authentication headers from connection metadata.
    Task<Dictionary<string, string>> BuildHeadersAsync(
        A2AConnectionMetadata metadata,
        CancellationToken cancellationToken = default);

    /// Configures an HttpClient with authentication headers.
    Task ConfigureHttpClientAsync(
        HttpClient httpClient,
        A2AConnectionMetadata metadata,
        CancellationToken cancellationToken = default);
}
```

Both methods also have an overload that takes the `A2AConnection` before its metadata. The framework calls that one, so a
host can tell whose credentials are read. By default it calls the method above, so a custom service only implements the
two methods shown.

### Supported Authentication Types

Authentication metadata is stored in `A2AConnectionMetadata`:

| Type | Enum Value | How It Works |
|------|-----------|--------------|
| **Anonymous** | `Anonymous` | No authentication headers added |
| **API Key** | `ApiKey` | Sends the key in a configurable header (default: `Authorization`) with optional prefix (e.g., `Bearer`) |
| **Basic** | `Basic` | Base64-encodes `username:password` and sends as `Authorization: Basic {encoded}` |
| **OAuth2 Client Credentials** | `OAuth2ClientCredentials` | Exchanges `client_id` + `client_secret` for a bearer token at the token endpoint |
| **OAuth2 Private Key JWT** | `OAuth2PrivateKeyJwt` | Creates a signed JWT assertion using an RSA private key and exchanges it for a token |
| **OAuth2 Mutual TLS** | `OAuth2Mtls` | Uses a client certificate for mutual TLS authentication when requesting a token |
| **Custom Headers** | `CustomHeaders` | Sends arbitrary key-value pairs as HTTP headers |

### `A2AConnectionMetadata` Properties

```csharp
public sealed class A2AConnectionMetadata
{
    // Which authentication type to use
    public ClientAuthenticationType AuthenticationType { get; set; }

    // API Key authentication
    public string ApiKeyHeaderName { get; set; }   // Default: "Authorization"
    public string ApiKeyPrefix { get; set; }        // e.g., "Bearer"
    public string ApiKey { get; set; }              // The key (encrypted via DataProtection)

    // Basic authentication
    public string BasicUsername { get; set; }
    public string BasicPassword { get; set; }       // Encrypted via DataProtection

    // OAuth 2.0 Client Credentials
    public string OAuth2TokenEndpoint { get; set; }
    public string OAuth2ClientId { get; set; }
    public string OAuth2ClientSecret { get; set; }  // Encrypted via DataProtection
    public string OAuth2Scopes { get; set; }

    // OAuth 2.0 Private Key JWT
    public string OAuth2PrivateKey { get; set; }    // PEM-encoded RSA private key (encrypted)
    public string OAuth2KeyId { get; set; }

    // OAuth 2.0 Mutual TLS (mTLS)
    public string OAuth2ClientCertificate { get; set; }          // Base64 PKCS#12 (encrypted)
    public string OAuth2ClientCertificatePassword { get; set; }  // Encrypted

    // Custom headers
    public Dictionary<string, string> AdditionalHeaders { get; set; }
}
```

### Credential Protection

All sensitive fields (API keys, passwords, secrets, private keys, certificates) are encrypted using ASP.NET Core Data Protection with the purpose string `"A2AClientConnection"`. The `DefaultA2AConnectionAuthService` automatically decrypts values before use.

A host that keeps credentials somewhere else, such as in a secret store, supplies them with its own
[`ICredentialReader`](../core/core-services.md#credentials-a-record-uses).

OAuth2 tokens are cached in `IMemoryCache` with a TTL based on the token's `expires_in` minus a 60-second buffer.

### Custom Authentication

To implement a custom authentication scheme, register your own `IA2AConnectionAuthService`:

```csharp
public sealed class MyA2AAuthService : IA2AConnectionAuthService
{
    public Task<Dictionary<string, string>> BuildHeadersAsync(
        A2AConnectionMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Your custom logic — e.g., fetch tokens from a vault
        headers["Authorization"] = "Bearer " + GetTokenFromVault();

        return Task.FromResult(headers);
    }

    public async Task ConfigureHttpClientAsync(
        HttpClient httpClient,
        A2AConnectionMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        var headers = await BuildHeadersAsync(metadata, cancellationToken);

        foreach (var header in headers)
        {
            httpClient.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
        }
    }
}

// Register (replaces the default)
builder.Services.AddScoped<IA2AConnectionAuthService, MyA2AAuthService>();
```

## Configuration Examples

### Minimal Setup (anonymous remote agent)

```csharp
builder.Services
    .AddCoreAIServices()
    .AddCoreAIOrchestration()
    .AddCoreAIA2AClient();

// Register your connection store
builder.Services.AddScoped<ICatalog<A2AConnection>, MyA2AConnectionStore>();
```

### With API Key Authentication

```csharp
// When creating a connection, store the metadata:
var connection = new A2AConnection
{
    DisplayText = "Partner Translation Service",
    Endpoint = "https://translate.partner.com/a2a",
};

var metadata = new A2AConnectionMetadata
{
    AuthenticationType = ClientAuthenticationType.ApiKey,
    ApiKeyHeaderName = "Authorization",
    ApiKeyPrefix = "Bearer",
    ApiKey = protector.Protect("sk-partner-key-12345"),
};

connection.Put(metadata);

await connectionStore.CreateAsync(connection);
```

### With OAuth2 Client Credentials

```csharp
var metadata = new A2AConnectionMetadata
{
    AuthenticationType = ClientAuthenticationType.OAuth2ClientCredentials,
    OAuth2TokenEndpoint = "https://auth.partner.com/oauth2/token",
    OAuth2ClientId = "my-app-client-id",
    OAuth2ClientSecret = protector.Protect("my-client-secret"),
    OAuth2Scopes = "a2a.invoke",
};
```

- Admin UI for creating and managing A2A connections
- Built-in `ICatalog<A2AConnection>` backed by YesSql
- Authentication configuration forms for all supported types
- Connection assignment to AI profiles via the profile editor
- Agent card preview and cache invalidation
