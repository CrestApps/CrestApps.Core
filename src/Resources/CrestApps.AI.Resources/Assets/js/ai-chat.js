/*
 * Figure markers: the short labels the model writes, turned into pictures by the host.
 *
 * Retrieval hands the model a label -- [fig:1] -- and keeps the picture's real link in the message's reference
 * map, the same way a text citation keeps its source behind "[doc:1]". A model asked to reproduce a long opaque
 * identifier does not reproduce it: it copies the shape and substitutes ordinals, so links to figures that were
 * never in the results came back as 404s. A label short enough to be written exactly, with the link put back
 * here where the model cannot reach it, is what stops that.
 *
 * It sits on window rather than inside the manager below so the host can reach it, and so its rules can be
 * exercised in a bare sandbox with no browser and no DOM -- see tests/realtime-client/figure-markers.test.js --
 * exactly as window.CoreAIRealtime exposes the microphone gate's rules.
 *
 * The same block sits at the top of chat-interaction.js: the two chat clients are separate bundles that share no
 * module of their own, and both render the same markdown. Change one, change the other.
 */
// CoreAIChatMarkers lives in chat-markers.js, which every chat surface loads before this file.

/*
 * AG-UI: what scripts on the page give the chat. A context provider returns entries ({ description, value }) the chat
 * sends with each message; a state provider shares a JSON object with the agent: get() returns it, and
 * apply(state, delta) receives the agent's changes (AG-UI STATE_SNAPSHOT and STATE_DELTA). Both are optional. A script
 * that runs before this file can set window.crestAppsAGUI = { _contextProviders: [...], _stateProvider: {...} }; this
 * keeps them.
 */
window.crestAppsAGUI = (function (registry) {
    registry._contextProviders = Array.isArray(registry._contextProviders) ? registry._contextProviders : [];
    registry._stateProvider = registry._stateProvider || null;
    registry.registerContextProvider = function (provider) {
        if (typeof provider === 'function') {
            registry._contextProviders.push(provider);
        }
    };
    registry.registerStateProvider = function (provider) {
        registry._stateProvider = provider && typeof provider === 'object' ? provider : null;
    };

    return registry;
})(window.crestAppsAGUI || {});

