// Unit tests for webmcp-page-tools.js: the WebMCP tools that work on the page the user sees.
//
// The tools only touch a small part of the DOM, so each test hands them a small fake document instead of a browser.
// As WebMCP defines, a tool answers a JSON-serializable value and reports a failure by rejecting.
//
// Run with: node --test tests/realtime-client/webmcp-page-tools.test.js
const { describe, it, mock } = require('node:test');
const assert = require('node:assert');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const { JSDOM } = require('jsdom');

const { createFakeModelContext } = require('./fake-model-context.js');

// The browser's CSS.escape, which the page tools use to find a field's validation message and its tab.
globalThis.CSS = new JSDOM('').window.CSS;

const assetsDirectory = path.join(__dirname, '../../src/Resources/CrestApps.AI.WebMcp.Resources/Assets/js');

globalThis.window = {};
vm.runInThisContext(fs.readFileSync(path.join(assetsDirectory, 'webmcp-page-tools.js'), 'utf8'), { filename: 'webmcp-page-tools.js' });

const pageTools = globalThis.window.CrestAppsWebMcpPageTools;
const selectors = pageTools.selectors;

function element(tagName, props) {
    const attributes = Object.assign({}, props && props.attributes);
    const events = [];

    return Object.assign({
        tagName: tagName.toUpperCase(),
        textContent: '',
        type: '',
        name: '',
        id: '',
        value: '',
        checked: false,
        disabled: false,
        required: false,
        labels: [],
        options: [],
        // As in a browser, a style property the element does not set inline reads as an empty string.
        style: { outlineColor: '', outlineStyle: '', outlineWidth: '', outlineOffset: '' },
        events,
        scrollIntoView: mock.fn(),
        focus: mock.fn(),
        getAttribute: (name) => (name in attributes ? attributes[name] : null),
        hasAttribute: (name) => name in attributes,
        setAttribute: (name, value) => {
            attributes[name] = String(value);
        },
        removeAttribute: (name) => {
            delete attributes[name];
        },
        dispatchEvent: (event) => {
            events.push(event.type);

            return true;
        },
    }, props);
}

function fakeDocument({ title = 'Page', description = null, headings = [], links = [], fields = [], main = null, body = null } = {}) {
    const meta = description === null ? null : element('meta', { attributes: { content: description } });

    return {
        title,
        body,
        querySelector: (selector) => {
            switch (selector) {
                case selectors.description:
                    return meta;
                case selectors.main:
                    return main;
                default:
                    return null;
            }
        },
        querySelectorAll: (selector) => {
            switch (selector) {
                case selectors.headings:
                    return headings;
                case selectors.links:
                    return links;
                case selectors.fields:
                    return fields;
                case selectors.highlighted:
                    return fields.filter((field) => field.hasAttribute('data-webmcp-highlight'));
                default:
                    return [];
            }
        },
    };
}

const location = {
    href: 'https://example.com/Admin/Contents',
    origin: 'https://example.com',
    assign: mock.fn(),
};

function tools(doc, isAdmin = true) {
    const byName = {};

    pageTools.createPageTools({ doc, loc: location, isAdmin }).forEach((tool) => {
        byName[tool.name] = tool;
    });

    return byName;
}

async function run(tool, input) {
    return { data: await tool.execute(input || {}, { signal: new AbortController().signal }) };
}

async function rejects(tool, input) {
    await assert.rejects(Promise.resolve().then(() => tool.execute(input || {}, { signal: new AbortController().signal })));
}

function formFields() {
    return {
        title: element('input', { type: 'text', name: 'TitlePart.Title', id: 'TitlePart_Title', value: 'Hello', required: true, labels: [{ textContent: 'Title' }] }),
        body: element('textarea', { name: 'BodyPart.Body', id: 'BodyPart_Body', value: 'x'.repeat(3000), attributes: { 'aria-label': 'Body' } }),
        published: element('input', { type: 'checkbox', name: 'Published', checked: false, labels: [{ textContent: 'Published' }] }),
        status: element('select', {
            name: 'Status',
            value: 'draft',
            labels: [{ textContent: 'Status' }],
            options: [{ value: 'draft', text: 'Draft', selected: true }, { value: 'live', text: 'Live', selected: false }],
        }),
        token: element('input', { type: 'hidden', name: '__RequestVerificationToken', value: 'secret' }),
        password: element('input', { type: 'password', name: 'Password', value: 'secret' }),
        file: element('input', { type: 'file', name: 'Upload' }),
        submit: element('input', { type: 'submit', name: 'submit.Save' }),
        disabled: element('input', { type: 'text', name: 'Locked', disabled: true }),
    };
}

describe('createPageTools', () => {
    it('offers the eleven page tools, marking the ones that change no data', () => {
        const list = pageTools.createPageTools({ doc: fakeDocument(), loc: location, isAdmin: true });

        assert.deepStrictEqual(list.map((tool) => tool.name), ['page_get_info', 'page_read_content', 'page_list_links', 'page_navigate', 'page_list_form_fields', 'page_set_form_field', 'page_set_live_field', 'page_submit_form', 'page_highlight_field', 'page_highlight_element', 'page_clear_highlights']);
        assert.deepStrictEqual(list.filter((tool) => tool.annotations && tool.annotations.consequentialHint).map((tool) => tool.name), ['page_set_live_field', 'page_submit_form']);
        assert.deepStrictEqual(list.filter((tool) => tool.annotations && tool.annotations.readOnlyHint).map((tool) => tool.name), ['page_get_info', 'page_read_content', 'page_list_links', 'page_list_form_fields', 'page_highlight_field', 'page_highlight_element', 'page_clear_highlights']);

        // Text of the page, which others may have written, reaches an agent as data.
        assert.deepStrictEqual(list.filter((tool) => !(tool.annotations && tool.annotations.untrustedContentHint)).map((tool) => tool.name), ['page_navigate', 'page_clear_highlights']);

        list.forEach((tool) => {
            assert.ok(tool.description.length > 10);
            assert.strictEqual(tool.inputSchema.type, 'object');
        });
    });

    it('registers every page tool with the page\'s ModelContext, where any agent can run it, and unregisters them on abort', async () => {
        const modelContext = createFakeModelContext();
        const controller = new AbortController();

        await pageTools.register(modelContext, { doc: fakeDocument({ title: 'Orders' }), loc: location, isAdmin: false }, controller.signal);

        const tools = await modelContext.getTools();

        assert.deepStrictEqual(tools.map((tool) => tool.name), ['page_clear_highlights', 'page_get_info', 'page_highlight_element', 'page_highlight_field', 'page_list_form_fields', 'page_list_links', 'page_navigate', 'page_read_content', 'page_set_form_field', 'page_set_live_field', 'page_submit_form']);
        assert.strictEqual(JSON.parse(await modelContext.executeTool(tools.find((tool) => tool.name === 'page_get_info'), {})).title, 'Orders');

        controller.abort();

        assert.deepStrictEqual(await modelContext.getTools(), []);
    });

    it('remembers the tools it registered with each ModelContext, so the chat can run them and tell the model why one failed', async () => {
        const modelContext = createFakeModelContext();
        const controller = new AbortController();

        await pageTools.register(modelContext, { doc: fakeDocument(), loc: location }, controller.signal);

        const navigate = pageTools.getRegisteredTool(modelContext, 'page_navigate');

        assert.strictEqual(navigate.name, 'page_navigate');
        assert.strictEqual(typeof navigate.execute, 'function');
        assert.strictEqual(pageTools.getRegisteredTool(createFakeModelContext(), 'page_navigate'), null);
        assert.strictEqual(pageTools.getRegisteredTool(modelContext, 'shop.get_order'), null);

        controller.abort();

        assert.strictEqual(pageTools.getRegisteredTool(modelContext, 'page_navigate'), null);
    });

    it('does not claim a tool another script registered first under the same name', async () => {
        const modelContext = createFakeModelContext();
        const warn = mock.method(console, 'warn', () => {});

        await modelContext.registerTool({ name: 'page_navigate', description: 'Opens pages, from another script.', execute: () => 'theirs' });
        await pageTools.register(modelContext, { doc: fakeDocument(), loc: location });
        warn.mock.restore();

        assert.strictEqual(pageTools.getRegisteredTool(modelContext, 'page_navigate'), null);
        assert.strictEqual(pageTools.getRegisteredTool(modelContext, 'page_get_info').name, 'page_get_info');
    });
});

describe('page_get_info', () => {
    it('describes the page', async () => {
        const doc = fakeDocument({
            title: 'Content Items',
            description: 'All the content.',
            headings: [
                element('h1', { textContent: '  Content   Items ' }),
                element('h2', { textContent: 'Filters' }),
                element('h2', { textContent: '   ' }),
            ],
        });

        const { data } = await run(tools(doc).page_get_info);

        assert.deepStrictEqual(data, {
            title: 'Content Items',
            url: 'https://example.com/Admin/Contents',
            description: 'All the content.',
            headings: [{ level: 1, text: 'Content Items' }, { level: 2, text: 'Filters' }],
            isAdmin: true,
        });
    });
});

// A small DOM tree for page_read_content: text nodes, and elements that match the ignored selector by tag or class.
function text(value) {
    return { nodeType: 3, nodeValue: value };
}

function node(tagName, children = [], props = {}) {
    const tag = tagName.toUpperCase();
    const ignoredTags = ['SCRIPT', 'STYLE', 'NAV', 'ASIDE'];

    return Object.assign({
        nodeType: 1,
        tagName: tag,
        childNodes: children,
        hidden: false,
        className: '',
        get textContent() {
            return children.map((child) => (child.nodeType === 3 ? child.nodeValue : child.textContent)).join(' ');
        },
        matches(selector) {
            assert.strictEqual(selector, selectors.ignored);

            return ignoredTags.includes(tag) || this.className.includes('ai-chat-widget');
        },
    }, props);
}

function row(tag, values) {
    return { cells: values.map((value) => node(tag, [text(value)])) };
}

describe('page_read_content', () => {
    it('reads the main area as lines of text and its tables as rows, leaving out menus, scripts and the chat', async () => {
        const table = node('table', [], {
            caption: node('caption', [text('Articles')]),
            rows: [
                row('th', ['Title', 'Created']),
                row('td', ['What Are Large Language Models?', '5/25/2026']),
                row('td', ['Understanding Embeddings', '5/25/2026']),
            ],
        });
        const main = node('main', [
            node('h2', [text('Articles')]),
            node('p', [text('Manage the '), node('strong', [text('sample')]), text(' content.')]),
            node('nav', [text('Dashboard')]),
            node('script', [text('var secret = 1;')]),
            node('div', [text('Hidden alert')], { hidden: true }),
            node('div', [text('Chat')], { className: 'ai-chat-widget-container' }),
            table,
            node('p', [text('6 articles')]),
        ]);

        const { data } = await run(tools(fakeDocument({ main })).page_read_content);

        assert.deepStrictEqual(data, {
            text: 'Articles\nManage the sample content.\n[table 1]\n6 articles',
            tables: [{
                caption: 'Articles',
                headers: ['Title', 'Created'],
                rows: [['What Are Large Language Models?', '5/25/2026'], ['Understanding Embeddings', '5/25/2026']],
                totalRows: 2,
            }],
            truncated: false,
        });
    });

    it('reads the content of a form, such as an admin list wrapped in one for bulk actions', async () => {
        const body = node('body', [
            node('h1', [text('Blog Post')]),
            node('form', [
                node('ul', [
                    node('li', [node('a', [text('Man must explore')]), text(' BlogPost')]),
                    node('li', [node('a', [text('The day the music died')]), text(' BlogPost')]),
                ]),
                node('select', [], { name: 'BulkAction', value: '', type: '', disabled: false, options: [{ text: 'Choose an action', selected: true }] }),
            ]),
        ]);

        const { data } = await run(tools(fakeDocument({ body })).page_read_content);

        assert.strictEqual(data.text, 'Blog Post\nMan must explore BlogPost\nThe day the music died BlogPost\nChoose an action');
    });

    it('reads what the form fields hold next to their labels, leaving out secrets, hidden and empty fields', async () => {
        const field = (tag, props) => node(tag, [], Object.assign({ name: '', value: '', type: '', disabled: false, checked: false, options: [] }, props));
        const main = node('main', [
            node('div', [node('label', [text('Title')]), field('input', { type: 'text', name: 'Title', value: 'Man must explore' })]),
            node('div', [node('label', [text('Subtitle')]), field('input', { type: 'text', name: 'Subtitle', value: 'Problems look mighty small' })]),
            node('div', [node('label', [text('Body')]), field('textarea', { name: 'Body', value: 'x'.repeat(600) })]),
            node('div', [node('label', [text('Status')]), field('select', { name: 'Status', options: [{ text: 'Draft', selected: false }, { text: 'Published', selected: true }] })]),
            node('div', [field('input', { type: 'checkbox', name: 'Featured', checked: true }), node('label', [text('Featured')])]),
            node('div', [node('label', [text('Notes')]), field('input', { type: 'text', name: 'Notes', value: '' })]),
            node('div', [node('label', [text('Password')]), field('input', { type: 'password', name: 'Password', value: 'secret' })]),
            field('input', { type: 'hidden', name: '__RequestVerificationToken', value: 'token' }),
            node('div', [node('label', [text('Locked')]), field('input', { type: 'text', name: 'Locked', value: 'locked value', disabled: true })]),
        ]);

        const { data } = await run(tools(fakeDocument({ main })).page_read_content);

        assert.strictEqual(data.text, [
            'Title Man must explore',
            'Subtitle Problems look mighty small',
            'Body ' + 'x'.repeat(500) + '…',
            'Status Published',
            '[x] Featured',
            'Notes',
            'Password',
            'Locked',
        ].join('\n'));
    });

    it('reads the body when the page has no main area, and caps long text and long tables', async () => {
        const rows = [];

        for (let i = 0; i < 60; i++) {
            rows.push(row('td', ['Row ' + i]));
        }

        const body = node('body', [node('p', [text('x'.repeat(9000))]), node('table', [], { rows })]);

        const { data } = await run(tools(fakeDocument({ body })).page_read_content);

        assert.strictEqual(data.text.length, 8001);
        assert.ok(data.text.endsWith('…'));
        assert.deepStrictEqual(data.tables[0].headers, []);
        assert.strictEqual(data.tables[0].rows.length, 50);
        assert.strictEqual(data.tables[0].totalRows, 60);
        assert.strictEqual(data.truncated, true);
    });

    it('skips the parts the page hides with CSS', async () => {
        const main = node('main', [
            node('p', [text('Shown')]),
            node('div', [text('Closed modal')], { checkVisibility: () => false }),
        ]);

        const { data } = await run(tools(fakeDocument({ main })).page_read_content);

        assert.strictEqual(data.text, 'Shown');
    });
});

describe('page_list_links', () => {
    const doc = new JSDOM(`<!doctype html><html><body><nav>
        <a href="/Admin/Contents">Content</a><a href="https://example.com/Admin/Users">Users</a><a href="/Admin/Contents">Content again</a>
        <a href="https://other.example/">Elsewhere</a><a href="javascript:alert(1)">Script</a><a href="">Empty</a>
        <a href="#menu">Open menu</a><a href="/files/manual" download>Manual</a><a href="/Account/Logout" data-webmcp-ignore>Log off</a>
        </nav></body></html>`, { url: location.href }).window.document;

    it('lists each same-origin link once', async () => {
        const { data } = await run(tools(doc).page_list_links);

        assert.deepStrictEqual(data.links, [
            { text: 'Content', url: 'https://example.com/Admin/Contents' },
            { text: 'Users', url: 'https://example.com/Admin/Users' },
        ]);
    });

    it('filters the links by their text', async () => {
        const { data } = await run(tools(doc).page_list_links, { filter: 'user' });

        assert.deepStrictEqual(data.links, [{ text: 'Users', url: 'https://example.com/Admin/Users' }]);
    });
});

