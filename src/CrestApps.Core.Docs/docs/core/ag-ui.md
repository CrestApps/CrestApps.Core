---
sidebar_label: AG-UI
sidebar_position: 10
title: AG-UI (Agent-User Interaction protocol)
description: Run the AI chat as an AG-UI agent, over the chat hub or an HTTP endpoint, with tool calls, reasoning, shared state, page context and tool approvals the user sees and answers.
---

# AG-UI

> The AI chat speaks [AG-UI](https://docs.ag-ui.com), the open protocol between an agent and the app a person uses it in. The user sees what the agent does, shares state with it, and approves what it may do.

AG-UI is an event protocol: a client starts a *run* with a `RunAgentInput` (the thread, the newest message, the tools it runs itself, the state it shares, context about the page) and the agent answers with a stream of events: `RUN_STARTED`, text, reasoning, tool calls and their results, state changes, and `RUN_FINISHED` or `RUN_ERROR`. CrestApps runs the AI chat's whole pipeline (profiles, orchestration, retrieval, tools, guardrails, session history) behind it:

| Transport | Who uses it |
| --- | --- |
| The chat hub's `RunAgent` method (SignalR) | The CrestApps chat UI and chat widget (`ai-chat.js`), by default. |
| `MapAGUIChat<THub>()` (HTTP `POST`, Server-Sent Events) | Any AG-UI client, such as CopilotKit, the AG-UI client SDKs, or your own app. |

Both run the same pipeline through the same hub, so the hub's profile and session authorization apply to both.

## Packages

| Package | What it has |
| --- | --- |
| `CrestApps.Core.AI.AGUI` | `AGUIRunEventWriter` (chat completion updates to AG-UI events), `AGUIRunRequest` (what a run input asks for), and `AGUIJson` (the wire format). It uses the MIT-licensed [AG-UI .NET SDK](https://github.com/ag-ui-protocol/ag-ui) (`AGUI.Abstractions`, `AGUI.Formatting`). |
| `CrestApps.Core.AI.Chat` | `AIChatHubCore.RunAgent`, the resumable runs, and `MapAGUIChat<THub>()`. |
| `CrestApps.AI.Resources` (`@crestapps/ai-chat-ui`) | The chat UI's AG-UI client: tool cards, reasoning, approvals, page context and shared state. |

## Setup

AG-UI has no feature of its own to turn on. The services it needs (tool approvals, page context, shared state and frontend tools) come with the AI suite, and every hub that derives from `AIChatHubCore` has `RunAgent`. A host that already runs the AI chat has AG-UI.

**With the builder:**

```csharp
builder.Services.AddCrestAppsCore(crestApps => crestApps
    .AddAISuite(ai => ai
        .AddOpenAI()
    )
);

// Optional: how long a run keeps going while no page shows its chat (two minutes by default).
builder.Services.Configure<AGUIChatOptions>(options => options.DisconnectedRunTimeout = TimeSpan.FromMinutes(1));

var app = builder.Build();

app.MapHub<AIChatHub>("/hubs/ai-chat");

// Optional: POST /api/ai/agui with a RunAgentInput; the answer is the run's events as Server-Sent Events.
app.MapAGUIChat<AIChatHub>()
    .RequireAuthorization();
```

**Without the builder**, the same services come from the extension methods `AddAISuite()` calls:

```csharp
builder.Services
    .AddCoreServices()
    .AddCoreAIServices()
    .AddCoreAIOrchestration();
```

Map `MapAGUIChat` only when other AG-UI clients (for example a CopilotKit front end) should reach your profiles over HTTP; the chat UI and the widget use the hub.

A hub whose client contract extends `IAIChatHubClient` uses `MapAGUIChat<THub, TClient>()`. The endpoint reads only JSON (`Content-Type: application/json`), which a cross-site page cannot send without the browser asking your site first, so it needs no antiforgery token. The `[Authorize]` attributes on the hub's class apply to the endpoint too, but an `[AllowAnonymous]` on it does not. Add authorization and rate limiting to the returned builder as your host needs.

The chat UI uses `RunAgent` by default. Set `protocol: 'legacy'` in the chat configuration to keep the text-only `SendMessage` stream; a hub without `RunAgent` makes the UI fall back to it by itself.

| What you want | What to add |
| --- | --- |
| Tool calls, reasoning, citations and shared state in the chat | Nothing: the chat UI and widget use AG-UI by default. |
| Other AG-UI clients over HTTP | `app.MapAGUIChat<AIChatHub>()`. |
| A person approves a tool before it runs | `.RequireApproval()` on the tool; see [Tool approvals](#tool-approvals). |
| The agent reads and works on the page, and keeps going on the pages it opens | WebMCP page tools; see [Runs that continue on the next page](#runs-that-continue-on-the-next-page). |
| The agent points the user at a field, button, record or anything else on the page, outlined in red | WebMCP page tools: the agent calls `page_highlight_field` or `page_highlight_element`, and the user removes the outline with **Clear highlight**. See [Page tools](../mcp/webmcp.md#page-tools). |
| No page context sent to the model | `sendPageContext: false` in the chat configuration. |

## The run input

| `RunAgentInput` member | What the chat does with it |
| --- | --- |
| `threadId` | The chat session id. Empty starts a new session, whose id comes back in `RUN_STARTED`. |
| `runId` | Echoed in `RUN_STARTED` and `RUN_FINISHED`. |
| `messages` | The chat keeps the conversation on the server, so only the newest user message is read, plus the results of tool calls that waited for the client (`role: "tool"`). |
| `forwardedProps.profileId` | The AI profile to chat with (required for a new message). `forwardedProps.sessionProfileId` names a session-level prompt profile. |
| `context` | Context about where the user is; see [Page context](#page-context). |
| `state` | The state the client shares; see [Shared state](#shared-state). |
| `tools` | Tools the client runs itself; see [Frontend tools](#frontend-tools). |
| `resume` | The answers to the interrupts of the previous run; see [Tool approvals](#tool-approvals). |

## The events

| Event | When |
| --- | --- |
| `RUN_STARTED` / `RUN_FINISHED` / `RUN_ERROR` | Every run. `RUN_FINISHED` has a `success` outcome (with `pendingToolCallIds` when frontend tools wait for the client) or an `interrupt` outcome. Errors the hub reports to the caller (an unknown profile, a refused session, a rate limit) end the run with `RUN_ERROR`; a refused session start has the code `session_start_rejected`. |
| `TEXT_MESSAGE_START` / `CONTENT` / `END` | The answer. Its message id is the id of the stored assistant message, so a client can rate or copy it. Text the model writes again after a tool call is a new text message whose id ends with `-1`, `-2`, and so on. |
| `REASONING_START` … `REASONING_END` | The model's visible reasoning, when the model streams it. |
| `TOOL_CALL_START` / `ARGS` / `END` / `RESULT` | Every tool call and its result: the profile's tools, MCP and agent tools, page tools, and the shared state tool. Results are cut to 4,000 characters. The `RESULT` of a call that failed has `"metadata": { "failed": true }`, see [Calls that failed](#calls-that-failed). |
| `STATE_SNAPSHOT` / `STATE_DELTA` | The shared state, and each change the agent makes, as JSON Patch. |
| `CUSTOM` | `crestapps.assistant_message` (the assistant message's title and appearance), `crestapps.references` (its citations and files), `crestapps.message_replaced` (the output checks replaced what streamed), `crestapps.tool_calls_resolved` (the approvals of a paused message, after a resume), `crestapps.tool_call_display` (the title of a tool call, such as the agent's title for a call to an agent, right after its `TOOL_CALL_END`; it is kept as `ChatTurnToolCall.DisplayText`), `crestapps.turn_failed` (the turn failed, and the text that streamed is the error), `crestapps.steer_applied` (messages the user sent during the run that are now part of the conversation, as `messages` with `steerId`, `messageId` and `content`; the assistant message so far ends here, and a new `crestapps.assistant_message` starts the rest of the answer), `crestapps.steer_not_applied` (the `steerIds` of accepted messages the run ended without). |

The tool calls are stored with the assistant message (`ChatTurnToolActivity`), so the session history shows them again and the next turns of the conversation replay the calls and their results to the model.

## Calls that failed

The chat shows a tick on a call that worked, and a warning icon with **Failed** (`aguiFailedLabel` in the chat configuration) on one that did not. A call failed when:

- the model asked for a tool this chat does not offer, or that does not exist
- the tool threw an exception
- the [access gate](tools.md#access-rules-who-may-call-a-tool) refused it
- the tool said so with `AIToolInvocation.ReportFailure()`, as the MCP, A2A, agent, page, HTTP API and image generation tools do

Such a call is stored with `ChatTurnToolCallStatus.Failed`, and the `metadata` of its `TOOL_CALL_RESULT` event has `failed: true`. The text of a result is never read for it: a tool that answers "Nothing was changed" without reporting a failure keeps its tick. A call the person denied shows **Denied**. A call they allowed that then failed shows **Failed** where they answered, also when an [agent](#tools-inside-an-agent) made the call.

`ToolCallFailures.IsFailure(result)` tells whether a `FunctionResultContent` is the result of a failed call. The built-in clients mark these results. A completion client or orchestrator of your own does so when it calls `UseToolInvocation()` in place of `UseFunctionInvocation()`:

```csharp
builder.UseToolInvocation(loggerFactory, client => client.UseTextToolResults());
```

## Page context

The chat UI sends the page the user is on with each message: its title and address, and the text the user last selected on the page. Scripts on the page add their own:

```javascript
window.crestAppsAGUI.registerContextProvider(() => ({
    description: 'Record being edited',
    value: `Article #${articleId}: ${document.querySelector('#Title').value}`,
}));
```

The context reaches the model in the system message as data, never as instructions, at most 20 entries of 2,000 characters each. Set `sendPageContext: false` in the chat configuration to send none. On the server, `ChatResponseHandlerContext.ClientContext` carries it, and `AICompletionContextKeys.ClientContext` hands it to the orchestration.

## Shared state

A page can share a JSON object with the agent, which both of them change: a form being edited, a plan, a cart. The page registers a state provider; the chat sends the state with each message and applies the agent's changes:

```javascript
window.crestAppsAGUI.registerStateProvider({
    get: () => ({ orderDetails: { giftMessage: gift.value, deliveryDate: date.value } }),
    apply: (state, delta) => {
        gift.value = state.orderDetails?.giftMessage ?? '';
        date.value = state.orderDetails?.deliveryDate ?? '';
    },
});
```

When a run has a state, the model sees it in the system message and gets the `update_shared_state` tool, which changes it with JSON Patch operations (`add`, `replace`, `remove`). Each change is applied on the server (`ChatSharedState`) and sent as `STATE_DELTA`; the chat applies it and calls `apply`. A `crestapps:agui-state` DOM event also fires on `document` with the new state. The state lives on the page: the server uses what the client sends with each run and does not store it.

## Tool approvals

A tool that changes or deletes data, sends a message, or does anything else that is hard to undo can ask the user first. Mark it when you register it:

```csharp
services.AddCoreAITool<DeleteArticleTool>(DeleteArticleTool.TheName)
    .Selectable()
    .RequireApproval();
```

In a chat run that can ask for approvals (an AG-UI run), the tool is wrapped in `Microsoft.Extensions.AI`'s `ApprovalRequiredAIFunction`. When the model calls it, the run does not call the tool: it ends with an `interrupt` outcome whose interrupts name each call and ask for `{ "approved": true | false }`, and the paused message is stored with the calls waiting. The chat UI shows **Allow** and **Deny** on the call. The answer starts a new run with `resume`:

```json
{
  "threadId": "<session id>",
  "runId": "<new run id>",
  "messages": [],
  "resume": [{ "interruptId": "<interrupt id>", "status": "resolved", "payload": { "approved": true } }],
  "forwardedProps": { "profileId": "<profile id>" }
}
```

The resumed run makes the approved calls, tells the model about the rejected ones (which never run), and lets the model carry on. An interrupt the client did not answer counts as rejected too, and the model is told that the user did not answer, not that they decided against it.

**A batch waits as a whole, and only what needs an approval asks.** When the model calls several tools at once and one of them needs an approval, nothing in the batch runs before the person answers. This is how `Microsoft.Extensions.AI`'s `FunctionInvokingChatClient` handles a batch (see its remarks on approvals), and the Azure OpenAI client's own tool loop does the same. Only the calls that need an approval show **Allow** and **Deny** and have an interrupt. A call that needs none shows as running, and the resumed run makes it whatever the person answered, because alone in its batch it would have run: denying the call that needs an approval does not stop it. `Microsoft.Extensions.AI` suggests `ChatOptions.AllowMultipleToolCalls = false` to avoid the wait; the framework does not set it, because the model would then call one tool at a time in every turn.

The client cannot decide such a call. Where an approval request is made, the server marks each request whose call goes to a function of that request that it runs and that requires no approval (`ToolApprovalRequests.NeedsNoApprovalProperty` in the request's `AdditionalProperties`). The paused message keeps the call as `Requested` with `ChatTurnToolCall.NeedsNoApproval`, and the resume approves it. A call to a tool the client runs, to a tool the request does not offer, or to a name that a tool that asks or a tool the client runs shares, is not marked and keeps asking. The run that resumes checks such a call again against its own tools: when the call's tool requires an approval by then (the profile's approval policy changed while the batch waited, for example), the call is rejected, not run, and the model reads that the tool now requires a person's approval (`ToolApprovalRequests.NowRequiresApprovalReason`). When the model calls the tool again, the person is asked. The same applies inside an agent, with the agent's own tools.

One resume of a chat runs at a time: a second one that starts while the first runs (another tab, a client that retries) gets an error and runs nothing. When a resume fails before anything the person approved ran (the model is unavailable, the run is stopped), the message waits for the answers again and the client is sent the calls that wait, so the person can answer again. Once an approved call has run, the answers stand, so an approved call never runs twice. The claim is per process: a host with several instances also needs sticky routing for a session.

A tool registered as a destructive, external or security tool requires an approval without `.RequireApproval()`; see [Tool Kinds](./tools.md#tool-kinds).

Approvals happen only where someone can answer them. A tool that requires an approval never runs where nobody can be asked: the text-only chat stream, a chat interaction, a realtime conversation, a workflow, a channel such as SMS or voice, post-session processing, an agent an MCP client calls as a tool, and background work. There the model still sees the tool, but a call does not run it: the model gets a result that says the tool was not run because it needs a person's approval, which this conversation cannot ask for, and that it should tell the user. The `ToolDenials` metric counts each such tool with the reason `approval`. To run a tool without asking in those places, register it with `.RequireApproval(false)`, or, for a tool that requires an approval only because of its kind, let the profile's approval policy run it without asking (see [Running a Profile's Tools Without Asking](./tools.md#running-a-profiles-tools-without-asking)). A tool the [MCP server](../mcp/server.md#destructive-and-security-tools) or [WebMCP](../mcp/webmcp.md) exposes is called by its client directly, outside a chat. Neither exposes a tool that requires an approval, even when its `Tools` list names it. A tool registry provider sets `ToolRegistryEntry.RequiresApproval` for its own tools. WebMCP tools marked `consequentialHint` need an approval in an AG-UI run unless the profile allows consequential page tools; see [WebMCP](../mcp/webmcp.md#annotations).

### Saying what a call does

The approval card shows the arguments of the call. When a tool takes only an ID, they do not tell a person what they allow. `.WithApprovalSummary()` gives the tool a function that writes one plain sentence for the card, which is shown right above **Allow** and **Deny**, and above the arguments once the person answered:

```csharp
services.AddCoreAITool<DeleteArticleTool>(DeleteArticleTool.TheName)
    .Selectable()
    .AsDestructive()
    .RequirePermission(new ManageArticlesRequirement())
    .WithApprovalSummary(async (arguments, cancellationToken) =>
    {
        if (!arguments.TryGetValue("articleId", out var articleId))
        {
            return null;
        }

        var articles = arguments.Services.GetRequiredService<IArticleService>();
        var article = await articles.FindVisibleToCallerAsync(articleId?.ToString(), cancellationToken);

        return article is null
            ? null
            : $"Delete the article \"{article.Title}\"";
    });
```

- **When it runs.** On the server, when a person is about to be asked, and only for a call the tool's [access rule](./tools.md#access-rules-who-may-call-a-tool) allows. It gets a copy of the call's arguments, with the services of the request in `arguments.Services`, so it reads data as the current user. For a tool with `.RequirePolicy<TPolicy>()`, `arguments.GetAuthorizedRecord<T>()` returns the record the policy authorized.
- **What it must check.** Write the sentence from your data, not from text the model sent. When the access rule does not look at the record, the function must check that the user may see it, as the tool does before it acts on it, and return `null` when they may not: the user reads what it returns.
- **When there is no sentence.** A tool without a function, and a function that returns nothing or throws, keep the card with the arguments alone. An exception is logged, and the person is still asked.
- **How it is shown.** As text, never as HTML or Markdown, on one line, cut at 500 characters (`ToolApprovalRequests.MaxSummaryLength`). The function can return text in the user's language, with an `IStringLocalizer` from `arguments.Services`. The model never reads the sentence.
- **A call about several records.** Return a `ToolApprovalSummary` instead of a text: the sentence, such as `Send 3 reminders`, and a line for each record, which the card lists below it. At most 100 lines of 200 characters are shown, so say in the sentence how many records there are. Each part is shown on one line whatever it holds, so a title another user wrote cannot add a line of its own.

  ```csharp
  .WithApprovalSummary(async (arguments, cancellationToken) =>
  {
      var reminders = await ReadRemindersAsync(arguments, cancellationToken);

      return new ToolApprovalSummary(
          $"Send {reminders.Count} reminders",
          reminders.Select(reminder => $"{reminder.Invoice}: {reminder.Email}"));
  });
  ```
- **Titles in the sentence.** Put a record's title in quotation marks, and shorten a long one before you put it in the sentence. The cut is made at the end, so a long title, which another user may have written, can push off the words after it, such as "and all its child pages".
- **Where it is kept.** The interrupt has it as `approvalSummary` in its `metadata`, and `ChatTurnToolCall.ApprovalSummary` keeps it with the message, so it shows after a reload too. A client of your own reads the sentence up to the first line break (`\n`), and then one line for each record: show them as a list of their own, which can have a hundred lines. It works in the same way for a call an [agent](#tools-inside-an-agent) makes.

The function does not make a tool require an approval; the tool's kind or `.RequireApproval()` does.

### Tools inside an agent

An [agent](./agents.md) runs inside one tool call of the assistant, with tools of its own. A tool of the agent that requires an approval asks the same person, through the assistant's run:

1. The agent's run pauses on the tool call. What the agent did so far is kept.
2. The assistant's run ends with an `interrupt` outcome, as it does for one of its own tools. The interrupt's `message` names the agent (by its title, the profile's `DisplayText`, when it has one) and the tool, and its `metadata` has `agentName` (the agent's technical name), `agentDisplayText` (its title, when it has one), `agentToolCallId` (the assistant's call to the agent), `toolName`, `arguments` and, when the tool [writes one](#saying-what-a-call-does), `approvalSummary`. The run also streams the agent's tool call (`TOOL_CALL_START` / `ARGS` / `END`) so a client can show it, and the call to the agent has no result yet.
3. The answer starts a run with `resume`, exactly as above. The assistant's call to the agent is made again, and the agent continues where it stopped: the calls it made before the pause are not made again, an approved call runs, and a rejected call is reported to the agent as rejected, so the agent can say so.
4. When the agent then calls another tool that requires an approval, the run pauses again in the same way.

The chat UI shows the agent's tool call with its input and **Allow** and **Deny**, names the agent in the question (the `aguiAgentApprovalPrompt` text of the chat configuration, `Allow {0} to do this?` by default), and shows the call to the agent as waiting.

The paused message stores the assistant's call to the agent and the agent's tool call as waiting (`ChatTurnToolCall.AgentName` and `AgentCallId` mark the agent's call), and the agent's paused run in `ChatTurnToolActivity.AgentRuns`, which is not sent to clients. A tool result of the agent is kept there up to 16,000 characters; the agent reads the kept results when it resumes.

**When nobody can be asked, the tool does not run.** When the assistant's run cannot ask a person, a tool of the agent that requires an approval is treated as one of the assistant's own: the agent's model gets the result that says the tool was not run, and the agent reports that.

The default orchestrator pauses agents this way. The Claude and Copilot orchestrators cannot pause a run for an approval, so an assistant or an agent that runs on one of them gets the "was not run" result for such tools, and an assistant that runs on one of them cannot ask on behalf of its agents either.

## Frontend tools

An AG-UI client can give the agent tools it runs itself, in `RunAgentInput.tools`. The model sees them as declarations: when it calls one, the run ends with `RUN_FINISHED` whose `pendingToolCallIds` name the calls. The client runs them and sends the results in its next run, as `role: "tool"` messages with the call's `toolCallId`, and the agent carries on:

```json
{
  "threadId": "<session id>",
  "runId": "<new run id>",
  "messages": [{ "id": "t1", "role": "tool", "toolCallId": "call_123", "content": "Sunny, 21 °C" }],
  "tools": [{ "name": "get_weather", "description": "Gets the weather in a city.", "parameters": { "type": "object", "properties": { "city": { "type": "string" } } } }],
  "forwardedProps": { "profileId": "<profile id>" }
}
```

Frontend tools are offered only where the profile opts in: `AIClientToolSettings.AllowClientTools` in the profile's settings (`profile.WithSettings(new AIClientToolSettings { AllowClientTools = true })`), or in a chat interaction's properties. It is off by default, so a client cannot hand the model tools a profile was not built for. The declarations are held to the WebMCP page-tool limits (`AIClientToolLimits`): at most 64 tools, names of 1 to 64 letters, digits, `_` or `-`, descriptions of at most 2,000 characters and schemas of at most 16 KB. A declaration that breaks one is dropped. A frontend tool named like a tool the caller may use (one of this request, or another registered tool, tool instance or agent) is never offered: the application keeps its tools. A name of a tool the caller may not use counts as free, so a client cannot find out by trying names which tools are hidden from it. The hidden tool stays out of reach: a call to that name waits for the client, and is stored, approved and audited as the client's. Anyone may be offered a frontend tool, since it runs in the caller's own browser, but its kind is unknown, so it is never exposed anywhere else.

The chat UI does not use frontend tools: the page's tools reach the chat through [WebMCP](../mcp/webmcp.md#the-ai-chat-as-a-webmcp-agent), which runs them in the tab during the run.

## Messages during a run

While a run on the chat hub works through tool calls, the client can add a message of the user with `SteerRun(threadId, steerId, text)`. The model gets it at its next step, after the results of the tool calls it waits for. `crestapps.steer_applied` or `crestapps.steer_not_applied` says what became of it. The chat UI does this when the user clicks **Send now** on a queued message. See [Messages sent while the AI answers](chat.md#messages-sent-while-the-ai-answers) for the orchestrators that support it and what happens in the other cases. A run over HTTP (`MapAGUIChat`) takes no messages.

When the user stops a run, the text so far is saved as the answer, with `IsStopped` set. Tool calls that were still running or waiting get the status `Stopped`. The result of one that was running tells the model that it may have run in part. A call that still waits when the personal data of its conversation is redacted is stopped in the same way. See [Conversation Privacy](ai-conversation-privacy.md#tool-calls).

## Runs that continue on the next page

This needs the [WebMCP page tools](../mcp/webmcp.md#page-tools), which give the agent `page_navigate`, `page_read_content` and the other page tools:

1. Register them: `.AddWebMcp(webMcp => webMcp.AddPageTools<AIChatHub>())` on the AI suite builder, or `services.AddCoreAIWebMcp().AddCoreAIWebMcpPageTools<AIChatHub>()` without the builder.
2. Turn on **Allow page tools** (`WebMcpProfileSettings.AllowPageTools`) on the AI profile the chat uses.
3. Add the WebMCP scripts to the pages, before the chat scripts, as the [WebMCP quick start](../mcp/webmcp.md#quick-start) shows.

A page tool can open another page (`page_navigate`), or submit a form, after which a page usually loads (`page_submit_form`). The tool answers first and the page goes away a moment later, so the agent gets the result. In a run on the chat hub, opening a page then ends the turn: the rest of the work needs the new page's tools, which only the chat on that page has.

1. The turn is saved with the tool calls it made and marked to continue on the next page (`ChatTurnToolActivity.ContinuesOnNextPage`), and the run sends the `crestapps.continues_on_next_page` event.
2. The chat on the next page loads the session (a new chat's run saves it as soon as it starts). When the tab that sent the message opened that page, and the session's last message is marked, the chat starts a run with `forwardedProps.continueRun` set to `true` and `forwardedProps.continuePage` set to the page's title and address.
3. `ContinueAGUIRunAsync` clears the mark, so the turn continues only once, and tells the model which page loaded and to carry on with the user's request, opening the right page if this is not it (`GetContinueOnNextPagePrompt`, which a hub can override). The model calls the new page's tools, and may open another page.

An agent opens one page per turn. When the model asks for several at once, the first one opens and ends the turn. The others never run, and show as skipped (`aguiSkippedLabel` in the chat configuration), or are refused because another page is opening, when the provider's client runs every call of a round. They do not count.

The chat continues at most five pages in a row. Then it asks whether to keep going (`aguiKeepGoingPrompt` and `aguiKeepGoingLabel`), and a click on **Keep going**, the next message the user sends, or their answer to an [approval](#tool-approvals), starts a new chain. When no page loads after all, such as when a page saves the form by itself, the chat continues the turn on the same page after two seconds, or after 30 when the page had begun to leave, as for a file to download. A run over HTTP (`MapAGUIChat`) has no page to continue on, so its turn goes on as usual.

Tools that end a turn this way set `AICompletionContextKeys.EndTurnAfterToolCalls` in `AIInvocationScope.Current.Items` when the completion context carries `AICompletionContextKeys.ContinuesOnNextPage`. The model is not asked again after that round of tool calls.

## Runs whose page is gone

A run keeps going on the server when its page is gone, because it was reloaded, opened another page or was closed, or when its connection dropped. Its answer is saved.

- **A page shows the chat again.** The page asks with `WatchAnswer(sessionId)` whether such an answer is being written, and shows that it is. It asks again every ten seconds, which keeps the run going for as long as the chat is on screen. `StopAnswer(sessionId)` stops it. When the run ends, the hub sends the session to its group, so the chat shows the answer, or continues the turn, as soon as it is saved.
- **No page comes back.** The run ends after `AGUIChatOptions.DisconnectedRunTimeout` (two minutes by default), so a closed browser leaves nothing running. What the answer had until then is saved, marked as stopped. With a timeout of zero a run ends with its connection.
- **The user sends another message.** Its run waits for the one before it, so a chat has one answer without a page at a time, and the model sees both in order.
- **The user deletes the chat.** Nothing of the answer is saved.

A page finds the run only on the server it runs on. With several servers, a page that connects to another one shows the answer once the user loads the chat again. The classic `SendMessage` stream of the AI chat ends with its connection. Chat Interactions works like a run: see [Messages sent while the AI answers](chat.md#messages-sent-while-the-ai-answers).

```csharp
services.Configure<AGUIChatOptions>(options => options.DisconnectedRunTimeout = TimeSpan.FromMinutes(1));
```

## Providers

Every provider streams tool calls and results: clients built by `IAIClientFactory` through `Microsoft.Extensions.AI`'s `FunctionInvokingChatClient`, and the Azure OpenAI client on both its Chat Completions and Responses API paths. Tool results in the history reach the providers as tool messages; a history cut to its newest messages drops the results whose calls were cut off.

## Try it

Both sample hosts map `MapAGUIChat<AIChatHub>()`, and their chat widget runs over AG-UI. On the **WebMCP Playground** page, with a widget profile that allows page tools:

- "Check order A-1001 and add a desk lamp to my cart" shows the tool calls as they run.
- "Place the order" waits for **Allow** or **Deny**: `store.place_order` is consequential.
- "Write a gift message for my sister" fills the **Order details** card, which the page shares with the agent.

From a terminal:

```bash
curl -N -X POST https://localhost:5100/api/ai/agui -H "Content-Type: application/json" \
  -d '{"threadId":"","runId":"r1","messages":[{"id":"m1","role":"user","content":"Hello"}],"tools":[],"context":[],"forwardedProps":{"profileId":"<profile id>"}}'
```

## Not covered yet

- Chat Interactions (`ChatInteractionHubBase`) keep the text-only stream.
- The realtime voice conversation does not emit AG-UI events.
