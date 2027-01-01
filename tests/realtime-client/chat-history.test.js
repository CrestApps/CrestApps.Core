// A long chat session is not loaded whole on every page: the chat asks for the newest messages, for the older ones as the
// user scrolls up, and for the input and the result of a tool call when its card is opened. A widget that is closed asks
// for no message until it is opened.
//
// Run with: node --test tests/realtime-client/chat-history.test.js
const test = require('node:test');
const assert = require('node:assert');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');
const createDOMPurify = require('dompurify');

const assetsDirectory = path.join(__dirname, '../../src/Resources/CrestApps.AI.Resources/Assets/js');
const PAGE = 'https://chat.example.test/admin';
const SESSION = 'session-1';

function readAsset(name) {
    return fs.readFileSync(path.join(assetsDirectory, name), 'utf8');
}

// Loads the chat and the widget script into a page, with a Vue that only records the app it is given, so the app's
// methods can be called against the page's markup. The hub answers from `hub`, and every call is recorded.
async function startChat({ hub = {}, messageCount = 4, widget = null, sessionId = SESSION, initialPrompt = null } = {}) {
    const dom = new JSDOM(`<!doctype html><html><body>
        <div id="panel" class="${widget?.open ? 'open' : ''}">
            <div id="chat-container"><div id="placeholder"></div><div id="chat-app"></div></div>
            <input id="chat-input" data-profile-id="profile-1"><button id="send-btn"></button>
        </div></body></html>`, { url: PAGE, runScripts: 'outside-only' });
    const window = dom.window;
    const calls = [];
    const handlers = {};
    let definition = null;

    const connection = {
        state: 'Connected',
        on: (name, handler) => { handlers[name] = handler; },
        onreconnecting() { },
        onreconnected(handler) { handlers.reconnected = handler; },
        onclose() { },
        start: async () => { },
        invoke: async (name, ...parameters) => {
            calls.push([name, ...parameters]);

            return hub[name] ? await hub[name](...parameters) : null;
        },
    };
    const builder = { withUrl: () => builder, withAutomaticReconnect: () => builder, build: () => connection };

    window.marked = { use() { }, setOptions() { }, parse: text => text, Renderer: function () { } };
    window.DOMPurify = createDOMPurify(window);
    window.requestAnimationFrame = callback => callback();
    window.signalR = { HubConnectionState: { Connected: 'Connected', Disconnected: 'Disconnected' }, HubConnectionBuilder: function () { return builder; } };
    window.Vue = {
        createApp(appDefinition) {
            definition = appDefinition;

            return { mount: () => ({}) };
        },
    };

    const observers = [];

    window.IntersectionObserver = class {
        constructor(callback) { this.callback = callback; observers.push(this); }
        observe() { this.isWatching = true; }
        disconnect() { this.isWatching = false; }
    };

    window.eval(readAsset('chat-markers.js'));
    window.eval(readAsset('ai-chat-widget.js'));
    window.eval(readAsset('ai-chat.js'));

    if (sessionId) {
        window.localStorage.setItem('widgetSession', sessionId);
        window.document.getElementById('chat-input').setAttribute('data-session-id', widget ? '' : sessionId);
    }

    window.coreAIChatManager.initialize({
        signalRHubUrl: '/hub',
        appElementSelector: '#chat-app',
        chatContainerElementSelector: '#chat-container',
        inputElementSelector: '#chat-input',
        sendButtonElementSelector: '#send-btn',
        placeholderElementSelector: '#placeholder',
        messageTemplate: '<div></div>',
        messageCount,
        initialPrompt,
        widget: widget ? { chatWidgetContainer: '#panel', chatWidgetStateName: 'widget', enableResizing: false } : undefined,
    });

    const app = Object.assign({ $el: window.document.body, $nextTick: callback => callback() }, definition.data());

    for (const [key, method] of Object.entries(definition.methods)) {
        app[key] = method.bind(app);
    }

    Object.defineProperty(app, 'lastAssistantIndex', { get: () => definition.computed.lastAssistantIndex.call(app) });

    if (widget) {
        window.coreAIChatWidgetBehavior.attach(app, { widget: { chatWidgetContainer: '#panel', chatWidgetStateName: 'widget' } });
    }

    await app.startConnection();
    assert.ok(app.initializeApp(), 'the chat did not start');

    if (widget) {
        app.widgetContainerElement = window.document.getElementById('panel');
        app.widgetIsInitialized = true;
        app.chatWidgetStateSession = 'widgetSession';
        app.reloadCurrentSession();
    }

    await settle();

    return {
        app,
        calls,
        handlers,
        window,
        container: window.document.getElementById('chat-container'),
        history: window.document.querySelector('.ai-chat-history'),
        scrollToTop() { observers.filter(observer => observer.isWatching).forEach(observer => observer.callback([{ isIntersecting: true }])); },
        open() { window.document.getElementById('panel').classList.add('open'); app.showHistory(); },
    };
}