window.coreAIChatManager = function () {

    // Defaults (can be overridden by instanceConfig)
    var defaultConfig = {
        // UI defaults for generated media
        generatedImageAltText: 'Generated Image',
        generatedImageMaxWidth: 400,
        // Hosts a Markdown image in an answer may be loaded from (for example 'images.example.com' or
        // '*.example.com'). Empty means same-origin only; an image from anywhere else is shown as a plain link,
        // because the browser would send whatever the model put in its address as soon as the answer appeared.
        allowedImageHosts: [],
        downloadImageTitle: 'Download image',
        downloadChartTitle: 'Download chart as image',
        downloadChartButtonText: 'Download',
        userLabel: 'You',
        assistantLabel: 'Assistant',
        // AG-UI: the chat talks to the hub's RunAgent method, which streams AG-UI events (tool calls, reasoning,
        // shared state, approvals). 'legacy' keeps the text-only SendMessage stream.
        protocol: 'agui',
        // Sends the page the user is on (title, address, selected text) with each message, plus what the scripts
        // registered with window.crestAppsAGUI.registerContextProvider add.
        sendPageContext: true,
        // How many messages the chat loads at a time: the newest ones at first, and as many older ones each time the user
        // scrolls up. The input and the result of a tool call load when its card is opened. Without a number the whole
        // session is loaded at once.
        messageCount: null,
        earlierMessagesLabel: 'Load earlier messages',
        loadingMessagesLabel: 'Loading messages…',
        loadingEarlierMessagesLabel: 'Loading earlier messages…',
        messagesFailedLabel: 'The messages could not be loaded. Try again',
        aguiThinkingLabel: 'Thinking',
        aguiInputLabel: 'Input',
        aguiResultLabel: 'Result',
        aguiLoadingDetailsLabel: 'Loading details…',
        aguiDetailsFailedLabel: 'The details could not be loaded. Close and open this to try again.',
        aguiApprovalPrompt: 'Allow this action?',
        // Asked when an agent the assistant delegated to made the call; {0} is the agent's name.
        aguiAgentApprovalPrompt: 'Allow {0} to do this?',
        // Shown next to a call an agent made; {0} is the agent's title.
        aguiAgentLabel: 'by {0}',
        aguiAllowLabel: 'Allow',
        aguiDenyLabel: 'Deny',
        // What a form the agent asks to submit would save, or a field it asks to set, in the card the user answers.
        aguiChangesLabel: 'What changes',
        aguiNoChangesLabel: 'No field of this form was changed.',
        aguiNotOnPageLabel: 'This is not on the page you have open, so nothing would change.',
        aguiNoMatchLabel: 'The page has no field or button that clearly fits this, so nothing would change.',
        aguiReadOnlyLabel: 'This field is read-only, so nothing would change.',
        aguiCannotFillLabel: 'This field has an editor the chat cannot fill in, so nothing would change.',
        // Shown for a field in a form, which some pages submit as soon as a field changes.
        aguiMaySubmitLabel: 'The page may submit the whole form as soon as this field changes, with everything listed here.',
        // {0} is the address the form goes to, as in "POST /Admin/Bots/Edit/1".
        aguiSubmitsToLabel: 'The form goes to {0}',
        aguiChangedAgainLabel: 'The page changed after this was shown. Please check it again.',
        aguiOnLabel: 'On',
        aguiOffLabel: 'Off',
        aguiEmptyLabel: 'empty',
        // Removes the outlines the agent put on the page, by pointing at something or by filling in a field.
        aguiClearHighlightLabel: 'Clear highlight',
        aguiAllowedLabel: 'Allowed',
        aguiDeniedLabel: 'Denied',
        // A call whose result says that it failed or was refused.
        aguiFailedLabel: 'Failed',
        aguiWaitingLabel: 'Waiting for your answer',
        aguiRunningLabel: 'Running',
        // A call that never ran, because a call before it opened another page.
        aguiSkippedLabel: 'Skipped',
        // A call that had no result when the answer was stopped.
        aguiStoppedLabel: 'Stopped',
        // Shown under an answer the user stopped before it was complete.
        stoppedLabel: 'This answer was stopped before it was finished.',
        // Texts of the queue of messages sent while the AI is still answering, by the names in chat-queue.js.
        queueLabels: {},
        // Asked when the agent opened as many pages in a row as it may; {0} is how many it opened.
        aguiKeepGoingPrompt: 'I opened {0} pages in a row. Should I keep going?',
        aguiKeepGoingLabel: 'Keep going',
        aguiCurrentPageLabel: 'Current page',
        aguiSelectedTextLabel: 'Text the user selected on the page',
        // Friendly names of tools, keyed by tool name, shown on the tool cards.
        aguiToolLabels: {},
        // The persona's avatar shown on assistant messages in place of the robot icon, when set.
        assistantAvatarUrl: null,
        thumbsUpTitle: 'Thumbs up',
        thumbsDownTitle: 'Thumbs down',
        copyTitle: 'Click here to copy response to clipboard.',
        copiedTitle: 'Response copied to clipboard.',
        codeCopiedText: 'Copied!',
        copyResetDelayMs: 2000,
        widget: {
            chatWidgetContainer: null,
            chatWidgetStateName: null,
            chatHistorySection: null,
            showHistoryButton: null,
            closeHistoryButton: null,
            newChatButton: null,
            toggleButtonSelector: null,
            resetSizeButtonSelector: null,
            dragHandleSelector: '.ai-chat-widget-header',
            enableDragging: true,
            enableResizing: true,
            persistLayout: true,
            defaultWidth: null,
            defaultHeight: null,
            minWidth: 320,
            minHeight: 420,
            // 'floating' (default) or 'offcanvas'. See ai-chat-widget.js.
            displayMode: 'floating',
            // Where an offcanvas panel docks: 'end' (default) or 'start'.
            offcanvasPlacement: 'end'
        },
        messageTemplate: `
        <div class="ai-chat-messages">
            <div v-for="(message, index) in messages" :key="messageKey(message)" class="ai-chat-message-item">
                <div>
                    <div v-if="message.role === 'user'" class="ai-chat-message-heading ai-chat-message-heading-user">
                        <span class="ai-chat-msg-role ai-chat-msg-role-user">{{ userLabel }}</span>
                    </div>
                    <div v-else-if="message.role !== 'indicator'" class="ai-chat-message-heading ai-chat-message-heading-assistant">
                        <div :class="getAssistantRoleClasses(message)">
                            <span :class="getAssistantIconClasses(message, index)"><img v-if="getAssistantAvatarUrl(message)" class="ai-chat-assistant-avatar" :src="getAssistantAvatarUrl(message)" alt="" /><i v-else :class="getAssistantIcon(message)"></i></span>
                            <span class="ai-chat-message-role-label">{{ getAssistantLabel(message) }}</span>
                        </div>
                    </div>
                    <div class="ai-chat-message-body lh-base">
                        <h4 v-if="message.title">{{ message.title }}</h4>
                        <div v-html="message.htmlContent"></div>
                        <ol v-if="message.citationReferences && message.citationReferences.length" class="ai-chat-citation-list">
                            <li v-for="citation in message.citationReferences" :key="'citation-' + (citation.referenceKey || citation.displayIndex)" class="ai-chat-citation-item">
                                <a v-if="citation.link" :href="citation.link" :target="citation.isDownload ? null : '_blank'" :rel="citation.isDownload ? null : 'noopener noreferrer'">{{ citation.label }}</a>
                                <span v-else>{{ citation.label }}</span>
                            </li>
                        </ol>
                        <div v-if="message.isStopped" class="ai-chat-message-stopped"><i class="fa-solid fa-circle-stop" aria-hidden="true"></i> {{ stoppedLabel }}</div>
                        <span class="message-buttons-container" v-if="!isIndicator(message)">
                            <template v-if="metricsEnabled && message.role === 'assistant'">
                                <span class="ai-chat-message-assistant-feedback" :data-message-id="message.id">
                                    <button type="button" class="btn btn-sm btn-link text-success p-0 me-2 button-message-toolbox rate-up-btn" @click="rateMessage(message, true, $event)" :title="thumbsUpTitle">
                                        <i class="fa-regular fa-thumbs-up"></i>
                                    </button>
                                    <button type="button" class="btn btn-sm btn-link text-danger p-0 me-2 button-message-toolbox rate-down-btn" @click="rateMessage(message, false, $event)" :title="thumbsDownTitle">
                                        <i class="fa-regular fa-thumbs-down"></i>
                                    </button>
                                </span>
                            </template>
                            <button type="button" v-if="textToSpeechEnabled && !isConversationMode && message.role === 'assistant' && !message.isStreaming" class="btn btn-sm btn-link text-secondary p-0 me-1 button-message-toolbox" :class="{ 'tts-playing': ttsPlayingMessageIndex === index }" :data-tts-message-index="index" @click="toggleMessageTts(message, index)" :title="ttsPlayingMessageIndex === index ? 'Pause audio' : 'Read aloud'">
                                <span :class="ttsPlayingMessageIndex === index ? 'fa-solid fa-circle-pause' : 'fa-solid fa-circle-play'"></span>
                            </button>
                            <button type="button" class="btn btn-sm btn-link p-0 button-message-toolbox ai-response-copy-btn" :class="copiedMessageIndex === index ? 'text-success' : 'text-secondary'" :data-copy-message-index="index" @click="copyResponse(message, index, $event)" :title="copiedMessageIndex === index ? copiedTitle : copyTitle">
                                <i :class="copiedMessageIndex === index ? 'fa-solid fa-check' : 'fa-solid fa-copy'"></i>
                            </button>
                        </span>
                    </div>
                </div>
            </div>
            <div v-for="notification in notifications" :key="'notif-' + notification.type" class="ai-chat-notification" :class="'ai-chat-notification-' + (notification.type || 'info') + ' ' + (notification.cssClass || '')">
                <div class="ai-chat-notification-content">
                    <i v-if="notification.icon" :class="notification.icon" class="ai-chat-notification-icon"></i>
                    <span class="ai-chat-notification-text">{{ notification.content }}</span>
                    <button type="button" v-if="notification.dismissible" class="btn btn-sm btn-link p-0 ms-2 ai-chat-notification-dismiss" @click="dismissNotification(notification.type)" title="Dismiss">
                        <i class="fa-solid fa-xmark"></i>
                    </button>
                </div>
                <div v-if="notification.actions && notification.actions.length" class="ai-chat-notification-actions">
                    <button type="button" v-for="action in notification.actions" :key="action.name" class="btn btn-sm" :class="action.cssClass || 'btn-outline-secondary'" @click="handleNotificationAction(notification.type, action.name)">
                        <i v-if="action.icon" :class="action.icon" class="me-1"></i>
                        {{ action.label }}
                    </button>
                </div>
            </div>
        </div>
    `,
        indicatorTemplate: `
        <div class="ai-chat-message-heading ai-chat-message-heading-assistant">
            <div class="ai-chat-msg-role ai-chat-msg-role-assistant">
                {{ assistantIcon }}
                <span class="ai-chat-message-role-label">{{ assistantLabel }}</span>
            </div>
        </div>
    `
    };

    // Sanitize URLs to prevent javascript: protocol injection.
    function sanitizeUrl(url) {
        if (!url) return '';
        var trimmed = url.trim();
        if (/^javascript:/i.test(trimmed) || /^vbscript:/i.test(trimmed) || /^data:text\/html/i.test(trimmed)) {
            return '';
        }
        return url;
    }

    // Safely HTML-encode a string using the DOM (avoids regex-based HTML filtering).
    function escapeHtmlEntities(text) {
        var span = document.createElement('span');
        span.textContent = text;
        return span.innerHTML;
    }

    function containsFontAwesomePlaceholders(root) {
        if (!root || root.nodeType !== 1) {
            return false;
        }

        var selector = 'i[class*="fa-"],i.fa,i.fas,i.far,i.fab';
        if (typeof root.matches === 'function' && root.matches(selector)) {
            return true;
        }

        return typeof root.querySelector === 'function' && !!root.querySelector(selector);
    }

    function refreshFontAwesomeIcons(root) {
        var fontAwesome = window.FontAwesome;
        if (!containsFontAwesomePlaceholders(root) || !fontAwesome || !fontAwesome.dom || typeof fontAwesome.dom.i2svg !== 'function') {
            return;
        }

        fontAwesome.dom.i2svg({ node: root });
    }

    function observeFontAwesomeIcons(root) {
        if (!root || typeof MutationObserver === 'undefined') {
            return null;
        }

        var observer = new MutationObserver(function (mutations) {
            mutations.forEach(function (mutation) {
                mutation.addedNodes.forEach(function (node) {
                    refreshFontAwesomeIcons(node);
                });
            });
        });

        observer.observe(root, {
            childList: true,
            subtree: true
        });

        return observer;
    }

    function normalizeReference(reference) {
        if (!reference || typeof reference !== 'object') {
            return null;
        }

        const normalized = Object.assign({}, reference);
        normalized.index = normalized.index ?? normalized.Index ?? 0;
        normalized.text = normalized.text ?? normalized.Text ?? null;
        normalized.title = normalized.title ?? normalized.Title ?? null;
        normalized.link = sanitizeUrl(normalized.link ?? normalized.Link ?? null);
        normalized.referenceType = normalized.referenceType ?? normalized.ReferenceType ?? null;
        normalized.isGenerated = (normalized.isGenerated ?? normalized.IsGenerated) === true;
        normalized.isImage = (normalized.isImage ?? normalized.IsImage) === true;

        return normalized;
    }

    function isDownloadCitationReference(reference) {
        if (!reference || typeof reference !== 'object') {
            return false;
        }

        if (typeof reference.referenceType === 'string' && reference.referenceType.toLowerCase() === 'document') {
            return true;
        }

        if (typeof reference.link === 'string' && /\/ai\/documents\/.+\/download(?:$|\?)/i.test(reference.link)) {
            return true;
        }

        return false;
    }

    function normalizeReferences(references) {
        if (!references || typeof references !== 'object') {
            return {};
        }

        const normalized = {};

        for (const [key, value] of Object.entries(references)) {
            normalized[key] = normalizeReference(value) ?? {};
        }

        return normalized;
    }

    // Installed at the top of this file so it can be unit tested without a browser; see the comment there.

    /*
     * Reads a JSON response body, or explains why it is not JSON.
     *
     * fetch follows a redirect silently and reports the page it landed on as a success, so an endpoint that
     * answers "forbidden" with a redirect to a sign-in page arrives here as response.ok with HTML in it.
     * Calling response.json() on that throws "unexpected character at line 1 column 1", which is what the
     * reader was shown instead of being told they are not allowed to upload.
     *
     * Returns { ok, data, message }. A caller shows message when ok is false; it is never a parser error.
     */
    async function readJsonResponse(response, fallbackMessage) {
        const contentType = (response.headers && response.headers.get('content-type')) || '';

        if (contentType.toLowerCase().indexOf('json') < 0) {
            // A redirect that landed somewhere else is the common case and worth naming, because the endpoint
            // did not refuse -- something in front of it did.
            const message = response.redirected
                ? 'You may not be signed in, or you do not have permission for this. Please reload and try again.'
                : fallbackMessage;

            return { ok: false, data: null, message: message };
        }

        try {
            return { ok: true, data: await response.json(), message: null };
        } catch (error) {
            return { ok: false, data: null, message: fallbackMessage };
        }
    }

    const expandImageMarkers = window.CoreAIChatMarkers.expandImageMarkers;

    function getCitationLabel(reference, key) {
        return reference.title || reference.text || key;
    }

    // Which references are one citation, and how a repeated marker reads, are statements about strings and
    // live in chat-markers.js so every chat surface numbers them the same way. Without the module each
    // reference keeps an identity of its own and nothing merges, which is the numbering this script had
    // before it.
    let unmergedCitationCount = 0;
    const citationIdentity = window.CoreAIChatMarkers?.citationIdentity
        ?? (() => `unmerged-${++unmergedCitationCount}`);
    const splitCombinedCitations = window.CoreAIChatMarkers?.splitCombinedCitations
        ?? (content => content);
    const collapseRepeatedCitations = window.CoreAIChatMarkers?.collapseRepeatedCitations
        ?? (html => html);
    const separateAdjacentCitations = window.CoreAIChatMarkers?.separateAdjacentCitations
        ?? (html => html);
    const citationMarkerHtml = window.CoreAIChatMarkers?.citationMarkerHtml
        ?? (displayIndex => `<sup>${displayIndex}</sup>`);

    function buildCitationDisplay(content, references) {
        // Before anything looks for a reference key, the combined form the model tends to write is split into
        // the keys it means. A key that is not found is not replaced, and an unreplaced key reaches the reader
        // as a raw marker mid-sentence.
        let processedContent = splitCombinedCitations((content || '').trim());
        const messageReferences = normalizeReferences(references);
        const referenceEntries = Object.entries(messageReferences);

        if (!referenceEntries.length) {
            return { content: processedContent, citations: [] };
        }

        const citedRefs = referenceEntries.filter(([key]) => processedContent.includes(key));
        const generatedRefs = referenceEntries.filter(([key, value]) => value.isGenerated && !processedContent.includes(key));

        if (!citedRefs.length && !generatedRefs.length) {
            return { content: processedContent, citations: [] };
        }

        citedRefs.sort(([, a], [, b]) => a.index - b.index);
        generatedRefs.sort(([, a], [, b]) => a.index - b.index);

        const citations = [];
        const citationsByIdentity = new Map();
        const placeholders = [];
        let displayIndex = 1;

        for (const [key, value] of citedRefs) {
            const label = getCitationLabel(value, key);
            const link = value.link || null;
            const identity = citationIdentity(label, link);
            let citation = citationsByIdentity.get(identity);

            // Every reference still has its key replaced, so the text never keeps a raw key; what the merge
            // changes is only how many numbers the reader is given for them.
            if (!citation) {
                citation = {
                    referenceKey: key,
                    referenceKeys: [],
                    displayIndex: displayIndex++,
                    label: label,
                    link: link,
                    isDownload: isDownloadCitationReference(value),
                };

                citationsByIdentity.set(identity, citation);
                citations.push(citation);
            }

            citation.referenceKeys.push(key);

            const placeholder = `__CITE_${citation.displayIndex}_${value.index || citation.displayIndex}__`;
            processedContent = processedContent.replaceAll(key, placeholder);
            placeholders.push({ placeholder, displayIndex: citation.displayIndex, label: citation.label });
        }

        for (const entry of placeholders) {
            processedContent = processedContent.replaceAll(entry.placeholder, citationMarkerHtml(entry.displayIndex, entry.label));
        }

        // Merged citations can leave the same number twice over a sentence; that is collapsed before the
        // commas go in, or the reader is given "1,1".
        processedContent = collapseRepeatedCitations(processedContent);
        processedContent = separateAdjacentCitations(processedContent);

        // Generated files (such as exported tabular data) are always offered as a download even when
        // the model does not cite them inline, so the user never loses access to the produced file.
        for (const [key, value] of generatedRefs) {
            citations.push({
                referenceKey: key,
                referenceKeys: [key],
                displayIndex: displayIndex,
                label: getCitationLabel(value, key),
                link: value.link || null,
                isDownload: true,
                placeholder: null,
            });

            displayIndex++;
        }

        return {
            content: processedContent,
            // eslint-disable-next-line no-unused-vars -- the placeholder is left out of each citation on purpose.
            citations: citations.map(({ placeholder, ...citation }) => citation),
        };
    }

    function buildCopyContent(content, citations) {
        let copyContent = (content || '').trim();

        if (!copyContent || !Array.isArray(citations) || citations.length === 0) {
            return copyContent;
        }

        // Every key the citation absorbed is replaced, not just the first: a merged key left behind would
        // reach the clipboard as the raw reference token the reader never saw on the page.
        for (const citation of citations) {
            for (const key of (citation.referenceKeys?.length ? citation.referenceKeys : [citation.referenceKey])) {
                copyContent = copyContent.replaceAll(key, `[${citation.displayIndex}]`);
            }
        }

        copyContent += '\n\nReferences:\n';

        for (const citation of citations) {
            copyContent += `${citation.displayIndex}. ${citation.label}`;

            if (citation.link) {
                copyContent += ` - ${citation.link}`;
            }

            copyContent += '\n';
        }

        return copyContent.trimEnd();
    }

    function updateMessagePresentation(message, references) {
        const messageReferences = normalizeReferences(references ?? message.references);
        const rawContent = typeof message.rawContent === 'string'
            ? message.rawContent
            : typeof message.content === 'string'
                ? message.content
                : '';
        // Figure markers become images before anything else reads the content: the citation pass looks for its
        // own keys in what is left, and the markdown parser then sees an ordinary image.
        const displayContent = expandImageMarkers(rawContent, messageReferences);
        const citationDisplay = buildCitationDisplay(displayContent, messageReferences);

        message.rawContent = rawContent;
        message.content = rawContent;
        message.displayContent = citationDisplay.content;
        message.references = messageReferences;
        message.citationReferences = citationDisplay.citations;
        // Copied from the expanded content, so a copied answer carries the picture's link rather than a label
        // that means nothing outside this page.
        // Split here too: the copy is built from the expanded content rather than the display path's output,
        // so a combined marker would otherwise survive into the clipboard as a raw key.
        message.copyContent = buildCopyContent(splitCombinedCitations(displayContent), citationDisplay.citations);
        message.htmlContent = buildActivityHtml(message) + parseMarkdownContent(citationDisplay.content, message) + buildKeepGoingHtml(message);

        return message;
    }

    const aguiRegistry = window.crestAppsAGUI;

    const aguiDefaultToolLabels = {
        page_get_info: 'Reading the page',
        page_read_content: 'Reading the page\'s content',
        page_list_links: 'Looking at the page\'s links',
        page_navigate: 'Opening a page',
        page_list_form_fields: 'Reading the form',
        page_set_form_field: 'Filling in a field',
        page_set_live_field: 'Changing a setting',
        page_submit_form: 'Submitting the form',
        page_highlight_field: 'Highlighting a field',
        page_highlight_element: 'Highlighting on the page',
        page_clear_highlights: 'Clearing the highlights',
        update_shared_state: 'Updating what you share',
    };

    // The page tools that outline something on the page, which Clear highlight removes.
    const aguiOutliningTools = ['page_highlight_field', 'page_highlight_element', 'page_set_form_field', 'page_set_live_field'];

    // The page tools whose card names the field they work on.
    const aguiFieldTools = ['page_highlight_field', 'page_set_form_field', 'page_set_live_field'];

    // The order of ChatTurnToolCallStatus on the server, for tool calls loaded with a session.
    const aguiToolCallStatuses = ['requested', 'completed', 'awaitingApproval', 'approved', 'rejected', 'awaitingClient', 'stopped', 'failed'];

    function escapeHtmlText(text) {
        return String(text ?? '')
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;')
            .replace(/'/g, '&#39;');
    }

    function normalizeToolCallStatus(status) {
        if (typeof status === 'number') {
            return aguiToolCallStatuses[status] || 'requested';
        }

        if (typeof status === 'string' && status) {
            return status.charAt(0).toLowerCase() + status.slice(1);
        }

        return 'requested';
    }

    // withoutDetails: the ids of the calls that came without their result and long arguments, which are loaded when the user
    // opens the card.
    function normalizeToolCalls(toolCalls, withoutDetails) {
        if (!Array.isArray(toolCalls)) {
            return [];
        }

        return toolCalls
            .filter(call => call && (call.callId || call.id))
            .map(call => ({
                id: call.callId || call.id,
                name: call.name || '',
                // The title the person sees for the call, such as the agent's title for a call to an agent.
                displayText: call.displayText || '',
                arguments: call.arguments || '',
                // The sentence the server wrote about a call the user was asked to allow. It is text, never HTML.
                approvalSummary: call.approvalSummary || '',
                result: call.result || '',
                status: normalizeToolCallStatus(call.status),
                interruptId: call.interruptId || call.approvalRequestId || null,
                // A call that needed no approval of its own: it waited only for another call of its round, and nobody
                // allowed it.
                needsNoApproval: call.needsNoApproval === true,
                // The agent that made the call, when an agent the assistant delegated to made it.
                agentName: call.agentName || '',
                // The agent's title, which the person sees; the name is its id.
                agentDisplayText: call.agentDisplayText || '',
                // The assistant's call to that agent, which the call's card stands for.
                agentCallId: call.agentCallId || '',
                detailsOmitted: !!withoutDetails && withoutDetails.includes(call.callId || call.id),
                isOpen: false,
            }));
    }

    // Turns a field name into a label: "subject" -> "Subject", "contentItemId" -> "Content item id".
    function humanizeName(name) {
        const words = String(name || '')
            .replace(/[_.-]+/g, ' ')
            .replace(/([a-z0-9])([A-Z])/g, '$1 $2')
            .replace(/([A-Z]+)([A-Z][a-z])/g, '$1 $2')
            .trim()
            .split(/\s+/)
            .filter(Boolean)
            // Words after the first are lower-cased, except acronyms such as "ID" or "PR327".
            .map((word, index) => index > 0 && /^[A-Z][a-z]/.test(word) ? word.toLowerCase() : word);

        if (!words.length) {
            return '';
        }

        return words[0].charAt(0).toUpperCase() + words[0].slice(1) + (words.length > 1 ? ' ' + words.slice(1).join(' ') : '');
    }

    // Shows a call's input as labeled fields when it is a plain object, so a person reads "To", "Subject" and
    // "Message" instead of JSON. Anything else (an array, text that is not JSON) keeps the raw view. Each value is
    // cut at maxLength characters; a call that waits for an approval passes Infinity, so the person approves what
    // they read in full.
    function formatToolFields(text, maxLength) {
        const parsed = parseToolArguments(text);

        if (parsed === null || typeof parsed !== 'object' || Array.isArray(parsed)) {
            return null;
        }

        const rows = Object.keys(parsed).map(key => {
            const value = parsed[key];
            const shown = value !== null && typeof value === 'object'
                ? JSON.stringify(value)
                : String(value ?? '');

            return '<tr><th scope="row">' + escapeHtmlText(humanizeName(key)) + '</th><td><div class="ai-chat-agui-tool-value">' +
                escapeHtmlText(shown.length > maxLength ? shown.slice(0, maxLength) + '…' : shown) + '</div></td></tr>';
        });

        return rows.length
            ? '<table class="ai-chat-agui-tool-fields"><tbody>' + rows.join('') + '</tbody></table>'
            : null;
    }

    // The page tools whose card shows what the call would change on the page.
    const aguiChangingTools = ['page_submit_form', 'page_set_live_field'];

    // What a call that waits for an answer would change. Read from the page, so the model cannot leave a field out.
    function formatChanges(call) {
        const pageTools = window.CrestAppsWebMcpPageTools;

        if (!aguiChangingTools.includes(call.name) || !pageTools || !pageTools.describeChanges) {
            return '';
        }

        const { problem, changes, inForm, submitsTo } = pageTools.describeChanges(document, window.location, call.name, parseToolArguments(call.arguments) || {});
        const line = text => '<div>' + escapeHtmlText(text) + '</div>';
        const problemLabels = { otherPage: defaultConfig.aguiNotOnPageLabel, readOnly: defaultConfig.aguiReadOnlyLabel, cannotFill: defaultConfig.aguiCannotFillLabel };
        const show = value => typeof value === 'boolean'
            ? escapeHtmlText(value ? defaultConfig.aguiOnLabel : defaultConfig.aguiOffLabel)
            : value ? escapeHtmlText(value) : '<em>' + escapeHtmlText(defaultConfig.aguiEmptyLabel) + '</em>';
        let content = problem
            ? line(problemLabels[problem] || defaultConfig.aguiNoMatchLabel)
            : !changes.length
                ? line(defaultConfig.aguiNoChangesLabel)
                : '<table class="ai-chat-agui-tool-fields ai-chat-agui-tool-changes"><tbody>' + changes.map(change =>
                    '<tr><th scope="row">' + escapeHtmlText(change.label) + '</th><td><div class="ai-chat-agui-tool-value">' +
                    show(change.before) + ' → <strong>' + show(change.after) + '</strong></div></td></tr>').join('') + '</tbody></table>';

        if (inForm && call.name === 'page_set_live_field') {
            content += line(defaultConfig.aguiMaySubmitLabel);
        }

        if (submitsTo) {
            content += line(String(defaultConfig.aguiSubmitsToLabel).replace('{0}', () => submitsTo));
        }

        return '<div class="ai-chat-agui-tool-section"><div class="ai-chat-agui-tool-section-label">' + escapeHtmlText(defaultConfig.aguiChangesLabel) + '</div>' + content + '</div>';
    }

    function parseToolArguments(text) {
        if (!text) {
            return null;
        }

        try {
            return JSON.parse(text);
        } catch {
            return null;
        }
    }

    // What a call does, in the tool's own words: a sentence, and a line below it for each record the call is about.
    function getApprovalSentence(summary) {
        return String(summary || '').split('\n', 1)[0];
    }

    // The records are a list of their own that scrolls, so a long one never pushes the sentence out of view.
    function renderApprovalSummary(summary) {
        const sentence = getApprovalSentence(summary);
        const items = summary.split('\n').slice(1);
        const html = '<div class="ai-chat-agui-tool-approval-summary">' + escapeHtmlText(sentence) + '</div>';

        return items.length
            ? html + '<ul class="ai-chat-agui-tool-approval-items" tabindex="0" aria-label="' + escapeHtmlText(sentence) + '">' +
                items.map(item => '<li>' + escapeHtmlText(item) + '</li>').join('') + '</ul>'
            : html;
    }

    function describeToolCall(call) {
        const labels = Object.assign({}, aguiDefaultToolLabels, defaultConfig.aguiToolLabels || {});
        let label = labels[call.name] || call.displayText;

        if (!label) {
            label = humanizeName(call.name || 'tool');
        }

        const args = parseToolArguments(call.arguments);

        if (args && aguiFieldTools.includes(call.name) && args.field) {
            label += ': ' + args.field;
        } else if (args && call.name === 'page_highlight_element' && args.text) {
            label += ': ' + args.text;
        } else if (args && call.name === 'page_navigate' && args.url) {
            label += ': ' + args.url;
        } else if (args && call.name === 'page_submit_form' && args.button) {
            label += ': ' + args.button;
        }

        return label;
    }

    function formatToolText(text, maxLength) {
        const parsed = parseToolArguments(text);
        let value = parsed !== null && typeof parsed === 'object' ? JSON.stringify(parsed, null, 2) : String(text ?? '');

        if (value.length > maxLength) {
            value = value.slice(0, maxLength) + '…';
        }

        return value;
    }

    // Runs page_clear_highlights in this tab, the same tool the agent calls.
    function clearPageHighlights() {
        const pageTools = window.CrestAppsWebMcpPageTools;
        const tool = pageTools && document.modelContext ? pageTools.getRegisteredTool(document.modelContext, 'page_clear_highlights') : null;

        if (tool) {
            tool.execute({});
        }
    }

    function buildActivityHtml(message) {
        const toolCalls = Array.isArray(message.toolCalls) ? message.toolCalls : [];
        const parts = [];

        if (message.reasoning) {
            parts.push('<details class="ai-chat-agui-reasoning"><summary>' + escapeHtmlText(defaultConfig.aguiThinkingLabel) +
                '</summary><div class="ai-chat-agui-reasoning-text">' + escapeHtmlText(message.reasoning) + '</div></details>');
        }

        // A call the user answered keeps its card in the message that asked; see joinAnsweredCalls.
        const ownCalls = toolCalls.filter(call => !call.answeredEarlier);

        // A call an agent made stands for the assistant's call to that agent: one card per tool, which names the agent.
        const agentCallIds = new Set(ownCalls.filter(call => call.agentCallId).map(call => call.agentCallId));

        // The page a call opens ends the turn, so the calls after it never ran.
        const hasOpenedPage = !message.isStreaming && toolCalls.some(call => PAGE_OPENING_TOOLS.includes(call.name) && call.status === 'completed');

        for (const call of ownCalls) {
            if (agentCallIds.has(call.id)) {
                continue;
            }

            let status = call.isRunning ? 'requested' : call.hasFailed ? 'failed' : call.status || 'requested';

            if (status === 'requested' && hasOpenedPage) {
                status = 'skipped';
            }

            let icon = 'fa-solid fa-circle-notch fa-spin';
            let state = defaultConfig.aguiRunningLabel;

            if (status === 'completed' || status === 'approved') {
                icon = 'fa-solid fa-check';
                state = status === 'approved' && !call.needsNoApproval ? defaultConfig.aguiAllowedLabel : '';
            } else if (status === 'rejected') {
                icon = 'fa-solid fa-ban';
                state = defaultConfig.aguiDeniedLabel;
            } else if (status === 'failed') {
                icon = 'fa-solid fa-triangle-exclamation';
                state = defaultConfig.aguiFailedLabel;
            } else if (status === 'skipped') {
                icon = 'fa-solid fa-minus';
                state = defaultConfig.aguiSkippedLabel;
            } else if (status === 'stopped') {
                icon = 'fa-solid fa-circle-stop';
                state = defaultConfig.aguiStoppedLabel;
            } else if (status === 'awaitingApproval') {
                icon = 'fa-solid fa-hand';
                state = defaultConfig.aguiWaitingLabel;
            }

            // What the call does, in the tool's own words. It is part of the question while the call waits for an answer,
            // right above the buttons, so the arguments never push it out of view. Afterwards it is above the arguments.
            const isAsking = status === 'awaitingApproval' && Boolean(call.interruptId);
            let details = call.approvalSummary && !isAsking
                ? '<div class="ai-chat-agui-tool-section">' + renderApprovalSummary(call.approvalSummary) + '</div>'
                : '';

            if (call.detailsOmitted) {
                details += '<div class="ai-chat-agui-tool-section" role="status">' +
                    escapeHtmlText(call.detailsFailed ? defaultConfig.aguiDetailsFailedLabel : defaultConfig.aguiLoadingDetailsLabel) + '</div>';
            } else if (call.arguments && call.arguments !== '{}') {
                // A call that waits for an approval shows its whole input: the person must not approve text they
                // could not read. Long values scroll inside the card instead.
                const inputLimit = status === 'awaitingApproval' ? Infinity : 2000;
                const fields = formatToolFields(call.arguments, inputLimit);

                details += fields
                    ? '<div class="ai-chat-agui-tool-section">' + fields + '</div>'
                    : '<div class="ai-chat-agui-tool-section"><div class="ai-chat-agui-tool-section-label">' + escapeHtmlText(defaultConfig.aguiInputLabel) +
                        '</div><pre>' + escapeHtmlText(formatToolText(call.arguments, inputLimit)) + '</pre></div>';
            }

            if (status === 'awaitingApproval') {
                call.shownChanges = formatChanges(call);
                details += call.shownChanges + (call.hasChangedAgain
                    ? '<div class="ai-chat-agui-tool-section" role="alert"><strong>' + escapeHtmlText(defaultConfig.aguiChangedAgainLabel) + '</strong></div>'
                    : '');
            }

            if (call.result && !call.detailsOmitted) {
                details += '<div class="ai-chat-agui-tool-section"><div class="ai-chat-agui-tool-section-label">' + escapeHtmlText(defaultConfig.aguiResultLabel) +
                    '</div><pre>' + escapeHtmlText(formatToolText(call.result, 2000)) + '</pre></div>';
            }

            // The agent that made the call, by its title.
            const agentLabel = call.agentName ? (call.agentDisplayText || describeToolCall({ name: call.agentName })) : '';
            const summary = '<i class="' + icon + '" aria-hidden="true"></i> <span class="ai-chat-agui-tool-name">' + escapeHtmlText(describeToolCall(call)) + '</span>' +
                (agentLabel ? ' <span class="ai-chat-agui-tool-agent">' + escapeHtmlText(String(defaultConfig.aguiAgentLabel).replace('{0}', () => agentLabel)) + '</span>' : '') +
                (state ? ' <span class="ai-chat-agui-tool-state">' + escapeHtmlText(state) + '</span>' : '');
            let html = '<div class="ai-chat-agui-tool ai-chat-agui-tool-' + escapeHtmlText(status) + '" data-agui-tool-call="' + escapeHtmlText(call.id) + '">';

            // A call that waits for an approval shows what would run, so the person reads it before answering.
            html += details
                ? '<details' + (status === 'awaitingApproval' || call.isOpen ? ' open' : '') + '><summary>' + summary + '</summary>' + details + '</details>'
                : '<div class="ai-chat-agui-tool-summary">' + summary + '</div>';

            if (isAsking) {
                // A call an agent made names the agent, so the user knows who asks.
                const approvalPrompt = call.agentName
                    ? String(defaultConfig.aguiAgentApprovalPrompt).replace('{0}', () => agentLabel)
                    : defaultConfig.aguiApprovalPrompt;

                html += '<div class="ai-chat-agui-approval" role="group" aria-label="' + escapeHtmlText(approvalPrompt) + '">' +
                    (call.approvalSummary ? renderApprovalSummary(call.approvalSummary) : '') +
                    '<span>' + escapeHtmlText(approvalPrompt) + '</span>' +
                    '<button type="button" class="btn btn-sm btn-primary" data-agui-interrupt="' + escapeHtmlText(call.interruptId) + '" data-agui-approved="true">' + escapeHtmlText(defaultConfig.aguiAllowLabel) + '</button>' +
                    '<button type="button" class="btn btn-sm btn-outline-secondary" data-agui-interrupt="' + escapeHtmlText(call.interruptId) + '" data-agui-approved="false">' + escapeHtmlText(defaultConfig.aguiDenyLabel) + '</button></div>';
            }

            html += '</div>';
            parts.push(html);
        }

        // The user clears the outlines the agent drew on what it pointed at or filled in, without asking the agent: one
        // button for the message. The stylesheet shows it only while something on the page is outlined, however the
        // outlines were removed.
        if (toolCalls.some(call => aguiOutliningTools.includes(call.name) && call.status === 'completed')) {
            parts.push('<div class="ai-chat-agui-actions"><button type="button" class="btn btn-sm btn-outline-secondary" data-agui-clear-highlights="true">' +
                escapeHtmlText(defaultConfig.aguiClearHighlightLabel) + '</button></div>');
        }

        if (!parts.length) {
            return '';
        }

        return DOMPurify.sanitize('<div class="ai-chat-agui-activity">' + parts.join('') + '</div>');
    }

    // The question whether the agent may open more pages. It comes after the message's text, which says what is next.
    function buildKeepGoingHtml(message) {
        if (!message.pagesOpenedInARow) {
            return '';
        }

        return DOMPurify.sanitize('<div class="ai-chat-agui-approval"><span>' + escapeHtmlText(String(defaultConfig.aguiKeepGoingPrompt).replace('{0}', () => message.pagesOpenedInARow)) + '</span>' +
            '<button type="button" class="btn btn-sm btn-primary" data-agui-keep-going="true">' + escapeHtmlText(defaultConfig.aguiKeepGoingLabel) + '</button></div>');
    }

    function cloneJson(value) {
        return value === undefined ? undefined : JSON.parse(JSON.stringify(value));
    }

    // Applies the add, replace and remove operations of a JSON Patch, the ones the server sends.
    function applyJsonPatch(document, operations) {
        let result = cloneJson(document) ?? {};

        for (const operation of operations || []) {
            if (!operation || typeof operation.path !== 'string') {
                continue;
            }

            if (operation.path === '') {
                if (operation.op === 'replace' && operation.value && typeof operation.value === 'object') {
                    result = cloneJson(operation.value);
                }

                continue;
            }

            const segments = operation.path.slice(1).split('/').map(segment => segment.replace(/~1/g, '/').replace(/~0/g, '~'));
            const key = segments.pop();
            let parent = result;

            for (const segment of segments) {
                parent = parent == null ? undefined : parent[Array.isArray(parent) ? Number(segment) : segment];
            }

            if (parent == null || typeof parent !== 'object') {
                continue;
            }

            if (Array.isArray(parent)) {
                const index = key === '-' ? parent.length : Number(key);

                if (operation.op === 'add') {
                    parent.splice(index, 0, cloneJson(operation.value));
                } else if (operation.op === 'replace') {
                    parent[index] = cloneJson(operation.value);
                } else if (operation.op === 'remove') {
                    parent.splice(index, 1);
                }
            } else if (operation.op === 'remove') {
                delete parent[key];
            } else if (operation.op === 'add' || operation.op === 'replace') {
                parent[key] = cloneJson(operation.value);
            }
        }

        return result;
    }

    function newAGUIId() {
        if (window.crypto && typeof window.crypto.randomUUID === 'function') {
            return window.crypto.randomUUID().replace(/-/g, '');
        }

        return Date.now().toString(36) + Math.random().toString(36).slice(2);
    }

    // The page tools after which another page loads: one opens it, one submits a form. The run that calls one ends there,
    // and the chat on the new page continues it with that page's tools.
    const PAGE_OPENING_TOOLS = ['page_navigate', 'page_submit_form'];
    // How long the chat waits for the page to go away after such a run, before it continues the run on this page.
    const PAGE_STAYS_AFTER_MS = 2000;
    // How long it waits for a page that has begun to load.
    const PAGE_LOADS_WITHIN_MS = 30000;
    const CONTINUE_RUN_STORAGE_KEY = 'crestapps-agui-continue-run';
    const CONTINUE_RUN_MAX_WAIT_MS = 120000;
    // How many older messages are loaded when the page has no number of its own: a late answer can leave such a chat with
    // only the newest ones.
    const DEFAULT_MESSAGE_COUNT = 10;
    // How far from the top the older messages are loaded.
    const EARLIER_MESSAGES_MARGIN = '300px 0px 0px 0px';
    const MAX_CONTINUE_RUN_DEPTH = 5;

    function readContinueRunMarker() {
        try {
            const value = JSON.parse(window.sessionStorage.getItem(CONTINUE_RUN_STORAGE_KEY) || 'null');

            return value && typeof value.sessionId === 'string' ? value : null;
        } catch (e) {
            return null;
        }
    }

    function writeContinueRunMarker(marker) {
        try {
            if (marker) {
                window.sessionStorage.setItem(CONTINUE_RUN_STORAGE_KEY, JSON.stringify(marker));
            } else {
                window.sessionStorage.removeItem(CONTINUE_RUN_STORAGE_KEY);
            }
        } catch (e) {
            // Without session storage the chat does not continue on the next page.
        }
    }

    const renderer = new marked.Renderer();

    // Modify the link rendering to open in a new tab
    renderer.link = function (data) {
        var href = sanitizeUrl(data.href);
        if (!href) return data.text || '';
        return `<a href="${href}" target="_blank" rel="noopener noreferrer">${data.text}</a>`;
    };

    // Custom code block renderer with highlight.js integration and copy button.
    renderer.code = function (data) {
        var code = data.text || '';
        var lang = (data.lang || '').trim();
        var highlighted = code;

        if (typeof hljs !== 'undefined') {
            if (lang && hljs.getLanguage(lang)) {
                try {
                    highlighted = hljs.highlight(code, { language: lang }).value;
                } catch (_) { /* best effort */ }
            } else {
                try {
                    highlighted = hljs.highlightAuto(code).value;
                } catch (_) { /* best effort */ }
            }
        } else {
            highlighted = escapeHtmlEntities(code);
        }

        var langDisplay = lang ? escapeHtmlEntities(lang) : 'code';
        return `<div class="ai-code-block"><div class="ai-code-header"><span class="ai-code-lang"><i class="fa-solid fa-code"></i> ${langDisplay}</span><button type="button" class="ai-code-copy-btn" title="Copy code"><i class="fa-regular fa-copy"></i></button></div><pre><code class="hljs${lang ? ' language-' + lang : ''}">${highlighted}</code></pre></div>`;
    };

    // Custom image renderer for generated images with thumbnail styling and download button.
    // Handles both URL and data-URI sources (data URIs are converted to blobs for download).
    renderer.image = function (data) {
        const src = sanitizeUrl(data.href);
        if (!src) return '';
        // An image from a host the page does not trust is never drawn: it is a request the model chose the address
        // of. It is shown as a link instead, and the visitor decides whether to follow it.
        if (!window.CoreAIImages.isAllowedSource(src, { allowedHosts: defaultConfig.allowedImageHosts })) {
            return window.CoreAIImages.linkHtml(src, data.text);
        }

        const alt = data.text || defaultConfig.generatedImageAltText;
        const maxWidth = defaultConfig.generatedImageMaxWidth;
        // Spans, not divs. A figure marker is often written mid-sentence -- "Figures [fig:1], [fig:2] and
        // [fig:3] show..." -- and a block element cannot sit inside a paragraph: the browser closes the <p>
        // at the first one, so the sentence is torn into fragments and the commas between the markers are
        // left stranded on their own lines. Inline-block keeps the figure looking exactly the same while
        // remaining something a paragraph can legally contain.
        // The download sits over the picture's lower corner rather than on a line of its own beneath it.
        // A row of its own cost a band of vertical space under every figure, which a conversation full of
        // them pays for once per figure. The link itself is unchanged -- same address, same download
        // attribute, same behaviour -- only where it is drawn.
        return `<span class="generated-image-container">
        <img src="${src}" alt="${alt}" class="img-thumbnail" style="max-width: ${maxWidth}px; height: auto;" />
        <a href="${src}" target="_blank" download="${alt}" title="${defaultConfig.downloadImageTitle}" class="btn btn-sm btn-outline-secondary ai-download-image">
            <i class="fa-solid fa-download"></i>
        </a>
    </span>`;
    };

    // Chart counter for unique IDs
    let chartCounter = 0;

    // Collector for charts discovered during marked parsing.
    let _pendingCharts = [];

    // Global chart config map: any page (e.g., Chat Interactions) that uses
    // the shared marked instance can call window.renderPendingCharts() after
    // its DOM update to render charts it didn't create itself.
    window.__chartConfigs = window.__chartConfigs || {};

    function createChartHtml(chartId) {
        // No position here: the sanitizer keeps none in a message's style. The container is made relative when the chart
        // is drawn, which is when Chart.js needs it.
        return `<div class="chart-container" style="width: 100%; max-width: 560px; min-height: 420px;">`
            + `<canvas id="${chartId}"></canvas>`
            + `</div>`
            + `<div class="mt-2">`
            + `<button type="button" class="btn btn-sm btn-outline-secondary download-chart-btn" data-chart-id="${chartId}" title="${defaultConfig.downloadChartTitle}">`
            + `<i class="fa-solid fa-download"></i> ${defaultConfig.downloadChartButtonText}`
            + `</button>`
            + `</div>`;
    }

    // The marker itself is read by chat-markers.js, shared with every other chat surface, so the three of them
    // cannot disagree about what a marker is. Everything below -- the container, the id scheme, the Chart.js
    // call -- is this surface's own and legitimately differs from the others.
    const findChartMarker = window.CoreAIChatMarkers.findChartMarker;

    // Register [chart:{...json...}] as a native marked block extension so the
    // markdown parser handles chart markers inline with surrounding text.
    marked.use({
        extensions: [{
            name: 'chart',
            level: 'block',
            start(src) {
                const idx = src.indexOf('[chart:');
                return idx >= 0 ? idx : undefined;
            },
            tokenizer(src) {
                const extracted = findChartMarker(src);
                if (!extracted || extracted.startIndex !== 0) {
                    return undefined;
                }

                const chartId = `chat_chart_${++chartCounter}`;

                return {
                    type: 'chart',
                    raw: src.substring(0, extracted.endIndex),
                    chartId: chartId,
                    json: extracted.json,
                };
            },
            renderer(token) {
                _pendingCharts.push({ chartId: token.chartId, config: token.json });
                window.__chartConfigs[token.chartId] = token.json;
                return createChartHtml(token.chartId);
            }
        }]
    });

    // An image the assistant named but the server will not serve. The address is written by a language
    // model from what retrieval handed it, so a mistyped or invented one is possible, and the browser's
    // default for that is a broken-image icon captioned with the alt text -- which reads as a real picture
    // that failed to arrive. Saying plainly that it could not be loaded is both truer and quieter.
    //
    // Wired here rather than as an inline onerror attribute because message bodies go through DOMPurify,
    // which strips event-handler attributes.
    function markBrokenImagesInMessage() {
        // Scanning the document rather than one message, because the value threaded through the render
        // path is the message DATA object -- the thing carrying content, references and pending charts --
        // and not the element it was rendered into. Wiring is idempotent via the data-broken-wired mark,
        // so re-scanning after each render costs a query over the handful of images already handled.
        if (typeof document === 'undefined' || typeof requestAnimationFrame !== 'function') {
            return;
        }

        // Deferred for the same reason the charts below are: the render that produced these elements has
        // not necessarily been flushed to the DOM when this runs.
        requestAnimationFrame(wireBrokenImageHandlers);
        requestAnimationFrame(wireImageZoom);
    }

    // A picture arrives after the markdown is handed back -- the view writes it, and a streamed answer
    // rewrites it on every chunk -- so zooming cannot be attached once at load. It is attached on the same
    // pass as the broken-image handler above, and the attribute marks a picture already attached so a
    // re-render does not bind it a second time.
    function wireImageZoom() {
        // The library is the host's to load. Without it the picture is still shown and still downloadable;
        // only the enlarging is missing, so this is not worth failing a render over.
        if (typeof mediumZoom !== 'function') {
            return;
        }

        const images = document.querySelectorAll('.generated-image-container img:not([data-zoom-wired])');

        if (images.length === 0) {
            return;
        }

        for (const image of images) {
            image.setAttribute('data-zoom-wired', 'true');
        }

        mediumZoom(images, {
            // The drawing is bounded by the window rather than by this margin, so the margin is kept
            // small: an ingested figure is read detail by detail, and every pixel given away here comes
            // off the size it is read at.
            margin: 16,
            background: 'rgba(15, 15, 15, 0.92)',
        });
    }

    function wireBrokenImageHandlers() {
        const images = document.querySelectorAll('.generated-image-container img:not([data-broken-wired])');

        for (const image of images) {
            image.setAttribute('data-broken-wired', 'true');
            image.addEventListener('error', function () {
                const container = image.closest('.generated-image-container');

                if (!container || container.dataset.brokenHandled) {
                    return;
                }

                container.dataset.brokenHandled = 'true';
                container.hidden = true;

                const note = document.createElement('p');
                note.className = 'text-muted small fst-italic mb-2';
                note.textContent = image.alt
                    ? `(the picture "${image.alt}" could not be loaded)`
                    : '(that picture could not be loaded)';
                container.insertAdjacentElement('afterend', note);
            }, { once: true });
        }
    }

    function renderMessageMedia(message) {
        markBrokenImagesInMessage();

        if (!message || !message._pendingCharts || !message._pendingCharts.length) {
            return;
        }

        // Copy and clear pending charts immediately to prevent duplicate renders.
        const charts = [...message._pendingCharts];
        message._pendingCharts = [];

        // Defer to requestAnimationFrame so the browser has fully laid out the
        // canvas elements before Chart.js reads their dimensions.
        requestAnimationFrame(() => {
            for (const c of charts) {
                renderChartOnCanvas(c.chartId, c.config);
            }
        });
    }

    function renderChartOnCanvas(chartId, config) {
        const canvas = document.getElementById(chartId);
        if (!canvas) {
            return false;
        }

        if (typeof Chart === 'undefined') {
            console.warn('Chart.js is not loaded. To render interactive charts, include the Chart.js library on the page (e.g., <script src="https://cdn.jsdelivr.net/npm/chart.js@4/dist/chart.umd.min.js"></script>).');
            return false;
        }

        // When the canvas is inside a hidden container (e.g., a widget panel with
        // display:none), it has zero dimensions and Chart.js cannot render correctly.
        // Keep the config in __chartConfigs so renderPendingCharts() can retry later
        // once the container becomes visible.
        if (canvas.offsetParent === null) {
            window.__chartConfigs[chartId] = config;
            return false;
        }

        try {
            if (canvas._chartInstance) {
                canvas._chartInstance.destroy();
            }

            const cfg = typeof config === 'string' ? JSON.parse(config) : config;
            cfg.options ??= {};
            cfg.options.responsive = true;
            cfg.options.maintainAspectRatio = true;
            cfg.options.aspectRatio ??= 4 / 3;

            // Chart.js sizes a responsive chart from its container, which has to be positioned. A message's style keeps no
            // position, so it is set here, on the container the chat rendered around this canvas.
            if (canvas.parentElement) {
                canvas.parentElement.style.position = 'relative';
            }

            canvas._chartInstance = new Chart(canvas, cfg);
            delete window.__chartConfigs[chartId];
            return true;
        } catch (e) {
            console.error('Error creating chart:', e);
            return false;
        }
    }

    // Global function: renders any chart canvases whose configs are in the
    // global __chartConfigs map. Called by pages (e.g., Chat Interactions)
    // that share the marked instance but have their own rendering pipeline.
    window.renderPendingCharts = function () {
        if (typeof Chart === 'undefined') {
            return;
        }

        const configs = window.__chartConfigs;
        if (!configs) {
            return;
        }

        requestAnimationFrame(() => {
            for (const chartId of Object.keys(configs)) {
                renderChartOnCanvas(chartId, configs[chartId]);
            }
        });
    };

    // Parse markdown content via marked (which natively handles [chart:...] markers
    // through the registered extension) and collect pending chart configs for later
    // Chart.js rendering.
    // A markdown table becomes a bare <table>, which Bootstrap leaves completely unstyled: it renders
    // as cramped, borderless text that reads as plain output rather than a table. Adding the framework's
    // own classes styles it wherever Bootstrap is loaded, and the wrapper lets a wide table scroll on
    // its own instead of stretching the conversation. Markdown tables cannot nest, so the plain
    // replacement is safe.
    function styleMarkdownTables(html) {
        return html
            .replace(/<table>/g, '<div class="table-responsive"><table class="table table-sm table-bordered table-striped align-middle">')
            .replace(/<\/table>/g, '</table></div>');
    }

    function parseMarkdownContent(content, message) {
        _pendingCharts = [];
        const html = styleMarkdownTables(marked.parse(content, { renderer }));
        message._pendingCharts = _pendingCharts.length > 0 ? [..._pendingCharts] : [];
        const sanitizedHtml = window.CoreAIImages.sanitize(DOMPurify, html, { ADD_TAGS: ['canvas'], ADD_ATTR: ['target'] }, { allowedHosts: defaultConfig.allowedImageHosts });

        // Optional, shared with every chat surface: a run of pictures becomes one stacked carousel.
        return window.CoreAIChatImageCarousel ? window.CoreAIChatImageCarousel.stackAdjacentImages(sanitizedHtml) : sanitizedHtml;
    }

    function compactObject(source) {
        if (!source || typeof source !== 'object') {
            return {};
        }

        return Object.fromEntries(
            Object.entries(source).filter(([, value]) => value !== undefined)
        );
    }

    // Fills the {{ assistantLabel }} and {{ assistantIcon }} tokens of the typing indicator. The icon is the avatar
    // image when one is configured and the animated robot otherwise.
    function resolveIndicatorTemplate(template, assistantLabel, assistantAvatarUrl) {
        if (!template) {
            return template;
        }

        const encodedAssistantLabel = escapeHtmlEntities(assistantLabel || 'Assistant');
        const avatarUrl = sanitizeUrl(assistantAvatarUrl);
        const assistantIcon = avatarUrl
            ? '<span class="ai-streaming-avatar"><img class="ai-chat-assistant-avatar" src="' + escapeHtmlAttribute(avatarUrl) + '" alt="" /></span>'
            : '<span class="ai-streaming-icon"><i class="fa fa-robot" style="display: inline-block;"></i></span>';

        return template
            .replace(/\{\{\s*assistantLabel\s*\}\}/g, encodedAssistantLabel)
            .replace(/\{\{\s*assistantIcon\s*\}\}/g, assistantIcon);
    }

    function escapeHtmlAttribute(text) {
        return escapeHtmlEntities(text).replace(/"/g, '&quot;').replace(/'/g, '&#39;');
    }

    const initialize = (instanceConfig) => {
        const normalizedInstanceConfig = compactObject(instanceConfig);
        const normalizedWidgetConfig = compactObject(normalizedInstanceConfig.widget);
        const config = Object.assign({}, defaultConfig, normalizedInstanceConfig);
        config.widget = Object.assign({}, defaultConfig.widget || {}, normalizedWidgetConfig);
        config.indicatorTemplate = resolveIndicatorTemplate(config.indicatorTemplate, config.assistantLabel, config.assistantAvatarUrl);
        const hasWidgetConfig = !!(normalizedWidgetConfig.chatWidgetContainer && normalizedWidgetConfig.chatWidgetStateName);
        const widgetBehavior = window.coreAIChatWidgetBehavior || null;
        // Keep defaultConfig in sync so renderers use overridden values
        defaultConfig = config;

        if (!config.signalRHubUrl) {
            console.error('The signalRHubUrl is required.');
            return;
        }

        if (!config.appElementSelector) {
            console.error('The appElementSelector is required.');
            return;
        }

        if (!config.chatContainerElementSelector) {
            console.error('The chatContainerElementSelector is required.');
            return;
        }

        if (!config.inputElementSelector) {
            console.error('The inputElementSelector is required.');
            return;
        }

        if (!config.sendButtonElementSelector) {
            console.error('The sendButtonElementSelector is required.');
            return;
        }

        // Not part of the app's state: the template asks for a key while it is drawn.
        const messageKeys = new WeakMap();
        let lastMessageKey = 0;

        const appDefinition = {
            data() {
                return {
                    inputElement: null,
                    buttonElement: null,
                    chatContainer: null,
                    placeholder: null,
                    isSessionStarted: false,
                    isPlaceholderVisible: true,
                    isStreaming: false,
                    isNavigatingAway: false,
                    // Until when a page the assistant opens can take the place of this one.
                    pageClosesUntil: 0,
                    hasEnded: false,
                    // An answer that ended whose page was gone, and that could not be shown yet.
                    hasMissedAnswer: false,
                    autoScroll: true,
                    stream: null,
                    pageTools: null,
                    aguiRun: null,
                    // The user stopped an answer, and no other one has started since.
                    isStoppedRunEnding: false,
                    aguiDisabled: false,
                    sharedStateCache: null,
                    lastPageSelection: null,
                    messages: [],
                    // The part of the session that is loaded: whether its newest messages are, and whether it has more.
                    isHistoryLoaded: false,
                    hasEarlierMessages: false,
                    oldestMessageId: null,
                    historyStatus: '',
                    historyRequest: 0,
                    hasScrolledUp: false,
                    lastScrollTop: 0,
                    notifications: [],
                    prompt: '',
                    documents: config.existingDocuments || [],
                    isUploading: false,
                    isDocumentOperationPending: false,
                    documentOperationQueue: null,
                    uploadErrors: [],
                    isDragOver: false,
                    documentBar: null,
                    metricsEnabled: !!config.metricsEnabled,
                    userLabel: config.userLabel,
                    assistantLabel: config.assistantLabel,
                    assistantAvatarUrl: sanitizeUrl(config.assistantAvatarUrl) || null,
                    thumbsUpTitle: config.thumbsUpTitle,
                    thumbsDownTitle: config.thumbsDownTitle,
                    copyTitle: config.copyTitle,
                    copiedTitle: config.copiedTitle,
                    stoppedLabel: config.stoppedLabel,
                    isRecording: false,
                    mediaRecorder: null,
                    preRecordingPrompt: '',
                    micButton: null,
                    // Conversation mode is carried either by a realtime session or by the speech-to-text plus
                    // text-to-speech cascade, never both. Dictation and spoken playback belong to the cascade.
                    speechToTextEnabled: !config.realtimeEnabled && (config.chatMode === 'AudioInput' || config.chatMode === 'Conversation'),
                    textToSpeechEnabled: (!config.realtimeEnabled && config.chatMode === 'Conversation') || !!config.textToSpeechEnabled,
                    ttsVoiceName: config.ttsVoiceName || null,
                    audioChunks: [],
                    audioPlayQueue: [],
                    isPlayingAudio: false,
                    currentAudioElement: null,
                    currentAudioUrl: null,
                    ttsButton: null,
                    ttsPlayingMessageIndex: -1,
                    ttsAudioCache: {},
                    ttsInstanceId: 'ai-chat-' + Math.random().toString(36).slice(2),
                    singleResponseMode: !!config.singleResponseMode,
                    conversationModeEnabled: config.chatMode === 'Conversation',
                    realtimeEnabled: !!config.realtimeEnabled,
                    // Server-relay WebRTC transport: primary when advertised and supported; the client falls back
                    // to the WebSocket path below if the peer cannot connect.
                    realtimeWebRtcEnabled: config.realtimeWebRtcEnabled === true && typeof window.RTCPeerConnection === 'function',
                    // A host-supplied override. Normally the servers are fetched from the hub right before the
                    // peer is created (resolveRealtimeIceServers) so configured TURN relays — and their
                    // short-lived credentials — are actually used instead of a public STUN server.
                    realtimeWebRtcIceServers: (Array.isArray(config.realtimeWebRtcIceServers) && config.realtimeWebRtcIceServers.length)
                        ? config.realtimeWebRtcIceServers
                        : null,
                    realtimeVoiceName: config.realtimeVoiceName || null,
                    conversationButton: null,
                    realtimeHintElement: config.realtimeHintElementSelector
                        ? document.querySelector(config.realtimeHintElementSelector)
                        : null,
                    isConversationMode: false,
                    notificationDismissTimers: {},
                    pendingSessionPromise: null,
                    pendingSessionResolver: null,
                    pendingSessionRejector: null,
                    pendingSessionTimeoutId: null,
                    copiedMessageIndex: -1,
                    copyResetTimeoutId: null,
                    activeCopyButton: null,
                };
            },
            computed: {
                lastAssistantIndex() {
                    for (var i = this.messages.length - 1; i >= 0; i--) {
                        if (this.messages[i].role === 'assistant') {
                            return i;
                        }
                    }
                    return -1;
                }
            },
            methods: {
                handleBeforeUnload() {
                    this.isNavigatingAway = true;

                    if (this.isPageClosing()) {
                        this.setPageClosing(Date.now() + PAGE_LOADS_WITHIN_MS);
                    }

                    // A page that is still here after that was not left: the link was a file, or the user chose to stay.
                    clearTimeout(this.pageStaysTimer);
                    this.pageStaysTimer = setTimeout(() => {
                        this.isNavigatingAway = false;
                        this.messageQueue?.sendNextSoon();
                    }, PAGE_LOADS_WITHIN_MS);
                },
                // A page tool is opening another page, or found out that there is none.
                handlePageClosing(event) {
                    this.setPageClosing(Number(event.detail?.until) || 0);
                },
                setPageClosing(until) {
                    this.pageClosesUntil = until;
                    clearTimeout(this.pageClosesTimer);
                    this.pageClosesTimer = setTimeout(() => {
                        this.pageClosesUntil = 0;
                        this.messageQueue?.sendNextSoon();
                    }, Math.max(0, until - Date.now()));
                },
                // Whether the assistant is opening another page. An answer that starts now would lose this one, and with it the
                // page tools.
                isPageClosing() {
                    return Date.now() < this.pageClosesUntil;
                },
                handlePageHide() {
                    this.messageQueue?.leave();
                },
                handlePageShow(event) {
                    if (event.persisted) {
                        clearTimeout(this.pageStaysTimer);
                        this.isNavigatingAway = false;
                        this.messageQueue?.returned();
                        this.setPageClosing(0);
                    }
                },
                handleDragOver(e) {
                    if (!config.sessionDocumentsEnabled) return;
                    e.preventDefault();
                    e.stopPropagation();
                    this.isDragOver = true;
                    var inputArea = this.inputElement ? this.inputElement.closest('.ai-admin-widget-input, .text-bg-light') : null;
                    if (inputArea) inputArea.classList.add('ai-chat-drag-over');
                },
                handleDragLeave(e) {
                    if (!config.sessionDocumentsEnabled) return;
                    e.preventDefault();
                    e.stopPropagation();
                    this.isDragOver = false;
                    var inputArea = this.inputElement ? this.inputElement.closest('.ai-admin-widget-input, .text-bg-light') : null;
                    if (inputArea) inputArea.classList.remove('ai-chat-drag-over');
                },
                handleDrop(e) {
                    if (!config.sessionDocumentsEnabled) return;
                    e.preventDefault();
                    e.stopPropagation();
                    this.isDragOver = false;
                    var inputArea = this.inputElement ? this.inputElement.closest('.ai-admin-widget-input, .text-bg-light') : null;
                    if (inputArea) inputArea.classList.remove('ai-chat-drag-over');
                    if (e.dataTransfer && e.dataTransfer.files && e.dataTransfer.files.length > 0) {
                        this.uploadFiles(Array.from(e.dataTransfer.files));
                    }
                },
                triggerFileInput() {
                    if (!config.sessionDocumentsEnabled || this.isDocumentOperationPending) return;
                    var fileInput = document.getElementById('ai-chat-doc-input');
                    if (fileInput) fileInput.click();
                },
                handleFileInputChange(e) {
                    var files = e.target.files ? Array.from(e.target.files) : [];
                    if (files && files.length > 0) {
                        this.uploadFiles(files);
                    }
                    e.target.value = '';
                },
                queueDocumentOperation(operation) {
                    var self = this;
                    var previousOperation = this.documentOperationQueue || Promise.resolve();
                    var nextOperation = previousOperation
                        .catch(function () { })
                        .then(async function () {
                            self.isDocumentOperationPending = true;
                            try {
                                return await operation();
                            } finally {
                                self.isDocumentOperationPending = false;
                            }
                        });

                    this.documentOperationQueue = nextOperation.finally(function () {
                        if (self.documentOperationQueue === nextOperation) {
                            self.documentOperationQueue = null;
                        }
                    });

                    return this.documentOperationQueue;
                },
                async uploadFiles(files) {
                    if (!config.uploadDocumentUrl) return;

                    var filesToUpload = Array.isArray(files) ? files.slice() : Array.from(files || []);
                    if (filesToUpload.length === 0) return;

                    return this.queueDocumentOperation(async () => {
                        var sessionId = this.getSessionId();
                        var profileId = this.getProfileId();

                        if (!sessionId) {
                            try {
                                sessionId = await this.ensureSessionForDocuments(profileId);
                            } catch (err) {
                                console.error('Failed to create a chat session for document upload:', err);
                                this.uploadErrors = [{ fileName: '', error: 'Could not create a chat session for the upload.' }];
                                this.renderDocumentBar();
                                return;
                            }
                        }

                        if (!sessionId) {
                            console.warn('Cannot upload documents without a session or profile.');
                            this.uploadErrors = [{ fileName: '', error: 'Could not create a chat session for the upload.' }];
                            this.renderDocumentBar();
                            return;
                        }

                        this.isUploading = true;
                        this.uploadErrors = [];
                        this.renderDocumentBar();
                        try {
                            var formData = new FormData();
                            formData.append('sessionId', sessionId);
                            for (var i = 0; i < filesToUpload.length; i++) {
                                formData.append('files', filesToUpload[i]);
                            }

                            var response = await fetch(config.uploadDocumentUrl, {
                                method: 'POST',
                                headers: window.CoreAIAntiforgery.headers(config, undefined, config.uploadDocumentUrl),
                                body: formData
                            });

                            if (!response.ok) {
                                var errorText = await response.text();
                                var uploadError = this.extractReadableErrorMessage(errorText, 'Upload failed. Please try again.');
                                console.error('Upload failed:', errorText);
                                this.uploadErrors = [{ fileName: '', error: uploadError }];
                                return;
                            }

                            var parsed = await readJsonResponse(response, 'Upload failed. Please try again.');

                            if (!parsed.ok) {
                                console.error('Upload failed: response was not JSON.', { status: response.status, redirected: response.redirected });
                                this.uploadErrors = [{ fileName: '', error: parsed.message }];

                                return;
                            }

                            var result = parsed.data;

                            if (result.sessionId && result.sessionId !== this.getSessionId()) {
                                this.initializeSession(result.sessionId);
                            }

                            if (Array.isArray(result.documents)) {
                                this.documents = result.documents;
                            } else if (result.uploaded && result.uploaded.length > 0) {
                                this.documents = this.documents.concat(result.uploaded);
                            }

                            if (result.failed && result.failed.length > 0) {
                                this.uploadErrors = result.failed;
                            }
                        } catch (err) {
                            console.error('Upload error:', err);
                            this.uploadErrors = [{ fileName: '', error: 'Upload failed. Please try again.' }];

                            if (this.getSessionId()) {
                                this.reloadCurrentSession();
                            }
                        } finally {
                            this.isUploading = false;
                            this.renderDocumentBar();
                        }
                    });
                },
                async removeDocument(doc) {
                    if (!config.removeDocumentUrl) return;

                    return this.queueDocumentOperation(async () => {
                        try {
                            var sessionId = this.getSessionId();
                            var response = await fetch(config.removeDocumentUrl, {
                                method: 'POST',
                                headers: window.CoreAIAntiforgery.headers(config, { 'Content-Type': 'application/json' }, config.removeDocumentUrl),
                                body: JSON.stringify({ itemId: sessionId, documentId: doc.documentId })
                            });

                            if (response.ok) {
                                var secondParsed = await readJsonResponse(response, 'The request could not be completed.');

                                if (!secondParsed.ok) {
                                    console.error('Response was not JSON.', { status: response.status, redirected: response.redirected });

                                    return;
                                }

                                var result = secondParsed.data;

                                if (Array.isArray(result.documents)) {
                                    this.documents = result.documents;
                                } else {
                                    var idx = this.documents.indexOf(doc);
                                    if (idx > -1) {
                                        this.documents.splice(idx, 1);
                                    }
                                }
                            } else {
                                var errorText = await response.text();
                                var removeError = this.extractReadableErrorMessage(errorText, 'Failed to remove document. Please try again.');
                                console.error('Failed to remove document:', response.status, errorText);
                                this.uploadErrors = [{ fileName: doc.fileName || '', error: removeError }];
                                if (sessionId) {
                                    this.reloadCurrentSession();
                                }
                                this.renderDocumentBar();
                            }
                        } catch (err) {
                            console.error('Remove document error:', err);
                            this.uploadErrors = [{ fileName: doc.fileName || '', error: 'Failed to remove document. Please try again.' }];
                            if (this.getSessionId()) {
                                this.reloadCurrentSession();
                            }
                            this.renderDocumentBar();
                        }
                    });
                },
                formatFileSize(bytes) {
                    if (bytes < 1024) return bytes + ' B';
                    if (bytes < 1024 * 1024) return (bytes / 1024).toFixed(1) + ' KB';
                    return (bytes / (1024 * 1024)).toFixed(1) + ' MB';
                },
                renderDocumentBar() {
                    if (!this.documentBar) return;

                    if (!config.sessionDocumentsEnabled) {
                        this.documentBar.classList.add('d-none');
                        return;
                    }

                    this.documentBar.classList.remove('d-none');

                    var html = '<div class="ai-chat-doc-bar p-2">';
                    html += '<div class="d-flex flex-wrap align-items-center gap-1">';

                    for (var i = 0; i < this.documents.length; i++) {
                        var doc = this.documents[i];
                        var name = doc.fileName || 'Document';
                        if (name.length > 20) name = name.substring(0, 17) + '...';
                        html += '<span class="badge bg-secondary bg-opacity-25 text-dark d-inline-flex align-items-center gap-1 px-2 py-1" style="font-size: 0.8rem;" title="' + this.escapeHtml(doc.fileName || '') + '">';
                        html += '<i class="fa-solid fa-file-lines" style="font-size: 0.7rem;"></i> ';
                        html += this.escapeHtml(name);
                        html += ' <button type="button" class="btn-close btn-close-sm ms-1" style="font-size: 0.5rem;" data-doc-index="' + i + '" aria-label="Remove"' + (this.isDocumentOperationPending ? ' disabled' : '') + '></button>';
                        html += '</span>';
                    }

                    for (var m = 0; m < this.uploadErrors.length; m++) {
                        var failedItem = this.uploadErrors[m];
                        var errorMsg = failedItem.error || 'Upload failed';
                        // The reason is shown, not hidden behind a tooltip. A pill reading "quarterly-report-2..."
                        // tells a reader their upload failed and nothing about why, and a title attribute is
                        // unreachable on a touch device -- so the one sentence that tells them what to do next
                        // was the one thing the widget would not display.
                        html += '<span class="alert alert-danger d-flex align-items-start gap-2 w-100 mb-1 py-1 px-2" role="alert" style="font-size: 0.8rem;">';
                        html += '<i class="fa-solid fa-circle-exclamation mt-1" style="font-size: 0.7rem;"></i>';
                        html += '<span class="flex-grow-1">';

                        if (failedItem.fileName) {
                            html += '<strong>' + this.escapeHtml(failedItem.fileName) + '</strong>: ';
                        }

                        html += this.escapeHtml(errorMsg);
                        html += '</span>';
                        html += '<button type="button" class="btn-close btn-close-sm" style="font-size: 0.5rem;" data-error-index="' + m + '" aria-label="Dismiss"></button>';
                        html += '</span>';
                    }

                    if (this.isUploading) {
                        html += '<span class="badge bg-info bg-opacity-25 text-dark d-inline-flex align-items-center gap-1 px-2 py-1" style="font-size: 0.8rem;">';
                        html += '<span class="spinner-border spinner-border-sm" style="width: 0.7rem; height: 0.7rem;"></span> Uploading...';
                        html += '</span>';
                    }

                    html += '<button type="button" class="btn btn-sm btn-outline-secondary rounded-pill ai-chat-doc-add-btn d-inline-flex align-items-center gap-1" style="font-size: 0.75rem; padding: 0.15rem 0.5rem;" title="Attach documents"' + (this.isDocumentOperationPending ? ' disabled' : '') + '>';
                    html += '<i class="fa-solid fa-paperclip"></i>';
                    if (this.documents.length === 0 && !this.isUploading) {
                        html += ' <span>Attach files</span>';
                    }
                    html += '</button>';
                    html += '</div>';
                    if (config.supportedExtensionsText) {
                        html += '<div class="small text-muted mt-2">Supported formats: ' + this.escapeHtml(config.supportedExtensionsText) + '</div>';
                    }

                    html += '</div>';

                    this.documentBar.replaceChildren(DOMPurify.sanitize(html, { RETURN_DOM_FRAGMENT: true }));

                    // Bind remove handlers
                    var self = this;
                    var closeButtons = this.documentBar.querySelectorAll('[data-doc-index]');
                    for (var j = 0; j < closeButtons.length; j++) {
                        closeButtons[j].addEventListener('click', (function (idx) {
                            return function (e) {
                                e.preventDefault();
                                e.stopPropagation();
                                if (self.isDocumentOperationPending) {
                                    return;
                                }

                                var docToRemove = self.documents[idx];
                                if (docToRemove) self.removeDocument(docToRemove);
                            };
                        })(parseInt(closeButtons[j].getAttribute('data-doc-index'))));
                    }

                    // Bind error dismiss handlers
                    var errorCloseButtons = this.documentBar.querySelectorAll('[data-error-index]');
                    for (var n = 0; n < errorCloseButtons.length; n++) {
                        errorCloseButtons[n].addEventListener('click', (function (idx) {
                            return function (e) {
                                e.preventDefault();
                                e.stopPropagation();
                                self.uploadErrors.splice(idx, 1);
                                self.renderDocumentBar();
                            };
                        })(parseInt(errorCloseButtons[n].getAttribute('data-error-index'))));
                    }

                    // Bind add button
                    var addBtn = this.documentBar.querySelector('.ai-chat-doc-add-btn');
                    if (addBtn) {
                        addBtn.addEventListener('click', function (e) {
                            e.preventDefault();
                            if (self.isDocumentOperationPending) {
                                return;
                            }
                            self.triggerFileInput();
                        });
                    }
                },
                escapeHtml(text) {
                    var div = document.createElement('div');
                    div.textContent = text;
                    return div.innerHTML;
                },
                extractReadableErrorMessage(errorText, fallbackMessage) {
                    if (!errorText || typeof errorText !== 'string') {
                        return fallbackMessage;
                    }

                    var trimmed = errorText.trim();
                    if (!trimmed) {
                        return fallbackMessage;
                    }

                    if (trimmed.startsWith('{') || trimmed.startsWith('[')) {
                        try {
                            var parsed = JSON.parse(trimmed);
                            var message = parsed?.error || parsed?.message || parsed?.title || parsed?.detail;
                            return typeof message === 'string' && message.trim()
                                ? message.trim()
                                : fallbackMessage;
                        } catch (err) {
                            return fallbackMessage;
                        }
                    }

                    if (/<[^>]+>/.test(trimmed)) {
                        return fallbackMessage;
                    }

                    return trimmed;
                },
                normalizeAssistantAppearance(appearance) {
                    if (!appearance) {
                        return null;
                    }

                    var label = typeof appearance.label === 'string' ? appearance.label.trim() : '';
                    var icon = typeof appearance.icon === 'string' ? appearance.icon.trim() : '';
                    var cssClass = typeof appearance.cssClass === 'string' ? appearance.cssClass.trim() : '';
                    var disableStreamingAnimation = !!appearance.disableStreamingAnimation;

                    if (!label && !icon && !cssClass && !disableStreamingAnimation) {
                        return null;
                    }

                    return {
                        label: label,
                        icon: icon,
                        cssClass: cssClass,
                        disableStreamingAnimation: disableStreamingAnimation,
                    };
                },
                getAssistantLabel(message) {
                    var appearance = message ? this.normalizeAssistantAppearance(message.appearance) : null;
                    return appearance && appearance.label ? appearance.label : this.assistantLabel;
                },
                getAssistantRoleClasses(message) {
                    var appearance = message ? this.normalizeAssistantAppearance(message.appearance) : null;
                    var classes = ['ai-chat-msg-role'];

                    if (appearance && appearance.cssClass) {
                        classes.push(appearance.cssClass);
                    } else {
                        classes.push('ai-chat-msg-role-assistant');
                    }

                    return classes;
                },
                getAssistantIconClasses(message, index) {
                    var appearance = message ? this.normalizeAssistantAppearance(message.appearance) : null;

                    // An avatar pulses while streaming; spinning a face like the robot icon would look wrong.
                    if (this.getAssistantAvatarUrl(message)) {
                        return [this.shouldAnimateAssistantIcon(message, index) ? 'ai-streaming-avatar' : 'ai-bot-avatar'];
                    }

                    return [this.shouldAnimateAssistantIcon(message, index) ? 'ai-streaming-icon' : 'ai-bot-icon', appearance && appearance.cssClass ? appearance.cssClass : ''];
                },
                getAssistantAvatarUrl(message) {
                    // A message with its own appearance (for example a human agent's reply) keeps that look rather
                    // than the configured assistant's avatar.
                    if (!this.assistantAvatarUrl || (message && this.normalizeAssistantAppearance(message.appearance))) {
                        return null;
                    }

                    return this.assistantAvatarUrl;
                },
                getAssistantIcon(message) {
                    var appearance = message ? this.normalizeAssistantAppearance(message.appearance) : null;
                    return appearance && appearance.icon ? appearance.icon : 'fa fa-robot';
                },
                shouldAnimateAssistantIcon(message, index) {
                    var appearance = message ? this.normalizeAssistantAppearance(message.appearance) : null;
                    return !!message &&
                        message.isStreaming &&
                        index === this.lastAssistantIndex &&
                        !(appearance && appearance.disableStreamingAnimation);
                },
                async startConnection() {
                    this.connection = new signalR.HubConnectionBuilder()
                        .withUrl(config.signalRHubUrl)
                        .withAutomaticReconnect()
                        .build();

                    // Allow long-running operations (e.g., multi-step MCP tool calls)
                    // without the client disconnecting prematurely.
                    this.connection.serverTimeoutInMilliseconds = 600000;
                    this.connection.keepAliveIntervalInMilliseconds = 15000;

                    this.connection.on("LoadSession", (data) => {
                        // The hub also sends the session when a run that outlived its page ends: only its newest messages.
                        const isEndedRun = !!data && 'hasEarlierMessages' in data;

                        // The user moved on to another chat since they loaded that session.
                        if (isEndedRun && data.sessionId !== this.getSessionId()) {
                            return;
                        }

                        // A message the user sent since then is streaming, and its answer must not be wiped by the older
                        // session. Neither does it end a voice session.
                        if ((this.isAnswering() || (isEndedRun && this.isConversationMode)) && data && data.sessionId === this.getSessionId()) {
                            this.hasMissedAnswer = true;

                            return;
                        }

                        if (isEndedRun) {
                            this.showRecentMessages(data);

                            return;
                        }

                        // Switching to another session must not leave a prior realtime/voice session running.
                        this.hasMissedAnswer = false;
                        this.forceStopActiveVoice();
                        this.initializeSession(data.sessionId, true);
                        this.resetHistory(true);
                        this.messages = [];
                        this.documents = data.documents || [];
                        this.uploadErrors = [];

                        (data.messages ?? []).forEach(msg => {
                            this.addMessage(msg);

                            this.$nextTick(() => {
                                renderMessageMedia(msg);
                            });
                        });

                        // Update feedback icons in the DOM after all messages have rendered.
                        this.$nextTick(() => {
                            this.refreshAllFeedbackIcons();
                        });

                        // When the session is new (no messages) and an initial prompt is configured,
                        // display it as the first assistant message without invoking the AI.
                        if (this.messages.length === 0 && config.initialPrompt) {
                            this.addMessage({
                                role: 'assistant',
                                content: config.initialPrompt
                            });
                        }

                        this.continueRunOnThisPage(data);
                        this.messageQueue?.loaded();
                    });

                    // Realtime lifecycle events (ReceiveRealtimeEvent, and ReceiveError while a voice session is
                    // live) are handled by the shared CoreAIRealtime module — see setupRealtimeController.

                    this.connection.on("ReceiveError", (error) => {
                        console.error("SignalR Error: ", error);

                        if (this.isRecording) {
                            this.stopRecording();
                        }

                        // The text-only stream ends without an error of its own after this.
                        if (this.stream && this.streamedAnswer) {
                            this.streamedAnswer.hasFailed = true;
                        }

                        // A server-side error (for example a session-start rate-limit rejection) ends the
                        // in-flight request. Reject any pending new-session promise so the UI stops waiting
                        // until it times out, and clear the typing indicator that a send may have shown.
                        this.rejectPendingSessionRequest(error);
                        this.hideTypingIndicator();

                        if (widgetBehavior && typeof widgetBehavior.handleReceiveError === 'function') {
                            widgetBehavior.handleReceiveError(this, error, config);
                        } else if (!this.isNavigatingAway) {
                            // Surface the message to the user instead of failing silently.
                            this.addMessage(this.getErrorMessage(error));
                        }
                    });

                    this.connection.on("ReceiveSessionStartRejected", (reason) => {
                        // A rate-limit rejection is a definitive "wait and retry", not a recoverable
                        // session/connection error. Unblock any pending new-session request, clear the
                        // typing indicator, and show the message for every host (main app and widget)
                        // without triggering the widget's clear-and-retry recovery, which would wipe the
                        // visitor's state and fire another throttled StartSession.
                        this.rejectPendingSessionRequest(reason);
                        this.hideTypingIndicator();

                        if (!this.isNavigatingAway) {
                            this.addMessage(this.getErrorMessage(reason));
                        }
                    });

                    this.connection.on("MessageRated", (messageId, userRating) => {
                        var msg = this.messages.find(m => m.id === messageId);
                        if (msg) {
                            msg.userRating = userRating;
                        }
                    });

                    this.connection.on("ReceiveTranscript", (sessionId, text, isFinal) => {
                        if (this.isConversationMode) {
                            if (!isFinal && text) {
                                this._conversationPartialTranscript = text;
                                var escaped = text.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
                                var html = '<p class="ai-partial-transcript">' + escaped + '</p>';

                                // Show partial transcript as a live user message.
                                if (!this._conversationPartialMessage) {
                                    this.hidePlaceholder();
                                    this._conversationPartialMessage = {
                                        role: 'user',
                                        content: text,
                                        htmlContent: html,
                                        isPartial: true
                                    };
                                    this.messages.push(this._conversationPartialMessage);
                                } else {
                                    this._conversationPartialMessage.content = text;
                                    this._conversationPartialMessage.htmlContent = html;
                                }
                                this.scrollToBottom();
                            }
                            return;
                        }

                        if (text && !this._audioInputSent) {
                            this.prompt = this.preRecordingPrompt + text;
                            if (this.inputElement) {
                                this.inputElement.value = this.prompt;
                                this.inputElement.dispatchEvent(new Event('input'));
                            }
                        }
                    });

                    this.connection.on("ReceiveConversationUserMessage", (sessionId, turnId, text) => {
                        // Realtime creates the chat session server-side; adopt its id (and update the page URL)
                        // on the first turn so a refresh reloads the conversation instead of starting fresh.
                        if (sessionId && this.getSessionId() !== sessionId) {
                            this.initializeSession(sessionId);
                        }

                        // Realtime: a placeholder for this turn was already inserted in the right position when
                        // the utterance was captured (see user_turn_pending), so just fill in its text.
                        if (turnId && this._realtimePendingTurns && this._realtimePendingTurns[turnId]) {
                            var pending = this._realtimePendingTurns[turnId];
                            delete this._realtimePendingTurns[turnId];
                            this.stopAudio();
                            this.fillRealtimePendingTurn(pending, text);

                            return;
                        }

                        if (text) {
                            this.stopAudio();

                            // Replace the partial transcript message with the final one.
                            if (this._conversationPartialMessage) {
                                var escaped = text.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
                                this._conversationPartialMessage.content = text;
                                this._conversationPartialMessage.htmlContent = '<p>' + escaped + '</p>';
                                this._conversationPartialMessage.isPartial = false;
                                this._conversationPartialMessage = null;
                            } else if (this._conversationAssistantMessage) {
                                // Realtime: the user's transcript lags the assistant's reply for the SAME turn (the
                                // model answers the audio before speech-to-text finishes). Insert the user message
                                // just before the streaming assistant message so the order stays You -> Assistant,
                                // and keep that message streaming — ending it here split one reply into two bubbles
                                // above the prompt.
                                var at = this._conversationAssistantMessage.index;
                                var userMsg = { role: 'user', content: text, rawContent: text, userRating: null, references: {} };
                                updateMessagePresentation(userMsg, userMsg.references);
                                this.messages.splice(at, 0, userMsg);
                                this._conversationAssistantMessage.index = at + 1;
                            } else {
                                this.addMessage({
                                    role: 'user',
                                    content: text
                                });
                            }
                            this.scrollToBottom();
                        }
                    });

                    this.connection.on("ReceiveConversationAssistantToken", (sessionId, messageId, token, responseId, references, appearance) => {
                        // A new response id means a new turn — finalize the previous assistant message so two replies
                        // never merge into one bubble (also covers barge-in, which starts a fresh response).
                        if (this._conversationAssistantMessage && this._conversationAssistantResponseId && responseId && this._conversationAssistantResponseId !== responseId) {
                            var prev = this.messages[this._conversationAssistantMessage.index];
                            if (prev) { prev.isStreaming = false; }
                            this._conversationAssistantMessage = null;
                        }
                        if (!this._conversationAssistantMessage) {
                            this.stopAudio();
                            this.hideTypingIndicator();

                            // Ensure no stale streaming indicators remain from prior messages.
                            for (var j = 0; j < this.messages.length; j++) {
                                if (this.messages[j].isStreaming) {
                                    this.messages[j].isStreaming = false;
                                }
                            }

                            var msgIndex = this.messages.length;
                            var newMessage = {
                                id: messageId,
                                role: "assistant",
                                content: "",
                                htmlContent: "",
                                isStreaming: true,
                                userRating: null,
                                appearance: this.normalizeAssistantAppearance(appearance),
                                references: {},
                            };
                            this.messages.push(newMessage);
                            this._conversationAssistantMessage = { index: msgIndex, content: '' };
                            this._conversationAssistantResponseId = responseId;
                        }

                        this._conversationAssistantMessage.content += token;
                        var msg = this.messages[this._conversationAssistantMessage.index];
                        if (msg) {
                            if (!msg.appearance) {
                                msg.appearance = this.normalizeAssistantAppearance(appearance);
                            }
                            msg.rawContent = this._conversationAssistantMessage.content;
                            msg.references = normalizeReferences(Object.assign({}, msg.references || {}, references || {}));
                            updateMessagePresentation(msg, msg.references);
                            this.$nextTick(() => {
                                renderMessageMedia(msg);
                                this.scrollToBottom();
                            });
                        }
                    });

                    this.connection.on("ReceiveConversationAssistantComplete", (sessionId, messageId, references) => {
                        if (this._conversationAssistantMessage) {
                            var msg = this.messages[this._conversationAssistantMessage.index];
                            if (msg) {
                                msg.isStreaming = false;
                                msg.references = normalizeReferences(Object.assign({}, msg.references || {}, references || {}));
                                updateMessagePresentation(msg, msg.references);
                            }
                            this._conversationAssistantMessage = null;
                            this._conversationAssistantResponseId = null;
                        }
                    });

                    this.connection.on("ReceiveAudioChunk", (sessionId, base64Audio, contentType) => {
                        if (!base64Audio) {
                            return;
                        }

                        const binaryString = atob(base64Audio);
                        const bytes = new Uint8Array(binaryString.length);
                        for (let i = 0; i < binaryString.length; i++) {
                            bytes[i] = binaryString.charCodeAt(i);
                        }

                        // Realtime audio arrives as raw PCM16 (WebSocket transport) and is scheduled for immediate
                        // playback by the shared module; conversation/TTS audio (mp3/wav) is collected and played on
                        // complete.
                        if (contentType === 'audio/pcm') {
                            if (this.realtimeController) { this.realtimeController.receivePcm(bytes); }
                        } else {
                            this.audioChunks.push(bytes);
                        }
                    });

                    this.connection.on("ReceiveAudioComplete", () => {
                        this.playCollectedAudio();
                    });

                    this.connection.on("ReceiveNotification", (notification) => {
                        this.receiveNotification(notification);
                    });

                    this.connection.on("UpdateNotification", (notification) => {
                        this.updateNotification(notification);
                    });

                    this.connection.on("RemoveNotification", (notificationType) => {
                        this.removeNotification(notificationType);
                    });

                    this.connection.onreconnecting(() => {
                        console.warn("SignalR: reconnecting...");

                        // The realtime session lived inside the dropped connection; it cannot survive a reconnect.
                        if (this.realtimeEnabled && this.isConversationMode) {
                            this.stopRealtimeConversation();
                        }
                    });

                    this.connection.onreconnected(() => {
                        console.info("SignalR: reconnected.");

                        if (this.isSessionStarted) {
                            this.reloadCurrentSession();
                        }
                    });

                    this.connection.onclose((error) => {
                        if (this.isNavigatingAway) {
                            return;
                        }

                        if (this.realtimeEnabled && this.isConversationMode) {
                            this.stopRealtimeConversation();
                        }

                        if (error) {
                            console.warn("SignalR connection closed with error:", error.message || error);
                        }
                    });

                    try {
                        await this.connection.start();
                    } catch (err) {
                        console.error("SignalR Connection Error: ", err);
                    }

                    // Answer the page tool calls of the chat as soon as the page offers WebMCP tools.
                    this.ensurePageTools();
                },
                ensurePageTools() {
                    // webmcp.js keeps the page's WebMCP tools. When the page loads it, the chat sends its page tools to
                    // the hub and runs the ones the AI calls; without it the chat works as before.
                    if (!this.pageTools && this.connection && window.crestAppsWebMcp && typeof window.crestAppsWebMcp.connectChat === 'function') {
                        this.pageTools = window.crestAppsWebMcp.connectChat(this.connection, { isStopped: () => this.isStoppedRunCalling() });
                    }

                    return this.pageTools;
                },
                // Whether a page tool call that arrives now is one of an answer the user stopped. It can be on its way
                // already when they stop it, and would open a page that cuts off the answer to the message they sent next.
                // The server starts the next run once the stopped one has ended, so what comes before that is not its own.
                isStoppedRunCalling() {
                    return this.isStoppedRunEnding && !this.isConversationMode;
                },
                async syncPageTools() {
                    var pageTools = this.ensurePageTools();

                    if (!pageTools) {
                        return;
                    }

                    try {
                        await pageTools.sync();
                    } catch (err) {
                        console.warn("The page tools could not be sent to the chat.", err);
                    }
                },
                async ensureConnectionStarted() {
                    if (!this.connection) {
                        return false;
                    }

                    var states = signalR.HubConnectionState;
                    if (this.connection.state === states.Connected) {
                        return true;
                    }

                    // If the initial start failed or has not begun, start it now.
                    if (this.connection.state === states.Disconnected) {
                        try {
                            await this.connection.start();
                        } catch (err) {
                            console.error("SignalR Connection Error: ", err);
                        }

                        return this.connection.state === states.Connected;
                    }

                    // The connection is still Connecting or Reconnecting: wait for it to settle so callers
                    // (e.g. starting a realtime session) do not send before the socket is ready.
                    return await new Promise((resolve) => {
                        var settle = (value) => {
                            clearTimeout(timeoutId);
                            clearInterval(intervalId);
                            resolve(value);
                        };
                        var timeoutId = setTimeout(() => settle(this.connection.state === states.Connected), 10000);
                        var intervalId = setInterval(() => {
                            if (this.connection.state === states.Connected) {
                                settle(true);
                            } else if (this.connection.state === states.Disconnected) {
                                settle(false);
                            }
                        }, 100);
                    });
                },
                /**
                 * Keeps one card for a call the user allowed or denied. The message that asked ends there, and the answer
                 * goes on in the next message, which makes the call again: the card stays where the user answered, shows
                 * the call running and then its result, and the next message does not repeat it.
                 */
                joinAnsweredCalls(message, messages = this.messages) {
                    for (const call of message.toolCalls || []) {
                        const asking = messages.find(other => other.id !== message.id && (other.toolCalls || []).some(c => c.id === call.id && !c.answeredEarlier));
                        const asked = asking ? asking.toolCalls.find(c => c.id === call.id) : null;

                        // The card of a call to an agent is the one of the agent's own call that asked, so it is not shown.
                        if (!asked || asked.status === 'awaitingApproval' || asking.toolCalls.some(c => c.agentCallId === asked.id)) {
                            continue;
                        }

                        call.answeredEarlier = true;

                        const isRunning = asked.status === 'approved' && call.status === 'requested' && message.isStreaming === true;
                        // The user allowed the call, and it failed when it ran.
                        const hasFailed = asked.status === 'approved' && call.status === 'failed';
                        const result = asked.status === 'rejected' ? asked.result : call.result;
                        // The result is in the message that made the call again, so its details are loaded from there.
                        const detailsOmitted = asked.status === 'rejected' ? asked.detailsOmitted : call.detailsOmitted;

                        if (asked.isRunning !== isRunning || !!asked.hasFailed !== hasFailed || asked.result !== result || asked.detailsOmitted !== detailsOmitted) {
                            // The card's own input can have been left out while the call that was made again has it.
                            if (asked.detailsOmitted && !detailsOmitted) {
                                asked.arguments = call.arguments || asked.arguments;
                            }

                            asked.isRunning = isRunning;
                            asked.hasFailed = hasFailed;
                            asked.result = result;
                            asked.detailsOmitted = detailsOmitted;
                            asked.detailsMessageId = detailsOmitted && asked.status !== 'rejected' ? message.id : null;
                            updateMessagePresentation(asking, asking.references);
                        }
                    }
                },
                // A message that only made the calls the user answered, such as one that saved a form and ended as the page
                // loaded again: their cards are in the message that asked.
                hasNothingToShow(message) {
                    return message.role === 'assistant' && !message.content && !message.reasoning &&
                        !!message.toolCalls && message.toolCalls.length > 0 && message.toolCalls.every(call => call.answeredEarlier);
                },
                // Gets a message ready to be shown, except for what only a message on the page has.
                presentMessage(message) {
                    if (message.role === 'assistant') {
                        message.appearance = this.normalizeAssistantAppearance(message.appearance);
                    }

                    if (message.content && !message.htmlContent) {
                        message.htmlContent = parseMarkdownContent(message.content, message);
                    }
                    this.fireEvent(new CustomEvent("addingCoreAIPromotMessage", { detail: { message: message } }));
                },
                addMessageInternal(message) {
                    this.presentMessage(message);
                    this.messages.push(message);

                    this.$nextTick(() => {
                        this.fireEvent(new CustomEvent("addedCoreAIPromotMessage", { detail: { message: message } }));
                    });
                },
                // Prepares a message that comes after the given ones. Returns false for one that has nothing to show.
                prepareMessage(message, messages) {

                    // Ensure userRating is always defined for Vue reactivity.
                    if (message.userRating === undefined) {
                        message.userRating = null;
                    }

                    if (message.role === 'assistant' && message.toolCalls) {
                        message.toolCalls = normalizeToolCalls(message.toolCalls, message.toolCallsWithoutDetails);
                        this.joinAnsweredCalls(message, messages);
                    }

                    if (this.hasNothingToShow(message)) {
                        return false;
                    }

                    if (message.content || (message.toolCalls && message.toolCalls.length)) {
                        message.rawContent = message.rawContent ?? message.content ?? '';
                        updateMessagePresentation(message, message.references);
                    }

                    return true;
                },
                addMessage(message) {
                    if (!this.prepareMessage(message, this.messages)) {
                        return;
                    }

                    this.addMessageInternal(message);
                    this.hidePlaceholder();

                    this.$nextTick(() => {
                        // Render any pending charts once the DOM is updated
                        renderMessageMedia(message);
                        this.scrollToBottom();
                    });
                },
                // The key a message keeps for as long as it is shown. Messages added above it do not change it, so what is
                // drawn in it, such as a chart, stays.
                messageKey(message) {
                    let key = messageKeys.get(message);

                    if (!key) {
                        key = 'msg-' + (++lastMessageKey);
                        messageKeys.set(message, key);
                    }

                    return key;
                },
                // Prepares messages that come after the given ones, in order.
                prepareMessages(messages, precedingMessages) {
                    const prepared = [];

                    for (const message of messages) {
                        if (this.prepareMessage(message, precedingMessages.concat(prepared))) {
                            this.presentMessage(message);
                            prepared.push(message);
                        }
                    }

                    return prepared;
                },
                // Finishes the messages that were put on the page together.
                finishMessages(messages) {
                    for (const message of messages) {
                        this.fireEvent(new CustomEvent("addedCoreAIPromotMessage", { detail: { message: message } }));
                        renderMessageMedia(message);
                    }

                    this.refreshAllFeedbackIcons();
                },
                // Tells a screen reader what the page shows without moving the focus, such as a question that waits for an
                // answer. The text is set after the element is on the page, or it would not be read.
                announce(text) {
                    if (!this.chatContainer) {
                        return;
                    }

                    if (!this.announcerElement) {
                        this.announcerElement = document.createElement('div');
                        this.announcerElement.className = 'ai-chat-announcer';
                        this.announcerElement.setAttribute('role', 'status');
                        this.chatContainer.after(this.announcerElement);
                    }

                    this.announcerElement.textContent = '';
                    clearTimeout(this.announcerTimer);
                    this.announcerTimer = setTimeout(() => {
                        this.announcerElement.textContent = text;
                    }, 100);
                },
                // Adds the line above the messages that says that older ones are loading, or offers to load them.
                addHistoryElement() {
                    this.historyElement = document.createElement('div');
                    this.historyElement.className = 'ai-chat-history d-none';
                    this.historyElement.setAttribute('role', 'status');
                    this.historyElement.addEventListener('click', event => {
                        if (!event.target.closest('button')) {
                            return;
                        }

                        if (this.isHistoryLoaded) {
                            this.loadEarlierMessages();
                        } else {
                            this.reloadCurrentSession();
                        }
                    });
                    this.chatContainer.insertBefore(this.historyElement, this.chatContainer.firstChild);
                },
                // status: 'loading', 'failed', or empty when nothing is being loaded.
                setHistoryStatus(status) {
                    this.historyStatus = status;

                    if (!this.historyElement) {
                        return;
                    }

                    const isShown = !!status || this.hasEarlierMessages;

                    this.historyElement.classList.toggle('d-none', !isShown);
                    this.historyElement.classList.toggle('ai-chat-history-loading', status === 'loading');
                    this.historyElement.replaceChildren();

                    if (status === 'loading') {
                        const badge = document.createElement('span');
                        badge.className = 'ai-chat-history-badge';
                        badge.textContent = this.isHistoryLoaded ? config.loadingEarlierMessagesLabel : config.loadingMessagesLabel;
                        this.historyElement.appendChild(badge);
                    } else if (isShown) {
                        const button = document.createElement('button');
                        button.type = 'button';
                        button.className = 'btn btn-sm btn-link';
                        button.textContent = status === 'failed' ? config.messagesFailedLabel : config.earlierMessagesLabel;
                        this.historyElement.appendChild(button);
                    }
                },
                // Loads the older messages once the user scrolls near the top. Watching starts over after each page, because
                // a short one can leave the top in view.
                watchForEarlierMessages() {
                    if (this.historyObserver) {
                        this.historyObserver.disconnect();
                        this.historyObserver = null;
                    }

                    if (!this.hasEarlierMessages || !this.historyElement || typeof IntersectionObserver === 'undefined') {
                        return;
                    }

                    this.historyObserver = new IntersectionObserver(entries => {
                        // Short messages leave the top close by before the user scrolled at all. They are loaded then only
                        // when the messages do not fill the chat, so there is nothing to scroll.
                        const canScroll = this.chatContainer.scrollHeight > this.chatContainer.clientHeight;

                        if (entries.some(entry => entry.isIntersecting) && (this.hasScrolledUp || !canScroll)) {
                            this.loadEarlierMessages();
                        }
                    }, { root: this.chatContainer, rootMargin: EARLIER_MESSAGES_MARGIN });
                    this.historyObserver.observe(this.historyElement);
                },
                onHistoryScrolled() {
                    const scrollTop = this.chatContainer.scrollTop;

                    if (scrollTop < this.lastScrollTop && !this.hasScrolledUp) {
                        this.hasScrolledUp = true;
                        // The top can have been close all along, which is not reported again.
                        this.watchForEarlierMessages();
                    }

                    this.lastScrollTop = scrollTop;
                },
                // Forgets which part of a session is loaded. What is still being loaded is no longer wanted.
                resetHistory(isLoaded) {
                    this.historyRequest++;
                    this.isHistoryLoaded = isLoaded;
                    this.hasEarlierMessages = false;
                    this.oldestMessageId = null;
                    this.hasScrolledUp = false;
                    this.setHistoryStatus('');
                    this.watchForEarlierMessages();
                },
                // A closed widget waits with its messages until the user opens it, unless the run that opened this page goes
                // on here: that needs the last message.
                canLoadWhenOpened(sessionId) {
                    if (!(config.messageCount > 0) || this.isHistoryLoaded || !hasWidgetConfig || !widgetBehavior || typeof widgetBehavior.isPanelClosed !== 'function') {
                        return false;
                    }

                    const marker = readContinueRunMarker();
                    const isRunToContinue = !!marker && marker.sessionId === sessionId && Date.now() - marker.at <= CONTINUE_RUN_MAX_WAIT_MS;

                    return !isRunToContinue && widgetBehavior.isPanelClosed(this);
                },
                // Joins the session, so late answers and notifications arrive, without loading its messages.
                async joinSession(sessionId) {
                    try {
                        if (await this.connection.invoke("JoinSession", sessionId) && this.getSessionId() === sessionId) {
                            this.initializeSession(sessionId, true);
                            this.messageQueue?.loaded();
                        }
                    } catch (err) {
                        console.error(err);
                    }
                },
                // The user opened the widget.
                showHistory() {
                    if (!(config.messageCount > 0) || !this.chatContainer) {
                        return;
                    }

                    if (this.isHistoryLoaded) {
                        // Messages that were added while the widget was closed could not be scrolled to.
                        if (this.chatContainer.scrollTop === 0) {
                            this.chatContainer.scrollTop = this.chatContainer.scrollHeight;
                        }

                        return;
                    }

                    if (this.connection && this.connection.state === signalR.HubConnectionState.Connected) {
                        this.reloadCurrentSession();
                    }
                },
                // Whether an answer is being written, or was asked for: its stream opens only after the page tools were sent.
                isAnswering() {
                    return !!this.stream || [this.aguiRun, this.streamedAnswer].some(answer => !!answer && answer.isStarting === true);
                },
                // Whether an answer is being written on this page, or goes on although the page it was for is gone.
                isAnswerRunning() {
                    return this.isAnswering() || !!this.messageQueue?.hasLeftAnswer();
                },
                // Whether the user sent something that is shown, answered or not.
                hasSentMessages() {
                    return this.isAnswering() || this.messages.some(message => message.role === 'user');
                },
                async loadRecentMessages(sessionId) {
                    const request = ++this.historyRequest;
                    const isPlaceholderShown = this.isPlaceholderVisible;
                    let page = null;
                    let hasFailed = false;

                    if (!this.isHistoryLoaded) {
                        // Until the user sends something, all there can be is the initial prompt, which is for a session
                        // without messages.
                        if (!this.hasSentMessages()) {
                            this.messages = [];
                        }

                        this.hidePlaceholder();
                        this.setHistoryStatus('loading');
                    } else {
                        // Older messages that are on their way are no longer wanted: they are asked for again.
                        this.setHistoryStatus('');
                    }

                    try {
                        page = await this.connection.invoke("LoadRecentMessages", sessionId, config.messageCount);
                    } catch (err) {
                        console.error(err);
                        hasFailed = true;
                    }

                    if (request !== this.historyRequest) {
                        return;
                    }

                    const isShownSession = sessionId === this.getSessionId();
                    const isAnswering = this.isAnswering() && isShownSession;

                    if (page && !this.isHistoryLoaded && ((this.hasSentMessages() && isShownSession) || this.isConversationMode)) {
                        // The user sent a message before the older ones arrived, and it can be answered already. They go
                        // above it.
                        this.isHistoryLoaded = true;
                        this.documents = page.documents || [];
                        this.addEarlierMessages(page, this.withoutShownMessages(page.messages ?? []));
                        this.messageQueue?.loaded();
                    } else if (page && isAnswering) {
                        // The answer that is being written must not be wiped by the older messages.
                        this.hasMissedAnswer = true;
                        this.setHistoryStatus('');
                        this.watchForEarlierMessages();
                    } else if (page) {
                        this.showRecentMessages(page);
                    } else {
                        // Without a page the hub has said what is wrong.
                        this.setHistoryStatus(hasFailed && !this.isHistoryLoaded ? 'failed' : '');
                    }

                    if (isPlaceholderShown && this.messages.length === 0 && !hasFailed) {
                        this.showPlaceholder();
                    }
                },
                // Puts the newest messages of a session in place of the ones shown, and keeps the older ones that are loaded.
                showRecentMessages(page) {
                    const container = this.chatContainer;
                    const isSameSession = this.isHistoryLoaded && page.sessionId === this.getSessionId();
                    const shownMessages = isSameSession ? this.messages : [];
                    const wasScrolledUp = isSameSession && container.scrollHeight - container.clientHeight - container.scrollTop > 30;
                    const scrollTop = container.scrollTop;
                    const pageMessages = page.messages ?? [];
                    const firstReplaced = pageMessages.length ? shownMessages.findIndex(message => message.id === pageMessages[0].id) : -1;
                    const keptMessages = firstReplaced > 0 ? shownMessages.slice(0, firstReplaced) : [];

                    this.forceStopActiveVoice();
                    this.initializeSession(page.sessionId, true);

                    if (!keptMessages.length) {
                        this.resetHistory(true);
                        this.hasEarlierMessages = page.hasEarlierMessages;
                        this.oldestMessageId = pageMessages.length ? pageMessages[0].id : null;
                    }

                    this.documents = page.documents || [];
                    this.uploadErrors = [];

                    const messages = this.prepareMessages(pageMessages, keptMessages);

                    this.keepLoadedDetails(messages, shownMessages);

                    this.messages = keptMessages.concat(messages);

                    if (this.messages.length === 0 && config.initialPrompt) {
                        this.addMessage({
                            role: 'assistant',
                            content: config.initialPrompt
                        });
                    } else if (this.messages.length > 0) {
                        this.hidePlaceholder();
                    }

                    this.$nextTick(() => {
                        this.setHistoryStatus(this.historyStatus === 'loading' && keptMessages.length ? 'loading' : '');
                        this.finishMessages(messages);

                        if (wasScrolledUp) {
                            container.scrollTop = scrollTop;
                        } else {
                            container.scrollTop = container.scrollHeight;
                            this.scrollToBottom();
                        }

                        // After the scroll, or the top would still be in view.
                        requestAnimationFrame(() => this.watchForEarlierMessages());
                    });

                    this.hasMissedAnswer = false;
                    this.continueRunOnThisPage(page);
                    this.messageQueue?.loaded();
                },
                // Loads the session again for an answer that ended without its page, unless that would cut off an answer or a
                // voice session of this page. It is loaded after them then.
                loadMissedAnswer() {
                    this.hasMissedAnswer = this.isAnswering() || this.isConversationMode;

                    if (!this.hasMissedAnswer && this.getSessionId()) {
                        this.loadSession(this.getSessionId());
                    }

                    return !this.hasMissedAnswer;
                },
                showMissedAnswer() {
                    if (this.hasMissedAnswer) {
                        this.loadMissedAnswer();
                    }
                },
                getLastSavedMessage() {
                    if (!this.isHistoryLoaded && config.messageCount > 0) {
                        return undefined;
                    }

                    // What is only shown, such as an error, has no id.
                    return this.messages.filter(message => !!message.id).pop() ?? null;
                },
                async loadEarlierMessages() {
                    if (this.historyStatus === 'loading' || !this.hasEarlierMessages || !this.oldestMessageId) {
                        return;
                    }

                    const request = this.historyRequest;
                    let page = null;

                    this.setHistoryStatus('loading');

                    try {
                        page = await this.connection.invoke("LoadEarlierMessages", this.getSessionId(), this.oldestMessageId, config.messageCount || DEFAULT_MESSAGE_COUNT);
                    } catch (err) {
                        console.error(err);
                    }

                    if (request !== this.historyRequest) {
                        return;
                    }

                    if (page) {
                        this.addEarlierMessages(page);
                    } else {
                        this.setHistoryStatus('failed');
                    }
                },
                // The messages of the newest page that come before what was sent on this page, which can be saved already. An
                // answer has its id; the user's message has none here, so it is the same text with nothing after it.
                withoutShownMessages(pageMessages) {
                    const shownIds = this.messages.map(message => message.id).filter(Boolean);
                    const sentTexts = this.messages.filter(message => message.role === 'user').map(message => message.content);
                    const firstShown = pageMessages.findIndex(message => shownIds.includes(message.id));
                    let end = firstShown < 0 ? pageMessages.length : firstShown;

                    while (end > 0 && pageMessages[end - 1].role === 'user' && sentTexts.includes(pageMessages[end - 1].content)) {
                        end--;
                    }

                    return pageMessages.slice(0, end);
                },
                // Puts older messages above the ones shown, which stay where the user sees them.
                addEarlierMessages(page, pageMessages = page.messages ?? []) {
                    const container = this.chatContainer;
                    const scrollHeight = container.scrollHeight;
                    const scrollTop = container.scrollTop;
                    const messages = this.prepareMessages(pageMessages, []);

                    this.hasEarlierMessages = page.hasEarlierMessages;
                    this.oldestMessageId = page.messages?.length ? page.messages[0].id : this.oldestMessageId;

                    this.keepMessageIndexes(() => {
                        // A call the user answered in one of the older messages keeps its card there.
                        const shownMessages = this.messages.filter(message => {
                            const answeredCalls = (message.toolCalls || []).filter(call => call.answeredEarlier).length;

                            this.joinAnsweredCalls(message, messages);

                            if ((message.toolCalls || []).filter(call => call.answeredEarlier).length !== answeredCalls) {
                                updateMessagePresentation(message, message.references);
                            }

                            return message.isStreaming || !this.hasNothingToShow(message);
                        });

                        this.messages = messages.concat(shownMessages);
                    });

                    this.$nextTick(() => {
                        this.setHistoryStatus('');
                        this.finishMessages(messages);
                        container.scrollTop = scrollTop + container.scrollHeight - scrollHeight;
                        requestAnimationFrame(() => this.watchForEarlierMessages());
                    });
                },
                // An answer that is being written or read aloud is found by its place in the list. Keeps those places right
                // while the list changes.
                keepMessageIndexes(changeMessages) {
                    const places = [
                        [this.streamedAnswer, 'index'],
                        [this.aguiRun, 'messageIndex'],
                        [this._conversationAssistantMessage, 'index'],
                        [this, 'ttsPlayingMessageIndex'],
                        [this, 'copiedMessageIndex'],
                    ]
                        .filter(([owner, name]) => owner && owner[name] >= 0)
                        .map(([owner, name]) => ({ owner, name, message: this.messages[owner[name]] }));
                    const length = this.messages.length;

                    changeMessages();

                    for (const place of places) {
                        // A place without a message is the end of the list, where the answer will be.
                        place.owner[place.name] = place.message
                            ? this.messages.indexOf(place.message)
                            : place.owner[place.name] + this.messages.length - length;
                    }
                },
                // The details of a tool call that were loaded, and whether its card is open, outlive a refresh of its message.
                keepLoadedDetails(messages, shownMessages) {
                    for (const message of messages) {
                        const shownMessage = message.toolCalls ? shownMessages.find(other => other.id === message.id) : null;

                        if (!shownMessage) {
                            continue;
                        }

                        let hasChanged = false;

                        for (const call of message.toolCalls) {
                            const shownCall = (shownMessage.toolCalls || []).find(other => other.id === call.id && other.status === call.status);

                            if (!shownCall) {
                                continue;
                            }

                            if (call.detailsOmitted && !shownCall.detailsOmitted && !shownCall.isRunning) {
                                call.arguments = shownCall.arguments;
                                call.result = shownCall.result;
                                call.detailsOmitted = false;
                                hasChanged = true;
                            }

                            if (shownCall.isOpen) {
                                call.isOpen = true;
                                hasChanged = true;
                            }
                        }

                        if (hasChanged) {
                            updateMessagePresentation(message, message.references);
                        }
                    }
                },
                // The user opened or closed the card of a tool call, or the browser drew one that is open.
                onToolCardToggled(element) {
                    const card = element && element.matches && element.matches('.ai-chat-agui-tool > details') ? element.parentElement : null;
                    const callId = card ? card.getAttribute('data-agui-tool-call') : null;

                    if (!callId) {
                        return;
                    }

                    const message = this.messages.find(other => (other.toolCalls || []).some(call => String(call.id) === callId && !call.answeredEarlier));
                    const call = message ? message.toolCalls.find(other => String(other.id) === callId) : null;

                    // A call that waits for an answer is always open.
                    if (!call || call.status === 'awaitingApproval') {
                        return;
                    }

                    call.isOpen = element.open;

                    if (!element.open) {
                        call.detailsFailed = false;
                    } else if (call.detailsOmitted && !call.detailsFailed && !call.isLoadingDetails) {
                        this.loadToolCallDetails(message, call);
                    }
                },
                async loadToolCallDetails(message, call) {
                    let details = null;

                    call.isLoadingDetails = true;

                    try {
                        details = await this.connection.invoke("GetToolCallDetails", this.getSessionId(), call.detailsMessageId || message.id, call.id);
                    } catch (err) {
                        console.error(err);
                    }

                    call.isLoadingDetails = false;

                    if (details) {
                        call.arguments = details.arguments || '';
                        call.result = details.result || '';
                        call.detailsOmitted = false;
                    } else {
                        call.detailsFailed = true;
                    }

                    updateMessagePresentation(message, message.references);
                    this.$nextTick(() => renderMessageMedia(message));
                },
                addMessages(messages) {

                    for (let i = 0; i < messages.length; i++) {
                        this.addMessageInternal(messages[i]);
                    }

                    this.hidePlaceholder();
                    this.$nextTick(() => {
                        this.scrollToBottom();
                    });
                },
                hidePlaceholder() {
                    if (this.placeholder) {
                        this.placeholder.classList.add('d-none');
                    }
                    this.isPlaceholderVisible = false;
                },
                showPlaceholder() {
                    if (this.placeholder) {
                        this.placeholder.classList.remove('d-none');
                    }
                    this.isPlaceholderVisible = true;
                },
                isOrchestratorAvailable() {
                    return config.isOrchestratorAvailable !== false;
                },
                applyOrchestratorAvailability() {
                    if (this.isOrchestratorAvailable()) {
                        return true;
                    }

                    const unavailableMessage = config.orchestratorUnavailableMessage || "This orchestrator is not currently available.";

                    if (this.inputElement) {
                        this.inputElement.disabled = true;
                        this.inputElement.value = '';
                        this.inputElement.placeholder = unavailableMessage;
                    }

                    if (this.buttonElement) {
                        this.buttonElement.disabled = true;
                    }

                    if (this.micButtonElement) {
                        this.micButtonElement.disabled = true;
                        this.micButtonElement.style.display = 'none';
                    }

                    if (this.conversationButtonElement) {
                        this.conversationButtonElement.disabled = true;
                        this.conversationButtonElement.style.display = 'none';
                    }

                    return false;
                },
                fireEvent(event) {
                    document.dispatchEvent(event);
                },
                isIndicator(message) {
                    return message.role === 'indicator';
                },
                // Adds what is in the message box to the queue, which sends it once the answer that is being written ends, or as
                // soon as it can.
                queueInput(goesNext) {
                    const text = this.prompt.trim();

                    if (!text || !this.applyOrchestratorAvailability()) {
                        return;
                    }

                    // As when it is sent: the message is what the user dictated so far.
                    this.stopRecording();
                    this._audioInputSent = true;
                    this.clearInput();
                    this.messageQueue.add(text, goesNext === true);
                },
                clearInput() {
                    this.inputElement.value = '';
                    this.prompt = '';
                    this.messageQueue?.runChanged();
                },
                // Whether the queue may send its next message by itself. An answer that waits for the user, or that goes on
                // in the page it opens, is not over, and a voice session is not interrupted.
                canSendQueuedMessage() {
                    const last = this.messages[this.messages.length - 1];

                    return !this.isConversationMode &&
                        !this.isNavigatingAway &&
                        !this.isPageClosing() &&
                        !this.isRunContinuing(this.getSessionId()) &&
                        !(last && (last.continuesOnNextPage || last.pagesOpenedInARow ||
                            (last.toolCalls || []).some(call => call.status === 'awaitingApproval' || call.status === 'awaitingClient')));
                },
                // Whether a message the user clicked may go, once no answer is being written. An answer that waits for the
                // user does not hold it up: they chose to say something else.
                canSendClickedMessage() {
                    return !this.isConversationMode &&
                        !this.isNavigatingAway &&
                        !this.isPageClosing() &&
                        !this.isRunContinuing(this.getSessionId());
                },
                // Whether a page the agent opened is about to go on with the session's answer.
                isRunContinuing(sessionId) {
                    const marker = readContinueRunMarker();

                    return !!marker && !!sessionId && marker.sessionId === sessionId && Date.now() - marker.at <= CONTINUE_RUN_MAX_WAIT_MS;
                },
                attachMessageQueue() {
                    // A chat that shows one answer at a time has no use for a queue, and a host can leave the script out.
                    // Both take one message at a time then.
                    if (this.singleResponseMode || !window.CoreAIChatQueue) {
                        return;
                    }

                    this.messageQueue = window.CoreAIChatQueue.attach({
                        inputElement: this.inputElement,
                        buttonElement: this.buttonElement,
                        labels: config.queueLabels,
                        isBusy: () => this.isAnswering(),
                        canInterrupt: () => !!this.stream && !!this.getSessionId(),
                        canSendNext: () => this.canSendQueuedMessage(),
                        isPageClosing: () => this.isPageClosing(),
                        resumesOnLoad: sessionId => this.isRunContinuing(sessionId),
                        interrupt: () => this.stopAnswer(),
                        send: text => this.sendMessage(text),
                        queueInput: () => this.queueInput(),
                        // The page and the widget on it can each have a new chat.
                        newConversationKey: () => `new:${this.inputElement.id}:${this.getProfileId() || ''}`,
                        // The assistant takes a message between two steps of its tool work, not while it writes.
                        canSteer: () => !!this.stream && !!this.aguiRun && this.aguiRun.isInToolWork && !!this.getSessionId(),
                        steer: (id, text) => this.connection.invoke('SteerRun', this.getSessionId(), id, text),
                        withdraw: id => this.withdrawSteer(id),
                        showApplied: text => this.addMessage({ role: 'user', content: text }),
                        canSendAtOnce: () => this.canSendClickedMessage(),
                        settled: () => this.continueWaitingRun(),
                        // An answer goes on on the server when its page is gone, such as when it was reloaded.
                        watchAnswer: id => this.connection.invoke('WatchAnswer', id),
                        stopLeftAnswer: id => this.stopLeftAnswer(id),
                        showLeftAnswer: isShown => this.showLeftAnswer(isShown),
                        getLastMessage: () => this.getLastSavedMessage(),
                        getMessages: () => this.messages,
                        reload: () => this.loadMissedAnswer(),
                    });
                },
                // Shows that an answer is being written which has no stream on this page. Its text comes once it ended.
                showLeftAnswer(isShown) {
                    if (!isShown) {
                        this.hideTypingIndicator();
                        this.streamingFinished();

                        return;
                    }

                    if (!this.messages.some(message => this.isIndicator(message))) {
                        this.showTypingIndicator();
                    }

                    this.streamingStarted();
                },
                // The user stopped the answer, so it does not go on on the page it opened either.
                forgetContinuation(sessionId) {
                    if (readContinueRunMarker()?.sessionId === sessionId) {
                        writeContinueRunMarker(null);
                    }
                },
                async stopLeftAnswer(sessionId) {
                    this.forgetContinuation(sessionId);
                    await this.connection.invoke('StopAnswer', sessionId);
                },
                async withdrawSteer(id) {
                    // The chat asks as its page loads, before it is connected.
                    if (!await this.ensureConnectionStarted()) {
                        throw new Error('The chat is not connected.');
                    }

                    return await this.connection.invoke('WithdrawSteer', this.getSessionId(), id);
                },
                // Shows the messages that joined the answer where they did. The rest of the answer is a new message.
                applySteeredMessages(run, messages) {
                    if (run.message) {
                        this.processReferences(run.references, run.messageIndex);
                        run.message.isStreaming = false;
                        this.joinAnsweredCalls(run.message);
                    }

                    this.hideTypingIndicator();

                    for (const message of messages) {
                        this.messageQueue?.steerApplied(message.steerId);
                        this.addMessage({ id: message.messageId, role: 'user', content: message.content });
                    }

                    run.message = null;
                    run.messageIndex = -1;
                    run.content = '';
                    run.textMessageId = null;
                    run.assistantMessageId = null;
                    this.showTypingIndicator();
                },
                // Sends what is in the message box, or a message of the queue, which leaves the message box as it is.
                sendMessage(queuedText) {
                    if (!this.applyOrchestratorAvailability()) {
                        return;
                    }

                    const isQueued = typeof queuedText === 'string';
                    let trimmedPrompt = (isQueued ? queuedText : this.prompt).trim();

                    if (!trimmedPrompt) {
                        return;
                    }

                    // An answer that goes on on the page it opens comes before the message.
                    if (!isQueued && this.messageQueue && !this.isConversationMode && this.isPageClosing()) {
                        this.messageQueue.resume();
                        this.queueInput(!this.isRunContinuing(this.getSessionId()));

                        return;
                    }

                    // A live voice session and a typed turn are two writers into one chat session, and they
                    // would interleave. End the session first; the turns it already produced are persisted, so
                    // the typed message simply continues the same thread.
                    this.forceStopActiveVoice();

                    if (!isQueued) {
                        // Stop any active recording before sending.
                        if (this.isRecording) {
                            this.stopRecording();
                        }

                        // Prevent stale ReceiveTranscript events from repopulating the prompt.
                        this._audioInputSent = true;
                        this.messageQueue?.resume();
                    }

                    // In single-response mode, clear all previous messages.
                    if (this.singleResponseMode) {
                        this.messages.splice(0, this.messages.length);
                    }

                    this.addMessage({
                        role: 'user',
                        content: trimmedPrompt
                    });

                    this.streamMessage(this.getProfileId(), trimmedPrompt, null);

                    if (!isQueued) {
                        this.clearInput();
                    }
                },
                // Stops the answer that is being written. The server saves what it had, marked as stopped.
                stopAnswer() {
                    this.stream.dispose();
                    this.stream = null;
                    this.forgetContinuation(this.getSessionId());

                    const run = this.aguiRun;

                    if (run) {
                        // Nothing that still arrives belongs to the answer.
                        run.finished = true;
                        this.aguiRun = null;
                        this.isStoppedRunEnding = true;
                    }

                    this.streamingFinished();
                    this.hideTypingIndicator();

                    // A run that wrote nothing yet has no message of its own: the last one can be an earlier answer.
                    const last = run ? run.message : this.messages[this.messages.length - 1];

                    if (!last || last.role !== 'assistant') {
                        return;
                    }

                    if (!last.content && !(last.toolCalls && last.toolCalls.length)) {
                        this.messages.pop();

                        return;
                    }

                    last.isStreaming = false;
                    last.isStopped = true;

                    for (const call of last.toolCalls || []) {
                        if (call.status !== 'completed' && call.status !== 'rejected' && call.status !== 'failed') {
                            call.status = 'stopped';
                        }
                    }

                    // The card of a call the user allowed is in the message that asked, and must not go on running.
                    this.joinAnsweredCalls(last);
                    last.rawContent = last.rawContent ?? last.content ?? '';
                    updateMessagePresentation(last, run ? run.references : last.references);
                },
                startRecording() {
                    if (this.isRecording || !this.connection) {
                        return;
                    }

                    navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true, autoGainControl: true } })
                        .then(stream => {
                            this.preRecordingPrompt = this.prompt;
                            this._audioInputSent = false;

                            var subject = new signalR.Subject();
                            var profileId = this.getProfileId();
                            var sessionId = this.getSessionId() || '';

                            // Capture raw 16 kHz PCM (16-bit mono) via Web Audio instead of MediaRecorder.
                            // Browsers only agree on WebM/Opus for MediaRecorder, and Azure's speech SDK cannot
                            // demux that container from a streaming push (it fails inside GStreamer). Raw PCM is
                            // decoded natively with no GStreamer and is produced identically by every browser.
                            this._sttCapture = this._createPcmCapture(stream, (base64) => {
                                try { subject.next(base64); } catch (err) { /* completed */ }
                            });
                            this._sttSubject = subject;

                            var rate = (this._sttCapture && this._sttCapture.sampleRate) || 16000;
                            var language = navigator.language || document.documentElement.lang || 'en-US';
                            this.connection.send("SendAudioStream", profileId, sessionId, subject, "audio/pcm;rate=" + rate, language);
                            this.isRecording = true;
                            this.updateMicButton();
                        })
                        .catch(err => {
                            console.error('Microphone access denied:', err);
                        });
                },
                stopRecording() {
                    if (!this.isRecording) {
                        return;
                    }

                    this._stopPcmCapture(this._sttCapture);
                    this._sttCapture = null;
                    if (this._sttSubject) {
                        try { this._sttSubject.complete(); } catch (err) { /* already completed */ }
                        this._sttSubject = null;
                    }
                    this.isRecording = false;
                    this.updateMicButton();
                },
                // Captures microphone audio as raw 16 kHz, 16-bit mono PCM using Web Audio and invokes
                // onChunk(base64Pcm, rms) for each block. Returns a handle for _stopPcmCapture. This replaces
                // MediaRecorder so every browser streams a format Azure decodes without GStreamer.
                _createPcmCapture(stream, onChunk) {
                    var AudioCtx = window.AudioContext || window.webkitAudioContext;
                    // Ask the browser to resample the mic to 16 kHz; fall back to manual resampling if it will not.
                    var audioContext;
                    try {
                        audioContext = new AudioCtx({ sampleRate: 16000 });
                    } catch (e) {
                        audioContext = new AudioCtx();
                    }
                    var srcRate = audioContext.sampleRate;
                    var source = audioContext.createMediaStreamSource(stream);
                    var processor = audioContext.createScriptProcessor(4096, 1, 1);
                    var self = this;
                    processor.onaudioprocess = function (e) {
                        var input = e.inputBuffer.getChannelData(0);
                        var pcm16 = self._downsampleToInt16(input, srcRate, 16000);
                        if (!pcm16 || pcm16.length === 0) {
                            return;
                        }
                        var sum = 0;
                        for (var i = 0; i < pcm16.length; i++) {
                            var v = pcm16[i] / 32768;
                            sum += v * v;
                        }
                        var rms = Math.sqrt(sum / pcm16.length);
                        var bytes = new Uint8Array(pcm16.buffer);
                        var binary = '';
                        for (var j = 0; j < bytes.length; j++) {
                            binary += String.fromCharCode(bytes[j]);
                        }
                        onChunk(btoa(binary), rms);
                    };
                    source.connect(processor);
                    // Some browsers only fire onaudioprocess while the node is connected to a destination.
                    processor.connect(audioContext.destination);
                    return { audioContext: audioContext, source: source, processor: processor, stream: stream, sampleRate: 16000 };
                },
                _stopPcmCapture(capture) {
                    if (!capture) {
                        return;
                    }
                    try { if (capture.processor) { capture.processor.onaudioprocess = null; capture.processor.disconnect(); } } catch (e) { /* best effort */ }
                    try { if (capture.source) { capture.source.disconnect(); } } catch (e) { /* best effort */ }
                    try { if (capture.stream) { capture.stream.getTracks().forEach(function (t) { t.stop(); }); } } catch (e) { /* best effort */ }
                    try { if (capture.audioContext) { capture.audioContext.close(); } } catch (e) { /* best effort */ }
                },
                // Converts a Float32 sample block to 16-bit PCM, resampling from srcRate to dstRate when needed.
                _downsampleToInt16(input, srcRate, dstRate) {
                    var s, i;
                    if (!(dstRate < srcRate)) {
                        var same = new Int16Array(input.length);
                        for (i = 0; i < input.length; i++) {
                            s = Math.max(-1, Math.min(1, input[i]));
                            same[i] = s < 0 ? s * 0x8000 : s * 0x7FFF;
                        }
                        return same;
                    }
                    var ratio = srcRate / dstRate;
                    var newLen = Math.floor(input.length / ratio);
                    var out = new Int16Array(newLen);
                    for (var j = 0; j < newLen; j++) {
                        var idx = j * ratio;
                        var i0 = Math.floor(idx);
                        var i1 = (i0 + 1 < input.length) ? i0 + 1 : input.length - 1;
                        var frac = idx - i0;
                        s = input[i0] * (1 - frac) + input[i1] * frac;
                        s = Math.max(-1, Math.min(1, s));
                        out[j] = s < 0 ? s * 0x8000 : s * 0x7FFF;
                    }
                    return out;
                },
                toggleRecording() {
                    if (this.isRecording) {
                        this.stopRecording();
                    } else {
                        this.startRecording();
                    }
                },
                updateMicButton() {
                    if (!this.micButton) {
                        return;
                    }

                    if (this.isRecording) {
                        this.micButton.classList.add('stt-recording');
                        this.micButton.innerHTML = '<i class="fa-solid fa-stop"></i>';
                    } else {
                        this.micButton.classList.remove('stt-recording');
                        this.micButton.innerHTML = '<i class="fa-solid fa-microphone"></i>';
                    }
                },
                streamMessage(profileId, trimmedPrompt, sessionProfileId) {

                    if ((config.protocol || 'agui') === 'agui' && !this.aguiDisabled) {
                        this.streamAGUIRun(profileId, trimmedPrompt, sessionProfileId, null);

                        return;
                    }

                    if (this.stream) {
                        this.stream.dispose();
                        this.stream = null;
                    }

                    this.streamingStarted();
                    this.showTypingIndicator();
                    this.autoScroll = true;

                    var content = '';
                    var references = {};
                    var lastResponseId = null;

                    // Get the index after showing typing indicator.
                    const answer = this.streamedAnswer = { index: this.messages.length, isStarting: true };
                    var currentSessionId = this.getSessionId();

                    var openStream = () => {
                        answer.isStarting = false;
                        this.messageQueue?.runChanged();
                        this.stream = this.connection.stream("SendMessage", profileId, trimmedPrompt, currentSessionId, sessionProfileId)
                            .subscribe({
                                next: (chunk) => {
                                    let message = this.messages[answer.index];

                                    if (!message) {

                                        if (chunk.sessionId && !currentSessionId) {
                                            this.initializeSession(chunk.sessionId);
                                        }

                                        this.hideTypingIndicator();
                                        // Re-assign the index after hiding the typing indicator.
                                        answer.index = this.messages.length;
                                        let newMessage = {
                                            id: chunk.messageId,
                                            role: "assistant",
                                            title: chunk.title,
                                            content: "",
                                            htmlContent: "",
                                            isStreaming: true,
                                            userRating: null,
                                        };

                                        this.messages.push(newMessage);

                                        message = newMessage;
                                    }

                                    if (chunk.title && (!message.title || message.title !== chunk.title)) {
                                        message.title = chunk.title;
                                    }

                                    if (chunk.isError) {
                                        answer.hasFailed = true;
                                    }

                                    if (chunk.references && typeof chunk.references === "object" && Object.keys(chunk.references).length) {

                                        for (const [key, value] of Object.entries(chunk.references)) {
                                            references[key] = normalizeReference(value) ?? {};
                                        }
                                    }

                                    if (chunk.content) {

                                        // When the responseId changes (e.g., after an internal tool call),
                                        // insert a line break to visually separate response segments.
                                        if (chunk.responseId && lastResponseId && chunk.responseId !== lastResponseId) {
                                            content += '\n\n';
                                        }

                                        if (chunk.responseId) {
                                            lastResponseId = chunk.responseId;
                                        }

                                    content += chunk.content;
                                }

                                    // Update the existing message
                                    message.rawContent = content;
                                    updateMessagePresentation(message, references);

                                    this.messages[answer.index] = message;

                                    this.$nextTick(() => {
                                        renderMessageMedia(message);
                                        this.scrollToBottom();
                                    });
                                },
                                complete: () => {
                                    this.processReferences(references, answer.index);
                                    this.streamingFinished();

                                    let msg = this.messages[answer.index];
                                    if (msg) {
                                        msg.isStreaming = false;
                                    }

                                    if (!msg || !msg.content) {
                                        // No content received at all.
                                        this.hideTypingIndicator();
                                    }

                                    // Trigger text-to-speech only in conversation mode.
                                    if (this.isConversationMode && this.textToSpeechEnabled && msg && msg.content) {
                                        this.synthesizeSpeech(msg.content);
                                    }

                                    this.stream?.dispose();
                                    this.stream = null;
                                    this.messageQueue?.runEnded(answer.hasFailed);
                                    this.showMissedAnswer();
                                },
                                error: (err) => {
                                    this.processReferences(references, answer.index);
                                    this.streamingFinished();

                                    let msg = this.messages[answer.index];
                                    if (msg) {
                                        msg.isStreaming = false;
                                    }

                                    this.hideTypingIndicator();

                                    if (!this.isNavigatingAway) {
                                        this.addMessage(this.getServiceDownMessage());
                                    }

                                    this.stream?.dispose();
                                    this.stream = null;
                                    this.messageQueue?.runEnded(true);

                                    console.error("Stream error:", err);
                                }
                            });
                    };

                    // The page tools go first, so the reply to this message can already call them.
                    this.syncPageTools().then(openStream, openStream);
                },
                collectRunContext() {
                    const context = [];

                    if (config.sendPageContext === false) {
                        return context;
                    }

                    try {
                        context.push({
                            description: config.aguiCurrentPageLabel,
                            value: (document.title ? document.title + ' ' : '') + '(' + window.location.pathname + window.location.search + ')',
                        });

                        const selection = this.lastPageSelection;

                        if (selection && selection.text && Date.now() - selection.at < 5 * 60 * 1000) {
                            context.push({
                                description: config.aguiSelectedTextLabel,
                                value: selection.text.slice(0, 1000),
                            });
                        }
                    } catch (e) {
                        console.warn('The page context could not be read.', e);
                    }

                    for (const provider of aguiRegistry._contextProviders) {
                        try {
                            const entries = [].concat(provider() || []);

                            for (const entry of entries) {
                                if (entry && entry.value) {
                                    context.push({
                                        description: String(entry.description || 'Detail'),
                                        value: typeof entry.value === 'string' ? entry.value : JSON.stringify(entry.value),
                                    });
                                }
                            }
                        } catch (e) {
                            console.warn('An AG-UI context provider failed.', e);
                        }
                    }

                    return context.slice(0, 20);
                },
                trackPageSelection() {
                    try {
                        const selection = window.getSelection ? window.getSelection() : null;
                        const text = selection ? String(selection).trim() : '';

                        if (!text) {
                            return;
                        }

                        // The chat's own text is not page context.
                        if (this.chatContainer && selection.anchorNode && this.chatContainer.contains(selection.anchorNode)) {
                            return;
                        }

                        this.lastPageSelection = { text: text, at: Date.now() };
                    } catch {
                        // Selections inside some frames cannot be read.
                    }
                },
                getSharedState() {
                    const provider = aguiRegistry._stateProvider;

                    if (!provider || typeof provider.get !== 'function') {
                        return undefined;
                    }

                    try {
                        const state = provider.get();

                        if (state && typeof state === 'object' && !Array.isArray(state)) {
                            this.sharedStateCache = cloneJson(state);

                            return state;
                        }
                    } catch (e) {
                        console.warn('The AG-UI state provider failed.', e);
                    }

                    return undefined;
                },
                applySharedState(evt) {
                    const delta = evt.type === 'STATE_DELTA' ? (evt.delta || []) : null;
                    const state = delta
                        ? applyJsonPatch(this.sharedStateCache ?? {}, delta)
                        : cloneJson(evt.snapshot ?? {});

                    this.sharedStateCache = state;

                    const provider = aguiRegistry._stateProvider;

                    if (provider && typeof provider.apply === 'function') {
                        try {
                            provider.apply(cloneJson(state), delta);
                        } catch (e) {
                            console.warn('The AG-UI state provider could not apply the state.', e);
                        }
                    }

                    document.dispatchEvent(new CustomEvent('crestapps:agui-state', {
                        detail: { type: evt.type, state: cloneJson(state), delta: delta },
                    }));
                },
                ensureAGUIMessage(run, messageId) {
                    if (run.message) {
                        return run.message;
                    }

                    this.hideTypingIndicator();

                    this.messages.push({
                        id: messageId || run.assistantMessageId || newAGUIId(),
                        role: 'assistant',
                        title: run.title,
                        content: '',
                        htmlContent: '',
                        isStreaming: true,
                        userRating: null,
                        toolCalls: [],
                        reasoning: '',
                        appearance: run.appearance,
                    });

                    run.messageIndex = this.messages.length - 1;
                    run.message = this.messages[run.messageIndex];

                    return run.message;
                },
                refreshAGUIMessage(run) {
                    const message = run.message;

                    if (!message) {
                        return;
                    }

                    message.rawContent = run.content;
                    this.joinAnsweredCalls(message);
                    updateMessagePresentation(message, run.references);
                    this.messages[run.messageIndex] = message;

                    this.$nextTick(() => {
                        renderMessageMedia(message);
                        this.scrollToBottom();
                    });
                },
                handleAGUIEvent(run, evt) {
                    if (!evt || typeof evt.type !== 'string' || run.finished) {
                        return;
                    }

                    switch (evt.type) {
                        case 'RUN_STARTED':
                            this.isStoppedRunEnding = false;

                            // A run sent without a session creates one; the chat continues in it, even when a new chat
                            // the user started meanwhile set another session.
                            if (evt.threadId && evt.threadId !== run.threadId && evt.threadId !== this.getSessionId()) {
                                this.initializeSession(evt.threadId, true);
                            }

                            this.messageQueue?.runChanged();
                            break;

                        case 'CUSTOM':
                            this.handleAGUICustomEvent(run, evt.name, evt.value || {});
                            break;

                        case 'TEXT_MESSAGE_START': {
                            run.isInToolWork = false;
                            this.ensureAGUIMessage(run, evt.messageId);

                            // Text written again after a tool call is a new text message of the same answer.
                            if (run.textMessageId && run.textMessageId !== evt.messageId && run.content) {
                                run.content += '\n\n';
                            }

                            run.textMessageId = evt.messageId;
                            break;
                        }

                        case 'TEXT_MESSAGE_CONTENT':
                            this.ensureAGUIMessage(run, evt.messageId);
                            run.content += evt.delta || '';
                            this.refreshAGUIMessage(run);
                            break;

                        case 'REASONING_MESSAGE_CONTENT': {
                            const message = this.ensureAGUIMessage(run, run.assistantMessageId);

                            message.reasoning = (message.reasoning || '') + (evt.delta || '');
                            this.refreshAGUIMessage(run);
                            break;
                        }

                        case 'TOOL_CALL_START': {
                            run.isInToolWork = true;

                            const message = this.ensureAGUIMessage(run, evt.parentMessageId);
                            const call = { id: evt.toolCallId, name: evt.toolCallName, displayText: '', arguments: '', approvalSummary: '', result: '', status: 'requested', interruptId: null, agentName: '', agentDisplayText: '' };

                            message.toolCalls = message.toolCalls || [];
                            message.toolCalls.push(call);
                            run.toolCalls[evt.toolCallId] = message.toolCalls[message.toolCalls.length - 1];
                            this.refreshAGUIMessage(run);

                            // The page this tool opens continues the run, with its own tools.
                            if (PAGE_OPENING_TOOLS.includes(evt.toolCallName)) {
                                this.markRunContinuesOnNextPage(run);
                            }

                            break;
                        }

                        case 'TOOL_CALL_ARGS': {
                            const call = run.toolCalls[evt.toolCallId];

                            if (call) {
                                call.arguments += evt.delta || '';
                            }

                            break;
                        }

                        case 'TOOL_CALL_END':
                            this.refreshAGUIMessage(run);
                            break;

                        case 'TOOL_CALL_RESULT': {
                            run.isInToolWork = true;

                            const call = run.toolCalls[evt.toolCallId];

                            if (call) {
                                call.result = typeof evt.content === 'string' ? evt.content : JSON.stringify(evt.content ?? '');
                                // A call the user denied comes back with the rejection as its result.
                                call.status = run.rejectedCallIds.has(evt.toolCallId) ? 'rejected' : evt.metadata?.failed === true ? 'failed' : 'completed';
                                this.refreshAGUIMessage(run);
                            }

                            break;
                        }

                        case 'STATE_SNAPSHOT':
                        case 'STATE_DELTA':
                            this.applySharedState(evt);
                            break;

                        case 'RUN_FINISHED': {
                            const outcome = evt.outcome || {};

                            if (outcome.type === 'interrupt' && Array.isArray(outcome.interrupts)) {
                                const questions = [];

                                for (const interrupt of outcome.interrupts) {
                                    const call = interrupt && run.toolCalls[interrupt.toolCallId];

                                    if (call) {
                                        call.status = 'awaitingApproval';
                                        call.interruptId = interrupt.id;

                                        const metadata = interrupt.metadata || {};

                                        call.approvalSummary = metadata.approvalSummary || '';

                                        // A call an agent made: the interrupt names the agent, and the assistant's
                                        // call to that agent waits until this one is answered.
                                        if (metadata.agentName) {
                                            const agentCall = run.toolCalls[metadata.agentToolCallId];

                                            call.agentName = metadata.agentName;
                                            call.agentDisplayText = metadata.agentDisplayText || '';
                                            call.agentCallId = metadata.agentToolCallId || '';

                                            if (agentCall) {
                                                agentCall.status = 'awaitingApproval';
                                                agentCall.displayText = agentCall.displayText || call.agentDisplayText;
                                            }
                                        }

                                        // The sentence alone: a list of up to a hundred records would be read to its end.
                                        questions.push(getApprovalSentence(call.approvalSummary) || describeToolCall(call));
                                    }
                                }

                                this.refreshAGUIMessage(run);

                                if (questions.length) {
                                    this.announce(defaultConfig.aguiWaitingLabel + ': ' + questions.join(', '));
                                }
                            }

                            break;
                        }

                        case 'RUN_ERROR':
                            run.error = evt.message || '';
                            run.hasFailed = true;
                            this.hideTypingIndicator();

                            if (evt.code === 'session_start_rejected') {
                                this.rejectPendingSessionRequest(evt.message);
                            }

                            if (!this.isNavigatingAway) {
                                this.addMessage(this.getErrorMessage(evt.message));
                            }

                            break;
                    }
                },
                handleAGUICustomEvent(run, name, value) {
                    switch (name) {
                        case 'crestapps.assistant_message': {
                            run.assistantMessageId = value.messageId;
                            run.title = value.title;
                            run.appearance = this.normalizeAssistantAppearance(value.appearance);

                            if (run.message) {
                                run.message.title = run.title;
                                run.message.appearance = run.appearance;
                            }

                            break;
                        }

                        case 'crestapps.references':
                            for (const [key, reference] of Object.entries(value.references || {})) {
                                run.references[key] = normalizeReference(reference) ?? {};
                            }

                            this.refreshAGUIMessage(run);
                            break;

                        case 'crestapps.tool_call_display': {
                            // The title of a tool call, such as the agent's title for a call to an agent.
                            const call = run.toolCalls[value.toolCallId];

                            if (call) {
                                call.displayText = value.displayText || '';
                                this.refreshAGUIMessage(run);
                            }

                            break;
                        }

                        case 'crestapps.steer_applied':
                            this.applySteeredMessages(run, value.messages || []);
                            break;

                        case 'crestapps.steer_not_applied':
                            for (const steerId of value.steerIds || []) {
                                this.messageQueue?.steerNotApplied(steerId);
                            }

                            break;

                        case 'crestapps.turn_failed':
                            run.hasFailed = true;
                            break;

                        case 'crestapps.continues_on_next_page':
                            this.ensureAGUIMessage(run, value.messageId).continuesOnNextPage = true;
                            break;

                        case 'crestapps.message_replaced':
                            this.ensureAGUIMessage(run, value.messageId);
                            run.content = value.content || '';
                            this.refreshAGUIMessage(run);
                            break;

                        case 'crestapps.tool_calls_resolved': {
                            const message = this.messages.find(m => m.id === value.messageId);

                            for (const call of normalizeToolCalls(value.toolCalls)) {
                                if (call.status === 'rejected') {
                                    run.rejectedCallIds.add(call.id);
                                }
                            }

                            if (message) {
                                message.toolCalls = normalizeToolCalls(value.toolCalls);
                                // A call answered in an earlier message still has its card there.
                                this.joinAnsweredCalls(message);
                                message.rawContent = message.rawContent ?? message.content ?? '';
                                updateMessagePresentation(message, message.references);
                            }

                            break;
                        }
                    }
                },
                finishAGUIRun(run) {
                    if (run.finished) {
                        return;
                    }

                    run.finished = true;

                    if (run.message) {
                        this.processReferences(run.references, run.messageIndex);
                        run.message.isStreaming = false;
                        // A run that stopped before the call's result leaves no card running.
                        this.joinAnsweredCalls(run.message);
                    } else {
                        this.hideTypingIndicator();
                    }

                    this.streamingFinished();

                    if (this.isConversationMode && this.textToSpeechEnabled && run.message && run.message.content) {
                        this.synthesizeSpeech(run.message.content);
                    }

                    this.stream?.dispose();
                    this.stream = null;

                    if (this.aguiRun === run) {
                        this.aguiRun = null;
                    }

                    this.messageQueue?.runEnded(run.hasFailed, run.isConnectionLost);
                    this.showMissedAnswer();

                    if (run.message && run.message.continuesOnNextPage) {
                        setTimeout(() => this.continueRunWhenPageStays(run.message.id, false), PAGE_STAYS_AFTER_MS);
                    }
                },
                // No page loaded after the run that was to open one, such as a form the page saves by itself: the run
                // goes on here. A page that is still loading has already said that this one goes away.
                continueRunWhenPageStays(messageId, hasWaited) {
                    const last = this.messages[this.messages.length - 1];

                    if (this.hasEnded || !last || last.id !== messageId) {
                        return;
                    }

                    // The page said it goes away, and is still here: a slow answer at first, then a file it downloaded or a
                    // user who chose to stay.
                    if (this.isNavigatingAway && !hasWaited) {
                        setTimeout(() => this.continueRunWhenPageStays(messageId, true), PAGE_LOADS_WITHIN_MS);

                        return;
                    }

                    this.isNavigatingAway = false;
                    this.pageClosesUntil = 0;

                    if (this.hasNothingToShow(last)) {
                        this.messages.pop();
                    }

                    this.continueRunOnThisPage({ sessionId: this.getSessionId(), messages: [last] });
                },
                streamAGUIRun(profileId, prompt, sessionProfileId, resume, options) {
                    const continueRun = !!(options && options.continueRun);

                    // A message the user sends, or an answer to an approval, starts a new chain of pages the agent may open.
                    if (prompt || resume) {
                        writeContinueRunMarker(null);
                    }

                    this.askToKeepGoing(0);

                    if (this.stream) {
                        this.stream.dispose();
                        this.stream = null;
                    }

                    this.streamingStarted();
                    this.showTypingIndicator();
                    this.autoScroll = true;

                    const run = {
                        threadId: '',
                        message: null,
                        messageIndex: -1,
                        assistantMessageId: null,
                        title: null,
                        appearance: null,
                        content: '',
                        references: {},
                        textMessageId: null,
                        toolCalls: {},
                        rejectedCallIds: new Set(),
                        pagesInARow: 0,
                        finished: false,
                        error: null,
                        isStarting: true,
                        // The calls the user allowed run first.
                        isInToolWork: !!(resume && resume.length),
                    };

                    this.aguiRun = run;

                    const openStream = () => {
                        run.isStarting = false;
                        run.threadId = this.getSessionId() || '';
                        this.messageQueue?.runChanged();

                        const input = {
                            threadId: run.threadId,
                            runId: newAGUIId(),
                            messages: prompt ? [{ id: newAGUIId(), role: 'user', content: prompt }] : [],
                            tools: [],
                            context: this.collectRunContext(),
                            forwardedProps: { profileId: profileId, sessionProfileId: sessionProfileId || null },
                        };

                        if (continueRun) {
                            input.forwardedProps.continueRun = true;
                            input.forwardedProps.continuePage = (document.title ? document.title + ' ' : '') + '(' + window.location.pathname + window.location.search + ')';
                        }

                        const state = this.getSharedState();

                        if (state !== undefined) {
                            input.state = state;
                        }

                        if (resume && resume.length) {
                            input.resume = resume;
                        }

                        this.stream = this.connection.stream('RunAgent', input)
                            .subscribe({
                                next: (evt) => this.handleAGUIEvent(run, evt),
                                complete: () => this.finishAGUIRun(run),
                                error: (err) => {
                                    const errorText = String((err && err.message) || err || '');

                                    // A hub without RunAgent (an older server): fall back to the text-only stream.
                                    if (!resume && !continueRun && !run.message && errorText.includes('Method does not exist')) {
                                        this.aguiDisabled = true;
                                        this.stream = null;
                                        this.hideTypingIndicator();
                                        this.streamingFinished();
                                        this.streamMessage(profileId, prompt, sessionProfileId);

                                        return;
                                    }

                                    run.hasFailed = true;
                                    run.isConnectionLost = true;
                                    this.finishAGUIRun(run);

                                    if (!this.isNavigatingAway) {
                                        this.addMessage(this.getServiceDownMessage());
                                    }

                                    console.error('Stream error:', err);
                                },
                            });
                    };

                    // A new chat the user just started is created first, so the run continues in it; the page tools go
                    // next, so the reply to this message can already call them.
                    const pendingSession = this.pendingSessionPromise
                        ? this.pendingSessionPromise.catch(() => null)
                        : Promise.resolve();

                    pendingSession
                        .then(() => this.syncPageTools())
                        .then(openStream, openStream);
                },
                /*
                 * Whether the button is one the chat rendered to answer this interrupt: a <button> in the approval row of
                 * the tool call the interrupt belongs to, inside the activity block the chat writes ahead of a message.
                 * The sanitizer removes data-agui-* from an answer, so an answer cannot write such a button; this is the
                 * second guard, for a host whose own sanitizer or template lets the attributes through.
                 */
                isRenderedApprovalButton(button, interruptId) {
                    if (!button || button.tagName !== 'BUTTON' || !interruptId) {
                        return false;
                    }

                    const approval = button.parentElement;
                    const toolCall = approval ? approval.parentElement : null;

                    if (!approval || !approval.classList.contains('ai-chat-agui-approval') ||
                        !toolCall || !toolCall.classList.contains('ai-chat-agui-tool') ||
                        !toolCall.parentElement || !toolCall.parentElement.classList.contains('ai-chat-agui-activity')) {
                        return false;
                    }

                    for (const message of this.messages) {
                        const call = (message.toolCalls || []).find(c => c.interruptId === interruptId);

                        if (call) {
                            return call.status === 'awaitingApproval' && toolCall.getAttribute('data-agui-tool-call') === String(call.id ?? '');
                        }
                    }

                    return false;
                },
                answerApproval(interruptId, approved) {
                    let target = null;
                    let targetCall = null;

                    for (const message of this.messages) {
                        const call = (message.toolCalls || []).find(c => c.interruptId === interruptId);

                        if (call) {
                            target = message;
                            targetCall = call;
                            break;
                        }
                    }

                    if (!targetCall || targetCall.status !== 'awaitingApproval' || this.stream) {
                        return;
                    }

                    // The user allows what the card shows: when the page changed since, they see that first.
                    if (approved && (targetCall.shownChanges || '') !== formatChanges(targetCall)) {
                        targetCall.hasChangedAgain = true;
                        updateMessagePresentation(target, target.references);

                        return;
                    }

                    targetCall.status = approved ? 'approved' : 'rejected';
                    targetCall.decided = true;
                    target.rawContent = target.rawContent ?? target.content ?? '';
                    updateMessagePresentation(target, target.references);

                    // The server resumes once every approval of the message is answered.
                    const calls = target.toolCalls.filter(c => c.interruptId);

                    if (calls.some(c => c.status === 'awaitingApproval')) {
                        return;
                    }

                    // A call to an agent waits while the agent's own calls do; it has no interrupt of its own. Every
                    // answer is in, so it no longer waits: the resumed run makes it again, as the server records.
                    let agentCallsAnswered = false;

                    for (const call of target.toolCalls) {
                        if (!call.interruptId && call.status === 'awaitingApproval') {
                            call.status = 'approved';
                            agentCallsAnswered = true;
                        }
                    }

                    if (agentCallsAnswered) {
                        updateMessagePresentation(target, target.references);
                    }

                    const resume = calls
                        .filter(c => c.decided)
                        .map(c => ({
                            interruptId: c.interruptId,
                            status: 'resolved',
                            payload: { approved: c.status === 'approved' },
                        }));

                    this.streamAGUIRun(this.getProfileId(), null, null, resume);
                },
                markRunContinuesOnNextPage(run) {
                    const sessionId = run.threadId || this.getSessionId();

                    if (!sessionId) {
                        return;
                    }

                    // A run opens one page, however many it asks for, so it counts once.
                    if (!run.pagesInARow) {
                        const marker = readContinueRunMarker();

                        run.pagesInARow = (marker && marker.sessionId === sessionId ? marker.depth : 0) + 1;
                    }

                    writeContinueRunMarker({ sessionId: sessionId, depth: run.pagesInARow, at: Date.now() });
                },
                // Asks on the last message whether the agent may open more pages, or takes the question back (0).
                askToKeepGoing(pagesInARow) {
                    const message = this.messages.find(m => m.pagesOpenedInARow) || this.messages[this.messages.length - 1];

                    if (message && (message.pagesOpenedInARow || 0) !== pagesInARow) {
                        message.pagesOpenedInARow = pagesInARow;
                        updateMessagePresentation(message, message.references);
                    }
                },
                keepGoing() {
                    // Only the question the chat asked is answered, not a look-alike button in an answer.
                    if (this.stream || !this.messages.some(m => m.pagesOpenedInARow)) {
                        return;
                    }

                    writeContinueRunMarker(null);
                    this.streamAGUIRun(this.getProfileId(), null, null, null, { continueRun: true });
                },
                continueRunOnThisPage(data) {
                    const marker = readContinueRunMarker();

                    if (!marker || !data || marker.sessionId !== data.sessionId || this.aguiDisabled) {
                        return;
                    }

                    // The run that opened this page may still be saving its turn: the hub sends the session again
                    // once it has, and the chat continues then.
                    if (Date.now() - marker.at > CONTINUE_RUN_MAX_WAIT_MS) {
                        writeContinueRunMarker(null);
                        this.hideTypingIndicator();

                        return;
                    }

                    const messages = data.messages || [];
                    const last = messages.length ? messages[messages.length - 1] : null;

                    if (!last || last.role !== 'assistant' || !last.continuesOnNextPage) {
                        if (!last || last.role === 'user') {
                            this.showTypingIndicator();
                        } else {
                            writeContinueRunMarker(null);
                        }

                        return;
                    }

                    // A message the user sent for the answer on the page before this one, and that did not join it, goes
                    // instead of the continuation: it says what the agent does next.
                    if (this.messageQueue?.isSettling()) {
                        this.waitingContinuation = data;

                        return;
                    }

                    if (this.messageQueue?.hasNext()) {
                        writeContinueRunMarker(null);
                        last.continuesOnNextPage = false;
                        this.messageQueue.sendNextSoon();

                        return;
                    }

                    // A chain of pages the agent opens stops after a few, and the user says whether it goes on.
                    if (marker.depth > MAX_CONTINUE_RUN_DEPTH) {
                        this.askToKeepGoing(marker.depth);

                        return;
                    }

                    // Continued once; the depth is kept for the next page the agent opens.
                    writeContinueRunMarker({ sessionId: marker.sessionId, depth: marker.depth, at: 0 });

                    if (this.stream) {
                        return;
                    }

                    last.continuesOnNextPage = false;
                    this.streamAGUIRun(this.getProfileId(), null, null, null, { continueRun: true });
                },
                // The answer goes on in this page once it is known what became of the messages the user sent for it.
                continueWaitingRun() {
                    const data = this.waitingContinuation;

                    this.waitingContinuation = null;

                    if (data) {
                        this.continueRunOnThisPage(data);
                    }
                },
                getServiceDownMessage() {
                    let newMessage = {
                        role: "assistant",
                        content: "Our service is currently unavailable. Please try again later. We apologize for the inconvenience.",
                        htmlContent: "",
                    };

                    return newMessage;
                },
                getErrorMessage(error) {
                    var content = (typeof error === 'string' && error.trim())
                        ? error
                        : "Something went wrong. Please try again.";

                    return {
                        role: "assistant",
                        content: content,
                        htmlContent: "",
                    };
                },
                processReferences(references, messageIndex) {
                    references = normalizeReferences(references);

                    if (Object.keys(references).length) {

                        let message = this.messages[messageIndex];
                        message.rawContent = message.rawContent ?? message.content ?? '';
                        updateMessagePresentation(message, references);

                        this.messages[messageIndex] = message;

                        this.$nextTick(() => {
                            renderMessageMedia(message);
                            this.scrollToBottom();
                        });
                    }
                },
                streamingStarted() {
                    var stopIcon = this.buttonElement.getAttribute('data-stop-icon');

                    if (stopIcon) {
                        this.buttonElement.replaceChildren(DOMPurify.sanitize(stopIcon, { RETURN_DOM_FRAGMENT: true }));
                    }

                    if (this.messageQueue) {
                        // The message box takes the next message, and the button stops the answer.
                        this.buttonElement.removeAttribute('disabled');
                        this.messageQueue.runChanged();
                    } else if (this.inputElement) {
                        this.inputElement.setAttribute('disabled', 'disabled');
                    }
                },
                streamingFinished() {
                    var startIcon = this.buttonElement.getAttribute('data-start-icon');

                    if (startIcon) {
                        this.buttonElement.replaceChildren(DOMPurify.sanitize(startIcon, { RETURN_DOM_FRAGMENT: true }));
                    }

                    if (this.inputElement) {
                        this.inputElement.removeAttribute('disabled');

                        // With the queue the user can be busy elsewhere while the AI answers, such as in a card.
                        if (!this.messageQueue || [null, document.body, this.buttonElement].includes(document.activeElement)) {
                            this.inputElement.focus();
                        }
                    }

                    // Directly manipulate the DOM to stop all streaming animations.
                    if (this.chatContainer) {
                        var icons = this.chatContainer.querySelectorAll('.ai-streaming-icon');
                        for (var i = 0; i < icons.length; i++) {
                            icons[i].classList.remove('ai-streaming-icon');
                            icons[i].classList.add('ai-bot-icon');
                        }
                    }

                    // Also update Vue data for consistency.
                    for (i = 0; i < this.messages.length; i++) {
                        if (this.messages[i].isStreaming) {
                            this.messages[i].isStreaming = false;
                        }
                    }
                },
                handleExternalTtsStop(e) {
                    if (e?.detail?.sourceId === this.ttsInstanceId) {
                        return;
                    }

                    this.stopAudio(false);
                },
                updateTtsPlaybackButtons() {
                    if (!this.chatContainer) {
                        return;
                    }

                    var buttons = this.chatContainer.querySelectorAll('[data-tts-message-index]');

                    buttons.forEach(button => {
                        var buttonIndex = Number(button.getAttribute('data-tts-message-index'));
                        var isPlaying = buttonIndex === this.ttsPlayingMessageIndex;

                        button.classList.toggle('tts-playing', isPlaying);
                        button.setAttribute('title', isPlaying ? 'Pause audio' : 'Read aloud');
                    });
                },
                updateCopyButtons() {
                    if (!this.chatContainer) {
                        return;
                    }

                    var buttons = this.chatContainer.querySelectorAll('[data-copy-message-index]');

                    buttons.forEach(button => {
                        var buttonIndex = Number(button.getAttribute('data-copy-message-index'));
                        var isCopied = buttonIndex === this.copiedMessageIndex;
                        var iconHtml = isCopied
                            ? '<i class="fa-solid fa-check"></i>'
                            : '<i class="fa-solid fa-copy"></i>';

                        button.classList.toggle('text-success', isCopied);
                        button.classList.toggle('text-secondary', !isCopied);
                        button.setAttribute('title', isCopied ? this.copiedTitle : this.copyTitle);
                        button.replaceChildren(DOMPurify.sanitize(iconHtml, { RETURN_DOM_FRAGMENT: true }));
                    });
                },
                setCopyButtonState(button, isCopied) {
                    if (!button) {
                        return;
                    }

                    var iconHtml = isCopied
                        ? '<i class="fa-solid fa-check"></i>'
                        : '<i class="fa-solid fa-copy"></i>';

                    button.classList.toggle('text-success', isCopied);
                    button.classList.toggle('text-secondary', !isCopied);
                    button.setAttribute('title', isCopied ? this.copiedTitle : this.copyTitle);
                    button.replaceChildren(DOMPurify.sanitize(iconHtml, { RETURN_DOM_FRAGMENT: true }));
                },
                synthesizeSpeech(text, cacheKey) {
                    if (!this.textToSpeechEnabled || !text || !this.connection) {
                        return;
                    }

                    this.audioChunks = [];
                    this.isPlayingAudio = true;
                    this._ttsCacheKey = cacheKey || null;

                    this.connection.invoke("SynthesizeSpeech", this.getProfileId(), this.getSessionId(), text, this.ttsVoiceName)
                        .catch(err => {
                            console.error("TTS synthesis error:", err);
                            this.isPlayingAudio = false;
                            this.ttsPlayingMessageIndex = -1;
                            this._ttsCacheKey = null;
                            this.$nextTick(() => this.updateTtsPlaybackButtons());
                        });
                },
                toggleMessageTts(message, index) {
                    if (this.ttsPlayingMessageIndex === index) {
                        this.stopAudio();
                        return;
                    }

                    this.stopAudio(false);
                    window.dispatchEvent(new CustomEvent('crestapps-ai-chat-stop-tts', {
                        detail: { sourceId: this.ttsInstanceId }
                    }));
                    this.ttsPlayingMessageIndex = index;
                    this.$nextTick(() => this.updateTtsPlaybackButtons());

                    // Kept by message: its place in the list changes when older messages are added above it.
                    const cacheKey = message.id || this.messageKey(message);

                    if (this.ttsAudioCache[cacheKey]) {
                        this.playAudioBlob(this.ttsAudioCache[cacheKey]);
                        return;
                    }

                    this.synthesizeSpeech(message.content, cacheKey);
                },
                playCollectedAudio() {
                    if (this.audioChunks.length === 0) {
                        if (!this.currentAudioElement && this.audioPlayQueue.length === 0) {
                            this.isPlayingAudio = false;
                            this.ttsPlayingMessageIndex = -1;
                            this.$nextTick(() => this.updateTtsPlaybackButtons());
                        }
                        return;
                    }

                    const totalLength = this.audioChunks.reduce((sum, chunk) => sum + chunk.length, 0);
                    const combined = new Uint8Array(totalLength);
                    let offset = 0;
                    for (const chunk of this.audioChunks) {
                        combined.set(chunk, offset);
                        offset += chunk.length;
                    }
                    this.audioChunks = [];

                    const blob = new Blob([combined], { type: 'audio/mp3' });

                    if (this._ttsCacheKey) {
                        this.ttsAudioCache[this._ttsCacheKey] = blob;
                        this._ttsCacheKey = null;
                    }

                    // If audio is already playing, queue this blob for sequential playback.
                    if (this.currentAudioElement) {
                        this.audioPlayQueue.push(blob);
                        return;
                    }

                    this.playAudioBlob(blob);
                },
                playAudioBlob(blob) {
                    const url = URL.createObjectURL(blob);
                    const audio = new Audio(url);

                    this.currentAudioUrl = url;
                    this.currentAudioElement = audio;
                    this.isPlayingAudio = true;

                    audio.addEventListener('ended', () => {
                        this.currentAudioElement = null;
                        this.currentAudioUrl = null;
                        URL.revokeObjectURL(url);
                        this.playNextInQueue();
                    });

                    audio.addEventListener('error', () => {
                        this.currentAudioElement = null;
                        this.currentAudioUrl = null;
                        URL.revokeObjectURL(url);
                        this.playNextInQueue();
                    });

                    audio.play().catch(err => {
                        console.error("Audio playback error:", err);
                        this.currentAudioElement = null;
                        this.currentAudioUrl = null;
                        URL.revokeObjectURL(url);
                        this.audioPlayQueue = [];
                        this.isPlayingAudio = false;
                        this.ttsPlayingMessageIndex = -1;
                        this.$nextTick(() => this.updateTtsPlaybackButtons());
                    });
                },
                playNextInQueue() {
                    if (this.audioPlayQueue.length > 0) {
                        var nextBlob = this.audioPlayQueue.shift();
                        this.playAudioBlob(nextBlob);
                    } else {
                        this.isPlayingAudio = false;
                        this.ttsPlayingMessageIndex = -1;
                        this.$nextTick(() => this.updateTtsPlaybackButtons());
                        this.conversationModeOnAudioEnded();
                    }
                },
                stopAudio() {
                    if (this.currentAudioElement) {
                        this.currentAudioElement.pause();
                        this.currentAudioElement.currentTime = 0;
                        this.currentAudioElement = null;
                    }
                    if (this.currentAudioUrl) {
                        URL.revokeObjectURL(this.currentAudioUrl);
                        this.currentAudioUrl = null;
                    }
                    this.audioChunks = [];
                    this.audioPlayQueue = [];
                    this.isPlayingAudio = false;
                    this.ttsPlayingMessageIndex = -1;
                    this.$nextTick(() => this.updateTtsPlaybackButtons());
                },
                // A live voice session takes the message box away and puts the audio settings in its place; ending
                // the session gives it back. Sending a typed message already force-stopped the session, so the box
                // was never a way to say something *during* one -- hiding it only makes that honest, and frees the
                // row for the gear. Both transports land here: realtime through the module's onActivate, the
                // speech-to-text cascade through startConversationMode.
                // The realtime module inserts its settings popover directly after the button it was handed, and
                // hard-codes the element id. A page can host two chat clients at once -- this one and the admin
                // widget -- so that id is not unique and getElementById would hand the widget the page's gear.
                // Each client finds its own next to its own button.
                voiceSettingsElement() {
                    var next = this.conversationButton && this.conversationButton.nextElementSibling;

                    return next && next.id === 'realtime-audio-settings' ? next : null;
                },
                setVoiceSessionLive(live) {
                    if (this.inputElement) {
                        this.inputElement.hidden = live;
                    }

                    if (this.buttonElement) {
                        this.buttonElement.hidden = live;
                    }

                    // With the message box gone the button would otherwise sit at its natural width in an empty
                    // row, so it takes the space the box left behind and reads as the thing now in charge. The
                    // settings popover does not grow, so it stays at the right-hand end.
                    if (this.conversationButton) {
                        this.conversationButton.classList.toggle('flex-grow-1', live);
                    }

                    // The gear is built by the realtime module next to its button, and only in realtime mode, so
                    // it is absent on the cascade. It belongs to a live session rather than to the surface.
                    var audioSettings = this.voiceSettingsElement();
                    if (audioSettings) {
                        audioSettings.hidden = !live;
                    }

                    var hint = this.realtimeHintElement;
                    if (hint) {
                        hint.classList.toggle('d-none', !live);
                    }
                },
                toggleConversationMode() {
                    if (this.realtimeEnabled) {
                        // Realtime is driven by the shared module, which owns the button; this only exists for
                        // callers that toggle programmatically.
                        if (this.realtimeController) { this.realtimeController.toggle(); }

                        return;
                    }

                    if (this.isConversationMode) {
                        this.stopConversationMode();
                    } else {
                        this.startConversationMode();
                    }
                },
                // Force-stop any in-progress voice/realtime session (mic, playback, and the streamed audio),
                // e.g. before starting a new chat or switching sessions, so it never keeps running in the background.
                forceStopActiveVoice() {
                    if (!this.isConversationMode) {
                        return;
                    }
                    if (this.realtimeEnabled) {
                        this.stopRealtimeConversation();
                    } else {
                        this.stopConversationMode();
                    }
                },
                startRealtimeConversation() {
                    if (this.realtimeController) { this.realtimeController.start(); }
                },
                stopRealtimeConversation() {
                    if (this.realtimeController) { this.realtimeController.stop(); }
                },
                // Realtime (speech-to-speech) is the shared CoreAIRealtime module (realtime-audio.js): microphone
                // capture and gating, the WebRTC transport with its WebSocket fallback, playback, the settings
                // popover, push-to-talk, and the server-driven session lifecycle all live there, so this app and the
                // chat-interaction client cannot drift apart. What is wired here is only how the module reaches this
                // app's hub and transcript.
                setupRealtimeController(config) {
                    if (this.realtimeController || !this.conversationButton) { return; }
                    if (!window.CoreAIRealtime || typeof window.CoreAIRealtime.attach !== 'function') {
                        console.error('realtime-audio.js is not loaded; realtime voice is unavailable on this page.');

                        return;
                    }

                    var self = this;
                    this.realtimeController = window.CoreAIRealtime.attach({
                        connection: this.connection,
                        ensureConnected: function () {
                            return self.ensureConnectionStarted().then(function (connected) {
                                if (!connected) { throw new Error('The chat connection is not available.'); }

                                return connected;
                            });
                        },
                        sendStart: function (subject, voice, language, silenceMs, vadThreshold, allowInterruption) {
                            self.connection.send('StartRealtimeConversation', self.getProfileId(), self.getSessionId() || '', subject, voice, language, silenceMs, vadThreshold, allowInterruption);
                        },
                        webRtcEnabled: this.realtimeWebRtcEnabled,
                        sendStartWebRtc: function (offerSdp, voice, language, silenceMs, vadThreshold, allowInterruption) {
                            self.connection.send('StartRealtimeWebRtc', self.getProfileId(), self.getSessionId() || '', offerSdp, voice, language, silenceMs, vadThreshold, allowInterruption);
                        },
                        webRtcIceServers: this.realtimeWebRtcIceServers || undefined,
                        voiceName: this.realtimeVoiceName || '',
                        getVoiceName: function () { return self.realtimeVoiceName || ''; },
                        realtimeEnabled: true,
                        // The conversation button doubles as the realtime button on this host; the module owns its
                        // click, label and state from here on.
                        //
                        // input and sendButton are deliberately not handed over. The module hides every control it
                        // is given when realtime takes over, and typing has to stay available during a voice
                        // conversation -- that is the whole feature.
                        //
                        // conversationButton is not handed over either. It is the same element as the realtime
                        // button here, and the module hides the conversation button before showing the realtime
                        // one -- naming it twice would ask it to hide the control it then has to show.
                        selectors: {
                            realtimeButton: config.conversationButtonElementSelector,
                            micButton: config.micButtonElementSelector
                        },
                        // The module owns whether a session is live, so the message box follows its flag rather
                        // than this app's copy of it. Losing one of these events used to leave the box hidden
                        // under a button that had already gone back to "Start speaking".
                        onSessionStateChanged: function (active) {
                            self.setVoiceSessionLive(active);
                        },
                        onActivate: function () {
                            self.isConversationMode = true;
                            self._conversationAssistantMessage = null;
                            self._conversationPartialMessage = null;
                            self.removeNotification('conversation-ended');
                        },
                        onDeactivate: function () {
                            self.isConversationMode = false;
                            self.finishRealtimeConversationCleanup();
                        },
                        onUserTurnPending: function (turnId) { self.addRealtimePendingTurn(turnId); },
                        onUserTurnDropped: function (turnId) { self.dropRealtimePendingTurn(turnId); }
                    });
                },
                // Shared teardown tail: clears any in-flight streaming state and shows the conversation-ended
                // notification.
                finishRealtimeConversationCleanup() {
                    if (this._conversationAssistantMessage) {
                        var m = this.messages[this._conversationAssistantMessage.index];
                        if (m) { m.isStreaming = false; }
                        this._conversationAssistantMessage = null;
                    }
                    for (var i = 0; i < this.messages.length; i++) {
                        if (this.messages[i].isStreaming) { this.messages[i].isStreaming = false; }
                    }

                    this.receiveNotification({
                        type: 'conversation-ended',
                        content: 'Conversation ended.',
                        icon: 'fa-solid fa-circle-check',
                        dismissible: true,
                        autoDismissMs: 5000
                    });
                },
                // The utterance has been captured but not transcribed yet. Showing a placeholder now puts the
                // prompt above the reply it produces: transcription lags the spoken answer, so a bubble added only
                // when the text arrives lands underneath its own reply.
                addRealtimePendingTurn(turnId) {
                    if (!turnId) { return; }
                    this._realtimePendingTurns = this._realtimePendingTurns || {};
                    var index = this.messages.length;
                    this.addMessage({ role: 'user', content: '', isPartial: true });
                    this._realtimePendingTurns[turnId] = this.messages[index];
                },
                fillRealtimePendingTurn(pending, text) {
                    if (!pending) { return; }
                    if (!text) {
                        var emptyAt = this.messages.indexOf(pending);
                        if (emptyAt >= 0) { this.messages.splice(emptyAt, 1); }

                        return;
                    }
                    var escaped = text.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
                    pending.content = text;
                    pending.htmlContent = '<p>' + escaped + '</p>';
                    pending.isPartial = false;
                },
                dropRealtimePendingTurn(turnId) {
                    if (!turnId || !this._realtimePendingTurns) { return; }
                    var dropped = this._realtimePendingTurns[turnId];
                    if (!dropped) { return; }
                    delete this._realtimePendingTurns[turnId];
                    var at = this.messages.indexOf(dropped);
                    if (at >= 0) { this.messages.splice(at, 1); }
                },
                startConversationMode() {
                    if (!this.conversationModeEnabled || this.isConversationMode || !this.connection) {
                        return;
                    }

                    this.isConversationMode = true;
                    this.updateConversationButton();
                    this._conversationPartialTranscript = '';
                    this._conversationAssistantMessage = null;
                    this._conversationPartialMessage = null;

                    // Remove any previous conversation ended notification.
                    this.removeNotification('conversation-ended');
                    navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true, autoGainControl: true } })
                        .then(stream => {
                            this._conversationSubject = new signalR.Subject();
                            this._conversationStream = stream;

                            // RMS (0..1) above which speech during TTS playback counts as an interrupt.
                            var interruptRmsThreshold = 0.12;

                            // Capture raw 16 kHz PCM (16-bit mono) via Web Audio instead of MediaRecorder — see
                            // startRecording for why WebM/Opus is avoided. The per-block RMS drives interrupt
                            // detection during TTS playback, replacing the previous AnalyserNode.
                            this._conversationCapture = this._createPcmCapture(stream, (base64, rms) => {
                                if (this.isPlayingAudio && rms >= interruptRmsThreshold) {
                                    // User is speaking over TTS — interrupt playback.
                                    this.stopAudio();
                                }
                                try {
                                    this._conversationSubject.next(base64);
                                } catch (err) {
                                    // Subject may have been completed already.
                                }
                            });

                            var profileId = this.getProfileId();
                            var sessionId = this.getSessionId() || '';
                            var language = navigator.language || document.documentElement.lang || 'en-US';
                            var rate = (this._conversationCapture && this._conversationCapture.sampleRate) || 16000;

                            this.connection.send("StartConversation", profileId, sessionId, this._conversationSubject, "audio/pcm;rate=" + rate, language);
                            this.isRecording = true;
                        })
                        .catch(err => {
                            console.error('Microphone access denied:', err);
                            this.isConversationMode = false;
                            this.updateConversationButton();
                        });
                },
                stopConversationMode() {
                    if (!this.isConversationMode) {
                        return;
                    }

                    this.isConversationMode = false;
                    this.updateConversationButton();

                    // Signal the server to cancel all in-progress STT/TTS streams immediately.
                    if (this.connection) {
                        this.connection.invoke("StopConversation").catch(function () { });
                    }

                    if (this.isRecording) {
                        this._stopPcmCapture(this._conversationCapture);
                        this._conversationCapture = null;
                        if (this._conversationSubject) {
                            try { this._conversationSubject.complete(); } catch (err) { /* already completed */ }
                        }
                        this.isRecording = false;
                    }

                    this.stopAudio();
                    this._conversationPartialTranscript = '';
                    this._conversationPartialMessage = null;

                    // Mark any in-flight assistant message as done to stop the spinner.
                    if (this._conversationAssistantMessage) {
                        var msg = this.messages[this._conversationAssistantMessage.index];
                        if (msg) {
                            msg.isStreaming = false;
                        }
                        this._conversationAssistantMessage = null;
                    }

                    // Safety net: clear all lingering streaming indicators.
                    for (var i = 0; i < this.messages.length; i++) {
                        if (this.messages[i].isStreaming) {
                            this.messages[i].isStreaming = false;
                        }
                    }

                    // Show a "conversation ended" notification system message.
                    this.receiveNotification({
                        type: 'conversation-ended',
                        content: 'Conversation ended.',
                        icon: 'fa-solid fa-circle-check',
                        dismissible: true,
                        autoDismissMs: 5000
                    });
                },
                updateConversationButton() {
                    if (!this.conversationButton) {
                        return;
                    }

                    if (this.isConversationMode) {
                        this.conversationButton.classList.add('active', 'btn-primary');
                        this.conversationButton.classList.remove('btn-dark', 'btn-outline-dark', 'btn-outline-secondary');
                        this.conversationButton.title = this.conversationButton.getAttribute('data-end-title') || 'End Conversation';
                        var endHtml = this.conversationButton.getAttribute('data-end-html');
                        if (endHtml) {
                            this.conversationButton.replaceChildren(DOMPurify.sanitize(endHtml, { RETURN_DOM_FRAGMENT: true }));
                        }
                    } else {
                        this.conversationButton.classList.remove('active', 'btn-primary');
                        this.conversationButton.classList.remove('btn-dark', 'btn-outline-secondary');
                        this.conversationButton.classList.add('btn-outline-dark');
                        this.conversationButton.blur();
                        this.conversationButton.title = this.conversationButton.getAttribute('data-start-title') || 'Start Conversation';
                        var startHtml = this.conversationButton.getAttribute('data-start-html');
                        if (startHtml) {
                            this.conversationButton.replaceChildren(DOMPurify.sanitize(startHtml, { RETURN_DOM_FRAGMENT: true }));
                        }
                    }
                },
                conversationModeSendPrompt() {
                    // Legacy: only used by AudioInput mode's ReceiveTranscript.
                },
                conversationModeOnAudioEnded() {
                    // Legacy: in conversation mode, audio playback continuation
                    // is handled by the persistent stream. This method is only
                    // called from playCollectedAudio for non-conversation TTS.
                },
                generatePrompt(element) {
                    if (!element) {
                        console.error('The element paramter is required.');

                        return;
                    }

                    let templateProfileId = element.getAttribute('data-profile-id');
                    let sessionId = this.getSessionId();
                    let sessionProfileId = this.getProfileId();

                    if (!templateProfileId || !sessionId) {

                        console.error('The given element is missing data-profile-id or the session has not yet started.');
                        return;
                    }

                    // streamMessage() already shows the typing indicator.
                    this.streamMessage(templateProfileId, null, sessionProfileId);
                },
                createSessionUrl(baseUrl, param, value) {

                    const fullUrl = baseUrl.toLowerCase().startsWith('http') ? baseUrl : window.location.origin + baseUrl;
                    const url = new URL(fullUrl);

                    url.searchParams.set(param, value);

                    return url.toString();
                },
                showTypingIndicator() {
                    this.addMessage({
                        role: 'indicator',
                        htmlContent: config.indicatorTemplate
                    });
                },
                hideTypingIndicator() {
                    const originalLength = this.messages.length;
                    this.messages = this.messages.filter(msg => msg.role !== 'indicator');
                    const removedCount = originalLength - this.messages.length;
                    return removedCount;
                },
                receiveNotification(notification) {
                    if (!notification || !notification.type) {
                        return;
                    }
                    this.clearNotificationDismiss(notification.type);
                    var existingIndex = this.notifications.findIndex(n => n.type === notification.type);
                    if (existingIndex >= 0) {
                        this.notifications.splice(existingIndex, 1, notification);
                    } else {
                        this.notifications.push(notification);
                    }
                    this.scheduleNotificationDismiss(notification);
                    this.$nextTick(() => {
                        this.scrollToBottom();
                    });
                },
                updateNotification(notification) {
                    if (!notification || !notification.type) {
                        return;
                    }
                    this.clearNotificationDismiss(notification.type);
                    var existingIndex = this.notifications.findIndex(n => n.type === notification.type);
                    if (existingIndex >= 0) {
                        this.notifications.splice(existingIndex, 1, notification);
                        this.scheduleNotificationDismiss(notification);
                    }
                },
                scheduleNotificationDismiss(notification) {
                    if (!notification || !notification.type || !notification.autoDismissMs || notification.autoDismissMs <= 0) {
                        return;
                    }
                    this.notificationDismissTimers[notification.type] = setTimeout(() => {
                        this.removeNotification(notification.type);
                    }, notification.autoDismissMs);
                },
                clearNotificationDismiss(notificationType) {
                    var timerId = this.notificationDismissTimers[notificationType];
                    if (!timerId) {
                        return;
                    }
                    clearTimeout(timerId);
                    delete this.notificationDismissTimers[notificationType];
                },
                removeNotification(notificationType) {
                    this.clearNotificationDismiss(notificationType);
                    this.notifications = this.notifications.filter(n => n.type !== notificationType);
                },
                dismissNotification(notificationType) {
                    this.removeNotification(notificationType);
                },
                handleNotificationAction(notificationType, actionName) {
                    if (!this.connection) {
                        return;
                    }
                    var sessionId = this.getSessionId();
                    this.connection.invoke("HandleNotificationAction", sessionId, notificationType, actionName).catch(function (err) {
                        console.error("Error handling notification action:", err);
                    });
                },
                scrollToBottom() {
                    if (!this.autoScroll) {
                        return;
                    }
                    setTimeout(() => {
                        this.chatContainer.scrollTop = this.chatContainer.scrollHeight - this.chatContainer.clientHeight;
                    }, 50);
                },
                handleUserInput(event) {
                    this.prompt = event.target.value;
                },
                getProfileId() {
                    return this.inputElement
                        ? this.inputElement.getAttribute('data-profile-id')
                        : null;
                },
                setSessionId(sessionId) {
                    if (!this.inputElement) {
                        return;
                    }

                    this.inputElement.setAttribute('data-session-id', sessionId || '');
                },
                resetSession() {
                    // Force-stop an in-progress voice/realtime conversation so it doesn't keep running under the new session.
                    this.forceStopActiveVoice();
                    this.stopRecording();
                    this.rejectPendingSessionRequest('Session was reset.');
                    this.setSessionId('');
                    this.messageQueue?.setConversation('');
                    this.isSessionStarted = false;
                    this.sessionRating = null;
                    this.resetHistory(true);
                    this.messages = [];
                    this.documents = [];

                    // When an initial prompt is configured, show it as the first
                    // assistant message instead of the generic placeholder.
                    if (config.initialPrompt) {
                        this.addMessage({
                            role: 'assistant',
                            content: config.initialPrompt
                        });
                    } else {
                        this.showPlaceholder();
                    }

                    if (widgetBehavior && typeof widgetBehavior.onSessionReset === 'function') {
                        widgetBehavior.onSessionReset(this, config);
                    }
                },
                startNewSession() {
                    if (!this.applyOrchestratorAvailability()) {
                        return;
                    }

                    const profileId = this.getProfileId();
                    if (!profileId || !this.connection) {
                        return;
                    }

                    // Force-stop any live voice/realtime session before starting a new chat.
                    this.forceStopActiveVoice();
                    this.requestNewSession(profileId).catch(err => console.error(err));
                },
                async ensureSessionForDocuments(profileId) {
                    var sessionId = this.getSessionId();
                    if (sessionId) {
                        return sessionId;
                    }

                    if (!profileId || !this.connection) {
                        return null;
                    }

                    return await this.requestNewSession(profileId);
                },
                requestNewSession(profileId) {
                    if (this.pendingSessionPromise) {
                        return this.pendingSessionPromise;
                    }

                    if (!profileId || !this.connection) {
                        return Promise.resolve(null);
                    }

                    this.pendingSessionPromise = new Promise((resolve, reject) => {
                        this.pendingSessionResolver = resolve;
                        this.pendingSessionRejector = reject;
                        this.pendingSessionTimeoutId = window.setTimeout(() => {
                            this.rejectPendingSessionRequest('Timed out while creating a chat session.');
                        }, 15000);
                    });

                    this.connection.invoke("StartSession", profileId, null).catch(err => {
                        this.rejectPendingSessionRequest(err);
                    });

                    return this.pendingSessionPromise;
                },
                resolvePendingSessionRequest(sessionId) {
                    if (this.pendingSessionResolver) {
                        this.pendingSessionResolver(sessionId);
                    }

                    this.clearPendingSessionRequest();
                },
                rejectPendingSessionRequest(error) {
                    if (this.pendingSessionRejector) {
                        this.pendingSessionRejector(error);
                    }

                    this.clearPendingSessionRequest();
                },
                clearPendingSessionRequest() {
                    if (this.pendingSessionTimeoutId) {
                        window.clearTimeout(this.pendingSessionTimeoutId);
                    }

                    this.pendingSessionPromise = null;
                    this.pendingSessionResolver = null;
                    this.pendingSessionRejector = null;
                    this.pendingSessionTimeoutId = null;
                },
                initializeApp() {
                    this.inputElement = document.querySelector(config.inputElementSelector);
                    this.buttonElement = document.querySelector(config.sendButtonElementSelector);
                    this.chatContainer = document.querySelector(config.chatContainerElementSelector);
                    this.placeholder = document.querySelector(config.placeholderElementSelector);

                    if (!this.inputElement || !this.buttonElement || !this.chatContainer || !this.placeholder) {
                        console.error('AI chat app could not initialize because one or more required elements were not found.', {
                            inputElementSelector: config.inputElementSelector,
                            sendButtonElementSelector: config.sendButtonElementSelector,
                            chatContainerElementSelector: config.chatContainerElementSelector,
                            placeholderElementSelector: config.placeholderElementSelector
                        });

                        return false;
                    }

                    // The page tools list the fields of the page, not the box the user types to the agent in.
                    this.inputElement.setAttribute('data-webmcp-ignore', '');

                    this.applyOrchestratorAvailability();
                    this.attachMessageQueue();
                    this.messageQueue?.setConversation(this.getSessionId());

                    // AG-UI: the approval and Clear highlight buttons are part of the rendered message, so their clicks are handled here.
                    this.chatContainer.addEventListener('click', (event) => {
                        const clearButton = event.target && event.target.closest ? event.target.closest('[data-agui-clear-highlights]') : null;

                        if (clearButton && this.chatContainer.contains(clearButton)) {
                            event.preventDefault();
                            clearPageHighlights();

                            return;
                        }

                        const keepGoingButton = event.target && event.target.closest ? event.target.closest('[data-agui-keep-going]') : null;

                        if (keepGoingButton && this.chatContainer.contains(keepGoingButton)) {
                            event.preventDefault();
                            this.keepGoing();

                            return;
                        }

                        const button = event.target && event.target.closest ? event.target.closest('[data-agui-interrupt]') : null;

                        if (!button || !this.chatContainer.contains(button)) {
                            return;
                        }

                        event.preventDefault();

                        const interruptId = button.getAttribute('data-agui-interrupt');

                        if (!this.isRenderedApprovalButton(button, interruptId)) {
                            return;
                        }

                        this.answerApproval(interruptId, button.getAttribute('data-agui-approved') === 'true');
                    });

                    // A card's toggle event does not bubble, so it is caught on its way down.
                    this.chatContainer.addEventListener('toggle', event => this.onToolCardToggled(event.target), true);
                    this.addHistoryElement();
                    this.chatContainer.addEventListener('scroll', () => this.onHistoryScrolled());

                    document.addEventListener('selectionchange', () => this.trackPageSelection());

                    const sessionId = this.getSessionId();
                    if (!hasWidgetConfig && sessionId) {
                        this.loadSession(sessionId);
                    } else if (!hasWidgetConfig) {
                        // A session that starts on this page has nothing to load.
                        this.isHistoryLoaded = true;
                    }

                    // Initialize document bar if enabled.
                    if (config.sessionDocumentsEnabled && config.documentBarSelector) {
                        this.documentBar = document.querySelector(config.documentBarSelector);
                        if (this.documentBar) {
                            this.renderDocumentBar();

                            // Create hidden file input for document uploads.
                            var fileInput = document.createElement('input');
                            fileInput.type = 'file';
                            fileInput.id = 'ai-chat-doc-input';
                            fileInput.className = 'd-none';
                            fileInput.multiple = true;
                            if (config.allowedExtensions) {
                                fileInput.accept = config.allowedExtensions;
                            }
                            fileInput.addEventListener('change', (e) => this.handleFileInputChange(e));
                            this.documentBar.parentElement.appendChild(fileInput);

                            // Set up drag-and-drop on the input area.
                            var inputArea = this.inputElement ? this.inputElement.closest('.ai-admin-widget-input, .text-bg-light') : null;
                            if (inputArea) {
                                inputArea.addEventListener('dragover', (e) => this.handleDragOver(e));
                                inputArea.addEventListener('dragleave', (e) => this.handleDragLeave(e));
                                inputArea.addEventListener('drop', (e) => this.handleDrop(e));
                            }
                        }
                    }

                    // Pause auto-scroll when the user manually scrolls up during streaming.
                    this.chatContainer.addEventListener('scroll', () => {
                        if (!this.stream) {
                            return;
                        }
                        const threshold = 30;
                        const atBottom = this.chatContainer.scrollHeight - this.chatContainer.clientHeight - this.chatContainer.scrollTop <= threshold;
                        this.autoScroll = atBottom;
                    });

                    this.inputElement.addEventListener('keydown', event => {

                        if (this.stream != null && !this.messageQueue) {
                            return;
                        }

                        if (event.key === "Enter" && !event.shiftKey) {
                            event.preventDefault();

                            if (this.messageQueue && this.isAnswerRunning()) {
                                this.queueInput();
                            } else {
                                this.buttonElement.click();
                            }
                        }
                    });

                    this.inputElement.addEventListener('input', (e) => {
                        this.handleUserInput(e);

                        // While the AI answers the button stops it, whatever the message box has.
                        if (e.target.value.trim() || (this.messageQueue && this.isAnswerRunning())) {
                            this.buttonElement.removeAttribute('disabled');
                        } else {
                            this.buttonElement.setAttribute('disabled', true);
                        }
                    });

                    this.buttonElement.addEventListener('click', () => {

                        if (this.stream != null) {
                            this.stopAnswer();
                            this.messageQueue?.pause();

                            return;
                        }

                        if (this.messageQueue?.hasLeftAnswer()) {
                            this.messageQueue.stopLeftAnswer();
                            this.messageQueue.pause();

                            return;
                        }

                        // The answer was asked for, but its stream is not open yet, so there is nothing to stop.
                        if (this.messageQueue && this.isAnswering()) {
                            return;
                        }

                        this.sendMessage();
                    });

                    // The queue has put back what the user was typing in a new chat before this page was reloaded.
                    if (this.inputElement.value) {
                        this.inputElement.dispatchEvent(new Event('input'));
                    }

                    const promptGenerators = document.getElementsByClassName('profile-generated-prompt');

                    for (var i = 0; i < promptGenerators.length; i++) {
                        promptGenerators[i].addEventListener('click', (e) => {
                            e.preventDefault();
                            this.generatePrompt(e.target);
                        });
                    }

                    const chatSessions = document.getElementsByClassName('chat-session-history-item');

                    for (i = 0; i < chatSessions.length; i++) {
                        chatSessions[i].addEventListener('click', (e) => {
                            e.preventDefault();

                            var sessionId = e.target.getAttribute('data-session-id');

                            if (!sessionId) {
                                console.error('an element with the class chat-session-history-item with no data-session-id set.');

                                return;
                            }

                            this.loadSession(sessionId);
                            this.showChatScreen();
                        });
                    }

                    const initialMessages = Array.isArray(config.messages) ? config.messages : [];

                    for (let i = 0; i < initialMessages.length; i++) {
                        this.addMessage(initialMessages[i]);
                    }

                    // When no messages were loaded and an initial prompt is configured,
                    // display it as the first assistant message without invoking the AI.
                    if (this.messages.length === 0 && config.initialPrompt) {
                        this.addMessage({
                            role: 'assistant',
                            content: config.initialPrompt
                        });
                    }

                    // Update feedback icons in the DOM after initial messages have rendered.
                    this.$nextTick(() => {
                        this.refreshAllFeedbackIcons();
                    });

                    // Delegate click for code block copy buttons.
                    if (this.chatContainer) {
                        this.chatContainer.addEventListener('click', (e) => {
                            var btn = e.target.closest('.ai-code-copy-btn');
                            if (!btn) {
                                return;
                            }

                            var block = btn.closest('.ai-code-block') || btn.closest('pre');
                            if (!block) {
                                return;
                            }

                            var codeEl = block.querySelector('code');
                            if (codeEl) {
                                navigator.clipboard.writeText(codeEl.textContent);
                                var copiedText = config.codeCopiedText || 'Copied!';
                                btn.innerHTML = '<i class="fa-solid fa-check"></i> ' + copiedText;
                                setTimeout(() => {
                                    btn.innerHTML = '<i class="fa-regular fa-copy"></i>';
                                }, 2000);
                            }
                        });
                    }

                    // Initialize speech-to-text microphone button.
                    if (this.speechToTextEnabled && config.micButtonElementSelector) {
                        this.micButton = document.querySelector(config.micButtonElementSelector);
                        if (this.micButton) {
                            this.micButton.style.display = '';
                            this.micButton.addEventListener('click', () => {
                                this.toggleRecording();
                            });
                        }
                    }

                    // Initialize conversation mode button (used for both STT/TTS conversation and realtime).
                    if ((this.conversationModeEnabled || this.realtimeEnabled) && config.conversationButtonElementSelector) {
                        this.conversationButton = document.querySelector(config.conversationButtonElementSelector);
                        if (this.conversationButton) {
                            if (this.realtimeEnabled) {
                                // The shared realtime module owns the button (click, label, state) and adds the
                                // voice settings popover next to it.
                                this.setupRealtimeController(config);

                                // The module reveals the gear as soon as the surface enters realtime mode, but it
                                // belongs to a live session. The watcher that would hide it only runs on a change,
                                // so the idle state has to be stated once here.
                                this.setVoiceSessionLive(false);
                            } else {
                                this.conversationButton.addEventListener('click', () => {
                                    this.toggleConversationMode();
                                });
                            }
                        }
                    }

                    return true;
                },
                loadSession(sessionId) {
                    if (config.messageCount > 0) {
                        this.loadRecentMessages(sessionId);

                        return;
                    }

                    this.connection.invoke("LoadSession", sessionId).catch(err => console.error(err));
                },
                reloadCurrentSession() {

                    var sessionId = this.getSessionId();
                    if (sessionId) {
                        if (this.canLoadWhenOpened(sessionId)) {
                            this.joinSession(sessionId);

                            return;
                        }

                        this.loadSession(sessionId);
                    } else {
                        // A session that starts on this page has nothing to load.
                        this.isHistoryLoaded = true;
                    }
                },
                initializeSession(sessionId, force) {
                    if (this.isSessionStarted && !force) {
                        if (sessionId && this.getSessionId() === sessionId) {
                            this.resolvePendingSessionRequest(sessionId);
                        }

                        return
                    }
                    this.fireEvent(new CustomEvent("initializingSessionCoreAIChat", { detail: { sessionId: sessionId } }))
                    this.setSessionId(sessionId);
                    this.messageQueue?.setConversation(sessionId);
                    this.isSessionStarted = true;
                    this.resolvePendingSessionRequest(sessionId);

                    if (widgetBehavior && typeof widgetBehavior.onSessionInitialized === 'function') {
                        widgetBehavior.onSessionInitialized(this, sessionId, config);
                    }

                    // For non-widget pages, update the browser URL so that a page
                    // refresh reloads the correct session instead of starting fresh.
                    if (!hasWidgetConfig && sessionId && config.sessionUrlTemplate && typeof history !== 'undefined' && history.replaceState) {
                        var sessionUrl = config.sessionUrlTemplate.replace('{sessionId}', encodeURIComponent(sessionId));
                        history.replaceState(null, '', sessionUrl);
                    }
                },
                getSessionId() {
                    let sessionId = this.inputElement
                        ? this.inputElement.getAttribute('data-session-id')
                        : null;

                    if (!sessionId && widgetBehavior && typeof widgetBehavior.resolveSessionId === 'function') {
                        sessionId = widgetBehavior.resolveSessionId(this, config);
                    }

                    return sessionId;
                },
                clearCopiedMessageState() {
                    if (this.copyResetTimeoutId) {
                        window.clearTimeout(this.copyResetTimeoutId);
                        this.copyResetTimeoutId = null;
                    }

                    if (this.activeCopyButton) {
                        this.setCopyButtonState(this.activeCopyButton, false);
                        this.activeCopyButton = null;
                    }

                    this.copiedMessageIndex = -1;
                },
                copyResponse(message, index, event) {
                    const text = message && typeof message === 'object'
                        ? message.copyContent ?? message.content ?? ''
                        : message ?? '';
                    const button = event?.currentTarget || event?.target?.closest?.('[data-copy-message-index]') || null;

                    navigator.clipboard.writeText(text)
                        .then(() => {
                            this.clearCopiedMessageState();
                            this.copiedMessageIndex = typeof index === 'number' ? index : -1;
                            this.activeCopyButton = button;

                            if (button) {
                                this.setCopyButtonState(button, true);
                            } else {
                                this.$nextTick(() => this.updateCopyButtons());
                            }

                            this.copyResetTimeoutId = window.setTimeout(() => {
                                this.clearCopiedMessageState();
                                this.$nextTick(() => this.updateCopyButtons());
                            }, Number(config.copyResetDelayMs) || 2000);
                        })
                        .catch(err => console.error('Failed to copy response:', err));
                },
                updateFeedbackIcons(container, userRating) {
                    if (!container) {
                        return;
                    }

                    var upBtn = container.querySelector('.rate-up-btn');
                    var downBtn = container.querySelector('.rate-down-btn');

                    // Keep feedback icons as simple span-based Font Awesome markup so
                    // later state updates do not depend on i2svg replacement.
                    if (upBtn) {
                        var upClass = userRating === true ? 'fa-solid fa-thumbs-up' : 'fa-regular fa-thumbs-up';
                        var upIcon = document.createElement('span');
                        upIcon.className = upClass;
                        upIcon.style.fontSize = '0.9rem';
                        upBtn.textContent = '';
                        upBtn.appendChild(upIcon);
                    }

                    if (downBtn) {
                        var downClass = userRating === false ? 'fa-solid fa-thumbs-down' : 'fa-regular fa-thumbs-down';
                        var downIcon = document.createElement('span');
                        downIcon.className = downClass;
                        downIcon.style.fontSize = '0.9rem';
                        downBtn.textContent = '';
                        downBtn.appendChild(downIcon);
                    }
                },
                refreshAllFeedbackIcons() {
                    var containers = this.$el.querySelectorAll('.ai-chat-message-assistant-feedback');

                    for (var i = 0; i < containers.length; i++) {
                        var msgId = containers[i].getAttribute('data-message-id');
                        var msg = this.messages.find(m => m.id === msgId);

                        if (msg) {
                            this.updateFeedbackIcons(containers[i], msg.userRating);
                        }
                    }
                },
                rateMessage(message, isPositive) {
                    var sessionId = this.getSessionId();

                    if (!sessionId || !message.id || !this.connection) {
                        return;
                    }

                    // Toggle: clicking the same rating again clears it.
                    var newRating = message.userRating === isPositive ? null : isPositive;
                    message.userRating = newRating;

                    // Find the feedback container by message ID for reliable DOM targeting.
                    var feedbackContainer = this.$el.querySelector(
                        '.ai-chat-message-assistant-feedback[data-message-id="' + message.id + '"]'
                    );

                    this.updateFeedbackIcons(feedbackContainer, newRating);

                    // Trigger spark animation after Font Awesome has re-processed icons.
                    if (newRating !== null && feedbackContainer) {
                        setTimeout(() => {
                            var btnClass = isPositive ? '.rate-up-btn' : '.rate-down-btn';
                            var btn = feedbackContainer.querySelector(btnClass);

                            if (btn) {
                                btn.classList.remove('spark-effect');
                                void btn.offsetWidth;
                                btn.classList.add('spark-effect');
                                btn.addEventListener('animationend', function onEnd() {
                                    btn.removeEventListener('animationend', onEnd);
                                    btn.classList.remove('spark-effect');
                                });
                            }
                        }, 50);
                    }

                    this.connection.invoke("RateMessage", sessionId, message.id, isPositive).catch(function (err) {
                        console.error('Failed to rate message:', err);
                    });
                }
            },
            watch: {
                documents: {
                    handler() {
                        this.renderDocumentBar();
                        if (widgetBehavior && typeof widgetBehavior.onDocumentsChanged === 'function') {
                            widgetBehavior.onDocumentsChanged(this, this.documents, config);
                        }
                    },
                    deep: true
                },
                isUploading() { this.renderDocumentBar(); },
                isDocumentOperationPending() { this.renderDocumentBar(); },
                isPlayingAudio() {
                    // Reserved for future use — volume-based interrupt detection
                    // no longer mutes tracks; browser echo cancellation handles echo.
                },
                copiedMessageIndex() {
                    this.$nextTick(() => this.updateCopyButtons());
                },
                isConversationMode(active) {
                    // The dictation microphone is hidden while a voice conversation runs: the conversation
                    // already owns the microphone, and a second one would mean something different.
                    if (this.micButton) {
                        this.micButton.style.display = active ? 'none' : (this.speechToTextEnabled ? '' : 'none');
                    }

                    // The message box and the send button give way to the voice settings while the conversation
                    // runs, and come back when it ends. Both kinds of turn still land in the same thread; what
                    // they cannot do is overlap.
                    //
                    // Only the cascade is driven from here. Realtime follows the module's own session flag
                    // (onSessionStateChanged), so the two never disagree about whether a session is live.
                    if (!this.realtimeEnabled) {
                        this.setVoiceSessionLive(active);
                    }

                    // The queue waited for the voice session.
                    if (!active) {
                        this.messageQueue?.sendNextSoon();
                        this.showMissedAnswer();
                    }
                }
            },
            mounted() {
                (async () => {
                    await this.startConnection();

                    if (this.hasEnded) {
                        return;
                    }

                    const isInitialized = this.initializeApp();
                    if (isInitialized && hasWidgetConfig && widgetBehavior && typeof widgetBehavior.onMounted === 'function') {
                        widgetBehavior.onMounted(this, config);
                    }

                    this.$nextTick(() => {
                        this.updateCopyButtons();
                        refreshFontAwesomeIcons(this.$el);
                        this.fontAwesomeObserver = observeFontAwesomeIcons(this.$el);
                    });
                })();

                window.addEventListener('beforeunload', this.handleBeforeUnload);
                window.addEventListener('crestapps-webmcp-page-closing', this.handlePageClosing);
                window.addEventListener('pagehide', this.handlePageHide);
                window.addEventListener('pageshow', this.handlePageShow);
                window.addEventListener('crestapps-ai-chat-stop-tts', this.handleExternalTtsStop);
            },
            beforeUnmount() {
                // The page that takes over goes on with the queue, and nothing here may send from it anymore.
                this.messageQueue?.leave();
                this.messageQueue?.end();
                this.messageQueue = null;
                clearTimeout(this.pageStaysTimer);
                clearTimeout(this.pageClosesTimer);
                clearTimeout(this.announcerTimer);
                this.announcerElement?.remove();
                this.announcerElement = null;
                window.removeEventListener('beforeunload', this.handleBeforeUnload);
                window.removeEventListener('crestapps-webmcp-page-closing', this.handlePageClosing);
                window.removeEventListener('pagehide', this.handlePageHide);
                window.removeEventListener('pageshow', this.handlePageShow);
                window.removeEventListener('crestapps-ai-chat-stop-tts', this.handleExternalTtsStop);

                if (this.fontAwesomeObserver) {
                    this.fontAwesomeObserver.disconnect();
                    this.fontAwesomeObserver = null;
                }

                if (this.historyObserver) {
                    this.historyObserver.disconnect();
                    this.historyObserver = null;
                }

                this.clearCopiedMessageState();
                this.stopAudio(false);

                // The answer is not cancelled: that is how the user stops it. It goes on on the server once the connection ends.
                this.hasEnded = true;
                this.isNavigatingAway = true;
                this.stream = null;

                if (this.realtimeController?.isActive()) {
                    this.realtimeController.stop();
                }

                this.stopConversationMode();
                this.stopRecording();
                this.connection?.stop();

                if (widgetBehavior && typeof widgetBehavior.onBeforeUnmount === 'function') {
                    widgetBehavior.onBeforeUnmount(this, config);
                }
            },
            template: config.messageTemplate
        };

        const vueApp = Vue.createApp(appDefinition);

        // Nothing inside this element is the page's own markup from here on: it is the chat's output, so the auto-start
        // never reads a chat configuration from it (see CoreAIChatSurface).
        window.CoreAIChatSurface.registerRoot(document.querySelector(config.appElementSelector), () => vueApp.unmount());

        const app = vueApp.mount(config.appElementSelector);

        if (widgetBehavior && typeof widgetBehavior.attach === 'function') {
            widgetBehavior.attach(app, config);
        }

        return app;
    };

    const autoInitializeSelector = '[data-coreai-chat-config],[data-coreai-chat-app-element-selector]';

    function getAttributeValue(element, attributeName) {
        const value = element.getAttribute(attributeName);
        return value === null || value === '' ? null : value;
    }

    function parseBooleanAttributeValue(value) {
        if (value === null || value === undefined) {
            return null;
        }

        if (typeof value === 'boolean') {
            return value;
        }

        const normalized = String(value).trim().toLowerCase();
        if (normalized === 'true') {
            return true;
        }

        if (normalized === 'false') {
            return false;
        }

        return null;
    }

    function parseJsonAttribute(element, attributeName, description) {
        const rawValue = getAttributeValue(element, attributeName);
        if (!rawValue) {
            return null;
        }

        try {
            return JSON.parse(rawValue);
        } catch (error) {
            console.error('Failed to parse ' + description + ' JSON.', error);
            return null;
        }
    }

    function buildConfigFromDataAttributes(element, options) {
        const settings = options || {};

        if (element.hasAttribute('data-coreai-chat-widget-container-selector') && settings.allowWidgetHost !== true) {
            return null;
        }

        const appElementSelector = getAttributeValue(element, 'data-coreai-chat-app-element-selector');
        if (!appElementSelector) {
            return null;
        }

        const messageCount = Number.parseInt(getAttributeValue(element, 'data-coreai-chat-message-count'), 10);

        const config = {
            signalRHubUrl: getAttributeValue(element, 'data-coreai-chat-signalr-hub-url'),
            messageCount: messageCount > 0 ? messageCount : undefined,
            appElementSelector: appElementSelector,
            chatContainerElementSelector: getAttributeValue(element, 'data-coreai-chat-container-element-selector'),
            inputElementSelector: getAttributeValue(element, 'data-coreai-chat-input-element-selector'),
            sendButtonElementSelector: getAttributeValue(element, 'data-coreai-chat-send-button-element-selector'),
            placeholderElementSelector: getAttributeValue(element, 'data-coreai-chat-placeholder-element-selector'),
            messages: parseJsonAttribute(element, 'data-coreai-chat-messages', 'CoreAI chat messages') ?? undefined,
            chatMode: getAttributeValue(element, 'data-coreai-chat-mode'),
            micButtonElementSelector: getAttributeValue(element, 'data-coreai-chat-mic-button-element-selector'),
            conversationButtonElementSelector: getAttributeValue(element, 'data-coreai-chat-conversation-button-element-selector'),
            realtimeHintElementSelector: getAttributeValue(element, 'data-coreai-chat-realtime-hint-element-selector'),
            ttsVoiceName: getAttributeValue(element, 'data-coreai-chat-tts-voice-name'),
            realtimeVoiceName: getAttributeValue(element, 'data-coreai-chat-realtime-voice-name'),
            documentBarSelector: getAttributeValue(element, 'data-coreai-chat-document-bar-selector'),
            uploadDocumentUrl: getAttributeValue(element, 'data-coreai-chat-upload-document-url'),
            removeDocumentUrl: getAttributeValue(element, 'data-coreai-chat-remove-document-url'),
            allowedExtensions: getAttributeValue(element, 'data-coreai-chat-allowed-extensions'),
            supportedExtensionsText: getAttributeValue(element, 'data-coreai-chat-supported-extensions-text'),
            existingDocuments: parseJsonAttribute(element, 'data-coreai-chat-existing-documents', 'CoreAI chat existing documents') ?? undefined,
            initialPrompt: getAttributeValue(element, 'data-coreai-chat-initial-prompt'),
            sessionUrlTemplate: getAttributeValue(element, 'data-coreai-chat-session-url-template'),
            userLabel: getAttributeValue(element, 'data-coreai-chat-user-label'),
            assistantLabel: getAttributeValue(element, 'data-coreai-chat-assistant-label'),
            assistantAvatarUrl: getAttributeValue(element, 'data-coreai-chat-assistant-avatar-url'),
            copyTitle: getAttributeValue(element, 'data-coreai-chat-copy-title'),
            copiedTitle: getAttributeValue(element, 'data-coreai-chat-copied-title'),
        };

        const booleanAttributes = {
            metricsEnabled: 'data-coreai-chat-metrics-enabled',
            textToSpeechEnabled: 'data-coreai-chat-text-to-speech-enabled',
            sessionDocumentsEnabled: 'data-coreai-chat-session-documents-enabled',
            singleResponseMode: 'data-coreai-chat-single-response-mode',
            realtimeEnabled: 'data-coreai-chat-realtime-enabled',
            realtimeWebRtcEnabled: 'data-coreai-chat-realtime-webrtc-enabled',
        };

        Object.keys(booleanAttributes).forEach(key => {
            const parsed = parseBooleanAttributeValue(getAttributeValue(element, booleanAttributes[key]));
            if (parsed !== null) {
                config[key] = parsed;
            }
        });

        return compactObject(config);
    }

    function buildConfigFromElement(element, options) {
        const jsonConfig = parseJsonAttribute(element, 'data-coreai-chat-config', 'CoreAI chat config');
        const attributeConfig = buildConfigFromDataAttributes(element, options);

        if (!jsonConfig && !attributeConfig) {
            return null;
        }

        return Object.assign({}, jsonConfig || {}, attributeConfig || {});
    }

    function initializeFromElement(element) {
        if (!element || element.dataset.coreAiChatInitialized === 'true') {
            return element ? element.__coreAIChatApp || null : null;
        }

        const config = buildConfigFromElement(element);
        if (!config) {
            return null;
        }

        const app = initialize(config);
        if (!app) {
            return null;
        }

        element.dataset.coreAiChatInitialized = 'true';
        element.__coreAIChatApp = app;

        return app;
    }

    function scanForAutoInitialization(root) {
        if (!root || typeof root.querySelectorAll !== 'function') {
            return;
        }

        // A message is written by a model: an element in one that carries a chat configuration is the answer's, not the
        // page's, and starting a chat from it would compile the template the answer chose.
        const isPageMarkup = element => !window.CoreAIChatSurface.isInsideRenderedMessage(element);

        if (typeof root.matches === 'function' && root.matches(autoInitializeSelector) && isPageMarkup(root)) {
            initializeFromElement(root);
        }

        root.querySelectorAll(autoInitializeSelector).forEach(element => {
            if (isPageMarkup(element)) {
                initializeFromElement(element);
            }
        });
    }

    function startAutoInitialization() {
        scanForAutoInitialization(document);

        if (typeof MutationObserver === 'undefined') {
            return;
        }

        const observer = new MutationObserver(mutations => {
            mutations.forEach(mutation => {
                mutation.addedNodes.forEach(node => {
                    if (node && node.nodeType === 1) {
                        scanForAutoInitialization(node);
                    }
                });
            });
        });

        observer.observe(document.body, {
            childList: true,
            subtree: true,
        });
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', startAutoInitialization, { once: true });
    } else {
        startAutoInitialization();
    }

    return {
        initialize: initialize,
        initializeFromElement: initializeFromElement,
        buildConfigFromElement: buildConfigFromElement,
    };
}();

