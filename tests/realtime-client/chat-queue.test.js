// While the AI answers, the user can send more messages. Each one waits as a card and is sent once the answer before it is
// complete, or at once with Send now, which stops that answer.
//
// Run with: node --test tests/realtime-client/chat-queue.test.js
const test = require('node:test');
const assert = require('node:assert');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');
const createDOMPurify = require('dompurify');

const assetsDirectory = path.join(__dirname, '../../src/Resources/CrestApps.AI.Resources/Assets/js');
const SESSION = 'session-1';
const STORAGE_KEY = 'crestapps-ai-chat-queue:session:' + SESSION;

// A page that is open asks the server again and again, so each test closes its own.
const openWindows = [];

test.afterEach(() => openWindows.splice(0).forEach(window => window.close()));

function readAsset(name) {
    return fs.readFileSync(path.join(assetsDirectory, name), 'utf8');
}

// Starts the chat with a Vue that only records the app it is given, and a hub whose streams the test writes.
// `client` is the chat of a session, or 'interaction' for the Chat Interactions page.
async function startChat({ client = 'chat', sessionId = SESSION, config = {}, stored = null, storage = {}, marker = null, withQueue = true, hub = {}, speed = 1 } = {}) {
    const isInteraction = client === 'interaction';
    const dom = new JSDOM(`<!doctype html><html><body>
        <div id="chat-container"><div id="placeholder"></div><div id="chat-app"></div></div>
        <div id="composer"><div id="row"><textarea id="chat-input" data-profile-id="profile-1"></textarea><button id="send-btn"></button></div></div>
        </body></html>`, { url: 'https://chat.example.test/admin', runScripts: 'outside-only' });
    const window = dom.window;

    openWindows.push(window);

    const runs = [];
    const calls = [];
    // What reaches the server, in order.
    const wire = [];
    const handlers = {};
    let definition = null;
    let app = null;

    const connection = {
        state: 'Connected',
        on: (name, handler) => { handlers[name] = handler; },
        onreconnecting() { },
        onreconnected() { },
        onclose() { },
        start: async () => { },
        stop: async () => { calls.push(['stop']); },
        send() { },
        invoke: async (name, ...parameters) => {
            calls.push([name, ...parameters]);
            wire.push(name);

            return hub[name] ? await hub[name](...parameters) : null;
        },
        stream: (name, ...parameters) => ({
            subscribe(observer) {
                const run = {
                    name,
                    text: name === 'RunAgent' ? parameters[0].messages[0]?.content : parameters[1],
                    input: parameters[0],
                    isStopped: false,
                    write: (type, evt) => observer.next({ type, ...evt }),
                    custom: (eventName, value) => observer.next({ type: 'CUSTOM', name: eventName, value }),
                    next: observer.next,
                    say(text) {
                        run.write('TEXT_MESSAGE_START', { messageId: 'a' + runs.length });
                        run.write('TEXT_MESSAGE_CONTENT', { messageId: 'a' + runs.length, delta: text });
                    },
                    async finish(outcome) {
                        run.write('RUN_FINISHED', { outcome });
                        observer.complete();
                        await settle();
                    },
                    async fail() {
                        observer.error(new Error('The connection was lost.'));
                        await settle();
                    },
                    observer,
                    // The text-only stream of a hub that writes parts of a message.
                    part: chunk => observer.next({ messageId: 'a' + runs.length, ...chunk }),
                    async complete() {
                        observer.complete();
                        await settle();
                    },
                };

                runs.push(run);
                wire.push('start: ' + run.text);

                return {
                    // The SignalR client sends the stop of a stream a moment later than it sends a new stream.
                    dispose() {
                        run.isStopped = true;
                        Promise.resolve().then(() => wire.push('stop: ' + run.text));
                    },
                };
            },
        }),
    };
    const builder = { withUrl: () => builder, withAutomaticReconnect: () => builder, build: () => connection };

    window.console = { error() { }, warn() { }, log() { } };
    window.marked = { use() { }, setOptions() { }, parse: text => text, Renderer: function () { } };
    window.DOMPurify = createDOMPurify(window);
    window.requestAnimationFrame = callback => callback();

    // The waits of seconds pass faster, so a test does not take that long.
    const setWindowTimeout = window.setTimeout;

    window.setTimeout = (callback, delay) => setWindowTimeout(callback, delay >= 1000 ? delay / speed : delay);

    window.signalR = { HubConnectionState: { Connected: 'Connected', Disconnected: 'Disconnected' }, HubConnectionBuilder: function () { return builder; } };
    window.Vue = {
        createApp(appDefinition) {
            definition = appDefinition;

            return { mount: () => ({}), unmount: () => definition.beforeUnmount.call(app) };
        },
    };

    if (stored) {
        window.sessionStorage.setItem(isInteraction ? STORAGE_KEY.replace('session:', 'interaction:') : STORAGE_KEY, JSON.stringify(stored.map((card, i) => ({ id: 'stored-' + i, ...(typeof card === 'string' ? { text: card } : card) }))));
    }

    for (const [key, value] of Object.entries(storage)) {
        window.sessionStorage.setItem(key, value);
    }

    if (marker) {
        window.sessionStorage.setItem('crestapps-agui-continue-run', JSON.stringify(marker));
    }

    window.eval(readAsset('chat-markers.js'));

    if (withQueue) {
        window.eval(readAsset('chat-queue.js'));
    }

    window.eval(readAsset(isInteraction ? 'chat-interaction.js' : 'ai-chat.js'));

    if (sessionId) {
        window.document.getElementById('chat-input').setAttribute(isInteraction ? 'data-item-id' : 'data-session-id', sessionId);
    }

    (isInteraction ? window.chatInteractionManager : window.coreAIChatManager).initialize({
        signalRHubUrl: '/hub',
        appElementSelector: '#chat-app',
        chatContainerElementSelector: '#chat-container',
        inputElementSelector: '#chat-input',
        sendButtonElementSelector: '#send-btn',
        placeholderElementSelector: '#placeholder',
        messageTemplate: '<div></div>',
        ...config,
    });

    app = Object.assign({ $el: window.document.body, $nextTick: callback => callback() }, definition.data());

    for (const [key, method] of Object.entries(definition.methods)) {
        app[key] = method.bind(app);
    }

    Object.defineProperty(app, 'lastAssistantIndex', { get: () => definition.computed.lastAssistantIndex.call(app) });

    await app.startConnection();
    assert.notStrictEqual(app.initializeApp(), false, 'the chat did not start');
    await settle();

    const document = window.document;
    const input = document.getElementById('chat-input');
    const chat = {
        app,
        calls,
        definition,
        document,
        handlers,
        input,
        runs,
        wire,
        window,
        button: document.getElementById('send-btn'),
        addButton: document.querySelector('.ai-chat-queue-add'),
        container: document.querySelector('.ai-chat-queue'),
        type(text) {
            input.value = text;
            input.dispatchEvent(new window.Event('input'));
        },
        async send(text) {
            chat.type(text);
            input.dispatchEvent(new window.KeyboardEvent('keydown', { key: 'Enter', cancelable: true }));
            await settle();
        },
        cards: () => Array.from(document.querySelectorAll('.ai-chat-queue-card')),
        texts: () => Array.from(document.querySelectorAll('.ai-chat-queue-text'), element => element.textContent),
        async click(index, selector) {
            chat.cards()[index].querySelector(selector).click();
            await settle();
        },
        sendNow: index => chat.click(index, '.ai-chat-queue-send'),
        async stop() {
            chat.button.click();
            await settle();
        },
        labels: () => Array.from(document.querySelectorAll('.ai-chat-queue-label'), element => element.textContent),
        invoked: name => calls.filter(call => call[0] === name),
        stored: () => JSON.parse(window.sessionStorage.getItem(STORAGE_KEY) || '[]').map(card => card.text),
        sent: () => runs.map(run => run.text),
        transcript: () => Array.from(app.messages.filter(message => message.role !== 'indicator'), message => `${message.role}: ${message.content}`),
    };

    return chat;
}

// Long enough for a few timers in a row, which take up to 16 ms each on Windows.
function settle() {
    return new Promise(resolve => setTimeout(resolve, 40));
}

test('messages sent while the AI answers wait as cards, and go in order', async () => {
    const chat = await startChat();

    await chat.send('first');
    chat.runs[0].say('Answer one');

    assert.ok(!chat.input.disabled, 'the message box takes the next message');

    await chat.send('second');
    await chat.send('third');

    assert.deepStrictEqual(chat.texts(), ['second', 'third']);
    assert.deepStrictEqual(chat.sent(), ['first']);
    assert.strictEqual(chat.input.value, '');
    assert.strictEqual(chat.container.nextElementSibling.id, 'row', 'the cards are right above the message box');

    await chat.runs[0].finish();
    assert.deepStrictEqual(chat.sent(), ['first', 'second']);
    assert.deepStrictEqual(chat.texts(), ['third']);

    chat.runs[1].say('Answer two');
    await chat.runs[1].finish();
    assert.deepStrictEqual(chat.sent(), ['first', 'second', 'third']);
    assert.ok(chat.container.hidden);
    assert.deepStrictEqual(chat.transcript(), ['user: first', 'assistant: Answer one', 'user: second', 'assistant: Answer two', 'user: third']);
});

test('a card shows its text as text, and its button says what it sends', async () => {
    const chat = await startChat();

    await chat.send('first');
    await chat.send('<img src=x onerror=alert(1)>');

    const card = chat.cards()[0];
    assert.strictEqual(card.querySelector('img'), null);
    assert.strictEqual(card.querySelector('.ai-chat-queue-text').textContent, '<img src=x onerror=alert(1)>');
    assert.strictEqual(card.querySelector('.ai-chat-queue-label').textContent, 'Queued');
    assert.match(card.querySelector('.ai-chat-queue-send').getAttribute('aria-label'), /^Send now, queued message: </);
    assert.ok(chat.container.hasAttribute('data-webmcp-ignore'));
});

