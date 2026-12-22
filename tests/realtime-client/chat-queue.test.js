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

function readAsset(name) {
    return fs.readFileSync(path.join(assetsDirectory, name), 'utf8');
}

// Starts the chat with a Vue that only records the app it is given, and a hub whose streams the test writes.
// `client` is the chat of a session, or 'interaction' for the Chat Interactions page.
async function startChat({ client = 'chat', sessionId = SESSION, config = {}, stored = null, marker = null, withQueue = true, hub = {} } = {}) {
    const isInteraction = client === 'interaction';
    const dom = new JSDOM(`<!doctype html><html><body>
        <div id="chat-container"><div id="placeholder"></div><div id="chat-app"></div></div>
        <div id="composer"><div id="row"><textarea id="chat-input" data-profile-id="profile-1"></textarea><button id="send-btn"></button></div></div>
        </body></html>`, { url: 'https://chat.example.test/admin', runScripts: 'outside-only' });
    const window = dom.window;
    const runs = [];
    const calls = [];
    // What reaches the server, in order.
    const wire = [];
    const handlers = {};
    let definition = null;

    const connection = {
        state: 'Connected',
        on: (name, handler) => { handlers[name] = handler; },
        onreconnecting() { },
        onreconnected() { },
        onclose() { },
        start: async () => { },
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
    window.signalR = { HubConnectionState: { Connected: 'Connected', Disconnected: 'Disconnected' }, HubConnectionBuilder: function () { return builder; } };
    window.Vue = {
        createApp(appDefinition) {
            definition = appDefinition;

            return { mount: () => ({}) };
        },
    };

    if (stored) {
        window.sessionStorage.setItem(STORAGE_KEY, JSON.stringify(stored.map((card, i) => ({ id: 'stored-' + i, ...(typeof card === 'string' ? { text: card } : card) }))));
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

    const app = Object.assign({ $el: window.document.body, $nextTick: callback => callback() }, definition.data());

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

function settle() {
    return new Promise(resolve => setTimeout(resolve, 15));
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
