---
sidebar_label: Custom Tools
sidebar_position: 8
title: Custom AI Tools
description: Register AI-callable functions using the fluent tool builder pattern.
---

# Custom AI Tools

> Register functions that the AI model can invoke during orchestration using the fluent builder pattern.

## Quick Start

```csharp
builder.Services
    .AddCoreAIServices()
    .AddCoreAIOrchestration()
    .AddCoreAITool<WeatherTool>("get-weather")
        .WithTitle("Get Weather")
        .WithDescription("Returns current weather for a location.")
        .WithCategory("Utilities")
        .Selectable();
```

## Problem & Solution

AI models can call functions (tools) to access external data or perform actions. The framework needs a way to:

- **Register** tools with metadata (name, description, category)
- **Classify** tools as system (auto-included) or selectable (user-assignable)
- **Scope** tools dynamically based on context (profile, session, available data)
- **Control access** to tools based on permissions or context

The tool builder pattern provides a fluent API for all of this.

## Tool Types

| Type | Registration | Visibility | Use Case |
|------|-------------|-----------|----------|
| **Selectable** | `.Selectable()` | Visible in UI for profile assignment | User-facing tools (calculator, search) |
| **Hidden** | `.Hidden()` | Not shown in the picker or generic public exports; usable only when a profile or agent names it explicitly | Private helper tools for specialized agents |
| **System** | Default (no `.Selectable()`) | Hidden, auto-included by orchestrator | Internal tools (RAG search, image gen) |

## Fluent Builder API

### `AddCoreAITool<TTool>(name)`

Returns an `AIToolBuilder<TTool>` for fluent configuration:

