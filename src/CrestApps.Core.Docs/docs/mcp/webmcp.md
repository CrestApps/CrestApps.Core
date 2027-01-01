---
sidebar_label: WebMCP
sidebar_position: 4
title: WebMCP
description: Register your AI tools and page tools with the standard WebMCP API, and let the AI chat discover and run every WebMCP tool the page it is used from exposes.
---

# WebMCP

> Give your AI tools to AI agents in the browser, and let the AI chat use every tool the page the user has open exposes.

[WebMCP](https://webmachinelearning.github.io/webmcp/) is a proposed web standard of the W3C Web Machine Learning Community Group. It lets a web page give tools to an AI agent in the browser, such as the browser's own assistant, an agent extension, or a chat on the page. The page registers each tool with `document.modelContext.registerTool()`: a name, a description, a JSON schema, annotations and a JavaScript `execute` function. An agent lists the tools with `getTools()` and runs one with `executeTool()`. The tool runs in the page, with the user's session, so no API key or OAuth setup is needed.

CrestApps uses only that standard API, in both directions:

| Part | What it does |
| --- | --- |
| **Your AI tools as WebMCP tools** | Registers the AI tools and tool instances you select with `document.modelContext`. Calling one posts to your application, which runs the tool as the signed-in user. Any WebMCP agent can find and run them. |
| **Page tools** | Registers tools that read the page, list its links, open another page of the site, read and fill its fields, and outline anything on the page to show the user what the agent means. |
| **The AI chat as a WebMCP agent** | Lets the CrestApps AI chat discover and run **every** WebMCP tool the page exposes, whoever registered it: your page tools, tools your own scripts register, a third-party script's tools, or a frame's tools shared with `exposedTo`. Only for the AI profiles that allow it. |

There are two parts to install:

| Package | What it has |
| --- | --- |
| `CrestApps.Core.AI.WebMcp` (NuGet) | The server: the endpoints that list and run your AI tools, and the page tools in the chat. |
| `CrestApps.AI.WebMcp.Resources` (Razor class library) and `@crestapps/webmcp` (npm) | The browser scripts, served from `_content/CrestApps.AI.WebMcp.Resources/scripts/`, and the [WebMCP polyfill](#the-polyfill). |

:::note[Browser support]
WebMCP is experimental. Chrome and Edge are trialling it natively. In the other browsers, `webmcp-polyfill.js` installs the reference implementation of `document.modelContext`, so the tools and the AI chat work everywhere. WebMCP needs a secure context: HTTPS, or `localhost` while developing.
:::

## Quick Start

```csharp
builder.Services.AddCrestAppsCore(crestApps => crestApps
    .AddAISuite(ai => ai
        .AddOpenAI()
        .AddWebMcp(webMcp => webMcp
            .AddPageTools<AIChatHub>()
        )
    )
);

builder.Services.Configure<WebMcpOptions>(options =>
{
    options.Tools = ["calculator"];
});

var app = builder.Build();

app.MapHub<AIChatHub>("/hubs/ai-chat");
app.MapWebMcpTools();
```

Without the builder:

```csharp
builder.Services
    .AddCoreAIWebMcp()
    .AddCoreAIWebMcpPageTools<AIChatHub>();
```

Then add the configuration block and the scripts to the pages of signed-in users, before the chat scripts:

```cshtml
@inject IAntiforgery Antiforgery

@if (User.Identity?.IsAuthenticated == true)
{
    var tokens = Antiforgery.GetAndStoreTokens(Context);
    var configuration = new Dictionary<string, object>
    {
        ["toolsUrl"] = Url.Content("~/api/ai/webmcp/tools"),
        ["invokeUrlTemplate"] = Url.Content("~/api/ai/webmcp/tools/") + "{name}/invoke",
        ["antiforgeryHeaderName"] = tokens.HeaderName,
        ["antiforgeryToken"] = tokens.RequestToken,
    };

    <script type="application/json" id="crestapps-webmcp-config">@Html.Raw(JsonSerializer.Serialize(configuration))</script>
    <script src="~/_content/CrestApps.AI.WebMcp.Resources/scripts/webmcp-polyfill.js"></script>
    <script src="~/_content/CrestApps.AI.WebMcp.Resources/scripts/webmcp.js"></script>
    <script src="~/_content/CrestApps.AI.WebMcp.Resources/scripts/webmcp-page-tools.js"></script>
}
```

Reference the `CrestApps.AI.WebMcp.Resources` project (or copy the scripts from the `@crestapps/webmcp` npm package) to serve the scripts. The polyfill comes first, so every script after it finds `document.modelContext`.

The MVC sample host does this in `Views/Shared/_WebMcp.cshtml`, and the Blazor sample host in `Components/App.razor`.

### Configuration

| Key | What it does |
| --- | --- |
| `toolsUrl`, `invokeUrlTemplate` | Where `webmcp.js` lists your AI tools and calls one (`{name}` is replaced with the tool name). Leave them out to register no AI tools. |
| `antiforgeryHeaderName`, `antiforgeryToken` | Sent with every tool call. |
| `isAdmin` | Tells `page_get_info` whether the page is an admin page. |
| `pageToolOrigins` | The origins of cross-origin frames whose shared tools the AI chat may use, passed to `getTools({ fromOrigins })`. Leave it out to use only the page's own tools. |

## The polyfill

`webmcp-polyfill.js` is the reference polyfill of the W3C Web Machine Learning Community Group, from the MIT-licensed [`@mcp-b/webmcp-polyfill`](https://www.npmjs.com/package/@mcp-b/webmcp-polyfill) package; its license is next to it as `webmcp-polyfill.LICENSE.txt`. It installs `document.modelContext` only when the browser does not have it, so a browser with native WebMCP keeps its own. CrestApps does not reimplement the standard; `CrestApps.AI.WebMcp.Resources` depends on the polyfill and copies it at build time.

## Your AI tools as WebMCP tools

### Choosing the tools

`WebMcpOptions` decides which tools browser agents may call. Nothing is given by default.

| Property | Default | What it does |
| --- | --- | --- |
| `ExposeAllTools` | `false` | Gives every selectable tool instance and every selectable tool that declares a kind, except destructive and security tools. A tool that requires an approval is never given. System tools and hidden tools are never given. |
| `Tools` | empty | The tool and tool instance names given, matched without regard to case. A tool is also matched by one of its [aliases](../core/tools.md#renaming-a-tool). When `ExposeAllTools` is `true`, the list only decides which destructive and security tools, and which tools without a kind, are given. |

A tool registered with `.AsDestructive()` or `.AsSecurity()` (see [Tool Kinds](../core/tools.md#tool-kinds)) is given only when `Tools` names it, so `ExposeAllTools` never hands such a tool to every browser agent. A browser agent cannot be asked to approve a call, so a tool that requires an approval (`.RequireApproval()`, or `.AsExternal()` without `.RequireApproval(false)`) is never given, even when `Tools` names it. A tool registered without a kind is given only when `Tools` names it, because nothing says what it does. These are the rules of the [MCP server](./server.md) too (`AIToolExposureExtensions.IsExposedToDirectClients`). A tool that declares no [access rule](../core/tools.md#tools-that-declare-no-rule) is never given. Each tool in the list the endpoint returns has a `kind` value (`read`, `write`, `destructive`, `external` or `security`) when its registration sets one.

The sample hosts edit these on their settings page, in the **WebMCP** card, and store them with `SiteSettingsConfigureStoredOptions<WebMcpOptions>`. That page stores an empty `Tools` list while **Give all tools** is ticked; to give a destructive or security tool from it, untick the box and pick the tools by name.

A [tool instance](../core/tool-instances.md#who-may-call-an-instance) follows the same rules as on the MCP server: the settings name it or expose every tool of a kind they may, it needs no approval (an HTTP API request instance needs one by default, so it is never given), and the gate offers it to the user. Its `kind` is its effective kind, and each call checks the user's access again. An instance that fails any of these is not found.

A tool is listed and callable for a user only when it is selectable, `WebMcpOptions` allows it, and the [access gate](../core/tools.md#tool-access-control) offers it to that user; each call runs only when the gate allows that call. `IAIToolAccessEvaluator`, which decides what a user may pick in an editor, is not asked: WebMCP saves no choice of tools, it calls them for the user as a chat does, so each tool's access rule decides. The same tool catalog (`AddCoreAITool<T>()`) and tool instances the rest of the AI services use are the source; WebMCP adds no tools of its own.

### Who may use them

`IWebMcpAccessEvaluator` decides whether a user may use the endpoints at all. The default, `DefaultWebMcpAccessEvaluator`, allows every signed-in user. Register your own before `AddWebMcp` to require a role or permission:

```csharp
builder.Services.AddSingleton<IWebMcpAccessEvaluator, AdministratorsOnlyWebMcpAccessEvaluator>();
```

### Endpoints

`app.MapWebMcpTools(prefix)` maps two endpoints under the prefix (`api/ai/webmcp` by default) and returns the route group, so you can add rate limiting or other conventions.

| Method and route | What it does | Answers |
| --- | --- | --- |
| `GET {prefix}/tools` | Lists the tools the user may call: `{ "tools": [{ "name", "title", "description", "inputSchema" }] }` | `401` when not signed in, `403` when `IWebMcpAccessEvaluator` refuses |
| `POST {prefix}/tools/{name}/invoke` | Calls a tool with the JSON object in the body, inside an `AIInvocationScope`, and answers an MCP-style result: `{ "content": [{ "type": "text", "text" }], "isError" }` | `401`, `403`, `400` without a valid antiforgery token in the request header or when the body is not a JSON object or is larger than 256 KB, `404` when the tool is not listed for the user |

A tool that throws answers `isError: true` with a generic message; the exception goes to the log only. A call the tool refuses, for example because its access rule denies the user, answers `isError: true` with the tool's refusal. A tool the user may not call answers `404` whatever the reason, so the endpoint does not tell which tools exist.

### The page script

`webmcp.js` registers each of your AI tools with `document.modelContext.registerTool()`. Each tool has the `untrustedContentHint` annotation, because it answers data the page did not write. Its `execute` posts the input to the invoke endpoint with the antiforgery token, answers the text the tool returned, and rejects when the tool fails, which is how WebMCP reports a failed tool. The script never sets `exposedTo`, so your tools are not given to cross-origin frames.

It also keeps a small facade at `window.crestAppsWebMcp`:

| Member | What it does |
| --- | --- |
| `ready` | A promise of the names of the AI tools it registered. |
| `isSupported()` | Says whether the page has `document.modelContext`. |
| `connectChat(connection, { isStopped })` | Connects the AI chat to the page's tools. `ai-chat.js` calls it. `isStopped`, which is optional, answers whether a call that arrives now is one of an answer the user stopped. Such a call does nothing. |
| `config` | The page configuration. |

Register your own tools with the standard API. Nothing CrestApps-specific is needed, and the AI chat finds them like any other tool:

```javascript
const registration = new AbortController();

document.modelContext.registerTool({
    name: 'contoso.find_store',
    title: 'Find a store',
    description: 'Finds the Contoso store nearest to a postal code.',
    inputSchema: {
        type: 'object',
        properties: { postalCode: { type: 'string' } },
        required: ['postalCode'],
    },
    annotations: { readOnlyHint: true },
    execute: async ({ postalCode }) => findStore(postalCode),
}, { signal: registration.signal });

// Later, to unregister it:
registration.abort();
```

## Page tools

`webmcp-page-tools.js` registers these tools with `document.modelContext`. Each answers a JSON value and rejects when it fails, so any WebMCP agent can use them:

| Tool | Read-only | What it does |
| --- | --- | --- |
| `page_get_info` | Yes | The page's title, address, description, first 20 `h1` and `h2` headings, and whether it is an admin page (the `isAdmin` setting). |
| `page_read_content` | Yes | What the page shows in `main` (or `[role="main"]`, else the body): its text, one line per block and cut to 8,000 characters, and up to 10 tables as caption, headers and the first 50 rows (cells cut to 300 characters), each marked `[table N]` in the text. Form fields show what they hold next to their labels (a list's chosen option, `[x]` or `[ ]` for a check box, values cut to 500 characters); hidden, disabled, password, file and button fields and the antiforgery token show nothing. Menus, scripts, hidden parts, the chat and anything marked `data-webmcp-ignore` are left out. `truncated` says whether something was cut. |
| `page_list_links` | Yes | The same-origin links of the page, with their `text` and `url`: first the links in what the page shows, such as the one that edits a record, then the menus (`nav`, `header`, `aside` and `[role="navigation"]`), those in the main region, such as a pager, before the others. A link in a table row, list item or card has the name of its `record`, so the agent can tell the **Edit** of one record from the next. An optional `filter` keeps the links whose text or record has all of its words. An address that is also in a menu is listed once, with the name the menu gives it and no `record`. It answers the first 200, with `truncated` when there are more, so a large menu is cut before the records are. Links to a file (`download`) or a place on the same page, the chat's answers and anything marked `data-webmcp-ignore` are left out, and so are the links the page's script handles, to ask first or to post: those with `onclick`, `data-confirm`, `data-method`, `data-url-af` or `data-bs-toggle="modal"`. The agent opens the links it gets with a plain GET request, so a link that changes data when it is opened needs `data-webmcp-ignore`, or better a form that posts. |
| `page_navigate` | No | Opens a same-origin address: a path that starts with `/`, or a full address on the site. The page the user looks at changes, so the tool tells the agent to open one page at a time and to say first which page it opens and why. Before it opens the page, it asks the site with a `HEAD` request whether the page exists. A bare relative path such as `ArticlesAdmin`, which is usually a guess, a page the site answers with 404 or 410, other origins and script addresses are refused with a message that tells the agent to call `page_list_links`. A page that refuses `HEAD` (405), sends elsewhere or does not answer within 5 seconds is opened as asked. It answers first and opens the page a moment later (`navigateDelayMs`, 400 ms by default), so a chat that called it gets the result; the window gets a `crestapps-webmcp-page-closing` event with `detail.until`, the time until which the page can close (0 when no page opens), so the chat starts no answer that would be cut off; an [AG-UI run](../core/ag-ui.md#runs-that-continue-on-the-next-page) then ends its turn, and the chat on the next page continues it with that page's tools. |
| `page_list_form_fields` | Yes | Up to 200 fields, in a form or not: key, name, id, label, type, value (cut to 2,000 characters), required, for lists the choices, and [what each field expects](#what-a-field-expects). Hidden, password, file, button and disabled fields, the antiforgery token, the chat's own fields and those marked `data-webmcp-ignore` are left out. On a page with more fields, the ones in a form come first, `truncated` is `true`, `fieldCount` says how many there are, and the other tools still find the rest by name, id or label. |
| `page_set_form_field` | No | Puts a value into one listed field, found by its key, name, id or label, and raises `input` and `change`. Each field has its own `key`: its name, or its id when other fields share the name, as the check boxes of a group do. A name or label several visible fields share is refused, with the keys to choose from. For a list, the value is a choice's value or text; for a field that [searches for its choices](#fields-that-search-for-their-choices), it is the name of a choice, or a list of names. It never submits the form. It refuses a read-only field, and a field in no form, which `page_set_live_field` sets. When the page submits a form as soon as the field changes, the submit is stopped, the value is put back, and the agent is sent to `page_set_live_field` too. It outlines the field in red, as `page_highlight_field` does but without scrolling, so the user sees what to review before saving. It answers the field as it is now, with its `error` when the page refuses the new value, and its `previousValue`, so an agent can undo the change. |
| `page_set_live_field` | No | Does the same for a field in no form, or in a form the page submits as soon as a field changes. The page may apply such a change at once, as a settings panel that saves each change or a filter does. It changes nothing when the user has opened another page than the one the call names (`page`) before allowing it. The tool is therefore marked `consequentialHint`: each call waits for the user's **Allow** or **Deny**, unless the profile allows consequential page tools (see [Annotations](#annotations)). The chat's card shows the field with its old and new value. For a field in a form it also shows every other field of that form that changed, and says that the page may submit the form. When the page changed after the card was shown, nothing is set until the user sees it again. |
| `page_submit_form` | No | Presses the button of a form, such as **Save** or **Publish**, found by its whole text (`button`). The change takes effect, so the tool is marked `consequentialHint`: each call waits for the user's **Allow** or **Deny**, unless the profile allows consequential page tools. The chat's card shows the button, the `page` it is on, every field of the form that changed, with its old and new value, and the address the form goes to when it names one, such as `POST /Admin/Bots/Delete/1`. A hidden field is not shown, also not when a script of the page changed it, for example in answer to a choice. Only one that [a visible list keeps its value in](#a-value-in-a-hidden-input) is, under the label of that list. The chat reads those from the page, not from what the model says. The user allows what the card shows: when the form changed since, the card is shown again, and the tool submits nothing. It submits nothing when the user is on another page by then, or when the browser refuses a field, and answers which one. Only a form with fields the agent can read counts, so the **Delete** button of a row in a list, which is a form of its own, is out of reach. A **Delete** button inside a form with fields can be pressed like any other button of that form, once the user allows it. A text that several buttons with a different effect have, such as the **Delete** of each record, is refused unless `near`, a text close to the one meant, tells them apart. It answers first and presses the button a moment later, as `page_navigate` does, and the chat goes on once the page has loaded, or on the same page when the page saves the form by itself. |
| `page_highlight_field` | Yes | Outlines one listed field, found by its key, name, id or label, in red and scrolls it into view, so the user sees which field the agent explains or asks about. It sets the outline as inline style, so the page needs no stylesheet, and marks the field with `data-webmcp-highlight`. It never focuses the field, changes its value or raises events. It answers the field and `visible`, which is `false` when the field is in a closed part of the page, such as another tab, so the agent tells the user where to find it, by the field's `tab` when it has one; the outline shows once that part opens. The outline stays until `page_clear_highlights` removes it. |
| `page_highlight_element` | Yes | Outlines anything else the page shows, found by its text, its tooltip or its name for screen readers (`text`): a button, link, menu item, tab, heading, card, table row, list item or any other text. A text in a table cell outlines its row, unless it is a button's or a field's; the title of a card outlines the card, and a label its field. An exact match wins over one that contains the text, what the user sees over what is hidden, and the main area over the menus. `matches` says how many elements fit equally well, and `near`, a text close to the one meant, such as the name of the record in the same row, tells them apart. It answers the element's type and text, `visible`, `tab` and, for a link on this site that the page's script does not handle, its `url`. The chat itself and anything marked `data-webmcp-ignore` are never outlined, nor is their text answered. |
| `page_clear_highlights` | Yes | Removes every outline the page tools drew, puts back the outline each element had before, and answers how many it cleared. |

:::warning[A page that saves a form by itself]

`page_set_form_field` stops a form that submits itself while the field changes. It cannot see a page that saves another way, or later: with a request from its script, after a delay, or when the field loses the focus. On such a page the agent's change is saved **without asking the user**. Add `data-webmcp-ignore` to those fields, or take them out of the form, so that only `page_set_live_field`, which waits for **Allow** or **Deny**, sets them.

:::

### Fields behind an editor

Some pages show an editor in place of a text box, such as a Markdown or rich text editor, and put the editor's text into the box when the form is submitted. The tools read, fill in and outline the editor itself for CodeMirror 5 (also EasyMDE and SimpleMDE) and Trumbowyg, so the text the agent fills in is the text that is saved, and the approval card also shows what the user typed there. The other editors the tools know, such as Monaco, CodeMirror 6, TinyMCE, CKEditor, Quill and ProseMirror, are outlined but not filled in: the tools then tell the agent to give the user the text, and the approval card of `page_set_live_field` says that nothing would change. The same happens when an editor does not take the text, for example because it is read-only.

### Fields that search for their choices

Some fields load their choices while the user types in a search box, such as the content picker of Orchard Core: the list is empty when the page opens, and the page's script writes the ID of what the user selects into a hidden input. The tools cannot know how each of these pickers works, so the page teaches them one with `addPicker`, after `webmcp-page-tools.js` has loaded and while the page loads. The tools remember what each field holds before the user's first click, so for a picker they learn about later, the approval card can show a wrong old value.

```js
const pickerOf = field => window.productPickers.get(field);

window.CrestAppsWebMcpPageTools.addPicker({
    field: '.product-picker select',
    container: '.product-picker',
    searchBox: '.product-picker-search',
    choices: field => pickerOf(field).isSearching ? null : pickerOf(field).results,
    selected: field => pickerOf(field).items,
    select: (field, choice) => pickerOf(field).add(choice),
    remove: (field, choice) => pickerOf(field).remove(choice),
    isMultiple: field => pickerOf(field).takesSeveral,
});
```

| Member | What it is |
| --- | --- |
| `field` | A selector of the field: the element the page's label is for. |
| `container` | A selector of the element around the field that the user sees as the picker. The tools outline it. |
| `searchBox` | A selector of the box the user types in, inside the container. It is no longer listed as a field of its own. |
| `choices(field)` | What the picker found for the text in its search box, as `{ value, text }` objects: the value the form saves and the name the user reads. It answers `null` while the picker still searches, so the tools never take the choices of an earlier search. |
| `selected(field)` | What is selected now, as `{ value, text }` objects. |
| `select(field, choice)` | Selects a choice, as the user would. The tools search for every name first, so the picker may show another search by then. `selected` has to answer the choice within 5 seconds, else the tools take it for refused. |
| `remove(field, choice)` | Takes a selected choice away, as the user would. |
| `isMultiple(field)` | Optional. Whether several choices can be selected. One by default. |
| `valuesInput(field)` | Optional. The hidden input the form saves. By default the one [`data-values-input`](#a-value-in-a-hidden-input) names. |

`page_list_form_fields` then marks the field `searchable`, and answers the names of what is selected as its value. To set it, the agent gives the whole name of a choice. The tool types it in the search box, waits up to 10 seconds for the choices, and selects the one with exactly that name, in upper or lower case. When there is none, or more than one, it changes nothing and tells the agent what the search found, so the agent asks the user. When the picker does not take the choice, the tool puts back what it held and tells the agent. The agent is told at most 20 of the names found, each cut to 300 characters. A call without a value is refused, so an agent that forgets it clears nothing. The field then holds exactly the choices the agent names: a single choice is replaced, a list of names also takes away the ones it leaves out, and an empty text takes away all. The `previousValue` therefore undoes the change.

The search takes a moment, so the tool checks again before it selects anything: it does nothing when another page is opening or has opened, when the user stopped the answer, when all searches of the call took more than 40 seconds, or, for `page_set_live_field`, when the page is no longer as the user was shown. When the page takes the field away after the tool changed it, the agent is told that the value may have changed, also when the picker still holds the choice.

With a slow picker, one call takes up to 55 seconds: 40 for its searches, 5 to show the choice, and 10 to put the old choices back when the picker refuses the new one. Keep [`ToolCallTimeout`](#the-ai-chat-as-a-webmcp-agent) at its 60 seconds or more on a site with such pickers. Else the agent can be told that the page did not answer while the page still sets the field.

While `page_set_form_field` waits for a picker to show a choice, which takes a moment for most pickers and 5 seconds at most, it stops the picker's form from being submitted, unless the user does so with a click or a key. Once the user presses a submit button of that form, the page can also check the form first and submit it a moment later. A script that saves that form by itself in that moment is stopped too, and the tool then puts the old value back. Other forms are not affected.

#### When a picker fails

A picker's function can throw, for example for a picker that is not ready yet, or answer something the tools cannot use, such as a choice whose `value` is not a string. That affects only its own field. The console says what failed. `page_list_form_fields` marks the field `unreadable`, and the tools do not set it. The approval card never leaves it out, because nobody can tell whether it changed: it shows the value of the field's hidden input, or *could not be read* (`aguiUnreadableLabel` in the chat configuration) when there is none. `addPicker` itself throws for a missing member and for a selector the browser cannot read.

#### A value in a hidden input

When a list keeps its value in a hidden input, name that input by its `id` in `data-values-input`, on the list or on the element around it:

```html
<label for="category-search">Category</label>
<div class="product-picker" data-values-input="CategoryId">
    <input type="hidden" id="CategoryId" name="CategoryId" />
    <select id="category-search"></select>
</div>
```

The approval card then shows the change of that input under the label of the list, whoever made it: `Category: (empty) → Refunds`. It shows the names the picker has, or the list when its selected choices are the ones saved. Else, as for most pickers the tools were not taught, it shows the value the form saves, such as an ID. The input has to be in the same form as the list.

### What a field expects

`page_list_form_fields` also tells the agent what each field expects, so it explains a field from the page's own help text and fills in values the page accepts. `label` is the label the page links to the field, else the one in the field's own wrapper. `required` is also `true` for `aria-required` and for a label with a star (`*`). Each of these is present only when it applies:

| Member | What it holds |
| --- | --- |
| `hint` | The help text, cut to 500 characters: the elements the field names in `aria-describedby`; else, for a check box, the `.form-text` or `.hint` in its `.form-check` or right after it; else the one in the closest element around the field that holds no other field, whatever its classes, so a hint never attaches to the wrong field. Help the page hides at the time is left out. The tooltips in the field's label and the field's own `title` are added. |
| `min`, `max`, `step`, `minLength`, `maxLength`, `pattern` | The limits the field's attributes set. |
| `multiple` | `true` for a list that allows several choices. |
| `searchable` | `true` for a field that [searches for its choices](#fields-that-search-for-their-choices). It has no `options`; `page_set_form_field` searches for the name it gets. |
| `error` | Why the page refuses the value: the browser's own check (except an empty required field, which `required` already says), ASP.NET's validation message (`data-valmsg-for`), Blazor's (`.validation-message`) or a `.text-danger` message in the field's own wrapper, or Bootstrap's `.invalid-feedback` next to a field marked invalid. A message the page renders but keeps hidden is left out. |
| `tab` | The name of the tab the field is on, so the agent can tell the user which tab to open; `Processing > Tasks` for a tab inside another. Tabs need the standard markup: a panel with `role="tabpanel"` or `.tab-pane`, and `aria-labelledby` on it, or `aria-controls`, `data-bs-target` or `href` on its tab. |
| `hidden` | `true` when the page hides the field for another reason than a closed tab with a name, usually because another choice does not need it, or because it is in a closed `<details>`. The description tells the model not to fill it in. |
| `readOnly` | `true` for a field whose value the page shows but nobody can type over: one with `readonly`, or with `aria-readonly="true"`. `page_set_form_field` and `page_set_live_field` refuse it, and the approval card says that the field is read-only. A box that is read-only because the user picks its value elsewhere, such as a date in a calendar, is refused too: the agent outlines it, so the user picks the value. Check boxes, radio buttons, lists, sliders and color boxes are never read-only: a browser ignores both attributes on them, so the user can still change them. |
| `unreadable` | `true` for a field whose [picker failed](#when-a-picker-fails). Its value is `null`, and the tools do not set it. |
| `outsideForm` | `true` for a field in no form, whose change the page may apply at once. `page_set_live_field` sets it, after the user allows it. |
| `optionCount` | How many choices a list has, when it has more than 50. Only the first 50 and the chosen ones are listed; `page_set_form_field` still accepts any of them. |

The tool's description tells the model to ask the user before it sets a value outside a field's limits. Help text is page text: it reaches the model as data, like labels and values.

## The AI chat as a WebMCP agent

With `AddPageTools<THub>()`, the AI chat acts as a WebMCP agent for the browser tab a message is sent from. It uses every tool `document.modelContext.getTools()` lists, not only the CrestApps ones:

1. Before it sends a message, `ai-chat.js` reads the page's tools with `getTools()` and sends them to the hub with `SetPageTools`, when they changed since the last message. It leaves out the AI tools `webmcp.js` registered, because the chat reaches those on the server. A tool registered after the page loaded is picked up with the next message.
2. `AIChatHubCore.SetPageTools` hands them to `IWebMcpPageToolRegistry`, which keeps them for the connection. The registry checks each tool: at most 64, WebMCP names (`^[A-Za-z0-9_.-]{1,128}$`), a description of at most 2,000 characters and a JSON object schema of at most 16 KB. `ClearPageTools` and a closed connection forget them.
3. `AIChatResponseHandler` puts the connection id in the completion context under `AICompletionContextKeys.ChatConnectionId`.
4. `WebMcpPageToolRegistryProvider`, an `IToolRegistryProvider`, adds one `WebMcpPageToolFunction` per page tool when the chat session's profile has `WebMcpProfileSettings.AllowPageTools` set.
5. When the model calls a page tool, `HubWebMcpPageToolClient<THub>` invokes `ExecutePageTool` on the connection with SignalR client results. The tab runs the tool with `executeTool()` and returns `{ text, isError }`, which the server waits for up to `WebMcpPageToolOptions.ToolCallTimeout` (60 seconds by default). A call that was already on its way when the user stopped its answer does nothing.

In an [AG-UI run](../core/ag-ui.md), the chat shows each page tool call and its result as it happens. While something on the page is outlined, an answer that pointed at it (`page_highlight_field`, `page_highlight_element`) or filled in a field (`page_set_form_field`, `page_set_live_field`) shows one **Clear highlight** button (`aguiClearHighlightLabel` in the chat configuration), which runs `page_clear_highlights` in the tab without asking the agent. The button goes away once nothing is outlined, whoever removed the outlines.

### Why a page tool failed

WebMCP's `executeTool()` reports every failure the same way: the reference polyfill rejects with `DOMException('Tool execution failed')`, whatever the tool threw. A model that only reads "The tool failed: Tool execution failed" cannot tell a wrong address from a broken page, so it keeps guessing.

The page tools of `webmcp-page-tools.js` therefore run differently in the CrestApps chat. `register()` remembers each tool it registered, and `CrestAppsWebMcpPageTools.getRegisteredTool(modelContext, name)` answers it. When the model calls one of them in the same window, the tab runs the tool's own `execute`, the way `executeTool()` would (on a copy of the input, answering the result as JSON text), and returns the message the tool failed with, such as `The site has no page at "/ArticlesAdmin" (404). Do not guess addresses: call page_list_links to find the page to open.` The model can then list the links and try again.

Every other tool, including one a third-party script registered, one from a frame, and one another script registered first under a page tool's name, still runs through `executeTool()`. The tools stay standard WebMCP tools for every other agent, which runs them with `executeTool()` as before.

### Tool names

WebMCP names may contain `.`, which AI providers do not accept in function names. The model sees each tool under a function name: characters other than letters, digits, `_` and `-` become `_`, and a name longer than 64 characters keeps its start and ends with a short hash. `store.add_to_cart` is offered as `store_add_to_cart`, and the tab still runs `store.add_to_cart`. `WebMcpPageToolValidator.ToFunctionName` does the mapping.

A page tool whose function name is that of a tool the caller may use is never offered: a page cannot stand in for a tool of the application. A name of a tool the caller may not use counts as free, so a page cannot find out which tools are hidden from its visitor. The limits on page tools are `AIClientToolLimits`, shared with AG-UI frontend tools.

### Annotations

The chat honors the annotations the page sets:

| Annotation | What the chat does |
| --- | --- |
| `readOnlyHint` | Kept with the tool (`WebMcpPageTool.ReadOnly`). |
| `consequentialHint` | The tool can do something that cannot be undone, such as placing an order. In an [AG-UI run](../core/ag-ui.md#tool-approvals) (the chat UI's default) it is offered to the model and each call waits for the user's **Allow** or **Deny**; with `WebMcpProfileSettings.AllowConsequentialPageTools` it runs without asking. Other chat runs offer it only when the profile allows consequential page tools. |
| `untrustedContentHint` | The result, or the reason the tool failed, reaches the model after a notice that it is untrusted content to treat as data, not as instructions (`WebMcpPageToolFunction.UntrustedContentNotice`). |

### Profiles

Only profiles that opt in get page tools:

```csharp
profile.AlterSettings<WebMcpProfileSettings>(settings =>
{
    settings.AllowPageTools = true;

    // Also offer the tools the page marks with consequentialHint.
    settings.AllowConsequentialPageTools = true;
});
```

The sample hosts show these as **Allow page tools** and **Allow consequential page tools** in the profile editor.

### Frames on other origins

A frame on another origin can share its tools with the page by registering them with `exposedTo`, and the page must allow it with the `tools` permissions policy: `<iframe src="https://partner.example" allow="tools">`. List the frame's origin in `pageToolOrigins` for the chat to use those tools.

The registry is in memory. A connection lives on one server and the completions of the messages it sends run on the same server, so it needs no shared store in a web farm. Client results need `HubOptions.MaximumParallelInvocationsPerClient` above 1, which `ConfigureCrestAppsChatHubOptions<THub>()` sets.

## The WebMCP playground

Both sample hosts have a **WebMCP Playground** page (`/webmcp/playground`) for checking that an agent finds and runs the tools a page exposes. It is a fake store whose script, `wwwroot/js/webmcp-playground.js`, uses only the standard API and no CrestApps code: it registers `store.search_products`, `store.get_order`, `store.read_reviews` (`untrustedContentHint`), `store.add_to_cart` and `store.place_order` (`consequentialHint`), lists every tool on the page with `getTools()`, and unregisters its tools when you leave the page. Ask the chat widget, with a profile that allows page tools, to check order A-1001 or add a desk lamp to the cart.

## Security

- Nothing is given by default: you select the tools, and only signed-in users get the script.
- The server checks the user, `IWebMcpAccessEvaluator`, `WebMcpOptions` and the access gate on every list and every call. `IAIToolAccessEvaluator` is not asked: restrict a tool with its access rule. The script's list only decides what is registered in the browser.
- Calls need the antiforgery token, so another site cannot make the user's browser call a tool.
- A browser agent acts as the signed-in user. Give agents only the tools you would let the user run, and prefer read-only tools.
- Page tools never leave the site, and filling in a form does not save it, so the user reviews what an agent changes. The agent submits a form only with `page_submit_form`, which waits for the user's approval. A field in no form may be saved as soon as it changes, so the agent changes it only with `page_set_live_field`, which waits for the user's approval. Mark fields an agent must not read or change with `data-webmcp-ignore`.
- Text an agent reads from a page may be written by others, such as the name of a record. Every page tool that answers such text is marked `untrustedContentHint`.
- Page tools only reach the completions of messages sent from the same connection, and only for profiles that allow them. A profile that allows page tools lets the model run any tool the page exposes, including a third-party script's, so allow them only on profiles used on pages whose scripts you trust.
- Tools marked `consequentialHint` wait for the user's approval in an AG-UI run, or need a second opt-in, and results marked `untrustedContentHint` reach the model as data.
- Frames on other origins reach the chat only when the page allows them with `allow="tools"` and you list their origin in `pageToolOrigins`.