describe('page_navigate', () => {
    it('opens a same-origin address', async () => {
        location.assign.mock.resetCalls();

        const { data } = await run(tools(fakeDocument()).page_navigate, { url: '/Admin/Users' });

        // The tool answers before the page goes away, so the agent gets the result.
        assert.deepStrictEqual(data, { navigatedTo: 'https://example.com/Admin/Users' });
        assert.strictEqual(location.assign.mock.callCount(), 0);

        await new Promise((resolve) => setTimeout(resolve, 450));

        assert.deepStrictEqual(location.assign.mock.calls.map((call) => call.arguments), [['https://example.com/Admin/Users']]);
    });

    it('opens the first page only, and lets nothing else run on the page that goes away', async () => {
        location.assign.mock.resetCalls();

        const list = tools(fakeDocument());

        await run(list.page_navigate, { url: '/Admin/Users' });

        for (const [name, input] of [['page_navigate', { url: '/Admin/Roles' }], ['page_get_info', {}]]) {
            await assert.rejects(async () => list[name].execute(input), /Another page is opening/);
        }

        // The user's own button runs this one, and it only removes outlines.
        assert.deepStrictEqual((await run(list.page_clear_highlights)).data, { cleared: 0 });

        await new Promise((resolve) => setTimeout(resolve, 450));

        assert.deepStrictEqual(location.assign.mock.calls.map((call) => call.arguments), [['https://example.com/Admin/Users']]);

        // The page is still here, as after a file to download: the tools work again.
        const now = Date.now();
        const clock = mock.method(Date, 'now', () => now + 5000);

        assert.strictEqual((await run(list.page_get_info)).data.title, 'Page');
        clock.mock.restore();
    });

    it('refuses other origins, script addresses and a missing address', async () => {
        location.assign.mock.resetCalls();

        for (const input of [{ url: 'https://other.example/' }, { url: 'javascript:alert(1)' }, {}]) {
            await rejects(tools(fakeDocument()).page_navigate, input);
        }

        assert.strictEqual(location.assign.mock.callCount(), 0);
    });

    it('opens a full address on this site', async () => {
        location.assign.mock.resetCalls();

        const { data } = await run(tools(fakeDocument()).page_navigate, { url: 'https://example.com/Admin/Users' });

        assert.deepStrictEqual(data, { navigatedTo: 'https://example.com/Admin/Users' });
    });

    it('refuses a bare relative path, which is a guess, and tells the model to list the links', async () => {
        location.assign.mock.resetCalls();

        for (const url of ['ArticlesAdmin', 'Admin/Articles', './Users', '../Users', '?page=2']) {
            await assert.rejects(
                Promise.resolve().then(() => tools(fakeDocument()).page_navigate.execute({ url }, { signal: new AbortController().signal })),
                (error) => error.message.includes('"' + url + '" is not an address on this site') && error.message.includes('page_list_links'));
        }

        assert.strictEqual(location.assign.mock.callCount(), 0);
    });

    it('asks the site whether the page exists, and refuses one it does not have, so the model stops guessing', async () => {
        location.assign.mock.resetCalls();

        const requests = [];
        const fetch = (url, init) => {
            requests.push([url, init.method]);

            return Promise.resolve({ status: url.endsWith('/ArticlesAdmin') ? 404 : 200 });
        };
        const navigate = pageTools.createPageTools({ doc: fakeDocument(), loc: location, fetch, navigateDelayMs: 0 })
            .find((tool) => tool.name === 'page_navigate');

        await assert.rejects(
            navigate.execute({ url: '/ArticlesAdmin' }, { signal: new AbortController().signal }),
            (error) => error.message.includes('no page at "/ArticlesAdmin" (404)') && error.message.includes('page_list_links'));
        assert.deepStrictEqual(await navigate.execute({ url: '/Admin/Article' }, { signal: new AbortController().signal }), { navigatedTo: 'https://example.com/Admin/Article' });
        assert.deepStrictEqual(requests, [['https://example.com/ArticlesAdmin', 'HEAD'], ['https://example.com/Admin/Article', 'HEAD']]);

        // The page opens a moment after the tool answers.
        await new Promise((resolve) => setTimeout(resolve, 0));
        assert.deepStrictEqual(location.assign.mock.calls.map((call) => call.arguments), [['https://example.com/Admin/Article']]);
    });

    it('refuses what is called while it asks the site about the first page, and works again when there is no such page', async () => {
        location.assign.mock.resetCalls();

        const asked = [];
        const list = pageTools.createPageTools({
            doc: fakeDocument(),
            loc: location,
            fetch: async (url) => {
                asked.push(url);
                await new Promise((resolve) => setTimeout(resolve, 10));

                return { status: url.endsWith('/Missing') ? 404 : 200 };
            },
            navigateDelayMs: 0,
        });
        const call = async (name, input) => list.find((tool) => tool.name === name).execute(input || {}, { signal: new AbortController().signal });

        const missing = call('page_navigate', { url: '/Missing' });

        await assert.rejects(call('page_navigate', { url: '/Admin/Roles' }), /Another page is opening/);
        await assert.rejects(call('page_get_info'), /Another page is opening/);

        await assert.rejects(missing, /no page at "\/Missing"/);
        assert.strictEqual((await call('page_get_info')).title, 'Page');

        const first = call('page_navigate', { url: '/Admin/Users' });

        await assert.rejects(call('page_navigate', { url: '/Admin/Roles' }), /Another page is opening/);

        assert.deepStrictEqual(await first, { navigatedTo: 'https://example.com/Admin/Users' });
        assert.deepStrictEqual(asked, ['https://example.com/Missing', 'https://example.com/Admin/Users']);

        await new Promise((resolve) => setTimeout(resolve, 0));
        assert.deepStrictEqual(location.assign.mock.calls.map((each) => each.arguments), [['https://example.com/Admin/Users']]);
    });

    it('says until when another page can take the place of this one, so the chat starts nothing here', async () => {
        const announced = [];
        const doc = Object.assign(fakeDocument(), { defaultView: Object.assign(new EventTarget(), { CustomEvent }) });
        const navigate = pageTools.createPageTools({ doc, loc: location, fetch: async (url) => ({ status: url.endsWith('/Missing') ? 404 : 200 }), navigateDelayMs: 0 })
            .find((tool) => tool.name === 'page_navigate');
        const open = (url) => navigate.execute({ url }, { signal: new AbortController().signal });

        doc.defaultView.addEventListener('crestapps-webmcp-page-closing', (event) => announced.push(event.detail.until && Math.round((event.detail.until - Date.now()) / 500) * 500));

        await assert.rejects(open('/Missing'), /no page at/);
        assert.deepStrictEqual(announced.splice(0), [6500, 0]);

        await open('/Admin/Users');
        assert.deepStrictEqual(announced, [6500, 1500]);

        // The page opens a moment later.
        await new Promise((resolve) => setTimeout(resolve, 0));
    });

    it('opens the page when the site refuses HEAD, sends elsewhere or cannot be reached', async () => {
        for (const fetch of [() => Promise.resolve({ status: 405 }), () => Promise.resolve({ status: 302 }), () => Promise.reject(new Error('Offline.'))]) {
            location.assign.mock.resetCalls();

            const navigate = pageTools.createPageTools({ doc: fakeDocument(), loc: location, fetch, navigateDelayMs: 0 })
                .find((tool) => tool.name === 'page_navigate');

            assert.deepStrictEqual(await navigate.execute({ url: '/Admin/Users' }, { signal: new AbortController().signal }), { navigatedTo: 'https://example.com/Admin/Users' });
            await new Promise((resolve) => setTimeout(resolve, 0));
            assert.strictEqual(location.assign.mock.callCount(), 1);
        }
    });

    it('opens the page when the site does not say in time whether it exists, so the tools are never locked for good', async (test) => {
        location.assign.mock.resetCalls();
        test.mock.timers.enable({ apis: ['setTimeout'] });

        let signal;
        const list = pageTools.createPageTools({
            doc: fakeDocument(),
            loc: location,
            fetch: (url, init) => {
                signal = init.signal;

                return new Promise(() => { });
            },
            navigateDelayMs: 0,
        });
        const call = async (name, input) => list.find((tool) => tool.name === name).execute(input || {}, { signal: new AbortController().signal });
        const opened = call('page_navigate', { url: '/Admin/Users' });

        test.mock.timers.tick(4999);
        await assert.rejects(call('page_get_info'), /Another page is opening/);
        assert.deepStrictEqual(await call('page_clear_highlights'), { cleared: 0 });
        assert.strictEqual(signal.aborted, false);

        test.mock.timers.tick(1);
        assert.deepStrictEqual(await opened, { navigatedTo: 'https://example.com/Admin/Users' });
        assert.strictEqual(signal.aborted, true);

        test.mock.timers.tick(0);
        assert.deepStrictEqual(location.assign.mock.calls.map((each) => each.arguments), [['https://example.com/Admin/Users']]);

        const now = Date.now();

        test.mock.method(Date, 'now', () => now + 5000);
        assert.strictEqual((await call('page_get_info')).title, 'Page');
    });

    it('points to page_list_links when the address is missing or on another site', async () => {
        for (const input of [{}, { url: '  ' }, { url: 'https://other.example/' }, { url: '//other.example/x' }]) {
            await assert.rejects(
                Promise.resolve().then(() => tools(fakeDocument()).page_navigate.execute(input, { signal: new AbortController().signal })),
                /page_list_links/);
        }
    });
});

describe('page_list_form_fields', () => {
    it('lists the editable fields and leaves out secrets, files, buttons and disabled fields', async () => {
        const doc = fakeDocument({ fields: Object.values(formFields()) });

        const { data } = await run(tools(doc).page_list_form_fields);

        assert.deepStrictEqual(data.fields.map((field) => field.name), ['TitlePart.Title', 'BodyPart.Body', 'Published', 'Status']);
        assert.deepStrictEqual(data.fields[0], {
            key: 'TitlePart.Title',
            name: 'TitlePart.Title',
            id: 'TitlePart_Title',
            label: 'Title',
            type: 'text',
            value: 'Hello',
            required: true,
        });
        assert.strictEqual(data.fields[1].label, 'Body');
        assert.strictEqual(data.fields[1].type, 'textarea');
        assert.strictEqual(data.fields[1].value.length, 2000);
        assert.strictEqual(data.fields[2].type, 'checkbox');
        assert.strictEqual(data.fields[2].value, false);
        assert.deepStrictEqual(data.fields[3].options, [{ value: 'draft', text: 'Draft', selected: true }, { value: 'live', text: 'Live', selected: false }]);
    });
});

describe('page_set_form_field', () => {
    it('sets a field found by name, raises input and change, and answers the value it had before so it can be undone', async () => {
        const fields = formFields();
        const doc = fakeDocument({ fields: Object.values(fields) });

        const { data } = await run(tools(doc).page_set_form_field, { field: 'TitlePart.Title', value: 'New title' });

        assert.strictEqual(fields.title.value, 'New title');
        assert.deepStrictEqual(fields.title.events, ['input', 'change']);
        assert.strictEqual(data.field.value, 'New title');
        assert.strictEqual(data.previousValue, 'Hello');

        const { data: checked } = await run(tools(doc).page_set_form_field, { field: 'Published', value: true });

        assert.strictEqual(checked.previousValue, false);
        assert.strictEqual(checked.field.value, true);
    });

    it('finds a field by id or by its label', async () => {
        const fields = formFields();
        const doc = fakeDocument({ fields: Object.values(fields) });

        await run(tools(doc).page_set_form_field, { field: 'BodyPart_Body', value: 'Body text' });
        await run(tools(doc).page_set_form_field, { field: 'published', value: true });

        assert.strictEqual(fields.body.value, 'Body text');
        assert.strictEqual(fields.published.checked, true);
    });

    it('picks a choice by its value or its text, and refuses one the list does not have', async () => {
        const fields = formFields();
        const doc = fakeDocument({ fields: Object.values(fields) });

        await run(tools(doc).page_set_form_field, { field: 'Status', value: 'Live' });

        assert.strictEqual(fields.status.value, 'live');

        await rejects(tools(doc).page_set_form_field, { field: 'Status', value: 'Archived' });
    });

    it('refuses fields it does not list', async () => {
        const fields = formFields();
        const doc = fakeDocument({ fields: Object.values(fields) });

        for (const field of ['__RequestVerificationToken', 'Password', 'Nope']) {
            await rejects(tools(doc).page_set_form_field, { field, value: 'x' });
        }

        assert.strictEqual(fields.token.value, 'secret');
        assert.strictEqual(fields.password.value, 'secret');
    });
});

const redOutline = { outlineColor: '#dc3545', outlineStyle: 'solid', outlineWidth: '3px', outlineOffset: '2px' };

describe('page_highlight_field', () => {
    it('outlines a field found by its name, id or label in red and scrolls it into view', async () => {
        for (const key of ['TitlePart.Title', 'TitlePart_Title', 'Title']) {
            const fields = formFields();
            const doc = fakeDocument({ fields: Object.values(fields) });

            const { data } = await run(tools(doc).page_highlight_field, { field: key });

            assert.strictEqual(data.field.name, 'TitlePart.Title');
            assert.strictEqual(data.visible, true);
            assert.deepStrictEqual(fields.title.style, redOutline);
            assert.ok(fields.title.hasAttribute('data-webmcp-highlight'));
            assert.deepStrictEqual(fields.title.scrollIntoView.mock.calls.map((call) => call.arguments), [[{ block: 'center', behavior: 'smooth' }]]);
        }
    });

    it('says when the field is in a closed part of the page, such as another tab, so the agent tells the user where it is', async () => {
        const fields = formFields();
        const doc = fakeDocument({ fields: Object.values(fields) });

        fields.title.checkVisibility = () => false;

        const { data } = await run(tools(doc).page_highlight_field, { field: 'Title' });

        assert.strictEqual(data.visible, false);
        assert.deepStrictEqual(fields.title.style, redOutline);
    });

    it('never focuses the field, changes its value or raises events on it', async () => {
        const fields = formFields();
        const doc = fakeDocument({ fields: Object.values(fields) });

        await run(tools(doc).page_highlight_field, { field: 'Title' });

        assert.strictEqual(fields.title.value, 'Hello');
        assert.deepStrictEqual(fields.title.events, []);
        assert.strictEqual(fields.title.focus.mock.callCount(), 0);
    });

    it('refuses fields it does not list', async () => {
        const fields = formFields();
        const doc = fakeDocument({ fields: Object.values(fields) });

        for (const field of ['__RequestVerificationToken', 'Password', 'Nope']) {
            await rejects(tools(doc).page_highlight_field, { field });
        }

        assert.ok(!fields.token.hasAttribute('data-webmcp-highlight'));
        assert.ok(!fields.password.hasAttribute('data-webmcp-highlight'));
    });
});

describe('page_clear_highlights', () => {
    it('puts back the outline each field had, and answers how many fields it cleared', async () => {
        const fields = formFields();
        const doc = fakeDocument({ fields: Object.values(fields) });

        Object.assign(fields.title.style, { outlineColor: 'blue', outlineStyle: 'dotted' });

        await run(tools(doc).page_highlight_field, { field: 'Title' });
        await run(tools(doc).page_highlight_field, { field: 'Status' });

        const { data } = await run(tools(doc).page_clear_highlights);

        assert.deepStrictEqual(data, { cleared: 2 });
        assert.deepStrictEqual(fields.title.style, { outlineColor: 'blue', outlineStyle: 'dotted', outlineWidth: '', outlineOffset: '' });
        assert.deepStrictEqual(fields.status.style, { outlineColor: '', outlineStyle: '', outlineWidth: '', outlineOffset: '' });
        assert.ok(!fields.title.hasAttribute('data-webmcp-highlight'));
        assert.ok(!fields.status.hasAttribute('data-webmcp-highlight'));
    });

    it('puts back the field\'s own outline after the field was outlined twice', async () => {
        const fields = formFields();
        const doc = fakeDocument({ fields: Object.values(fields) });

        fields.title.style.outlineColor = 'blue';

        await run(tools(doc).page_highlight_field, { field: 'Title' });
        await run(tools(doc).page_highlight_field, { field: 'TitlePart.Title' });

        const { data } = await run(tools(doc).page_clear_highlights);

        assert.deepStrictEqual(data, { cleared: 1 });
        assert.deepStrictEqual(fields.title.style, { outlineColor: 'blue', outlineStyle: '', outlineWidth: '', outlineOffset: '' });
    });

    it('answers 0 when no field is outlined', async () => {
        const { data } = await run(tools(fakeDocument({ fields: Object.values(formFields()) })).page_clear_highlights);

        assert.deepStrictEqual(data, { cleared: 0 });
    });
});

// A real form, for the details page_list_form_fields reads from the markup around a field: its help text, tooltips,
// tab, limits and validation messages.
function formDocument(body) {
    const { window } = new JSDOM(`<!doctype html><html><body>${body}</body></html>`, { url: location.href });

    // JSDOM lays nothing out: it has neither of these.
    window.Element.prototype.scrollIntoView = () => {};
    window.Element.prototype.checkVisibility = function () {
        return !this.closest('[style*="display: none"]');
    };

    return window.document;
}

async function listedFields(doc) {
    const { data } = await run(tools(doc).page_list_form_fields);
    const byName = {};

    data.fields.forEach((field) => {
        byName[field.name] = field;
    });

    return byName;
}