test('Stop stays in place while the user types, next to a button that adds to the queue', async () => {
    const chat = await startChat();

    await chat.send('first');
    assert.ok(chat.addButton.hidden);

    chat.type('second');
    assert.ok(!chat.addButton.hidden);
    assert.ok(!chat.button.disabled);

    chat.type('');
    assert.ok(chat.addButton.hidden);
    assert.ok(!chat.button.disabled, 'an empty message box must not take Stop away');

    chat.type('second');
    chat.addButton.click();
    assert.deepStrictEqual(chat.texts(), ['second']);
    assert.ok(chat.addButton.hidden);
});

test('Send now stops the answer, sends that message, and leaves the others in order', async () => {
    const chat = await startChat();

    await chat.send('first');
    chat.runs[0].say('Half an answ');
    await chat.send('second');
    await chat.send('third');
    await chat.send('fourth');
    chat.type('a draft');

    await chat.sendNow(1);

    assert.ok(chat.runs[0].isStopped);
    assert.deepStrictEqual(chat.sent(), ['first', 'third']);
    assert.deepStrictEqual(chat.texts(), ['second', 'fourth']);
    assert.strictEqual(chat.input.value, 'a draft', 'what the user is typing stays');
    assert.ok(chat.app.messages[1].isStopped);
    assert.ok(!chat.app.messages[1].isStreaming);

    // What the stopped run still sends is not part of anything.
    chat.runs[0].write('TEXT_MESSAGE_CONTENT', { messageId: 'a1', delta: 'er' });
    assert.strictEqual(chat.app.messages[1].content, 'Half an answ');

    await chat.runs[1].finish();
    assert.deepStrictEqual(chat.sent(), ['first', 'third', 'second']);
});

test('Send now waits until the running message has a session, or stopping would lose it', async () => {
    const chat = await startChat({ sessionId: null });

    await chat.send('first');
    await chat.send('second');
    await chat.sendNow(0);

    assert.deepStrictEqual(chat.sent(), ['first']);
    assert.strictEqual(chat.cards()[0].querySelector('.ai-chat-queue-label').textContent, 'Sending…');

    chat.runs[0].write('RUN_STARTED', { threadId: SESSION });
    await settle();

    assert.deepStrictEqual(chat.sent(), ['first', 'second']);
    assert.strictEqual(chat.runs[1].input.threadId, SESSION);
});

test('Stop pauses the queue until the user sends something', async () => {
    const chat = await startChat();

    await chat.send('first');
    chat.runs[0].say('Half');
    await chat.send('second');
    await chat.send('third');
    await chat.stop();

    assert.deepStrictEqual(chat.sent(), ['first']);
    assert.deepStrictEqual(chat.texts(), ['second', 'third']);
    assert.ok(!chat.container.querySelector('.ai-chat-queue-status').hidden);

    await chat.send('instead');
    assert.deepStrictEqual(chat.sent(), ['first', 'instead']);
    assert.ok(chat.container.querySelector('.ai-chat-queue-status').hidden);

    await chat.runs[1].finish();
    assert.deepStrictEqual(chat.sent(), ['first', 'instead', 'second']);
});

test('Stop keeps an answer that only called tools so far, with the call marked as stopped', async () => {
    const chat = await startChat();

    await chat.send('first');
    chat.runs[0].write('TOOL_CALL_START', { toolCallId: 'c1', toolCallName: 'find_order', parentMessageId: 'a1' });
    chat.runs[0].write('TOOL_CALL_RESULT', { toolCallId: 'c1', content: 'found' });
    chat.runs[0].write('TOOL_CALL_START', { toolCallId: 'c2', toolCallName: 'ship_order', parentMessageId: 'a1' });
    await chat.stop();

    assert.deepStrictEqual(Array.from(chat.app.messages[1].toolCalls, call => call.status), ['completed', 'stopped']);
    assert.match(chat.app.messages[1].htmlContent, /Stopped/);
});

test('Stop keeps a call that failed as failed', async () => {
    const chat = await startChat();

    await chat.send('first');
    chat.runs[0].write('TOOL_CALL_START', { toolCallId: 'c1', toolCallName: 'find_order', parentMessageId: 'a1' });
    chat.runs[0].write('TOOL_CALL_RESULT', { toolCallId: 'c1', content: 'No such order.', metadata: { failed: true } });
    chat.runs[0].write('TOOL_CALL_START', { toolCallId: 'c2', toolCallName: 'ship_order', parentMessageId: 'a1' });
    await chat.stop();

    assert.deepStrictEqual(Array.from(chat.app.messages[1].toolCalls, call => call.status), ['failed', 'stopped']);
});

test('a card can be edited and removed', async () => {
    const chat = await startChat();

    await chat.send('first');
    await chat.send('second');
    await chat.send('third');

    await chat.click(0, '.ai-chat-queue-edit');
    const editor = chat.cards()[0].querySelector('textarea');
    assert.strictEqual(editor.value, 'second');

    // The answer ends in the middle of the edit: the message must not go as it was, nor the one after it before it.
    await chat.runs[0].finish();
    assert.deepStrictEqual(chat.sent(), ['first']);

    await chat.click(1, '.ai-chat-queue-remove');
    assert.strictEqual(chat.cards().length, 1);

    editor.value = 'second, changed';
    editor.dispatchEvent(new chat.window.KeyboardEvent('keydown', { key: 'Enter', cancelable: true }));
    await settle();
    assert.deepStrictEqual(chat.sent(), ['first', 'second, changed']);
    assert.strictEqual(chat.cards().length, 0);
});

test('the queue waits while an action waits for the user, and goes on after the answer', async () => {
    const chat = await startChat();

    await chat.send('first');
    await chat.send('second');
    chat.runs[0].write('TOOL_CALL_START', { toolCallId: 'c1', toolCallName: 'delete_order', parentMessageId: 'a1' });
    await chat.runs[0].finish({ type: 'interrupt', interrupts: [{ id: 'i1', toolCallId: 'c1' }] });

    assert.deepStrictEqual(chat.sent(), ['first']);
    assert.deepStrictEqual(chat.texts(), ['second']);

    const card = chat.document.createElement('div');
    card.innerHTML = chat.app.messages[1].htmlContent;
    chat.app.answerApproval('i1', true);
    await settle();
    assert.strictEqual(chat.runs[1].input.resume.length, 1);
    assert.deepStrictEqual(chat.texts(), ['second']);

    chat.runs[1].say('Deleted.');
    await chat.runs[1].finish();
    assert.strictEqual(chat.runs[2].text, 'second');
});

test('the card that asks shows the sentence the server wrote, as text, above the arguments', async () => {
    const chat = await startChat();
    const summary = 'Delete the page "<img src=x onerror=alert(1)> & more"';

    await chat.send('first');
    chat.runs[0].write('TOOL_CALL_START', { toolCallId: 'c1', toolCallName: 'delete_page', parentMessageId: 'a1' });
    chat.runs[0].write('TOOL_CALL_ARGS', { toolCallId: 'c1', delta: '{"pageId":"4x8k2m"}' });
    chat.runs[0].write('TOOL_CALL_START', { toolCallId: 'c2', toolCallName: 'delete_file', parentMessageId: 'a1' });
    chat.runs[0].write('TOOL_CALL_ARGS', { toolCallId: 'c2', delta: '{"fileId":"9q3w6t"}' });
    await chat.runs[0].finish({
        type: 'interrupt',
        interrupts: [{ id: 'i1', toolCallId: 'c1', metadata: { approvalSummary: summary } }, { id: 'i2', toolCallId: 'c2', metadata: {} }],
    });

    const card = chat.document.createElement('div');
    card.innerHTML = chat.app.messages[1].htmlContent;
    const [page, file] = card.querySelectorAll('.ai-chat-agui-tool');
    const sentence = page.querySelector('.ai-chat-agui-tool-approval-summary');

    assert.strictEqual(sentence.textContent, summary);
    assert.strictEqual(sentence.children.length, 0);
    assert.match(page.querySelector('.ai-chat-agui-tool-fields').textContent, /Page id.*4x8k2m/);

    // It is part of the question, so the arguments are above it and never push it out of view.
    const question = sentence.parentElement;

    assert.ok(question.classList.contains('ai-chat-agui-approval'));
    assert.strictEqual(question.getAttribute('role'), 'group');
    assert.strictEqual(question.getAttribute('aria-label'), 'Allow this action?');
    assert.ok([...question.querySelectorAll('button')].every(button => button.parentElement === question));

    // A screen reader hears what waits for an answer.
    await new Promise(resolve => setTimeout(resolve, 150));
    assert.strictEqual(chat.document.querySelector('.ai-chat-announcer[role="status"]').textContent, `Waiting for your answer: ${summary}, Delete file`);

    // A tool that writes none keeps the card with its arguments alone.
    assert.strictEqual(file.querySelector('.ai-chat-agui-tool-approval-summary'), null);
    assert.match(file.textContent, /File id.*9q3w6t/);
});

test('the card of a call about several records lists them in an element of its own, and only the sentence is announced', async () => {
    const chat = await startChat();

    await chat.send('first');
    chat.runs[0].write('TOOL_CALL_START', { toolCallId: 'c1', toolCallName: 'send_reminders', parentMessageId: 'a1' });
    await chat.runs[0].finish({
        type: 'interrupt',
        interrupts: [{ id: 'i1', toolCallId: 'c1', metadata: { approvalSummary: 'Send 2 reminders\nINV-1: <b>Dana</b>\nINV-2: Omar' } }],
    });

    const card = chat.document.createElement('div');
    card.innerHTML = chat.app.messages[1].htmlContent;
    const list = card.querySelector('.ai-chat-agui-approval > .ai-chat-agui-tool-approval-items');

    assert.strictEqual(card.querySelector('.ai-chat-agui-tool-approval-summary').textContent, 'Send 2 reminders');
    assert.deepStrictEqual([...list.children].map(item => item.textContent), ['INV-1: <b>Dana</b>', 'INV-2: Omar']);
    assert.strictEqual(list.getAttribute('tabindex'), '0');
    assert.strictEqual(list.getAttribute('aria-label'), 'Send 2 reminders');

    await new Promise(resolve => setTimeout(resolve, 150));
    assert.strictEqual(chat.document.querySelector('.ai-chat-announcer[role="status"]').textContent, 'Waiting for your answer: Send 2 reminders');
});

