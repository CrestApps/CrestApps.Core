---
sidebar_label: Default Orchestrator
title: Default Orchestrator
description: The built-in CrestApps.Core orchestrator that composes tools, RAG, streaming, and response handling into one execution pipeline.
---

# Default Orchestrator

> The built-in CrestApps.Core orchestration engine that connects the framework's AI clients, tools, retrieval pipelines, response handlers, and streaming loop into one end-to-end execution model.

## What it is

`DefaultOrchestrator` is the framework's first-party `IOrchestrator` implementation. It is the standard orchestrator used when you call `AddCoreAIOrchestration()` and do not select an alternative such as Copilot or Claude.

It is responsible for:

- loading the active AI client and deployment
- building orchestration context from profiles, templates, MCP, data sources, documents, and memory
- scoping tools progressively so large tool catalogs stay usable
- running preemptive RAG before the main completion call
- streaming model output and routing references back to the caller

## When to use it

Use the default orchestrator when you want the full CrestApps.Core pipeline instead of a provider-specific orchestrator runtime.

That is usually the right choice when you need:

- the shared tool and agent pipeline
- preemptive RAG across documents, memory, and data sources
- MCP integration through the framework's own orchestration flow
- predictable host-controlled deployment and connection resolution

## Registration

```csharp
builder.Services
    .AddCoreAIServices()
    .AddCoreAIOrchestration()
    .AddCoreAIOpenAI();
```

## Tool scoping

`DefaultOrchestratorOptions` decides how many tools a run hands the model:

| Tools in the run | What the model gets |
|------------------|---------------------|
| Up to `ScopingThreshold` (30) | Every tool. |
| More, with no MCP tools and up to `PlanningThreshold` (100) | The `InitialToolCount` (20) tools whose names and descriptions best match the task, plus the tools the run must include. |
| More than `PlanningThreshold`, or any MCP tools | A planning call first, then the `InitialToolCount` tools that best match the plan, plus the tools the run must include. |

Scoping and planning only see the tools the tool registry returns, which are the ones the [access gate](../core/tools.md#tool-access-control) offers to the caller: a tool the caller may not use is never named in a plan or a prompt.

The tools the run must include (`OrchestrationContext.MustIncludeTools`) are always kept, on top of the budget: the
knowledge base search, the tools other tools depend on, and the tools of an agent while it runs. An agent keeps every
tool its profile names, however many there are; see
[An agent keeps all its tools while it runs](../core/agents.md#an-agent-keeps-all-its-tools-while-it-runs).