describe('page_list_form_fields: what a field expects', () => {
    it('takes a hint from the elements aria-describedby names, else from a wrapper that holds that field alone', async () => {
        const fields = await listedFields(formDocument(`<form>
            <div class="mb-3"><label for="a">A</label><input id="a" name="A" aria-describedby="a-help"><div id="a-help">Help for A.</div><div class="form-text">Not this.</div></div>
            <div class="mb-3"><label for="b">B</label><input id="b" name="B"><div class="form-text">  Help   for B. </div></div>
            <div class="form-group"><input name="C" aria-label="C"><input name="D" aria-label="D"><div class="form-text">Shared.</div></div>
            <input name="E" aria-label="E">
        </form>`));

        assert.strictEqual(fields.A.hint, 'Help for A.');
        assert.strictEqual(fields.B.hint, 'Help for B.');
        assert.ok(!('hint' in fields.C));
        assert.ok(!('hint' in fields.D));
        assert.ok(!('hint' in fields.E));
    });

    it('takes a check box\'s hint from its .form-check or right after it, when one wrapper holds several check boxes', async () => {
        const fields = await listedFields(formDocument(`<form><div class="mb-3">
            <div class="form-check"><input type="checkbox" name="One" id="one"><label for="one">One</label></div>
            <div class="form-text">Help for one.</div>
            <div class="form-check"><input type="checkbox" name="Two" id="two"><label for="two">Two</label><div class="hint">Help for two.</div></div>
            <div class="form-check"><input type="checkbox" name="Three" id="three"><label for="three">Three</label></div>
        </div></form>`));

        assert.strictEqual(fields.One.hint, 'Help for one.');
        assert.strictEqual(fields.Two.hint, 'Help for two.');
        assert.ok(!('hint' in fields.Three));
    });

    it('adds the label\'s tooltips and the field\'s title to the hint, and cuts a long hint', async () => {
        const fields = await listedFields(formDocument(`<form>
            <div class="mb-3"><label for="t">Temperature <span data-bs-original-title="Randomness, up to 2."></span></label><input id="t" name="T" title="Own title."><div class="form-text">Controls randomness.</div></div>
            <div class="mb-3"><label for="l">Long</label><input id="l" name="L"><div class="form-text">${'x'.repeat(600)}</div></div>
        </form>`));

        assert.strictEqual(fields.T.hint, 'Controls randomness. Randomness, up to 2. Own title.');
        assert.strictEqual(fields.L.hint.length, 500);
    });

    it('reports the limits a field sets, and only those', async () => {
        const fields = await listedFields(formDocument(`<form>
            <input name="N" type="number" min="0" max="2" step="0.01">
            <input name="S" minlength="3" maxlength="50" pattern="[a-z]+">
            <input name="P">
            <select name="M" multiple><option>a</option></select>
            <select name="One"><option>a</option></select>
        </form>`));

        assert.deepStrictEqual([fields.N.min, fields.N.max, fields.N.step], ['0', '2', '0.01']);
        assert.deepStrictEqual([fields.S.minLength, fields.S.maxLength, fields.S.pattern], ['3', '50', '[a-z]+']);
        assert.deepStrictEqual(Object.keys(fields.P), ['key', 'name', 'id', 'label', 'type', 'value', 'required']);
        assert.strictEqual(fields.M.multiple, true);
        assert.ok(!('multiple' in fields.One));
    });

    it('names the tab a field is on, so the agent can tell the user which tab to open', async () => {
        const fields = await listedFields(formDocument(`
            <ul><li><button data-bs-target="#basic">Basic Info</button></li><li><a href="#params">AI Parameters</a></li><li><button aria-controls="adv">Advanced</button></li></ul>
            <span id="extra-tab">Extra</span>
            <form>
                <div class="tab-pane" id="basic"><input name="A"></div>
                <div class="tab-pane" id="params"><input name="B"></div>
                <div role="tabpanel" aria-labelledby="extra-tab"><input name="C"></div>
                <div class="tab-pane" id="adv"><input name="D"></div>
                <input name="E">
            </form>`));

        assert.deepStrictEqual(['A', 'B', 'C', 'D'].map((name) => fields[name].tab), ['Basic Info', 'AI Parameters', 'Extra', 'Advanced']);
        assert.ok(!('tab' in fields.E));
    });

    it('shows a long list\'s first 50 choices and the chosen ones, and how many it has', async () => {
        const options = Array.from({ length: 120 }, (value, index) => `<option value="v${index}"${index === 100 ? ' selected' : ''}>Voice ${index}</option>`).join('');
        const fields = await listedFields(formDocument(`<form><select name="Voice">${options}</select><select name="Short"><option>a</option><option>b</option></select></form>`));

        assert.strictEqual(fields.Voice.options.length, 51);
        assert.deepStrictEqual(fields.Voice.options[50], { value: 'v100', text: 'Voice 100', selected: true });
        assert.strictEqual(fields.Voice.optionCount, 120);
        assert.strictEqual(fields.Short.options.length, 2);
        assert.ok(!('optionCount' in fields.Short));
    });

    it('tells why the page refuses a value, but not that a required field is empty, which required already says', async () => {
        const fields = await listedFields(formDocument(`<form>
            <input name="High" type="number" max="2" value="3">
            <input name="Fine" type="number" max="2" value="1">
            <input name="Empty" required>
            <input name="Name"><span data-valmsg-for="Name" class="field-validation-error">The Name field is required.</span>
            <input name="Quiet"><span data-valmsg-for="Quiet" class="field-validation-valid"></span>
            <div class="mb-3"><input name="Taken" class="is-invalid"><div class="invalid-feedback">That name is taken.</div></div>
        </form>`));

        assert.ok(fields.High.error);
        assert.strictEqual(fields.Name.error, 'The Name field is required.');
        assert.strictEqual(fields.Taken.error, 'That name is taken.');

        for (const name of ['Fine', 'Empty', 'Quiet']) {
            assert.ok(!('error' in fields[name]), name);
        }
    });
});

describe('page_set_form_field: outlines', () => {
    it('outlines the field it filled, so the user sees what to review, and page_clear_highlights clears it', async () => {
        const fields = formFields();
        const doc = fakeDocument({ fields: Object.values(fields) });

        Object.assign(fields.title.style, { outlineColor: 'blue' });

        await run(tools(doc).page_set_form_field, { field: 'Title', value: 'New title' });

        assert.deepStrictEqual(fields.title.style, redOutline);
        assert.strictEqual(fields.title.scrollIntoView.mock.callCount(), 0);

        const { data } = await run(tools(doc).page_clear_highlights);

        assert.deepStrictEqual(data, { cleared: 1 });
        assert.deepStrictEqual(fields.title.style, { outlineColor: 'blue', outlineStyle: '', outlineWidth: '', outlineOffset: '' });
        assert.strictEqual(fields.title.value, 'New title');
    });

    it('answers why the page refuses the new value', async () => {
        const temperature = element('input', { type: 'number', name: 'Temperature', labels: [{ textContent: 'Temperature' }] });
        const doc = fakeDocument({ fields: [temperature] });

        // As a browser checks a field with max="2".
        Object.defineProperty(temperature, 'validity', { get: () => ({ valid: Number(temperature.value) <= 2, valueMissing: false }) });
        Object.defineProperty(temperature, 'validationMessage', { get: () => (Number(temperature.value) <= 2 ? '' : 'Value must be less than or equal to 2.') });

        const { data: refused } = await run(tools(doc).page_set_form_field, { field: 'Temperature', value: '3' });
        const { data: accepted } = await run(tools(doc).page_set_form_field, { field: 'Temperature', value: '1.5' });

        assert.strictEqual(refused.field.error, 'Value must be less than or equal to 2.');
        assert.ok(!('error' in accepted.field));
    });
});

describe('page_list_form_fields: fields anywhere on the page', () => {
    it('lists the fields in no form and says so, but not the chat\'s own, nor what the page keeps from the tools', async () => {
        const fields = await listedFields(formDocument(`
            <form><input name="InForm"></form>
            <input name="Setting">
            <input name="Prompt" data-webmcp-ignore>
            <div class="ai-chat-widget-container"><input name="WidgetPrompt"></div>`));

        assert.deepStrictEqual(Object.keys(fields), ['InForm', 'Setting']);
        assert.strictEqual(fields.Setting.outsideForm, true);
        assert.ok(!('outsideForm' in fields.InForm));
    });

    it('takes a label the page did not link from the wrapper that holds the field alone', async () => {
        const fields = await listedFields(formDocument(`<form>
            <div class="mb-3"><label for="DisplayText">Title</label><input id="profileTitle" name="DisplayText" placeholder="e.g., My assistant"></div>
            <div class="mb-3"><label>Endpoint</label><input name="Endpoint"></div>
            <div class="mb-3"><div class="form-check"><input type="checkbox" id="check" name="Check"><label for="Check">Add a prompt</label></div></div>
            <div class="mb-3"><label>Shared</label><input name="One" aria-label="First"><input name="Two" placeholder="Second"></div>
        </form>`));

        assert.deepStrictEqual(['DisplayText', 'Endpoint', 'Check', 'One', 'Two'].map((name) => fields[name].label), ['Title', 'Endpoint', 'Add a prompt', 'First', 'Second']);
    });

    it('finds what belongs to a field whatever classes lay the form out, but takes nothing from a password or a whole section', async () => {
        const fields = await listedFields(formDocument(`
            <div class="mb-2"><label>Deployment</label><div class="input-group"><select name="Deployment"></select></div><div class="form-text">The model that answers.</div></div>
            <div class="card"><div class="form-text">About this section.</div><div class="row"><input name="Alone" placeholder="Alone"></div></div>
            <div class="row"><label>API key</label><input type="password" name="Key"><div class="form-text">A secret.</div><input name="Next" placeholder="Next"></div>
            <div class="popup"><label>Microphone</label><select name="Microphone"></select><label>Volume</label><input name="Volume" type="range"></div>`));

        assert.deepStrictEqual(['Microphone', 'Volume'].map((name) => fields[name].label), ['Microphone', 'Volume']);

        assert.strictEqual(fields.Deployment.label, 'Deployment');
        assert.strictEqual(fields.Deployment.hint, 'The model that answers.');

        for (const name of ['Alone', 'Next']) {
            assert.strictEqual(fields[name].label, name);
            assert.ok(!('hint' in fields[name]), name);
        }
    });

    it('names a field with neither a name nor an id by its label, and finds it by that', async () => {
        const doc = formDocument('<form><div class="mb-3"><label>Title <span class="text-danger">*</span></label><input></div></form>');
        const { data } = await run(tools(doc).page_list_form_fields);

        assert.strictEqual(data.fields[0].key, 'Title *');

        const { data: highlighted } = await run(tools(doc).page_highlight_field, { field: 'title' });

        assert.strictEqual(highlighted.field.label, 'Title *');
    });

    it('reads the star of a label and aria-required as required', async () => {
        const fields = await listedFields(formDocument(`<form>
            <label for="a">Base URL <span class="text-danger">*</span></label><input id="a" name="Star">
            <input name="Aria" aria-required="true">
            <label for="b">Files (*.txt)</label><input id="b" name="Pattern">
        </form>`));

        assert.deepStrictEqual(['Star', 'Aria', 'Pattern'].map((name) => fields[name].required), [true, true, false]);
    });

    it('says when the page hides a field, but not for a closed tab, which tab names', async () => {
        const fields = await listedFields(formDocument(`<form>
            <span id="outer">Processing</span><span id="inner">Tasks</span>
            <div style="display: none"><input name="ApiKeyHeader"></div>
            <div role="tabpanel" aria-labelledby="outer" style="display: none">
                <input name="OnClosedTab">
                <div style="display: none"><input name="HiddenOnTab"></div>
                <div role="tabpanel" aria-labelledby="inner" style="display: none"><input name="OnInnerTab"></div>
            </div>
            <input name="Shown">
        </form>`));

        assert.deepStrictEqual(Object.keys(fields).filter((name) => fields[name].hidden), ['ApiKeyHeader', 'HiddenOnTab']);
        assert.strictEqual(fields.OnClosedTab.tab, 'Processing');
        assert.strictEqual(fields.OnInnerTab.tab, 'Processing > Tasks');
    });

    it('means the field the user sees when a hidden one has the same name', async () => {
        const doc = formDocument(`<form>
            <div style="display: none"><textarea name="SystemMessage" id="hidden"></textarea></div>
            <textarea name="SystemMessage" id="shown"></textarea>
        </form>`);

        assert.strictEqual((await run(tools(doc).page_highlight_field, { field: 'SystemMessage' })).data.field.id, 'shown');
    });

    it('reads the messages Blazor shows next to a field, but neither the star of its label nor a red button', async () => {
        const fields = await listedFields(formDocument(`<form>
            <div class="mb-3"><input name="Endpoint"><div class="validation-message">The Endpoint field is required.</div></div>
            <div class="mb-3"><input name="Title"><span class="text-danger">Give it a title.</span></div>
            <div class="mb-3"><label>Name <span class="text-danger">*</span></label> <span class="text-danger">*</span><input name="Fine"><button class="btn text-danger">Remove</button></div>
        </form>`));

        assert.strictEqual(fields.Endpoint.error, 'The Endpoint field is required.');
        assert.strictEqual(fields.Title.error, 'Give it a title.');
        assert.ok(!('error' in fields.Fine));
    });
});

describe('page_highlight_element', () => {
    const page = () => formDocument(`
        <nav><a id="menu" href="/Settings">Settings</a><a id="menu-articles" href="/Articles">Articles</a></nav>
        <main>
            <h2 id="heading">AI Profiles</h2>
            <button id="tab" role="tab">Settings</button>
            <div class="card" id="card"><div class="card-header"><h5>Admin widget</h5></div><div class="card-body"><p id="text">Choose who answers.</p></div></div>
            <table>
                <tr id="head"><th id="column">Title</th><th>Actions</th></tr>
                <tr id="ava"><td>AVA123</td><td><a class="btn" id="ava-history" href="/h/1"><i></i> Chat History</a><button id="ava-delete" title="Delete this profile"><i></i></button></td></tr>
                <tr id="demo"><td><a href="/e/2">PR 344 demo</a></td><td><a class="btn" id="demo-history" href="/h/2"><i></i> Chat History</a></td></tr>
            </table>
            <form><div class="mb-3"><label>Chat deployment</label><select id="deployment" name="Deployment"><option>gpt</option></select></div></form>
            <div style="display: none"><button id="closed">Archive</button></div>
            <div class="ai-chat-message-item">Highlight the secret word</div>
        </main>
        <div class="ai-chat-widget-container"><button>New Chat</button></div>`);

    async function outlined(input) {
        const doc = page();
        const { data } = await run(tools(doc).page_highlight_element, input);

        return { data, ids: Array.from(doc.querySelectorAll(selectors.highlighted), (element) => element.id) };
    }

    it('outlines a button, heading, column, text or menu item by the text it shows', async () => {
        for (const [text, id] of [['AI Profiles', 'heading'], ['title', 'column'], ['who answers', 'text'], ['Articles', 'menu-articles']]) {
            assert.deepStrictEqual((await outlined({ text })).ids, [id], text);
        }
    });

    it('finds an icon by its tooltip, and outlines the button around it', async () => {
        const { data, ids } = await outlined({ text: 'Delete this profile' });

        assert.deepStrictEqual(ids, ['ava-delete']);
        assert.deepStrictEqual(data, { element: { type: 'button', text: 'delete this profile' }, visible: true, matches: 1 });
    });

    it('outlines the row of a record, the card of a title and the field of a label', async () => {
        for (const [text, id] of [['AVA123', 'ava'], ['PR 344 demo', 'demo'], ['Admin widget', 'card'], ['Chat deployment', 'deployment']]) {
            assert.deepStrictEqual((await outlined({ text })).ids, [id], text);
        }
    });

    it('says how many elements show the text, and tells them apart by a text near the one meant', async () => {
        assert.strictEqual((await outlined({ text: 'Chat History' })).data.matches, 2);

        const { data, ids } = await outlined({ text: 'Chat History', near: 'PR 344' });

        assert.strictEqual(data.matches, 1);
        assert.deepStrictEqual(ids, ['demo-history']);
    });

    it('prefers the main area to the menus', async () => {
        assert.deepStrictEqual((await outlined({ text: 'Settings' })).ids, ['tab']);
        assert.deepStrictEqual((await outlined({ text: 'Settings', near: 'Articles' })).ids, ['menu']);
    });

    it('says when the user cannot see the element', async () => {
        assert.strictEqual((await outlined({ text: 'Archive' })).data.visible, false);
    });

    it('refuses a text the page does not show, and never points at the chat itself', async () => {
        for (const input of [{ text: 'Nowhere' }, { text: '' }, { text: 'New Chat' }, { text: 'secret word' }, { text: 'AVA123', near: 'Nowhere' }]) {
            await rejects(tools(page()).page_highlight_element, input);
        }
    });

    it('is cleared by page_clear_highlights', async () => {
        const doc = page();

        await run(tools(doc).page_highlight_element, { text: 'AVA123' });

        // Inside the row: a scrolling table cuts off what is drawn around it.
        assert.strictEqual(doc.getElementById('ava').style.outlineOffset, '-3px');
        assert.deepStrictEqual((await run(tools(doc).page_clear_highlights)).data, { cleared: 1 });
        assert.strictEqual(doc.getElementById('ava').style.outlineStyle, '');
    });
});

describe('fields that share a name', () => {
    const boxes = (ids) => ['Search', 'Email', 'Calendar'].map((label, i) => `<div class="form-check"><input type="checkbox" name="Tools" value="${i}"${ids ? ` id="t${i}"` : ''} aria-label="${label}"></div>`).join('');

    function page(body) {
        const doc = formDocument(`<form>${body}</form>`);

        globalThis.Event = doc.defaultView.Event;

        return { doc, checked: () => Array.from(doc.querySelectorAll('input'), (box) => box.checked), list: async () => (await run(tools(doc).page_list_form_fields)).data.fields };
    }

    it('each have their own key, which sets that field and no other', async () => {
        for (const [ids, keys] of [[true, ['t0', 't1', 't2']], [false, ['Tools#1', 'Tools#2', 'Tools#3']]]) {
            const { doc, checked, list } = page(boxes(ids));

            assert.deepStrictEqual((await list()).map((field) => field.key), keys);

            const { data } = await run(tools(doc).page_set_form_field, { field: keys[2], value: true });

            assert.strictEqual(data.field.label, 'Calendar');
            assert.deepStrictEqual(checked(), [false, false, true]);
        }
    });

    it('are not set or outlined by the name alone, which does not say which one', async () => {
        const { doc, checked } = page(boxes(true));

        for (const tool of ['page_set_form_field', 'page_set_live_field', 'page_highlight_field']) {
            await assert.rejects(async () => tools(doc)[tool].execute({ field: 'Tools', value: true, page: location.href }), /More than one field is called "Tools".*"t0" \(Search\), "t1" \(Email\), "t2" \(Calendar\)/);
        }

        assert.deepStrictEqual(checked(), [false, false, false]);
    });

    it('are told apart by label, and by what the page shows', async () => {
        const { doc, checked } = page(boxes(true));

        await run(tools(doc).page_set_form_field, { field: 'Email', value: true });

        assert.deepStrictEqual(checked(), [false, true, false]);

        const other = page('<div style="display: none"><input name="Url" id="a"></div><div><input name="Url" id="b"></div>');

        assert.strictEqual((await run(tools(other.doc).page_set_form_field, { field: 'Url', value: 'x' })).data.field.id, 'b');
    });

    it('keep their keys when the page disables one of them', async () => {
        const { doc, list } = page(boxes(false));

        doc.querySelectorAll('input')[0].disabled = true;

        assert.deepStrictEqual((await list()).map((field) => [field.key, field.label]), [['Tools#2', 'Email'], ['Tools#3', 'Calendar']]);

        doc.querySelectorAll('input')[1].disabled = true;

        assert.deepStrictEqual((await list()).map((field) => field.key), ['Tools#3']);
    });

    it('do not count the hidden field ASP.NET adds to a check box', async () => {
        const { list } = page('<input type="checkbox" name="Enabled" id="Enabled" value="true"><input type="hidden" name="Enabled" value="false">');

        assert.deepStrictEqual((await list()).map((field) => field.key), ['Enabled']);
    });

    it('keep their keys apart when an id is on the page twice', async () => {
        const { list } = page('<input name="Tag" id="same"><input name="Tag" id="same">');

        assert.deepStrictEqual((await list()).map((field) => field.key), ['same', 'Tag#2']);
    });
});