test('the queue is paused by an answer that failed', async () => {
    for (const fail of [
        run => run.fail(),
        async run => { run.write('RUN_ERROR', { message: 'Too many messages.' }); run.observer.complete(); await settle(); },
        run => { run.custom('crestapps.turn_failed', { messageId: 'a1' }); run.say('Something went wrong.'); return run.finish(); },
    ]) {
        const chat = await startChat();

        await chat.send('first');
        await chat.send('second');
        await fail(chat.runs[0]);

        assert.deepStrictEqual(chat.sent(), ['first']);
        assert.deepStrictEqual(chat.texts(), ['second']);

        await chat.sendNow(0);
        assert.deepStrictEqual(chat.sent(), ['first', 'second']);
    }
});

test('the queue waits while a voice session is live', async () => {
    const chat = await startChat();

    await chat.send('first');
    await chat.send('second');
    chat.app.isConversationMode = true;
    await chat.runs[0].finish();
    assert.deepStrictEqual(chat.sent(), ['first']);

    chat.app.isConversationMode = false;
    chat.definition.watch.isConversationMode.call(chat.app, false);
    await settle();
    assert.deepStrictEqual(chat.sent(), ['first', 'second']);
});

test('the cards come back after a reload, and wait for the user', async () => {
    const chat = await startChat({ stored: ['second', 'third'] });

    assert.deepStrictEqual(chat.texts(), ['second', 'third']);
    assert.deepStrictEqual(chat.sent(), []);
    assert.ok(!chat.container.querySelector('.ai-chat-queue-status').hidden);

    await chat.sendNow(1);
    assert.deepStrictEqual(chat.sent(), ['third']);
    assert.deepStrictEqual(chat.stored(), ['second']);
});

test('the cards go on by themselves in a page the agent opened', async () => {
    const chat = await startChat({ stored: ['second'], marker: { sessionId: SESSION, depth: 1, at: Date.now() } });

    assert.ok(chat.container.querySelector('.ai-chat-queue-status').hidden);

    chat.handlers.LoadSession({ sessionId: SESSION, messages: [{ id: 'u1', role: 'user', content: 'first' }, { id: 'a1', role: 'assistant', content: 'Opening it.', continuesOnNextPage: true }] });
    await settle();
    assert.strictEqual(chat.runs[0].input.forwardedProps.continueRun, true);
    assert.deepStrictEqual(chat.texts(), ['second']);

    chat.runs[0].say('Here it is.');
    await chat.runs[0].finish();
    assert.strictEqual(chat.runs[1].text, 'second');
});

test('an answer that opens another page does not send the next message', async () => {
    const chat = await startChat();

    await chat.send('first');
    await chat.send('second');
    chat.runs[0].write('TOOL_CALL_START', { toolCallId: 'c1', toolCallName: 'page_navigate', parentMessageId: 'a1' });
    chat.runs[0].write('TOOL_CALL_RESULT', { toolCallId: 'c1', content: 'ok' });
    chat.runs[0].custom('crestapps.continues_on_next_page', { messageId: 'a1' });
    await chat.runs[0].finish();

    assert.deepStrictEqual(chat.sent(), ['first']);
    assert.deepStrictEqual(chat.stored(), ['second']);
});

test('the queue belongs to its session', async () => {
    const chat = await startChat({ sessionId: null });

    await chat.send('first');
    await chat.send('second');
    assert.deepStrictEqual(chat.stored(), []);

    chat.runs[0].write('RUN_STARTED', { threadId: SESSION });
    assert.deepStrictEqual(chat.texts(), ['second']);
    assert.deepStrictEqual(chat.stored(), ['second']);

    chat.app.resetSession();
    assert.deepStrictEqual(chat.texts(), []);
    assert.deepStrictEqual(chat.stored(), ['second']);

    chat.app.initializeSession(SESSION, true);
    assert.deepStrictEqual(chat.texts(), ['second']);
});

test('the text-only stream has the queue too', async () => {
    const chat = await startChat({ config: { protocol: 'legacy' } });

    await chat.send('first');
    chat.runs[0].next({ sessionId: SESSION, messageId: 'a1', content: 'Half' });
    await chat.send('second');
    await chat.send('third');
    await chat.sendNow(1);
    assert.ok(chat.runs[0].isStopped);
    assert.deepStrictEqual(chat.sent(), ['first', 'third']);
    assert.ok(chat.app.messages[1].isStopped);

    chat.handlers.ReceiveError('Too many messages.');
    chat.runs[1].observer.complete();
    await settle();
    assert.deepStrictEqual(chat.sent(), ['first', 'third']);
    assert.deepStrictEqual(chat.texts(), ['second']);
});

test('Chat Interactions has the same queue', async () => {
    const chat = await startChat({ client: 'interaction' });

    await chat.send('first');
    chat.runs[0].part({ content: 'Half' });
    await chat.send('second');
    await chat.send('third');
    await chat.send('fourth');
    assert.deepStrictEqual(chat.texts(), ['second', 'third', 'fourth']);
    assert.deepStrictEqual(chat.sent(), ['first']);

    await chat.sendNow(1);
    assert.ok(chat.runs[0].isStopped);
    assert.ok(chat.app.messages[1].isStopped);
    assert.deepStrictEqual(chat.sent(), ['first', 'third']);
    assert.deepStrictEqual(chat.texts(), ['second', 'fourth']);

    chat.runs[1].part({ content: 'Answer' });
    await chat.runs[1].complete();
    assert.deepStrictEqual(chat.sent(), ['first', 'third', 'second']);

    // Stop pauses the queue, and typing during an answer does not take Stop away.
    chat.type('');
    assert.ok(!chat.button.disabled);
    await chat.stop();
    assert.ok(chat.runs[2].isStopped);
    assert.deepStrictEqual(chat.sent(), ['first', 'third', 'second']);
    assert.deepStrictEqual(chat.texts(), ['fourth']);
    assert.ok(!chat.container.querySelector('.ai-chat-queue-status').hidden);

    await chat.send('fifth');
    chat.runs[3].part({ content: 'Something went wrong.', isError: true });
    await chat.runs[3].complete();
    assert.deepStrictEqual(chat.texts(), ['fourth'], 'an answer that failed pauses the queue');
});

for (const client of ['chat', 'interaction']) {
    test(`Send now reaches the server after the stop of the answer before it (${client})`, async () => {
        // The server makes a new turn wait for one that is being stopped, so it has to know about the stop first.
        const chat = await startChat({ client });

        await chat.send('first');

        if (client === 'chat') {
            chat.runs[0].say('Half');
        } else {
            chat.runs[0].part({ content: 'Half' });
        }

        await chat.send('second');
        await chat.sendNow(0);

        assert.deepStrictEqual(chat.wire.filter(entry => entry !== 'SteerRun').slice(-3), ['start: first', 'stop: first', 'start: second']);
    });
}

// Starts a turn that works through a tool call, with messages in the queue.
async function startToolWork(options, ...queued) {
    const chat = await startChat({ ...options, hub: { SteerRun: () => ({ isAccepted: true }), WithdrawSteer: () => false, ...options?.hub } });

    await chat.send('first');
    chat.runs[0].write('RUN_STARTED', { threadId: SESSION });
    chat.runs[0].custom('crestapps.assistant_message', { messageId: 'part-1' });
    chat.runs[0].write('TOOL_CALL_START', { toolCallId: 'c1', toolCallName: 'work', parentMessageId: 'part-1' });

    for (const text of queued) {
        await chat.send(text);
    }

    return chat;
}

function applied(...cards) {
    return { messages: cards.map(([steerId, content]) => ({ steerId, content, messageId: 'saved-' + steerId })) };
}

test('Send now during tool work gives the message to the running answer, which shows it where it joined', async () => {
    const chat = await startToolWork({}, 'second', 'third');
    const run = chat.runs[0];

    await chat.sendNow(1);

    const [, sessionId, cardId, text] = chat.invoked('SteerRun')[0];

    assert.deepStrictEqual([sessionId, text], [SESSION, 'third']);
    assert.ok(!run.isStopped, 'the answer goes on');
    assert.deepStrictEqual(chat.labels(), ['Queued', 'Sending at the next step']);
    assert.ok(chat.cards()[1].querySelector('.ai-chat-queue-send').disabled);
    assert.ok(chat.cards()[1].querySelector('.ai-chat-queue-edit').disabled);

    run.write('TOOL_CALL_RESULT', { toolCallId: 'c1', content: 'done' });
    run.custom('crestapps.steer_applied', applied([cardId, 'third']));
    await settle();
    assert.deepStrictEqual(chat.texts(), ['second']);

    run.custom('crestapps.assistant_message', { messageId: 'part-2' });
    run.write('TOOL_CALL_START', { toolCallId: 'c2', toolCallName: 'work', parentMessageId: 'part-2' });
    run.write('TOOL_CALL_RESULT', { toolCallId: 'c2', content: 'done' });
    run.say('Done.');
    assert.deepStrictEqual(chat.transcript(), ['user: first', 'assistant: ', 'user: third', 'assistant: Done.']);
    assert.deepStrictEqual(Array.from(chat.app.messages, message => message.id).slice(1), ['part-1', 'saved-' + cardId, 'part-2']);
    assert.deepStrictEqual(Array.from(chat.app.messages[1].toolCalls, call => call.id), ['c1']);
    assert.deepStrictEqual(Array.from(chat.app.messages[3].toolCalls, call => call.id), ['c2']);
    assert.ok(!chat.app.messages[1].isStreaming && !chat.app.messages[1].isStopped);

    // The message the user did not click waited for the whole turn.
    assert.deepStrictEqual(chat.sent(), ['first']);
    await run.finish();
    assert.deepStrictEqual(chat.sent(), ['first', 'second']);
});