function settle() {
    return new Promise(resolve => setTimeout(resolve, 0));
}

function user(id) {
    return { id, role: 'user', content: id };
}

function assistant(id, toolCalls, toolCallsWithoutDetails) {
    return { id, role: 'assistant', content: id, toolCalls, toolCallsWithoutDetails };
}

// The hub of a session with the given messages: pages of them, as the server sends them.
function sessionHub(messages, extra) {
    const copy = value => JSON.parse(JSON.stringify(value));
    const page = (from, to) => ({ sessionId: SESSION, messages: copy(messages.slice(Math.max(0, from), to)), hasEarlierMessages: from > 0, documents: [] });

    return Object.assign({
        LoadRecentMessages: (sessionId, count) => page(messages.length - count, messages.length),
        LoadEarlierMessages: (sessionId, before, count) => {
            const end = messages.findIndex(message => message.id === before);

            return page(end - count, end);
        },
        JoinSession: () => true,
    }, extra);
}

function turns(count) {
    return Array.from({ length: count }, (_, i) => [user(`u${i}`), assistant(`a${i}`)]).flat();
}

function ids(app) {
    return Array.from(app.messages, message => message.id);
}

function toggle(window, html, isOpen) {
    const card = window.document.createElement('div');
    card.innerHTML = html;
    const details = card.querySelector('.ai-chat-agui-tool > details');
    details.open = isOpen;

    return details;
}

test('a chat without a number of messages loads the whole session, as before', async () => {
    const { calls } = await startChat({ messageCount: null });

    assert.deepStrictEqual(calls.map(call => call[0]), ['LoadSession']);
});

test('the chat loads the newest messages, and older ones each time the user reaches the top', async () => {
    const chat = await startChat({ hub: sessionHub(turns(30)) });

    assert.deepStrictEqual(chat.calls, [['LoadRecentMessages', SESSION, 4]]);
    assert.deepStrictEqual(ids(chat.app), ['u28', 'a28', 'u29', 'a29']);
    assert.match(chat.history.textContent, /Load earlier messages/);

    chat.scrollToTop();
    await settle();

    assert.deepStrictEqual(chat.calls[1], ['LoadEarlierMessages', SESSION, 'u28', 4]);
    assert.strictEqual(chat.app.messages.length, 8);
    assert.strictEqual(ids(chat.app)[0], 'u26');

    for (let loaded = 12; loaded <= 60; loaded += 4) {
        chat.scrollToTop();
        await settle();

        assert.strictEqual(chat.app.messages.length, loaded);
    }

    assert.deepStrictEqual(ids(chat.app), turns(30).map(message => message.id));

    // At the start of the session there is nothing more to offer or to watch for.
    assert.ok(chat.history.classList.contains('d-none'));
    const callCount = chat.calls.length;
    chat.scrollToTop();
    await settle();
    assert.strictEqual(chat.calls.length, callCount);
});

test('one number drives both: the chat opens with that many messages and loads as many each time the user scrolls up', async () => {
    const chat = await startChat({ hub: sessionHub(turns(30)), messageCount: 10 });

    assert.deepStrictEqual(chat.calls, [['LoadRecentMessages', SESSION, 10]]);
    assert.strictEqual(chat.app.messages.length, 10);

    for (const loaded of [20, 30, 40]) {
        chat.scrollToTop();
        await settle();

        assert.strictEqual(chat.calls.at(-1)[3], 10);
        assert.strictEqual(chat.app.messages.length, loaded);
    }
});