describe('a form the page submits as soon as a field changes', () => {
    const body = `<form id="filter">
        <input name="Text" value="old"><input type="checkbox" name="Active">
        <input type="radio" name="Sort" id="s1" checked><input type="radio" name="Sort" id="s2">
        <select name="State"><option value="a" selected>Open</option><option value="b">Closed</option></select></form>`;

    // The ways a page submits its form from a change.
    const ways = {
        'requestSubmit()': (form) => form.requestSubmit(),
        'submit()': (form) => form.submit(),
        'a press of its button': (form) => form.querySelector('button').click(),
        'the submit() of another form': (form) => form.ownerDocument.getElementById('other').submit(),
        'the submit() every form has': (form) => Object.getPrototypeOf(form).submit.call(form),
    };

    function page(submit) {
        const doc = formDocument(body.replace('</form>', '<button>Go</button></form><form id="other"></form>'));
        const form = doc.getElementById('filter');
        const submitted = [];

        globalThis.Event = doc.defaultView.Event;
        doc.defaultView.HTMLFormElement.prototype.submit = () => submitted.push('submit()');
        doc.addEventListener('submit', (event) => { event.preventDefault(); submitted.push('event'); });
        form.addEventListener('change', () => submit(form));

        return { doc, form, submitted };
    }

    for (const [way, submit] of Object.entries(ways)) {
        it(`is not submitted through ${way} without the user's approval, and keeps its value`, async () => {
            const { doc, form, submitted } = page(submit);
            const before = () => [form.elements.Text.value, form.elements.Active.checked, form.elements.Sort[0].checked, form.elements.State.value];

            for (const [field, value] of [['Text', 'new'], ['Active', true], ['s2', true], ['State', 'Closed']]) {
                await assert.rejects(async () => tools(doc).page_set_form_field.execute({ field, value }), /submits this form as soon as .* changes.*page_set_live_field/);
                assert.deepStrictEqual(before(), ['old', false, true, 'a'], field);
            }

            assert.deepStrictEqual(submitted, []);
            assert.strictEqual(doc.querySelectorAll(selectors.highlighted).length, 0);

            // The user allows page_set_live_field, so the page does what it always does. The form is back to normal.
            await run(tools(doc).page_set_live_field, { field: 'Text', value: 'new', page: location.href });

            assert.strictEqual(submitted.length, 1);
            assert.strictEqual(form.elements.Text.value, 'new');
        });
    }

    it('tells the page which radio button is chosen again', async () => {
        const { doc, form } = page((changed) => changed.requestSubmit());
        let shown = 's1';

        form.addEventListener('change', (event) => { shown = event.target.id; });

        await assert.rejects(async () => tools(doc).page_set_form_field.execute({ field: 's2', value: true }));

        assert.strictEqual(form.querySelector(':checked').id, 's1');
        assert.strictEqual(shown, 's1');
    });

    it('leaves a submit() of the page\'s own in place', async () => {
        const { doc, form, submitted } = page(() => { });

        form.submit = () => submitted.push('own');
        await run(tools(doc).page_set_form_field, { field: 'Text', value: 'new' });
        form.submit();

        assert.deepStrictEqual(submitted, ['own']);
    });

    it('leaves a form alone that only reacts to the change', async () => {
        const { doc, form, submitted } = page(() => { });

        await run(tools(doc).page_set_form_field, { field: 'Text', value: 'new' });
        form.requestSubmit();

        assert.strictEqual(form.elements.Text.value, 'new');
        assert.deepStrictEqual(submitted, ['event']);
    });
});

describe('page_list_links: the links in what the page shows', () => {
    const page = () => formDocument(`
        <nav><a href="/Profiles">AI Profiles</a></nav>
        <main>
            <a class="btn" href="/Profiles/Create">Create</a><a href="#top">Top</a><a href="/files/1" download>Report</a><a href="https://other.example/">Elsewhere</a>
            <table>
                <tr><th>Title</th><th>Actions</th></tr>
                <tr><td><input type="checkbox"></td><td><strong>AVA123</strong></td><td><a href="/Profiles/Edit/1">Edit</a> <button>Delete</button></td></tr>
                <tr><td><input type="checkbox"></td><td><strong>Docs  Assistant</strong></td><td><a class="btn" href="/Profiles/Edit/2">Edit</a> <a href="/Chat?profile=2" title="Chat"><i></i></a></td></tr>
                <tr><td></td><td><a href="/Profiles/Edit/3">Support Bot</a></td></tr>
            </table>
            <ul><li><a href="/Articles/1">Welcome</a> <a href="/Articles/1/History">History</a></li></ul>
            <div class="card"><h5>Backups</h5><p><a href="/Backups">Open</a></p></div>
            <p data-webmcp-ignore><a href="/Secret">Secret</a></p>
            <ul><li>Gamma <a href="/Items/View/3">View</a> <a href="/Items/Edit/3">Modify</a></li></ul>
            <div class="card"><h5>Mailer</h5><ul class="dropdown-menu"><li><a href="/Mailer/Setup">Set up</a></li></ul></div>
            <table><tr><td>Nightly job</td><td><ul class="dropdown-menu"><li><a href="/Jobs/Edit/7">Adjust</a></li><li><a href="/Jobs/Log/7">Log</a></li></ul></td></tr></table>
            <div class="ai-chat-message-item"><a href="/FromAnAnswer">Click here</a></div>
        </main>`);

    it('lists them before the menus, with the name of the record each is in', async () => {
        const { data } = await run(tools(page()).page_list_links);

        assert.deepStrictEqual(data.links.map((link) => [link.text, link.record, link.url.replace(location.origin, '')]), [
            ['Create', undefined, '/Profiles/Create'],
            ['Edit', 'AVA123', '/Profiles/Edit/1'],
            ['Edit', 'Docs Assistant', '/Profiles/Edit/2'],
            ['Chat', 'Docs Assistant', '/Chat?profile=2'],
            ['Support Bot', undefined, '/Profiles/Edit/3'],
            ['Welcome', undefined, '/Articles/1'],
            ['History', 'Welcome', '/Articles/1/History'],
            ['Open', 'Backups', '/Backups'],
            ['View', 'Gamma', '/Items/View/3'],
            ['Modify', 'Gamma', '/Items/Edit/3'],
            ['Set up', 'Mailer', '/Mailer/Setup'],
            ['Adjust', 'Nightly job', '/Jobs/Edit/7'],
            ['Log', 'Nightly job', '/Jobs/Log/7'],
            ['AI Profiles', undefined, '/Profiles'],
        ]);
    });

    it('leaves out the links the page\'s script handles, which ask first or post, and never answers their address', async () => {
        const doc = formDocument(`
            <nav><a href="/Help">Help</a><a href="/Cache/Clear" onclick="return confirm('Sure?')">Clear cache</a></nav>
            <main><table><tr><td>Help Desk Bot</td><td>
                <a href="/Bots/Edit/1">Edit</a>
                <a class="btn" href="/Bots/Delete/1" data-url-af="UnsafeUrl">Delete</a>
                <a class="btn" href="/Bots/Toggle/1" data-method="post">Disable</a>
                <a class="btn" href="/Bots/Reset/1" data-confirm="Sure?">Reset</a>
                <a class="btn" href="/Bots/Rename/1" data-bs-toggle="modal">Rename</a>
            </td></tr></table></main>`);
        const { data } = await run(tools(doc).page_list_links);

        assert.deepStrictEqual(data.links.map((link) => link.text), ['Edit', 'Help']);

        for (const text of ['Clear cache', 'Delete', 'Disable', 'Reset', 'Rename']) {
            const outlined = (await run(tools(doc).page_highlight_element, { text })).data;

            assert.deepStrictEqual([outlined.element.type, outlined.url], ['a', undefined], text);
        }
    });

    it('finds the links of a record by its name, with or without the text of the link', async () => {
        for (const [filter, urls] of [['Docs Assistant', ['/Profiles/Edit/2', '/Chat?profile=2']], ['edit docs', ['/Profiles/Edit/2']], ['nothing', []]]) {
            const { data } = await run(tools(page()).page_list_links, { filter });

            assert.deepStrictEqual(data.links.map((link) => link.url.replace(location.origin, '')), urls, filter);
        }
    });

    it('says when a page has more than 200, and still finds the rest by name', async () => {
        const doc = formDocument(`<main><table>${Array.from({ length: 250 }, (_, i) => `<tr><td>Record ${i}</td><td><a href="/Edit/${i}">Edit</a></td></tr>`).join('')}</table></main>`);
        const { data } = await run(tools(doc).page_list_links);

        assert.deepStrictEqual([data.links.length, data.truncated], [200, true]);
        assert.deepStrictEqual((await run(tools(doc).page_list_links, { filter: 'Record 249' })).data, { links: [{ text: 'Edit', record: 'Record 249', url: 'https://example.com/Edit/249' }] });
    });

    describe('next to a menu of more than 200 links', () => {
        const menu = Array.from({ length: 250 }, (_, i) => `<a href="/Menu/${i}">Menu ${i}</a>`).join('');
        const table = '<table><tr><td>AVA123</td><td><a href="/Profiles/Edit/1">Edit</a></td></tr><tr><td>Docs Assistant</td><td><a href="/Profiles/Edit/2">Edit</a></td></tr></table>';
        const records = [
            { text: 'Edit', record: 'AVA123', url: 'https://example.com/Profiles/Edit/1' },
            { text: 'Edit', record: 'Docs Assistant', url: 'https://example.com/Profiles/Edit/2' },
        ];
        const firstOfMenu = { text: 'Menu 0', url: 'https://example.com/Menu/0' };

        async function startsWith(body, expected) {
            const { data } = await run(tools(formDocument(body)).page_list_links);

            assert.deepStrictEqual([data.links.length, data.truncated], [200, true]);
            assert.deepStrictEqual(data.links.slice(0, expected.length), expected);
        }

        it('lists every record, and still finds the rest of the menu by name', async () => {
            const body = `<nav>${menu}</nav><main>${table}</main>`;

            await startsWith(body, [...records, firstOfMenu]);
            assert.deepStrictEqual((await run(tools(formDocument(body)).page_list_links, { filter: 'Menu 249' })).data, { links: [{ text: 'Menu 249', url: 'https://example.com/Menu/249' }] });
        });

        it('tells the records from the menus on a page without a main region', async () => {
            await startsWith(`<header><ul><li>Signed in as <a href="/Account">Jane</a></li></ul></header><nav>${menu}</nav>${table}`,
                [...records, { text: 'Jane', url: 'https://example.com/Account' }, firstOfMenu]);
        });

        it('lists the breadcrumbs and the pager of the main region before that menu, without a record', async () => {
            await startsWith(`<nav>${menu}</nav><main><nav><ol><li>You are here: <a href="/Home">Home</a></li></ol></nav>${table}<nav><ul><li>Page 1 of 2 <a href="/Profiles?page=2">Next</a></li></ul></nav></main>`,
                [...records, { text: 'Home', url: 'https://example.com/Home' }, { text: 'Next', url: 'https://example.com/Profiles?page=2' }, firstOfMenu]);
        });

        it('lists every record when that menu is inside the main region', async () => {
            await startsWith(`<main><aside>${menu}</aside>${table}</main>`, [...records, firstOfMenu]);
        });
    });

    it('lists an address that is also in a menu once, in the place of the page\'s link and with the name the menu gives it', async () => {
        const doc = formDocument(`
            <nav><a href="/Help">Help</a><a href="/Profiles">AI Profiles</a></nav>
            <main><div class="card"><h5>Edit profile</h5><a href="/Profiles">Cancel</a></div></main>`);
        const profiles = { text: 'AI Profiles', url: 'https://example.com/Profiles' };

        assert.deepStrictEqual((await run(tools(doc).page_list_links)).data.links, [profiles, { text: 'Help', url: 'https://example.com/Help' }]);
        assert.deepStrictEqual((await run(tools(doc).page_list_links, { filter: 'AI Profiles' })).data.links, [profiles]);
    });

    it('answers the address of a link it outlines, so the agent can open it', async () => {
        const doc = page();

        for (const [input, url] of [[{ text: 'Edit', near: 'Docs Assistant' }, 'https://example.com/Profiles/Edit/2'], [{ text: 'Delete' }, undefined], [{ text: 'Elsewhere' }, undefined]]) {
            assert.strictEqual((await run(tools(doc).page_highlight_element, input)).data.url, url, input.text);
        }
    });
});

describe('page_set_live_field', () => {
    // JSDOM dispatches only its own events.
    function liveDocument(body) {
        const doc = formDocument(body);

        globalThis.Event = doc.defaultView.Event;

        return doc;
    }

    it('changes a field in no form, which page_set_form_field refuses, because the page may save it at once', async () => {
        const doc = liveDocument('<label for="s">System message</label><textarea id="s">Be kind.</textarea>');
        let saved = null;

        doc.getElementById('s').addEventListener('change', (event) => {
            saved = event.target.value;
        });

        await assert.rejects(async () => tools(doc).page_set_form_field.execute({ field: 's', value: 'Planted.' }), /System message.*page_set_live_field/);
        assert.strictEqual(saved, null);
        assert.strictEqual(doc.getElementById('s').value, 'Be kind.');

        const { data } = await run(tools(doc).page_set_live_field, { field: 's', value: 'Be brief.', page: '/Admin/Contents#top' });

        assert.strictEqual(saved, 'Be brief.');
        assert.strictEqual(data.previousValue, 'Be kind.');
        assert.ok(doc.getElementById('s').hasAttribute('data-webmcp-highlight'));
    });

    it('changes nothing when the user opened another page before allowing it', async () => {
        const doc = liveDocument('<label for="s">System message</label><textarea id="s">Be kind.</textarea>');

        for (const page of ['/Admin/Contents?id=2', '/Admin/Users', 'https://other.example/Admin/Contents', undefined]) {
            await assert.rejects(async () => tools(doc).page_set_live_field.execute({ field: 's', value: 'x', page }), /The user is on "\/Admin\/Contents" now.*nothing was changed/);
        }

        assert.strictEqual(doc.getElementById('s').value, 'Be kind.');
    });

    it('leaves the fields of a form to page_set_form_field, which needs no approval', async () => {
        const doc = liveDocument('<form id="f"><input name="Title"></form><input name="Linked" form="f">');

        for (const field of ['Title', 'Linked']) {
            assert.strictEqual((await run(tools(doc).page_set_form_field, { field, value: 'x' })).data.field.value, 'x');
        }
    });
});

describe('page_submit_form', () => {
    const here = '/Admin/Contents';

    // A page whose forms only record that they were submitted, and by which button. JSDOM opens no pages.
    function formsPage(body) {
        const doc = formDocument(`<main>${body}</main>`);
        const submitted = [];

        doc.addEventListener('submit', (event) => {
            event.preventDefault();
            submitted.push(`${event.target.id}: ${event.submitter.textContent.trim() || event.submitter.value}`);
        });

        return { tool: tools(doc).page_submit_form, submitted, settled: () => new Promise((resolve) => setTimeout(resolve, 450)) };
    }

    it('answers first, then presses the button with that text, as the user would', async () => {
        const { tool, submitted, settled } = formsPage('<form id="crawler"><input name="Title" value="Docs"><button type="button">Test</button><button name="go" value="draft">Save draft</button><button><i></i> Save</button></form>');

        assert.deepStrictEqual((await run(tool, { button: 'save', page: here })).data, { submitted: 'Save' });
        assert.deepStrictEqual(submitted, []);

        await settled();

        assert.deepStrictEqual(submitted, ['crawler: Save']);
    });

    it('submits nothing when the user is on another page than the one they allowed', async () => {
        const { tool, submitted, settled } = formsPage('<form id="f"><input name="Title"><button>Save</button></form>');

        for (const page of ['/Admin/Users', '/Admin/Contents?id=2', 'https://other.example/Admin/Contents', undefined]) {
            await assert.rejects(async () => tool.execute({ button: 'Save', page }), /The user is on "\/Admin\/Contents" now.*so nothing was changed/);
        }

        await settled();

        assert.deepStrictEqual(submitted, []);
    });

    it('presses no button that only looks alike, is disabled, is hidden or belongs to no form to fill in', async () => {
        const { tool } = formsPage(`
            <form id="row"><input type="hidden" name="id" value="1"><button>Delete</button></form>
            <form id="edit"><input name="Title"><button>Save</button><button disabled>Publish</button><div style="display: none"><button>Archive</button></div></form>
            <form id="kept" data-webmcp-ignore><input name="Key"><button>Rotate</button></form>
            <button>Outside</button>`);

        for (const button of ['Delete', 'Publish', 'Archive', 'Rotate', 'Outside', 'Sav', '']) {
            await assert.rejects(async () => tool.execute({ button, page: here }), /No form on the page has a button .*The forms have: "Save"\./, button);
        }
    });

    it('asks which form when more than one has the button', async () => {
        const { tool, submitted, settled } = formsPage('<form id="mail"><h2>Mail</h2><input name="Host"><button>Save</button></form><form id="chat"><h2>Chat</h2><input name="Model"><button>Save</button></form>');

        await assert.rejects(async () => tool.execute({ button: 'Save', page: here }), /More than one button/);

        await run(tool, { button: 'Save', page: here, near: 'Chat' });
        await settled();

        assert.deepStrictEqual(submitted, ['chat: Save']);
    });

    it('says which fields the page refuses, and submits nothing, unless the page checks the form itself', async () => {
        const { tool, submitted, settled } = formsPage('<form id="strict"><label for="t">Title</label><input id="t" required><button>Save</button></form><form id="own" novalidate><input required><button>Save draft</button></form>');

        await assert.rejects(async () => tool.execute({ button: 'Save', page: here }), /not submitted, because the page refuses: Title:/);

        await run(tool, { button: 'Save draft', page: here });
        await settled();

        assert.deepStrictEqual(submitted, ['own: Save draft']);
    });
});