test('Send now stops the answer when it cannot take the message', async () => {
    // The assistant is writing.
    let chat = await startToolWork({}, 'second');

    chat.runs[0].write('TOOL_CALL_RESULT', { toolCallId: 'c1', content: 'done' });
    chat.runs[0].say('Half');
    await chat.sendNow(0);
    assert.strictEqual(chat.invoked('SteerRun').length, 0);
    assert.ok(chat.runs[0].isStopped);
    assert.deepStrictEqual(chat.sent(), ['first', 'second']);

    // The server says no.
    chat = await startToolWork({ hub: { SteerRun: () => ({ isAccepted: false }) } }, 'second');
    await chat.sendNow(0);
    assert.ok(chat.runs[0].isStopped);
    assert.deepStrictEqual(chat.sent(), ['first', 'second']);

    // An older server, which is asked once.
    chat = await startToolWork({
        hub: {
            SteerRun() {
                throw new Error("Failed to invoke 'SteerRun' due to an error on the server. HubException: Method does not exist.");
            },
        },
    }, 'second', 'third');
    await chat.sendNow(0);
    assert.ok(chat.runs[0].isStopped);
    chat.runs[1].write('TOOL_CALL_START', { toolCallId: 'c2', toolCallName: 'work' });
    await chat.sendNow(0);
    assert.deepStrictEqual(chat.sent(), ['first', 'second', 'third']);
    assert.strictEqual(chat.invoked('SteerRun').length, 1);
});

test('a message the server refuses stays with the reason, and holds nothing up', async () => {
    const chat = await startToolWork({ hub: { SteerRun: () => ({ isAccepted: false, errorMessage: 'That is not allowed.' }) } }, 'second', 'third');

    await chat.sendNow(0);
    assert.ok(!chat.runs[0].isStopped);
    assert.deepStrictEqual(chat.labels(), ['Not sent', 'Queued']);
    assert.strictEqual(chat.cards()[0].querySelector('.ai-chat-queue-error').textContent, 'That is not allowed.');

    await chat.runs[0].finish();
    assert.deepStrictEqual(chat.sent(), ['first', 'third']);
    await chat.runs[1].finish();
    assert.deepStrictEqual(chat.sent(), ['first', 'third'], 'it is not sent by itself');

    // The user changes it, and then it goes like any other.
    await chat.click(0, '.ai-chat-queue-edit');
    chat.document.querySelector('.ai-chat-queue-input').value = 'second, politely';
    await chat.click(0, '.ai-chat-queue-editor .btn-primary');
    assert.deepStrictEqual(chat.sent(), ['first', 'third', 'second, politely']);
});

for (const ending of ['finished', 'approval', 'failed']) {
    test(`a message the answer ends without goes next, once (${ending})`, async () => {
        const chat = await startToolWork({}, 'second', 'third');
        const run = chat.runs[0];

        await chat.sendNow(1);
        run.custom('crestapps.steer_not_applied', { steerIds: [chat.invoked('SteerRun')[0][2]] });
        await settle();
        assert.deepStrictEqual(chat.sent(), ['first'], 'the answer is not over yet');

        if (ending === 'approval') {
            await run.finish({ type: 'interrupt', interrupts: [{ id: 'approval-1', toolCallId: 'c1' }] });
        } else {
            if (ending === 'failed') {
                run.custom('crestapps.turn_failed', {});
            }

            await run.finish();
        }

        assert.deepStrictEqual(chat.sent(), ['first', 'third']);
        assert.deepStrictEqual(chat.texts(), ['second']);
        assert.strictEqual(chat.invoked('WithdrawSteer').length, 0);

        await chat.runs[1].finish();
        assert.deepStrictEqual(chat.sent(), ['first', 'third', 'second']);
    });
}

test('what became of a message can be known before the server answers the request that sent it', async () => {
    let accept = null;
    const chat = await startToolWork({ hub: { SteerRun: () => new Promise(resolve => { accept = resolve; }) } }, 'second');

    await chat.sendNow(0);
    chat.runs[0].custom('crestapps.steer_applied', applied([chat.invoked('SteerRun')[0][2], 'second']));
    accept({ isAccepted: true });
    await settle();
    await chat.runs[0].finish();
    assert.deepStrictEqual(chat.sent(), ['first']);
    assert.deepStrictEqual(chat.transcript(), ['user: first', 'assistant: ', 'user: second']);
});

for (const isApplied of [false, true]) {
    test(`Stop finds out what became of the message (${isApplied ? 'it joined the answer' : 'it did not join it'})`, async () => {
        const chat = await startToolWork({ hub: { WithdrawSteer: () => isApplied } }, 'second', 'third');

        await chat.sendNow(1);
        await chat.stop();

        // The server is asked once it knows about the stop.
        assert.deepStrictEqual(chat.wire.slice(-3), ['SteerRun', 'stop: first', 'WithdrawSteer']);
        assert.deepStrictEqual(chat.invoked('WithdrawSteer')[0].slice(1), chat.invoked('SteerRun')[0].slice(1, 3));
        assert.deepStrictEqual(chat.sent(), ['first'], 'nothing goes by itself');

        if (isApplied) {
            assert.deepStrictEqual(chat.texts(), ['second']);
            assert.deepStrictEqual(chat.transcript(), ['user: first', 'assistant: ', 'user: third']);
        } else {
            assert.deepStrictEqual(chat.texts(), ['third', 'second'], 'first in line');
            assert.deepStrictEqual(chat.labels(), ['Queued', 'Queued']);
            await chat.sendNow(0);
            assert.deepStrictEqual(chat.sent(), ['first', 'third']);
        }
    });
}

test('without an answer of the server the message is not sent, and the server is asked again', async () => {
    let isConnected = false;
    const chat = await startToolWork({
        hub: {
            WithdrawSteer() {
                if (!isConnected) {
                    throw new Error('Cannot send data if the connection is not in the Connected State.');
                }

                return false;
            },
        },
    }, 'second');
    const setTimeoutOfPage = chat.window.setTimeout.bind(chat.window);

    chat.window.setTimeout = (callback, delay) => setTimeoutOfPage(callback, Math.min(delay, 5));
    await chat.sendNow(0);
    await chat.runs[0].fail();
    await settle();
    assert.ok(chat.invoked('WithdrawSteer').length > 1);
    assert.deepStrictEqual(chat.labels(), ['Sending…']);
    assert.deepStrictEqual(chat.sent(), ['first']);

    isConnected = true;
    await settle();
    assert.deepStrictEqual(chat.labels(), ['Queued']);
    assert.deepStrictEqual(chat.sent(), ['first'], 'a lost connection pauses the queue');
});

test('each attempt to give a message to the answer has its own id', async () => {
    const replies = [];
    const chat = await startToolWork({ hub: { SteerRun: () => new Promise(resolve => { replies.push(resolve); }) } }, 'second');

    // The server still checks the message when the user stops the answer, so it says it never had it.
    await chat.sendNow(0);
    await chat.stop();
    assert.deepStrictEqual(chat.labels(), ['Queued']);

    await chat.send('third');
    chat.runs[1].write('TOOL_CALL_START', { toolCallId: 'c2', toolCallName: 'work' });
    await chat.sendNow(0);

    const [first, second] = chat.invoked('SteerRun').map(call => call[2]);

    assert.notStrictEqual(first, second);
    assert.strictEqual(chat.invoked('WithdrawSteer')[0][2], first);

    // The reply to the first attempt says nothing about the second.
    replies[0]({ isAccepted: false });
    await settle();
    assert.ok(!chat.runs[1].isStopped);
    assert.deepStrictEqual(chat.labels(), ['Sending at the next step']);

    replies[1]({ isAccepted: true });
    chat.runs[1].custom('crestapps.steer_applied', applied([second, 'second']));
    await settle();
    assert.deepStrictEqual(chat.texts(), []);
});

test('a message the server has can be removed', async () => {
    const chat = await startToolWork({}, 'second');

    await chat.sendNow(0);
    await chat.click(0, '.ai-chat-queue-remove');
    assert.strictEqual(chat.invoked('WithdrawSteer').length, 1);
    assert.deepStrictEqual(chat.texts(), []);
    await chat.runs[0].finish();
    assert.deepStrictEqual(chat.sent(), ['first']);
});

for (const isApplied of [false, true]) {
    test(`a page the agent opened finds out what became of the message (${isApplied ? 'it joined the answer' : 'it did not join it'})`, async () => {
        const chat = await startChat({
            stored: ['second', { text: 'third', state: 'steering', steerId: 'attempt-1' }],
            marker: { sessionId: SESSION, depth: 1, at: Date.now() },
            hub: { WithdrawSteer: () => isApplied },
        });

        chat.app.addMessage({ id: 'part-1', role: 'assistant', content: 'Opening the page.', continuesOnNextPage: true });
        chat.app.continueRunOnThisPage({ sessionId: SESSION, messages: [chat.app.messages.at(-1)] });
        await settle();

        assert.strictEqual(chat.runs.length, 1);
        assert.strictEqual(chat.invoked('WithdrawSteer')[0][2], 'attempt-1');

        if (isApplied) {
            assert.ok(chat.runs[0].input.forwardedProps.continueRun, 'the answer goes on');
            assert.deepStrictEqual(chat.texts(), ['second']);
        } else {
            assert.ok(!chat.runs[0].input.forwardedProps.continueRun, 'the message goes instead');
            assert.deepStrictEqual(chat.sent(), ['third']);
        }

        await chat.runs[0].finish();
        assert.deepStrictEqual(chat.sent().slice(1), ['second']);
    });
}

