/*
 * The queue of messages the user sends while the AI is still answering.
 *
 * Each message waits as a card between the transcript and the message box, the oldest on top, and is sent when the
 * answer before it is complete. Send now on a card delivers that message at once. While the AI works through tool calls,
 * the message joins the answer at its next step (it steers the answer). Otherwise it stops the answer that is being
 * written and goes as the next turn.
 *
 * This keeps the cards, draws them, and decides when the next one goes. How a message is sent, how an answer is stopped
 * and how it is steered belongs to the chat that attached it (see attach).
 *
 * Loaded on its own, like chat-markers.js, so every chat surface shares one implementation, and optional: a surface
 * without it takes one message at a time, as before.
 */
window.CoreAIChatQueue = window.CoreAIChatQueue || (function () {
    'use strict';

    const storageKeyPrefix = 'crestapps-ai-chat-queue:';
    const draftKeyPrefix = 'crestapps-ai-chat-draft:';

    // How long to wait before asking the server again what became of a message.
    const settleRetryMs = 3000;

    // How often to ask the server about an answer whose page is gone. The server keeps the answer going for longer than that.
    const watchAnswerMs = 10000;

    // How soon to ask again when the answer is about to end, or may be found a moment later.
    const leftAnswerRetryMs = 2000;

    // How long after a page was left its messages still go by themselves when the answer they waited for has ended. Later
    // the user may not expect it, such as when the browser opens the tabs of the day before.
    const resumeWithinMs = 120000;

    // How long the messages of a new conversation that never got its id, and what the user was typing in it, are kept for the
    // page that is loaded next. Nothing says whose they are, so it is just enough for a reload: somebody else can sign in on
    // the same tab later.
    const keepNewWithinMs = 30000;

    // How long the server can take to notice that a page is gone.
    const noticeWithinMs = 30000;

    const states = {
        // The message waits for its turn.
        queued: 'queued',
        // It waits for the moment the running answer can be stopped, or has stopped.
        waiting: 'waiting',
        // The server has it, for the next step of the running answer.
        steering: 'steering',
        // The server is asked whether it joined the answer.
        settling: 'settling',
        // It did not join the answer, which ends. It goes next, ahead of the messages the user did not click.
        next: 'next',
        // The server refused it. It stays until the user does something with it.
        refused: 'refused',
        // The user removed it while the server had it.
        removed: 'removed',
    };

    const defaultLabels = {
        list: 'Queued messages',
        queued: 'Queued',
        waiting: 'Sending…',
        steering: 'Sending at the next step',
        settling: 'Sending…',
        next: 'Sending…',
        refused: 'Not sent',
        sendNow: 'Send now',
        // Read out for the button of a card; {0} is the start of the message.
        sendNowDescription: 'Send now, queued message: {0}',
        edit: 'Edit queued message',
        remove: 'Remove queued message',
        save: 'Save',
        cancel: 'Cancel',
        showMore: 'Show more',
        showLess: 'Show less',
        add: 'Add to the queue',
        paused: 'The queue is paused. Send a message, or choose Send now, to go on.',
    };

    let lastCardNumber = 0;

    function createCardId() {
        return 'queued-' + Date.now().toString(36) + '-' + (++lastCardNumber) + '-' + Math.random().toString(36).slice(2, 8);
    }

    function createElement(tagName, className, text) {
        const element = document.createElement(tagName);

        element.className = className;

        if (text) {
            element.textContent = text;
        }

        return element;
    }

    function createIcon(name) {
        const icon = createElement('i', name);

        icon.setAttribute('aria-hidden', 'true');

        return icon;
    }

    function createButton(className, label, iconName, onClick) {
        const button = createElement('button', className);

        button.type = 'button';

        if (iconName) {
            button.append(createIcon(iconName));
        }

        if (label) {
            button.append((iconName ? ' ' : '') + label);
        }

        button.addEventListener('click', onClick);

        return button;
    }

    function createIconButton(className, label, iconName, onClick) {
        const button = createButton('btn btn-sm btn-link ai-chat-queue-icon-button ' + className, '', iconName, onClick);

        button.title = label;
        button.setAttribute('aria-label', label);

        return button;
    }

    // An older server has no such method.
    function isMissingMethod(error) {
        return String((error && error.message) || error || '').includes('Method does not exist');
    }

    function readStored(key) {
        try {
            return JSON.parse(window.sessionStorage.getItem(key) || 'null');
        } catch {
            return null;
        }
    }

    // Stores a value, or removes what is stored when there is none. Answers whether that worked.
    function writeStored(key, value) {
        try {
            if (value) {
                window.sessionStorage.setItem(key, JSON.stringify(value));
            } else {
                window.sessionStorage.removeItem(key);
            }

            return true;
        } catch {
            // Without storage everything lasts as long as the page.
            return false;
        }
    }

    function readStoredCards(key) {
        const cards = readStored(key);

        return Array.isArray(cards)
            ? cards.filter(card => card && typeof card.id === 'string' && typeof card.text === 'string' && card.text)
            : [];
    }

    /*
     * Attaches a queue to a chat. The options:
     *   inputElement    The message box. The cards go above the row it is in.
     *   buttonElement   The send button, which stops the answer while one is being written.
     *   scope           What the conversation ids are of ('session', 'interaction'), so two kinds never share a queue.
     *   labels          Texts to show instead of the default ones.
     *   isBusy()        Whether an answer is being written, or was asked for.
     *   canInterrupt()  Whether the answer that is being written can be stopped without losing the message it answers.
     *   canSendNext()   Whether the next message may be sent by itself, once no answer is being written.
     *   isPageClosing()  Whether the assistant is opening another page, which would cut off an answer that starts now. The chat
     *                   calls sendNextSoon when the page stays after all.
     *   resumesOnLoad(conversationId)  Whether the chat goes on by itself after this page loaded.
     *   interrupt()     Stops the answer that is being written.
     *   send(text)      Sends a message as the next turn.
     *   queueInput()    Adds what is in the message box to the queue.
     *   newConversationKey()  Under what the messages are kept while the conversation has no id yet, so a reload does not
     *                         lose them. Only for a chat that gets its id from its first message.
     *
     * A chat whose answers can be steered also has:
     *   canSteer()            Whether the running answer may take a message now. The server has the last word.
     *   steer(id, text)       Gives a message to the running answer. Resolves to { isAccepted, errorMessage }.
     *   withdraw(id)          Takes a message back from the server. Resolves to whether it joined an answer already.
     *   showApplied(text)     Shows a message that joined an answer the chat no longer follows.
     *   canSendAtOnce()       Whether a message that did not join the answer may go, once no answer is being written.
     *   settled()             Called once it is known what became of every message the server had.
     *
     * A chat whose answers go on when their page is gone, such as when it is reloaded, also has:
     *   watchAnswer(conversationId)     Asks the server whether such an answer is still being written, which also keeps it
     *                                   going. Resolves to a boolean.
     *   stopLeftAnswer(conversationId)  Tells the server to stop it.
     *   showLeftAnswer(isShown)         Shows, or no longer shows, that an answer is being written.
     *   getLastMessage()                The last message, or null when the chat has none. Undefined until they are loaded.
     *   getMessages()                   The messages that are shown, in order, as { id, role, content }.
     *   reload()                        Loads the messages again. Returns false when they cannot be loaded now.
     *
     * The chat says what became of a message with steerApplied and steerNotApplied.
     */
    function attach(options) {
        const labels = Object.assign({}, defaultLabels, options.labels);
        const list = createElement('ol', 'ai-chat-queue-list');
        const status = createElement('div', 'ai-chat-queue-status', labels.paused);
        const container = createElement('div', 'ai-chat-queue');
        const addButton = createButton('btn btn-outline-secondary ai-chat-queue-add', '', 'fa-solid fa-list-ul', () => options.queueInput());

        let cards = [];
        // Null until the chat says which conversation it shows, and empty for a new one that has no id yet.
        let conversationId = null;
        let isPaused = false;
        let isSteeringMissing = false;

        // When the page the restored cards come from was left, while they were to go by themselves. Zero otherwise.
        let leftAt = 0;
        // The message that was being answered then, as { text, afterId }: the saved message before it. It can have been lost
        // on its way to the server.
        let leftMessage = null;
        // Whether an answer was being written then.
        let wasAnsweringWhenLeft = false;
        // The connection was lost on this page, which says so, and not on the one before it.
        let isConnectionLost = false;
        // What the user was typing is stored for the page that takes over.
        let isDraftStored = false;
        // This page puts back what the user was typing on the one before it once the server has answered with the conversation.
        // Until then it can be somebody else's: a chat remembers its conversation when another user signs in.
        let isDraftExpected = true;
        // The answer that goes on on the server although the page it was for is gone. It has no stream here.
        let leftAnswer = null;
        let leftAnswerCheck = 0;
        let leftAnswerTimer = 0;

        list.setAttribute('aria-label', labels.list);
        status.setAttribute('role', 'status');
        container.hidden = true;
        // The page tools list the page's own fields and buttons, not the chat's.
        container.setAttribute('data-webmcp-ignore', '');
        container.append(status, list);
        options.inputElement.parentElement.before(container);

        addButton.title = labels.add;
        addButton.setAttribute('aria-label', labels.add);
        addButton.setAttribute('data-webmcp-ignore', '');
        addButton.hidden = true;
        options.buttonElement.before(addButton);
        options.inputElement.addEventListener('input', refresh);

        // Where the messages of a conversation, or what the user was typing in it, are kept. Null when they cannot be.
        function findStorageKey(id, prefix = storageKeyPrefix) {
            const key = id || (id === '' && options.newConversationKey?.());

            return key ? prefix + (options.scope || 'session') + ':' + key : null;
        }

        // Nobody can tell whose the messages of a new conversation are once the page that had them is long gone.
        function isKept(id, storedAt) {
            return !!id || Date.now() - (Number(storedAt) || 0) <= keepNewWithinMs;
        }

        function setInput(text) {
            options.inputElement.value = text;
            options.inputElement.dispatchEvent(new Event('input', { bubbles: true }));
        }

        // The page can go away while the user is typing, such as when the assistant opens another one.
        function saveDraft() {
            const key = findStorageKey(conversationId, draftKeyPrefix);
            const text = options.inputElement.value;

            isDraftStored = !!key && !!text.trim() && writeStored(key, { text: text, leftAt: Date.now() });
        }

        // Puts back what the user was typing on the page before this one, ahead of what they typed since. It is there once.
        function restoreDraft() {
            const key = findStorageKey(conversationId, draftKeyPrefix);
            const draft = key ? readStored(key) : null;

            if (!draft || options.inputElement.disabled) {
                return;
            }

            writeStored(key, null);

            if (typeof draft.text === 'string' && isKept(conversationId, draft.leftAt)) {
                const typed = options.inputElement.value;

                setInput(typed ? draft.text + '\n' + typed : draft.text);
            }
        }

        // Takes the messages off the page. They stay stored.
        function clear() {
            forgetLeftAnswer();

            for (const card of cards) {
                card.observer?.disconnect();
                card.element.remove();
            }

            cards = [];
        }

        function isBusy() {
            return options.isBusy() || !!leftAnswer;
        }

        function save() {
            const key = findStorageKey(conversationId);

            if (key) {
                const stored = cards.filter(card => card.settledState !== states.removed).map(card => {
                    const stored = { id: card.id, text: card.text };

                    // Another page has to find out what became of a message the server has.
                    if (isWithServer(card)) {
                        stored.state = states.steering;
                        stored.steerId = card.steerId;
                    } else if (card.state === states.next || card.state === states.waiting || card.wasClicked) {
                        stored.state = states.next;
                    }

                    if (leftAt) {
                        stored.leftAt = leftAt;
                        stored.leftMessage = leftMessage;

                        // Only the page that was about to go away held it back.
                        if (card.state === states.next && !wasAnsweringWhenLeft) {
                            stored.goesAtOnce = true;
                        }
                    }

                    if (card.isEditing) {
                        stored.editedText = card.editor.value;
                    }

                    return stored;
                });

                writeStored(key, stored.length ? stored : null);
            }
        }

        function createCard(id, text) {
            const card = {
                id: id,
                text: text,
                state: states.queued,
                isEditing: false,
                isExpanded: false,
                element: createElement('li', 'ai-chat-queue-card'),
                label: createElement('span', 'ai-chat-queue-label', labels.queued),
                textElement: createElement('div', 'ai-chat-queue-text'),
                errorElement: createElement('div', 'ai-chat-queue-error'),
            };

            const actions = createElement('div', 'ai-chat-queue-actions');

            card.expandButton = createButton('btn btn-sm btn-link ai-chat-queue-expand', labels.showMore, null, () => toggleText(card));
            card.expandButton.hidden = true;
            card.label.setAttribute('role', 'status');
            card.errorElement.setAttribute('role', 'alert');
            card.errorElement.hidden = true;
            card.sendButton = createButton('btn btn-sm btn-primary ai-chat-queue-send', labels.sendNow, 'fa-solid fa-paper-plane', () => sendNow(card));
            card.editButton = createIconButton('ai-chat-queue-edit', labels.edit, 'fa-solid fa-pen', () => startEditing(card));
            card.removeButton = createIconButton('ai-chat-queue-remove', labels.remove, 'fa-solid fa-trash-can', () => remove(card));

            actions.append(card.sendButton, card.editButton, card.removeButton);
            card.view = createElement('div', 'ai-chat-queue-view');
            card.view.append(card.label, card.textElement, card.expandButton, card.errorElement, actions);
            card.element.append(card.view);

            // The text is cut after a few lines. How many it has depends on the width, which is not known until it is shown.
            if (typeof ResizeObserver === 'function') {
                card.observer = new ResizeObserver(() => updateExpandButton(card));
                card.observer.observe(card.textElement);
            }

            setText(card, text);

            return card;
        }

        function setText(card, text) {
            const start = text.length > 60 ? text.slice(0, 60) + '…' : text;

            card.text = text;
            card.textElement.textContent = text;
            card.sendButton.setAttribute('aria-label', labels.sendNowDescription.replace('{0}', () => start));
        }

        function updateExpandButton(card) {
            if (!card.isExpanded) {
                card.expandButton.hidden = card.textElement.scrollHeight <= card.textElement.clientHeight + 1;
            }
        }

        function toggleText(card) {
            card.isExpanded = !card.isExpanded;
            card.textElement.classList.toggle('ai-chat-queue-text-expanded', card.isExpanded);
            card.expandButton.textContent = card.isExpanded ? labels.showLess : labels.showMore;
            card.expandButton.setAttribute('aria-expanded', String(card.isExpanded));
        }

        function setState(card, state, error) {
            card.state = state;

            const canChange = isIdle(card);

            card.label.textContent = labels[state];
            card.errorElement.textContent = error || '';
            card.errorElement.hidden = !error;
            card.element.classList.toggle('ai-chat-queue-card-sending', !canChange);
            card.element.classList.toggle('ai-chat-queue-card-refused', state === states.refused);

            // A disabled button would drop the focus.
            if (!canChange && card.sendButton === document.activeElement) {
                card.removeButton.focus();
            }

            card.sendButton.disabled = !canChange;
            card.editButton.disabled = !canChange;
            save();
        }

        function isIdle(card) {
            return card.state === states.queued || card.state === states.refused;
        }

        // Whether the server has the message, so it can still join an answer.
        function isWithServer(card) {
            return card.state === states.steering || card.state === states.settling;
        }

        // Lets the user change a message. On a page that just loaded, `editedText` is what they had changed it to so far.
        function startEditing(card, editedText) {
            if (card.isEditing || !isIdle(card)) {
                return;
            }

            const editor = createElement('div', 'ai-chat-queue-editor');
            const input = createElement('textarea', 'form-control form-control-sm ai-chat-queue-input');
            const actions = createElement('div', 'ai-chat-queue-actions');

            const finish = (saveText) => {
                const text = input.value.trim();

                card.isEditing = false;
                card.editor = null;
                editor.remove();
                card.view.hidden = false;

                if (saveText && text) {
                    setText(card, text);
                    setState(card, states.queued);
                }

                card.editButton.focus();

                // The answer can have ended while the next message was being edited.
                sendNextSoon();
            };

            input.value = editedText ?? card.text;
            input.rows = Math.min(6, input.value.split('\n').length + 1);
            input.setAttribute('aria-label', labels.edit);
            input.addEventListener('keydown', event => {
                if (event.key === 'Enter' && !event.shiftKey) {
                    event.preventDefault();
                    finish(true);
                } else if (event.key === 'Escape') {
                    // Escape would also close a panel the chat is in.
                    event.preventDefault();
                    event.stopPropagation();
                    finish(false);
                }
            });

            actions.append(
                createButton('btn btn-sm btn-primary', labels.save, null, () => finish(true)),
                createButton('btn btn-sm btn-link', labels.cancel, null, () => finish(false)));
            editor.append(input, actions);

            card.isEditing = true;
            card.editor = input;
            card.view.hidden = true;
            card.element.append(editor);

            if (editedText === undefined) {
                input.focus();
            }
        }

        // Takes a card off the list. The focus goes to the card that takes its place, or to the message box.
        function detach(card) {
            const index = cards.indexOf(card);

            if (index < 0) {
                return;
            }

            const hadFocus = card.element.contains(document.activeElement);

            card.observer?.disconnect();
            card.element.remove();
            cards.splice(index, 1);
            save();
            refresh();

            if (hadFocus) {
                const next = cards[Math.min(index, cards.length - 1)];

                (next && !next.isEditing ? next.sendButton : options.inputElement).focus();
            }
        }

        function remove(card) {
            if (isWithServer(card)) {
                settle(card, states.removed);

                return;
            }

            detach(card);

            // The card that held up the ones after it can have been this one, while it was being edited.
            sendNextSoon();
        }

        function add(text, goesNext) {
            const card = createCard(createCardId(), text);

            cards.push(card);
            list.append(card.element);
            save();
            refresh();
            card.element.scrollIntoView?.({ block: 'nearest' });

            if (goesNext) {
                hold(card);
            }
        }

        function send(card) {
            isPaused = false;
            leftAt = 0;
            detach(card);
            options.send(card.text);
        }

        // The page is about to go away. The message goes from the page that takes over, or from this one when it stays.
        function hold(card) {
            isPaused = false;
            leftAt = 0;
            setState(card, states.next);
            refresh();
        }

        function sendNow(card) {
            if (card.isEditing || !cards.includes(card)) {
                return;
            }

            if (isBusy() && !isSteeringMissing && options.canSteer?.()) {
                steer(card);

                return;
            }

            stopAndSend(card);
        }

        // Gives the message to the running answer, which takes it before its next step and keeps the work it has done.
        function steer(card) {
            card.isRestored = false;
            card.settledState = null;
            // The server never takes a message under an id it was taken back with, so each attempt has its own.
            const steerId = createCardId();
            // The answer can take the message, or end, before the server replies. The user can also have sent it again.
            const isWaiting = () => card.state === states.steering && card.steerId === steerId && cards.includes(card);

            card.steerId = steerId;
            setState(card, states.steering);

            options.steer(steerId, card.text).then(result => {
                if (!isWaiting()) {
                    return;
                }

                if (result && result.errorMessage) {
                    setState(card, states.refused, result.errorMessage);
                    sendNextSoon();
                } else if (!result || !result.isAccepted) {
                    stopAndSend(card);
                }
            }, error => {
                if (isMissingMethod(error)) {
                    isSteeringMissing = true;
                }

                if (!isWaiting()) {
                    return;
                }

                if (isSteeringMissing) {
                    stopAndSend(card);
                } else {
                    settle(card, states.next);
                }
            });
        }

        // Finds out whether a message the server has joined an answer, and takes it back when it did not, so it is never
        // lost and never sent twice. The card then gets the given state.
        function settle(card, state) {
            card.settledState = state;

            if (card.state === states.settling) {
                return;
            }

            setState(card, states.settling);

            // The stop of an answer goes to the server a moment later than this question would. It has to be there first.
            window.setTimeout(() => askServer(card), 0);
        }

        function askServer(card) {
            if (card.state !== states.settling || !cards.includes(card)) {
                return;
            }

            const finish = isApplied => {
                if (card.state !== states.settling || !cards.includes(card)) {
                    return;
                }

                if (isApplied || card.settledState === states.removed) {
                    detach(card);
                } else {
                    setState(card, card.settledState);
                }

                // The history of a page that just loaded has it.
                if (isApplied && !card.isRestored) {
                    options.showApplied(card.text);
                }

                if (!cards.some(isWithServer)) {
                    options.settled?.();
                }

                sendNextSoon();
            };

            options.withdraw(card.steerId).then(finish, error => {
                if (isMissingMethod(error)) {
                    finish(false);

                    return;
                }

                // Without an answer the message could be sent twice.
                window.setTimeout(() => askServer(card), settleRetryMs);
            });
        }

        function stopAndSend(card) {
            if (!isBusy()) {
                if (options.isPageClosing?.()) {
                    hold(card);
                } else {
                    send(card);
                }

                return;
            }

            // The message goes once the page has what the stopped answer had.
            if (leftAnswer && !options.isBusy()) {
                setState(card, states.waiting);
                stopLeftAnswer();

                return;
            }

            // The message that is being answered has not reached the server yet. Stopping now would lose it.
            if (!options.canInterrupt()) {
                setState(card, states.waiting);

                return;
            }

            // The stop goes to the server a moment later than a new message would. It has to be there first: the server
            // lets the new turn wait until the stopped one has saved what it had.
            options.interrupt();
            setState(card, states.waiting);
            settleAll(states.next);
            sendNextSoon();
        }

        // The answer that could take these messages is over.
        function settleAll(state) {
            for (const card of cards.filter(card => card.state === states.steering)) {
                settle(card, state);
            }
        }

        function sendNext() {
            const waiting = cards.find(card => card.state === states.waiting);

            if (waiting) {
                sendNow(waiting);

                return;
            }

            const clicked = cards.find(card => card.state === states.next);

            if (clicked) {
                if (!isBusy() && (options.canSendAtOnce ?? options.canSendNext)()) {
                    send(clicked);
                }

                return;
            }

            // A message the user clicked goes before the ones they did not.
            if (cards.some(isWithServer)) {
                return;
            }

            const next = cards.find(card => card.state === states.queued);

            if (next && !next.isEditing && !isPaused && !isBusy() && options.canSendNext()) {
                send(next);
            }
        }

        // The chat finishes what it does with the answer first.
        function sendNextSoon() {
            window.setTimeout(sendNext, 0);
        }

        function refresh() {
            container.hidden = cards.length === 0;
            // Until it is known whether the messages go on by themselves, nothing says that they do not.
            status.hidden = !isPaused || (!!leftAt && !isConnectionLost);
            addButton.hidden = !isBusy() || !options.inputElement.value.trim();
        }

        function pause() {
            // What the user already clicked is first in line when they go on.
            const clicked = cards.filter(card => !isIdle(card));

            isPaused = cards.length > 0;
            leftAt = 0;
            cards.forEach(card => { card.wasClicked = false; });
            cards = clicked.concat(cards.filter(isIdle));
            list.prepend(...clicked.map(card => card.element));

            for (const card of clicked) {
                if (!isWithServer(card)) {
                    setState(card, states.queued);
                } else if (card.settledState !== states.removed) {
                    settle(card, states.queued);
                }
            }

            save();
            refresh();
        }

        // Finds out whether an answer of the conversation goes on although its page is gone. The messages wait for it as for
        // one of this page. While it is written the server is asked now and then, which keeps it going.
        async function checkLeftAnswer(areMessagesNew) {
            const check = ++leftAnswerCheck;
            const id = conversationId;
            let isAnswering;

            window.clearTimeout(leftAnswerTimer);

            if (!id || !options.watchAnswer || options.isBusy()) {
                return;
            }

            try {
                isAnswering = await options.watchAnswer(id);
            } catch (error) {
                if (check !== leftAnswerCheck) {
                    return;
                }

                const isWaiting = !!(leftAnswer || leftAt);

                if (isMissingMethod(error)) {
                    (isWaiting ? stayPaused : sendNextSoon)();
                } else if (isWaiting) {
                    checkLeftAnswerIn(watchAnswerMs);
                }

                return;
            }

            // The chat moved on in the meantime: to another conversation, a newer check, or an answer of its own.
            if (check !== leftAnswerCheck || options.isBusy()) {
                return;
            }

            if (isAnswering) {
                followLeftAnswer();
            } else if (!leftAnswer) {
                resumeAfterLoad();
            } else if (leftAnswer.isReloaded || (areMessagesNew && options.getLastMessage()?.role === 'assistant')) {
                endLeftAnswer();
            } else {
                // It ended, and the page does not have it: it was not told, or loaded the messages right before that. When it
                // still does not come, the answer failed or the conversation is gone.
                checkLeftAnswerIn(watchAnswerMs);
                leftAnswer.isReloaded = options.reload();
            }
        }

        function checkLeftAnswerIn(delay) {
            window.clearTimeout(leftAnswerTimer);
            leftAnswerTimer = window.setTimeout(() => checkLeftAnswer(false), delay);
        }

        function followLeftAnswer() {
            if (!leftAnswer) {
                leftAnswer = { isStopping: false, isReloaded: false };

                // The messages waited for this answer on the page before this one, and go on doing so.
                if (leftAt) {
                    goOn();
                }
            }

            leftAnswer.isReloaded = false;

            if (leftAnswer.isStopping) {
                stopLeftAnswer();

                return;
            }

            options.showLeftAnswer(true);
            refresh();
            checkLeftAnswerIn(watchAnswerMs);
        }

        // The answer ends a moment later, with what it had until now.
        function stopLeftAnswer() {
            leftAnswer.isStopping = true;
            checkLeftAnswerIn(leftAnswerRetryMs);
            options.stopLeftAnswer(conversationId).catch(error => console.error(error));
        }

        function endLeftAnswer() {
            const hasFailed = !leftAnswer.isStopping && !isAnswered();

            forgetLeftAnswer();
            endRun(hasFailed);
        }

        function forgetLeftAnswer() {
            leftAnswerCheck++;
            window.clearTimeout(leftAnswerTimer);

            if (leftAnswer) {
                leftAnswer = null;
                options.showLeftAnswer(false);
            }
        }

        function isAnswered() {
            const last = options.getLastMessage();

            return !!last && last.role === 'assistant' && !last.isStopped;
        }

        // No answer is being written. The messages go on when the one they waited for ended while the page loaded.
        function resumeAfterLoad() {
            if (options.getLastMessage() === undefined) {
                return;
            }

            if (!leftAt) {
                // The page before this one can have held a message back.
                sendNextSoon();

                return;
            }

            const elapsed = Date.now() - leftAt;
            const isSaved = isLeftMessageSaved();

            if (elapsed <= resumeWithinMs && isSaved && isAnswered()) {
                goOn();
            } else if (elapsed <= noticeWithinMs && (!isSaved || options.getLastMessage()?.role === 'user')) {
                // The server may not know yet that the page before this one is gone.
                checkLeftAnswerIn(leftAnswerRetryMs);
            } else {
                stayPaused();
            }
        }

        function isLeftMessageSaved() {
            if (!leftMessage) {
                return true;
            }

            // The user can have sent the same text before. Only the newest messages may be loaded, without the one before it.
            const messages = options.getMessages();
            const start = messages.findIndex(message => !!message.id && message.id === leftMessage.afterId) + 1;

            return messages.slice(start).some(message => message.role === 'user' && getText(message) === leftMessage.text);
        }

        function getText(message) {
            return (message.content || '').trim();
        }

        // Remembers that the messages were to go by themselves, for the page or the connection that takes over.
        function markAsLeft(isAnswering) {
            const messages = isAnswering ? options.getMessages() : [];
            const index = messages.findLastIndex(message => message.role === 'user');

            leftAt = Date.now();
            wasAnsweringWhenLeft = isAnswering;
            leftMessage = index < 0
                ? null
                : { text: getText(messages[index]), afterId: messages.slice(0, index).findLast(message => !!message.id)?.id };
        }

        function stayPaused() {
            leftAt = 0;
            save();
            refresh();
        }

        // The messages of the page before this one go by themselves again, the ones the user clicked first.
        function goOn() {
            leftAt = 0;
            isPaused = false;

            for (const card of cards.filter(card => card.wasClicked)) {
                card.wasClicked = false;

                if (card.state === states.queued) {
                    setState(card, states.next);
                } else if (card.settledState === states.queued) {
                    card.settledState = states.next;
                }
            }

            save();
            refresh();
            sendNextSoon();
        }

        // An answer ended. After one that failed the messages wait for the user.
        function endRun(hasFailed) {
            if (hasFailed) {
                isPaused = cards.length > 0;
                cards.filter(card => card.state === states.waiting).forEach(card => setState(card, states.queued));
            }

            // The server says what became of the messages it had before the answer ends. It could not when the
            // connection was lost.
            settleAll(hasFailed ? states.queued : states.next);
            refresh();
            sendNextSoon();
        }

        return {
            /*
             * Adds a message to the end of the queue. With `goesNext` it goes as soon as it can, as one the user chose Send now
             * for.
             */
            add: add,

            /* Shows the queue of a conversation. A new conversation that just got its id keeps the messages that wait for it. */
            setConversation(id) {
                const newId = id || '';

                if (newId === conversationId) {
                    return;
                }

                const kept = conversationId ? [] : cards;
                const isPageNew = conversationId === null;

                if (conversationId) {
                    // It never loaded, or the user goes to another one.
                    isDraftExpected = false;
                    clear();
                } else {
                    forgetLeftAnswer();
                    // They are kept under the id from here on.
                    cards = [];
                    save();
                }

                const key = findStorageKey(newId);
                const storedCards = (key ? readStoredCards(key) : [])
                    .filter(card => isKept(newId, card.leftAt));
                const stored = storedCards.map(card => createCard(card.id, card.text));

                conversationId = newId;
                cards = stored.concat(kept);
                list.prepend(...stored.map(card => card.element));

                // Nothing tells whether the answer the messages waited for has ended, so the user says when they go on.
                const isHeld = !!newId && storedCards.some(card => card.goesAtOnce && Date.now() - (Number(card.leftAt) || 0) <= resumeWithinMs);
                const isResuming = stored.length > 0 && (isHeld || !!options.resumesOnLoad(newId));

                isPaused = stored.length > 0 ? !isResuming : isPaused && kept.length > 0;
                // Nobody can tell what became of the answer of a conversation whose id the page never got.
                leftAt = isPaused && stored.length > 0 && newId && options.watchAnswer ? Math.max(...storedCards.map(card => Number(card.leftAt) || 0)) : 0;
                leftMessage = storedCards.find(card => card.leftMessage && typeof card.leftMessage.text === 'string')?.leftMessage ?? null;
                isConnectionLost = false;

                stored.forEach((card, index) => {
                    const state = storedCards[index].state;

                    card.isRestored = true;
                    card.wasClicked = !!leftAt && (state === states.steering || state === states.next);
                    card.steerId = storedCards[index].steerId;

                    if (state === states.steering && options.withdraw) {
                        settle(card, isResuming ? states.next : states.queued);
                    } else if (state === states.next && isResuming) {
                        setState(card, states.next);
                    }

                    if (typeof storedCards[index].editedText === 'string') {
                        startEditing(card, storedCards[index].editedText);
                    }
                });

                if (isPageNew && !newId) {
                    restoreDraft();
                }

                save();
                refresh();

                if (kept.length) {
                    sendNextSoon();
                }
            },

            /* The messages of the conversation were loaded and are shown. */
            loaded() {
                isConnectionLost = false;

                if (isDraftExpected) {
                    isDraftExpected = false;
                    restoreDraft();
                }

                refresh();
                checkLeftAnswer(true);
            },

            /*
             * The page goes away. Its messages go on by themselves on the page that takes over, once the answer ended, and what
             * the user was typing is put back there.
             */
            leave() {
                saveDraft();

                if (cards.length && (conversationId === '' || (options.watchAnswer && !isPaused))) {
                    markAsLeft(isBusy());
                    save();
                    leftAt = 0;
                } else if (cards.some(card => card.isEditing)) {
                    save();
                }
            },

            /* The browser shows the page again as it was when the user left it. Another page can have sent the messages. */
            returned() {
                const id = conversationId;

                this.end();

                if (isDraftStored) {
                    isDraftStored = false;
                    setInput('');
                }

                this.setConversation(id);
                restoreDraft();
            },

            /* The chat is gone, and the page that takes over has its messages. Nothing is sent or stored from here anymore. */
            end() {
                clear();
                conversationId = null;
            },

            /* Whether an answer is being written whose page is gone. */
            hasLeftAnswer: () => !!leftAnswer,

            /* The user stopped such an answer. */
            stopLeftAnswer: stopLeftAnswer,

            /* The chat started an answer, or can stop it now. */
            runChanged() {
                refresh();

                if (cards.some(card => card.state === states.waiting)) {
                    sendNextSoon();
                }
            },

            /*
             * An answer of this page ended. The next message goes, unless the answer failed: then it waits for the user.
             * An answer whose connection was lost can go on on the server, so the messages may go on after it.
             */
            runEnded(hasFailed, isLost) {
                if (isLost && options.watchAnswer && !isPaused && cards.length) {
                    isConnectionLost = true;
                    markAsLeft(true);
                    cards.forEach(card => { card.wasClicked = !isIdle(card); });
                    save();
                }

                forgetLeftAnswer();
                endRun(hasFailed);
            },

            /* A message joined the answer. The chat shows it where it did. */
            steerApplied(id) {
                const card = cards.find(card => card.steerId === id);

                if (card) {
                    detach(card);
                }
            },

            /* The answer ends without a message the server had. */
            steerNotApplied(id) {
                const card = cards.find(card => card.steerId === id);

                if (card && card.settledState === states.removed) {
                    detach(card);
                } else if (card && isWithServer(card)) {
                    setState(card, card.settledState || states.next);
                    sendNextSoon();
                }
            },

            /* Whether a message the user clicked goes before anything else. */
            hasNext: () => cards.some(card => card.state === states.next),

            /* Whether it is still unknown what became of a message the server had. */
            isSettling: () => cards.some(card => card.state === states.settling),

            /* The user stopped the answer, so nothing goes by itself until they send something again. */
            pause: pause,

            /* The user sent a message themselves: the queue goes on after its answer. */
            resume() {
                isPaused = false;
                leftAt = 0;
                refresh();
            },

            /* What held the queue up may be gone. */
            sendNextSoon: sendNextSoon,
        };
    }

    return {
        attach: attach,
    };
})();