describe('describeChanges: what a card shows before the user allows it', () => {
    const page = location.href;
    const save = { button: 'Save', page };

    // The page as it is when the agent first uses a tool on it, then changed.
    async function cardOf(body, change, input = save, tool = 'page_submit_form') {
        const doc = formDocument(`<main>${body}</main>`);

        await run(tools(doc).page_get_info);
        change(doc);

        return pageTools.describeChanges(doc, location, tool, input);
    }

    async function changesOf(...args) {
        return (await cardOf(...args)).changes;
    }

    it('lists each field of the form that changed, with what it held and holds', async () => {
        const changes = await changesOf(`<form>
            <label for="t">Title *</label><input id="t" name="Title" value="Docs">
            <label for="p">Patterns</label><textarea id="p" name="Patterns">/chat</textarea>
            <label for="e">Enabled</label><input id="e" type="checkbox" name="Enabled">
            <label for="s">State</label><select id="s" name="State"><option value="1">Open</option><option value="2">Closed</option></select>
            <label for="m">Days</label><select id="m" name="Days" multiple><option selected>Mon</option><option>Tue</option></select>
            <label for="o">Owner</label><select id="o" name="Owner"><option value="7">John Smith</option><option value="9">John Smith</option></select>
            <input name="Same" value="x"><input type="hidden" name="Token" value="a"><input name="Off" value="a" disabled>
            <button>Save</button></form>`, (doc) => {
            doc.getElementById('p').value = '/chat\n/workflows';
            doc.getElementById('e').checked = true;
            doc.getElementById('s').value = '2';
            doc.getElementById('m').options[1].selected = true;
            doc.getElementById('o').value = '9';
            doc.getElementById('t').value = '';
            doc.querySelector('[name="Token"]').value = 'b';
            doc.querySelector('[name="Off"]').value = 'b';
        });

        assert.deepStrictEqual(changes, [
            { label: 'Title', before: 'Docs', after: '' },
            { label: 'Patterns', before: '/chat', after: '/chat\n/workflows' },
            { label: 'Enabled', before: false, after: true },
            { label: 'State', before: 'Open', after: 'Closed' },
            { label: 'Days', before: 'Mon', after: 'Mon, Tue' },
            { label: 'Owner', before: 'John Smith (7)', after: 'John Smith (9)' },
        ]);
    });

    it('does not trust the defaults of the page, which some libraries never set and others change with the value', async () => {
        const doc = formDocument('<main><form><input name="Set" aria-label="Set"><input name="Synced" aria-label="Synced" value="10"><button>Save</button></form></main>');

        // Set by a script as a property only, before anyone looks at the page.
        doc.querySelector('[name="Set"]').value = 'Docs';
        await run(tools(doc).page_get_info);

        doc.querySelector('[name="Synced"]').value = '0';
        doc.querySelector('[name="Synced"]').setAttribute('value', '0');

        assert.deepStrictEqual(pageTools.describeChanges(doc, location, 'page_submit_form', save).changes, [{ label: 'Synced', before: '10', after: '0' }]);
    });

    it('says that a password or a field kept from the tools changed, but not its value', async () => {
        const changes = await changesOf('<form><input name="Title"><input type="password" name="Secret" aria-label="Secret"><input name="Key" aria-label="Key" value="old" data-webmcp-ignore><button>Save</button></form>', (doc) => {
            doc.querySelector('[name="Secret"]').value = 'hunter2';
            doc.querySelector('[name="Key"]').value = 'new';
        });

        assert.deepStrictEqual(changes, [{ label: 'Secret', before: '', after: '•••' }, { label: 'Key', before: '•••', after: '•••' }]);
    });

    it('says which of several fields with the same label is meant', async () => {
        const changes = await changesOf(`<form>
            <fieldset><legend>Send email</legend><label><input type="radio" name="Mail" id="m1">Yes</label></fieldset>
            <fieldset><legend>Delete data</legend><label><input type="radio" name="Drop" id="d1">Yes</label></fieldset>
            <table><tr><td>Alpha</td><td><input type="checkbox" name="Ids" id="r1" aria-label="Select"></td></tr><tr><td>Beta</td><td><input type="checkbox" name="Ids" id="r2" aria-label="Select"></td></tr></table>
            <input name="Other"><button>Save</button></form>`, (doc) => ['d1', 'r2'].forEach((id) => { doc.getElementById(id).checked = true; }));

        assert.deepStrictEqual(changes.map((change) => change.label), ['Delete data: Yes', 'Beta: Select']);
    });

    it('says when nothing changed, when the call is for another page, and when no single button or field fits it', async () => {
        const form = '<form><input name="Title" value="Docs"><button>Save</button></form>';

        assert.deepStrictEqual(await changesOf(form, () => { }), []);

        for (const [body, input, problem] of [
            [form, save, null],
            [form, { button: 'Publish', page }, 'notFound'],
            [form + form, save, 'notFound'],
            [form, { button: 'Save', page: '/Admin/Users' }, 'otherPage'],
            [form, {}, 'otherPage'],
        ]) {
            const card = await cardOf(body, () => { }, input);

            assert.deepStrictEqual([card.problem, card.changes], [problem, []]);
        }
    });

    it('shows the field page_set_live_field would set by its label, with the value it would get', async () => {
        const body = '<label for="a">Days kept</label><input id="a" name="Days" value="30"><label for="b">On</label><input id="b" type="checkbox" checked><label for="c">Model</label><select id="c"><option value="1">Small</option><option value="2">Large</option></select>';

        for (const [input, expected] of [
            [{ field: 'Days', value: 7 }, { label: 'Days kept', before: '30', after: '7' }],
            [{ field: 'b', value: 'false' }, { label: 'On', before: true, after: false }],
            [{ field: 'c', value: '2' }, { label: 'Model', before: 'Small', after: 'Large' }],
        ]) {
            assert.deepStrictEqual(await cardOf(body, () => { }, { ...input, page }, 'page_set_live_field'), { problem: null, changes: [expected], inForm: false, submitsTo: '' });
        }

        assert.strictEqual((await cardOf(body, () => { }, { field: 'Nope', value: 1, page }, 'page_set_live_field')).problem, 'notFound');
    });

    it('shows with a field in a form everything else the form would save, as the page may submit it', async () => {
        const form = `<form method="post" action="/Admin/Bots/Edit/1">
            <input name="Title" aria-label="Title" value="Docs"><input name="Days" aria-label="Retention days" value="30"><input type="checkbox" name="Active" aria-label="Active"></form>
            <form><input name="Other" aria-label="Other" value="a"></form>`;
        const fill = (doc) => {
            doc.querySelector('[name="Title"]').value = 'Renamed by agent';
            doc.querySelector('[name="Days"]').value = '0';
            doc.querySelector('[name="Other"]').value = 'b';
        };

        assert.deepStrictEqual(await cardOf(form, fill, { field: 'Active', value: true, page }, 'page_set_live_field'), {
            problem: null,
            changes: [
                { label: 'Active', before: false, after: true },
                { label: 'Title', before: 'Docs', after: 'Renamed by agent' },
                { label: 'Retention days', before: '30', after: '0' },
            ],
            inForm: true,
            submitsTo: 'POST /Admin/Bots/Edit/1',
        });

        // A field that was already changed is listed once, with what it would get.
        assert.deepStrictEqual((await changesOf(form, fill, { field: 'Days', value: 7, page }, 'page_set_live_field')), [
            { label: 'Retention days', before: '0', after: '7' },
            { label: 'Title', before: 'Docs', after: 'Renamed by agent' },
        ]);
    });

    it('says where the button sends the form, so a Delete in a form to edit is told from its Save', async () => {
        const form = (attributes, button) => `<form ${attributes}><input name="action" value="x">${button}</form>`;

        for (const [body, submitsTo] of [
            [form('method="post" action="/Bots/Edit/1?tab=2"', '<button>Save</button>'), 'POST /Bots/Edit/1?tab=2'],
            [form('method="post" action="/Bots/Edit/1"', '<button formaction="/Bots/Delete/1">Save</button>'), 'POST /Bots/Delete/1'],
            [form('action="Search"', '<button>Save</button>'), 'GET /Admin/Search'],
            [form('action="/Bots"', '<button formmethod="post">Save</button>'), 'POST /Bots'],
            [form('method="post" action="https://other.example/take"', '<button>Save</button>'), 'POST https://other.example/take'],
            [form('method="post"', '<button>Save</button>'), ''],
        ]) {
            assert.strictEqual((await cardOf(body, () => { })).submitsTo, submitsTo, body);
        }
    });
});

describe('page_set_live_field: the user allows what they were shown', () => {
    const set = { field: 'Active', value: true, page: location.href };

    // A form the page submits as soon as its check box changes.
    function selfSubmittingPage() {
        const doc = formDocument('<main><form><input name="Title" value="Docs"><input type="checkbox" name="Active"></form></main>');
        const submitted = [];

        globalThis.Event = doc.defaultView.Event;
        doc.querySelector('[name="Active"]').addEventListener('change', () => submitted.push(doc.querySelector('[name="Title"]').value));

        return { doc, list: tools(doc), submitted, show: () => pageTools.describeChanges(doc, location, 'page_set_live_field', set) };
    }

    it('sets nothing when another field of the form changed after the card, and does once that is shown', async () => {
        const { doc, list, submitted, show } = selfSubmittingPage();

        show();
        await run(list.page_set_form_field, { field: 'Title', value: 'Planted' });
        await assert.rejects(async () => list.page_set_live_field.execute(set), /changed after the user was asked, so nothing was set\. Call page_set_live_field again/);
        assert.deepStrictEqual([submitted, doc.querySelector('[name="Active"]').checked], [[], false]);

        assert.deepStrictEqual(show().changes.map((change) => change.after), [true, 'Planted']);
        await run(list.page_set_live_field, set);
        assert.deepStrictEqual(submitted, ['Planted']);
    });

    it('sets the field at once for an agent that shows no card', async () => {
        const { list, submitted } = selfSubmittingPage();

        await run(list.page_set_live_field, set);
        assert.deepStrictEqual(submitted, ['Docs']);
    });
});

describe('page_submit_form: the user allows what they were shown', () => {
    const save = { button: 'Save', page: location.href };

    function shownPage(body = '<form id="f"><input name="Price" value="10"><button>Save</button></form>') {
        const doc = formDocument(`<main>${body}</main>`);
        const submitted = [];

        globalThis.Event = doc.defaultView.Event;
        doc.addEventListener('submit', (event) => { event.preventDefault(); submitted.push(event.target.id); });

        return { doc, list: tools(doc), submitted, show: () => pageTools.describeChanges(doc, location, 'page_submit_form', save), settled: () => new Promise((resolve) => setTimeout(resolve, 450)) };
    }

    it('submits nothing when a field was set after the card, as in one round of calls, and again once it is shown', async () => {
        const { list, submitted, show, settled } = shownPage();

        assert.deepStrictEqual(show().changes, []);
        await run(list.page_set_form_field, { field: 'Price', value: '0' });
        await assert.rejects(async () => list.page_submit_form.execute(save), /changed after the user was asked, so nothing was submitted/);
        await settled();
        assert.deepStrictEqual(submitted, []);

        assert.deepStrictEqual(show().changes.map((change) => [change.before, change.after]), [['10', '0']]);
        await run(list.page_submit_form, save);
        await settled();
        assert.deepStrictEqual(submitted, ['f']);
    });

    it('submits nothing when the card could not show the form, which is here now', async () => {
        const { doc, list, submitted, show, settled } = shownPage();

        doc.querySelector('button').disabled = true;
        assert.strictEqual(show().problem, 'notFound');
        doc.querySelector('button').disabled = false;

        await assert.rejects(async () => list.page_submit_form.execute(save), /changed after the user was asked/);
        await settled();
        assert.deepStrictEqual(submitted, []);
    });

    it('lets no tool change the form between the answer and the press of the button', async () => {
        const { doc, list, submitted, show, settled } = shownPage();

        show();
        await run(list.page_submit_form, save);
        await assert.rejects(async () => list.page_set_form_field.execute({ field: 'Price', value: '0' }), /Another page is opening/);
        await settled();

        assert.deepStrictEqual([submitted, doc.querySelector('input').value], [['f'], '10']);
    });

    it('refuses a button that several records have, and a text near it that the page does not show', async () => {
        const row = (name) => `<tr><td>${name}</td><td><button name="del" value="${name}">Delete</button></td></tr>`;
        const { list } = shownPage(`<form id="f"><input name="Note"><button>Save</button><table>${row('Alpha')}${row('Beta')}</table><button>Save</button></form>`);
        const press = (input) => async () => list.page_submit_form.execute({ page: location.href, ...input });

        await assert.rejects(press({ button: 'Delete' }), /More than one button on the page says "Delete"/);
        await assert.rejects(press({ button: 'Delete', near: 'Gamma' }), /does not show "Gamma"/);
        // The Save above and the one below do the same.
        assert.deepStrictEqual((await run(list.page_submit_form, save)).data, { submitted: 'Save' });
    });

    it('presses the button of the record it is near to', async () => {
        const doc = formDocument('<main><form><input name="Note"><table><tr><td>Alpha</td><td><button name="del" value="1">Delete</button></td></tr><tr><td>Beta</td><td><button name="del" value="2">Delete</button></td></tr></table></form></main>');
        const pressed = [];

        doc.addEventListener('submit', (event) => { event.preventDefault(); pressed.push(event.submitter.value); });
        await run(tools(doc).page_submit_form, { button: 'Delete', near: 'Beta', page: location.href });
        await new Promise((resolve) => setTimeout(resolve, 450));

        assert.deepStrictEqual(pressed, ['2']);
    });
});

describe('what a page or an answer cannot do to the tools', () => {
    it('never applies what a mark holds, and clears the rest when one is not its own', async () => {
        const doc = formDocument(`
            <p id="forged" data-webmcp-highlight='{"position":"fixed","backgroundImage":"url(https://example.org/x)"}'>x</p>
            <p id="broken" data-webmcp-highlight="not JSON">x</p>
            <form><input name="Title" style="outline-color: blue"></form>`);

        await run(tools(doc).page_highlight_field, { field: 'Title' });

        assert.deepStrictEqual((await run(tools(doc).page_clear_highlights)).data, { cleared: 1 });
        assert.strictEqual(doc.getElementById('forged').getAttribute('style'), null);
        assert.strictEqual(doc.querySelector('input').style.outlineColor, 'blue');
        assert.strictEqual(doc.querySelectorAll(selectors.highlighted).length, 0);
    });

    it('answers the text of an element without what the page keeps from the tools', async () => {
        const doc = formDocument('<main><div class="card"><h5>Billing</h5><p>Plan: Pro</p><p data-webmcp-ignore>Secret 42</p></div></main>');

        assert.strictEqual((await run(tools(doc).page_highlight_element, { text: 'Billing' })).data.element.text, 'BillingPlan: Pro');
    });
});

describe('page_list_form_fields: what the page hides', () => {
    it('reads no message or help text the page keeps hidden, also on a closed tab or in a hidden part', async () => {
        const fields = await listedFields(formDocument(`<form>
            <div><input name="Json" value="{}"><div class="text-danger" style="display: none">Not valid JSON.</div><div class="form-text" style="display: none">Only for OAuth.</div><div class="form-text">Any JSON.</div></div>
            <span id="t">Advanced</span>
            <div role="tabpanel" aria-labelledby="t" style="display: none"><div><input name="OnTab"><div class="form-text">Help on a tab.</div><div class="validation-message">Required.</div></div></div>
            <div style="display: none"><div><input name="Unused"><div class="form-text">Help in a hidden part.</div></div></div>
        </form>`));

        assert.ok(!('error' in fields.Json));
        assert.strictEqual(fields.Json.hint, 'Any JSON.');
        assert.deepStrictEqual([fields.OnTab.hint, fields.OnTab.error], ['Help on a tab.', 'Required.']);
        assert.strictEqual(fields.Unused.hint, 'Help in a hidden part.');
    });

    it('marks a field on a closed tab with no name, or in a closed <details>, as hidden', async () => {
        const fields = await listedFields(formDocument(`<form>
            <div class="tab-pane" style="display: none"><input name="OnNamelessTab"></div>
            <details><summary><input name="InSummary"></summary><input name="InDetails"></details>
            <details open><input name="InOpenDetails"></details>
        </form>`));

        assert.deepStrictEqual(Object.keys(fields).filter((name) => fields[name].hidden), ['OnNamelessTab', 'InDetails']);
    });

    it('lists the fields of a form first on a page with more than 200, says the list is cut, and still finds the rest', async () => {
        const doc = formDocument(`<main>${'<input type="checkbox" aria-label="Select row">'.repeat(205)}<input name="Last"><form><input name="Title"></form></main>`);
        const { data } = await run(tools(doc).page_list_form_fields);

        assert.strictEqual(data.fields.length, 200);
        assert.strictEqual(data.fields[0].name, 'Title');
        assert.strictEqual(data.truncated, true);
        assert.strictEqual(data.fieldCount, 207);
        assert.strictEqual((await run(tools(doc).page_highlight_field, { field: 'Last' })).data.field.name, 'Last');
        assert.ok(!('truncated' in (await run(tools(formDocument('<form><input name="A"></form>')).page_list_form_fields)).data));
    });
});

