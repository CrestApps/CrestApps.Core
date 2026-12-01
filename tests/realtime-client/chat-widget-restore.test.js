// The chat widget remembers whether it was open, docked or floating, and its size and position. On a refresh it must
// come back that way before the page is first painted, not start closed and open once the chat app has loaded. The
// widget script restores it from the widget's markup and the browser's storage alone: while the page is parsed when
// the script is in the <head>, or the moment the script runs when it is loaded later.
//
// Run with: node --test tests/realtime-client/chat-widget-restore.test.js
const test = require('node:test');
const assert = require('node:assert');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');

const widgetScript = fs.readFileSync(path.join(__dirname, '../../src/Resources/CrestApps.AI.Resources/Assets/js/ai-chat-widget.js'), 'utf8');
const PAGE = 'https://chat.example.test/admin';
const STATE_NAME = 'test-widget';

function widgetMarkup(displayMode) {
    const config = {
        shellSelector: '#shell',
        widgetContainerSelector: '#panel',
        toggleButtonSelector: '#toggle',
        closeButtonSelector: '#close',
        widgetStateName: STATE_NAME,
        openStateValue: 'open',
        closedStateValue: 'closed',
        openIconHtml: '<i class="open-icon"></i>',
        closedIconHtml: '<i class="closed-icon"></i>',
        chatConfig: {
            widget: {
                chatWidgetContainer: '#panel',
                chatWidgetStateName: STATE_NAME,
                toggleButtonSelector: '#toggle',
                displayMode: displayMode,
                enableDragging: true,
                enableResizing: true,
                persistLayout: true,
            },
        },
    };

    return `
        <div id="shell" style="visibility:hidden;">
            <button id="toggle"><i class="closed-icon"></i></button>
            <div id="panel" class="ai-chat-widget-container">
                <div class="ai-chat-widget-header"><button id="close"></button></div>
            </div>
        </div>
        <div id="config" data-coreai-chat-widget-config='${JSON.stringify(config)}'></div>`;
}

function seedStorage(storage) {
    return `<script>${Object.entries(storage).map(([key, value]) => `localStorage.setItem(${JSON.stringify(key)}, ${JSON.stringify(value)});`).join('')}</script>`;
}

// The chat app is not under test: a stand-in lets the widget finish starting once the page has loaded.
const chatManagerStub = '<script>window.coreAIChatManager = { initialize: function () { return {}; } };</script>';

// Records the widget as it is when the page has been parsed, before the widget script starts the chat. This listener
// is added ahead of the widget script's own, so it runs first.
const recordBeforeChatStarts = `<script>
    document.addEventListener('DOMContentLoaded', function () {
        var panel = document.getElementById('panel');
        window.__beforeChatStarts = {
            open: panel.classList.contains('open'),
            shown: document.getElementById('shell').style.visibility === '',
            restored: document.getElementById('config').dataset.coreAiChatWidgetRestored === 'true',
        };
    });
</script>`;

async function load(html) {
    const dom = new JSDOM(html, { url: PAGE, runScripts: 'dangerously', pretendToBeVisual: true });
    await waitForLoad(dom);

    return dom;
}

// The script in the <head>, before the widget's markup: it restores the widget while the page is parsed.
function loadInHead(displayMode, storage) {
    return load(`<!doctype html><html><head>${seedStorage(storage)}${recordBeforeChatStarts}<script>${widgetScript}</script></head><body>${widgetMarkup(displayMode)}${chatManagerStub}</body></html>`);
}

// The script after the widget's markup: it restores the widgets already parsed the moment it runs.
function loadAfterMarkup(displayMode, storage) {
    return load(`<!doctype html><html><head>${seedStorage(storage)}${recordBeforeChatStarts}</head><body>${widgetMarkup(displayMode)}<script>${widgetScript}</script>${chatManagerStub}</body></html>`);
}

function elements(dom) {
    const document = dom.window.document;

    return {
        document,
        shell: document.getElementById('shell'),
        panel: document.getElementById('panel'),
        toggle: document.getElementById('toggle'),
        config: document.getElementById('config'),
    };
}

function waitForLoad(dom) {
    return new Promise((resolve) => {
        if (dom.window.document.readyState === 'complete') {
            resolve();
            return;
        }

        dom.window.addEventListener('load', () => resolve(), { once: true });
    });
}