test('the number is read from the attribute of the page', async () => {
    const { window } = await startChat();
    const element = window.document.createElement('div');
    element.setAttribute('data-coreai-chat-app-element-selector', '#chat-app');

    assert.strictEqual(window.coreAIChatManager.buildConfigFromElement(element).messageCount, undefined);

    for (const [value, expected] of [['10', 10], ['0', undefined], ['many', undefined]]) {
        element.setAttribute('data-coreai-chat-message-count', value);
        assert.strictEqual(window.coreAIChatManager.buildConfigFromElement(element).messageCount, expected);
    }
});

test('a badge says what is loading, and goes away when the messages are there', async () => {
    let answer = null;
    const hub = sessionHub(turns(30));
    const wait = method => async (...parameters) => {
        await new Promise(resolve => { answer = resolve; });

        return method(...parameters);
    };
    hub.LoadRecentMessages = wait(hub.LoadRecentMessages);
    hub.LoadEarlierMessages = wait(hub.LoadEarlierMessages);
    const chat = await startChat({ hub });
    const badge = () => chat.history.querySelector('.ai-chat-history-badge');

    assert.strictEqual(badge().textContent, 'Loading messages…');
    assert.ok(chat.history.classList.contains('ai-chat-history-loading'));

    answer();
    await settle();
    assert.strictEqual(badge(), null);
    assert.ok(!chat.history.classList.contains('ai-chat-history-loading'));

    chat.scrollToTop();
    assert.strictEqual(badge().textContent, 'Loading earlier messages…');

    answer();
    await settle();
    assert.strictEqual(badge(), null);
    assert.match(chat.history.textContent, /Load earlier messages/);
});

test('short messages that leave the top close by do not load older ones until the user scrolls up', async () => {
    const chat = await startChat({ hub: sessionHub(turns(30)) });

    Object.defineProperty(chat.container, 'scrollHeight', { get: () => 600 });
    Object.defineProperty(chat.container, 'clientHeight', { get: () => 400 });
    chat.container.scrollTop = 200;
    chat.container.dispatchEvent(new chat.window.Event('scroll'));
    chat.scrollToTop();
    await settle();
    assert.strictEqual(chat.calls.length, 1);

    chat.container.scrollTop = 150;
    chat.container.dispatchEvent(new chat.window.Event('scroll'));
    chat.scrollToTop();
    await settle();
    assert.strictEqual(chat.calls.length, 2);
    assert.strictEqual(chat.calls[1][0], 'LoadEarlierMessages');
});

test('messages that move because the message box got smaller do not count as the user scrolling up', async () => {
    const chat = await startChat({ hub: sessionHub(turns(30)) });
    let height = 250;

    Object.defineProperty(chat.container, 'scrollHeight', { get: () => 600 });
    Object.defineProperty(chat.container, 'clientHeight', { get: () => height });
    chat.container.scrollTop = 350;
    chat.container.dispatchEvent(new chat.window.Event('scroll'));

    // The message box is emptied: the messages get its room, and the end of them is at a smaller scrollTop.
    height = 400;
    chat.container.scrollTop = 200;
    chat.container.dispatchEvent(new chat.window.Event('scroll'));
    chat.scrollToTop();
    await settle();
    assert.strictEqual(chat.calls.length, 1);

    chat.container.scrollTop = 150;
    chat.container.dispatchEvent(new chat.window.Event('scroll'));
    chat.scrollToTop();
    await settle();
    assert.strictEqual(chat.calls.length, 2);
});

test('reaching the top twice before the messages arrive asks for them once', async () => {
    const chat = await startChat({ hub: sessionHub(turns(30)) });

    chat.scrollToTop();
    chat.scrollToTop();
    await settle();

    assert.strictEqual(chat.calls.filter(call => call[0] === 'LoadEarlierMessages').length, 1);
});

