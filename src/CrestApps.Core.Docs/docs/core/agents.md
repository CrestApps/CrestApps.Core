---
sidebar_label: AI Agents
sidebar_position: 15
title: AI Agents
description: Delegate tasks to specialized sub-agents that the primary AI model can invoke as tools during orchestration.
---

# AI Agents

> Purpose-built AI profiles that the primary model can invoke as tools — each with its own system prompt, deployment, and capabilities.

## Quick Start

Agents are available automatically when orchestration is enabled:

```csharp
builder.Services
    .AddCoreAIServices()
    .AddCoreAIOrchestration(); // registers AgentToolRegistryProvider
```

Create an agent profile, then link it to a chat profile:

```csharp
// 1. Create an agent profile
var agent = new AIProfile
{
    Type = AIProfileType.Agent,
    Name = "code-reviewer",
    DisplayText = "Code Reviewer",
    Description = "Reviews code for bugs, security issues, and best practices.",
    ChatDeploymentName = "gpt-4o-deployment",
};
agent.Put(new AgentMetadata { Availability = AgentAvailability.OnDemand });

await profileManager.CreateAsync(agent);

// 2. Link it to a chat profile
chatProfile.Put(new AgentInvocationMetadata { Names = ["code-reviewer"] });
await profileManager.UpdateAsync(chatProfile);
```

The primary model can now call the `code-reviewer` agent as a tool during orchestration.

## Problem & Solution

A single AI profile often needs to handle diverse tasks — code review, translation, data analysis, summarization. Cramming all instructions into one system prompt leads to:

- **Conflicting instructions** — a translator prompt fights with a code review prompt
- **Model confusion** — the model struggles with broad, unfocused responsibilities
- **No isolation** — all tasks share the same deployment, token limits, and context

Agents solve this by allowing the primary model to **delegate** to specialized sub-agents:

| Concern | Without Agents | With Agents |
|---------|---------------|-------------|
| System prompt | One monolithic prompt for all tasks | Each agent has a focused prompt |
| Model selection | Single deployment for everything | Each agent can use a different deployment |
| Token budget | Shared across all capabilities | Each agent runs its own completion |
| Scope | Everything in one context | Isolated per-task context |

## How Agents Work

```
User message
    │
    ▼
┌──────────────────┐
│  Primary Model   │  ← Chat profile with tools + agents
│  (Orchestrator)  │
└────────┬─────────┘
         │ calls agent tool
         ▼
┌──────────────────┐
│  AgentProxyTool  │  ← Receives { "prompt": "Review this code..." }
└────────┬─────────┘
         │ builds agent context
         ▼
┌──────────────────┐
│  Agent Model     │  ← Agent profile (own system prompt, deployment)
│  (tools disabled)│
└────────┬─────────┘
         │ returns response
         ▼
┌──────────────────┐
│  Primary Model   │  ← Incorporates agent's response and continues
│  (continues)     │
└──────────────────┘
```

The primary model sees each agent as a regular tool with a `prompt` parameter. It decides when and how to invoke agents based on the user's request and the agent descriptions injected into the system message.

## Agent Availability

The `AgentAvailability` enum controls when an agent is included in orchestration:

| Mode | Behavior | Use Case |
|------|----------|----------|
| `OnDemand` | Included only when explicitly listed in `AgentInvocationMetadata` on the chat profile | Specialized agents (code review, translation) assigned per profile |
| `AlwaysAvailable` | Automatically included in every orchestration request | Core agents needed globally (safety checker, logging agent) |

```csharp
// On-demand: only available when a chat profile explicitly requests it
agent.Put(new AgentMetadata { Availability = AgentAvailability.OnDemand });

// Always available: included in every request automatically
agent.Put(new AgentMetadata { Availability = AgentAvailability.AlwaysAvailable });
```

**Token considerations:** `AlwaysAvailable` agents increase token usage on every request because their descriptions are always present in the system message and their tool definitions are always registered. Use `OnDemand` to minimize cost.

`AlwaysAvailable` agents are **hidden from the user-facing agent selection list** (they are included automatically, so there is nothing to select), yet they remain discoverable and invocable — including through the A2A host — like any other agent.

### Who may call an agent

