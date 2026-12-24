---
sidebar_label: MCP Server
sidebar_position: 3
title: MCP Server
description: Expose your application's tools, prompts, and resources as an MCP server for external AI clients.
---

# MCP Server

> Expose your registered AI tools, prompts, and resources to external MCP clients over HTTP.

## Quick Start

```csharp
builder.Services
    .AddCoreAIServices()
    .AddCoreAIOrchestration()
    .AddCoreAIMcpServer()
    .AddCoreAIFtpMcpResources()
    .AddCoreAISftpMcpResources();
```

Or, using the builder pattern:

```csharp
builder.Services.AddCrestAppsCore(crestApps => crestApps
    .AddAISuite(ai => ai
        .AddOpenAI()
        .AddMcpServer(mcpServer => mcpServer
            .AddYesSqlStores()
            .AddFtpResources()
            .AddSftpResources()
        )
    )
    .AddYesSqlDataStore(configuration => configuration
        .UseSqLite("Data Source=app.db;Cache=Shared")
    )
);
```

`AddCoreAIMcpServer()` registers the shared prompt and resource services. FTP and SFTP resource handlers now live in the optional `CrestApps.Core.AI.Ftp` and `CrestApps.Core.AI.Sftp` packages, so hosts opt into those transport dependencies explicitly.

### Registering MCP Server Stores

The MCP server requires stores for `McpPrompt` and `McpResource` catalogs. Register them on the MCP server builder:

**Entity Framework Core (via builder):**

```csharp
.AddMcpServer(mcpServer => mcpServer
    .AddEntityCoreStores()
)
```

**YesSql (via builder):**

```csharp
.AddMcpServer(mcpServer => mcpServer
    .AddYesSqlStores()
)
```

Or use the `IServiceCollection` extensions directly: `AddCoreAIMcpServerStoresYesSql()` / `AddCoreAIMcpServerStoresEntityCore()`.

When the same host also acts as an MCP client, use `AddCoreAIMcpServices()` or `AddCoreAIMcpClient(...)` once for the shared runtime pieces, then layer `AddCoreAIMcpServer()` on top for the prompt and resource services. The MCP client stores (`McpConnection` catalog) and MCP server stores (`McpPrompt`, `McpResource` catalogs) are registered independently.

## Problem & Solution

External AI clients — IDE assistants, chat agents, orchestration frameworks — need a standardized way to discover and call your application's tools, read your prompts, and access your resources. The [Model Context Protocol](https://modelcontextprotocol.io/) (MCP) provides that standard.

The MCP server framework:

