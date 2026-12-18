# Loading Chat History in Pages — Plan

**Status:** Plan only. No feature code yet.
**Goal:** Opening a page must not get slower as a chat session gets longer. The chat loads the newest messages
first and fetches older ones only when the user scrolls up to them.

---

## 1. The problem

The admin chat widget is on every admin page, so it starts again with every page load. Each time, it asks the
server for the whole session and draws all of it. With AI tools and agents, one question can produce dozens of tool
calls, and each call is stored with its full input and its full result. A long session is therefore large, and all
of it is read, sent and drawn on every page, even when the user only wants to go on where they left off.

Users on a slow or distant connection notice it most: the page is ready, but the chat is still loading.

## 2. How it works today

| Step | What happens | Where |
| --- | --- | --- |
| Widget starts | It reloads the current session right away, whether the panel is open or closed. | `ai-chat-widget.js` (`app.reloadCurrentSession()` in the widget setup) |
| Hub loads | `LoadSession` reads every prompt of the session. | `AIChatHubCore.LoadSession` |
| Stores read | Both stores return all prompts. The YesSql store sorts them in memory. | `YesSqlAIChatSessionPromptStore.GetPromptsAsync`, `EntityCoreAIChatSessionPromptStore.GetPromptsAsync` |
| Payload | Every message is sent with every tool call, including `Arguments` and `Result`. | `AIChatHubCore.CreateSessionPayload` |
| Client draws | Messages are added one at a time. Each one scrolls the panel and schedules its own media rendering. | `ai-chat.js`, the `LoadSession` handler |

The same payload is also sent to a session's group when a run that outlived its page ends.

## 3. What changes

Four changes, in the order they are built. Each one helps without the next.

### 3.1 A closed widget loads no history

While the panel is closed, the widget joins the session but asks for no messages. History is loaded the first time
the panel opens.

- The connection still starts with the page. Page tools and answers that arrive late depend on it.
- The widget still joins the session's group, so a late answer reaches it. This needs a way to join without loading:
  `LoadSession` with a message count of zero.
- A run that continues on the next page (`ContinuesOnNextPage`) loads right away, as it does today.
- A panel that was open on the last page is open again and loads its first page right away.

### 3.2 The session is loaded in pages

`LoadSession` takes an optional number of messages. With it, the hub returns the newest messages and says whether
older ones exist. A new hub method, `LoadEarlierMessages(sessionId, beforeMessageId, count)`, returns the page before
a given message.

- **Whole turns only.** A page never starts in the middle of a turn. It is extended back to the user message that
  started the turn, so a tool call that waited for an approval stays together with the message that answered it.
  The client joins those two (`joinAnsweredCalls`) and needs both.
- **A size limit as well as a count.** "The last 10 messages" can be one question and one very large answer. A page
  ends early once it passes a size limit, but always holds at least one whole turn.
- **Stores.** `IAIChatSessionPromptStore` gets a paged read: the newest `take` prompts of a session before a given
  prompt, read in the database and not in memory. The interface gets a default implementation that falls back to
  `GetPromptsAsync` and cuts the page in memory, so a store written by a host keeps working.
- **No count means everything.** A client that calls `LoadSession` as it does today gets the whole session. Hosts
  opt in by passing a count.

### 3.3 Older messages load as the user scrolls up

- A marker at the top of the message list asks for the previous page when it comes into view.
- The panel keeps its scroll position when older messages are put above the ones on screen.
- A "Load earlier messages" button does the same for keyboard users, and when the marker can't be observed.
- While a page is loading, a small indicator shows at the top. At the start of the session, both go away.

### 3.4 Tool calls are sent without their details

The card of a finished tool call shows its name and state. Its input and result are only seen when the user opens
the card. Loaded history therefore sends a finished call with its name, title, state and agent, and without
`Arguments` and `Result`. Opening the card fetches them with a new hub method,
`GetToolCallDetails(sessionId, messageId, callId)`.

- A call that waits for an approval or for the browser is always sent in full. The user must be able to read what
  they approve without another request.
- A result the client needs to draw the turn, such as the reason a denied call gives, stays in the payload.
- Streaming is not changed. A live turn shows its calls as it does today.
- The details are read with the same session access check as `LoadSession`.

This is expected to be the largest saving in bytes. Paging alone does not help a session whose last turn made
thirty tool calls.

### 3.5 One setting

The admin widget settings get one number: **Messages loaded at first**. Default 10, from 1 to 100. The widget passes
it to the chat as an option (`initialMessageCount`), so any page that hosts a chat can set it, not only the admin
widget. The size limit and the size of later pages are fixed in code.

Both sample hosts (MVC and Blazor) show the setting. The full-page chat does not pass a count and keeps loading the
whole session, until the owner decides otherwise (see section 7).

### 3.6 Cheaper drawing

The `LoadSession` handler adds a page with one batch: one scroll, one pass over the feedback icons, and charts and
other media drawn for the messages that are in view.

## 4. What stays the same

- What the model is sent. Paging is only about what the browser shows; the model still gets the session's context
  as it does today.
- Session storage. No prompt is deleted, shortened or rewritten.
- Hosts that pass no count, including CrestApps.OrchardCore until it opts in.

## 5. Left out, on purpose

- **Keeping history in the browser between pages.** It would save the request, but leaves chat content in browser
  storage. To be looked at only if the changes above are not enough.
- **Starting a new session automatically** after some idle time or number of messages. It keeps sessions short and
  saves tokens, but changes how the chat behaves. Better as its own issue.

## 6. Order of work

1. Paged read in both stores, with tests.
2. `LoadSession` with a count, `LoadEarlierMessages`, turn and size boundaries, with hub tests.
3. Client: first page, scroll up, button, batch drawing, with client tests.
4. Closed widget loads no history.
5. Tool calls without details, and `GetToolCallDetails`.
6. The setting in both sample hosts.
7. Docs (`docs/core/chat.md`) and the 2.0.0 changelog.

**How it is measured:** one session with 40 turns and about 200 tool calls, on a throttled "Slow 4G" connection.
Compared before and after: bytes sent for the session, and the time from page load until the chat can be used, with
the panel closed and with it open.

**Follow-up in CrestApps.OrchardCore:** pass the setting from its admin widget settings. A separate pull request
there, after this one.

## 7. Questions for the owner

1. Is 10 the right default for the first page?
2. Should the full-page chat also load in pages by default, or stay as it is?
3. Is one setting enough, or should the size of later pages be a setting too?
4. Should hosts that pass no count keep getting the whole session, or get pages by default in 2.0?