An agent profile says who may call it in `AIAgentAccessMetadata` (stored in `Properties`): `Callers` is `Default`, `Anyone`, `SignedInUsers` or `Permissions` (any of the names in `Permissions`, which the application's `IAIToolPermissionResolver` resolves). A profile saved without it needs its **default permission**: the resolver's `ResolveDefaultAsync` for an `AgentProfile` resource. Orchard Core maps it to `AccessAIAgent` with the agent's name, that is the agent's own `Access AI agent - {name}` permission. A host that maps no default lets nobody call such an agent.

The gate checks the rule:

- when the agent is offered, whether it is ticked on the profile or always available, and when the system prompt lists it;
- when it is called (`AgentProxyTool`), whatever path reached it: a profile chat, the MCP server or an A2A host. A caller who may not call it gets the same answer as for a missing agent, and the call is recorded in the audit sink as `Denied` (`agent_access`), not as a failure. An agent that fails is recorded as `Failed`. A call the agent makes is recorded with the path `agent` and, in `EntryPath`, the protocol the request came in by;
- in the A2A discovery tools (`listAvailableAgents`, `findAgentForTask`). They tell the model of a remote agent's skill only when the request was offered that skill (its `a2a:{connectionId}:{skill}` entry), so they never name a remote skill the caller may not call.

An agent is of kind `External` (open world for MCP clients): it runs its own tools, which can reach anything. It needs no approval of its own, because each of its tools is offered, checked and approved for the same caller when the agent calls it. An agent that names tools, none of which its caller may use, and that has no data source, documents, MCP or A2A connections, could do nothing for that caller: it is not offered to them. An agent that names no tools is offered as before.

An agent defined in code (`AddAIAgent`) takes its rule from `AIAgentDefinition.Callers` and `Permissions`; the default needs its default permission too. A system agent you provide yourself sets `AIAgentAccessMetadata` on the profile it returns: without it the agent needs a default permission, which a roles page may never list for a system agent.

The built-in document agents (Tabular Data, PDF, Presentation and Word) are open to `Anyone`: everyone who can use the chat may hand them work, and each of their tools is checked for that caller at its own call. A saved agent profile with the name of one replaces it, its rule included. The guidance about uploaded files in the system prompt follows the same checks: it tells the model to delegate to one of these agents only when the caller is offered it. Without the Tabular Data Agent, spreadsheets are listed with the other documents.

Code that writes such guidance for an agent of its own asks `context.OffersAgentToCallerAsync("my-agent")` on the `OrchestrationContext` (namespace `CrestApps.Core.AI.Orchestration`) first.

### Tool-capable agents (controlled recursion)

By default a sub-agent runs as a single isolated completion with **tools disabled** (see [Recursion Prevention](#recursion-prevention)). Set `AllowToolInvocation` to let an agent run its own tools:

```csharp
agent.Put(new AgentMetadata
{
    Availability = AgentAvailability.AlwaysAvailable,
    AllowToolInvocation = true,
});
```

The MVC and Blazor sample hosts set it from the agent profile editor's Capabilities tab: an agent saved with at least one tool, tool instance, MCP connection or A2A connection picked gets `AllowToolInvocation = true`, and one saved with none gets `false`.

When a tool-capable agent is invoked, `AgentProxyTool` runs it through the orchestrator so its configured tools are available. The agent's run goes through the same tool registry as the request that called it, for the same caller: an agent never gets a tool its caller may not use, and the agent is itself offered only when the [access gate](./tools.md#tool-access-control) offers it. A recursion-depth guard (`AIInvocationContext.AgentInvocationDepth`) suppresses nested agents, so an agent can never invoke another agent — bounding recursion to a single level. This is how the system [Tabular Data Agent](./ai-documents.md#tabular-files) runs its SQL tools, and the system [Presentation Agent](./ai-documents.md#presentations-and-the-presentation-agent) its PowerPoint tools.

### An agent keeps all its tools while it runs

The default orchestrator scopes a run that has more tools than `DefaultOrchestratorOptions.ScopingThreshold` (30):
it keeps the `InitialToolCount` (20) tools that best match the task, plus the tools the run must include (see
[Default Orchestrator](../orchestration/default-orchestrator.md#tool-scoping)). An agent is given its tools for its job,
and its instructions are written for all of them, so a tool it needs must not be dropped because its words don't
match the task.

`AgentProxyTool` therefore adds every tool the agent's profile names (`FunctionInvocationMetadata.Names`) to
`OrchestrationContext.MustIncludeTools`, unless tools are off for the run. The rule is the same for every agent:
stored agents made in an editor, [agents defined with `AddAIAgent`](#agents-defined-with-addaiagent), and system agents.

- **An agent with more tools than the budget keeps all of them.** The budget then applies only to the other tools of
  the run, such as system tools, tool instances and MCP tools. An agent that names 40 tools in a run of 80 gets its
  40 tools and the 20 other tools that best match the task.
- **A run with no more tools than the scoping threshold is not scoped**, so every tool is offered, as before.
- **A name stored before its tool was renamed** is resolved to the tool's current name first, the name the tool
  registry offers it under.
- **Only names are kept in scope.** A tool the tool registry does not return for the agent, such as one that is not
  registered, is never added. Keeping a tool in scope grants no access: the tool registry only returns the tools the
  [access gate](./tools.md#tool-access-control) offers to the caller, and the materializer wraps each one in the
  access check.
- Tool instances, MCP connections and A2A connections the agent picks are scoped as before.

Keep an agent's tools to what its job needs: each tool's definition is sent with every request the agent makes.

### Tools of an agent that require an approval

A tool registered with `.RequireApproval()`, or as a destructive, external or security tool (see [Tool Kinds](./tools.md#tool-kinds)), keeps that requirement inside an agent. It never runs unasked there:

| The run that calls the agent | What happens when the agent calls such a tool |
|------|------|
| Can ask a person (an AG-UI chat run on the default orchestrator) | The agent pauses, and the assistant's run ends with an approval request that names the agent, the tool and its arguments. **Allow** continues the agent where it stopped, and the tool runs. **Deny** continues the agent with a refusal it can report. Nothing the agent did before the pause is done again. |
| Cannot ask (the text-only chat stream, a chat interaction, a realtime conversation, an MCP client that calls the agent, a background task) | The tool does not run. The agent's model gets a result that says the tool needs an approval this conversation cannot ask for, and the agent reports that. |

A profile's approval policy (`AIToolApprovalSettings`, see [Running a Profile's Tools Without Asking](./tools.md#running-a-profiles-tools-without-asking)) can let such a tool run without asking inside an agent, but only when **both** the agent's profile and the profile that calls it allow it: the stricter side wins. An agent set to Allow all still asks when its caller asks, so one shared or always-available agent cannot take approvals away from the profiles that use it. A caller with no profile, such as an MCP client, allows nothing. A tool registered with an explicit `.RequireApproval()` always asks.

This is the same rule as for a tool on the assistant's own profile: where nobody can be asked, a tool that requires an approval does not run. See [Tools inside an agent](./ag-ui.md#tools-inside-an-agent) for the events, the stored state and the limits. Give an agent a tool that requires an approval only when the assistants that use the agent run in a chat that can ask; in other chats the agent can do everything except that tool.

### Code-defined profiles and system agents

Implement `IAIProfileProvider` to contribute code-defined profiles that are not persisted in the profile store. Provided profiles are merged into `IAIProfileManager.GetAsync(type)` for the requested profile type, and stored profiles with the same name take precedence. For system agents, return profiles when `type == AIProfileType.Agent`; they automatically flow to every consumer — the tool registry and `AgentProxyTool` — while remaining read-only and hidden from the user-facing selection list. Mark them `AlwaysAvailable` (and optionally `AllowToolInvocation`) and set `IsSystem = true`:

```csharp
internal sealed class MyAgentProvider : IAIProfileProvider
{
    public ValueTask<IReadOnlyList<AIProfile>> GetProfilesAsync(
        AIProfileType type,
        CancellationToken cancellationToken = default)
    {
        if (type != AIProfileType.Agent)
        {
            return ValueTask.FromResult<IReadOnlyList<AIProfile>>([]);
        }

        var agent = new AIProfile { Type = AIProfileType.Agent, Name = "my-agent", Description = "…" };
        agent.Put(new AgentMetadata { Availability = AgentAvailability.AlwaysAvailable, IsSystem = true });

        // Everyone who can use the chat may call it; each of its tools is still checked for the caller.
        agent.Put(new AIAgentAccessMetadata { Callers = AIToolCallers.Anyone });

        return ValueTask.FromResult<IReadOnlyList<AIProfile>>([agent]);
    }
}
```

Register it with `services.TryAddEnumerable(ServiceDescriptor.Scoped<IAIProfileProvider, MyAgentProvider>())`.

### Agents defined with `AddAIAgent`

For a specialist agent that profiles pick, as an editor would create one, you don't need a provider of your own.
Describe the agent with `AddAIAgent` (namespace `CrestApps.Core.AI.Agents`, in `CrestApps.Core.AI.Abstractions`):

```csharp
services.AddAIAgent("inventory-agent", agent =>
{
    agent.DisplayText = "Inventory Agent";
    agent.Description = "Looks up stock and moves it between locations. Hand it any job about stock levels.";
    agent.Instructions = "Find the item and both locations with listStockItems before you call transferStock.";
    agent.AddTools("listStockItems", "adjustStock", "transferStock");
    agent.AddSupportingTools("searchContent");
});
```

`AddCoreAIServices()` registers the provider that lists these agents, so every host gets them. Each agent becomes an
agent profile with:

- `Type = AIProfileType.Agent`, `Source = "Code"` and an item id of `code-agent-` followed by its name;
- `AgentMetadata` with `Availability = AgentAvailability.OnDemand` and `AllowToolInvocation = true`, so it shows in
  the agent pickers and runs only for the profiles that name it in their `AgentInvocationMetadata`;
- `FunctionInvocationMetadata.Names` set to the agent's tools that are registered, under their registered names;
- a system message made of a line that introduces the agent, its `Instructions`, and the shared rules.

Profiles store the agents they pick by name, so the name never changes. The model calls the agent by its name, as a
tool, so the name is letters, digits, `-` and `_` only; any other character throws an `ArgumentException`
(`AIAgentDefinition.IsValidName` checks a name). Calling `AddAIAgent` again with the same name configures the same agent. A stored profile with the same name takes precedence, as for every provided profile.

An agent is left out when it has no `Description`, or when none of its own tools is registered. Tools added with
`AddSupportingTools`, such as a search other agents also carry, don't list an agent by themselves. Name tools from
other packages as strings: a tool whose package is not registered is simply left out.

`AIAgentOptions` holds the agents and two settings they share:

| Option | Default | What it does |
|--------|---------|--------------|
| `MaxToolCount` | `AIAgentOptions.DefaultMaxToolCount` (20) | The largest number of tools an agent carries. The tools past the limit are dropped in the order the agent names them. A value less than 1 means no limit. |
| `SharedInstructions` | `AIAgentOptions.DefaultSharedInstructions` | The rules every code-defined agent follows, added after its own instructions: look things up before changing them, do only what the job asks, say when a tool isn't available here, report refusals as they are, and sum up with names and ids. Set it to word the rules for your host, or to an empty string to leave them out. |

```csharp
services.Configure<AIAgentOptions>(options =>
{
    options.MaxToolCount = 25;
    options.SharedInstructions = """
        How you work:
        - When part of the job needs a tool you don't have, say that this part isn't available on this site.
        """;
});
```

Like every agent, a code-defined agent keeps all its tools while it runs; see
[An agent keeps all its tools while it runs](#an-agent-keeps-all-its-tools-while-it-runs).

### Pattern: hidden system agents

The built-in **Tabular Data Agent** is the reference pattern for a framework-managed system agent:

- it is defined in code through `IAIProfileProvider`
- it is marked `AlwaysAvailable`
- it sets `IsSystem = true`
- it sets `AIAgentAccessMetadata` with `Callers = AIToolCallers.Anyone`, so no permission is needed to hand it work
- it enables `AllowToolInvocation` so it can use its own hidden SQL tools
- it stays out of the AI Profile and Chat Interaction pickers because system agents are not user-selectable
- it is still returned by `IAIProfileManager.GetAsync(AIProfileType.Agent)`, so the tool registry offers it like any other agent; the sample hosts' A2A host and `McpServerOptions.ExposeAllAgents` leave it out, because it works on the documents of a chat

The built-in **PDF Agent** (`pdf-agent`, registered by `AddPdf()`) follows the same pattern with its own
hidden PDF tools, over a per-conversation workspace that keeps the documents it composes and the working
copies of the PDFs it edits; see [AI Documents](./ai-documents.md#pdf-files-and-the-pdf-agent). Set
`PdfAgentOptions.Enabled = false` to leave it out.

Use the same pattern for additional code-defined system agents when you want a capability to be automatically present for orchestration without making it a manual UI choice. To let remote clients call an agent, define it without `IsSystem`, or name it in `McpServerOptions.Agents` for MCP clients.

The built-in **Presentation Agent** (`presentation-agent`, registered by `AddOpenXml()`) follows it too: its
hidden PowerPoint tools work on a per-conversation workspace of decks, and a steering handler tells the
primary model to delegate uploaded `.pptx` and `.potx` files to it. Set `PresentationAgentOptions.Enabled =
false` to leave it out.

So does the built-in **Word Agent** (`word-agent`, registered by `AddWord()`): its 32 hidden Word tools —
writing, tables, design, comments, tracked changes and protection, reading, preview and export — work on a
per-conversation workspace of documents, and a steering handler tells the primary model to delegate uploaded
`.docx` files to it. Set `WordAgentOptions.Enabled = false` to leave it out; the steering handler then stays
silent too. See [AI Documents](./ai-documents.md#word-documents-and-the-word-agent).

## Creating Agent Profiles

Agent profiles are standard `AIProfile` objects with `Type = AIProfileType.Agent`. They require a `Name` and `Description` at minimum — the description is what the primary model sees when deciding whether to invoke the agent.

```csharp
var translatorAgent = new AIProfile
{
    Type = AIProfileType.Agent,
    Name = "translator",
    DisplayText = "Translator",
    Description = "Translates text between languages. Provide the target language and text to translate.",
    ChatDeploymentName = "gpt-4o-mini-deployment",
};
translatorAgent.Put(new AgentMetadata
{
    Availability = AgentAvailability.OnDemand,
});

await profileManager.CreateAsync(translatorAgent);
```

### Required Fields

| Field | Purpose |
|-------|---------|
| `Type` | Must be `AIProfileType.Agent` |
| `Name` | Unique identifier used as the tool name (becomes `agent:{name}` in the registry) |
| `Description` | Shown to the primary model — drives its decision to invoke this agent |
| `ChatDeploymentName` | The AI deployment used for the agent's completion |

### Optional Configuration

- **System message** — Configure via templates or the profile's system message property
- **AgentMetadata** — Set availability mode (`OnDemand` or `AlwaysAvailable`)

Agents with an empty `Name` or `Description` are silently skipped during registration.

## Linking Agents to Chat Profiles

On-demand agents must be explicitly linked to a chat profile via `AgentInvocationMetadata`:

```csharp
// Make specific agents available to this chat profile
chatProfile.Put(new AgentInvocationMetadata
{
    Names = ["code-reviewer", "translator", "summarizer"],
});

await profileManager.UpdateAsync(chatProfile);
```

The `Names` array maps to agent profile names. At orchestration time, the `AgentToolRegistryProvider` reads these names from `AICompletionContext.AgentNames` and includes only matching agents.

`AlwaysAvailable` agents do **not** need to be listed here — they are included automatically regardless of `AgentInvocationMetadata`.

`AgentOfferExtensions.OffersAgent(context, agent)` decides whether a request offers an agent, and `AgentToolRegistryProvider` and the A2A `listAvailableAgents` and `findAgentForTask` tools all use it. It offers an agent that has a name and a description and is `AlwaysAvailable` or named in `AICompletionContext.AgentNames`, except:

- the agent the context was built for (`AICompletionContext.RunningAgentName`, checked with the `IsRunningAgent()` extension), so an agent is never offered to itself, even when it is `AlwaysAvailable` or its own `AgentInvocationMetadata` lists it. The system message enrichment leaves it out the same way
- any agent inside a sub-agent (`OffersAgents()` is `false` while `AIInvocationContext.AgentInvocationDepth` is above zero), so an agent never calls another agent

## Agent Execution Flow

When the primary model invokes an agent tool, the following sequence occurs inside `AgentProxyTool`:

1. **Parse input** — Extract the `prompt` string from the tool call arguments
2. **Resolve agent profile** — Look up the agent by name via `IAIProfileManager.GetAsync(AIProfileType.Agent)`
3. **Build agent context** — Call `IAICompletionContextBuilder.BuildAsync(agentProfile)` to construct the agent's own completion context (system message, settings, etc.)
4. **Disable tools** — Set `context.DisableTools = true` on the agent's context (see [Recursion Prevention](#recursion-prevention))
5. **Resolve deployment** — Find the chat deployment via `IAIDeploymentManager.ResolveOrDefaultAsync()`
6. **Send prompt** — Create a single `ChatMessage` with `ChatRole.User` containing the prompt
7. **Execute completion** — Call `IAICompletionService.CompleteAsync()` with the agent's deployment, messages, and context
8. **Return response** — Extract the assistant's response text and return it to the primary model

```csharp
// Simplified flow inside AgentProxyTool.InvokeCoreAsync:
var context = await contextBuilder.BuildAsync(agentProfile);
context.DisableTools = true;

var deployment = await deploymentManager.ResolveSlotAsync(
    AIDeploymentSlotNames.Chat, deploymentName: context.ChatDeploymentName);

var messages = new List<ChatMessage>
{
    new(ChatRole.User, task),
};

var response = await completionService.CompleteAsync(
    deployment, messages, context, cancellationToken);
```

If the agent profile is not found or an error occurs, `AgentProxyTool` returns a descriptive error message to the primary model rather than throwing — allowing the orchestration to continue gracefully.

## Recursion Prevention

Without safeguards, an agent could invoke other agents (or itself), creating an infinite loop. The framework prevents this by **disabling tools on the agent's completion context**:

```csharp
context.DisableTools = true;
```

> **Exception:** agents with `AgentMetadata.AllowToolInvocation = true` run *with* their tools enabled (through the orchestrator). For those, recursion is bounded instead by the `AIInvocationContext.AgentInvocationDepth` guard, which suppresses agents-as-tools once execution is already inside a sub-agent — so an agent can use its own tools but can never call another agent.

This means:

- Agents **cannot** call tools, including other agents
- Agents run a single, isolated completion with their own system prompt and the provided prompt
- The agent's response is pure text — no tool calls, no further delegation

This is a deliberate design choice that keeps agent execution predictable and bounded. If you need multi-level delegation, compose it at the chat profile level by having multiple agents available to the primary model, which can invoke them sequentially.

## System Message Enrichment

The `AgentOrchestrationContextBuilderHandler` automatically enriches the primary model's system message with descriptions of all available agents. This gives the model awareness of which agents exist and what they can do, enabling informed routing decisions.

The handler:

1. Reads all agent profiles via `IAIProfileManager`
2. Filters to agents matching the availability criteria
3. Renders agent descriptions using the `AITemplateIds.AgentAvailability` template
4. Appends the rendered text to the orchestration context's `SystemMessageBuilder`

This follows the industry-standard pattern used by orchestration frameworks where agent descriptions are included in the system prompt so the model can decide which capabilities to invoke.

## Using or replacing `IAIProfileManager`

`AddCoreAIServices()` registers the shared `DefaultAIProfileManager` for hosts that also register an `AIProfile` catalog through YesSql, EntityCore, or another custom catalog implementation.

Hosts can still replace `IAIProfileManager`, but the default manager already covers the core agent/runtime behavior. The agent subsystem relies on these operations:

```csharp
public interface IAIProfileManager
{
    ValueTask<IEnumerable<AIProfile>> GetAsync(AIProfileType type, CancellationToken cancellationToken = default);
    ValueTask CreateAsync(AIProfile profile, CancellationToken cancellationToken = default);
    ValueTask UpdateAsync(AIProfile profile, JsonNode data = null, CancellationToken cancellationToken = default);
}
```

The `GetAsync(AIProfileType.Agent)` call is the primary query used by:

- **`AgentToolRegistryProvider`** — to discover agents and build tool entries
- **`AgentProxyTool`** — to resolve the target agent at invocation time
- **`AgentOrchestrationContextBuilderHandler`** — to enrich the system message with agent descriptions

Any replacement implementation must return agent profiles with their `Properties` intact (including `AgentMetadata`) for availability filtering to work correctly.

## Services Registered

`AddCoreAIOrchestration()` registers the following agent-related services:

| Service | Implementation | Purpose |
|---------|---------------|---------|
| `IToolRegistryProvider` | `AgentToolRegistryProvider` | Exposes agents as tool entries |
| `IOrchestrationContextBuilderHandler` | `AgentOrchestrationContextBuilderHandler` | Enriches system message with agent descriptions |

Both are registered as **scoped** services via `TryAddEnumerable`, ensuring they participate alongside other tool providers and context handlers.

`AddCoreAIServices()` registers the provider of the [agents defined with `AddAIAgent`](#agents-defined-with-addaiagent):

| Service | Implementation | Purpose |
|---------|---------------|---------|
| `IAIProfileProvider` | `CodeDefinedAIAgentProvider` (internal) | Lists the agents in `AIAgentOptions` as On demand agent profiles |
