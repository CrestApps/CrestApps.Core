# Loading Chat History in Pages — Plan

**Goal:** Opening a page must not get slower as a chat session gets longer. The chat loads the newest messages
first and fetches older ones only when the user scrolls up to them.

---

## 1. The problem

The admin chat widget is on every admin page, so it starts again with every page load. Each time, it asks the
server for the whole session and draws all of it. With AI tools and agents, one question can produce dozens of tool
calls, and each call is stored with its full input and its full result. A long session is therefore large, and all
of it is read, sent and drawn on every page, even when the user only wants to go on where they left off.

Users on a slow or distant connection notice it most: the page is ready, but the chat is still loading.

## 2. How it worked before

| Step | What happened | Where |
| --- | --- | --- |
| Widget starts | It reloaded the current session right away, whether the panel was open or closed. | `ai-chat-widget.js` (`app.reloadCurrentSession()` in the widget setup) |
| Hub loads | `LoadSession` read every prompt of the session. | `AIChatHubCore.LoadSession` |
| Payload | Every message was sent with every tool call, including `Arguments` and `Result`. | `AIChatHubCore.CreateSessionPayload` |
| Client draws | Messages were added one at a time. Each one scrolled the panel and scheduled its own media rendering. | `ai-chat.js`, the `LoadSession` handler |

The same payload was also sent to a session's group when a run that outlived its page ended, and loaded again when
the connection was restored.

## 3. What changes

### 3.1 A closed widget loads no history

While the panel is closed, the widget joins the session (`JoinSession`) but asks for no messages. History is loaded
the first time the panel opens.

- The connection still starts with the page. Page tools and answers that arrive late depend on it.
- A run that continues on the next page loads right away, as before: the chat needs its last message to go on.
- A panel that was open on the last page is open again and loads its newest messages right away.

### 3.2 The session is loaded in pages

New hub methods return pages. `LoadSession` keeps its signature and still sends the whole session, because hosts
override it and clients call it.

| Method | Returns |
| --- | --- |
| `LoadRecentMessages(sessionId, messageCount)` | The newest messages, and whether older ones exist. Joins the session. |
| `LoadEarlierMessages(sessionId, beforeMessageId, messageCount)` | The messages before one the chat already has. |
| `GetToolCallDetails(sessionId, messageId, callId)` | The input and the result of one tool call. |
| `JoinSession(sessionId)` | Nothing but whether the session was joined. |

They all find and authorize the session in one place, `FindAccessibleSessionAsync`, which a host can override.

- **Whole turns.** A page starts at a user message when one is near enough (within twice the count), so a tool call
  that waited for an approval stays together with the message that answered it.
- **A size limit as well as a count.** "The last 10 messages" can hold very long answers. A page drops its oldest
  turns once it passes the limit, but always holds at least one turn.
- **Stores.** `IAIChatSessionPromptStore` gets `GetPromptsBeforeAsync`. Its default implementation cuts the page in
  memory, so a store written by a host keeps working. The EntityCore store reads the page in the database. The YesSql
  store uses the default: its index has no creation time to order by, and adding one needs a migration in every host.
- **An answer that arrives late** is sent to the session's group as a page too, and so is the session after a lost
  connection. The chat puts the page in place of its newest messages and keeps the older ones the user loaded.

### 3.3 Older messages load as the user scrolls up

- A marker at the top of the message list asks for the previous page when the user scrolls near it. Short messages leave
  it near without any scrolling; nothing is loaded then until the user scrolls up, so the setting is kept.
- The panel keeps its scroll position when older messages are put above the ones on screen.
- A "Load earlier messages" button does the same for keyboard users, and where the marker can't be observed.
- While a page is loading, a badge with a spinner says so. It stays at the top of the chat wherever the user has scrolled
  to, and has the color of the widget's header, so it follows the widget's accent color. A page that arrives at once does
  not make it flash. At the start of the session, the button and the badge go away.

### 3.4 Tool calls are sent without their details