test('after a plain reload a message the server had waits for the user', async () => {
    const chat = await startChat({ stored: ['second', { text: 'third', state: 'steering' }], hub: { WithdrawSteer: () => false } });

    await settle();
    assert.deepStrictEqual(chat.labels(), ['Queued', 'Queued']);
    assert.deepStrictEqual(chat.sent(), []);
    assert.ok(!chat.container.querySelector('.ai-chat-queue-status').hidden);
});

test('Chat Interactions gives a message to the running answer too', async () => {
    const chat = await startChat({ client: 'interaction', hub: { SteerRun: () => ({ isAccepted: true }) } });

    await chat.send('first');
    chat.runs[0].part({ content: 'Let me look.' });
    await chat.send('second');
    await chat.send('third');
    await chat.sendNow(1);

    const cardId = chat.invoked('SteerRun')[0][2];

    assert.ok(!chat.runs[0].isStopped);
    chat.runs[0].part({ appliedSteers: [{ steerId: cardId, messageId: 'saved', content: 'third' }] });
    chat.runs[0].part({ content: 'Done.' });
    assert.deepStrictEqual(chat.transcript(), ['user: first', 'assistant: Let me look.', 'user: third', 'assistant: Done.']);
    assert.deepStrictEqual(chat.texts(), ['second']);

    await chat.sendNow(0);
    chat.runs[0].part({ notAppliedSteerIds: [chat.invoked('SteerRun')[1][2]] });
    await chat.runs[0].complete();
    assert.deepStrictEqual(chat.sent(), ['first', 'second']);
    assert.deepStrictEqual(chat.transcript().slice(-1), ['user: second']);
});

test('clearing the history of an interaction reaches the server after the stop of its answer', async () => {
    const chat = await startChat({ client: 'interaction' });

    chat.window.confirm = () => true;
    await chat.send('first');
    chat.runs[0].part({ content: 'Half' });
    chat.app.clearHistory(SESSION);
    await settle();

    assert.deepStrictEqual(chat.wire.slice(-3), ['start: first', 'stop: first', 'ClearHistory']);
});

test('Chat Interactions sends one message when the user presses Enter twice while the settings are saved', async () => {
    const chat = await startChat({ client: 'interaction', hub: { SaveSettings: () => settle() } });

    chat.app.settingsDirty = true;
    await Promise.all([chat.send('first'), chat.send('second')]);
    await settle();
    await settle();

    assert.deepStrictEqual(chat.sent(), ['first']);
    assert.deepStrictEqual(chat.texts(), ['second']);
});

test('a chat with one answer at a time, or without the script, takes one message at a time', async () => {
    for (const options of [{ config: { singleResponseMode: true } }, { withQueue: false }]) {
        const chat = await startChat(options);

        assert.strictEqual(chat.container, null);
        await chat.send('first');
        assert.ok(chat.input.disabled);

        await chat.send('second');
        assert.deepStrictEqual(chat.sent(), ['first']);

        await chat.stop();
        assert.ok(chat.runs[0].isStopped);
        assert.ok(!chat.input.disabled);
    }
});

// An answer goes on on the server when its page is gone. These tests load the page that takes over.
//
// `server.isAnswering` is what the server says about such an answer. Ending it shows the page what was saved.
async function startAfterReload({ client = 'chat', queued = [], leftAt = Date.now(), isAnswering = true, isStopSlow = false, messages, ...options } = {}) {
    const isInteraction = client === 'interaction';
    const server = {
        isAnswering,
        messages: messages ?? [{ id: 'u1', role: 'user', content: 'first' }],
        load() {
            if (isInteraction) {
                chat.handlers.LoadInteraction({ itemId: SESSION, messages: server.messages });
            } else {
                chat.handlers.LoadSession({ sessionId: SESSION, messages: server.messages });
            }
        },
        async end(message, isTold = true) {
            server.isAnswering = false;

            if (message) {
                server.messages = server.messages.concat(message);
            }

            if (isTold && isInteraction) {
                chat.handlers.AnswerEnded(SESSION);
            } else if (isTold) {
                chat.handlers.LoadSession({ sessionId: SESSION, messages: server.messages, hasEarlierMessages: false });
            }

            await settle();
        },
    };
    let chat = null;

    chat = await startChat({
        client,
        stored: queued.map(card => ({ ...(typeof card === 'string' ? { text: card } : card), ...(leftAt ? { leftAt } : {}) })),
        hub: {
            WatchAnswer: () => server.isAnswering,
            StopAnswer: () => { server.isStopAsked = true; },
            LoadSession: () => server.load(),
            LoadInteraction: () => server.load(),
        },
        ...options,
    });

    server.load();
    await settle();

    return { chat, server };
}

const isWritingShown = chat => chat.app.messages.some(message => message.role === 'indicator');
const isPausedShown = chat => !chat.container.hidden && !chat.container.querySelector('.ai-chat-queue-status').hidden;
const answer = { id: 'a1', role: 'assistant', content: 'Answer one' };

for (const client of ['chat', 'interaction']) {
    test(`after a reload the page shows that the answer is being written, and sends the next message once it ended (${client})`, async () => {
        const { chat, server } = await startAfterReload({ client, queued: ['second', 'third'] });

        assert.ok(isWritingShown(chat));
        assert.ok(!isPausedShown(chat));
        assert.ok(!chat.button.disabled, 'the answer can be stopped');
        assert.deepStrictEqual(chat.sent(), []);

        // A message the user writes now waits too.
        await chat.send('fourth');
        assert.deepStrictEqual(chat.texts(), ['second', 'third', 'fourth']);

        await server.end(answer);
        assert.ok(chat.transcript().includes('assistant: Answer one'));
        assert.deepStrictEqual(chat.sent(), ['second']);
        assert.deepStrictEqual(chat.texts(), ['third', 'fourth']);
    });

    test(`Stop after a reload stops the answer, and the queue waits for the user (${client})`, async () => {
        const { chat, server } = await startAfterReload({ client, queued: ['second'] });

        await chat.stop();
        assert.deepStrictEqual(chat.invoked('StopAnswer'), [['StopAnswer', SESSION]]);

        await server.end({ ...answer, isStopped: true });
        assert.ok(!isWritingShown(chat));
        assert.ok(isPausedShown(chat));
        assert.deepStrictEqual(chat.sent(), []);

        await chat.sendNow(0);
        assert.deepStrictEqual(chat.sent(), ['second']);
    });

    test(`Send now after a reload stops the answer, and sends that message once the answer is saved (${client})`, async () => {
        const { chat, server } = await startAfterReload({ client, queued: ['second', 'third'] });

        await chat.sendNow(1);
        assert.strictEqual(chat.invoked('StopAnswer').length, 1);
        assert.deepStrictEqual(chat.sent(), []);

        await server.end({ ...answer, isStopped: true });
        assert.deepStrictEqual(chat.sent(), ['third']);
        assert.deepStrictEqual(chat.texts(), ['second']);

        chat.runs[0].say?.('Answer three');
        await (client === 'chat' ? chat.runs[0].finish() : chat.runs[0].complete());
        assert.deepStrictEqual(chat.sent(), ['third', 'second'], 'the others go on after it');
    });

    test(`after a reload an answer that failed, or was cut off, pauses the queue (${client})`, async () => {
        for (const ending of [null, { ...answer, isStopped: true }]) {
            const { chat, server } = await startAfterReload({ client, queued: ['second'] });

            await server.end(ending);
            assert.ok(!isWritingShown(chat));
            assert.ok(isPausedShown(chat));
            assert.deepStrictEqual(chat.sent(), []);
        }
    });

    test(`the page finds out by itself that the answer ended when it was not told (${client})`, async () => {
        const { chat, server } = await startAfterReload({ client, queued: ['second'], speed: 200 });

        assert.ok(chat.invoked('WatchAnswer').length >= 1);
        await server.end(answer, false);
        await wait(200);

        assert.ok(chat.transcript().includes('assistant: Answer one'));
        assert.deepStrictEqual(chat.sent(), ['second']);
    });

    test(`the queue goes on when the answer ended while the page loaded (${client})`, async () => {
        const { chat } = await startAfterReload({ client, queued: ['second'], isAnswering: false, messages: [{ id: 'u1', role: 'user', content: 'first' }, answer] });

        assert.deepStrictEqual(chat.sent(), ['second']);
    });
}

test('after a reload the page keeps asking while the answer is written, which keeps it going', async () => {
    const { chat } = await startAfterReload({ speed: 200 });

    await wait(250);
    assert.ok(chat.invoked('WatchAnswer').length >= 3);
    assert.strictEqual(chat.app.messages.filter(message => message.role === 'indicator').length, 1);
});

test('a server that notices late that the page is gone is asked again', async () => {
    const { chat, server } = await startAfterReload({ queued: ['second'], isAnswering: false, speed: 100 });

    assert.ok(!isPausedShown(chat), 'it is not known yet whether the queue goes on');
    server.isAnswering = true;
    await wait(80);
    assert.ok(isWritingShown(chat));

    await server.end(answer);
    assert.deepStrictEqual(chat.sent(), ['second']);
});

test('messages of a page that was left long ago, or was copied, wait for the user', async () => {
    const messages = [{ id: 'u1', role: 'user', content: 'first' }, answer];

    for (const leftAt of [Date.now() - 10 * 60000, 0]) {
        const { chat } = await startAfterReload({ queued: ['second'], leftAt, isAnswering: false, messages });

        assert.ok(isPausedShown(chat));
        assert.deepStrictEqual(chat.sent(), []);
        assert.deepStrictEqual(chat.stored(), ['second']);
    }

    // The tab it was copied from sends it.
    const { chat, server } = await startAfterReload({ queued: ['second'], leftAt: 0 });

    assert.ok(isWritingShown(chat));
    await server.end(answer);
    assert.deepStrictEqual(chat.sent(), []);
    assert.ok(isPausedShown(chat));
});