test('the button loads older messages without scrolling, and offers to try again when that failed', async () => {
    let isBroken = true;
    const hub = sessionHub(turns(30));
    const loadEarlierMessages = hub.LoadEarlierMessages;
    hub.LoadEarlierMessages = (...parameters) => {
        if (isBroken) {
            throw new Error('connection lost');
        }

        return loadEarlierMessages(...parameters);
    };
    const chat = await startChat({ hub });

    chat.window.console.error = () => { };
    chat.history.querySelector('button').click();
    await settle();

    assert.match(chat.history.textContent, /could not be loaded/);
    assert.strictEqual(chat.app.messages.length, 4);

    isBroken = false;
    chat.history.querySelector('button').click();
    await settle();

    assert.strictEqual(chat.app.messages.length, 8);
});

test('older messages are put above the ones on screen, which do not move', async () => {
    const chat = await startChat({ hub: sessionHub(turns(30)) });
    let height = 400;

    Object.defineProperty(chat.container, 'scrollHeight', { get: () => height });
    chat.app.hasScrolledUp = true;
    chat.container.scrollTop = 30;

    const addEarlierMessages = chat.app.addEarlierMessages;
    chat.app.$nextTick = callback => { height = 1400; callback(); };
    chat.app.addEarlierMessages = page => addEarlierMessages(page);

    chat.scrollToTop();
    await settle();

    assert.strictEqual(chat.container.scrollTop, 1030);
});

test('an answer that is being written is still found after older messages were added above it', async () => {
    const chat = await startChat({ hub: sessionHub(turns(30)) });

    chat.app.messages.push(user('now'), { id: 'answer', role: 'assistant', content: '', isStreaming: true });
    chat.app.aguiRun = { messageIndex: 5, message: chat.app.messages[5] };
    // The plain stream's answer has not begun: its place is the end of the list.
    chat.app.streamedAnswer = { index: 6 };
    chat.app.ttsPlayingMessageIndex = 3;

    chat.scrollToTop();
    await settle();

    assert.strictEqual(chat.app.messages[chat.app.aguiRun.messageIndex].id, 'answer');
    assert.strictEqual(chat.app.streamedAnswer.index, chat.app.messages.length);
    assert.strictEqual(chat.app.messages[chat.app.ttsPlayingMessageIndex].id, 'a29');
});

test('a closed widget joins the session and loads its messages when it is opened', async () => {
    const chat = await startChat({ hub: sessionHub(turns(30)), widget: { open: false } });

    assert.deepStrictEqual(chat.calls, [['JoinSession', SESSION]]);
    assert.strictEqual(chat.app.messages.length, 0);

    chat.open();
    await settle();

    assert.deepStrictEqual(chat.calls[1], ['LoadRecentMessages', SESSION, 4]);
    assert.strictEqual(chat.app.messages.length, 4);

    // Opened again, it has them.
    chat.open();
    await settle();
    assert.strictEqual(chat.calls.length, 2);
});

test('a widget that is open loads its messages right away', async () => {
    const chat = await startChat({ hub: sessionHub(turns(30)), widget: { open: true } });

    assert.deepStrictEqual(chat.calls, [['LoadRecentMessages', SESSION, 4]]);
});

test('a closed widget loads its messages when the agent goes on with its work on this page', async () => {
    const hub = sessionHub(turns(30));
    const chat = await startChat({ hub, widget: { open: false } });

    chat.window.sessionStorage.setItem('crestapps-agui-continue-run', JSON.stringify({ sessionId: SESSION, depth: 1, at: Date.now() }));
    chat.app.reloadCurrentSession();
    await settle();

    assert.deepStrictEqual(chat.calls.at(-1), ['LoadRecentMessages', SESSION, 4]);
});

test('a session that started on this page is not loaded again when the widget is closed and opened', async () => {
    const chat = await startChat({ hub: sessionHub([]), widget: { open: true }, sessionId: null });

    assert.deepStrictEqual(chat.calls, []);

    chat.app.initializeSession('new-session');
    chat.app.messages.push(user('hello'));
    chat.open();
    await settle();

    assert.deepStrictEqual(chat.calls, []);
    assert.strictEqual(chat.app.messages.length, 1);
});