- Exposes your registered AI tools so external clients can invoke them
- Serves prompts from the catalog and from code-registered `McpServerPrompt` instances
- Serves resources (files, data, templates) via pluggable resource type handlers
- Supports OpenID Connect, API key, or no-auth for development
- Uses the official [ModelContextProtocol C# SDK](https://github.com/modelcontextprotocol/csharp-sdk) for HTTP transport

## Registered Services

`AddCoreAIMcpServer()` registers these services:

| Service | Implementation | Lifetime | Purpose |
|---------|---------------|----------|---------|
| `IMcpServerPromptService` | `DefaultMcpServerPromptService` | Scoped | Lists and retrieves server prompts |
| `IMcpServerResourceService` | `DefaultMcpServerResourceService` | Scoped | Lists, templates, and reads server resources |

### Optional transport resource packages

| Extension | Package | Purpose |
|-----------|---------|---------|
| `AddCoreAIFtpMcpResources()` | `CrestApps.Core.AI.Ftp` | Registers the FTP/FTPS MCP resource type handler |
| `AddCoreAISftpMcpResources()` | `CrestApps.Core.AI.Sftp` | Registers the SFTP MCP resource type handler |

## Server Endpoint Setup

Use the [ModelContextProtocol SDK](https://github.com/modelcontextprotocol/csharp-sdk) to add the Streamable HTTP transport, plug in the CrestApps handlers for tools, prompts and resources with `WithCrestAppsHandlers()`, and map the endpoint:

```csharp
builder.Services.AddMcpServer(options =>
{
    options.ServerInfo = new() { Name = "My MCP Server", Version = "1.0" };
})
.WithHttpTransport(options =>
{
    options.SessionMode = HttpServerSessionMode.StatefulForInitializeClients;
})
.WithCrestAppsHandlers();

// ...

app.MapMcp("mcp");
```

The endpoint answers `POST /mcp` for JSON-RPC messages, `GET /mcp` for the server-to-client event stream of a session, and `DELETE /mcp` to end a session.

### Sessions

The SDK defaults to `HttpServerSessionMode.Stateless`, which does not map `GET /mcp` and `DELETE /mcp`, so they answer `405 Method Not Allowed`. Pick the mode that fits your host:

| Mode | Behavior |
| --- | --- |
| `StatefulForInitializeClients` | Clients that use the `initialize` handshake get an `Mcp-Session-Id` and can use `GET` and `DELETE`. Clients on the `2026-07-28` revision or later are served without a session. The sample hosts use this mode. |
| `Stateful` | Every client gets a session. Clients on the `2026-07-28` revision or later fall back to the `initialize` handshake. |
| `Stateless` | No client gets a session, and `GET` and `DELETE` are not mapped. |

A session lives in the memory of the process that created it. When the host runs on several nodes, either route a client's requests to the same node (session affinity) or use `Stateless`. The sample hosts read the mode from `CrestApps:AI:McpServer:SessionMode` in `appsettings.json`:

```json
{
  "CrestApps": {
    "AI": {
      "McpServer": {
        "SessionMode": "Stateless"
      }
    }
  }
}
```

`WithCrestAppsHandlers()` refuses to start when `HttpServerTransportOptions.PerSessionExecutionContext` is on: the handlers authorize each call for the HTTP request that makes it, and that option would run every call of a session with the identity of the request that started it.

### Origins

The MCP SDK does not check the `Origin` or `Host` headers, so `McpOriginCheck` does. Under DNS rebinding a page on the attacker's name calls the server under that same name, so the request's origin and host agree; comparing them proves nothing. The check therefore also requires the `Host` to be one the server answers to: a loopback name (`localhost`, `127.0.0.1`, `[::1]`), a host in `McpServerOptions.AllowedHosts`, or a host ASP.NET Core host filtering allows (`AllowedHosts` in the configuration, unless it is `*`).

A request is let through when:

- its `Host` is one the server answers to, which is required for every request once any host is configured; and
- it has no `Origin` (a client that is not a browser), or names an origin in `McpServerOptions.AllowedOrigins`, or names the server's own origin under a host the server answers to.

```csharp
services.Configure<McpServerOptions>(options =>
{
    options.AllowedHosts = ["mcp.example.com"];
    options.AllowedOrigins = ["https://tools.example.com"];
});
```

The CrestApps handlers check each tool, prompt and resource request. The MCP endpoints also take `initialize`, the `GET` event stream and `DELETE`, which the handlers never see, so apply the check to the route as well; a refused request is answered `403`:

```csharp
app.MapMcp("mcp").RequireMcpOriginCheck();
```

Behind a proxy that ends TLS, apply the forwarded headers (`app.UseForwardedHeaders()` with `ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost` and your proxy as a known proxy) before the MCP endpoints, so the scheme and host the check reads are the ones the browser used.

A deployed server that a browser calls from its own origin needs its host in `AllowedHosts` (or in host filtering); without one, only loopback names count as the server's own.

See the [MVC Example](../core/mvc-example.md) for a complete working server setup.

## Exposing prompts and resources

Prompts and resources are **opt-in**, like tools. Nothing is listed, gotten or read until the settings expose it:

| Property | Effect |
|----------|--------|
| `ExposeAllPrompts` | Every prompt is exposed. |
| `Prompts` | The names of the prompts exposed when `ExposeAllPrompts` is off. |
| `ExposeAllResources` | Every resource and resource template is exposed. |
| `Resources` | The names, URIs or catalog ids of the resources exposed when `ExposeAllResources` is off. An entry that is the id of a catalog resource exposes that resource only, whatever name or URI another one has. |

A prompt or resource stored in the catalog also says who may use it, in `McpCapabilityAccessMetadata` (in `Properties`; the same `Callers` and `Permissions` fields as tools). An entry saved without it needs its **default permission**: the application's `IAIToolPermissionResolver.ResolveDefaultAsync` for an `McpPrompt` or `McpResource` resource. The access gate checks the rule when the entry is listed, and again (offer and call) when it is gotten or read; a prompt or resource the client may not use is not found, and no prompt or resource of the same name from a provider stands in for it. Prompts and resources registered in code (providers and the SDK) carry no rule of their own: the settings must expose them, and the gate offers them only to an authenticated client: a signed-in person, or a service identity such as an API-key client the host maps to one. A visitor, including an API-key client mapped to no identity, neither lists them nor gets or reads them by name.

FTP and SFTP resources read under their connection's `RootPath` (`FtpConnectionMetadata.RootPath`, `SftpConnectionMetadata.RootPath`). A path is relative to it and cannot contain `.`, `..` or any segment made only of dots and spaces, so a request cannot climb out of it by name. Links on the remote server are followed by that server: a symbolic link under the root that points elsewhere is read, so keep the root free of links you do not want followed, or restrict the account on the server. Empty is the server's root, which is what connections saved before `RootPath` existed keep until it is set.

The [data source figure resource](#exposing-a-documentation-knowledge-base) asks `IMcpDataSourceReadAuthorizer` whether the caller may read the data source in the address. Core has no permission per data source, so its default lets no data source be read unless `McpDataSourceFigureOptions` lists it (`DataSourceIds`) or allows all of them (`AllowAllDataSources`). An application with permissions per data source replaces the service. A refused figure reads as a missing one.

## Prompt Serving

### IMcpServerPromptService

Serves prompts from two sources:

1. **Catalog prompts** — `McpPrompt` entries stored in the named catalog (`INamedCatalog<McpPrompt>`)
2. **SDK prompts** — `McpServerPrompt` instances registered directly in DI

```csharp
public interface IMcpServerPromptService
{
    Task<IList<Prompt>> ListAsync();
    Task<GetPromptResult> GetAsync(
        RequestContext<GetPromptRequestParams> request,
        CancellationToken cancellationToken = default);
}
```

The `DefaultMcpServerPromptService` merges both sources, with catalog prompts taking precedence when names collide.

:::note Tools registered with the MCP SDK are not exposed
The SDK would answer from the `McpServerTool`, `McpServerPrompt` and `McpServerResource` instances in the services by itself, without checking who the client is or what the settings expose. `WithCrestAppsHandlers()` turns that off. Prompts and resources registered that way are served by the services above, which check them. A tool registered that way says nothing about who may call it, so it is not exposed and a warning names it: register it with `AddCoreAITool<T>()` instead.
:::

### McpPrompt Model

```csharp
public sealed class McpPrompt : CatalogItem, INameAwareModel
{
    public string Name { get; set; }
    public DateTime CreatedUtc { get; set; }
    public string Author { get; set; }
    public string OwnerId { get; set; }
    public Prompt Prompt { get; set; }  // MCP SDK Prompt with arguments
}
```

## Resource Serving

### IMcpServerResourceService

Serves resources and resource templates from the catalog and code-registered `McpServerResource` instances:

```csharp
public interface IMcpServerResourceService
{
    Task<IList<Resource>> ListAsync();
    Task<IList<ResourceTemplate>> ListTemplatesAsync();
    Task<ReadResourceResult> ReadAsync(
        RequestContext<ReadResourceRequestParams> request,
        CancellationToken cancellationToken = default);
}
```

**How resource reading works:**

1. The catalog is asked first, as the list asks it first: the `McpResource` whose URI is exactly the URI asked for, else the one whose URI template matches it, owns the read, whatever the URI's host. It is read under its own access rule, never by a provider or SDK resource with the same URI.
2. If no catalog resource owns the URI, the resources of registered providers, then the `McpServerResource` instances registered with the SDK, are matched against it.
3. Last, a catalog resource the URI names by its `ItemId` (the segment after `://`) is read, when the URI matches its URI or template.
4. The entry's `IMcpResourceTypeHandler` is resolved by its `Source` (type key); for a template URI, the variables `McpResourceUri.TryMatch()` extracts are passed to it.

A read the caller may not make is refused as `not found` and recorded in the audit trail as `Denied`; a listing records the resources it leaves out as `NotOffered`.

### McpResource Model

```csharp
public sealed class McpResource : SourceCatalogEntry, IDisplayTextAwareModel
{
    public string DisplayText { get; set; }
    public DateTime CreatedUtc { get; set; }
    public string Author { get; set; }
    public string OwnerId { get; set; }
    public Resource Resource { get; set; }  // MCP SDK Resource (URI, name, description, MIME type)
}
```

### URI Templates

Resources can use URI templates with `{variable}` placeholders. The `McpResourceUri` utility handles matching and variable extraction:

```
ftp://my-resource/{path}
recipe-step-schema://my-resource/{stepName}
```

When a client requests `ftp://my-resource/reports/2024/sales.csv`, the framework matches it against the template and extracts `{ "path": "reports/2024/sales.csv" }`. The last variable in a template can match multi-segment paths.

## Resource Type Handlers

Optional transport resource handlers:

| Type | Handler | Description |
|------|---------|-------------|
| `ftp` | `FtpResourceTypeHandler` | Registered by `AddCoreAIFtpMcpResources()` from `CrestApps.Core.AI.Ftp` |
| `sftp` | `SftpResourceTypeHandler` | Registered by `AddCoreAISftpMcpResources()` from `CrestApps.Core.AI.Sftp` |

### Registering Custom Resource Types

```csharp
builder.Services.AddMcpResourceType<BlobStorageResourceHandler>("blob", entry =>
{
    entry.DisplayName = new LocalizedString("Blob Storage", "Azure Blob Storage");
    entry.Description = new LocalizedString("Blob Desc", "Reads content from Azure Blob Storage.");
    entry.SupportedVariables =
    [
        new McpResourceVariable("path")
        {
            Description = new LocalizedString("Blob Path", "The blob path within the container.")
        },
    ];
});
```

For a full guide on implementing custom resource type handlers, see [Resource Types](./resource-types.md).

## Authentication

### McpServerOptions

Configure server authentication via `McpServerOptions`:

```csharp
services.Configure<McpServerOptions>(options =>
{
    options.AuthenticationType = McpServerAuthenticationType.OpenId;
    options.RequireAccessPermission = true;
});
```

### McpServerAuthenticationType

| Type | Description |
|------|-------------|
| `OpenId` | **(Default)** Uses OpenID Connect authentication via the `"Api"` scheme. Most secure option for production. |
| `ApiKey` | Uses a predefined API key provided via the `Authorization` header (`Bearer` or `ApiKey` scheme), compared in fixed time. Configure the key in `McpServerOptions.ApiKey`. The key lets the client in and grants no tools: the client is a visitor, offered only anonymous-safe tools, unless the application maps the key to a service identity (`AIServiceIdentityKind.McpKey`). It is never a signed-in person. |
| `None` | Disables authentication. Every caller is a visitor and is offered only anonymous-safe tools, prompts and resources. **Only for local development.** |

### Permission Control

When using `OpenId` authentication, the `RequireAccessPermission` property (default: `true`) controls whether the host checks that the caller may use the MCP server. When set to `false`, any authenticated user can access the MCP server. The check is the host's: the sample hosts authenticate with the default (cookie) scheme and require the `Administrator` role, and Orchard Core checks its `AccessMcpServer` permission. Either way, each caller is offered only the tools the access gate lets them call.

**Example** — API key authentication:

```csharp
services.Configure<McpServerOptions>(options =>
{
    options.AuthenticationType = McpServerAuthenticationType.ApiKey;
    options.ApiKey = builder.Configuration["Mcp:ServerApiKey"];
});
```

## Tool Exposure

When your application acts as an MCP server, tool exposure is **opt-in**. Nothing is listed or callable by default: the server only exposes the tools and configured [tool instances](../core/tool-instances.md) that you explicitly allow through the `McpServerOptions` site settings.

```csharp
services.Configure<McpServerOptions>(options =>
{
    // Expose specific tools and tool instances by name.
    options.Tools = ["crestapps-docs", "weather"];

    // Or expose every tool and tool instance.
    // The Tools list above then only decides which destructive and security tools, and which tools
    // without a kind, are exposed.
    options.ExposeAllTools = true;
});
```

| Property | Effect |
|----------|--------|
| `Tools` | An allow-list of tool and tool instance names to expose. Matching is case-insensitive, and a tool is also matched by one of its [aliases](../core/tools.md#renaming-a-tool). A tool that requires an approval is never exposed, even when it is named here. |
| `ExposeAllTools` | When `true`, every **selectable** tool and tool instance is exposed, except the tools registered as destructive or security tools, the tools registered without a kind, and the tools that require an approval. Destructive and security tools and tools without a kind are exposed only when `Tools` names them; tools that require an approval never are. |

Only selectable tools are ever exposed over MCP. System tools (those marked `IsSystemTool`, which agents auto-include based on context) and hidden tools are never listed or callable — not even when `ExposeAllTools` is `true`.

### Each client gets only the tools it may use

`tools/list` and `tools/call` read one table of exposed tools, built for the client of each request. A tool is in it when, in this order: the settings name it or expose every tool; its kind and approval let a direct client have it (a tool that needs an approval never is); and the gate offers it to the client. Instances are annotated from their effective kind, and agents as `External` (open world). A call resolves only the exact name the table lists; anything else is answered `Tool '…' not found.`

The settings decide what the server could expose. The [access gate](../core/tools.md#tool-access-control) then decides, for the client of each request, which of those it gets: a tool, tool instance or agent the gate does not offer to the client is not listed, and a call by its name answers that the tool was not found, the same answer as for a tool that does not exist. A tool that is listed is still checked again when it is called.

The client is the principal of the request: the signed-in user with `OpenId`, a visitor with no authentication. A host that gives an API key its own identity returns it from [`IAIServiceIdentityProvider`](../core/tools.md#callers-visitors-people-and-services) and runs the call in that identity's scope.

### Destructive and security tools

A tool registered with `.AsDestructive()` or `.AsSecurity()` (see [Tool Kinds](../core/tools.md#tool-kinds)) deletes data, cannot be undone, or changes access, secrets or what the application runs. `ExposeAllTools` leaves these tools out, so turning the switch on never hands them to every MCP client. To expose one, add its name to `Tools`:

```csharp
services.Configure<McpServerOptions>(options =>
{
    options.ExposeAllTools = true;

    // deleteOrder is registered with .AsDestructive(), so it is exposed only because it is named here.
    options.Tools = ["deleteOrder"];
});
```

A destructive or security tool still requires an approval unless it calls `.RequireApproval(false)`, so it is exposed only when it opts out of the approval and `Tools` names it.

An MCP client calls a tool directly and nobody can be asked to approve the call. A tool that requires an approval is therefore **never** listed or callable over MCP, whether `Tools` names it or not: one registered with `.RequireApproval()`, a destructive, security or external tool (`.AsDestructive()`, `.AsSecurity()`, `.AsExternal()`) unless it calls `.RequireApproval(false)`. Expose such a tool to an AI chat instead, where a person approves each call.

A tool registered without a kind says nothing about what it does, so `ExposeAllTools` leaves it out too; name it in `Tools` to expose it, or register it with a kind. Tool instances follow the same rules, by their effective kind and approval (see [Who may call an instance](../core/tool-instances.md#who-may-call-an-instance)).

The server tells its clients the kind of each tool through the MCP tool annotations: `readOnlyHint` for a read tool, `destructiveHint` for a destructive tool, and `openWorldHint` for an external tool. A tool without a kind has no annotations.

Because `McpServerOptions` is backed by site settings, an operator can choose which tools to expose from the admin **Settings → MCP server** page without redeploying. The allow-list is enforced by **both** the list and call handlers, so a tool that is not exposed can neither be discovered nor invoked.

A call names a tool exactly as `tools/list` lists it. Names are compared case-sensitively, and a tool instance is reached only by its listed function name, not by the instance's own name. A call to any other name is answered with a "tool not found" protocol error.

A call that the tool refuses, such as one its [access rule](../core/tools.md#access-rules-who-may-call-a-tool) does not allow, and any other failure a tool reports with `AIToolInvocation.ReportFailure()`, comes back as a `CallToolResult` with `IsError` set to `true`, so a client can tell it apart from a result.

Both code-registered tools (from `AddCoreAITool<T>()`, see [Custom Tools](../core/tools.md)) and stored tool instances (from any registered [tool instance source](../core/tool-instances.md), such as the [documentation search sources](#exposing-a-documentation-knowledge-base)) participate in the same allow-list.

## Exposing Agents as Tools

An **agent** — an AI profile of type agent — can be exposed to MCP clients as a callable tool, alongside plain tools and tool instances. The client sees one tool per allow-listed agent, named after the agent and described by its description, taking a single `prompt` argument. Invoking it runs that agent.

```csharp
services.Configure<McpServerOptions>(options =>
{
    // Expose specific agents by name.
    options.Agents = ["researcher", "report-writer"];

    // Or expose every agent that has a description.
    // When true, the Agents allow-list above is ignored.
    options.ExposeAllAgents = true;
});
```

| Property | Effect |
|----------|--------|
| `Agents` | An allow-list of agent profile names to expose. Matching is case-insensitive. |
| `ExposeAllAgents` | When `true`, every described agent the client may call is exposed, and the allow-list is ignored. The agents built into the application, such as the document agents, are left out: they work on the documents of a chat, which an MCP client has none of. To expose one, turn this off and name it in `Agents`. |

:::warning
Agents are gated by their **own** switch, separate from `ExposeAllTools`. This is deliberate: an agent runs a whole profile — its system message, its tools, its data sources, and the credentials behind them — so a server that had already opted into exposing tools must not start exposing agents merely because it upgraded. The allow-list is a security boundary; an exposed agent is runnable by any client that clears the server's authentication.
:::

### An agent's own tools are not filtered by the allow-list

The two lists answer different questions, and they never intersect:

| | Question it answers |
|---|---|
| `Tools` / `ExposeAllTools` | What may a client **directly name and invoke**? |
| The agent's own profile | What does the agent use **internally** to do its job? |

An allow-listed agent runs with the tools, tool instances, data sources, and MCP client connections its profile configures — whether or not any of those appear in `Tools` — that the access gate offers to the client. A tool the client may not use is not given to the agent either. Nor does using a tool internally make it directly callable: it stays unreachable by name unless separately allow-listed.

Intersecting the two would be backwards. An operator wanting a working agent would have to allow-list every tool it uses internally, and each of those would then become directly callable — forcing *more* exposure, and defeating the point of publishing a curated agent instead of raw tools. Think of it as encapsulation: exposing an agent exposes a function signature, not its implementation.

### What an agent may do when reached over MCP

- **Its own tools run only if the agent opted in.** `AgentMetadata.AllowToolInvocation` must be `true`, exactly as when the model invokes that agent as a tool in a chat completion. It defaults to `false`, so an agent that answers suspiciously generically over MCP is usually missing this flag rather than hitting a server problem.
- **Nested agents stay suppressed.** An agent reached over MCP can use its tools but cannot delegate to other agents; that bound is what makes running with tools safe.
- **Its tools that require an approval do not run.** An MCP client cannot be asked to approve a call, so an agent reached over MCP gets a "was not run" result for a tool that requires one, and reports that. This holds even when the agent's profile is set to run its tools without asking: an MCP client is not a calling profile, and inside an agent the stricter side wins. See [Tools of an agent that require an approval](../core/agents.md#tools-of-an-agent-that-require-an-approval) and [Callers that cannot be asked](../core/tools.md#callers-that-cannot-be-asked).
- **Availability is irrelevant.** `AgentAvailability.AlwaysAvailable` versus `OnDemand` governs a completion's token budget, not who may reach an agent from outside. The allow-list is the only gate.
- **A name shared with a tool resolves to the tool.** Agents are enumerated last, and one whose name is already taken is skipped from the listing with a warning, so what is listed is always what a call will reach.

The call handler establishes an AI invocation scope for the duration of every MCP tool call, which is what places an agent at top-level depth and lets it run its configured tools. Without it an agent would silently fall back to a tool-less completion — a worse answer rather than an error.

Because `McpServerOptions` is backed by site settings, agents are chosen from the admin **Settings → MCP server** page without redeploying.

## Exposing a documentation knowledge base

A common reason to run an MCP server is to answer questions from product or framework documentation that lives on a public site (such as a Docusaurus or MkDocs site). Instead of indexing that content into a vector store, the built-in documentation search [tool instance sources](../core/tool-instances.md) let an operator declare a documentation site as a **tool instance** and scan it on demand.

These sources are ordinary tool instance sources registered on the tool instances builder, so they are usable with or without the MCP server. Each configured instance binds one site and surfaces as its own callable function, so a host can offer "search the CrestApps docs" and "search the Orchard Core docs" as two distinct tools. Instances are persisted and managed through the standard tool instance store and UI, and are exposed to MCP clients through the [allow-list](#tool-exposure) above — nothing is exposed until you opt in.

### Registering the sources

```csharp
builder.Services.AddCrestAppsCore(crestApps => crestApps
    .AddAISuite(ai => ai
        .AddOpenAI()
        .AddToolInstances(toolInstances => toolInstances
            .AddDocumentationSearchSources()
            .AddYesSqlStores()
        )
        .AddMcpServer(mcpServer => mcpServer
            .AddYesSqlStores()
        )
    )
    .AddYesSqlDataStore(configuration => configuration
        .UseSqLite("Data Source=app.db;Cache=Shared")
    )
);
```

`AddDocumentationSearchSources()` registers all three built-in sources. To register only the ones you need, call the individual `AddSitemapDocumentationSource()`, `AddSearchIndexDocumentationSource()`, and `AddAlgoliaDocumentationSource()` methods instead. Once the sources are registered, operators create configured instances (each bound to one site) through the tool instances UI or store, and each instance becomes a callable function the AI model can invoke.

### Search strategies

A documentation site can be indexed in different ways depending on what the generator publishes. Each strategy is its own source with its own settings model, so you pick the one that matches the site.

| Source | Registration | Best for | How it works |
|--------|--------------|----------|--------------|
| Sitemap crawl | `AddSitemapDocumentationSource()` | Any site that publishes `sitemap.xml` (Docusaurus, MkDocs, and most static sites). | Crawls pages, strips HTML, and ranks locally with keyword scoring. |
| Search index | `AddSearchIndexDocumentationSource()` | MkDocs Material and other sites that publish a fetchable `search_index.json`. | Downloads the prebuilt index once and ranks its entries locally. |
| Algolia DocSearch | `AddAlgoliaDocumentationSource()` | Docusaurus sites (and others) wired to hosted Algolia DocSearch. | Forwards the query to Algolia, which performs the ranking. |

The registered source names are defined by `DocumentationToolConstants` (`sitemap-documentation`, `search-index-documentation`, `algolia-documentation`), and all three carry the `Knowledgebase` category.

Each strategy binds a settings model:

- **`SitemapDocumentationToolSettings`** — `BaseUrl` (site root, for example `https://core.crestapps.com`), optional `SitemapUrl` (defaults to `{BaseUrl}/sitemap.xml`), optional `MaxResults`, and optional `MaxPages`.
- **`SearchIndexDocumentationToolSettings`** — `BaseUrl` (used to resolve relative locations and the default index URL), optional `IndexUrl` (defaults to `{BaseUrl}/search/search_index.json`), and optional `MaxResults`. This targets the MkDocs Material `search_index.json` schema (`{ "docs": [ { "location", "title", "text" } ] }`).
- **`AlgoliaDocumentationToolSettings`** — `ApplicationId`, `ApiKey` (Algolia **search-only** key, never a write key), `IndexName`, and optional `MaxResults`.

### Example: a public Docusaurus site

A public Docusaurus site that requires no authentication — such as [core.crestapps.com](https://core.crestapps.com) — only needs the sitemap crawl source. Docusaurus publishes a standard `sitemap.xml` at the site root, so the crawler discovers `{BaseUrl}/sitemap.xml` automatically.

1. Register the sitemap source (or all sources) as shown above.
2. Create a tool instance from the **Documentation search (sitemap)** source with a **Name** (for example `crestapps-docs`, the name you expose to MCP clients), a clear **Description**, and a **Base URL** of `https://core.crestapps.com`.
3. Expose the instance through the MCP server by adding its name to the allow-list:

```csharp
services.Configure<McpServerOptions>(options =>
{
    options.Tools = ["crestapps-docs"];
});
```

Because the site is public, no headers, API keys, or credentials are involved — the crawler issues plain anonymous `GET` requests. The first search crawls the site and caches the corpus; later searches reuse the cache.

### Corpus caching

The runtime documentation source (the crawled corpus or downloaded index) is built lazily and cached by a singleton `IDocumentationSourceMaterializer`, keyed by the instance identifier. The cache is rebuilt only when the instance changes, so an edit to a site's settings is picked up on the next search while an unchanged instance reuses its corpus across calls.

### Adding a new documentation source

To support a documentation site that none of the built-in strategies cover, implement a new [tool instance source](../core/tool-instances.md):

1. Create a settings model for the user-provided configuration.
2. Implement `IAIToolInstanceSource.CreateTool(AIToolInstance)` to read the settings and return a `DocumentationSearchToolFunction` (or your own `AIFunction`) bound to a concrete `IDocumentationSource`.
3. Register the source on the tool instances builder with `AddSource<TSource>(name, configure)`.

Operators then create instances of your new source exactly like the built-in ones, and expose them through the same MCP allow-list.

## Server Metadata

### IMcpServerMetadataProvider

Implementations provide server metadata for the MCP handshake:

```csharp
public interface IMcpServerMetadataCacheProvider
{
    Task<McpServerCapabilities> GetCapabilitiesAsync(McpConnection connection);
    Task InvalidateAsync(string connectionId);
}
```

### McpServerMetadata

```csharp
public sealed class McpServerMetadata
{
    public bool UseLocalServer { get; set; }
}
```

## File Provider Integration

### IMcpFileProviderResolver

Allows resource handlers to resolve `IFileProvider` instances by name, enabling resources served from media libraries, web roots, or custom file stores:

```csharp
public interface IMcpFileProviderResolver
{
    IFileProvider Resolve(string providerName);
}
```

## Resource Export

### IMcpResourceHandler

Hook into resource export to strip sensitive data:

```csharp
public interface IMcpResourceHandler
{
    void Exporting(ExportingMcpResourceContext context);
}

public sealed class ExportingMcpResourceContext
{
    public readonly McpResource Resource;
    public readonly JsonObject ExportData;  // Modify to remove credentials
}
```

## Metadata Prompt Generation

### IMcpMetadataPromptGenerator

Generates structured system prompts describing MCP server capabilities so the AI model can reason about when to invoke them:

```csharp
public interface IMcpMetadataPromptGenerator
{
    string Generate(IReadOnlyList<McpServerCapabilities> capabilities);
}
```

The generated prompt is injected into the model context, giving the AI awareness of available MCP capabilities without manually listing each tool in the system prompt.

## Configuration

### McpOptions

`McpOptions` holds the registry of resource types. Resource types are added via `AddMcpResourceType<T>()`:

```csharp
services.Configure<McpOptions>(options =>
{
    // Inspect registered resource types
    foreach (var (type, entry) in options.ResourceTypes)
    {
        Console.WriteLine($"{type}: {entry.DisplayName}");
    }
});
```

Each `McpResourceTypeEntry` provides:

| Property | Description |
|----------|-------------|
| `Type` | Unique type identifier string |
| `DisplayName` | Localized display name |
| `Description` | Localized description |
| `SupportedVariables` | Array of `McpResourceVariable` describing URI template variables |

- Configuring server authentication (OpenID, API key, or none)
- Managing prompts and resources through the admin dashboard
- Registering and configuring resource types
- Viewing server capabilities and health status