test('a server without WatchAnswer leaves the messages for the user', async () => {
    const { chat } = await startAfterReload({
        queued: ['second'],
        hub: { WatchAnswer: () => { throw new Error('Failed to invoke \'WatchAnswer\' due to an error on the server. HubException: Method does not exist.'); } },
    });

    assert.ok(isPausedShown(chat));
    assert.deepStrictEqual(chat.sent(), []);
});

test('leaving the page says when, unless the queue waits for the user', async () => {
    const chat = await startChat();
    const storedCards = () => JSON.parse(chat.window.sessionStorage.getItem(STORAGE_KEY));

    await chat.send('first');
    await chat.send('second');
    assert.strictEqual(storedCards()[0].leftAt, undefined);

    chat.app.handlePageHide();
    assert.ok(Date.now() - storedCards()[0].leftAt < 5000);

    await chat.stop();
    chat.app.handlePageHide();
    assert.strictEqual(storedCards()[0].leftAt, undefined);
});

test('after a lost connection the queue goes on with the answer that went on without it', async () => {
    let isAnswering = true;
    const chat = await startChat({ hub: { WatchAnswer: () => isAnswering } });
    const messages = [{ id: 'u1', role: 'user', content: 'first' }];

    await chat.send('first');
    await chat.send('second');
    await chat.runs[0].fail();
    assert.deepStrictEqual(chat.sent(), ['first']);

    // The page connects again, and loads the session.
    chat.handlers.LoadSession({ sessionId: SESSION, messages });
    await settle();
    assert.ok(isWritingShown(chat));

    isAnswering = false;
    chat.handlers.LoadSession({ sessionId: SESSION, messages: messages.concat(answer), hasEarlierMessages: false });
    await settle();
    assert.deepStrictEqual(chat.sent(), ['first', 'second']);
});

test('the end of an answer in another chat does not switch the page to that chat', async () => {
    const chat = await startChat();

    chat.handlers.LoadSession({ sessionId: 'session-2', messages: [], hasEarlierMessages: false });
    await settle();
    assert.strictEqual(chat.app.getSessionId(), SESSION);
});

test('an answer that ended while the page answers another message is shown after it', async () => {
    const { chat, server } = await startAfterReload({ isAnswering: false });

    await chat.send('second');
    chat.runs[0].say('Answer two');
    await server.end(answer);
    assert.ok(!chat.transcript().includes('assistant: Answer one'));
    assert.strictEqual(chat.invoked('LoadSession').length, 1);

    await chat.runs[0].finish();
    assert.strictEqual(chat.invoked('LoadSession').length, 2);
    assert.ok(chat.transcript().includes('assistant: Answer one'));
});

for (const client of ['chat', 'interaction']) {
    test(`the queue goes on when a page that said it goes away stays (${client})`, async () => {
        const chat = await startChat({ client, speed: 200 });

        await chat.send('first');
        await chat.send('second');
        chat.app.handleBeforeUnload();
        await (client === 'chat' ? chat.runs[0].finish() : chat.runs[0].complete());
        assert.deepStrictEqual(chat.sent(), ['first']);

        await wait(200);
        assert.deepStrictEqual(chat.sent(), ['first', 'second']);
    });
}

// A page the assistant opens takes the place of this one a moment after the page tool answered. An answer that starts in that
// moment would lose the page, and with it the page tools.
for (const isStopped of [false, true]) {
    const name = isStopped ? 'whose answer the click stopped' : 'whose answer has ended';

    // The assistant opens a page while a message waits, and the user clicks Send now on it.
    async function clickWhileAPageOpens(until = Date.now() + 1900) {
        const chat = await startChat();

        await chat.send('first');
        await chat.send('second');
        await chat.send('third');
        chat.runs[0].write('TOOL_CALL_START', { toolCallId: 'c1', toolCallName: 'page_navigate', parentMessageId: 'a1' });
        chat.app.handlePageClosing({ detail: { until } });

        if (!isStopped) {
            chat.runs[0].write('TOOL_CALL_RESULT', { toolCallId: 'c1', content: 'ok' });
            chat.runs[0].custom('crestapps.continues_on_next_page', { messageId: 'a1' });
            await chat.runs[0].finish();
        }

        assert.strictEqual(!!chat.app.stream, isStopped, 'the click finds an answer to stop');
        await chat.sendNow(0);

        return chat;
    }

    test(`Send now on a page that is about to close sends the message from the next page (${name})`, async () => {
        const chat = await clickWhileAPageOpens();

        assert.deepStrictEqual(chat.sent(), ['first']);
        assert.deepStrictEqual(chat.labels(), ['Sending…', 'Queued']);
        chat.app.handlePageHide();

        // The page that takes over can load before the server has saved the answer.
        let isAnswering = isStopped;
        const next = await startChat({ storage: { ...chat.window.sessionStorage }, hub: { WatchAnswer: () => isAnswering } });
        const load = () => next.handlers.LoadSession({
            sessionId: SESSION,
            messages: [{ id: 'u1', role: 'user', content: 'first' }, { id: 'a1', role: 'assistant', content: 'Opening it.', isStopped, continuesOnNextPage: !isStopped }],
            hasEarlierMessages: false,
        });

        load();
        await settle();

        if (isStopped) {
            assert.deepStrictEqual(next.sent(), []);
            isAnswering = false;
            load();
            await settle();
        }

        assert.deepStrictEqual(next.sent(), ['second'], 'it goes instead of the rest of the answer');
        next.runs[0].say('Answer two');
        await next.runs[0].finish();
        assert.deepStrictEqual(next.sent(), ['second', 'third']);
    });

    test(`Send now on a page that stays after all sends the message there (${name})`, async () => {
        const chat = await clickWhileAPageOpens(Date.now() + 400);

        assert.deepStrictEqual(chat.sent(), ['first']);

        // Without the click the rest of the answer comes first, on a page that stays.
        if (!isStopped) {
            chat.app.continueRunWhenPageStays('a1', false);
        }

        await wait(450);
        assert.deepStrictEqual(chat.sent(), ['first', 'second']);
    });
}

test('Send now in the moment the answer ends to open a page sends the message from the next page', async () => {
    const chat = await startChat({
        hub: {
            SteerRun() {
                chat.runs[0].write('TOOL_CALL_RESULT', { toolCallId: 'c1', content: 'ok' });
                chat.runs[0].custom('crestapps.continues_on_next_page', { messageId: 'a1' });

                return { isAccepted: false };
            },
        },
    });

    await chat.send('first');
    await chat.send('second');
    chat.runs[0].write('RUN_STARTED', { threadId: SESSION });
    chat.runs[0].write('TOOL_CALL_START', { toolCallId: 'c1', toolCallName: 'page_navigate', parentMessageId: 'a1' });
    chat.app.handlePageClosing({ detail: { until: Date.now() + 1900 } });
    await chat.sendNow(0);
    assert.strictEqual(chat.invoked('SteerRun').length, 1);
    assert.deepStrictEqual(chat.sent(), ['first']);
    chat.app.handlePageHide();

    // The server had saved the answer as one that goes on before the page stopped it.
    const next = await startChat({ storage: { ...chat.window.sessionStorage }, hub: { WatchAnswer: () => false } });

    next.handlers.LoadSession({
        sessionId: SESSION,
        messages: [{ id: 'u1', role: 'user', content: 'first' }, { id: 'a1', role: 'assistant', content: 'Opening it.', continuesOnNextPage: true }],
        hasEarlierMessages: false,
    });
    await settle();
    assert.deepStrictEqual(next.sent(), ['second']);
});

test('a page tool call of an answer the user stopped does nothing, and those of the next answer run', async () => {
    const chat = await startChat();
    const tool = { name: 'page_navigate', description: 'Opens a page.' };
    const opened = [];

    chat.document.modelContext = {
        getTools: async () => [tool],
        executeTool: async (_, input) => { opened.push(input.url); return '"Opened."'; },
    };
    chat.window.eval(fs.readFileSync(path.join(assetsDirectory, '../../../CrestApps.AI.WebMcp.Resources/Assets/js/webmcp.js'), 'utf8'));

    const navigate = url => chat.handlers.ExecutePageTool('page_navigate', JSON.stringify({ url }));

    await chat.send('first');
    chat.runs[0].write('RUN_STARTED', { threadId: SESSION });
    assert.ok(!(await navigate('/one')).isError);

    await chat.send('second');
    await chat.sendNow(0);
    assert.deepStrictEqual(chat.sent(), ['first', 'second']);

    // The call of the first answer was on its way when the user stopped it.
    assert.match((await navigate('/late')).text, /The user stopped this answer/);

    chat.runs[1].write('RUN_STARTED', { threadId: SESSION });
    assert.ok(!(await navigate('/two')).isError);

    // A voice conversation has no run that starts.
    await chat.stop();
    assert.ok((await navigate('/late')).isError);
    chat.app.isConversationMode = true;
    assert.ok(!(await navigate('/voice')).isError);
    assert.deepStrictEqual(opened, ['/one', '/two', '/voice']);
});

test('Send now goes at once when the page the assistant wanted to open does not exist', async () => {
    const chat = await startChat();

    await chat.send('first');
    await chat.send('second');
    chat.runs[0].say('Let me look.');
    chat.app.handlePageClosing({ detail: { until: Date.now() + 6900 } });
    await chat.sendNow(0);
    assert.deepStrictEqual(chat.sent(), ['first']);

    chat.app.handlePageClosing({ detail: { until: 0 } });
    await settle();
    assert.deepStrictEqual(chat.sent(), ['first', 'second']);
});

test('a page the assistant opened can take a while to load', async () => {
    const chat = await startChat();

    await chat.send('first');
    await chat.send('second');
    chat.app.handlePageClosing({ detail: { until: Date.now() + 60 } });
    chat.app.handleBeforeUnload();
    await chat.stop();
    await wait(100);
    await chat.sendNow(0);
    assert.deepStrictEqual(chat.sent(), ['first']);
});