test('an answer saved after its page was gone replaces the newest messages and keeps the older ones', async () => {
    const all = turns(30);
    const chat = await startChat({ hub: sessionHub(all) });

    chat.scrollToTop();
    await settle();
    assert.strictEqual(chat.app.messages.length, 8);

    const late = [...all.slice(-2), user('u30'), assistant('a30')];
    chat.handlers.LoadSession({ sessionId: SESSION, messages: JSON.parse(JSON.stringify(late)), hasEarlierMessages: true, documents: [] });

    assert.strictEqual(chat.app.messages.length, 10);
    assert.deepStrictEqual(ids(chat.app).slice(-4), ['u29', 'a29', 'u30', 'a30']);
    assert.strictEqual(chat.app.hasEarlierMessages, true);

    // The next older page still starts where the loaded ones do.
    chat.scrollToTop();
    await settle();
    assert.deepStrictEqual(chat.calls.at(-1), ['LoadEarlierMessages', SESSION, 'u26', 4]);
});

test('a message sent before the older ones arrived stays below them', async () => {
    let answer = null;
    const hub = sessionHub(turns(30));
    const loadRecentMessages = hub.LoadRecentMessages;
    hub.LoadRecentMessages = async (...parameters) => {
        await new Promise(resolve => { answer = resolve; });

        return loadRecentMessages(...parameters);
    };
    const chat = await startChat({ hub });

    chat.app.messages.push({ role: 'user', content: 'sent early' });
    chat.app.stream = { dispose() { } };
    answer();
    await settle();

    assert.deepStrictEqual(Array.from(chat.app.messages, message => message.content), ['u28', 'a28', 'u29', 'a29', 'sent early']);
});

test('a message sent before its answer has begun is not lost when the older ones arrive', async () => {
    let answer = null;
    const hub = sessionHub(turns(30));
    const loadRecentMessages = hub.LoadRecentMessages;
    hub.LoadRecentMessages = async (...parameters) => {
        await new Promise(resolve => { answer = resolve; });

        return loadRecentMessages(...parameters);
    };
    const chat = await startChat({ hub });

    // The page tools are still being sent, so there is no stream yet.
    chat.app.messages.push({ role: 'user', content: 'sent early' });
    chat.app.aguiRun = { messageIndex: -1, isStarting: true };
    answer();
    await settle();

    assert.deepStrictEqual(Array.from(chat.app.messages, message => message.content), ['u28', 'a28', 'u29', 'a29', 'sent early']);
});

test('older messages can be loaded again after a reload of the session gave up on them', async () => {
    const hub = sessionHub(turns(60));
    const loadEarlierMessages = hub.LoadEarlierMessages;
    const chat = await startChat({ hub });

    chat.scrollToTop();
    await settle();

    let answer = null;
    hub.LoadEarlierMessages = async (...parameters) => {
        await new Promise(resolve => { answer = resolve; });

        return loadEarlierMessages(...parameters);
    };
    chat.scrollToTop();
    await settle();

    // Such as after a document could not be uploaded.
    chat.app.reloadCurrentSession();
    answer();
    await settle();

    assert.match(chat.history.textContent, /Load earlier messages/);

    hub.LoadEarlierMessages = loadEarlierMessages;
    chat.scrollToTop();
    await settle();
    assert.strictEqual(chat.app.messages.length, 12);
});

test('a session that started on a full page keeps its messages when a late answer arrives', async () => {
    const all = turns(15);
    const chat = await startChat({ messageCount: null, sessionId: null });

    chat.app.initializeSession(SESSION);
    chat.app.messages = JSON.parse(JSON.stringify(all));
    chat.handlers.LoadSession({ sessionId: SESSION, messages: JSON.parse(JSON.stringify([...all.slice(-2), user('u15'), assistant('a15')])), hasEarlierMessages: true, documents: [] });

    assert.strictEqual(chat.app.messages.length, 32);
});

