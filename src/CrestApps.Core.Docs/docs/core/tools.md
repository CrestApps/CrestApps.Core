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
| `.AsRead()` / `.AsWrite()` / `.AsDestructive()` / `.AsExternal()` / `.AsSecurity()` | Says what the tool does (its kind). See [Tool Kinds](#tool-kinds) |
| `.WithKind(AIToolKind)` | Sets the kind from a value |
| `.AnonymousSafe()` / `.RequirePermission(IAuthorizationRequirement)` / `.RequirePolicy<TPolicy>()` | Says who may call the tool. Declare exactly one. See [Access rules](#access-rules-who-may-call-a-tool) |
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
- `ExposeAllTools` of the [MCP server](../mcp/server.md) and of [WebMCP](../mcp/webmcp.md) leaves out the `Destructive` and `Security` tools, and every tool that requires an approval (so `External` tools too, unless they call `.RequireApproval(false)`), because their clients call a tool directly and cannot be asked. Name such a tool in the `Tools` list to expose it.
- The MCP server tells its clients the kind through the MCP tool annotations (`readOnlyHint`, `destructiveHint`, `openWorldHint`), and the WebMCP tool list has a `kind` value for each tool.
- `AIToolDefinitionEntry.Kind` and `ToolRegistryEntry.Kind` carry the kind, so a tool picker or a custom tool pipeline can read it.

A tool registered without a kind has `AIToolKind.Unspecified` and behaves as before: it asks for an approval only when its registration calls `.RequireApproval()`, and `ExposeAllTools` includes it unless it does. An approval is a confirmation for the person in the chat, not an access check. Callers that cannot ask for an approval are described in [AG-UI tool approvals](./ag-ui.md#tool-approvals).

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

- **A tool's own floor is never lowered.** A tool registered with an explicit `.RequireApproval()` (`AIToolDefinitionEntry.RequiresApprovalExplicit`), and a consequential WebMCP page tool while **Allow consequential page tools** is off, have an approval floor (`ToolRegistryEntry.ApprovalFloor`): they ask, whatever the profile says.
- **Inside an agent, the stricter side wins.** A call an agent makes runs without asking only when both the agent's profile and the profile that calls it allow it (`ToolApprovalPolicy.ForAgent`). An agent set to Allow all still asks when its caller asks, so one shared or always-available agent cannot take approvals away from the profiles that use it. A caller with no profile, such as an MCP client that calls the agent directly, allows nothing.
- **Each call is audited.** A tool that runs without asking is wrapped so that every call writes an Information log (the tool, its kind, whether an agent made the call, and the chat session) and adds to the `crestapps.core.ai.tool.auto_approved` counter, tagged with the reason, the tool kind and whether an agent made the call. A tool that is not an `AIFunction` cannot be audited, so it is still left out.
- **Only the approval is skipped.** The profile still has only the tools picked for it, and the access checks are unchanged: a Chat Interaction checks each listable tool it picked with `IAIToolAccessEvaluator`, and an AI Session runs the profile's tools as configured. An agent's tools follow the agent, not the person who reaches it, so control who can use an agent that runs its tools without asking.
- `AIProfileCompletionContextBuilderHandler` resolves each profile's settings into a `ToolApprovalPolicy` under `AICompletionContextKeys.ToolApprovalPolicy` (read it with `GetToolApprovalPolicy()`), and the tool pipeline passes it to the tool materializer as `ToolMaterializationOptions.ApprovalPolicy`.
- It does not change `ExposeAllTools` of the MCP server or WebMCP, nor the post-session tasks, where a tool that requires an approval never runs.

Turn it on only for a profile whose tools are safe to run unchecked wherever the profile is used: with it, a tool that sends, changes or deletes things also runs for a caller that nobody watches, and content the model reads (a document, a web page, an email) can lead it to call one.

#### Callers that cannot be asked

An approval needs a person who can click **Allow** or **Deny**. These callers have none, so where a profile asks, the answer is no: a tool that requires an approval does not run, and the model is told why.

| Caller | What it is | Ask for approval (default) | Allow all tools without asking |
|---|---|---|---|
| MCP client calling an agent | Another app, such as VS Code or Claude Desktop, calls one of your agents through the [MCP server](../mcp/server.md) | The agent's tools that require an approval do not run | Still do not run: there is no calling profile, and inside an agent the stricter side wins |
| MCP client calling a tool | The MCP server exposes a tool itself, not through a profile | The profile setting does not apply. `ExposeAllTools` leaves the tool out; a tool named in the `Tools` list runs, because naming it is the host's decision | Same |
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

Two things decide whether a tool runs:

- **The tool's access rule** says who may call it. The framework checks it right before every call, whichever way the call came in.
- **The profile or the interaction** decides which tools the model is offered, described further down.

### Access rules: who may call a tool

A tool runs in many places: a signed-in person's chat, a public chat, a phone call, an MCP client with an API key, an agent, or background work. So a tool does not check permissions in its own code. It declares one rule when it is registered:

| Method | Who may call the tool |
|--------|-----------------------|
| `.AnonymousSafe()` | Anyone, signed in or not. For a tool that only reads public data or acts on the caller's own session |
| `.RequirePermission(requirement)` | A caller who meets an ASP.NET Core `IAuthorizationRequirement`, checked with the application's `IAuthorizationService`. A visitor can meet it too, where the application grants the permission to visitors |
| `.RequirePolicy<TPolicy>()` | A signed-in caller your `IAIToolAccessPolicy` allows. For an answer that depends on the record or the arguments |

```csharp
builder.Services
    .AddCoreAITool<SearchHelpTool>("searchHelp")
        .AnonymousSafe();

builder.Services
    .AddCoreAITool<ListOrdersTool>("listOrders")
        .RequirePermission(new ManageOrdersRequirement());

builder.Services
    .AddCoreAITool<GetInvoiceTool>("getInvoice")
        .RequirePolicy<OwnInvoicePolicy>();
```

A policy gets the caller, the arguments the model chose and the services of the call. Pass the record it loaded to `Allow`, and the tool reads it with `GetAuthorizedRecord<T>()` instead of loading it again:

```csharp
public sealed class OwnInvoicePolicy : IAIToolAccessPolicy
{
    private readonly IInvoiceStore _store;

    public OwnInvoicePolicy(IInvoiceStore store)
    {
        _store = store;
    }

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

`GetAuthorizedRecord<T>()` returns `null` when the policy passed no record of that type on. A tool that works on the caller's own data, such as the user memory tools, still reads who the caller is to find that data; what it no longer does is decide whether they may call it.

How the check behaves:

- A call nobody makes, such as post-session work, a workflow or a background task, runs only the `AnonymousSafe` tools, because there is nobody to check. A host that trusts such work registers an [`IAIToolCallAuthorizer`](#changing-a-rule-or-the-decision).
- A visitor who is not signed in is checked against a permission like anyone else. To keep visitors out of a tool whatever they are granted, use a requirement that needs a signed-in user, such as `DenyAnonymousAuthorizationRequirement`. A policy never runs for a visitor: the call is refused, so a policy that forgets to look at the caller does not open its tool.
- A refused call does not run the tool. The model gets a short text that says so, and the call is counted in `crestapps.core.ai.tool.denied`.
- A check that cannot run refuses the call: the policy throws, or `AIFunctionArguments.Services` is not set.
- `.RequirePolicy<TPolicy>()` creates the policy from the services of the call. Register it yourself only to choose its lifetime.
- A second rule on the same tool throws, and so does `.AnonymousSafe()` on a `Destructive` or `Security` tool.
- An approval is asked before the rule is checked, so a person can be asked to approve a call that is then refused.

#### Tools that declare no rule

There is no default rule, and every tool needs one: `AIToolDefinitionOptions.RequireAccessRules` is `true` by default. A tool that declares nothing is not offered to a model (`DefaultToolMaterializer`), is not listed or callable over the [MCP server](../mcp/server.md) or [WebMCP](../mcp/webmcp.md), and a call that still reaches it is refused and logs an error with the name of the tool.

`AIToolDefinitionOptions.GetToolsWithoutAccessRule()` names the tools that still need one; assert in a test that it is empty. Every tool the framework ships declares a rule, and a rule that is declared is always checked.

A host that has tools without a rule can turn the requirement off while it declares them. Those tools then run without a check:

```csharp
builder.Services.Configure<AIToolDefinitionOptions>(options => options.RequireAccessRules = false);
```

#### Changing a rule or the decision

A host can replace the rule of a tool that a library registered:

```csharp
builder.Services.PostConfigure<AIToolDefinitionOptions>(options =>
    options.Tools["generate_image"].AccessRule = AIToolAccessRule.ForPermission(new StaffRequirement()));
```

To decide the calls differently, for example to trust background work or to accept a caller the application identifies in another way, register an `IAIToolCallAuthorizer`. It is asked about every call of a tool that needs a permission or a policy.

#### What the rules do not cover

Access rules belong to tools registered with `AddCoreAITool`. Tools that are created in another way have none: [tool instances](./tool-instances.md), tools of a remote MCP server, agents, page tools of the browser and the shared state tool. The tools an agent uses are checked as usual, for the caller of the agent.

A tool you resolve yourself (`GetKeyedService<AITool>(name)`) comes with its check, so it is not an instance of the tool's class. Use `tool.GetService<MyTool>()` to reach the class.

### AI Sessions — the profile decides which tools are offered

For an **AI Session**, the **AI Profile decides which tools the model is offered**. A profile only exposes the
tools its author selected — the profile-selected functions, the MCP connections attached to the
profile, and the context-driven system tools. Every one of those is curated by an operator when the
profile is configured. The runtime does **not** hide a tool from a caller who may not use it: the tool's
[access rule](#access-rules-who-may-call-a-tool) refuses the call instead, and a tool without a rule runs for
everyone who can use the profile. This matters because a session may be **anonymous** — it runs the profile
exactly as configured.

Which tools are offered is therefore decided where the profile is configured — for example, the
profile's Capabilities tab in the consuming application — rather than at completion time. Profile editors already list only selectable (non-system, non-hidden) tools; consuming
applications own that selection UI and any permission checks around it.

### Chat Interactions — `IAIToolAccessEvaluator` re-verifies listable tools

A **Chat Interaction** is different: there is no session. Each interaction persists its own settings
(model, prompt, and the selected tool names) and starts a chat from them. Because those saved tool
names are attacker-controllable, a caller who tampered with an interaction could reference a
selectable tool they were never granted. To close that gap, when a Chat Interaction sends a message
the completion pipeline re-checks every **listable** (user-selectable) tool against
`IAIToolAccessEvaluator`:

```csharp
public interface IAIToolAccessEvaluator
{
    Task<bool> IsAuthorizedAsync(ClaimsPrincipal user, string toolName);
}
```

Tools the caller is not authorized for are excluded from the request (and reported in a single
`Warning` log entry) rather than failing it. Only listable tools are checked — **system tools**
(auto-injected by the orchestrator) and **hidden/dependency tools** are never subject to the check.
A `null` caller (a trusted server-side invocation such as a background task) skips the check
entirely.

The default implementation permits every tool. Consuming applications that enforce per-user tool
permissions replace it with an authorization-aware implementation, using the same permission model
that backs the Chat Interaction tool-selection UI.

### `IUserAccessor`

The caller principal used by the completion pipeline (for auditing, rate limiting, and any
host-side policy) comes from `IUserAccessor`, not from `IHttpContextAccessor`:

```csharp
public interface IUserAccessor
{
    ClaimsPrincipal User { get; set; }
}
```

It follows the same shape as `IHttpContextAccessor`. The default implementation resolves the caller in two steps:

1. If a principal was assigned on the current asynchronous flow, that principal wins.
2. Otherwise it falls back to `HttpContext.User` for ordinary HTTP requests.

This indirection exists because `IHttpContextAccessor.HttpContext` is unreliable inside SignalR hub invocations. Long-lived transports such as WebSockets, backplane-delivered invocations, and hosted SignalR services all run hub methods outside the request that opened the connection, so the accessor is frequently `null` there. The built-in hubs therefore assign `Context.User` at the start of every invocation:

```csharp
userAccessor.User = Context.User;

await DoWorkAsync();
```

The principal is tracked with an `AsyncLocal<T>`, exactly as `HttpContextAccessor` tracks the current request, so the assignment is confined to the invocation that made it. Concurrent connections never observe one another's caller, and the value does not leak back to the caller of the method that assigned it.

:::info Null means "no caller"
`User` returns `null` only when there is no caller at all, such as a background task, a workflow, or a recipe running server-side. An unauthenticated caller is different: hubs and HTTP requests always provide a non-`null` `ClaimsPrincipal` with an unauthenticated identity.

The Chat Interaction check above skips a call that has no caller. A tool's [access rule](#access-rules-who-may-call-a-tool) does not: without a caller, only `AnonymousSafe` tools run.
:::

Custom hosts that invoke completions outside of an HTTP request or a hub should assign the caller themselves so host-side policy sees the right principal.

## Custom Tool Registry Provider

Supply tools from an external source (database, API, etc.):

```csharp
public sealed class MyToolRegistryProvider : IToolRegistryProvider
{
    public async ValueTask<IEnumerable<AIToolMetadataEntry>> GetToolsAsync(
        AICompletionContext context,
        CancellationToken cancellationToken = default)
    {
        // Return tools dynamically based on context
    }
}

// Register
builder.Services.AddScoped<IToolRegistryProvider, MyToolRegistryProvider>();
```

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