// Download chart as image via event delegation (DOMPurify strips inline onclick).
document.addEventListener('click', function (e) {
    const btn = e.target.closest('.download-chart-btn');
    if (!btn) {
        return;
    }
    const chartId = btn.getAttribute('data-chart-id');
    const canvas = chartId ? document.getElementById(chartId) : null;
    if (!canvas) {
        console.error('Chart canvas not found:', chartId);
        return;
    }
    const link = document.createElement('a');
    link.download = 'chart-' + chartId + '.png';
    link.href = canvas.toDataURL('image/png');
    link.click();
});

// Intercept download clicks for data-URI images and convert to blob downloads.
document.addEventListener('click', function (e) {
    const link = e.target.closest('.ai-download-image');
    if (!link) {
        return;
    }

    const container = link.closest('.generated-image-container');
    const img = container?.querySelector('img');
    if (!img) {
        return;
    }

    const src = img.src;
    if (!src || !src.startsWith('data:')) {
        return; // Normal URL – let the default <a> behaviour handle it.
    }

    e.preventDefault();

    fetch(src)
        .then(function (res) { return res.blob(); })
        .then(function (blob) {
            const url = URL.createObjectURL(blob);
            const a = document.createElement('a');
            a.href = url;
            a.download = link.getAttribute('download') || 'generated-image.png';
            document.body.appendChild(a);
            a.click();
            document.body.removeChild(a);
            setTimeout(function () { URL.revokeObjectURL(url); }, 100);
        })
        .catch(function (err) { console.error('Failed to download image:', err); });
});