test('the card of an allowed call shows its whole input when only the call that was made again has it', async () => {
    const text = 'the whole text that was allowed';
    const chat = await startChat({
        hub: sessionHub([
            user('u'),
            assistant('asked', [{ callId: 'call-1', name: 'publish', status: 3, approvalRequestId: 'r1', arguments: '{"field":"Body"}' }], ['call-1']),
            assistant('answered', [{ callId: 'call-1', name: 'publish', status: 1, arguments: JSON.stringify({ field: 'Body', value: text }), result: 'done' }]),
        ]),
    });

    assert.match(chat.app.messages[1].htmlContent, new RegExp(text));
});

test('a message that was saved before the history was read is shown once', async () => {
    const messages = turns(30);
    const hub = sessionHub(messages);
    const loadRecentMessages = hub.LoadRecentMessages;
    hub.LoadRecentMessages = () => { throw new Error('connection lost'); };
    const chat = await startChat({ hub });

    chat.window.console.error = () => { };
    assert.match(chat.history.textContent, /could not be loaded/);

    // The user sends a message instead of trying again, and tries again while the answer is being written.
    chat.app.messages.push({ role: 'user', content: 'sent early' });
    chat.app.stream = { dispose() { } };
    messages.push({ id: 'saved', role: 'user', content: 'sent early' });
    hub.LoadRecentMessages = loadRecentMessages;
    chat.history.querySelector('button').click();
    await settle();

    assert.deepStrictEqual(Array.from(chat.app.messages, message => message.content), ['a28', 'u29', 'a29', 'sent early']);
});

test('an older message with the same text as the one just sent is kept', async () => {
    let answer = null;
    const hub = sessionHub([user('u0'), assistant('a0'), { id: 'u1', role: 'user', content: 'yes' }, assistant('a1')]);
    const loadRecentMessages = hub.LoadRecentMessages;
    hub.LoadRecentMessages = async (...parameters) => {
        await new Promise(resolve => { answer = resolve; });

        return loadRecentMessages(...parameters);
    };
    const chat = await startChat({ hub });

    chat.app.messages.push({ role: 'user', content: 'yes' });
    chat.app.stream = { dispose() { } };
    answer();
    await settle();

    assert.deepStrictEqual(Array.from(chat.app.messages, message => message.content), ['u0', 'a0', 'yes', 'a1', 'yes']);
});

test('a message that was answered before the history arrived stays, with its answer', async () => {
    let answer = null;
    const messages = turns(30);
    const hub = sessionHub(messages);
    const loadRecentMessages = hub.LoadRecentMessages;
    hub.LoadRecentMessages = async (...parameters) => {
        await new Promise(resolve => { answer = resolve; });

        return loadRecentMessages(...parameters);
    };
    const chat = await startChat({ hub });

    // One message is refused at once, which is not saved. The next one is answered, and the page has both already.
    chat.app.messages.push({ role: 'user', content: 'refused' }, { role: 'assistant', content: 'Please wait a moment.' });
    chat.app.messages.push({ role: 'user', content: 'asked' }, assistant('answer-id'));
    messages.push({ id: 'saved', role: 'user', content: 'asked' }, assistant('answer-id'));
    answer();
    await settle();

    assert.deepStrictEqual(Array.from(chat.app.messages, message => message.content), ['u29', 'a29', 'refused', 'Please wait a moment.', 'asked', 'answer-id']);

    // The older ones are still found from where the page began.
    chat.scrollToTop();
    await settle();
    assert.deepStrictEqual(chat.calls.at(-1), ['LoadEarlierMessages', SESSION, 'u29', 4]);
});

test('a recording that is read aloud stays with its message when older ones are added above it', async () => {
    const chat = await startChat({ hub: sessionHub(turns(30)) });
    const { app } = chat;
    const spoken = [];
    const played = [];

    app.textToSpeechEnabled = true;
    app.stopAudio = () => { app.ttsPlayingMessageIndex = -1; };
    app.synthesizeSpeech = (text, cacheKey) => { spoken.push(text); app.ttsAudioCache[cacheKey] = 'recording of ' + text; };
    app.playAudioBlob = recording => { played.push(recording); };

    app.toggleMessageTts(app.messages[3], 3);
    app.stopAudio();
    chat.scrollToTop();
    await settle();

    // Another message is in the fourth place now.
    app.toggleMessageTts(app.messages[3], 3);
    app.stopAudio();
    app.toggleMessageTts(app.messages[7], 7);

    assert.deepStrictEqual(spoken, ['a29', 'a27']);
    assert.deepStrictEqual(played, ['recording of a29']);
});