test('a widget left open comes back open while the page is parsed, before the chat starts', async () => {
    const dom = await loadInHead('floating', { [STATE_NAME + 'Open']: 'open' });
    const { shell, panel, toggle, config } = elements(dom);

    assert.deepStrictEqual({ ...dom.window.__beforeChatStarts }, { open: true, shown: true, restored: true }, 'restored while the page was parsed');
    assert.ok(panel.classList.contains('open'));
    assert.strictEqual(panel.style.display, 'flex');
    assert.strictEqual(panel.getAttribute('aria-hidden'), 'false');
    assert.strictEqual(toggle.getAttribute('aria-expanded'), 'true');
    assert.ok(toggle.querySelector('.open-icon'), 'the toggle shows the close icon');
    assert.strictEqual(shell.style.visibility, '', 'the widget is shown');
    assert.strictEqual(config.dataset.coreAiChatWidgetRestored, 'true');
});

test('a widget left closed comes back closed and shown', async () => {
    const dom = await loadInHead('floating', { [STATE_NAME + 'Open']: 'closed' });
    const { shell, panel, toggle } = elements(dom);

    assert.ok(!panel.classList.contains('open'));
    assert.strictEqual(panel.style.display, 'none');
    assert.strictEqual(toggle.getAttribute('aria-expanded'), 'false');
    assert.strictEqual(shell.style.visibility, '');
});

test('a docked panel left open comes back docked, at its width, with the toggle hidden and the page told', async () => {
    const dom = await loadInHead('offcanvas', {
        [STATE_NAME + 'Open']: 'open',
        [STATE_NAME + 'Layout']: JSON.stringify({ offcanvas: { width: 600 } }),
    });
    const { document, panel, toggle } = elements(dom);

    assert.ok(panel.classList.contains('ai-chat-widget-offcanvas'));
    assert.ok(panel.classList.contains('ai-chat-widget-offcanvas-end'));
    assert.ok(panel.classList.contains('open'));
    assert.strictEqual(panel.style.width, '600px');
    assert.ok(toggle.classList.contains('ai-chat-widget-toggle-hidden'));
    assert.strictEqual(document.documentElement.getAttribute('data-ai-chat-widget-offcanvas'), 'end');
    assert.ok(document.documentElement.style.getPropertyValue('--ai-chat-widget-offcanvas-inset').endsWith('px'));
});

test('a restored panel does not play the slide-in; one the user opens does', async () => {
    const dom = await loadInHead('offcanvas', { [STATE_NAME + 'Open']: 'open' });
    const { document, panel, toggle } = elements(dom);

    assert.ok(panel.classList.contains('open'), 'the chat started with the panel open');
    assert.ok(!panel.classList.contains('ai-chat-widget-opening'), 'no slide-in on a page load');

    document.getElementById('close').click();
    assert.ok(!panel.classList.contains('open'));
    assert.strictEqual(document.documentElement.getAttribute('data-ai-chat-widget-offcanvas'), null, 'the page no longer makes room');
    assert.strictEqual(dom.window.localStorage.getItem(STATE_NAME + 'Open'), 'closed');

    toggle.click();
    assert.ok(panel.classList.contains('open'));
    assert.ok(panel.classList.contains('ai-chat-widget-opening'), 'the slide-in plays when the user opens it');
});

test('a floating window comes back at its size and next to where its button was left', async () => {
    const dom = await loadInHead('floating', {
        [STATE_NAME + 'Open']: 'open',
        [STATE_NAME + 'Layout']: JSON.stringify({ panel: { width: 500, height: 600 }, position: { left: 900, top: 700 } }),
    });
    const { panel, toggle } = elements(dom);

    assert.strictEqual(panel.style.width, '500px');
    assert.strictEqual(panel.style.height, '600px');
    assert.ok(toggle.style.left.endsWith('px') && toggle.style.top.endsWith('px'), 'the button is placed where it was left');

    const toggleLeft = parseFloat(toggle.style.left);
    const toggleTop = parseFloat(toggle.style.top);
    assert.strictEqual(parseFloat(panel.style.left), toggleLeft + 52 - 500, 'the panel lines up with its button');
    assert.strictEqual(parseFloat(panel.style.top), toggleTop - 600 - 8, 'the panel sits above its button');
});

test('the script loaded after the widget restores it the moment it runs', async () => {
    const dom = await loadAfterMarkup('floating', { [STATE_NAME + 'Open']: 'open' });
    const { shell, panel } = elements(dom);

    assert.deepStrictEqual({ ...dom.window.__beforeChatStarts }, { open: true, shown: true, restored: true }, 'restored before the chat started');

    assert.ok(panel.classList.contains('open'));
    assert.strictEqual(shell.style.visibility, '');
});

test('nothing saved means a closed floating widget', async () => {
    const dom = await loadInHead('floating', {});
    const { panel, toggle } = elements(dom);

    assert.ok(!panel.classList.contains('open'));
    assert.ok(!panel.classList.contains('ai-chat-widget-offcanvas'));
    assert.strictEqual(toggle.style.left, '');
});