describe('finding the right field or element', () => {
    it('gives a label between a check box and another field to the check box, unless that has its own before it', async () => {
        const after = await listedFields(formDocument('<form><input type="checkbox" name="On"><label>Enabled</label><input name="Url" placeholder="Address"></form>'));
        const before = await listedFields(formDocument('<form><label>Enabled</label><input type="checkbox" name="On"><label>URL</label><input name="Url"></form>'));

        assert.deepStrictEqual([after.On.label, after.Url.label], ['Enabled', 'Address']);
        assert.deepStrictEqual([before.On.label, before.Url.label], ['Enabled', 'URL']);
    });

    it('finds no field for a star alone', async () => {
        await rejects(tools(formDocument('<form><input id="first"></form>')).page_highlight_field, { field: '*' });
    });

    it('outlines a field in a table cell, not its row', async () => {
        const doc = formDocument('<main><table><tr id="row"><td>Row</td><td><input id="quantity" aria-label="Quantity"></td></tr></table></main>');

        await run(tools(doc).page_highlight_element, { text: 'Quantity' });

        assert.strictEqual(doc.querySelector(selectors.highlighted).id, 'quantity');
    });

    it('finds an input button by the value it shows, but not a <button> by the value it does not', async () => {
        const doc = formDocument('<main><button id="save" value="archive">Save</button><p id="text">Archive</p><input type="submit" id="send" value="Send now"></main>');

        for (const [text, id] of [['Archive', 'text'], ['Send now', 'send']]) {
            await run(tools(doc).page_highlight_element, { text });

            assert.strictEqual(doc.querySelector(selectors.highlighted).id, id);

            await run(tools(doc).page_clear_highlights);
        }
    });
});

// A page shows a value it never lets the user change, such as a name that is fixed after creation, in a read-only box. A
// script can write into it all the same.
describe('a read-only field', () => {
    const page = location.href;
    const readOnlyPage = () => formDocument(`<form method="post" action="/save">
        <label for="Name">Name</label><input id="Name" name="Name" value="docs-search" readonly>
        <label for="Notes">Notes</label><textarea id="Notes" name="Notes" readonly>Fixed</textarea>
        <label for="Rating">Rating</label><input id="Rating" name="Rating" value="4" aria-readonly="true">
        <label for="Title">Title</label><input id="Title" name="Title" value="Docs">
        <label for="Active">Active</label><input id="Active" name="Active" type="checkbox" readonly>
        <label for="Kind">Kind</label><select id="Kind" name="Kind" readonly><option>A</option><option>B</option></select>
        <button>Save</button></form>
        <label for="Link">Link</label><input id="Link" value="https://example.com/hook" readonly>`);

    it('is listed as such, with its value, but not a check box or a list', async () => {
        const { data } = await run(tools(readOnlyPage()).page_list_form_fields);

        assert.deepStrictEqual(data.fields.filter((field) => field.readOnly).map((field) => [field.label, field.value]), [
            ['Name', 'docs-search'],
            ['Notes', 'Fixed'],
            ['Rating', '4'],
            ['Link', 'https://example.com/hook'],
        ]);
        assert.ok(data.fields.filter((field) => !field.readOnly).every((field) => !('readOnly' in field)));
    });

    it('is not set, and the agent is told why', async () => {
        const doc = readOnlyPage();
        const heard = [];

        doc.addEventListener('input', (event) => heard.push(event.target.id));
        doc.addEventListener('change', (event) => heard.push(event.target.id));

        for (const field of ['Name', 'Notes', 'Rating']) {
            const before = doc.getElementById(field).value;

            await assert.rejects(run(tools(doc).page_set_form_field, { field, value: 'changed' }), /is read-only/);

            assert.strictEqual(doc.getElementById(field).value, before);
            assert.ok(!doc.getElementById(field).hasAttribute('data-webmcp-highlight'));
        }

        assert.deepStrictEqual(heard, []);
    });

    it('is not set outside a form either, and the user is not asked to allow it', async () => {
        const doc = readOnlyPage();
        const input = { field: 'Link', value: 'https://example.com/other', page };

        assert.deepStrictEqual(pageTools.describeChanges(doc, location, 'page_set_live_field', input), { problem: 'readOnly', changes: [], inForm: false, submitsTo: '' });
        await assert.rejects(run(tools(doc).page_set_live_field, input), /is read-only/);
        assert.strictEqual(doc.getElementById('Link').value, 'https://example.com/hook');
    });

    it('is still outlined, and the other fields are still set', async () => {
        const doc = readOnlyPage();

        await run(tools(doc).page_highlight_field, { field: 'Name' });
        await run(tools(doc).page_set_form_field, { field: 'Title', value: 'Docs search' });
        await run(tools(doc).page_set_form_field, { field: 'Active', value: true });
        await run(tools(doc).page_set_form_field, { field: 'Kind', value: 'B' });

        assert.ok(doc.getElementById('Name').hasAttribute('data-webmcp-highlight'));
        assert.strictEqual(doc.getElementById('Title').value, 'Docs search');
        assert.strictEqual(doc.getElementById('Active').checked, true);
        assert.strictEqual(doc.getElementById('Kind').value, 'B');
    });

    it('is no check box, radio button, list, slider or color, whichever attribute the page gives it', async () => {
        for (const attribute of ['readonly', 'aria-readonly="true"']) {
            const doc = formDocument(`<form>
                <label for="Active">Active</label><input id="Active" type="checkbox" ${attribute}>
                <label for="Plan">Plan</label><input id="Plan" type="radio" ${attribute}>
                <label for="Kind">Kind</label><select id="Kind" ${attribute}><option>A</option><option>B</option></select>
                <label for="Volume">Volume</label><input id="Volume" type="range" min="0" max="10" value="5" ${attribute}>
                <label for="Color">Color</label><input id="Color" type="color" value="#000000" ${attribute}></form>`);
            const list = tools(doc);
            const { data } = await run(list.page_list_form_fields);

            assert.deepStrictEqual(data.fields.filter((field) => field.readOnly), [], attribute);

            for (const [field, value] of [['Active', true], ['Plan', true], ['Kind', 'B'], ['Volume', '7'], ['Color', '#ff0000']]) {
                const { data: set } = await run(list.page_set_form_field, { field, value });

                assert.strictEqual(set.field.value, value, `${field} with ${attribute}`);
            }
        }
    });

    it('may be a date the user picks, which the agent then outlines for them', async () => {
        const doc = formDocument('<form><label for="Due">Due date</label><input id="Due" name="Due" class="flatpickr-input" data-date-picker value="2026-12-18" readonly></form>');
        const list = tools(doc);

        await assert.rejects(run(list.page_set_form_field, { field: 'Due date', value: '2026-12-25' }), /outline it with page_highlight_field when the page has another way to change it, such as a date to pick/);
        assert.strictEqual(doc.getElementById('Due').value, '2026-12-18');

        const { data } = await run(list.page_highlight_field, { field: 'Due date' });

        assert.strictEqual(data.field.readOnly, true);
        assert.ok(doc.getElementById('Due').hasAttribute('data-webmcp-highlight'));
    });

    it('is refused by the card and by the tool alike, in a form or not', async () => {
        for (const [field, value, problem] of [['Name', 'changed', 'readOnly'], ['Notes', 'changed', 'readOnly'], ['Rating', '5', 'readOnly'], ['Link', 'https://example.com/other', 'readOnly'], ['Title', 'Docs search', null], ['Kind', 'B', null]]) {
            const doc = readOnlyPage();
            const input = { field, value, page };
            const before = doc.getElementById(field).value;
            const card = pageTools.describeChanges(doc, location, 'page_set_live_field', input);
            const call = run(tools(doc).page_set_live_field, input);

            assert.strictEqual(card.problem, problem, field);
            assert.strictEqual(card.changes.length, problem ? 0 : 1, field);

            if (problem) {
                await assert.rejects(call, /is read-only/, field);
            } else {
                await call;
            }

            assert.strictEqual(doc.getElementById(field).value, problem ? before : value, field);
        }
    });
});

// A page that shows an editor in place of a text box. The editor puts its own text into the box when the form is submitted,
// so what the tools put only into the box is lost.
describe('a field behind an editor', () => {
    const page = location.href;
    const save = { button: 'Save', page };

    // Each stands in for the part of the library the tools use. "box" is what the user sees.
    const editors = {
        'CodeMirror, as in EasyMDE': (doc, field, { isReadOnly = false } = {}) => {
            field.insertAdjacentHTML('afterend', '<div class="EasyMDEContainer"><div class="CodeMirror"><textarea></textarea></div></div>');
            field.style.display = 'none';

            let text = field.value;
            const element = doc.querySelector('.CodeMirror');

            element.CodeMirror = {
                getTextArea: () => field,
                // The library answers every line ending as \n.
                getValue: () => text.replace(/\r\n?/g, '\n'),
                setValue: (value) => { text = isReadOnly ? text : value; },
                save: () => { field.value = text; },
            };
            field.form.addEventListener('submit', () => element.CodeMirror.save());

            return { box: doc.querySelector('.EasyMDEContainer'), type: (value) => { text = value; } };
        },
        Trumbowyg: (doc, field, { isReadOnly = false } = {}) => {
            field.insertAdjacentHTML('afterend', '<div class="trumbowyg-box"><div class="trumbowyg-editor" contenteditable="true"></div></div>');

            const box = doc.querySelector('.trumbowyg-box');
            const original = field.value;
            let hasChanged = false;
            const type = (value) => {
                hasChanged = true;
                box.firstChild.innerHTML = value;
                field.value = value;
            };

            box.append(field);
            doc.defaultView.jQuery = Object.assign((element) => ({
                data: (name) => (element === field && name === 'trumbowyg' ? {} : undefined),
                trumbowyg: (command, value) => {
                    if (!isReadOnly) {
                        type(value);
                    }
                },
            }), { fn: { trumbowyg: () => {} } });
            // As Orchard Core does, so an HTML value nobody edited is saved as it was.
            field.form.addEventListener('submit', () => {
                if (!hasChanged) {
                    field.value = original;
                }
            });

            return { box, type };
        },
    };

    function editorPage(create, options) {
        const doc = formDocument(`<main><form method="post" action="/save">
            <div class="wrapper"><label for="Body">Body</label><div class="end"><textarea id="Body" name="Body">Old text</textarea></div><div class="hint">Shown on the page.</div></div>
            <div><label for="Title">Title</label><input id="Title" name="Title" value="Offer"></div>
            <button type="submit">Save</button></form></main>`);
        const field = doc.getElementById('Body');
        const saved = [];

        doc.querySelector('form').addEventListener('submit', (event) => event.preventDefault());

        const editor = create(doc, field, options);

        doc.querySelector('form').addEventListener('submit', () => saved.push(field.value));

        return { doc, field, saved, ...editor };
    }

    Object.entries(editors).forEach(([name, create]) => {
        it(`saves the text the agent puts into ${name}, and the card shows it`, async () => {
            const { doc, saved, box } = editorPage(create);
            const { data } = await run(tools(doc).page_set_form_field, { field: 'Body', value: 'New text' });

            assert.strictEqual(data.previousValue, 'Old text');
            assert.strictEqual(data.field.value, 'New text');
            assert.ok(box.hasAttribute('data-webmcp-highlight'), 'the user sees the editor, not the box behind it');
            assert.deepStrictEqual(pageTools.describeChanges(doc, location, 'page_submit_form', save).changes, [{ label: 'Body', before: 'Old text', after: 'New text' }]);

            doc.querySelector('button').click();

            assert.deepStrictEqual(saved, ['New text']);
        });

        it(`lists ${name} as a field the user sees, without the box it types into`, async () => {
            const { doc } = editorPage(create);
            const { data } = await run(tools(doc).page_list_form_fields);
            const body = data.fields.find((field) => field.name === 'Body');

            assert.deepStrictEqual(data.fields.map((field) => field.name), ['Body', 'Title']);
            assert.ok(!('hidden' in body));
            assert.strictEqual(body.hint, 'Shown on the page.');
        });

        it(`shows on the card what the user typed into ${name}`, async () => {
            const { doc, type } = editorPage(create);

            await run(tools(doc).page_get_info);
            type('Typed by the user');

            assert.deepStrictEqual(pageTools.describeChanges(doc, location, 'page_submit_form', save).changes, [{ label: 'Body', before: 'Old text', after: 'Typed by the user' }]);
        });

        it(`says so when ${name} does not take the text`, async () => {
            const { doc, saved } = editorPage(create, { isReadOnly: true });

            await assert.rejects(run(tools(doc).page_set_form_field, { field: 'Body', value: 'New text' }), /did not take the text/);

            doc.querySelector('button').click();

            assert.deepStrictEqual(saved, ['Old text']);
        });
    });

    it('puts the text back into the editor when the page submits the form because of it', async () => {
        const { doc, field } = editorPage(editors['CodeMirror, as in EasyMDE']);

        field.addEventListener('change', () => field.form.requestSubmit());

        await assert.rejects(run(tools(doc).page_set_form_field, { field: 'Body', value: 'New text' }), /page_set_live_field/);
        assert.strictEqual(doc.querySelector('.CodeMirror').CodeMirror.getValue(), 'Old text');
    });

    it('does not fill in an editor it does not know, such as Monaco, and outlines that editor', async () => {
        const { doc, field } = editorPage((page, box) => {
            box.insertAdjacentHTML('beforebegin', '<div class="container"><div class="monaco-editor"><textarea class="inputarea"></textarea></div></div>');
            box.style.display = 'none';
        });
        const { data: list } = await run(tools(doc).page_list_form_fields);

        assert.deepStrictEqual(list.fields.map((listed) => [listed.name, !!listed.hidden]), [['Body', false], ['Title', false]]);

        await assert.rejects(run(tools(doc).page_set_form_field, { field: 'Body', value: 'New text' }), /has an editor of its own/);
        assert.strictEqual(field.value, 'Old text');

        const { data } = await run(tools(doc).page_highlight_field, { field: 'Body' });

        assert.strictEqual(data.visible, true);
        assert.ok(doc.querySelector('.monaco-editor').hasAttribute('data-webmcp-highlight'));
    });

    it('takes a text that differs only in its line endings, which the editor makes its own', async () => {
        const { doc } = editorPage(editors['CodeMirror, as in EasyMDE']);
        const { page_set_form_field: set } = tools(doc);

        await run(set, { field: 'Body', value: 'First line\nSecond line' });

        const { data } = await run(set, { field: 'Body', value: 'First line\r\nSecond line' });

        assert.strictEqual(data.field.value, 'First line\nSecond line');
    });

    it('is not a hidden box that only has a preview or something else to edit next to it', async () => {
        for (const beside of ['<iframe title="Preview"></iframe>', '<div contenteditable="true">A note</div>']) {
            const doc = formDocument(`<form><div><label for="Data">Data</label><div><textarea id="Data" name="Data" style="display: none">Old</textarea>${beside}</div></div></form>`);
            const { data } = await run(tools(doc).page_set_form_field, { field: 'Data', value: 'New' });

            assert.strictEqual(data.field.value, 'New');
            assert.strictEqual(data.field.hidden, true);
            assert.strictEqual(doc.getElementById('Data').value, 'New');
        }
    });

    it('is not offered for approval when the tools cannot fill in its editor', async () => {
        const doc = formDocument('<main><div><label for="Script">Script</label><div><textarea id="Script" name="Script" style="display: none">Old</textarea><div class="monaco-editor"><textarea class="inputarea"></textarea></div></div></div></main>');
        const input = { field: 'Script', value: 'New', page };

        assert.deepStrictEqual(pageTools.describeChanges(doc, location, 'page_set_live_field', input), { problem: 'cannotFill', changes: [], inForm: false, submitsTo: '' });
        await assert.rejects(run(tools(doc).page_set_live_field, input), /has an editor of its own/);
        assert.strictEqual(doc.getElementById('Script').value, 'Old');
    });

    it('is looked for once when the fields are listed', async () => {
        const { doc, field } = editorPage(editors['CodeMirror, as in EasyMDE']);
        const holder = field.parentElement;
        const search = holder.querySelectorAll.bind(holder);
        let searches = 0;

        // The first call also remembers what each field held when the page loaded.
        await run(tools(doc).page_list_form_fields);

        holder.querySelectorAll = (selector) => {
            searches += selector === '.CodeMirror' ? 1 : 0;

            return search(selector);
        };

        await run(tools(doc).page_list_form_fields);

        assert.strictEqual(searches, 1);
    });
});