test('messages of a session the user has left are not shown', async () => {
    let answer = null;
    const hub = sessionHub(turns(30));
    hub.LoadRecentMessages = () => new Promise(resolve => { answer = resolve; });
    const chat = await startChat({ hub });

    chat.app.resetSession();
    answer({ sessionId: SESSION, messages: [user('old')], hasEarlierMessages: false });
    await settle();

    assert.deepStrictEqual(ids(chat.app), []);
});

test('the card of a call without details loads them when it is opened, once', async () => {
    const call = { callId: 'call-1', name: 'searchContentItems', status: 1, arguments: '{"query":"drafts"}' };
    const chat = await startChat({
        hub: sessionHub([user('u'), assistant('a', [call], ['call-1'])], {
            GetToolCallDetails: () => ({ arguments: '{"query":"drafts"}', result: 'four drafts' }),
        }),
    });
    const message = chat.app.messages[1];

    assert.match(message.htmlContent, /Loading details/);
    assert.doesNotMatch(message.htmlContent, /<details open/);

    chat.app.onToolCardToggled(toggle(chat.window, message.htmlContent, true));
    await settle();

    assert.deepStrictEqual(chat.calls.at(-1), ['GetToolCallDetails', SESSION, 'a', 'call-1']);
    assert.match(message.htmlContent, /<details open/);
    assert.match(message.htmlContent, /four drafts/);

    const callCount = chat.calls.length;
    chat.app.onToolCardToggled(toggle(chat.window, message.htmlContent, false));
    chat.app.onToolCardToggled(toggle(chat.window, message.htmlContent, true));
    await settle();
    assert.strictEqual(chat.calls.length, callCount);

    // Nor after the connection was lost and the newest messages were loaded again.
    chat.app.reloadCurrentSession();
    await settle();
    assert.match(chat.app.messages[1].htmlContent, /<details open/);
    assert.match(chat.app.messages[1].htmlContent, /four drafts/);
});

test('a card whose details could not be loaded says so, and tries again only when the user opens it again', async () => {
    let attempts = 0;
    const chat = await startChat({
        hub: sessionHub([user('u'), assistant('a', [{ callId: 'call-1', name: 'search', status: 1 }], ['call-1'])], {
            GetToolCallDetails: () => { attempts++; return attempts === 1 ? null : { result: 'found' }; },
        }),
    });
    const message = chat.app.messages[1];

    chat.app.onToolCardToggled(toggle(chat.window, message.htmlContent, true));
    await settle();
    assert.match(message.htmlContent, /could not be loaded/);

    // The browser reports the card it draws open, which is not the user opening it.
    chat.app.onToolCardToggled(toggle(chat.window, message.htmlContent, true));
    await settle();
    assert.strictEqual(attempts, 1);

    chat.app.onToolCardToggled(toggle(chat.window, message.htmlContent, false));
    chat.app.onToolCardToggled(toggle(chat.window, message.htmlContent, true));
    await settle();
    assert.strictEqual(attempts, 2);
    assert.match(message.htmlContent, /found/);
});

test('the title of a card without details still names the field', async () => {
    const chat = await startChat({
        hub: sessionHub([user('u'), assistant('a', [{ callId: 'call-1', name: 'page_set_form_field', status: 1, arguments: '{"field":"Title"}' }], ['call-1'])]),
    });

    assert.match(chat.app.messages[1].htmlContent, /Filling in a field: Title/);
});

test('the sentence a user was asked with is on the card after a reload, with or without its details', async () => {
    const call = { name: 'delete_page', approvalRequestId: 'r1', approvalSummary: 'Delete the page "Holiday schedule"' };
    const chat = await startChat({
        hub: sessionHub([
            user('u'),
            assistant('answered', [{ ...call, callId: 'call-1', status: 4 }], ['call-1']),
            assistant('waiting', [{ ...call, callId: 'call-2', status: 2, arguments: '{"pageId":"4x8k2m"}' }]),
        ]),
    });

    for (const message of chat.app.messages.slice(1)) {
        const card = chat.window.document.createElement('div');
        card.innerHTML = message.htmlContent;

        assert.strictEqual(card.querySelector('.ai-chat-agui-tool-approval-summary').textContent, call.approvalSummary);
    }

    assert.match(chat.app.messages[2].htmlContent, /4x8k2m/);
});