The card of a finished tool call shows its name and state. Its input and result are only seen when the user opens
the card, so loaded history leaves them out and opening the card fetches them.

| Case | What the user sees |
| --- | --- |
| A call that ran on this page | It is in the browser in full. Its card opens instantly, however far the chat has gone on. |
| The newest turn, after a page load | Sent in full up to a size limit, newest calls first, so the tools that just ran still open instantly. |
| An older call, after a page load | "Loading details…" the first time its card opens. |
| A card opened before on this page | Instant. The details stay in the browser until the page goes away, also after the connection was lost and restored. |
| A call that waits for **Allow** or **Deny** | Always in full. The user must be able to read what they approve. |
| A denied call | Always with its reason. |

- Details that are short are sent as they are: asking for them would cost more than sending them.
- The input of a call keeps its short values, because a card's title can name one, such as the field a page tool
  filled in.
- A tool an agent ran has its own card and loads its own details.
- Streaming is not changed. A live turn shows its calls as before.

### 3.5 Two settings

The admin widget settings get two numbers, each from 1 to 100:

- **Messages loaded at first**, 10 by default, which every page loads when the widget is open;
- **Messages loaded while scrolling up**, 20 by default, for each time the user reaches the older messages.

The widget passes them to the chat as `initialMessageCount` and `earlierMessageCount`, so any page that hosts a chat can
set them, not only the admin widget. The size limits are fixed in code.

Both sample hosts (MVC and Blazor) show the settings. The full-page chat does not pass a count and keeps loading the
whole session, until the owner decides otherwise (see section 8).

### 3.6 Cheaper drawing

A page is added in one batch: the list changes once, the panel scrolls once, and the feedback icons are updated once.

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
- **A creation time in the YesSql prompt index.** It would let the database cut the page. It needs a new column and a
  migration in every YesSql host.

## 6. Measured

A user in India and a server in Ohio, emulated on one machine: a proxy that adds the delay, the bandwidth and the slow
start of a TCP connection, and a server held to one core and 1.1 GB, about what a $15 a month (B1) Azure App Service plan
has. A real B1 core is slower than the one used here. The session has 40 turns, 200 tool calls and 2.1 MB of tool input
and results. The MVC sample host with the YesSql store; medians of three page loads with a warm browser cache.

| Long session | Before | After |
| --- | --- | --- |
| Chat data on each page, widget closed | 2,270 KB | under 0.1 KB |
| Chat data on each page, widget open | 2,270 KB | 46 KB |
| Messages shown, widget open, 10 Mbps and 250 ms | 5.0 s | 2.5 s |
| Messages shown, widget open, slow mobile (1.6 Mbps and 300 ms) | 14.8 s | 3.1 s |
| Messages shown after opening a closed widget, 10 Mbps | 0.1 s | 0.9 s |
| Messages shown after opening a closed widget, slow mobile | 0.1 s | 1.1 s |
| Server processor time for each page, widget open | 40 ms | 20 ms |
| Server processor time for each page, widget closed | 40 ms | 1 ms |

- The time no longer depends on the length of the session: a session of 15 turns and one of 40 take the same.
- Most of the 2.5 s that are left is the connection being made, which takes several round trips.
- Opening a closed widget takes longer than before, because its messages are no longer loaded on every page in advance.
- The 20 ms that are left on the server are the YesSql store reading the whole session (see section 5).

## 7. Follow-up in CrestApps.OrchardCore

A separate pull request there, after this one:

- pass the settings from its admin widget settings;
- key the messages in its chat templates by `messageKey(message)`, as the sample hosts do, so charts stay drawn when
  older messages are added above them.

## 8. Questions for the owner

1. Is 10 the right default for the first page?
2. Should the full-page chat also load in pages by default, or stay as it is?
3. Should hosts that pass no count keep getting the whole session, or get pages by default in 2.0?
4. Should the YesSql prompt index get a creation time, with the migration that needs, so the database cuts the page?