// A page with pickers as Orchard Core 4 has them: a list whose choices load while the user types in its search box, and a
// hidden input the script writes the IDs of the selected items into. The list itself never holds a choice.
describe('a picker, whose choices load while the user types', () => {
    const page = location.href;
    const save = { button: 'Save', page };
    const known = [['1', 'Billing'], ['2', 'Refunds'], ['3', 'Shipping'], ['4', 'Refund policy'], ['5', 'Warranty'], ['6', 'Warranty']].map(([value, text]) => ({ value, text }));
    const states = new WeakMap();
    const stateOf = (field) => states.get(field.closest('[data-test-picker]'));

    pageTools.addPicker({
        field: '[data-test-picker] select',
        container: '[data-test-picker]',
        searchBox: '.test-search',
        isMultiple: (field) => stateOf(field).isMultiple,
        choices: (field) => stateOf(field).found,
        selected: (field) => stateOf(field).selected.slice(),
        select: (field, choice) => stateOf(field).select(choice),
        remove: (field, choice) => stateOf(field).remove(choice),
    });

    function markup(name, { value = '', attributes = 'data-test-picker' } = {}) {
        return `<div class="field"><label for="${name}_Search">${name}</label><div class="end">
            <div ${attributes} data-values-input="${name}"><ul></ul><input type="hidden" id="${name}" name="${name}" value="${value}">
                <div class="list"><select id="${name}_Search"></select><div class="menu" style="display: none"><input type="search" class="test-search" aria-label="Search"></div></div></div>
            <span class="hint">Pick a help ${name.toLowerCase()}.</span></div></div>`;
    }

    function start(doc, name, { isMultiple = false, delay = 20, takes = () => true, later = 0 } = {}) {
        const input = doc.getElementById(name);
        const container = input.parentElement;
        const list = container.querySelector('select');
        let search = 0;
        const state = {
            isMultiple,
            found: null,
            searches: [],
            selected: input.value.split(',').filter(Boolean).map((value) => known.find((item) => item.value === value)),
            write() {
                input.value = state.selected.map((item) => item.value).join(',');
                container.querySelector('ul').innerHTML = state.selected.map((item) => `<li>${item.text}</li>`).join('');
                // As Orchard Core does: one choice is taken away before another can be selected.
                container.querySelector('.list').style.display = !isMultiple && state.selected.length ? 'none' : '';
            },
            select(choice) {
                const show = () => {
                    state.selected.push(choice);
                    state.write();
                    list.dispatchEvent(new doc.defaultView.Event('change', { bubbles: true }));
                };

                if (takes(choice)) {
                    later ? setTimeout(show, later) : show();
                }
            },
            remove(choice) {
                state.selected = state.selected.filter((item) => item.value !== choice.value);
                state.write();
                list.dispatchEvent(new doc.defaultView.Event('change', { bubbles: true }));
            },
        };

        container.querySelector('.test-search').addEventListener('input', (event) => {
            const text = event.target.value.toLowerCase();
            const own = ++search;

            state.found = null;
            state.searches.push(text);
            setTimeout(() => {
                if (own === search) {
                    state.found = known.filter((item) => item.text.toLowerCase().includes(text) && !state.selected.includes(item));
                }
            }, delay);
        });
        states.set(container, state);
        state.write();

        return state;
    }

    function pickerPage({ value, before = '', after = '', ...options } = {}) {
        const doc = formDocument(`<main><form method="post" action="/save">${before}<label for="Title">Title</label><input id="Title" name="Title" value="Docs">${markup('Category', { value })}<button>Save</button></form>${after}</main>`);

        globalThis.Event = doc.defaultView.Event;
        doc.addEventListener('submit', (event) => event.preventDefault());

        return { doc, list: tools(doc), input: doc.getElementById('Category'), picker: start(doc, 'Category', options) };
    }

    const cardOf = (doc) => pageTools.describeChanges(doc, location, 'page_submit_form', save).changes;

    it('is listed as searchable with the name of what is selected, and without its search box', async () => {
        const { list } = pickerPage({ value: '2' });
        const { data } = await run(list.page_list_form_fields);
        const category = data.fields.find((field) => field.label === 'Category');

        assert.deepStrictEqual(data.fields.map((field) => field.label), ['Title', 'Category']);
        assert.strictEqual(category.value, 'Refunds');
        assert.strictEqual(category.searchable, true);
        assert.strictEqual(category.hint, 'Pick a help category.');
        ['options', 'hidden', 'multiple'].forEach((member) => assert.ok(!(member in category), member));
    });

    it('gets the choice with the name the agent gives, which the card shows by that name', async () => {
        const { doc, list, input, picker } = pickerPage();
        const { data } = await run(list.page_set_form_field, { field: 'Category', value: ' refunds ' });

        assert.strictEqual(input.value, '2');
        assert.strictEqual(data.field.value, 'Refunds');
        assert.strictEqual(data.previousValue, '');
        assert.strictEqual(picker.searches[0], 'refunds');
        assert.strictEqual(doc.querySelector('.test-search').value, '', 'the search box is as it was');
        assert.ok(doc.querySelector('[data-test-picker]').hasAttribute('data-webmcp-highlight'), 'the user sees the picker, not the list behind it');
        assert.deepStrictEqual(cardOf(doc), [{ label: 'Category', before: '', after: 'Refunds' }]);
    });

    it('gets another choice, the one it had again, or none', async () => {
        const { doc, list, input } = pickerPage({ value: '2' });
        const { data } = await run(list.page_set_form_field, { field: 'Category', value: 'Shipping' });

        assert.deepStrictEqual([input.value, data.previousValue], ['3', 'Refunds']);
        assert.deepStrictEqual(cardOf(doc), [{ label: 'Category', before: 'Refunds', after: 'Shipping' }]);

        await run(list.page_set_form_field, { field: 'Category', value: data.previousValue });

        assert.strictEqual(input.value, '2');
        assert.deepStrictEqual(cardOf(doc), []);

        await run(list.page_set_form_field, { field: 'Category', value: '' });

        assert.strictEqual(input.value, '');
        assert.deepStrictEqual(cardOf(doc), [{ label: 'Category', before: 'Refunds', after: '' }]);
    });

    it('holds exactly the choices the agent names when it takes several', async () => {
        const { doc, list, input, picker } = pickerPage({ value: '1,2', isMultiple: true });
        const { data: listed } = await run(list.page_list_form_fields);

        assert.deepStrictEqual([listed.fields[1].value, listed.fields[1].multiple], [['Billing', 'Refunds'], true]);

        const { data } = await run(list.page_set_form_field, { field: 'Category', value: ['Refunds', 'Shipping'] });

        assert.strictEqual(input.value, '2,3');
        assert.deepStrictEqual(picker.searches.filter(Boolean), ['shipping'], 'what is selected already is not searched for');
        assert.deepStrictEqual(data.previousValue, ['Billing', 'Refunds']);
        assert.deepStrictEqual(cardOf(doc), [{ label: 'Category', before: 'Billing, Refunds', after: 'Refunds, Shipping' }]);
    });

    it('keeps what it had when no choice, more than one or one too many fits, and the agent is told why', async () => {
        for (const [value, message] of [
            ['Refund', /no choice called "Refund", so nothing was set\. The search found: "Refunds", "Refund policy"\. Tell the user/],
            ['Taxes', /The search found nothing\. Tell the user/],
            ['Warranty', /has 2 choices called "Warranty".*outline it with page_highlight_field/],
            [['Refunds', 'Billing'], /takes one choice/],
        ]) {
            const { doc, list, input } = pickerPage({ value: '3' });

            await assert.rejects(run(list.page_set_form_field, { field: 'Category', value }), message);
            assert.strictEqual(input.value, '3');
            assert.deepStrictEqual(cardOf(doc), []);
        }

        const { list, input } = pickerPage({ value: '3', isMultiple: true });

        await assert.rejects(run(list.page_set_form_field, { field: 'Category', value: ['Billing', 'Taxes'] }), /no choice called "Taxes"/);
        assert.strictEqual(input.value, '3', 'not half of what the agent asked for');
    });

    it('says so when the search does not answer, and when the picker does not take the choice', async () => {
        const slow = pickerPage({ delay: 500 });
        const quick = pageTools.createPageTools({ doc: slow.doc, loc: location, searchMs: 60 }).find((tool) => tool.name === 'page_set_form_field');

        await assert.rejects(run(quick, { field: 'Category', value: 'Refunds' }), /did not answer the search for "Refunds", so nothing was set/);

        const { list, input } = pickerPage({ takes: () => false });

        await assert.rejects(run(list.page_set_form_field, { field: 'Category', value: 'Refunds' }), /did not take the value/);
        assert.strictEqual(input.value, '');
    });

    it('is left alone when the page closes, the user stops the answer or the field goes away during the search', async () => {
        const closing = pickerPage({ delay: 60 });
        const call = run(closing.list.page_set_form_field, { field: 'Category', value: 'Refunds' });

        await run(closing.list.page_submit_form, save);
        await assert.rejects(call, /Another page is opening/);
        assert.strictEqual(closing.input.value, '');

        const stopped = pickerPage({ delay: 60 });
        let isStopped = false;
        const stoppedCall = stopped.list.page_set_form_field.execute({ field: 'Category', value: 'Refunds' }, { isStopped: () => isStopped });

        isStopped = true;
        await assert.rejects(stoppedCall, /The user stopped this answer/);
        assert.strictEqual(stopped.input.value, '');

        const gone = pickerPage({ delay: 60 });
        const goneCall = run(gone.list.page_set_form_field, { field: 'Category', value: 'Refunds' });

        gone.doc.querySelector('.field').remove();
        await assert.rejects(goneCall, /took the field "Category" away/);
    });

    it('is put back when the page submits the form because of it', async () => {
        const { doc, list, input } = pickerPage({ value: '3' });
        const submitted = [];

        doc.querySelector('form').addEventListener('submit', (event) => {
            event.preventDefault();
            submitted.push(input.value);
        });
        doc.querySelector('form').addEventListener('change', (event) => event.currentTarget.requestSubmit());

        await assert.rejects(run(list.page_set_form_field, { field: 'Category', value: 'Refunds' }), /so the value was put back\. Use page_set_live_field/);
        assert.deepStrictEqual([input.value, submitted], ['3', []]);
    });

    it('is put back in its order, and submits nothing, when it shows and tells the page a moment later', async () => {
        const { doc, list, input } = pickerPage({ value: '1,2,3', isMultiple: true, later: 80, after: '<textarea id="chat"></textarea>' });
        const submitted = [];

        doc.querySelector('form').addEventListener('submit', () => submitted.push(input.value));
        doc.getElementById('Category_Search').addEventListener('change', (event) => {
            event.target.focus();
            event.target.form.requestSubmit();
        });
        doc.getElementById('chat').focus();

        await assert.rejects(run(list.page_set_form_field, { field: 'Category', value: ['Refunds', 'Refund policy'] }), /so the value was put back\./);
        assert.deepStrictEqual([input.value, submitted, doc.activeElement.id], ['1,2,3', [], 'chat']);
    });

    it('is not blamed when another field submits the form meanwhile', async () => {
        const { doc, list, input } = pickerPage({ later: 80, before: '<select name="Status" aria-label="Status"><option>Draft</option><option>Live</option></select>' });

        doc.querySelector('[name="Status"]').addEventListener('change', (event) => event.target.form.requestSubmit());

        const call = run(list.page_set_form_field, { field: 'Category', value: 'Refunds' });

        while (!doc.querySelector('.test-search').value) {
            await new Promise((resolve) => setTimeout(resolve, 1));
        }

        while (doc.querySelector('.test-search').value) {
            await new Promise((resolve) => setTimeout(resolve, 1));
        }

        await assert.rejects(run(list.page_set_form_field, { field: 'Status', value: 'Live' }), /submits this form as soon as "Status" changes/);
        await call;
        assert.deepStrictEqual([input.value, doc.querySelector('[name="Status"]').value], ['2', 'Draft']);
    });

    it('holds what it had when it refuses the choice, and the agent is told when that is lost too', async () => {
        const kept = pickerPage({ value: '3', takes: (choice) => choice.value !== '2' });

        await assert.rejects(run(kept.list.page_set_form_field, { field: 'Category', value: 'Refunds' }), /did not take the value, and what it held before was put back\./);
        assert.strictEqual(kept.input.value, '3');

        const lost = pickerPage({ value: '3', takes: () => false });

        await assert.rejects(run(lost.list.page_set_form_field, { field: 'Category', value: 'Refunds' }), /what it held before may be lost\. Outline it/);
        assert.strictEqual(lost.input.value, '');
    });

    it('is left alone when an app opens another record in the same form, or the searches take too long', async () => {
        const moved = pickerPage({ value: '3' });
        const loc = { href: 'https://site.test/edit/1', origin: 'https://site.test' };
        const set = pageTools.createPageTools({ doc: moved.doc, loc }).find((tool) => tool.name === 'page_set_form_field');
        const call = run(set, { field: 'Category', value: 'Refunds' });

        loc.href = 'https://site.test/edit/2';
        await assert.rejects(call, /The user opened another page meanwhile/);
        assert.strictEqual(moved.input.value, '3');

        // The app opens the other record while the picker takes the value away from this one.
        moved.picker.remove = () => {
            loc.href = 'https://site.test/edit/3';
            moved.picker.selected = [known[4]];
            moved.picker.write();
        };
        await assert.rejects(run(set, { field: 'Category', value: '' }), /The user opened another page while "Category" was being set, so its value may have changed/);
        assert.strictEqual(moved.input.value, '5', 'what this record held is not put into the other one');

        const slow = pickerPage({ value: '3' });
        const slowCall = run(slow.list.page_set_form_field, { field: 'Category', value: 'Refunds' });
        const now = Date.now;
        const clock = mock.method(Date, 'now', () => now() + 41000);

        await assert.rejects(slowCall, /The searches took too long, so nothing was set/);
        clock.mock.restore();
        assert.strictEqual(slow.input.value, '3');
    });

    it('takes one call at a time', async () => {
        const { doc, list, input } = pickerPage();
        const first = run(list.page_set_form_field, { field: 'Category', value: 'Refunds' });
        const second = run(list.page_set_form_field, { field: 'Category', value: 'Shipping' });

        assert.strictEqual((await first).data.field.value, 'Refunds');
        assert.strictEqual((await second).data.previousValue, 'Refunds');
        assert.deepStrictEqual([input.value, doc.querySelector('.test-search').value], ['3', '']);
    });

    it('is read as the page shows it and outlined by its label, not as the list behind it', async () => {
        const { doc, list } = pickerPage({ value: '2' });

        doc.getElementById('Category_Search').innerHTML = '<option>Billing</option>';

        const { data } = await run(list.page_read_content);

        assert.match(data.text, /Refunds/);
        assert.doesNotMatch(data.text, /Billing/);

        const { data: outlined } = await run(list.page_highlight_element, { text: 'Category' });

        assert.deepStrictEqual([outlined.visible, outlined.element.text], [true, 'Category']);
        assert.ok(doc.querySelector('[data-test-picker]').hasAttribute('data-webmcp-highlight'));
    });

    it('is set outside a form once the user allows the name, unless the page changed during the search', async () => {
        const doc = formDocument(`<main><form><input name="Title" aria-label="Title" value="Docs">${markup('Category', { value: '3' })}</form></main>`);

        globalThis.Event = doc.defaultView.Event;
        start(doc, 'Category', { delay: 60 });

        const input = { field: 'Category', value: 'Refunds', page };
        const card = () => pageTools.describeChanges(doc, location, 'page_set_live_field', input).changes;
        const { page_set_live_field: set } = tools(doc);

        assert.deepStrictEqual(card(), [{ label: 'Category', before: 'Shipping', after: 'Refunds' }]);

        const call = run(set, input);

        doc.querySelector('[name="Title"]').value = 'Changed after the user allowed it';
        await assert.rejects(call, /The page changed after the user was asked/);
        assert.strictEqual(doc.getElementById('Category').value, '3');

        assert.strictEqual(card().length, 2);
        await run(set, input);
        assert.strictEqual(doc.getElementById('Category').value, '2');
    });

    it('gives the focus back to the box the user types in', async () => {
        const { doc, list, picker } = pickerPage({ after: '<textarea id="chat"></textarea>' });
        const select = picker.select;

        // As Orchard Core does once a choice is selected.
        picker.select = (choice) => {
            select(choice);
            setTimeout(() => doc.getElementById('Category_Search').focus());
        };
        doc.getElementById('chat').focus();

        await run(list.page_set_form_field, { field: 'Category', value: 'Refunds' });

        assert.strictEqual(doc.activeElement.id, 'chat');
    });

    it('leaves the focus where the user went meanwhile', async () => {
        const { doc, list } = pickerPage({ later: 80, after: '<textarea id="chat"></textarea>' });

        doc.getElementById('chat').focus();

        const call = run(list.page_set_form_field, { field: 'Category', value: 'Refunds' });

        await new Promise((resolve) => setTimeout(resolve, 90));
        doc.getElementById('Title').focus();
        await call;

        assert.strictEqual(doc.activeElement.id, 'Title');
    });

    it('is shown on the card when the user selects a value by hand', async () => {
        const { doc, list, picker } = pickerPage();

        await run(list.page_get_info);
        picker.select(known[4]);

        assert.deepStrictEqual(cardOf(doc), [{ label: 'Category', before: '', after: 'Warranty' }]);

        picker.remove(known[4]);
        pageTools.describeChanges(doc, location, 'page_submit_form', save);
        assert.deepStrictEqual(cardOf(doc), []);
    });

    it('tells apart two choices with the same name on the card', async () => {
        const { doc, list, picker } = pickerPage({ value: '5' });

        await run(list.page_get_info);
        picker.remove(known[4]);
        picker.select(known[5]);

        assert.deepStrictEqual(cardOf(doc), [{ label: 'Category', before: 'Warranty (5)', after: 'Warranty (6)' }]);
    });

    it('needs all the tools need to work it, and selectors the browser can read', () => {
        assert.throws(() => pageTools.addPicker({ field: 'select', container: 'div', searchBox: 'input' }), /The picker has no "choices"/);

        const answer = () => [];

        window.document = new JSDOM('').window.document;

        try {
            assert.throws(() => pageTools.addPicker({ field: 'select', container: 'div[', searchBox: 'input', choices: answer, selected: answer, select: answer, remove: answer }), /selector/);
        } finally {
            delete window.document;
        }
    });

    it('tells the agent when the page takes the field away after it was changed', async () => {
        const { list, input, picker, doc } = pickerPage({ value: '2' });

        picker.select = () => doc.querySelector('.field').remove();

        await assert.rejects(run(list.page_set_form_field, { field: 'Category', value: 'Shipping' }), (error) => {
            assert.match(error.message, /took the field "Category" away while "Category" was being set, so its value may have changed\. Tell the user to check it\./);
            assert.doesNotMatch(error.message, /nothing was set/);

            return true;
        });
        assert.strictEqual(input.value, '');
    });

    it('is not reported as set when its field or its page is gone, whatever the picker still holds', async () => {
        const gone = pickerPage();
        const select = gone.picker.select;

        gone.picker.select = (choice) => {
            select(choice);
            gone.doc.querySelector('.field').remove();
        };
        await assert.rejects(run(gone.list.page_set_form_field, { field: 'Category', value: 'Refunds' }), /took the field "Category" away while "Category" was being set, so its value may have changed/);

        for (const name of ['page_set_form_field', 'page_set_live_field']) {
            const moved = pickerPage();
            const loc = { href: 'https://site.test/edit/1', origin: 'https://site.test' };
            const set = pageTools.createPageTools({ doc: moved.doc, loc }).find((tool) => tool.name === name);
            const selectMoved = moved.picker.select;

            moved.picker.select = (choice) => {
                selectMoved(choice);
                loc.href = 'https://site.test/edit/1?category=2';
            };

            const call = run(set, { field: 'Category', value: 'Refunds', page: loc.href });

            // A filter the user allowed opens another address by itself.
            await (name === 'page_set_live_field' ? call : assert.rejects(call, /The user opened another page while "Category" was being set/));
            assert.strictEqual(moved.input.value, '2');
        }
    });

    it('is put back when a script presses a check box and the page submits the form because of it', async () => {
        // The browser marks the change of a check box a script presses as the user's own.
        const { doc, list, input, picker } = pickerPage({ value: '3', before: '<input type="checkbox" name="Admin" aria-label="Admin"><input type="checkbox" name="All" aria-label="All roles">' });
        const admin = doc.querySelector('[name="Admin"]');
        const select = picker.select;
        const submitted = [];
        const trusted = [];

        doc.defaultView.HTMLFormElement.prototype.submit = () => submitted.push('own');
        admin.addEventListener('change', (event) => {
            trusted.push(event.isTrusted);
            event.target.form.submit();
        });
        doc.querySelector('[name="All"]').addEventListener('change', () => admin.click());

        await assert.rejects(run(list.page_set_form_field, { field: 'All roles', value: true }), /submits this form as soon as "All roles" changes/);

        picker.select = (choice) => {
            select(choice);
            admin.click();
        };
        await assert.rejects(run(list.page_set_form_field, { field: 'Category', value: 'Refunds' }), /submits this form as soon as "Category" changes/);

        assert.ok(trusted.length > 1 && trusted.every(Boolean), 'as in a browser');
        assert.deepStrictEqual([input.value, submitted], ['3', []]);
    });

    it('lets the user save the form, also when the page checks it first', async () => {
        for (const [button, expected] of [['Save', ['own']], ['Preview', []]]) {
            const { doc, list } = pickerPage({ later: 300, before: '<button type="button">Preview</button>' });
            const view = doc.defaultView;
            const listen = view.addEventListener;
            const submitted = [];
            const heard = [];

            view.HTMLFormElement.prototype.submit = () => submitted.push('own');
            view.addEventListener = function (type, listener, ...rest) {
                if (type === 'click') {
                    heard.push(listener);
                }

                return listen.call(view, type, listener, ...rest);
            };

            const call = run(list.page_set_form_field, { field: 'Category', value: 'Refunds' });

            await new Promise((resolve) => setTimeout(resolve, 180));

            // A test cannot press a button as the user does: the browser marks its event as the page's own.
            const target = [...doc.querySelectorAll('button')].find((element) => element.textContent === button);

            heard.forEach((listener) => listener({ type: 'click', isTrusted: true, target }));
            setTimeout(() => doc.querySelector('form').submit(), 50);

            await (expected.length ? call : assert.rejects(call, /so the value was put back/));
            assert.deepStrictEqual(submitted, expected, button);
        }
    });

    it('is cleared by an empty value, and not by one that is missing', async () => {
        const { doc, list, input } = pickerPage({ value: '2' });

        for (const value of [undefined, null, [null]]) {
            await assert.rejects(run(list.page_set_form_field, { field: 'Category', value }), /gives no value for the field "Category", so nothing was set/);
            assert.strictEqual(pageTools.describeChanges(doc, location, 'page_set_live_field', { field: 'Category', value, page }).problem, 'notFound', 'the user is not asked for it');
            assert.strictEqual(input.value, '2');
        }

        await run(list.page_set_form_field, { field: 'Category', value: [] });
        assert.strictEqual(input.value, '');
    });

    it('tells the agent a part of what a search found, when that is a lot', async () => {
        const { list, picker } = pickerPage();
        const found = Array.from({ length: 23 }, (unused, index) => ({ value: String(index), text: `${index} ${'long '.repeat(200)}` }));

        Object.defineProperty(picker, 'found', { get: () => found, set() { } });

        await assert.rejects(run(list.page_set_form_field, { field: 'Category', value: 'Refunds' }), (error) => {
            assert.match(error.message, /"19 long [^"]*…" and 3 more\. Tell the user/);
            assert.ok(error.message.length < 20 * 310 + 300, String(error.message.length));

            return true;
        });
    });

    it('is put back in the time of one search, however many choices it held', async () => {
        const { doc, input, picker } = pickerPage({ value: '1,2,3', isMultiple: true, takes: (choice) => choice.value !== '5' });
        const set = pageTools.createPageTools({ doc, loc: location, searchMs: 400 }).find((tool) => tool.name === 'page_set_form_field');
        let started = 0;

        // The search stops answering once the picker was changed.
        picker.remove = () => {
            picker.selected = [];
            picker.write();
            started = started || Date.now();
        };
        Object.defineProperty(picker, 'found', { get: () => (started ? null : [known[4]]), set() { } });

        await assert.rejects(run(set, { field: 'Category', value: 'Warranty' }), /did not take the value, and what it held before was put back/);
        assert.strictEqual(input.value, '1,2,3', 'the picker took them without a search');
        // Five seconds to see that the choice is refused, then one search for three choices.
        assert.ok(Date.now() - started < 5000 + 400 + 400, String(Date.now() - started));
    });

    it('lets the page submit its other forms while it shows a choice, and keep a submit() for later', async () => {
        const { doc, list, input } = pickerPage({ later: 200, after: '<form id="other"><input name="Draft"></form>' });
        const forms = doc.defaultView.HTMLFormElement.prototype;
        const submitted = [];
        let kept;

        forms.submit = function () { submitted.push(this.id || 'own'); };
        doc.addEventListener('submit', (event) => submitted.push(event.target.id || 'own'));

        const call = run(list.page_set_form_field, { field: 'Category', value: 'Refunds' });

        while (!doc.querySelector('.test-search').value) {
            await new Promise((resolve) => setTimeout(resolve, 1));
        }

        while (doc.querySelector('.test-search').value) {
            await new Promise((resolve) => setTimeout(resolve, 1));
        }

        await new Promise((resolve) => setTimeout(resolve, 100));
        kept = forms.submit;
        doc.getElementById('other').submit();
        doc.getElementById('other').requestSubmit();
        await call;

        assert.deepStrictEqual([input.value, submitted], ['2', ['other', 'other']]);

        kept.call(doc.querySelector('form'));
        assert.deepStrictEqual(submitted, ['other', 'other', 'own']);
    });

    describe('whose own script fails', () => {
        const failing = { selected: null, isMultiple: null, valuesInput: null };
        const answer = (member, value) => {
            if (failing[member]) {
                return failing[member]();
            }

            return value;
        };
        const broken = () => { throw new TypeError("Cannot read properties of undefined (reading 'items')"); };
        const inputOf = (field) => field.parentElement.querySelector('input[type="hidden"]');
        const items = new WeakMap();

        pageTools.addPicker({
            field: '[data-broken-picker] select',
            container: '[data-broken-picker]',
            searchBox: '.test-search',
            isMultiple: () => answer('isMultiple', true),
            choices: () => [],
            selected: (field) => answer('selected', items.get(field) || []),
            select: () => { },
            remove: (field, choice) => {
                // As a picker that hands out its own list.
                const own = items.get(field);

                own.splice(own.indexOf(choice), 1);
                inputOf(field).value = own.map((item) => item.value).join(',');
            },
            valuesInput: (field) => answer('valuesInput', field.hasAttribute('data-unsaved') ? null : inputOf(field)),
        });

        function brokenPage(attributes = '') {
            const doc = formDocument(`<main><form><input name="Title" aria-label="Title" value="Docs"><div data-broken-picker><input type="hidden" name="Ids" value="1,2"><select aria-label="Category" ${attributes}></select></div><button>Save</button></form></main>`);

            globalThis.Event = doc.defaultView.Event;
            items.set(doc.querySelector('select'), known.slice(0, 2));

            return { doc, list: tools(doc), input: doc.querySelector('[name="Ids"]') };
        }

        function fail(t, members) {
            t.mock.method(console, 'warn', () => { });
            Object.assign(failing, members);
            t.after(() => Object.assign(failing, { selected: null, isMultiple: null, valuesInput: null }));
        }

        for (const [what, members] of [
            ['throws', { selected: broken }],
            ['answers nothing', { selected: () => undefined }],
            ['answers a hole', { selected: () => [undefined] }],
            ['answers choices of another shape', { selected: () => [{ id: '1', name: 'Billing' }] }],
            ['cannot say whether it takes several', { isMultiple: broken }],
        ]) {
            it(`stops no other field when it ${what}, and is not set itself`, async (t) => {
                fail(t, members);

                const { list, input } = brokenPage();

                await run(list.page_get_info);

                const { data } = await run(list.page_list_form_fields);
                const { data: set } = await run(list.page_set_form_field, { field: 'Title', value: 'New' });

                assert.deepStrictEqual(data.fields.map((field) => [field.label, field.value, !!field.unreadable]), [['Title', 'Docs', false], ['Category', null, true]]);
                assert.strictEqual(set.field.value, 'New');
                await assert.rejects(run(list.page_set_form_field, { field: 'Category', value: ['Billing', 'Refunds'] }), /script for the field "Category" failed, so the tools cannot read or set it/);
                assert.strictEqual(input.value, '1,2');
            });
        }

        it('is on the card with the value the form saves', async (t) => {
            fail(t, { selected: broken });

            const { doc, list, input } = brokenPage();

            await run(list.page_get_info);
            assert.deepStrictEqual(cardOf(doc), []);

            input.value = '3';
            assert.deepStrictEqual(cardOf(doc), [{ label: 'Category', before: '1,2', after: '3' }]);
        });

        it('is on the card as a field nobody could read, also when it is off or only failed at first', async (t) => {
            for (const attributes of ['data-unsaved', 'disabled']) {
                fail(t, attributes === 'disabled' ? { valuesInput: broken } : { selected: broken });

                const { doc, list } = brokenPage(attributes);

                await run(list.page_get_info);
                assert.deepStrictEqual(cardOf(doc), [{ label: 'Category', before: null, after: null }], attributes);

                Object.assign(failing, { selected: null, valuesInput: null });

                if (attributes !== 'disabled') {
                    assert.deepStrictEqual(cardOf(doc), [{ label: 'Category', before: null, after: 'Billing, Refunds' }]);
                }
            }

            const { doc, list } = brokenPage();

            fail(t, { valuesInput: () => ({ 0: 'a jQuery object' }) });
            await run(list.page_get_info);
            assert.deepStrictEqual(cardOf(doc), [{ label: 'Category', before: null, after: null }]);
        });

        it('can hand out its own list, which changes with it', async () => {
            const { doc, list, input } = brokenPage();
            const { data } = await run(list.page_set_form_field, { field: 'Category', value: [] });

            assert.deepStrictEqual([input.value, data.previousValue], ['', ['Billing', 'Refunds']]);
            assert.deepStrictEqual(cardOf(doc), [{ label: 'Category', before: 'Billing, Refunds', after: '' }]);
        });
    });
});