for (const isStopped of [false, true]) {
    test(`a message typed while a page opens goes from the next page (${isStopped ? 'at once after a Stop' : 'after the rest of the answer'})`, async () => {
        const chat = await startChat();

        await chat.send('first');
        chat.runs[0].write('TOOL_CALL_START', { toolCallId: 'c1', toolCallName: 'page_navigate', parentMessageId: 'a1' });
        chat.app.handlePageClosing({ detail: { until: Date.now() + 1900 } });

        if (isStopped) {
            await chat.stop();
        } else {
            chat.runs[0].custom('crestapps.continues_on_next_page', { messageId: 'a1' });
            await chat.runs[0].finish();
        }

        await chat.send('second');
        assert.deepStrictEqual(chat.sent(), ['first']);
        assert.deepStrictEqual(chat.texts(), ['second']);
        chat.app.handlePageHide();

        const next = await startChat({ storage: { ...chat.window.sessionStorage }, hub: { WatchAnswer: () => false } });

        next.handlers.LoadSession({
            sessionId: SESSION,
            messages: [{ id: 'u1', role: 'user', content: 'first' }, { id: 'a1', role: 'assistant', content: 'Opening it.', isStopped, continuesOnNextPage: !isStopped }],
            hasEarlierMessages: false,
        });
        await settle();

        if (!isStopped) {
            assert.strictEqual(next.runs[0].input.forwardedProps.continueRun, true);
            next.runs[0].say('Here it is.');
            await next.runs[0].finish();
        }

        assert.strictEqual(next.runs.length, isStopped ? 1 : 2);
        assert.strictEqual(next.runs.at(-1).text, 'second');
    });
}

for (const client of ['chat', 'interaction']) {
    test(`what the user was typing is still there on the next page (${client})`, async () => {
        const chat = await startChat({ client });

        await chat.send('first');
        chat.type('Then open the\nPersonas');
        chat.app.handlePageHide();

        const { chat: next } = await startAfterReload({ client, isAnswering: false, storage: { ...chat.window.sessionStorage } });

        assert.strictEqual(next.input.value, 'Then open the\nPersonas');
        assert.strictEqual(next.window.sessionStorage.length, 0, 'it is put back once');
        assert.ok(!next.button.hasAttribute('disabled'));

        next.button.click();
        await settle();
        assert.deepStrictEqual(next.sent(), ['Then open the\nPersonas']);
        assert.strictEqual(next.input.value, '');

        next.app.handlePageHide();
        assert.strictEqual((await startAfterReload({ client, storage: { ...next.window.sessionStorage } })).chat.input.value, '');
    });
}

test('what the user was typing is still there in the widget, which finds its chat after it started', async () => {
    const chat = await startChat();

    chat.type('Then open the Personas');
    chat.app.handlePageHide();

    const next = await startChat({ sessionId: '', storage: { ...chat.window.sessionStorage } });

    next.app.initializeSession(SESSION);
    assert.strictEqual(next.input.value, '');
    next.handlers.LoadSession({ sessionId: SESSION, messages: [], hasEarlierMessages: false });
    await settle();
    assert.strictEqual(next.input.value, 'Then open the Personas');
    assert.strictEqual(next.app.prompt, 'Then open the Personas');
});

test('what the user was typing stays with its chat', async () => {
    const chat = await startChat();

    chat.type('For this chat');
    chat.app.handlePageHide();

    const other = await startChat({ sessionId: 'session-2', storage: { ...chat.window.sessionStorage } });

    other.handlers.LoadSession({ sessionId: 'session-2', messages: [], hasEarlierMessages: false });
    await settle();
    assert.strictEqual(other.input.value, '');
    assert.strictEqual((await startAfterReload({ storage: { ...other.window.sessionStorage } })).chat.input.value, 'For this chat');
});

test('what the user was typing is not shown to somebody else who signs in on the tab, whose chat the server refuses', async () => {
    const chat = await startChat();

    chat.type('My number is 555');
    chat.app.handlePageHide();

    // The widget remembers the chat, and starts a new one when the server does not give it.
    const next = await startChat({ storage: { ...chat.window.sessionStorage } });

    assert.strictEqual(next.input.value, '');
    next.app.resetSession();
    next.handlers.LoadSession({ sessionId: 'session-2', messages: [], hasEarlierMessages: false });
    await settle();
    assert.strictEqual(next.input.value, '');
});

test('what the user typed while the chat loaded stays after what they were typing before', async () => {
    const chat = await startChat();

    chat.type('Open the');
    chat.app.handlePageHide();

    const next = await startChat({ storage: { ...chat.window.sessionStorage } });

    next.type('Personas');
    next.handlers.LoadSession({ sessionId: SESSION, messages: [], hasEarlierMessages: false });
    await settle();
    assert.strictEqual(next.input.value, 'Open the\nPersonas');
    assert.strictEqual(next.app.prompt, 'Open the\nPersonas');
});

test('what the user was typing in a new chat is not shown to whoever uses the tab next', async () => {
    const chat = await startChat({ sessionId: '' });

    chat.type('My number is 555');
    chat.app.handlePageHide();

    const storage = { ...chat.window.sessionStorage };

    assert.strictEqual((await startChat({ sessionId: '', storage })).input.value, 'My number is 555');

    const [key] = Object.keys(storage);

    storage[key] = JSON.stringify({ ...JSON.parse(storage[key]), leftAt: Date.now() - 31000 });

    const later = await startChat({ sessionId: '', storage });

    assert.strictEqual(later.input.value, '');
    assert.strictEqual(later.window.sessionStorage.length, 0);
});

test('a page that comes back from the memory of the browser has what the user was typing, unless another page took it', async () => {
    const chat = await startChat();

    chat.type('Half a mess');
    chat.app.handlePageHide();
    chat.app.handlePageShow({ persisted: true });
    assert.strictEqual(chat.input.value, 'Half a mess');

    chat.app.handlePageHide();
    chat.window.sessionStorage.clear();
    chat.app.handlePageShow({ persisted: true });
    assert.strictEqual(chat.input.value, '');
    assert.strictEqual(chat.app.prompt, '');
});

for (const isPaused of [false, true]) {
    test(`a message the user was changing is still being changed on the next page (${isPaused ? 'the queue is paused' : 'the queue goes on'})`, async () => {
        const chat = await startChat();

        await chat.send('first');
        await chat.send('second');

        if (isPaused) {
            await chat.stop();
        }

        await chat.click(0, '.ai-chat-queue-edit');
        chat.cards()[0].querySelector('.ai-chat-queue-input').value = 'second, but bet';
        chat.app.handlePageHide();

        const next = await startChat({ storage: { ...chat.window.sessionStorage }, hub: { WatchAnswer: () => false } });

        next.handlers.LoadSession({ sessionId: SESSION, messages: [{ id: 'u1', role: 'user', content: 'first' }, answer], hasEarlierMessages: false });
        await settle();
        assert.deepStrictEqual(next.sent(), [], 'the old text does not go');

        const editor = next.cards()[0].querySelector('.ai-chat-queue-input');

        assert.strictEqual(editor.value, 'second, but bet');
        editor.value = 'second, but better';
        await next.click(0, '.ai-chat-queue-editor .btn-primary');

        if (isPaused) {
            assert.deepStrictEqual(next.stored(), ['second, but better']);
        } else {
            assert.deepStrictEqual(next.sent(), ['second, but better']);
        }
    });
}

test('the queue waits for the user when the message before it never reached the server', async () => {
    // The user said the same before, and that was answered.
    const messages = [{ id: 'u1', role: 'user', content: 'yes' }, answer];
    const lost = { text: 'yes', afterId: answer.id };
    const { chat } = await startAfterReload({ queued: [{ text: 'second', leftMessage: lost }], leftAt: Date.now() - 40000, isAnswering: false, messages });

    assert.deepStrictEqual(chat.sent(), []);
    assert.ok(isPausedShown(chat));

    const saved = await startAfterReload({
        queued: [{ text: 'second', leftMessage: lost }],
        isAnswering: false,
        messages: messages.concat({ id: 'u2', role: 'user', content: 'yes' }, { ...answer, id: 'a2' }),
    });

    assert.deepStrictEqual(saved.chat.sent(), ['second']);
});

test('a text the user sent before is found when only the newest messages are loaded', async () => {
    const { chat } = await startAfterReload({
        queued: [{ text: 'second', leftMessage: { text: 'yes', afterId: 'not-loaded' } }],
        isAnswering: false,
        messages: [{ id: 'u9', role: 'user', content: 'yes' }, { ...answer, id: 'a9' }],
    });

    assert.deepStrictEqual(chat.sent(), ['second']);
});

test('leaving the page remembers the message that is being answered', async () => {
    const chat = await startChat();

    await chat.send('first');
    await chat.send('second');
    chat.app.handlePageHide();
    assert.deepStrictEqual(JSON.parse(chat.window.sessionStorage.getItem(STORAGE_KEY))[0].leftMessage, { text: 'first' });
});

test('after an error of the server the queue says that it is paused', async () => {
    const chat = await startChat();

    await chat.send('first');
    await chat.send('second');
    await chat.runs[0].fail();
    assert.ok(isPausedShown(chat));
});

test('a page that comes back from the memory of the browser reads its cards again', async () => {
    const chat = await startChat();

    await chat.send('first');
    await chat.send('second');
    chat.app.handlePageHide();

    // The page in between sent it.
    chat.window.sessionStorage.removeItem(STORAGE_KEY);
    chat.app.handlePageShow({ persisted: true });
    assert.deepStrictEqual(chat.texts(), []);
});

