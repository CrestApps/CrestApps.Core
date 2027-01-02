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
 * The same block sits at the top of ai-chat.js: the two chat clients are separate bundles that share no
 * module of their own, and both render the same markdown. Change one, change the other.
 */
// CoreAIChatMarkers lives in chat-markers.js, which every chat surface loads before this file.

window.chatInteractionManager = function () {

    // The page's own controls, never a look-alike inside a rendered answer. An answer is written by a model, and the
    // settings below are read from the whole document, so a forged prompt template card, tool checkbox or setting input
    // in an answer would otherwise be saved as the user's choice. See CoreAIChatSurface in chat-markers.js.
    const isPageMarkup = element => !window.CoreAIChatSurface.isInsideRenderedMessage(element);
    const queryPageElements = selector => window.CoreAIChatSurface.queryPageElements(selector);
    const queryPageElement = selector => window.CoreAIChatSurface.queryPageElement(selector);

    // How long a page that said it goes away can take to do so.
    const PAGE_LOADS_WITHIN_MS = 30000;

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
        codeCopiedText: 'Copied!',
        copyTitle: 'Click here to copy response to clipboard.',
        copiedTitle: 'Response copied to clipboard.',
        copyResetDelayMs: 2000,
        // Shown under an answer the user stopped before it was complete.
        stoppedLabel: 'This answer was stopped before it was finished.',
        // Texts of the queue of messages sent while the AI is still answering, by the names in chat-queue.js.
        queueLabels: {},
        assistantLabel: 'Assistant',
        // The persona's avatar shown on assistant messages in place of the robot icon, when set.
        assistantAvatarUrl: null,

        messageTemplate: `
            <div class="ai-chat-messages">
                <div v-for="(message, index) in messages" :key="index" class="ai-chat-message-item">
                    <div>
                        <div v-if="message.role === 'user'" class="ai-chat-msg-role ai-chat-msg-role-user">You</div>
                        <div v-else-if="message.role !== 'indicator'" :class="getAssistantRoleClasses(message)">
                            <span :class="getAssistantIconClasses(message, index)"><img v-if="getAssistantAvatarUrl(message)" class="ai-chat-assistant-avatar" :src="getAssistantAvatarUrl(message)" alt="" /><i v-else :class="getAssistantIcon(message)"></i></span>
                            {{ getAssistantLabel(message) }}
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
                                <button v-if="textToSpeechEnabled && !isConversationMode && message.role === 'assistant' && !message.isStreaming" class="btn btn-sm btn-link text-secondary p-0 me-1 button-message-toolbox" :class="{ 'tts-playing': ttsPlayingMessageIndex === index }" :data-tts-message-index="index" @click="toggleMessageTts(message, index)" :title="ttsPlayingMessageIndex === index ? 'Pause audio' : 'Read aloud'">
                                    <i :class="ttsPlayingMessageIndex === index ? 'fa-solid fa-circle-pause' : 'fa-solid fa-circle-play'"></i>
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
                        <button v-if="notification.dismissible" class="btn btn-sm btn-link p-0 ms-2 ai-chat-notification-dismiss" @click="dismissNotification(notification.type)" title="Dismiss">
                            <i class="fa-solid fa-xmark"></i>
                        </button>
                    </div>
                    <div v-if="notification.actions && notification.actions.length" class="ai-chat-notification-actions">
                        <button v-for="action in notification.actions" :key="action.name" class="btn btn-sm" :class="action.cssClass || 'btn-outline-secondary'" @click="handleNotificationAction(notification.type, action.name)">
                            <i v-if="action.icon" :class="action.icon" class="me-1"></i>
                            {{ action.label }}
                        </button>
                    </div>
                </div>
            </div>
        `,
        indicatorTemplate: `
            <div class="ai-chat-msg-role ai-chat-msg-role-assistant">
                {{ assistantIcon }}
                {{ assistantLabel }}
            </div>
        `,
        // Localizable strings
        untitledText: 'Untitled',
        clearHistoryTitle: 'Clear History',
        clearHistoryMessage: 'Are you sure you want to clear the chat history? This action cannot be undone. Your documents, parameters, and tools will be preserved.',
        clearHistoryOkText: 'Yes',
        clearHistoryCancelText: 'Cancel'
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
        message.htmlContent = parseMarkdownContent(citationDisplay.content, message);

        return message;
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

    // Global chart config map shared with ai-chat.js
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
                const canvas = document.getElementById(c.chartId);
                if (!canvas) {
                    continue;
                }

                if (typeof Chart === 'undefined') {
                    console.warn('Chart.js is not loaded. To render interactive charts, include the Chart.js library on the page (e.g., <script src="https://cdn.jsdelivr.net/npm/chart.js@4/dist/chart.umd.min.js"></script>).');
                    continue;
                }

                // When the canvas is inside a hidden container (e.g., display:none),
                // it has zero dimensions. Keep the config for later rendering.
                if (canvas.offsetParent === null) {
                    window.__chartConfigs[c.chartId] = c.config;
                    continue;
                }

                try {
                    // Destroy existing chart instance if re-rendering
                    if (canvas._chartInstance) {
                        canvas._chartInstance.destroy();
                    }

                    const cfg = typeof c.config === 'string' ? JSON.parse(c.config) : c.config;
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
                } catch (e) {
                    console.error('Error creating chart:', e);
                }
            }
        });
    }

    // Parse markdown content via marked (which natively handles [chart:...] markers
    // through the registered extension) and collect pending chart configs for later
    // Chart.js rendering.
    // A markdown table becomes a bare <table>, which Bootstrap leaves completely unstyled: it renders
    // as cramped, borderless text that reads as plain output rather than a table. Adding the framework's
    // own classes styles it wherever Bootstrap is loaded, and the wrapper lets a wide table scroll on
    // its own instead of stretching the conversation. Markdown tables cannot nest, so the plain
    // replacement is safe. This page renders markdown through its own pipeline, so the same treatment
    // is applied here as in the shared chat script.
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
        const config = Object.assign({}, defaultConfig, compactObject(instanceConfig));
        config.indicatorTemplate = resolveIndicatorTemplate(config.indicatorTemplate, config.assistantLabel, config.assistantAvatarUrl);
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

        const vueApp = Vue.createApp({
            data() {
                return {
                    inputElement: null,
                    buttonElement: null,
                    chatContainer: null,
                    placeholder: null,
                    isInteractionStarted: false,
                    isPlaceholderVisible: true,
                    isStreaming: false,
                    isNavigatingAway: false,
                    hasEnded: false,
                    // An answer that ended whose page was gone, and that could not be shown yet.
                    hasMissedAnswer: false,
                    autoScroll: true,
                    stream: null,
                    // The message was taken, and its stream is about to open.
                    isSending: false,
                    messages: [],
                    prompt: '',
                    initialFieldValues: new Map(),
                    settingsDirty: false,
                    saveSettingsTimeout: null,
                    saveIndicatorTimeout: null,
                    isRecording: false,
                    mediaRecorder: null,
                    preRecordingPrompt: '',
                    micButton: null,
                    speechToTextEnabled: config.chatMode === 'AudioInput' || config.chatMode === 'Conversation',
                    textToSpeechEnabled: config.chatMode === 'Conversation' || !!config.textToSpeechEnabled,
                    ttsVoiceName: config.ttsVoiceName || null,
                    audioChunks: [],
                    audioPlayQueue: [],
                    isPlayingAudio: false,
                    currentAudioElement: null,
                    currentAudioUrl: null,
                    ttsPlayingMessageIndex: -1,
                    ttsAudioCache: {},
                    ttsInstanceId: 'chat-interaction-' + Math.random().toString(36).slice(2),
                    conversationModeEnabled: config.chatMode === 'Conversation',
                    conversationButton: null,
                    isConversationMode: false,
                    // Realtime (speech-to-speech) controller from the shared CoreAIRealtime module.
                    realtimeController: null,
                    realtimeButton: null,
                    // Whether a realtime deployment actually resolved. The controller is attached whenever the
                    // module is loaded, so its presence says nothing about which transport carries the
                    // conversation -- only this flag does.
                    realtimeEnabled: config.realtimeEnabled === true,
                    notifications: [],
                    notificationDismissTimers: {},
                    copyTitle: config.copyTitle,
                    copiedTitle: config.copiedTitle,
                    stoppedLabel: config.stoppedLabel,
                    assistantAvatarUrl: sanitizeUrl(config.assistantAvatarUrl) || null,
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

                    // A page that is still here after that was not left: the link was a file, or the user chose to stay.
                    clearTimeout(this.pageStaysTimer);
                    this.pageStaysTimer = setTimeout(() => {
                        this.isNavigatingAway = false;
                        this.messageQueue?.sendNextSoon();
                    }, PAGE_LOADS_WITHIN_MS);
                },
                handlePageHide() {
                    this.messageQueue?.leave();
                },
                handlePageShow(event) {
                    if (event.persisted) {
                        this.messageQueue?.returned();
                    }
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

                    this.connection.on("LoadInteraction", (data) => {
                        // A message the user sent since they asked for it is streaming, and must not be wiped.
                        if (this.isAnswering() && data.itemId === this.getItemId()) {
                            this.hasMissedAnswer = true;

                            return;
                        }

                        this.hasMissedAnswer = false;
                        this.initializeInteraction(data.itemId, true);
                        this.messages = [];
                        // Update the title field if it exists, unless the user changed it and it is not saved yet.
                        const titleInput = queryPageElement('[data-chat-interaction-title], .setting-input[data-setting="title"], input[name="ChatInteraction.Title"], input[name="Title"]');
                        if (titleInput && data.title && !this.settingsDirty) {
                            titleInput.value = data.title;
                        }

                        (data.messages ?? []).forEach(msg => {
                            this.addMessage(msg);

                            this.$nextTick(() => {
                                renderMessageMedia(msg);
                            });
                        });

                        this.messageQueue?.loaded();
                    });

                    // An answer ended whose page was gone, such as the one before this page was reloaded.
                    this.connection.on("AnswerEnded", (itemId) => {
                        if (itemId === this.getItemId()) {
                            this.loadMissedAnswer();
                        }
                    });

                    this.connection.on("SettingsSaved", (itemId, title) => {
                        // Update the history list item if it exists
                        // Use a more specific selector to only target history list items, not other elements like the Clear History button
                        const historyItem = queryPageElement(`.chat-interaction-history-item[data-interaction-id="${CSS.escape(String(itemId))}"]`);
                        if (historyItem) {
                            historyItem.textContent = title || config.untitledText;
                        }

                        const titleInput = queryPageElement('[data-chat-interaction-title], .setting-input[data-setting="title"], input[name="ChatInteraction.Title"], input[name="Title"]');
                        if (titleInput && title) {
                            titleInput.value = title;
                        }

                        this.showSaveIndicator('Saved', 'text-success');
                    });

                    this.connection.on("ReceiveError", (error) => {
                        console.error("SignalR Error: ", error);
                        this.showSaveIndicator('Save failed', 'text-danger');

                        // The stream ends without an error of its own after this.
                        if (this.stream && this.streamedAnswer) {
                            this.streamedAnswer.hasFailed = true;
                        }

                        if (this.isRecording) {
                            this.stopRecording();
                        }
                    });

                    this.connection.on("ReceiveTranscript", (itemId, text, isFinal) => {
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

                    this.connection.on("ReceiveConversationUserMessage", (itemId, turnId, text) => {
                        // Realtime: a placeholder for this turn was already inserted in the right position when
                        // the utterance was captured (see onUserTurnPending), so just fill in its text.
                        if (turnId && this._realtimePendingTurns && this._realtimePendingTurns[turnId]) {
                            var pending = this._realtimePendingTurns[turnId];
                            delete this._realtimePendingTurns[turnId];
                            this.stopAudio();
                            if (text) {
                                pending.content = text;
                                pending.rawContent = text;
                                pending.isPartial = false;
                                updateMessagePresentation(pending, pending.references);
                            } else {
                                var emptyIndex = this.messages.indexOf(pending);
                                if (emptyIndex >= 0) { this.messages.splice(emptyIndex, 1); }
                            }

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
                                // and keep that message streaming — ending it here split one reply into two bubbles.
                                var at = this._conversationAssistantMessage.index;
                                var userMsg = { role: 'user', content: text, rawContent: text, references: {} };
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

                    this.connection.on("ReceiveConversationAssistantToken", (itemId, messageId, token, responseId, references, appearance) => {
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

                    this.connection.on("ReceiveConversationAssistantComplete", (itemId, messageId, references) => {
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

                    this.connection.on("ReceiveAudioChunk", (itemId, base64Audio, contentType) => {
                        if (base64Audio) {
                            const binaryString = atob(base64Audio);
                            const bytes = new Uint8Array(binaryString.length);
                            for (let i = 0; i < binaryString.length; i++) {
                                bytes[i] = binaryString.charCodeAt(i);
                            }
                            // Realtime PCM streams straight to the low-latency player; other formats (TTS) are buffered.
                            if (contentType === 'audio/pcm' && this.realtimeController) {
                                this.realtimeController.receivePcm(bytes);
                            } else {
                                this.audioChunks.push(bytes);
                            }
                        }
                    });

                    this.connection.on("ReceiveAudioComplete", () => {
                        this.playCollectedAudio();
                    });

                    this.connection.on("HistoryCleared", () => {
                        // Clear messages and show placeholder
                        this.messages = [];
                        this.showPlaceholder();

                        // Hide the clear history button since there's no history now
                        const clearHistoryBtn = document.getElementById('clearHistoryBtn');
                        if (clearHistoryBtn) {
                            clearHistoryBtn.classList.add('d-none');
                        }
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
                    });

                    this.connection.onreconnected(() => {
                        console.info("SignalR: reconnected.");
                        this.reloadCurrentInteraction();
                    });

                    this.connection.onclose((error) => {
                        if (this.isNavigatingAway) {
                            return;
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
                },
                addMessageInternal(message) {
                    if (message.role === 'assistant') {
                        message.appearance = this.normalizeAssistantAppearance(message.appearance);
                    }

                    if (message.content && !message.htmlContent) {
                        message.htmlContent = parseMarkdownContent(message.content, message);
                    }
                    this.fireEvent(new CustomEvent("addingChatInteractionMessage", { detail: { message: message } }));
                    this.messages.push(message);

                    this.$nextTick(() => {
                        this.fireEvent(new CustomEvent("addedChatInteractionMessage", { detail: { message: message } }));
                    });
                },
                addMessage(message) {
                    if (message.content) {
                        message.rawContent = message.rawContent ?? message.content;
                        updateMessagePresentation(message, message.references);
                    }

                    this.addMessageInternal(message);
                    this.hidePlaceholder();

                    this.$nextTick(() => {
                        // Render any pending charts once the DOM is updated
                        renderMessageMedia(message);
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
                fireEvent(event) {
                    document.dispatchEvent(event);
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
                    return appearance && appearance.label ? appearance.label : defaultConfig.assistantLabel;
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
                    // A message with its own appearance keeps that look rather than the configured assistant's avatar.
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
                isIndicator(message) {
                    return message.role === 'indicator';
                },
                // Whether an answer is being written, or was asked for.
                isAnswering() {
                    return !!this.stream || this.isSending;
                },
                // Whether an answer is being written on this page, or goes on although the page it was for is gone.
                isAnswerRunning() {
                    return this.isAnswering() || !!this.messageQueue?.hasLeftAnswer();
                },
                isVoiceSessionLive() {
                    return this.isConversationMode || !!(this.realtimeController && this.realtimeController.isActive());
                },
                // Adds what is in the message box to the queue, which sends it once the answer that is being written ends.
                queueInput() {
                    const text = this.prompt.trim();

                    if (!text) {
                        return;
                    }

                    // As when it is sent: the message is what the user dictated so far.
                    if (this.isRecording) {
                        this.stopRecording();
                    }

                    this._audioInputSent = true;
                    this.clearInput();
                    this.messageQueue.add(text);
                },
                clearInput() {
                    this.inputElement.value = '';
                    this.prompt = '';
                    this.messageQueue?.runChanged();
                },
                attachMessageQueue() {
                    // A host can leave the script out: the page takes one message at a time then.
                    if (!window.CoreAIChatQueue) {
                        return;
                    }

                    this.messageQueue = window.CoreAIChatQueue.attach({
                        inputElement: this.inputElement,
                        buttonElement: this.buttonElement,
                        scope: 'interaction',
                        labels: config.queueLabels,
                        isBusy: () => this.isAnswering(),
                        canInterrupt: () => !!this.stream,
                        // A voice session is not interrupted.
                        canSendNext: () => !this.isVoiceSessionLive() && !this.isNavigatingAway,
                        resumesOnLoad: () => false,
                        interrupt: () => this.stopAnswer(),
                        send: text => this.sendMessage(text),
                        queueInput: () => this.queueInput(),
                        // The answer does not show its tool work here, so the server says whether it takes a message.
                        canSteer: () => !!this.stream,
                        steer: (id, text) => this.connection.invoke('SteerRun', this.getItemId(), id, text),
                        withdraw: id => this.withdrawSteer(id),
                        showApplied: text => this.addMessage({ role: 'user', content: text }),
                        // An answer goes on on the server when its page is gone, such as when it was reloaded.
                        watchAnswer: id => this.connection.invoke('WatchAnswer', id),
                        stopLeftAnswer: id => this.connection.invoke('StopAnswer', id),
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
                // Loads the interaction again for an answer that ended without its page, unless that would cut off an answer of
                // this page or mix with a voice session. It is loaded after them then.
                loadMissedAnswer() {
                    this.hasMissedAnswer = this.isAnswering() || this.isVoiceSessionLive();

                    if (!this.hasMissedAnswer) {
                        this.reloadCurrentInteraction();
                    }

                    return !this.hasMissedAnswer;
                },
                showMissedAnswer() {
                    if (this.hasMissedAnswer) {
                        this.loadMissedAnswer();
                    }
                },
                getLastSavedMessage() {
                    // What is only shown, such as an error, has no id.
                    return this.messages.filter(message => !!message.id).pop() ?? null;
                },
                async withdrawSteer(id) {
                    // The chat asks as its page loads, before it is connected.
                    if (this.connection?.state !== signalR.HubConnectionState.Connected) {
                        throw new Error('The chat is not connected.');
                    }

                    return await this.connection.invoke('WithdrawSteer', this.getItemId(), id);
                },
                // Sends what is in the message box, or a message of the queue, which leaves the message box as it is.
                async sendMessage(queuedText) {
                    const isQueued = typeof queuedText === 'string';
                    let trimmedPrompt = (isQueued ? queuedText : this.prompt).trim();

                    if (!trimmedPrompt || this.isSending) {
                        return;
                    }

                    // A live voice session and a typed turn are two writers into one interaction, and they
                    // would interleave. End the session first; the turns it already produced are persisted, so
                    // the typed message simply continues the same thread.
                    this.endActiveVoiceSession();

                    if (!isQueued) {
                        // Stop any active recording before sending.
                        if (this.isRecording) {
                            this.stopRecording();
                        }

                        // Prevent stale ReceiveTranscript events from repopulating the prompt.
                        this._audioInputSent = true;
                        this.messageQueue?.resume();
                        this.clearInput();
                    }

                    this.isSending = true;

                    try {
                        // Flush any pending settings save before sending a message
                        // to prevent concurrent hub calls that can cause database deadlocks.
                        await this.flushPendingSave();
                    } finally {
                        this.isSending = false;
                    }

                    this.addMessage({
                        role: 'user',
                        content: trimmedPrompt
                    });

                    // Show the clear history button since we now have prompts
                    const clearHistoryBtn = document.getElementById('clearHistoryBtn');
                    if (clearHistoryBtn) {
                        clearHistoryBtn.classList.remove('d-none');
                    }

                    this.streamMessage(trimmedPrompt);
                },
                // Stops the answer that is being written. The server saves what it had, marked as stopped.
                stopAnswer() {
                    this.stream.dispose();
                    this.stream = null;

                    this.streamingFinished();
                    this.hideTypingIndicator();

                    // Clean up: remove empty assistant message or stop streaming animation.
                    const last = this.messages[this.messages.length - 1];

                    if (!last || last.role !== 'assistant') {
                        return;
                    }

                    if (last.content) {
                        last.isStreaming = false;
                        last.isStopped = true;
                    } else {
                        this.messages.pop();
                    }
                },
                streamMessage(trimmedPrompt) {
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

                    const answer = this.streamedAnswer = { hasFailed: false };
                    var messageIndex = this.messages.length;
                    var currentItemId = this.getItemId();

                    // Shows the messages that joined the answer where they did. The rest of the answer is a new message.
                    const showAppliedSteers = (steers) => {
                        const answered = this.messages[messageIndex];

                        if (answered) {
                            this.processReferences(references, messageIndex);
                            answered.isStreaming = false;
                        }

                        this.hideTypingIndicator();

                        for (const steer of steers) {
                            this.messageQueue?.steerApplied(steer.steerId);
                            this.addMessage({ id: steer.messageId, role: 'user', content: steer.content });
                        }

                        content = '';
                        lastResponseId = null;
                        this.showTypingIndicator();
                        messageIndex = this.messages.length;
                    };

                    this.stream = this.connection.stream("SendMessage", currentItemId, trimmedPrompt)
                        .subscribe({
                            next: (chunk) => {
                                for (const steerId of chunk.notAppliedSteerIds || []) {
                                    this.messageQueue?.steerNotApplied(steerId);
                                }

                                if (chunk.appliedSteers && chunk.appliedSteers.length) {
                                    showAppliedSteers(chunk.appliedSteers);

                                    return;
                                }

                                if (chunk.notAppliedSteerIds && chunk.notAppliedSteerIds.length) {
                                    return;
                                }

                                let message = this.messages[messageIndex];

                                if (!message) {
                                    if (chunk.sessionId && !currentItemId) {
                                        this.setItemId(chunk.sessionId);
                                    }

                                    this.hideTypingIndicator();
                                    messageIndex = this.messages.length;
                                    let newMessage = {
                                        role: "assistant",
                                        content: "",
                                        htmlContent: "",
                                        isStreaming: true,
                                    };

                                    this.messages.push(newMessage);
                                    message = newMessage;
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

                                message.rawContent = content;
                                updateMessagePresentation(message, references);

                                this.messages[messageIndex] = message;

                                this.$nextTick(() => {
                                    renderMessageMedia(message);
                                    this.scrollToBottom();
                                });
                            },
                            complete: () => {
                                this.processReferences(references, messageIndex);
                                this.streamingFinished();

                                let msg = this.messages[messageIndex];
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
                                this.processReferences(references, messageIndex);
                                this.streamingFinished();

                                let msg = this.messages[messageIndex];
                                if (msg) {
                                    msg.isStreaming = false;
                                }

                                this.hideTypingIndicator();

                                if (!this.isNavigatingAway) {
                                    this.addMessage(this.getServiceDownMessage());
                                }

                                this.stream?.dispose();
                                this.stream = null;
                                this.messageQueue?.runEnded(true, true);
                                this.showMissedAnswer();

                                console.error("Stream error:", err);
                            }
                        });

                    this.messageQueue?.runChanged();
                },
                getServiceDownMessage() {
                    return {
                        role: "assistant",
                        content: "Our service is currently unavailable. Please try again later. We apologize for the inconvenience.",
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

                    // The button stops the answer, whatever the message box has.
                    this.buttonElement.removeAttribute('disabled');
                },
                streamingFinished() {
                    var startIcon = this.buttonElement.getAttribute('data-start-icon');

                    if (startIcon) {
                        this.buttonElement.replaceChildren(DOMPurify.sanitize(startIcon, { RETURN_DOM_FRAGMENT: true }));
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

                    // Save any settings that were deferred during streaming.
                    if (this.settingsDirty) {
                        this.debouncedSaveSettings();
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
                        var iconHtml = isPlaying
                            ? '<i class="fa-solid fa-circle-pause"></i>'
                            : '<i class="fa-solid fa-circle-play"></i>';

                        button.classList.toggle('tts-playing', isPlaying);
                        button.setAttribute('title', isPlaying ? 'Pause audio' : 'Read aloud');
                        button.replaceChildren(DOMPurify.sanitize(iconHtml, { RETURN_DOM_FRAGMENT: true }));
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
                synthesizeSpeech(text, cacheIndex) {
                    if (!this.textToSpeechEnabled || !text || !this.connection) {
                        return;
                    }

                    this.audioChunks = [];
                    this.isPlayingAudio = true;
                    this._ttsCacheIndex = cacheIndex !== undefined ? cacheIndex : -1;

                    this.connection.invoke("SynthesizeSpeech", this.getItemId(), text, this.ttsVoiceName)
                        .catch(err => {
                            console.error("TTS synthesis error:", err);
                            this.isPlayingAudio = false;
                            this.ttsPlayingMessageIndex = -1;
                            this._ttsCacheIndex = -1;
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

                    if (this.ttsAudioCache[index]) {
                        this.playAudioBlob(this.ttsAudioCache[index]);
                        return;
                    }

                    this.synthesizeSpeech(message.content, index);
                },
                playCollectedAudio() {
                    if (this.audioChunks.length === 0) {
                        if (!this.isPlayingAudio && this.audioPlayQueue.length === 0) {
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

                    if (this._ttsCacheIndex >= 0) {
                        this.ttsAudioCache[this._ttsCacheIndex] = blob;
                        this._ttsCacheIndex = -1;
                    }

                    // If audio is currently playing, queue this blob for later.
                    if (this.isPlayingAudio && this.currentAudioElement) {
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
                        const nextBlob = this.audioPlayQueue.shift();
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
                // the session gives it back. Sending a typed message already ends the session first, so the box was
                // never a way to say something *during* one -- hiding it only makes that honest, and frees the row
                // for the gear. Both transports land here: realtime through the module's onActivate, the
                // speech-to-text cascade through startConversationMode.
                setVoiceSessionLive(live) {
                    if (this.inputElement) {
                        this.inputElement.hidden = live;
                    }

                    if (this.buttonElement) {
                        this.buttonElement.hidden = live;
                    }

                    // With the message box gone the live button would otherwise sit at its natural width in an
                    // empty row, so it takes the space the box left behind. Whichever transport is carrying the
                    // conversation owns a different button, and the hidden one is unaffected by the class.
                    [this.realtimeButton, this.conversationButton].forEach(function (button) {
                        if (button) { button.classList.toggle('flex-grow-1', live); }
                    });

                    // The gear is built by the realtime module directly after the button it was handed, and only
                    // in realtime mode, so it is absent on the cascade. It belongs to a live session rather than
                    // to the surface. The module hard-codes its element id and a page can host two chat clients
                    // at once -- this one and the admin widget -- so it is found next to this client's own button
                    // rather than by id.
                    var next = this.realtimeButton && this.realtimeButton.nextElementSibling;
                    var audioSettings = next && next.id === 'realtime-audio-settings' ? next : null;
                    if (audioSettings) {
                        audioSettings.hidden = !live;
                    }

                    // The queue waited for the voice session.
                    if (!live) {
                        this.messageQueue?.sendNextSoon();
                        this.showMissedAnswer();
                    }
                },
                toggleConversationMode() {
                    if (this.isConversationMode) {
                        this.stopConversationMode();
                    } else {
                        this.startConversationMode();
                    }
                },
                // Two writers into one interaction would interleave, so the voice session ends before the typed
                // turn starts rather than running alongside it.
                endActiveVoiceSession() {
                    if (this.realtimeController && this.realtimeController.isActive()) {
                        this.realtimeController.stop();

                        return;
                    }

                    if (this.isConversationMode) {
                        this.stopConversationMode();
                    }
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
                            var mimeType = MediaRecorder.isTypeSupported('audio/ogg;codecs=opus')
                                ? 'audio/ogg;codecs=opus'
                                : MediaRecorder.isTypeSupported('audio/webm;codecs=opus')
                                    ? 'audio/webm;codecs=opus'
                                    : 'audio/webm';

                            this.mediaRecorder = new MediaRecorder(stream, {
                                mimeType: mimeType,
                                audioBitsPerSecond: 128000,
                            });

                            this._conversationSubject = new signalR.Subject();
                            this._conversationStream = stream;

                            // Create an AnalyserNode for volume-based interrupt detection.
                            var AudioCtx = window.AudioContext || window.webkitAudioContext;
                            if (AudioCtx) {
                                this._conversationAudioCtx = new AudioCtx();
                                this._conversationAnalyser = this._conversationAudioCtx.createAnalyser();
                                this._conversationAnalyser.fftSize = 256;
                                var micSource = this._conversationAudioCtx.createMediaStreamSource(stream);
                                micSource.connect(this._conversationAnalyser);
                            }

                            var pendingChunk = Promise.resolve();
                            var analyser = this._conversationAnalyser;
                            var interruptVolumeThreshold = 30;

                            this.mediaRecorder.addEventListener('dataavailable', (e) => {
                                if (e.data && e.data.size > 0) {
                                    // During TTS playback, check mic volume to detect
                                    // user interruption (speaking above threshold).
                                    if (this.isPlayingAudio && analyser) {
                                        var freqData = new Uint8Array(analyser.frequencyBinCount);
                                        analyser.getByteFrequencyData(freqData);
                                        var sum = 0;
                                        for (var k = 0; k < freqData.length; k++) { sum += freqData[k]; }
                                        var avg = sum / freqData.length;

                                        if (avg >= interruptVolumeThreshold) {
                                            // User is speaking — interrupt TTS playback.
                                            this.stopAudio();
                                        }
                                    }

                                    // Always send audio to STT — browser echo cancellation
                                    // handles speaker echo; continuous audio avoids gaps
                                    // that increase recognition latency.
                                    pendingChunk = pendingChunk.then(async () => {
                                        var data = await e.data.arrayBuffer();
                                        var uint8Array = new Uint8Array(data);
                                        var binaryString = uint8Array.reduce(function (str, byte) { return str + String.fromCharCode(byte); }, '');
                                        var base64 = btoa(binaryString);
                                        try {
                                            this._conversationSubject.next(base64);
                                        } catch (err) {
                                            // Subject may have been completed already.
                                        }
                                    });
                                }
                            });

                            this.mediaRecorder.addEventListener('stop', () => {
                                stream.getTracks().forEach(track => track.stop());
                                pendingChunk.then(() => {
                                    try {
                                        this._conversationSubject.complete();
                                    } catch (err) {
                                        // Already completed.
                                    }
                                });
                            });

                            var itemId = this.getItemId();

                            var language = navigator.language || document.documentElement.lang || 'en-US';
                            this.connection.send("StartConversation", itemId, this._conversationSubject, mimeType, language);
                            this.mediaRecorder.start(250);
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

                    if (this.isRecording && this.mediaRecorder) {
                        this.mediaRecorder.stop();
                        this.isRecording = false;
                    }

                    this.stopAudio();
                    this._conversationPartialTranscript = '';
                    this._conversationPartialMessage = null;

                    // Clean up the AudioContext used for volume monitoring.
                    if (this._conversationAudioCtx) {
                        this._conversationAudioCtx.close().catch(function () { });
                        this._conversationAudioCtx = null;
                        this._conversationAnalyser = null;
                    }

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
                    // Legacy: in conversation mode, continuation is handled
                    // by the persistent stream.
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
                getItemId() {
                    return this.inputElement.getAttribute('data-interaction-id')
                        || this.inputElement.getAttribute('data-item-id');
                },
                getSaveIndicatorElement() {
                    if (config.saveIndicatorElementSelector) {
                        return document.querySelector(config.saveIndicatorElementSelector);
                    }

                    return document.querySelector('[data-chat-interaction-save-indicator]');
                },
                showSaveIndicator(text, className) {
                    const indicator = this.getSaveIndicatorElement();
                    if (!indicator) {
                        return;
                    }

                    indicator.textContent = text || '';
                    indicator.className = 'settings-save-indicator ' + (className || 'text-muted');

                    if (this.saveIndicatorTimeout) {
                        clearTimeout(this.saveIndicatorTimeout);
                        this.saveIndicatorTimeout = null;
                    }

                    if (!text) {
                        return;
                    }

                    this.saveIndicatorTimeout = setTimeout(() => {
                        indicator.textContent = '';
                        this.saveIndicatorTimeout = null;
                    }, 3000);
                },
                clearPendingSettingsSave() {
                    if (this.saveSettingsTimeout) {
                        clearTimeout(this.saveSettingsTimeout);
                        this.saveSettingsTimeout = null;
                    }
                },
                getFieldLabel(input) {
                    const label = input
                        .closest('.mb-3, .col-6, .col, .form-group, .form-floating')
                        ?.querySelector('label');

                    if (!label) {
                        return input.dataset.setting || 'This field';
                    }

                    return (label.textContent || '')
                        .replace(/\s+/g, ' ')
                        .trim()
                        || input.dataset.setting
                        || 'This field';
                },
                getValidationFeedbackElement(input) {
                    let feedback = input.nextElementSibling;
                    if (feedback && feedback.classList.contains('invalid-feedback')) {
                        return feedback;
                    }

                    feedback = document.createElement('div');
                    feedback.className = 'invalid-feedback';
                    input.insertAdjacentElement('afterend', feedback);

                    return feedback;
                },
                clearSettingValidationError(input) {
                    input.classList.remove('is-invalid');
                    input.removeAttribute('aria-invalid');

                    const feedback = input.nextElementSibling;
                    if (feedback && feedback.classList.contains('invalid-feedback')) {
                        feedback.textContent = '';
                    }
                },
                setSettingValidationError(input, message) {
                    const feedback = this.getValidationFeedbackElement(input);
                    input.classList.add('is-invalid');
                    input.setAttribute('aria-invalid', 'true');
                    feedback.textContent = message;
                },
                getSettingValidationMessage(input) {
                    if (!input || input.disabled || input.type !== 'number') {
                        return null;
                    }

                    const value = (input.value || '').trim();
                    if (!value) {
                        return null;
                    }

                    const number = Number(value);
                    const fieldLabel = this.getFieldLabel(input);

                    if (Number.isNaN(number)) {
                        return `${fieldLabel} must be a valid number.`;
                    }

                    const min = input.getAttribute('min');
                    if (min !== null && number < Number(min)) {
                        return `${fieldLabel} must be ${min} or greater.`;
                    }

                    const max = input.getAttribute('max');
                    if (max !== null && number > Number(max)) {
                        return `${fieldLabel} must be ${max} or less.`;
                    }

                    return null;
                },
                validateSettingInput(input) {
                    const message = this.getSettingValidationMessage(input);
                    if (!message) {
                        this.clearSettingValidationError(input);
                        return true;
                    }

                    this.setSettingValidationError(input, message);
                    return false;
                },
                validateSettings() {
                    let isValid = true;

                    this.getSettingInputs().forEach(input => {
                        isValid = this.validateSettingInput(input) && isValid;
                    });

                    return isValid;
                },
                queueSettingsSave() {
                    // The page's settings are those of the chat that took over.
                    if (this.hasEnded) {
                        return;
                    }

                    if (!this.validateSettings()) {
                        this.clearPendingSettingsSave();
                        this.settingsDirty = false;
                        this.showSaveIndicator('Fix errors', 'text-danger');
                        return;
                    }

                    this.settingsDirty = true;
                    this.showSaveIndicator('Saving...', 'text-warning');
                    this.debouncedSaveSettings();
                },
                getSettingInputs() {
                    const explicitInputs = queryPageElements('.setting-input[data-setting]');
                    if (explicitInputs.length > 0) {
                        return explicitInputs;
                    }

                    return queryPageElements(
                        'input[name^="ChatInteraction."]:not([name*=".Tools["]):not([name*=".Connections["]):not([name*=".Instances["]), ' +
                        'select[name^="ChatInteraction."]:not([name*=".Tools["]):not([name*=".Connections["]):not([name*=".Instances["]), ' +
                        'textarea[name^="ChatInteraction."]:not([name*=".Tools["]):not([name*=".Connections["]):not([name*=".Instances["])'
                    );
                },
                getSelectedGroupValues(groupName, fallbackSelector) {
                    const explicitSelections = queryPageElements(`.capability-checkbox[data-save-group="${groupName}"]:checked, .capability-checkbox[data-group="${groupName}"]:checked`);
                    if (explicitSelections.length > 0) {
                        const values = [];

                        explicitSelections.forEach(checkbox => {
                            const value = checkbox.getAttribute('data-item-id') || checkbox.value;
                            if (value) {
                                values.push(value);
                            }
                        });

                        return values;
                    }

                    if (!fallbackSelector) {
                        return [];
                    }

                    const values = [];
                    const checkboxes = queryPageElements(fallbackSelector);

                    checkboxes.forEach(checkbox => {
                        const baseName = checkbox.name.replace('.IsSelected', '.ItemId');
                        const hiddenInput = queryPageElement(`input[type="hidden"][name="${CSS.escape(baseName)}"]`);

                        if (hiddenInput && hiddenInput.value) {
                            values.push(hiddenInput.value);
                        }
                    });

                    return values;
                },
                getPromptTemplateSelections() {
                    const promptTemplates = [];

                    queryPageElements('.prompt-template-card').forEach(card => {
                        const templateIdInput = card.querySelector('.prompt-template-id-input');
                        const promptParametersInput = card.querySelector('.prompt-template-parameters-input');
                        const templateId = templateIdInput ? templateIdInput.value : card.getAttribute('data-template-id');

                        if (!templateId) {
                            return;
                        }

                        promptTemplates.push({
                            templateId: templateId,
                            promptParameters: promptParametersInput ? (promptParametersInput.value || '').trim() : ''
                        });
                    });

                    return promptTemplates;
                },
                receiveNotification(notification) {
                    if (!notification || !notification.type) {
                        return;
                    }
                    this.clearNotificationDismiss(notification.type);
                    // Replace existing notification with same type, or add new one.
                    var idx = this.notifications.findIndex(n => n.type === notification.type);
                    if (idx >= 0) {
                        this.notifications.splice(idx, 1, notification);
                    } else {
                        this.notifications.push(notification);
                    }
                    this.scheduleNotificationDismiss(notification);
                    this.scrollToBottom();
                },
                updateNotification(notification) {
                    if (!notification || !notification.type) {
                        return;
                    }
                    this.clearNotificationDismiss(notification.type);
                    var idx = this.notifications.findIndex(n => n.type === notification.type);
                    if (idx >= 0) {
                        this.notifications.splice(idx, 1, notification);
                        this.scheduleNotificationDismiss(notification);
                        this.scrollToBottom();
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
                    var itemId = this.getItemId();
                    this.connection.invoke('HandleNotificationAction', itemId, notificationType, actionName)
                        .catch(err => console.error('Failed to handle notification action:', err));
                },
                setItemId(itemId) {
                    this.inputElement.setAttribute('data-interaction-id', itemId || '');
                    this.inputElement.setAttribute('data-item-id', itemId || '');
                    this.messageQueue?.setConversation(itemId);
                },
                resetInteraction() {
                    this.setItemId('');
                    this.isInteractionStarted = false;
                    this.messages = [];
                    this.showPlaceholder();
                },
                initializeApp() {
                    this.inputElement = document.querySelector(config.inputElementSelector);
                    this.buttonElement = document.querySelector(config.sendButtonElementSelector);
                    this.chatContainer = document.querySelector(config.chatContainerElementSelector);
                    this.placeholder = document.querySelector(config.placeholderElementSelector);

                    // The page tools list the settings of the interaction, not the box the user types its messages in.
                    this.inputElement?.setAttribute('data-webmcp-ignore', '');
                    this.attachMessageQueue();
                    this.messageQueue?.setConversation(this.getItemId());

                    const itemId = this.getItemId();
                    if (itemId) {
                        this.loadInteraction(itemId);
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

                    window.CoreAIChatSurface.keepEndInView(this.chatContainer);

                    // On the way down: a button of the queue that was pressed with Enter can hand the focus to the message box
                    // before the key is up.
                    this.inputElement.addEventListener('keydown', event => {
                        if (event.key !== "Enter" || event.shiftKey || (this.isAnswering() && !this.messageQueue)) {
                            return;
                        }

                        event.preventDefault();

                        if (this.isAnswerRunning()) {
                            this.queueInput();
                        } else {
                            this.buttonElement.click();
                        }
                    });

                    this.inputElement.addEventListener('input', (e) => {
                        this.handleUserInput(e);

                        // While the AI answers the button stops it, whatever the message box has.
                        if (e.target.value.trim() || this.isAnswerRunning()) {
                            this.buttonElement.removeAttribute('disabled');
                        } else {
                            this.buttonElement.setAttribute('disabled', true);
                        }
                    });

                    this.inputElement.addEventListener('paste', () => {
                        // Use setTimeout to allow the paste to complete before checking the value
                        setTimeout(() => {
                            this.prompt = this.inputElement.value;
                            if (this.inputElement.value.trim() || this.isAnswerRunning()) {
                                this.buttonElement.removeAttribute('disabled');
                            } else {
                                this.buttonElement.setAttribute('disabled', true);
                            }
                        }, 0);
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

                        this.sendMessage();
                    });

                    const chatInteractionItems = document.getElementsByClassName('chat-interaction-history-item');

                    for (var i = 0; i < chatInteractionItems.length; i++) {
                        chatInteractionItems[i].addEventListener('click', (e) => {
                            e.preventDefault();

                            var itemId = e.target.getAttribute('data-interaction-id');

                            if (!itemId) {
                                console.error('An element with the class chat-interaction-history-item with no data-interaction-id set.');
                                return;
                            }

                            this.loadInteraction(itemId);
                        });
                    }

                    const initialMessages = Array.isArray(config.messages) ? config.messages : [];

                    for (let i = 0; i < initialMessages.length; i++) {
                        this.addMessage(initialMessages[i]);
                    }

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

                    // The settings listeners are delegated from the document, so each one first makes sure the element is
                    // the page's own and not a look-alike inside a rendered answer.
                    document.addEventListener('input', event => {
                        if (!isPageMarkup(event.target)) {
                            return;
                        }

                        if (event.target.matches('.setting-input[data-setting]')) {
                            this.validateSettingInput(event.target);
                            this.queueSettingsSave();
                        }
                    });

                    document.addEventListener('change', event => {
                        if (!isPageMarkup(event.target)) {
                            return;
                        }

                        if (event.target.matches('.setting-input[data-setting], .capability-checkbox[data-save-group], .capability-checkbox[data-group], .group-toggle, .ci-agent-global-toggle')) {
                            if (event.target.matches('.setting-input[data-setting]')) {
                                this.validateSettingInput(event.target);
                            }

                            this.queueSettingsSave();
                            return;
                        }

                        if (event.target.closest('.prompt-template-parameters-input, .prompt-template-id-input')) {
                            this.queueSettingsSave();
                        }
                    });

                    document.addEventListener('click', event => {
                        const button = event.target.closest('.prompt-template-add-btn, .remove-prompt-template-btn');

                        if (!button || !isPageMarkup(button)) {
                            return;
                        }

                        setTimeout(() => {
                            this.queueSettingsSave();
                        }, 0);
                    });

                    // Add event listener for clear history button
                    const clearHistoryBtn = document.getElementById('clearHistoryBtn');
                    if (clearHistoryBtn) {
                        clearHistoryBtn.addEventListener('click', () => {
                            const itemId = clearHistoryBtn.getAttribute('data-interaction-id');
                            if (itemId) {
                                this.clearHistory(itemId);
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

                    // Initialize conversation mode button.
                    if (this.conversationModeEnabled && config.conversationButtonElementSelector) {
                        this.conversationButton = document.querySelector(config.conversationButtonElementSelector);
                        if (this.conversationButton) {
                            this.conversationButton.addEventListener('click', () => {
                                this.toggleConversationMode();
                            });
                        }
                    }

                    // Initialize realtime (speech-to-speech) mode via the shared CoreAIRealtime module. The
                    // module owns the mic capture, playback, echo guard, push-to-talk and audio settings; the
                    // callbacks below plug it into this app's connection and conversation-transcript display.
                    if (window.CoreAIRealtime && config.realtimeButtonElementSelector) {
                        // Kept so the voice settings popover can be found next to this client's own button.
                        this.realtimeButton = document.querySelector(config.realtimeButtonElementSelector);
                        this.realtimeController = window.CoreAIRealtime.attach({
                            connection: this.connection,
                            ensureConnected: () => Promise.resolve(this.connection),
                            sendStart: (subject, voice, language, silenceMs, vadThreshold, allowInterruption) => {
                                this.connection.send('StartRealtimeConversation', this.getItemId(), subject, voice, language, silenceMs, vadThreshold, allowInterruption);
                            },
                            // Prefer WebRTC (server-relay) when the server advertises it; the shared module falls back
                            // to the WebSocket sendStart above if the peer cannot connect.
                            webRtcEnabled: config.realtimeWebRtcEnabled === true,
                            sendStartWebRtc: (offerSdp, voice, language, silenceMs, vadThreshold, allowInterruption) => {
                                this.connection.send('StartRealtimeWebRtc', this.getItemId(), offerSdp, voice, language, silenceMs, vadThreshold, allowInterruption);
                            },
                            webRtcIceServers: Array.isArray(config.realtimeWebRtcIceServers) ? config.realtimeWebRtcIceServers : undefined,
                            voiceName: config.realtimeVoiceName || '',
                            getVoiceName: () => {
                                var el = config.realtimeVoiceSelectElementSelector ? document.querySelector(config.realtimeVoiceSelectElementSelector) : null;
                                return el ? el.value : '';
                            },
                            capableDeployments: config.realtimeCapableDeployments || [],
                            realtimeEnabled: config.realtimeEnabled === true,
                            // input and sendButton are deliberately not handed over. The module hides every
                            // control it is given when realtime takes over, and typing has to stay available
                            // during a voice conversation -- that is the whole feature.
                            //
                            // deploymentSelect is not handed over either: it would read the raw select value,
                            // and an empty conversation deployment means "use the site default", which still
                            // resolves. The host resolves it and calls applyMode itself (see below).
                            selectors: {
                                realtimeButton: config.realtimeButtonElementSelector,
                                micButton: config.micButtonElementSelector,
                                conversationButton: config.conversationButtonElementSelector
                            },
                            // The module owns whether a session is live, so the message box follows its flag
                            // rather than this app's copy of it. Losing one of these events used to leave the
                            // box hidden under a button that had already gone back to "Start speaking".
                            onSessionStateChanged: (active) => {
                                this.setVoiceSessionLive(active);
                            },
                            onActivate: () => {
                                this.isConversationMode = true;
                                this._conversationPartialMessage = null;
                                this._conversationAssistantMessage = null;
                            },
                            onDeactivate: () => {
                                this.isConversationMode = false;
                                if (this._conversationAssistantMessage) {
                                    var m = this.messages[this._conversationAssistantMessage.index];
                                    if (m) { m.isStreaming = false; }
                                    this._conversationAssistantMessage = null;
                                }
                            },
                            onEnterRealtimeMode: () => {
                                if (this.isRecording) { this.stopRecording(); }
                                if (this.isConversationMode && (!this.realtimeController || !this.realtimeController.isActive())) { this.stopConversationMode(); }
                            },
                            // The utterance has been captured but not transcribed yet. Showing a placeholder now
                            // puts the prompt above the reply it produces: transcription lags the spoken answer, so
                            // a bubble added only when the text arrives lands underneath its own reply.
                            onUserTurnPending: (turnId) => {
                                if (!turnId) { return; }
                                var placeholder = { role: 'user', content: '', rawContent: '', references: {}, isPartial: true };
                                updateMessagePresentation(placeholder, placeholder.references);
                                this._realtimePendingTurns = this._realtimePendingTurns || {};
                                this._realtimePendingTurns[turnId] = placeholder;
                                this.messages.push(placeholder);
                                this.scrollToBottom();
                            },
                            onUserTurnDropped: (turnId) => {
                                if (!turnId || !this._realtimePendingTurns) { return; }
                                var dropped = this._realtimePendingTurns[turnId];
                                if (!dropped) { return; }
                                delete this._realtimePendingTurns[turnId];
                                var at = this.messages.indexOf(dropped);
                                if (at >= 0) { this.messages.splice(at, 1); }
                            }
                        });

                        this.setupRealtimeVoicePicker(config);

                        // The module reveals the gear as soon as the surface enters realtime mode, but it belongs
                        // to a live session. The watcher that would hide it only runs on a change, so the idle
                        // state has to be stated once here.
                        this.setVoiceSessionLive(false);
                    }
                },
                // Populates the per-interaction realtime voice picker from the selected realtime deployment's
                // voices (via the realtime-voices endpoint), and shows it only for realtime-capable deployments.
                setupRealtimeVoicePicker(config) {
                    if (!config.realtimeVoiceSelectElementSelector || !config.realtimeVoicesUrl) {
                        return;
                    }

                    var voiceSelect = document.querySelector(config.realtimeVoiceSelectElementSelector);
                    if (!voiceSelect) {
                        return;
                    }

                    var voiceGroup = config.realtimeVoiceGroupElementSelector ? document.querySelector(config.realtimeVoiceGroupElementSelector) : null;
                    var conversationSelect = config.conversationDeploymentSelectElementSelector
                        ? document.querySelector(config.conversationDeploymentSelectElementSelector)
                        : null;
                    var capable = (config.realtimeCapableDeployments || []).map(function (n) { return (n || '').toLowerCase(); });
                    var savedVoiceId = config.realtimeVoiceName || '';
                    var self = this;

                    function isRealtimeDeployment(name) {
                        return name && capable.indexOf(name.toLowerCase()) !== -1;
                    }

                    // Mirrors the realtime slot's chain on the server: the interaction's own choice, then the
                    // site default, then the first realtime-capable deployment. Only conversation mode reaches
                    // it -- an interaction that is not in conversation mode never speaks.
                    function resolveConversationDeployment() {
                        if (!self.conversationModeEnabled) {
                            return '';
                        }

                        var name = (conversationSelect && conversationSelect.value)
                            || config.defaultRealtimeDeploymentName
                            || (capable.length ? capable[0] : '');

                        return isRealtimeDeployment(name) ? name : '';
                    }

                    async function loadVoices() {
                        var deploymentName = resolveConversationDeployment();
                        var realtime = !!deploymentName;
                        if (voiceGroup) {
                            voiceGroup.classList.toggle('d-none', !realtime);
                        }

                        // Changing the conversation deployment switches the voice toggle on or off without a
                        // reload.
                        if (self.realtimeController) {
                            self.realtimeController.applyMode(realtime);
                        }

                        if (!realtime) {
                            return;
                        }

                        voiceSelect.innerHTML = '<option value="">Default voice</option>';

                        try {
                            const response = await fetch(config.realtimeVoicesUrl + '?deploymentName=' + encodeURIComponent(deploymentName), { credentials: 'same-origin' });
                            const contentType = (response.headers.get('content-type') || '').toLowerCase();

                            // A sign-in redirect answers with HTML and response.ok, so this has to be checked
                            // rather than parsed: the default voice is a fine outcome, a parser error is not.
                            if (!response.ok || contentType.indexOf('json') < 0) {
                                return;
                            }

                            const result = await response.json();
                            if (!result || !Array.isArray(result.voices)) {
                                return;
                            }

                            const grouped = new Map();
                            for (const voice of result.voices) {
                                const groupName = voice.gender || 'Voices';
                                if (!grouped.has(groupName)) {
                                    grouped.set(groupName, []);
                                }
                                grouped.get(groupName).push(voice);
                            }

                            Array.from(grouped.keys()).sort((a, b) => a.localeCompare(b)).forEach(function (groupName) {
                                const optgroup = document.createElement('optgroup');
                                optgroup.label = groupName;
                                grouped.get(groupName).forEach(function (voice) {
                                    const option = document.createElement('option');
                                    option.value = voice.id;
                                    option.textContent = voice.name;
                                    option.selected = voice.id === savedVoiceId;
                                    optgroup.appendChild(option);
                                });
                                voiceSelect.appendChild(optgroup);
                            });
                        } catch (err) {
                            /* ignore voice load failures */
                        }
                    }

                    if (conversationSelect) {
                        conversationSelect.addEventListener('change', loadVoices);
                    }
                    loadVoices();
                },
                loadInteraction(itemId) {
                    this.connection.invoke("LoadInteraction", itemId).catch(err => console.error(err));
                },
                reloadCurrentInteraction() {
                    const itemId = this.getItemId();
                    if (itemId) {
                        this.loadInteraction(itemId);
                    }
                },
                clearHistory(itemId) {
                    const self = this;
                    const clearHistoryConfirmed = () => {
                        // Force-stop any live realtime voice session before clearing history.
                        if (self.realtimeController && self.realtimeController.isActive()) {
                            self.realtimeController.stop();
                        }

                        // Cancel any active stream before clearing history.
                        if (self.stream) {
                            self.stream.dispose();
                            self.stream = null;
                            self.hideTypingIndicator();
                            self.streamingFinished();
                            self.messageQueue?.pause();
                        } else if (self.messageQueue?.hasLeftAnswer()) {
                            // The server stops it before it clears the history.
                            self.messageQueue.pause();
                        }

                        // The stop goes to the server a moment later than this call would. It has to be there first, so
                        // the stopped answer is not saved after the history was cleared.
                        window.setTimeout(() => {
                            self.connection.invoke("ClearHistory", itemId)
                                .catch(err => console.error('Error clearing history:', err));
                        }, 0);
                    };

                    if (typeof confirmDialog === 'function') {
                        confirmDialog({
                            title: config.clearHistoryTitle,
                            message: config.clearHistoryMessage,
                            okText: config.clearHistoryOkText,
                            cancelText: config.clearHistoryCancelText,
                            callback: function (confirmed) {
                                if (confirmed) {
                                    clearHistoryConfirmed();
                                }
                            }
                        });

                        return;
                    }

                    if (window.confirm(config.clearHistoryMessage || 'Clear all messages?')) {
                        clearHistoryConfirmed();
                    }
                },
                debouncedSaveSettings() {
                    // Clear any existing timeout to reset the debounce timer
                    this.clearPendingSettingsSave();

                    // Don't save while an answer is written — it will be saved when the answer is complete.
                    if (this.stream || this.messageQueue?.hasLeftAnswer()) {
                        return;
                    }

                    // Set a new timeout to save after 850ms of no changes
                    this.saveSettingsTimeout = setTimeout(() => {
                        if (this.settingsDirty) {
                            this.saveSettings();
                            this.settingsDirty = false;
                        }
                        this.saveSettingsTimeout = null;
                    }, 850);
                },
                getSelectedToolNames() {
                    return this.getSelectedGroupValues(
                        'toolNames',
                        'input[type="checkbox"][name$="].IsSelected"][name^="ChatInteraction.Tools["]:checked'
                    );
                },
                getSelectedMcpConnectionIds() {
                    return this.getSelectedGroupValues(
                        'mcpConnectionIds',
                        'input[type="checkbox"][name$="].IsSelected"][name^="ChatInteraction.Connections["]:checked'
                    );
                },
                getSelectedA2AConnectionIds() {
                    return this.getSelectedGroupValues('a2aConnectionIds');
                },
                getSelectedAgentNames() {
                    return this.getSelectedGroupValues(
                        'agentNames',
                        'input[type="checkbox"][name$="].IsSelected"][name^="ChatInteraction.Agents["]:checked'
                    );
                },
                hasToolInstanceSelector() {
                    return queryPageElement('.capability-checkbox[data-save-group="toolInstanceNames"], .capability-checkbox[data-group="toolInstanceNames"]') !== null;
                },
                getSelectedToolInstanceNames() {
                    return this.getSelectedGroupValues('toolInstanceNames');
                },
                saveSettings() {
                    const itemId = this.getItemId();
                    if (!itemId) {
                        return Promise.resolve();
                    }

                    if (!this.validateSettings()) {
                        this.showSaveIndicator('Fix errors', 'text-danger');
                        return Promise.resolve();
                    }

                    const settings = {};

                    // Collect all form inputs with the "ChatInteraction." prefix generically.
                    // This avoids coupling the JS to specific field names — new fields added by
                    // any module are automatically included.
                    const inputs = this.getSettingInputs();

                    inputs.forEach(input => {
                        const key = input.dataset.setting
                            || ((input.name || '').replace('ChatInteraction.', '').replace(/^[A-Z]/, match => match.toLowerCase()));

                        if (!key) {
                            return;
                        }

                        if (input.type === 'checkbox') {
                            settings[key] = input.checked;
                        } else if (input.type === 'number') {
                            settings[key] = input.value ? parseFloat(input.value) : null;
                        } else {
                            settings[key] = input.value || null;
                        }
                    });

                    // Add tool, MCP connection, and agent collections (special handling).
                    settings.toolNames = this.getSelectedToolNames();
                    settings.mcpConnectionIds = this.getSelectedMcpConnectionIds();
                    settings.a2aConnectionIds = this.getSelectedA2AConnectionIds();
                    settings.agentNames = this.getSelectedAgentNames();

                    // Sent only when the page renders the selector, so a page without one cannot clear a
                    // selection made elsewhere.
                    if (this.hasToolInstanceSelector()) {
                        settings.toolInstanceNames = this.getSelectedToolInstanceNames();
                    }

                    const promptTemplates = this.getPromptTemplateSelections();
                    if (promptTemplates.length > 0) {
                        settings.promptTemplates = promptTemplates;
                        settings.promptTemplateIds = promptTemplates.map(template => template.templateId);
                    }

                    return this.connection.invoke("SaveSettings", itemId, settings)
                        .catch(err => {
                            console.error('Error saving settings:', err);
                            this.showSaveIndicator('Save failed', 'text-danger');
                        });
                },
                flushPendingSave() {
                    if (this.saveSettingsTimeout) {
                        clearTimeout(this.saveSettingsTimeout);
                        this.saveSettingsTimeout = null;
                    }

                    if (this.settingsDirty) {
                        this.settingsDirty = false;
                        return this.saveSettings();
                    }

                    return Promise.resolve();
                },
                initializeInteraction(itemId, force) {
                    if (this.isInteractionStarted && !force) {
                        return;
                    }
                    this.fireEvent(new CustomEvent("initializingChatInteraction", { detail: { itemId: itemId } }));
                    this.setItemId(itemId);
                    this.isInteractionStarted = true;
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
                startRecording() {
                    if (this.isRecording || !this.connection) {
                        return;
                    }

                    navigator.mediaDevices.getUserMedia({ audio: { echoCancellation: true, noiseSuppression: true, autoGainControl: true } })
                        .then(stream => {
                            var mimeType = MediaRecorder.isTypeSupported('audio/ogg;codecs=opus')
                                ? 'audio/ogg;codecs=opus'
                                : MediaRecorder.isTypeSupported('audio/webm;codecs=opus')
                                    ? 'audio/webm;codecs=opus'
                                    : 'audio/webm';

                            this.mediaRecorder = new MediaRecorder(stream, {
                                mimeType: mimeType,
                                audioBitsPerSecond: 128000,
                            });

                            this.preRecordingPrompt = this.prompt;
                            this._audioInputSent = false;

                            var subject = new signalR.Subject();
                            var itemId = this.getItemId();
                            var pendingChunk = Promise.resolve();

                            this.mediaRecorder.addEventListener('dataavailable', (e) => {
                                if (e.data && e.data.size > 0) {
                                    pendingChunk = pendingChunk.then(async () => {
                                        var data = await e.data.arrayBuffer();
                                        var uint8Array = new Uint8Array(data);
                                        var binaryString = uint8Array.reduce(function (str, byte) { return str + String.fromCharCode(byte); }, '');
                                        var base64 = btoa(binaryString);
                                        subject.next(base64);
                                    });
                                }
                            });

                            this.mediaRecorder.addEventListener('stop', () => {
                                stream.getTracks().forEach(track => track.stop());
                                pendingChunk.then(() => subject.complete());
                            });

                            var language = navigator.language || document.documentElement.lang || 'en-US';
                            this.connection.send("SendAudioStream", itemId, subject, mimeType, language);
                            this.mediaRecorder.start(250);
                            this.isRecording = true;
                            this.updateMicButton();
                        })
                        .catch(err => {
                            console.error('Microphone access denied:', err);
                        });
                },
                stopRecording() {
                    if (!this.isRecording || !this.mediaRecorder) {
                        return;
                    }

                    this.mediaRecorder.stop();
                    this.isRecording = false;
                    this.updateMicButton();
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
                }
            },
            watch: {
                isPlayingAudio() {
                    // Reserved for future use — volume-based interrupt detection
                    // no longer mutes tracks; browser echo cancellation handles echo.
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
                },
                copiedMessageIndex() {
                    this.$nextTick(() => this.updateCopyButtons());
                }
            },
            mounted() {
                (async () => {
                    await this.startConnection();

                    if (this.hasEnded) {
                        return;
                    }

                    this.initializeApp();

                    this.$nextTick(() => {
                        this.updateCopyButtons();
                        refreshFontAwesomeIcons(this.$el);
                        this.fontAwesomeObserver = observeFontAwesomeIcons(this.$el);
                    });
                })();

                window.addEventListener('beforeunload', this.handleBeforeUnload);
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
                window.removeEventListener('beforeunload', this.handleBeforeUnload);
                window.removeEventListener('pagehide', this.handlePageHide);
                window.removeEventListener('pageshow', this.handlePageShow);
                window.removeEventListener('crestapps-ai-chat-stop-tts', this.handleExternalTtsStop);

                if (this.fontAwesomeObserver) {
                    this.fontAwesomeObserver.disconnect();
                    this.fontAwesomeObserver = null;
                }

                this.clearCopiedMessageState();
                this.clearPendingSettingsSave();
                this.settingsDirty = false;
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
            },
            template: config.messageTemplate
        });

        // Nothing inside this element is the page's own markup from here on: it is the chat's output, so the auto-start
        // never reads a chat configuration from it (see CoreAIChatSurface).
        window.CoreAIChatSurface.registerRoot(document.querySelector(config.appElementSelector), () => vueApp.unmount());

        return vueApp.mount(config.appElementSelector);
    };

    const autoInitializeSelector = '[data-chat-interaction-config]';

    function parseJsonAttribute(element, attributeName, description) {
        const rawValue = element.getAttribute(attributeName);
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

    function initializeFromElement(element) {
        if (!element || element.dataset.chatInteractionInitialized === 'true') {
            return element ? element.__chatInteractionApp || null : null;
        }

        const config = parseJsonAttribute(element, 'data-chat-interaction-config', 'chat interaction config');
        if (!config) {
            return null;
        }

        const app = initialize(config);
        if (!app) {
            return null;
        }

        element.dataset.chatInteractionInitialized = 'true';
        element.__chatInteractionApp = app;

        return app;
    }

    function scanForAutoInitialization(root) {
        if (!root || typeof root.querySelectorAll !== 'function') {
            return;
        }

        // A message is written by a model: an element in one that carries a chat configuration is the answer's, not the
        // page's, and starting a chat from it would compile the template the answer chose.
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
    };
}();

window.chatInteractionDocumentManager = function () {
    const managerStateKey = '__chatInteractionDocumentManagerState';

    function normalizeDocumentInfo(document) {
        if (!document || typeof document !== 'object') {
            return null;
        }

        return {
            documentId: document.documentId || document.DocumentId || '',
            fileName: document.fileName || document.FileName || '',
            fileSize: document.fileSize || document.FileSize || 0
        };
    }

    function formatFileSize(bytes) {
        if (!bytes || bytes < 1024) {
            return (bytes || 0) + ' B';
        }

        if (bytes < 1024 * 1024) {
            return (bytes / 1024).toFixed(1) + ' KB';
        }

        return (bytes / (1024 * 1024)).toFixed(1) + ' MB';
    }

    function getDocumentKey(fileName, fileSize) {
        return ((fileName || '').trim().toLowerCase()) + '::' + (fileSize || 0);
    }

    function isDuplicateFile(file, knownKeys) {
        return knownKeys.has(getDocumentKey(file.name, file.size));
    }

    function getDocumentsFromDom(container) {
        if (!container) {
            return [];
        }

        return Array.from(container.querySelectorAll('[data-chat-document-id]'))
            .map(element => normalizeDocumentInfo({
                documentId: element.dataset.chatDocumentId,
                fileName: element.dataset.chatDocumentName,
                fileSize: Number(element.dataset.chatDocumentSize || 0)
            }))
            .filter(document => document && document.documentId);
    }

    function initialize(config) {
        if (!config || !config.itemId) {
            return;
        }

        const fileInput = document.getElementById('chat-doc-upload');
        const documentsList = document.getElementById('chat-documents-list');
        const status = document.getElementById('chat-doc-upload-status');
        const progressContainer = document.getElementById('chat-doc-upload-progress');
        const progressBar = document.getElementById('chat-doc-upload-progress-bar');
        const uploadQueue = document.getElementById('chat-doc-upload-queue');

        if (!fileInput || !documentsList || !status || !progressContainer || !progressBar || !uploadQueue) {
            return;
        }

        const previousState = fileInput[managerStateKey];
        if (previousState && typeof previousState.dispose === 'function') {
            previousState.dispose();
        }

        let interactionDocuments = (Array.isArray(config.existingDocuments) ? config.existingDocuments : [])
            .map(normalizeDocumentInfo)
            .filter(document => document && document.documentId);

        if (interactionDocuments.length === 0) {
            interactionDocuments = getDocumentsFromDom(documentsList);
        }

        let uploadItems = [];
        let isUploadingDocuments = false;

        function createTextElement(tagName, className, text) {
            const element = document.createElement(tagName);
            if (className) {
                element.className = className;
            }

            element.textContent = text;
            return element;
        }

        function renderDocuments() {
            documentsList.innerHTML = '';

            if (interactionDocuments.length === 0) {
                documentsList.appendChild(createTextElement('div', 'text-muted small', 'No documents uploaded yet.'));
                return;
            }

            interactionDocuments.forEach(documentInfo => {
                const row = window.document.createElement('div');
                row.className = 'd-flex align-items-center gap-2 border rounded px-2 py-2 bg-white chat-document-row';
                row.dataset.chatDocumentId = documentInfo.documentId;
                row.dataset.chatDocumentName = documentInfo.fileName;
                row.dataset.chatDocumentSize = documentInfo.fileSize;

                const actions = window.document.createElement('div');
                actions.className = 'd-flex gap-1';

                const downloadBaseUrl = config.downloadDocumentBaseUrl || '/ai/documents/';
                const downloadLink = createTextElement('a', 'btn btn-sm btn-outline-secondary', '');
                downloadLink.title = 'Download';
                downloadLink.href = downloadBaseUrl + encodeURIComponent(documentInfo.documentId) + '/download';
                const downloadIcon = window.document.createElement('i');
                downloadIcon.className = 'fa-solid fa-download';
                downloadLink.appendChild(downloadIcon);

                const removeButton = createTextElement('button', 'btn btn-sm btn-outline-danger remove-chat-document-btn', '');
                removeButton.type = 'button';
                removeButton.title = 'Remove';
                removeButton.dataset.documentId = documentInfo.documentId;
                const removeIcon = window.document.createElement('i');
                removeIcon.className = 'fa-solid fa-trash';
                removeButton.appendChild(removeIcon);
                removeButton.addEventListener('click', () => removeDocument(documentInfo.documentId));

                actions.appendChild(downloadLink);
                actions.appendChild(removeButton);

                const details = window.document.createElement('div');
                details.className = 'min-w-0';

                const name = createTextElement('div', 'fw-semibold small text-truncate', documentInfo.fileName || 'Document');
                const icon = window.document.createElement('i');
                icon.className = 'fa-solid fa-file-lines me-1';
                name.prepend(icon);

                const size = createTextElement('div', 'text-muted small', formatFileSize(documentInfo.fileSize));

                details.appendChild(name);
                details.appendChild(size);

                row.appendChild(actions);
                row.appendChild(details);
                documentsList.appendChild(row);
            });
        }

        function showUploadStatus(message, cssClass) {
            if (!message) {
                status.textContent = '';
                status.className = 'small mt-2 d-none';
                return;
            }

            status.textContent = message;
            status.className = 'small mt-2 ' + (cssClass || 'text-muted');
        }

        function showUploadProgress(progress, message, cssClass) {
            if (progress === null || progress === undefined) {
                progressContainer.className = 'progress mt-2 d-none';
                progressContainer.setAttribute('aria-valuenow', '0');
                progressBar.className = 'progress-bar progress-bar-striped progress-bar-animated';
                progressBar.style.width = '0%';
                progressBar.textContent = '0%';
                return;
            }

            const roundedProgress = Math.max(0, Math.min(100, Math.round(progress)));
            progressContainer.className = 'progress mt-2';
            progressContainer.setAttribute('aria-valuenow', roundedProgress.toString());
            progressBar.className = 'progress-bar ' + (cssClass || 'progress-bar-striped progress-bar-animated');
            progressBar.style.width = roundedProgress + '%';
            progressBar.textContent = message || (roundedProgress + '%');
        }

        function getUploadStatePresentation(state) {
            switch (state) {
                case 'uploaded':
                    return { label: 'Uploaded', badgeClass: 'text-bg-success', progressClass: 'bg-success' };
                case 'failed':
                    return { label: 'Failed', badgeClass: 'text-bg-danger', progressClass: 'bg-danger' };
                case 'uploading':
                    return { label: 'Uploading', badgeClass: 'text-bg-warning', progressClass: 'bg-warning progress-bar-striped progress-bar-animated' };
                default:
                    return { label: 'Queued', badgeClass: 'text-bg-secondary', progressClass: 'bg-secondary progress-bar-striped progress-bar-animated' };
            }
        }

        function formatUploadMessage(item) {
            if (item.status === 'failed' && item.error) {
                return item.error;
            }

            if (item.status === 'uploaded') {
                return 'Upload completed successfully.';
            }

            if (item.status === 'uploading') {
                return item.progress + '% uploaded';
            }

            return 'Waiting to upload...';
        }

        function renderUploadQueue() {
            uploadQueue.innerHTML = '';

            uploadItems.forEach(item => {
                const presentation = getUploadStatePresentation(item.status);
                const card = document.createElement('div');
                card.className = 'border rounded px-2 py-2 bg-white';

                const header = document.createElement('div');
                header.className = 'd-flex justify-content-between align-items-start gap-2';

                const fileDetails = document.createElement('div');
                fileDetails.className = 'flex-grow-1 min-w-0';
                fileDetails.appendChild(createTextElement('div', 'fw-semibold small', item.fileName));
                fileDetails.appendChild(createTextElement('div', 'text-muted small', formatFileSize(item.fileSize)));

                const badge = createTextElement('span', 'badge ' + presentation.badgeClass, presentation.label);

                header.appendChild(fileDetails);
                header.appendChild(badge);

                const progress = document.createElement('div');
                progress.className = 'progress mt-2';
                progress.setAttribute('role', 'progressbar');
                progress.setAttribute('aria-valuemin', '0');
                progress.setAttribute('aria-valuemax', '100');
                progress.setAttribute('aria-valuenow', item.progress.toString());

                const progressState = document.createElement('div');
                progressState.className = 'progress-bar ' + presentation.progressClass;
                progressState.style.width = item.progress + '%';
                progressState.textContent = item.progress + '%';
                progress.appendChild(progressState);

                const message = createTextElement('div', item.status === 'failed' ? 'small text-danger mt-2' : 'small text-muted mt-2', formatUploadMessage(item));

                card.appendChild(header);
                card.appendChild(progress);
                card.appendChild(message);
                uploadQueue.appendChild(card);
            });
        }

        function createUploadItem(file, index) {
            return {
                id: file.name + '::' + file.size + '::' + file.lastModified + '::' + index + '::' + Date.now(),
                fileName: file.name,
                fileSize: file.size,
                status: 'queued',
                progress: 0,
                error: null
            };
        }

        function updateUploadItem(itemId, updates) {
            uploadItems = uploadItems.map(item => item.id === itemId ? Object.assign({}, item, updates) : item);
            renderUploadQueue();
        }

        function removeUploadItems(predicate) {
            uploadItems = uploadItems.filter(item => !predicate(item));
            renderUploadQueue();
        }

        function uploadSingleDocument(file, itemIdToUpdate, fileIndex, totalFiles) {
            return new Promise((resolve, reject) => {
                const formData = new FormData();
                formData.append('chatInteractionId', config.itemId);
                formData.append('files', file);

                const xhr = new XMLHttpRequest();
                xhr.open('POST', config.uploadDocumentUrl, true);
                window.CoreAIAntiforgery.apply(xhr, config, config.uploadDocumentUrl);

                xhr.upload.addEventListener('progress', event => {
                    if (!event.lengthComputable) {
                        return;
                    }

                    const fileProgress = Math.round((event.loaded / event.total) * 100);
                    updateUploadItem(itemIdToUpdate, {
                        status: 'uploading',
                        progress: fileProgress
                    });

                    const overallProgress = ((fileIndex + (event.loaded / event.total)) / totalFiles) * 100;
                    showUploadProgress(overallProgress, 'Uploading ' + (fileIndex + 1) + ' of ' + totalFiles, 'progress-bar-striped progress-bar-animated');
                });

                xhr.addEventListener('load', () => {
                    if (xhr.status >= 200 && xhr.status < 300) {
                        try {
                            resolve(JSON.parse(xhr.responseText));
                        } catch (error) {
                            reject(new Error('Upload failed: invalid server response.'));
                        }

                        return;
                    }

                    reject(new Error((xhr.responseText || 'Upload failed.').trim()));
                });

                xhr.addEventListener('error', () => {
                    reject(new Error('Upload failed. Please check your connection and try again.'));
                });

                xhr.send(formData);
            });
        }

        async function uploadDocuments(files) {
            if (!config.uploadDocumentUrl || !files || files.length === 0) {
                return;
            }

            if (isUploadingDocuments) {
                showUploadStatus('A document upload is already in progress.', 'text-warning');
                return;
            }

            isUploadingDocuments = true;

            const filesToUpload = [];
            const duplicateItems = [];
            const knownDocumentKeys = new Set(interactionDocuments.map(document => getDocumentKey(document.fileName, document.fileSize)));

            Array.from(files).forEach(file => {
                if (isDuplicateFile(file, knownDocumentKeys)) {
                    duplicateItems.push(file);
                    return;
                }

                knownDocumentKeys.add(getDocumentKey(file.name, file.size));
                filesToUpload.push(file);
            });

            if (duplicateItems.length > 0) {
                uploadItems = uploadItems.concat(duplicateItems.map((file, index) => Object.assign(createUploadItem(file, index), {
                    status: 'failed',
                    progress: 100,
                    error: 'This document is already attached.'
                })));
                renderUploadQueue();
            }

            if (filesToUpload.length === 0) {
                isUploadingDocuments = false;
                showUploadStatus(duplicateItems.map(file => file.name + ': This document is already attached.').join(' | '), 'text-warning');
                showUploadProgress(null);
                return;
            }

            const pendingItems = filesToUpload.map(createUploadItem);
            uploadItems = uploadItems.concat(pendingItems);
            renderUploadQueue();
            showUploadProgress(0, 'Preparing upload...', 'progress-bar-striped progress-bar-animated');
            fileInput.disabled = true;

            try {
                let uploadedCount = 0;
                const failedUploads = duplicateItems.map(file => file.name + ': This document is already attached.');

                for (let i = 0; i < filesToUpload.length; i++) {
                    const file = filesToUpload[i];
                    const pendingItem = pendingItems[i];

                    updateUploadItem(pendingItem.id, {
                        status: 'uploading',
                        progress: 0,
                        error: null
                    });

                    showUploadStatus('Uploading ' + (i + 1) + ' of ' + filesToUpload.length + ' document(s)...', 'text-warning');

                    try {
                        const result = await uploadSingleDocument(file, pendingItem.id, i, filesToUpload.length);
                        const uploaded = (Array.isArray(result.uploaded) ? result.uploaded : [])
                            .map(normalizeDocumentInfo)
                            .filter(document => document && document.documentId);
                        const failed = Array.isArray(result.failed) ? result.failed : [];

                        if (uploaded.length > 0) {
                            uploadedCount += uploaded.length;
                            interactionDocuments = interactionDocuments.concat(uploaded);
                            updateUploadItem(pendingItem.id, {
                                status: 'uploaded',
                                progress: 100,
                                error: null
                            });
                        } else {
                            const missingUploadMessage = failed.length > 0
                                ? failed.map(entry => entry.fileName + ': ' + entry.error).join(' | ')
                                : 'The server did not confirm that the file was uploaded.';
                            if (failed.length === 0) {
                                failedUploads.push(missingUploadMessage);
                            }
                            updateUploadItem(pendingItem.id, {
                                status: 'failed',
                                progress: 100,
                                error: missingUploadMessage
                            });
                        }

                        if (failed.length > 0) {
                            const failedMessage = failed.map(entry => entry.fileName + ': ' + entry.error).join(' | ');
                            failedUploads.push(failedMessage);
                            updateUploadItem(pendingItem.id, {
                                status: 'failed',
                                progress: 100,
                                error: failedMessage
                            });
                        }
                    } catch (error) {
                        const errorMessage = error && error.message
                            ? error.message
                            : 'Upload failed. Please try again.';
                        console.error('Upload failed:', error);
                        failedUploads.push(file.name + ': ' + errorMessage);
                        updateUploadItem(pendingItem.id, {
                            status: 'failed',
                            progress: pendingItem.progress || 0,
                            error: errorMessage
                        });
                    }
                }

                renderDocuments();

                if (failedUploads.length > 0) {
                    removeUploadItems(item => item.status === 'uploaded');
                    showUploadStatus(
                        (uploadedCount > 0 ? ('Uploaded ' + uploadedCount + ' document(s). ') : '') + failedUploads.join(' | '),
                        uploadedCount > 0 ? 'text-warning' : 'text-danger');
                    showUploadProgress(null);
                    return;
                }

                removeUploadItems(() => true);
                showUploadStatus('Uploaded ' + uploadedCount + ' document(s).', 'text-success');
                showUploadProgress(null);
            } catch (error) {
                console.error('Upload failed:', error);
                showUploadStatus('Upload failed. Please try again.', 'text-danger');
                showUploadProgress(null);
            } finally {
                isUploadingDocuments = false;
                fileInput.disabled = false;
                fileInput.value = '';
            }
        }

        async function removeDocument(documentId) {
            if (!config.removeDocumentUrl || !documentId || !window.confirm('Remove this document?')) {
                return;
            }

            try {
                const response = await fetch(config.removeDocumentUrl, {
                    method: 'POST',
                    headers: window.CoreAIAntiforgery.headers(config, {
                        'Content-Type': 'application/json'
                    }, config.removeDocumentUrl),
                    body: JSON.stringify({
                        itemId: config.itemId,
                        documentId: documentId
                    })
                });

                if (!response.ok) {
                    console.error('Failed to remove document:', await response.text());
                    showUploadStatus('Failed to remove document.', 'text-danger');
                    return;
                }

                if ((response.headers.get('content-type') || '').toLowerCase().indexOf('json') < 0) {
                    console.error('Remove document: response was not JSON.', { status: response.status, redirected: response.redirected });
                    showUploadStatus(response.redirected
                        ? 'You may not be signed in, or you do not have permission for this. Please reload and try again.'
                        : 'Failed to remove document.', 'text-danger');

                    return;
                }

                const result = await response.json();
                const serverDocuments = (Array.isArray(result.documents) ? result.documents : [])
                    .map(normalizeDocumentInfo)
                    .filter(document => document && document.documentId);

                interactionDocuments = serverDocuments.length > 0
                    ? serverDocuments
                    : interactionDocuments.filter(document => document.documentId !== documentId);
                renderDocuments();
                showUploadStatus('Document removed.', 'text-success');
            } catch (error) {
                console.error('Remove failed:', error);
                showUploadStatus('Failed to remove document.', 'text-danger');
            }
        }

        const onFileInputChange = event => {
            const selectedFiles = event.target.files ? Array.from(event.target.files) : [];
            uploadDocuments(selectedFiles);
        };

        fileInput.addEventListener('change', onFileInputChange);
        fileInput[managerStateKey] = {
            dispose: () => {
                fileInput.removeEventListener('change', onFileInputChange);
            }
        };

        renderDocuments();
        renderUploadQueue();
        showUploadStatus(null);
        showUploadProgress(null);

        return fileInput[managerStateKey];
    }

    function parseJsonAttribute(element, attributeName, description) {
        const rawValue = element.getAttribute(attributeName);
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

    function initializeFromElement(element) {
        if (!element || element.dataset.chatInteractionDocumentManagerInitialized === 'true') {
            return element ? element[managerStateKey] || null : null;
        }

        const config = parseJsonAttribute(element, 'data-chat-interaction-document-manager-config', 'chat interaction document manager config');
        if (!config) {
            return null;
        }

        const state = initialize(config);
        if (!state) {
            return null;
        }

        element.dataset.chatInteractionDocumentManagerInitialized = 'true';

        return state;
    }

    function scanForAutoInitialization(root) {
        if (!root || typeof root.querySelectorAll !== 'function') {
            return;
        }

        if (typeof root.matches === 'function' && root.matches('[data-chat-interaction-document-manager-config]')) {
            initializeFromElement(root);
        }

        root.querySelectorAll('[data-chat-interaction-document-manager-config]').forEach(initializeFromElement);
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