test('the card of an allowed call loads its result from the message that made the call again', async () => {
    const chat = await startChat({
        hub: sessionHub([
            user('u'),
            assistant('asked', [{ callId: 'call-1', name: 'search', status: 3, approvalRequestId: 'r1', arguments: '{}' }]),
            assistant('answered', [{ callId: 'call-1', name: 'search', status: 1 }], ['call-1']),
        ], { GetToolCallDetails: () => ({ result: 'found' }) }),
    });
    const asked = chat.app.messages[1];

    chat.app.onToolCardToggled(toggle(chat.window, asked.htmlContent, true));
    await settle();

    assert.deepStrictEqual(chat.calls.at(-1), ['GetToolCallDetails', SESSION, 'answered', 'call-1']);
    assert.match(asked.htmlContent, /found/);
});

test('the card of an answered call moves to the message that asked, when that one is loaded later', async () => {
    const messages = [
        user('u'),
        assistant('asked', [{ callId: 'call-1', name: 'search', status: 3, approvalRequestId: 'r1', arguments: '{}' }]),
        { id: 'saved', role: 'assistant', content: '', toolCalls: [{ callId: 'call-1', name: 'search', status: 1, result: 'found' }] },
        assistant('a1'), assistant('a2'), assistant('a3'),
    ];
    const chat = await startChat({ hub: sessionHub(messages) });

    assert.deepStrictEqual(ids(chat.app), ['saved', 'a1', 'a2', 'a3']);

    chat.scrollToTop();
    await settle();

    // The message that only made the call again has nothing left to show.
    assert.deepStrictEqual(ids(chat.app), ['u', 'asked', 'a1', 'a2', 'a3']);
    assert.match(chat.app.messages[1].htmlContent, /found/);
});

test('a message keeps its key when others are added above it', async () => {
    const chat = await startChat({ hub: sessionHub(turns(30)) });
    const last = chat.app.messages.at(-1);
    const key = chat.app.messageKey(last);

    chat.scrollToTop();
    await settle();

    assert.strictEqual(chat.app.messageKey(chat.app.messages.at(-1)), key);
    assert.strictEqual(new Set(chat.app.messages.map(message => chat.app.messageKey(message))).size, 8);
});

test('the end of the conversation stays in view when the messages get less room, unless the user scrolled up', async () => {
    const chat = await startChat({ hub: sessionHub(turns(3)) });
    let height = 400;
    let resize = null;

    // jsdom has no layout: the container has 1000 pixels of messages and shows `height` of them.
    Object.defineProperty(chat.container, 'scrollHeight', { get: () => 1000 });
    Object.defineProperty(chat.container, 'clientHeight', { get: () => height });
    chat.window.ResizeObserver = class {
        constructor(callback) { resize = callback; }
        observe(element) { assert.strictEqual(element, chat.container); }
    };
    chat.window.CoreAIChatSurface.keepEndInView(chat.container);

    chat.container.scrollTop = 600;
    height = 250;
    resize();
    assert.strictEqual(chat.container.scrollTop, 1000);

    chat.container.scrollTop = 300;
    height = 100;
    resize();
    assert.strictEqual(chat.container.scrollTop, 300);
});

test('an empty session shows its initial prompt, and a session with messages does not', async () => {
    const empty = await startChat({ hub: sessionHub([]), initialPrompt: 'How can I help?' });
    assert.deepStrictEqual(Array.from(empty.app.messages, message => message.content), ['How can I help?']);

    const full = await startChat({ hub: sessionHub(turns(1)), initialPrompt: 'How can I help?' });
    assert.deepStrictEqual(Array.from(full.app.messages, message => message.content), ['u0', 'a0']);
});