describe('describeChanges: a list that keeps its value in a hidden input', () => {
    const save = { button: 'Save', page: location.href };

    async function changesOf(fields, change) {
        const doc = formDocument(`<main><form>${fields}<input type="hidden" name="Token" id="Token" value="a"><button>Save</button></form></main>`);

        await run(tools(doc).page_get_info);
        change(doc);
        doc.getElementById('Token').value = 'b';

        return pageTools.describeChanges(doc, location, 'page_submit_form', save).changes;
    }

    const picker = '<label for="s">Category</label><div data-values-input="Ids"><input type="hidden" id="Ids" name="Ids" value="7"><select id="s"></select><input id="other" aria-label="Other"></div>';

    it('shows what the input would save under the label of the list, also when the tools do not know the picker', async () => {
        assert.deepStrictEqual(await changesOf(picker, (doc) => { doc.getElementById('Ids').value = '7,9'; }), [{ label: 'Category', before: '7', after: '7,9' }]);
        assert.deepStrictEqual(await changesOf(picker, () => { }), []);
    });

    it('shows the names of a list that has its choices, once', async () => {
        for (const [before, after] of [['1', '1,2'], ['["1"]', '["1","2"]']]) {
            const tags = `<label for="t">Tags</label><input type="hidden" id="Tags" name="Tags" value='${before}'><select id="t" multiple data-values-input="Tags"><option value="1" selected>News</option><option value="2">Tips</option></select>`;

            assert.deepStrictEqual(await changesOf(tags, (doc) => {
                doc.getElementById('t').options[1].selected = true;
                doc.getElementById('Tags').value = after;
            }), [{ label: 'Tags', before: 'News', after: 'News, Tips' }]);
        }
    });

    it('shows the saved value, not the choice a browser selects by itself in what a search found', async () => {
        assert.deepStrictEqual(await changesOf(picker, (doc) => {
            doc.getElementById('s').innerHTML = '<option value="3">Billing</option>';
            doc.getElementById('Ids').value = '9';
        }), [{ label: 'Category', before: '7', after: '9' }]);
    });

    it('shows the names of a list that saves its values in the order they were picked, or with semicolons', async () => {
        const tags = picker.replace('<select id="s"></select>', '<select id="s" multiple><option value="7" selected>News</option><option value="8">Tips</option><option value="9">Help</option></select>');

        for (const [saved, after] of [['8,7', 'News, Tips'], ['7;8', 'News, Tips'], ['["8","7"]', 'News, Tips'], ['7,9', '7,9']]) {
            assert.deepStrictEqual(await changesOf(tags, (doc) => {
                doc.getElementById('s').options[1].selected = true;
                doc.getElementById('Ids').value = saved;
            }), [{ label: 'Category', before: 'News', after }], saved);
        }
    });

    it('shows the saved value next to what was typed in a box, which need not be its name', async () => {
        const box = picker.replace('<select id="s"></select>', '<input id="s">');
        const typed = (text, saved) => (doc) => {
            doc.getElementById('s').value = text;
            doc.getElementById('Ids').value = saved;
        };

        assert.deepStrictEqual(await changesOf(box, typed('Billing', '9')), [{ label: 'Category', before: '7', after: 'Billing (9)' }]);
        assert.deepStrictEqual(await changesOf(box, typed('Billing', '')), [{ label: 'Category', before: '7', after: '' }]);
        assert.deepStrictEqual(await changesOf(box, typed('Billing', '7')), []);
    });

    it('shows the change of a list the page disables once a choice is selected, and of one after a check box', async () => {
        const change = [{ label: 'Category', before: '7', after: '9' }];

        assert.deepStrictEqual(await changesOf(picker, (doc) => {
            doc.getElementById('s').disabled = true;
            doc.getElementById('Ids').value = '9';
        }), change);
        assert.deepStrictEqual(await changesOf(picker, (doc) => {
            doc.getElementById('s').disabled = true;
            doc.getElementById('Ids').value = '9';
            doc.getElementById('Ids').disabled = true;
        }), [], 'the form saves neither');
        assert.deepStrictEqual(await changesOf(picker.replace('<select', '<input type="checkbox" aria-label="All"><select'), (doc) => { doc.getElementById('Ids').value = '9'; }), change);
    });

    it('shows a JSON list without values as empty', async () => {
        assert.deepStrictEqual(await changesOf(picker.replace('value="7"', 'value="[]"'), (doc) => { doc.getElementById('Ids').value = '["9"]'; }), [{ label: 'Category', before: '', after: '["9"]' }]);
    });

    it('says only that it changed when the page keeps the list from the tools', async () => {
        assert.deepStrictEqual(await changesOf(`<input name="Title" aria-label="Title"><div data-webmcp-ignore>${picker}</div>`, (doc) => { doc.getElementById('Ids').value = '9'; }), [{ label: 'Category', before: '•••', after: '•••' }]);
    });

    it('does not take the search box of a bootstrap-select list for a field', async () => {
        const list = '<label for="b">Model</label><div class="bootstrap-select"><select id="b" name="Model"><option>Small</option><option>Large</option></select><div class="bs-searchbox"><input type="search" aria-label="Search"></div></div><div class="hint">The model.</div>';
        const doc = formDocument(`<form>${list.replace('<label', '<div><label')}</div></form>`);
        const { data } = await run(tools(doc).page_list_form_fields);

        assert.deepStrictEqual(data.fields.map((field) => [field.label, field.hint]), [['Model', 'The model.']]);
        assert.deepStrictEqual(await changesOf(list, (page) => { page.querySelector('.bs-searchbox input').value = 'lar'; }), []);
    });
});