| Method | Description |
|--------|-------------|
| `.WithTitle(string)` | Display title in UI |
| `.WithDescription(string)` | Description shown to the AI model |
| `.WithCategory(string)` | UI grouping category |
| `.WithPurpose(string)` | Semantic purpose tag (see below) |
| `.WithDependency(string)` / `.WithDependencies(params string[])` | Registers dependency tools that should be added automatically |
| `.WithoutDependency(string)` / `.WithoutDependencies(params string[])` | Removes previously registered dependency tools |
| `.Hidden()` | Makes the tool private to explicitly named profiles or agents and excludes it from picker-style/public export surfaces |
| `.Selectable()` | Makes the tool visible in UI and assignable to profiles |
| `.RequireApproval()` | Asks the user to approve each call before it runs, in chat runs that can ask (AG-UI runs). Where nobody can be asked (other chats, realtime, workflows, background work), the tool does not run, and the model is told why. `.RequireApproval(false)` lets a tool run without asking. See [AG-UI tool approvals](./ag-ui.md#tool-approvals) |
| `.WithApprovalSummary(writer)` | Writes one plain sentence, such as `Delete the page "Holiday schedule"`, that the approval card shows with its question, and, as a `ToolApprovalSummary`, a line for each record the call is about. See [Saying what a call does](./ag-ui.md#saying-what-a-call-does) |
| `.AsRead()` / `.AsWrite()` / `.AsDestructive()` / `.AsExternal()` / `.AsSecurity()` | Says what the tool does (its kind). See [Tool Kinds](#tool-kinds) |
| `.WithKind(AIToolKind)` | Sets the kind from a value |
| `.AnonymousSafe()` / `.RequireSignedInUser()` / `.RequirePermission(IAuthorizationRequirement)` / `.RequirePolicy<TPolicy>()` | Says who may call the tool. Declare exactly one. See [Access rules](#access-rules-who-may-call-a-tool) |
| `.WithAlias(string, bool grantsAccess = false)` / `.WithAliases(params string[])` | Adds an earlier name of the tool, so stored references keep working; `grantsAccess: true` also carries the earlier name's access (for a rename). See [Renaming a Tool](#renaming-a-tool) |

### Tool Kinds

A kind says what a tool does to the application's data and to the outside world. Hosts use it to decide from data which tools need an approval and which tools a setting that exposes every tool leaves out.

| Kind | Builder method | Meaning | Needs an approval |
|------|----------------|---------|-------------------|
| `Read` | `.AsRead()` | Returns data and changes nothing | No |
| `Write` | `.AsWrite()` | Creates or changes data that can be changed back | No |
| `Destructive` | `.AsDestructive()` | Deletes data, or cannot be undone | Yes |
| `External` | `.AsExternal()` | Sends something outside the application (an email, a text message, a call, a webhook), calls a paid service, or moves money | Yes |
| `Security` | `.AsSecurity()` | Changes who can access what, how people sign in, secrets, or what code or templates the application runs | Yes |

```csharp
builder.Services
    .AddCoreAITool<ListOrdersTool>("listOrders")
        .AsRead()
        .Selectable();

builder.Services
    .AddCoreAITool<DeleteOrderTool>("deleteOrder")
        .AsDestructive()
        .Selectable();
```

The kind does these things:

- A `Destructive`, `External` or `Security` tool requires an approval, as if its registration called `.RequireApproval()`. Call `.RequireApproval()` for the exceptions: on a tool of another kind that should ask, or as `.RequireApproval(false)` on a tool of one of these kinds that should not ask. The explicit call wins, whichever is called first.
- `ExposeAllTools` of the [MCP server](../mcp/server.md) and of [WebMCP](../mcp/webmcp.md) leaves out the `Destructive` and `Security` tools and the tools registered without a kind. Name such a tool in the `Tools` list to expose it.
- A tool that requires an approval (so an `External`, `Destructive` or `Security` tool too, unless it calls `.RequireApproval(false)`) is never exposed to the MCP server or WebMCP, even when the `Tools` list names it, because their clients call a tool directly and nobody can be asked. A `Destructive` or `Security` tool is exposed only when it calls `.RequireApproval(false)` and the `Tools` list names it.
- The MCP server tells its clients the kind through the MCP tool annotations (`readOnlyHint`, `destructiveHint`, `openWorldHint`), and the WebMCP tool list has a `kind` value for each tool.
- `AIToolDefinitionEntry.Kind` and `ToolRegistryEntry.Kind` carry the kind, so a tool picker or a custom tool pipeline can read it.

A tool registered without a kind has `AIToolKind.Unspecified`: it asks for an approval only when its registration calls `.RequireApproval()`. `ExposeAllTools` leaves it out, because nothing says what it does; name it in the `Tools` list, or give it a kind, to expose it. An approval is a confirmation for the person in the chat, not an access check. Callers that cannot ask for an approval are described in [AG-UI tool approvals](./ag-ui.md#tool-approvals).

### Running a Profile's Tools Without Asking

A profile's `AIToolApprovalSettings` (stored in `AIProfile.Settings`) can let the tools that require an approval because of their kind run without asking. A rule per kind sets the `ToolApprovalMode`:

```csharp
profile.AlterSettings<AIToolApprovalSettings>(settings =>
{
    settings.Kinds[nameof(AIToolKind.External)] = new ToolApprovalRule { Mode = ToolApprovalMode.Never };
});

// Or every kind that requires an approval (Destructive, External and Security):
profile.AlterSettings<AIToolApprovalSettings>(settings => settings.SetRunAllWithoutAsking(true));
```

| Mode | What it does |
|---|---|
| `EveryCall` (the default, and a kind with no rule) | Asks before every call. |
| `OncePerSession` | Reserved for session grants. Until they exist, it asks before every call. |
| `Never` | Runs without asking. Each call is logged at Information level and counted in `AITelemetry.ToolAutoApprovals`. |

The MVC and Blazor sample hosts show it in the **AI Tools** section of the profile editor's **Capabilities** tab, as **Tool approval**: **Ask for approval (recommended)**, the default, or **Allow all tools without asking** (`Never` for Destructive, External and Security).

| Setting | A tool that requires an approval because of its kind, where a person can be asked (an AG-UI chat run) | Where nobody can be asked (see [Callers that cannot be asked](#callers-that-cannot-be-asked)) |
|---|---|---|
| Ask for approval (default) | Asks first: **Allow** or **Deny** | Does not run, and the model is told why |
| Allow all tools without asking | Runs at once | Runs at once |

- **A tool's own floor is never lowered.** A tool registered with an explicit `.RequireApproval()` (`AIToolDefinitionEntry.RequiresApprovalExplicit`), and a consequential WebMCP page tool while **Allow consequential page tools** is off, have an approval floor (`ToolRegistryEntry.ApprovalFloor`): they ask, whatever the profile says. So does a tool whose administrator asked for an approval explicitly: `RequiresApproval` on a [tool instance](./tool-instances.md#who-may-call-an-instance), on an [MCP connection or one of its tools](../mcp/client.md#who-may-call-a-connections-tools), or on an [A2A connection](../a2a/client.md#who-may-call-a-connections-agent). Its access subject carries the floor (`AIToolAccessSubject.ApprovalFloor`, `EveryCall`), the tool registry providers and `mcp_invoke` copy it to the entry, and `ToolApprovalPolicy.RunsWithoutAsking` checks both. An approval that comes only from the tool's kind has no floor.
- **Inside an agent, the stricter side wins.** A call an agent makes runs without asking only when both the agent's profile and the profile that calls it allow it (`ToolApprovalPolicy.ForAgent`). An agent set to Allow all still asks when its caller asks, so one shared or always-available agent cannot take approvals away from the profiles that use it. A caller with no profile, such as an MCP client that calls the agent directly, allows nothing.
- **Each call is audited.** A tool that runs without asking is wrapped so that every call writes an Information log (the tool, its kind, whether an agent made the call, and the chat session) and adds to the `crestapps.core.ai.tool.auto_approved` counter, tagged with the reason, the tool kind and whether an agent made the call. A tool that is not an `AIFunction` cannot be audited, so it is still left out.
- **Only the approval is skipped.** The profile still has only the tools picked for it, and the access checks are unchanged: in AI sessions and chat interactions alike, the [access gate](#tool-access-control) (`IAIToolAccessGate`) offers a tool only to a caller its rule allows and checks each call. The tools an agent uses are offered and checked for the agent's caller, so an agent set this way runs, without asking, each tool its caller may use.
- `AIProfileCompletionContextBuilderHandler` resolves each profile's settings into a `ToolApprovalPolicy` under `AICompletionContextKeys.ToolApprovalPolicy` (read it with `GetToolApprovalPolicy()`), and the tool pipeline passes it to the tool materializer as `ToolMaterializationOptions.ApprovalPolicy`.
- It does not change `ExposeAllTools` of the MCP server or WebMCP, nor the post-session tasks, where a tool that requires an approval never runs.

Turn it on only for a profile whose tools are safe to run unchecked wherever the profile is used: with it, a tool that sends, changes or deletes things also runs for a caller that nobody watches, and content the model reads (a document, a web page, an email) can lead it to call one.

#### Callers that cannot be asked

An approval needs a person who can click **Allow** or **Deny**. These callers have none, so where a profile asks, the answer is no: a tool that requires an approval does not run, and the model is told why.

| Caller | What it is | Ask for approval (default) | Allow all tools without asking |
|---|---|---|---|
| MCP client calling an agent | Another app, such as VS Code or Claude Desktop, calls one of your agents through the [MCP server](../mcp/server.md) | The agent's tools that require an approval do not run | Still do not run: there is no calling profile, and inside an agent the stricter side wins |
| MCP client calling a tool | The MCP server exposes a tool itself, not through a profile | The profile setting does not apply. A tool that requires an approval is never exposed, even when the `Tools` list names it | Same |
| A2A client | Another AI agent calls one of your agents through the [A2A host](../a2a/host.md) | The sample hosts' A2A host runs the agent with its tools turned off, so no tool runs. A host that turns them on follows this table | Same in the sample hosts: no tool runs |
| A2A connection | Your profile calls a remote agent, picked on the Capabilities tab | The remote agent runs on its own system, under that system's rules | Same |
| Voice | A realtime voice conversation | The tool does not run | It runs |

The text-only chat stream, the Claude and Copilot orchestrators, workflows, channels such as SMS and background work cannot ask either, and follow the same rule.

Asking through these callers is not built. MCP elicitation and the A2A `input-required` task state could carry an approval later, and a voice session could ask out loud.

### Renaming a Tool

Tool names are stored: on AI profiles and templates, on chat interactions, in the `Tools` lists of the MCP server and WebMCP settings, and in whatever a host derives from them (such as a permission for each tool). Give a renamed tool its earlier name as an alias, and the stored names keep working:

```csharp
builder.Services
    .AddCoreAITool<ListUsersTool>("listUsers")
        .WithAlias("searchForUsers", grantsAccess: true)
        .Selectable();
```

- A profile, template or chat interaction that still stores `searchForUsers` gets the `listUsers` tool. The model sees the tool under its current name.
- A `Tools` list of the MCP server or WebMCP settings that still names `searchForUsers` still exposes the tool.
- A dependency declared with the earlier name (`.WithDependency("searchForUsers")`) still resolves.
- With `grantsAccess: true`, the access check accepts the earlier name: when `IAIToolAccessEvaluator` authorizes the tool's name or that alias, the user may use the tool. A host that grants access by tool name therefore does not have to grant it again after a rename.
- Listings show the tool once, under its current name. `AIToolDefinitionOptions.Tools` and `GetSelectableTools()` do not list aliases.

Pass `grantsAccess: true` only for a rename, where the tool does what the earlier name did. When a narrower tool is merged into a broader one (a read-only `getOrder` into a `manageOrder` that can also cancel orders), add the earlier name with `.WithAlias("getOrder")` alone: stored names still resolve, but a role granted only `getOrder` does not get `manageOrder`. `.WithAliases(...)` adds aliases without access. `AIToolDefinitionEntry.AccessAliases` lists the aliases that carry access.

To look a tool up by a name that may be an alias, use `AIToolDefinitionOptions.TryGetTool(nameOrAlias, out definition)`. `ResolveToolName` and `ResolveToolNames` return the current names for stored names. `IAIToolsService.GetByNameAsync` also accepts an alias. A tool is registered as a keyed `AITool` under its current name only, so code that resolves `GetKeyedService<AITool>(name)` itself resolves the name with `ResolveToolName` first.

An alias must not be the name or an alias of another tool. When it is, the tool definitions fail to build with an `InvalidOperationException` that names both tools. This happens the first time the application reads `AIToolDefinitionOptions`, which is at startup or on the first request that uses AI tools. Call `.WithAlias(...)` once for each earlier name. When no stored data uses an earlier name anymore, remove the alias.

### Tool Purposes

Purpose tags allow the orchestrator to include tools automatically based on context:

| Constant | Value | When Auto-Included |
|----------|-------|-------------------|
| `AIToolPurposes.ContentGeneration` | `"content_generation"` | When the model wants to generate images or charts |
| `AIToolPurposes.DocumentProcessing` | `"document_processing"` | When documents are attached to the session |
| `AIToolPurposes.DataSourceSearch` | `"data_source_search"` | When data sources are configured |
| `AIToolPurposes.McpInvoke` | `"mcp_invoke"` | When the request has MCP connections (`AICompletionContext.McpConnectionIds`) |
| `AIToolPurposes.AgentDiscovery` | `"agent_discovery"` | When the request has A2A connections (`AICompletionContext.A2AConnectionIds`) or names agents (`AICompletionContext.AgentNames`) |

Purpose values are snake_case, like every value of `AIToolPurposes`.

A tool with the `McpInvoke` or `AgentDiscovery` purpose is bound to the completion context it is offered for. It reads that context with `AIFunctionArguments.GetOfferedCompletionContext()` and checks each call against its selection, so what it reaches is what decided to offer it. Only these tools are bound, by `SystemToolRegistryProvider`, and only for the length of a call; every other tool reads `null`. There is no way yet for another tool to ask for a binding.

## Tool Dependencies

Use dependencies when one tool expects another tool to be present in the same completion.

```csharp
builder.Services
    .AddCoreAITool<CreateContentItemTool>("create_content_item")
        .WithTitle("Create Content Item")
        .WithDescription("Creates a content item from validated structured input.")
        .WithDependency("get_content_item_schema")
        .Selectable();

builder.Services
    .AddCoreAITool<GetContentItemSchemaTool>("get_content_item_schema")
        .WithTitle("Get Content Item Schema")
        .WithDescription("Returns the schema and required fields for a content type.");
```

When `create_content_item` is selected, CrestApps.Core automatically expands the tool set to include `get_content_item_schema` when that dependency is registered. The same dependency expansion is also applied when built-in system-tool selection brings in a tool with registered dependencies.

Dependency behavior:

- missing dependencies are ignored safely
- shared and circular dependency graphs are deduplicated
- profiles and chat interactions only need to store the top-level tool name
- dependency tools can stay hidden system tools when they should not be assigned directly in the UI

## Implementing a Tool

Tools inherit from `AITool` (which extends `AIFunction` from `Microsoft.Extensions.AI`):

```csharp
public sealed class WeatherTool : AITool
{
    public const string TheName = "get-weather";

    // Tool parameters are defined as a record or class
    private sealed record WeatherInput(string Location, string Units = "celsius");

    protected override async ValueTask<object> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        var input = arguments.Deserialize<WeatherInput>();
        // Call weather API...
        return new { Temperature = 22, Condition = "Sunny", Location = input.Location };
    }
}
```

Register it:

```csharp
builder.Services
    .AddCoreAITool<WeatherTool>(WeatherTool.TheName)
        .WithTitle("Weather")
        .WithDescription("Gets current weather for a location.")
        .WithCategory("Utilities")
        .Selectable();
```

## Tool Access Control

One component decides who gets a tool: `IAIToolAccessGate`. It answers two questions with the same rules:

- **May the tool be offered to this caller?** Asked with no arguments, before anything reaches the model. A tool that is not offered leaves no trace in the request: it is not in the tool list, the system prompt, the plan, `findToolsForTask`, the MCP server's list or WebMCP.
- **May this call run?** Asked with the arguments the model chose, right before the tool runs, whichever way the call came in.

The profile or the interaction still decides which tools a request could use. The gate then keeps the ones its caller may use.

### Access rules: who may call a tool

A tool runs in many places: a signed-in person's chat, a public chat, a phone call, an MCP client with an API key, an agent, or background work. So a tool does not check permissions in its own code. It declares one rule when it is registered:

| Method | Offered to | A call runs when |
|--------|------------|------------------|
| `.AnonymousSafe()` | Everyone, signed in or not | Always. For a tool that only reads public data or acts on the caller's own session |
| `.RequireSignedInUser()` | A signed-in person | The caller is a signed-in person. A visitor and a [service identity](#callers-visitors-people-and-services) are refused |
| `.RequirePermission(requirement)` | A caller who meets the ASP.NET Core `IAuthorizationRequirement` | The same check, with the application's `IAuthorizationService`. A visitor or a service identity can meet it too, where the application grants it, except that a visitor never gets a `Destructive` or `Security` tool through a permission |
| `.RequirePolicy<TPolicy>()` | A caller the policy's `CanOfferAsync` allows: one who could call the tool for some record | Your `IAIToolAccessPolicy` allows this call. For an answer that depends on the record or the arguments |

A rule such as `.RequirePermission(...)` decides who may call the tool, not which records it returns or changes. A tool that works on records still lets its domain services decide, for each record, what the caller may see or change, or uses `.RequirePolicy<TPolicy>()` so a policy decides each call with the record in hand. A permission to list orders does not mean the caller may see every order.

```csharp
builder.Services
    .AddCoreAITool<SearchHelpTool>("searchHelp")
        .AnonymousSafe();

builder.Services
    .AddCoreAITool<SaveNoteTool>("saveNote")
        .RequireSignedInUser();

builder.Services
    .AddCoreAITool<ListOrdersTool>("listOrders")
        .RequirePermission(new ManageOrdersRequirement());

builder.Services
    .AddCoreAITool<GetInvoiceTool>("getInvoice")
        .RequirePolicy<OwnInvoicePolicy>();
```

A tool without a rule is never offered and never runs.

#### Policies

A policy gets the caller (`context.Caller`, with its `Trust`), the arguments the model chose and the services of the call. Pass the record it loaded to `Allow`, and the tool reads it with `GetAuthorizedRecord<T>()` instead of loading it again:

```csharp
public sealed class OwnInvoicePolicy : IAIToolAccessPolicy
{
    private readonly IInvoiceStore _store;

    public OwnInvoicePolicy(IInvoiceStore store)
    {
        _store = store;
    }

    // Offered to anyone who has at least one invoice.
    public async ValueTask<bool> CanOfferAsync(AIToolOfferContext context, CancellationToken cancellationToken = default)
        => !context.Caller.IsVisitor && await _store.HasAnyAsync(context.User.Identity.Name, cancellationToken);

    public async ValueTask<AIToolAccessDecision> AuthorizeAsync(AIToolAccessContext context, CancellationToken cancellationToken = default)
    {
        context.Arguments.TryGetFirstString("number", out var number);

        var invoice = await _store.FindAsync(number, cancellationToken);

        // The same answer for an invoice that does not exist and one that belongs to someone else.
        return invoice is not null && invoice.Owner == context.User.Identity.Name
            ? AIToolAccessDecision.Allow(invoice)
            : AIToolAccessDecision.Refuse("The user has no invoice with that number.");
    }
}

// In GetInvoiceTool:
var invoice = arguments.GetAuthorizedRecord<Invoice>();
```

- `CanOfferAsync` is optional. By default a policy tool is offered to a signed-in person, and to a visitor when the policy sets `DecidesForVisitors`. It is not offered to a service identity, since a policy that declares nothing cannot say what a service may do. Each call is decided by `AuthorizeAsync`.
- A policy that has a permission behind it derives from `AIToolPermissionPolicyBase` and returns that permission's requirement from `Requirement`. The tool is then offered to every caller who holds the permission without a record, people and service identities alike, and `AuthorizeAsync` still decides each record.
- `context.IsSignedInUser` is `true` only for a signed-in person. `context.IsAuthenticated` is also `true` for a service identity.
- A policy never runs for a visitor: the tool is not offered and a call is refused, so a policy that forgets to look at the caller does not open its tool. A policy that serves visitors on purpose, such as one that identifies a phone or SMS customer from the conversation, sets `DecidesForVisitors => true`.
- `.RequirePolicy<TPolicy>()` creates the policy from the services of the call. Register it yourself only to choose its lifetime.

`GetAuthorizedRecord<T>()` returns `null` when the policy passed no record of that type on. A tool that works on the caller's own data, such as the user memory tools, still reads who the caller is to find that data; what it no longer does is decide whether they may call it.

#### Callers: visitors, people and services

The caller of a request comes from [`IUserAccessor`](#iuseraccessor). The gate sees it as an `AIToolCaller` with a `Trust`:

| Trust | Who | Notes |
|-------|-----|-------|
| `Visitor` | Nobody is signed in, or there is no principal at all | A `null` principal is a visitor. Nothing is trusted because nobody is named |
| `User` | A signed-in person | |
| `Service` | Work without a person, run as a service identity | Its principal carries the `AIServiceIdentity.ClaimType` claim and the `AIServiceIdentity.AuthenticationType`. `RequireSignedInUser` refuses it; permissions and policies decide on its grants |

Work that runs without a person, such as post-session processing, a workflow, or a call from an MCP or A2A client with a key, asks the host for its identity through `IAIServiceIdentityProvider`:

```csharp
public sealed class MyServiceIdentityProvider : IAIServiceIdentityProvider
{
    public ValueTask<ClaimsPrincipal> GetPrincipalAsync(AIServiceIdentityContext context, CancellationToken cancellationToken = default)
    {
        if (context.Kind != AIServiceIdentityKind.PostSession)
        {
            // Null: the work runs as a visitor.
            return ValueTask.FromResult<ClaimsPrincipal>(null);
        }

        return ValueTask.FromResult(AIServiceIdentity.CreatePrincipal("post-session", [new Claim(ClaimTypes.Role, "Analyst")]));
    }
}

builder.Services.AddScoped<IAIServiceIdentityProvider, MyServiceIdentityProvider>();
```

The default provider returns `null`, so such work runs as a visitor and only gets `AnonymousSafe` tools. Post-session processing asks for `AIServiceIdentityKind.PostSession` and runs as the returned identity, or as a visitor, never as the person who closed the chat. To run your own background work as a service identity:

```csharp
var principal = await serviceProvider.ResolveAIServiceIdentityAsync(
    new AIServiceIdentityContext(AIServiceIdentityKind.Workflow, serviceProvider) { WorkflowId = workflowId },
    cancellationToken);

// Begin the scope here, in the method that runs the work. A null principal runs the work as a visitor.
using var caller = serviceProvider.BeginAIServiceIdentityScope(principal);

// Every tool offered and called here is decided for that identity.
```

:::warning Begin the scope in the method that runs the work
The caller lives in an `AsyncLocal<T>`. A value set inside an `async` method is undone when that method returns, so a helper that is `async` cannot begin the scope for its caller. Resolve the principal with the `async` method, then call `BeginAIServiceIdentityScope` (or `IUserAccessor.BeginScope`) synchronously where the work runs.
:::

A client that signs in with a key, such as the A2A host's API key or the MCP server's API key in the sample hosts, is let in by the key, and the key grants it nothing more. `GetKeyClientPrincipalAsync` asks the provider with `AIServiceIdentityKind.A2AKey` or `McpKey`; the client is the service identity the provider returns, or else a visitor. So a key shared by every client never passes `RequireSignedInUser`, and it gets no permission the application does not grant to visitors or to the service identity it chose. An endpoint that lets in only clients with the key remembers that it accepted the key (the sample A2A host uses `HttpContext.Items`), because the principal of a key client cannot say so.

`AIServiceIdentity.IsServicePrincipal` accepts only an authenticated identity whose authentication type is `AIServiceIdentity.AuthenticationType` and that carries the `AIServiceIdentity.ClaimType` claim, as `CreatePrincipal` and `EnsureServicePrincipal` make. The claim on any other identity, such as one mapped from an external token, is ignored. The authentication type `AIService` is reserved for the service principals Core makes: a host must not name an authentication scheme or a token type `AIService`.

:::warning App-only tokens are signed-in users by default
`AIToolCaller.FromPrincipal` treats any authenticated principal that is not a service identity as a signed-in user (`User`). That includes an app-only token, such as one issued with the OAuth client credentials grant, which names an application and no person, so `RequireSignedInUser` lets it through. A host that accepts such tokens should classify them as service callers: register its own `IAIToolAccessGate` that turns such a caller into a service caller (mark the principal with `AIServiceIdentity.EnsureServicePrincipal` and read it again with `AIToolCaller.FromPrincipal`) and passes the call on to `DefaultAIToolAccessGate`. CrestApps.OrchardCore does this for API keys, host keys and OpenID applications that sign in without a user.
:::

#### How a call is checked

- Every tool a request gets, whatever its source, is wrapped in one access check. The check is outside the approval wrapper, so a call the caller may not make is refused before the tool runs, and an earlier approval does not stand in for it. A tool the caller's rule does not allow is never offered, so no approval card is shown for it. A policy that decides per record can still refuse a call after a person approved it.
- A refused call does not run the tool. The model gets a short text that says so, the call is counted in `crestapps.core.ai.tool.denied`, and it is recorded in the audit sink as `Denied`, with the gate's reason (`call_access`, `no_rule`, `access_error`, `no_longer_offered`...) and whatever approval it had. A call a person rejected, or did not answer, is recorded as `Denied` too (`rejected` or `not_answered`), with the approval `Person`.
- A check that cannot run refuses the call: the policy throws, or `AIFunctionArguments.Services` is not set. An offer check that throws does not offer the tool, logs the error and is not remembered, so the next offer check asks again.
- The decision to offer is cached for the DI scope (one request), per tool, caller and rule. An offer may therefore depend only on those: a permission revoked during a request is still offered until the request ends, while each call is decided again. A long-lived scope, such as a background job's, should not hold offers across callers' permission changes.
- A second rule on the same tool throws, and so does `.AnonymousSafe()` on a `Destructive` or `Security` tool.

#### Tools that declare no rule

There is no default rule. A tool that declares nothing is not offered, is not listed or callable over the [MCP server](../mcp/server.md) or [WebMCP](../mcp/webmcp.md), and a call that still reaches it is refused and logs an error with the name of the tool. `AIToolDefinitionOptions.RequireAccessRules` is obsolete and has no effect.

`AIToolDefinitionOptions.GetToolsWithoutAccessRule()` names the tools that still need one; assert in a test that it is empty. Every tool the framework ships declares a rule.

#### Changing a rule or the decision

A host can replace the rule of a tool that a library registered:

```csharp
builder.Services.PostConfigure<AIToolDefinitionOptions>(options =>
    options.Tools["generate_image"].AccessRule = AIToolAccessRule.ForPermission(new StaffRequirement()));
```

To decide differently, register your own `IAIToolAccessGate`, or derive from `DefaultAIToolAccessGate` and override `AuthorizePermissionAsync`, `OfferPolicyAsync` or `AuthorizePolicyAsync`. `AuthorizePermissionAsync(caller, resource, requirements, services, cancellationToken)` decides every permission check: a rule's requirement in code, and each check `IAIToolPermissionResolver` gives for permissions configured as data (`PermissionNames`, and a default permission), with the resource it names. Override it once and every permission rule follows. Both the offer and the call go through the gate, so they never disagree. `IAIToolCallAuthorizer` is obsolete. An authorizer a host still registers is asked about each call of a tool that needs a permission or a policy, after the gate allows it, and both must allow the call. It is not asked about offers, so move its logic into the gate.

#### Tools that are not registered in code

Every entry a [tool registry provider](#custom-tool-registry-provider) returns carries an `AIToolAccessSubject`: the rule, kind and approval of the tool, and who it is. The registry drops an entry without one and logs a warning. The framework's own sources set one:

| Source | Subject |
|--------|---------|
| Tools registered with `AddCoreAITool` | `AIToolAccessSubject.ForDefinition`: the tool's own rule |
| [Tool instances](./tool-instances.md) | `ForToolInstance` |
| Tools of a remote MCP server | `ForMcpTool` |
| A2A agents | `ForA2AAgent` |
| Agent profiles | `ForAgentProfile` |
| Client tools (AG-UI) and browser page tools (WebMCP) | `ForClientTool` |
| The shared state tool | `ForSessionFunction` |

Tool instances, MCP connections, A2A connections and agent profiles store their own access rules on the record: `AIToolInstanceAccessMetadata`, `McpConnectionAccessMetadata`, `A2AConnectionAccessMetadata` and `AIAgentAccessMetadata`, each an `AIToolCallerSettings`. A record saved without one needs its default permission. See [Who may call an instance](./tool-instances.md#who-may-call-an-instance), [Who may call a connection's tools](../mcp/client.md#who-may-call-a-connections-tools), [Who may call a connection's agent](../a2a/client.md#who-may-call-a-connections-agent) and [Who may call an agent](./agents.md#who-may-call-an-agent). Client tools, WebMCP page tools and the shared state tool are `AnonymousSafe`: the client that declared a client tool runs it with its own rights, and the shared state tool acts only on the session of its request. The tools an agent uses are offered and checked for the caller of the agent.

A tool you resolve yourself (`GetKeyedService<AITool>(name)`) comes with its check, so it is not an instance of the tool's class. Use `tool.GetService<MyTool>()` to reach the class.

### Which tools a user may pick

`IAIToolAccessEvaluator` decides which tools a user may pick in the editors of profiles, templates and chat interactions. It does not decide offers or calls: the gate does that for every request, AI sessions and chat interactions alike.

```csharp
public interface IAIToolAccessEvaluator
{
    Task<bool> IsAuthorizedAsync(ClaimsPrincipal user, string toolName);
}
```

The default evaluator lets a user pick a tool registered in code when the gate would offer it to them, and any tool that is not registered in code. Hosts layer their editor permissions on top by registering their own evaluator. A saved interaction that names a tool its caller may not use does not get it: the gate leaves it out of the request.

### `IUserAccessor`

The caller of the completion pipeline comes from `IUserAccessor`, not from `IHttpContextAccessor`:

```csharp
public interface IUserAccessor
{
    ClaimsPrincipal User { get; set; }

    IDisposable BeginScope(ClaimsPrincipal user);
}
```

It follows the same shape as `IHttpContextAccessor`. The default implementation resolves the caller in three steps:

1. A principal set with `BeginScope` wins, until the returned scope is disposed.
2. Otherwise a principal assigned on the current asynchronous flow.
3. Otherwise `HttpContext.User` for ordinary HTTP requests.

This indirection exists because `IHttpContextAccessor.HttpContext` is unreliable inside SignalR hub invocations. Long-lived transports such as WebSockets, backplane-delivered invocations, and hosted SignalR services all run hub methods outside the request that opened the connection, so the accessor is frequently `null` there. The built-in hubs therefore assign `Context.User` at the start of every invocation:

```csharp
userAccessor.User = Context.User;

await DoWorkAsync();
```

The principal is tracked with an `AsyncLocal<T>`, exactly as `HttpContextAccessor` tracks the current request, so the assignment is confined to the invocation that made it. Concurrent connections never observe one another's caller, and the value does not leak back to the caller of the method that assigned it.

:::info A null principal is a visitor
`User` returns `null` when there is no caller at all, such as a background task. The gate treats it as a visitor: only `AnonymousSafe` tools, and permissions granted to visitors. Nothing runs as trusted because nobody is named. Work that needs more runs as a [service identity](#callers-visitors-people-and-services).
:::

Custom hosts that invoke completions outside of an HTTP request or a hub should set the caller themselves, with `BeginScope`, so the gate sees the right principal.

Scopes of the default `UserAccessor` may be disposed in any order and in any flow:

- Disposing a scope that is not the current one only marks it: the current scope keeps the flow, and when that one ends, the flow goes back to the nearest enclosing scope that is still open, never to one that was disposed.
- Ending a scope ends, for the flow that ends it, every scope begun inside it.
- A flow gets the principal it falls back to (the one assigned with `User`, or the HTTP request's) only once it has ended its scopes itself. A scope that ends in another flow fails closed for the flows that still hold it: a task started inside a scope that outlives it, or a flow whose scope another flow disposed, runs as a visitor, never as the user, until it ends the scope itself. A scope that encloses it and is still open keeps the flow. A visitor or service scope can narrow a person's rights, so falling back to the person would widen them.
- Setting `User` inside a scope does not replace the scope's principal. Setting it to `null` clears the assigned user; use `BeginScope(null)` for a visitor.

:::warning A custom accessor must override `BeginScope`
The default `BeginScope` on the interface sets `User` and puts the earlier principal back when the scope is disposed. That is only as isolated as your `User` setter. An accessor that keeps the principal in a singleton field or in `HttpContext.User` shows it to concurrent work while the scope is open, and work started inside the scope, such as `Task.Run`, may keep it after the scope is disposed. An accessor that is used for background work overrides `BeginScope` and keeps the principal per asynchronous flow, as the default `UserAccessor` does.
:::

### Auditing tool calls

Every call of a tool that writes, deletes, reaches outside the application or touches security (`Write`, `Destructive`, `External`, `Security`) goes to `IAIToolAuditSink` when it ends, with its outcome (`Succeeded` or `Failed`; `Failed` with the reason `cancelled` when its request was stopped while it ran). So does every call the gate refuses, whatever the tool's kind (`Denied`), and, once per request, the tools the gate did not offer to the caller (`NotOffered`, one record that names them all). The default sink, `LoggingAIToolAuditSink`, writes each record to the log at `Information`, with the names of the arguments but not their values: arguments often hold personal data. Set `AIToolAuditOptions.LogArgumentValues` to log the redacted values too; a refused call then also keeps the rule's own reason (`call_access: <reason>`), which can quote the arguments, rather than `call_access` alone. Every value the sink logs has its line breaks removed.

An `AIToolAuditRecord` holds:

| Property | Content |
| --- | --- |
| `ToolName`, `SubjectType`, `Kind` | The tool, what it is (code tool, instance, MCP tool, agent...) and what it does. |
| `Outcome`, `Reason` | What became of the call, and a short code for a refusal or a failure, such as `call_access`. |
| `CallerTrust`, `CallerName`, `CallerId` | Visitor, user or service, the identity name and the stable id of a signed-in caller (never claims or tokens). |
| `Approval`, `Approver` | Who let the call run (`AIToolApproval`): `NotRequired`, a `Person` (named in `Approver`) or the profile's `Policy`. A call a person rejected, or left unanswered, is `Denied` with `Person` and the reason `rejected` or `not_answered`. |
| `Path`, `EntryPath` | The path of the call: `chat`, `ag-ui`, `mcp`, `webmcp`, `a2a`, `voice`, `post-session` or `agent` (`AIToolCallPath`); and the protocol the request came in by, which differs from `Path` for a call an agent makes. |
| `CallId`, `TraceId` | The model's id of the call and the trace of the request, to join records with logs and traces. |
| `ProfileId`, `InteractionId`, `SessionId` | What the call ran under, when known. |
| `Arguments` | The arguments, redacted by `AIToolAuditArguments.Redact`: names that look like secrets (password, token, key, auth, bearer, session, otp, pin, cvv, ssn, cookie, signature...) are left out at any depth of a JSON value or object, and of JSON passed as text. So is the value of a name and value pair with such a name (`{"name":"Authorization","value":"..."}`, or a flat list of header names and values). The credentials a text or a URL spells out are replaced with `…`: user info and secret parameters of a URL, `api_key=x`, `Authorization: Bearer x`, a bearer or basic credential on its own, and JSON Web Tokens. Values are cut to 256 characters, and line breaks are replaced. **Free text can still hold personal data**, and a secret nothing marks as one ("the password is x"): a sink that keeps the values should treat them as personal data. |
| `DeniedTools`, `DeniedToolReasons`, `DeniedToolCount` | The tools a request did not offer, at most 100 of them, why each was left out (`not_allowed`, `no_rule`, `offer_error`, `connection_access`) and how many there were. |

Replace the sink to keep an audit trail:

```csharp
services.AddSingleton<IAIToolAuditSink, MyAuditTrailSink>();
```

Code that starts tool calls on a path of its own names it with `AIToolCallPath.Begin(path)` (or, for a scope that lives as long as a voice session, `AIInvocationContext.Items[AIToolCallPath.ItemKey]`). A host that checks access itself records with `AIToolAuditor.RecordCallAsync` and `AIToolAuditor.RecordOfferDenialsAsync`. A sink that throws does not stop the call; the failure is logged. A call that carries no services, so no sink can be reached, is written to the log instead: a refused or failed call as a warning.

A change that widens or narrows who may reach a tool is recorded too: accepting or revoking the tools of an MCP connection writes an `AIToolAccessChangeRecord` (what changed and which setting of it, who changed it, before and after, and whether it loosened access) to `IAIToolAccessChangeSink`. An application records its own rule changes the same way, with `Change` set to `AIToolAccessChangeTypes.Added`, `Changed` or `Removed`, so every change lands in one sink. The default, `LoggingAIToolAccessChangeSink`, logs it at `Information`.

## Custom Tool Registry Provider

Supply tools from an external source (database, API, etc.):

```csharp
public sealed class MyToolRegistryProvider : IToolRegistryProvider
{
    public Task<IReadOnlyList<ToolRegistryEntry>> GetToolsAsync(
        AICompletionContext context,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ToolRegistryEntry> entries =
        [
            new ToolRegistryEntry
            {
                Id = "crm:lookup",
                Name = "lookupCustomer",
                Description = "Finds a customer by e-mail.",
                Source = ToolRegistryEntrySource.Local,

                // Required: says who may be offered and call the tool. An entry without one is dropped.
                AccessSubject = AIToolAccessSubject.Create(
                    AIToolAccessSubjectType.ToolInstance,
                    "lookupCustomer",
                    sourceId: "crm",
                    AIToolAccessRule.ForPermission(new ViewCustomersRequirement())),
                CreateAsync = _ => ValueTask.FromResult<AITool>(new LookupCustomerFunction()),
            },
        ];

        return Task.FromResult(entries);
    }
}

// Register
builder.Services.AddScoped<IToolRegistryProvider, MyToolRegistryProvider>();
```

The registry runs every provider, then keeps only the entries the [access gate](#tool-access-control) offers to the caller of the request. The materializer checks the offer again and wraps each tool in the access check, so an entry that never reaches the model also never runs.

## Complex Tool Example

A tool that queries an external API with nested object parameters, async operations, and error handling:

```csharp
public sealed class OrderLookupTool : AITool
{
    public const string TheName = "lookup-order";

    private sealed record OrderQuery(
        string OrderId,
        CustomerFilter Customer = null,
        bool IncludeLineItems = true);

    private sealed record CustomerFilter(
        string Email = null,
        string Phone = null);

    protected override async ValueTask<object> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        var logger = arguments.Services.GetRequiredService<ILogger<OrderLookupTool>>();
        var httpClientFactory = arguments.Services.GetRequiredService<IHttpClientFactory>();

        // Deserialize nested parameters
        var query = arguments.Deserialize<OrderQuery>();

        if (string.IsNullOrEmpty(query?.OrderId) && query?.Customer is null)
        {
            logger.LogWarning("AI tool '{ToolName}' requires an order ID or customer filter.", Name);
            return "Please provide either an order ID or customer information (email or phone).";
        }

        try
        {
            var client = httpClientFactory.CreateClient("OrderApi");

            HttpResponseMessage response;

            if (!string.IsNullOrEmpty(query.OrderId))
            {
                response = await client.GetAsync(
                    $"/api/orders/{Uri.EscapeDataString(query.OrderId)}?includeItems={query.IncludeLineItems}",
                    cancellationToken);
            }
            else
            {
                var searchParams = new Dictionary<string, string>();

                if (!string.IsNullOrEmpty(query.Customer?.Email))
                {
                    searchParams["email"] = query.Customer.Email;
                }

                if (!string.IsNullOrEmpty(query.Customer?.Phone))
                {
                    searchParams["phone"] = query.Customer.Phone;
                }

                var queryString = string.Join("&",
                    searchParams.Select(kvp => $"{kvp.Key}={Uri.EscapeDataString(kvp.Value)}"));

                response = await client.GetAsync(
                    $"/api/orders/search?{queryString}",
                    cancellationToken);
            }

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Order API returned {StatusCode} for tool '{ToolName}'.",
                    response.StatusCode, Name);

                return response.StatusCode == System.Net.HttpStatusCode.NotFound
                    ? "No order found matching the provided criteria."
                    : "Unable to look up the order at this time. Please try again later.";
            }

            var order = await response.Content.ReadFromJsonAsync<JsonElement>(
                cancellationToken: cancellationToken);

            return order;
        }
        catch (TaskCanceledException)
        {
            logger.LogWarning("Order API timed out for tool '{ToolName}'.", Name);
            return "The order lookup timed out. Please try again.";
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled exception in tool '{ToolName}'.", Name);
            return "An error occurred while looking up the order.";
        }
    }
}
```

Register it:

```csharp
builder.Services
    .AddCoreAITool<OrderLookupTool>(OrderLookupTool.TheName)
        .WithTitle("Order Lookup")
        .WithDescription("Looks up an order by ID or customer email/phone. Returns order details and line items.")
        .WithCategory("Commerce")
        .Selectable();
```

## Tool Error Handling

When `InvokeCoreAsync` throws an exception, the orchestrator catches it and returns an error message to the AI model so the conversation can continue. However, **best practice is to never throw from a tool**. Instead, catch exceptions and return a descriptive error string:

| Pattern | Behavior | Recommended |
|---------|----------|-------------|
| Return error string | Model sees the message and can respond to the user | ✅ Yes |
| Throw exception | Orchestrator catches, logs, returns generic error to model | ❌ Avoid |
| Return `null` | Model sees an empty result | ❌ Avoid |

```csharp
// ✅ Good: Return a user-friendly error message
protected override async ValueTask<object> InvokeCoreAsync(
    AIFunctionArguments arguments, CancellationToken cancellationToken)
{
    try
    {
        // ... tool logic
        return new { result = "success", data = someData };
    }
    catch (HttpRequestException ex)
    {
        logger.LogError(ex, "External API call failed in tool '{ToolName}'.", Name);
        return "The external service is temporarily unavailable. Please try again later.";
    }
}

// ❌ Avoid: Letting exceptions propagate
protected override async ValueTask<object> InvokeCoreAsync(
    AIFunctionArguments arguments, CancellationToken cancellationToken)
{
    // This will crash and return a generic error to the model
    var result = await httpClient.GetStringAsync("/api/data", cancellationToken);
    return result;
}
```

:::tip
Use guard clauses with `ILogger` at each validation point. This creates a clear audit trail and gives the AI model actionable error messages that it can relay to the user.
:::

## Tool Return Types

`InvokeCoreAsync` returns `ValueTask<object>`. The framework serializes the return value to JSON before passing it to the AI model. Here's how different return types are handled:

| Return Type | Serialization | Example |
|------------|---------------|---------|
| `string` | Passed as-is | `return "The weather is sunny."` |
| Anonymous object | Serialized to JSON | `return new { temp = 22, condition = "Sunny" }` |
| Record/class | Serialized to JSON | `return new WeatherResult { Temp = 22 }` |
| `JsonElement` | Passed as raw JSON | `return JsonDocument.Parse(apiResponse).RootElement` |
| Primitive (int, bool) | Converted to string | `return 42` → `"42"` |
| `null` | Empty result | Avoid — return an error string instead |

For complex return types, use explicit JSON serialization for maximum control:

```csharp
protected override async ValueTask<object> InvokeCoreAsync(
    AIFunctionArguments arguments, CancellationToken cancellationToken)
{
    var result = await FetchDataAsync(cancellationToken);

    // Explicit serialization with custom options
    return JsonSerializer.Serialize(new
    {
        result.Id,
        result.Name,
        result.Description,
        result.CreatedUtc,
        ItemCount = result.Items.Count,
    });
}
```

:::info
Keep return values concise. Large JSON payloads consume tokens and may hit model context limits. Return only the fields the AI model needs to formulate a response.
:::

## Testing Tools

Unit test tools by creating a mock `AIFunctionArguments` with the required services:

```csharp
public sealed class WeatherToolTests
{
    [Fact]
    public async Task InvokeAsync_WithValidLocation_ShouldReturnWeatherData()
    {
        // Arrange
        var mockHandler = new MockHttpMessageHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { temp = 22, condition = "Sunny" }),
            });

        var httpClient = new HttpClient(mockHandler)
        {
            BaseAddress = new Uri("https://api.weather.test/"),
        };

        var httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient("WeatherApi").Returns(httpClient);

        var services = new ServiceCollection()
            .AddSingleton(httpClientFactory)
            .AddLogging()
            .BuildServiceProvider();

        var tool = new WeatherTool();

        var arguments = new AIFunctionArguments(
            new Dictionary<string, object>
            {
                ["Location"] = "Seattle",
                ["Units"] = "celsius",
            })
        {
            Services = services,
        };

        // Act
        var result = await tool.InvokeAsync(arguments);

        // Assert
        Assert.NotNull(result);
        var json = result.ToString();
        Assert.Contains("22", json);
        Assert.Contains("Sunny", json);
    }

    [Fact]
    public async Task InvokeAsync_WithMissingLocation_ShouldReturnErrorMessage()
    {
        // Arrange
        var services = new ServiceCollection()
            .AddLogging()
            .BuildServiceProvider();

        var tool = new WeatherTool();

        var arguments = new AIFunctionArguments(
            new Dictionary<string, object>())
        {
            Services = services,
        };

        // Act
        var result = await tool.InvokeAsync(arguments);

        // Assert
        Assert.NotNull(result);
        Assert.Contains("location", result.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private sealed class MockHttpMessageHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(response);
    }
}
```

:::tip
Test tools in isolation from the AI model. Focus on:
1. **Valid input** → correct API call and return value
2. **Missing/invalid input** → descriptive error string (no exceptions)
3. **External service failure** → graceful error message
4. **Cancellation** → respects `CancellationToken`
:::