test('a chat that is deleted in another tab is not asked about forever', async () => {
    const { chat, server } = await startAfterReload({ speed: 200, queued: ['second'] });

    server.load = () => { };
    server.isAnswering = false;
    await wait(300);

    const asked = chat.calls.length;

    assert.ok(!isWritingShown(chat));
    assert.ok(isPausedShown(chat));
    await wait(200);
    assert.strictEqual(chat.calls.length, asked);
});

test('an answer saved right after the messages were loaded is no failure', async () => {
    const { chat, server } = await startAfterReload({ queued: ['second'] });

    // These messages were read before the answer was saved, and the question comes after it.
    server.isAnswering = false;
    chat.handlers.LoadSession({ sessionId: SESSION, messages: server.messages });
    server.messages = server.messages.concat(answer);
    await settle();
    await settle();
    assert.deepStrictEqual(chat.sent(), ['second']);
});

test('a second answer that went on is loaded too', async () => {
    const { chat, server } = await startAfterReload({ speed: 200, queued: ['second'] });
    const reads = () => chat.calls.filter(call => (call.name ?? call[0]) === 'LoadSession').length;
    const load = server.load;

    // The first one ended without notice, and the next one is found once the messages were loaded.
    server.isAnswering = false;
    server.load = (...args) => {
        server.isAnswering = true;
        load(...args);
    };
    await wait(120);
    server.load = load;

    const before = reads();

    server.messages = server.messages.concat(answer);
    server.isAnswering = false;
    await wait(200);
    assert.ok(reads() > before);
    assert.deepStrictEqual(chat.sent(), ['second']);
});

test('a closed widget loads the answer before it decides that it failed', async () => {
    let isAnswering = true;
    const pages = [{ sessionId: SESSION, hasEarlierMessages: false, messages: [{ id: 'u1', role: 'user', content: 'first' }, answer] }];
    const chat = await startChat({
        stored: [{ text: 'second', leftAt: Date.now() }],
        config: { messageCount: 20 },
        hub: { WatchAnswer: () => isAnswering, JoinSession: () => true, LoadRecentMessages: () => (isAnswering ? null : pages[0]) },
    });

    chat.app.isHistoryLoaded = false;
    await chat.app.joinSession(SESSION);
    await settle();
    assert.deepStrictEqual(chat.sent(), []);

    isAnswering = false;
    await chat.app.joinSession(SESSION);
    await settle();
    await settle();
    assert.deepStrictEqual(chat.sent(), ['second']);
});

test('Chat Interactions keeps a title the user changed while the answer went on', async () => {
    const { chat } = await startAfterReload({ client: 'interaction' });
    const title = chat.document.createElement('input');

    title.name = 'Title';
    title.value = 'New title';
    chat.document.body.append(title);
    chat.app.settingsDirty = true;
    chat.handlers.LoadInteraction({ itemId: SESSION, title: 'Old title', messages: [] });
    assert.strictEqual(title.value, 'New title');
});

test('Chat Interactions saves its settings once the answer that goes on has ended', async () => {
    const { chat, server } = await startAfterReload({ client: 'interaction' });

    // They are saved 850 ms after the last change.
    chat.app.settingsDirty = true;
    chat.app.debouncedSaveSettings();
    await wait(900);
    assert.strictEqual(chat.invoked('SaveSettings').length, 0);

    await server.end(answer);
    await wait(900);
    assert.strictEqual(chat.invoked('SaveSettings').length, 1);
});

test('messages that wait in a new chat without an id yet are still there after a reload, and wait for the user', async () => {
    const chat = await startChat({ sessionId: '' });

    await chat.send('first');
    await chat.send('second');
    chat.app.handlePageHide();

    const next = await startChat({ sessionId: '', storage: { ...chat.window.sessionStorage }, hub: { WatchAnswer: () => false } });

    await settle();
    assert.deepStrictEqual(next.texts(), ['second']);
    assert.ok(!next.container.querySelector('.ai-chat-queue-status').hidden, 'the page says that the queue is paused');
    assert.deepStrictEqual(next.sent(), []);

    await next.send('third');
    next.runs[0].write('RUN_STARTED', { threadId: SESSION });
    assert.deepStrictEqual(next.stored(), ['second']);
    assert.strictEqual(next.window.sessionStorage.length, 1, 'they are kept once');

    next.runs[0].say('Answer three');
    await next.runs[0].finish();
    assert.deepStrictEqual(next.sent(), ['third', 'second']);
    assert.strictEqual(next.window.sessionStorage.length, 0);
});

test('messages of a new chat that was left a while ago are not shown to whoever uses the tab next', async () => {
    const chat = await startChat({ sessionId: '' });

    await chat.send('first');
    await chat.send('second');
    chat.app.handlePageHide();

    // A paused queue is kept over a second reload too.
    const again = await startChat({ sessionId: '', storage: { ...chat.window.sessionStorage } });

    again.app.handlePageHide();

    const storage = { ...again.window.sessionStorage };
    const [key] = Object.keys(storage);
    const cards = JSON.parse(storage[key]);

    assert.ok(Date.now() - cards[0].leftAt < 5000);
    storage[key] = JSON.stringify(cards.map(card => ({ ...card, leftAt: Date.now() - 31000 })));

    const later = await startChat({ sessionId: '', storage });

    assert.deepStrictEqual(later.texts(), []);
    assert.strictEqual(later.window.sessionStorage.length, 0);
});

test('starting another new chat keeps the messages of one that never got its id', async () => {
    const chat = await startChat({ sessionId: '' });

    await chat.send('first');
    await chat.send('second');
    chat.app.handlePageHide();

    const next = await startChat({ storage: { ...chat.window.sessionStorage } });

    assert.deepStrictEqual(next.texts(), []);

    next.app.resetSession();
    await settle();
    assert.deepStrictEqual(next.texts(), ['second']);
    assert.deepStrictEqual(next.sent(), []);
});

test('messages that wait in a new chat stay paused when the chat gets its id, and do not show in another new chat', async () => {
    const chat = await startChat({ sessionId: '' });

    await chat.send('first');
    await chat.send('second');
    chat.app.handlePageHide();

    const next = await startChat({ sessionId: '', storage: { ...chat.window.sessionStorage } });

    // A document the user adds creates the session.
    next.handlers.LoadSession({ sessionId: SESSION, messages: [] });
    await settle();
    assert.deepStrictEqual(next.texts(), ['second']);
    assert.deepStrictEqual(next.sent(), []);

    next.app.resetSession();
    await settle();
    assert.deepStrictEqual(next.texts(), []);
    assert.deepStrictEqual(next.stored(), ['second']);
});

for (const client of ['chat', 'interaction']) {
    test(`a chat ends when a page that changes in place takes it away (${client})`, async () => {
        const chat = await startChat({ client, hub: { WatchAnswer: () => false } });

        await chat.send('first');
        await chat.send('second');
        chat.document.getElementById('chat-container').remove();
        await settle();

        assert.strictEqual(chat.invoked('stop').length, 1);
        assert.ok(!chat.runs[0].isStopped, 'the answer goes on on the server');

        const [card] = JSON.parse(chat.window.sessionStorage.getItem(client === 'interaction' ? STORAGE_KEY.replace('session:', 'interaction:') : STORAGE_KEY));
        assert.strictEqual(card.text, 'second');
        assert.ok(card.leftAt, 'the page that takes over sends it once the answer ended');
        assert.strictEqual(card.leftMessage.text, 'first');

        // The connection that ends reports an error. The page that took over has the queue now.
        await chat.runs[0].fail();
        assert.deepStrictEqual(chat.sent(), ['first']);
        assert.deepStrictEqual(chat.texts(), []);
        assert.ok(!chat.transcript().some(text => text.includes('unavailable')));
    });
}

test('a chat that ended does not save the settings of the chat that took over', async () => {
    const chat = await startChat({ client: 'interaction' });

    chat.app.queueSettingsSave();
    chat.document.getElementById('chat-container').remove();
    await settle();

    chat.app.queueSettingsSave();
    await wait(900);
    assert.strictEqual(chat.invoked('SaveSettings').length, 0);
});

test('a chat that ended does not go on with a run that opened the next page', async () => {
    const chat = await startChat({ marker: { sessionId: SESSION, depth: 1, at: Date.now() } });

    chat.app.addMessage({ id: 'part-1', role: 'assistant', content: 'Opening the page.', continuesOnNextPage: true });
    chat.document.getElementById('chat-container').remove();
    await settle();

    chat.app.continueRunWhenPageStays('part-1', true);
    await settle();
    assert.strictEqual(chat.runs.length, 0);
});

// The sample's Chat Interactions view has a chat of its own, so it needs what the shared clients give the queue.
for (const surface of [
    'src/Resources/CrestApps.AI.Resources/Assets/js/ai-chat.js',
    'src/Resources/CrestApps.AI.Resources/Assets/js/chat-interaction.js',
    'src/Startup/CrestApps.Core.Mvc.Web/Areas/ChatInteractions/Views/ChatInteraction/Chat.cshtml',
]) {
    test(`${path.basename(surface)} follows an answer that goes on after its page was reloaded`, () => {
        const source = fs.readFileSync(path.join(__dirname, '../../', surface), 'utf8');
        const start = source.indexOf('CoreAIChatQueue.attach({');
        const options = source.slice(start, source.indexOf('\n' + /^ */.exec(source.slice(source.lastIndexOf('\n', start) + 1))[0] + '});', start));

        for (const name of ['watchAnswer', 'stopLeftAnswer', 'showLeftAnswer', 'getLastMessage', 'getMessages', 'reload']) {
            assert.match(options, new RegExp(`\\b${name}:`), `${surface} does not give the queue ${name}`);
        }

        for (const call of [/\bonreconnected\(/, /\bloaded\(\)/, /\breturned\(\)/, /\bleave\(\)/, /\bhasLeftAnswer\(\)/]) {
            assert.match(source, call, `${surface} does not use ${call}`);
        }
    });
}

function wait(delay) {
    return new Promise(resolve => setTimeout(resolve, delay));
}
