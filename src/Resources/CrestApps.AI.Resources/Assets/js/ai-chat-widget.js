function clampWidgetValue(value, min, max) {
    return Math.min(Math.max(value, min), max);
}

// The widget either floats over the page as a small window next to its toggle button (the default), or docks to
// one side of the viewport at full height as an offcanvas panel, which leaves far more room for the conversation.
var WIDGET_DISPLAY_MODE_FLOATING = 'floating';
var WIDGET_DISPLAY_MODE_OFFCANVAS = 'offcanvas';

function normalizeWidgetDisplayMode(value) {
    var normalized = typeof value === 'string' ? value.trim().toLowerCase() : '';

    return normalized === WIDGET_DISPLAY_MODE_OFFCANVAS ? WIDGET_DISPLAY_MODE_OFFCANVAS : WIDGET_DISPLAY_MODE_FLOATING;
}

// The edge an offcanvas panel docks to. "end" is the right edge in a left-to-right page and the left edge in a
// right-to-left one, the same convention Bootstrap's offcanvas uses.
function normalizeWidgetOffcanvasPlacement(value) {
    var normalized = typeof value === 'string' ? value.trim().toLowerCase() : '';

    return normalized === 'start' ? 'start' : 'end';
}

function applyWidgetDisplayMode(container, toggleButton, displayMode, placement) {
    var isOffcanvas = displayMode === WIDGET_DISPLAY_MODE_OFFCANVAS;

    if (container) {
        container.classList.toggle('ai-chat-widget-offcanvas', isOffcanvas);
        container.classList.toggle('ai-chat-widget-offcanvas-start', isOffcanvas && placement === 'start');
        container.classList.toggle('ai-chat-widget-offcanvas-end', isOffcanvas && placement !== 'start');
        container.setAttribute('data-display-mode', displayMode);

        if (isOffcanvas) {
            // A floating layout restored before the mode changed must not pull the docked panel off its edge.
            container.style.removeProperty('left');
            container.style.removeProperty('top');
            container.style.removeProperty('right');
            container.style.removeProperty('bottom');
            container.style.removeProperty('height');
        }
    }

    if (toggleButton) {
        toggleButton.classList.toggle('ai-chat-widget-toggle-offcanvas', isOffcanvas);

        if (isOffcanvas) {
            toggleButton.style.removeProperty('left');
            toggleButton.style.removeProperty('top');
            toggleButton.style.removeProperty('right');
            toggleButton.style.removeProperty('bottom');
        }
    }
}

// The size the page's stylesheets give an element, without the width and height the user dragged it to.
function getWidgetStyleSheetSize(element) {
    if (!element) {
        return { width: null, height: null };
    }

    var inlineWidth = element.style.width;
    var inlineHeight = element.style.height;
    element.style.removeProperty('width');
    element.style.removeProperty('height');

    var computedStyle = window.getComputedStyle(element);
    var width = parseFloat(computedStyle.width);
    var height = parseFloat(computedStyle.height);

    element.style.width = inlineWidth;
    element.style.height = inlineHeight;

    return {
        width: Number.isFinite(width) && width > 0 ? width : null,
        height: Number.isFinite(height) && height > 0 ? height : null
    };
}

// While a docked panel is open, the page root says which edge it covers and how wide it is, so the host page can make
// room for it with CSS alone, from the first paint on. For example:
//   html[data-ai-chat-widget-offcanvas="end"] body { padding-inline-end: var(--ai-chat-widget-offcanvas-inset); }
function publishWidgetOffcanvasInset(container) {
    var root = document.documentElement;
    if (!container || !root) {
        return;
    }

    var isOpen = container.classList.contains('open') && container.classList.contains('ai-chat-widget-offcanvas');
    if (!isOpen) {
        root.removeAttribute('data-ai-chat-widget-offcanvas');
        root.style.removeProperty('--ai-chat-widget-offcanvas-inset');
        return;
    }

    root.setAttribute('data-ai-chat-widget-offcanvas', container.classList.contains('ai-chat-widget-offcanvas-start') ? 'start' : 'end');
    root.style.setProperty('--ai-chat-widget-offcanvas-inset', Math.round(container.getBoundingClientRect().width) + 'px');
}

// Shows or hides the panel and sets its toggle button to match. It does not save the state, and it does not play the
// slide-in: that is only for a panel the user opens, not for one put back the way it was left.
function applyWidgetOpenState(container, toggleButton, isOpen, iconHtml) {
    if (!container) {
        return;
    }

    var isOffcanvas = container.classList.contains('ai-chat-widget-offcanvas');

    container.classList.toggle('open', isOpen);
    container.style.display = isOpen ? 'flex' : 'none';
    container.setAttribute('aria-hidden', isOpen ? 'false' : 'true');

    if (!isOpen) {
        container.classList.remove('ai-chat-widget-opening');
    }

    if (toggleButton) {
        var html = isOpen ? iconHtml.open : iconHtml.closed;
        if (typeof html === 'string' && html) {
            toggleButton.innerHTML = html;
        }

        toggleButton.setAttribute('aria-expanded', isOpen ? 'true' : 'false');

        // The docked panel covers the corner the toggle sits in, and its header has its own close button.
        toggleButton.classList.toggle('ai-chat-widget-toggle-hidden', isOffcanvas && isOpen);
    }

    if (isOffcanvas) {
        publishWidgetOffcanvasInset(container);
    }
}

window.coreAIChatWidgetBehavior = window.coreAIChatWidgetBehavior || function () {
    function parsePixelValue(value) {
        if (typeof value === 'number' && Number.isFinite(value)) {
            return value;
        }

        if (typeof value !== 'string') {
            return null;
        }

        var parsed = parseFloat(value);
        return Number.isFinite(parsed) ? parsed : null;
    }

    function attach(app, config) {
        if (!app || app.__aiChatWidgetAttached) {
            return;
        }

        app.__aiChatWidgetAttached = true;
        app.chatWidgetStateName = null;
        app.chatWidgetStateSession = null;
        app.chatWidgetStateDocuments = null;
        app.chatWidgetLayoutKey = null;
        app.chatHistorySection = null;
        app.widgetContainerElement = null;
        app.widgetToggleButtonElement = null;
        app.widgetResetSizeButtonElement = null;
        app.widgetResizeObserver = null;
        app.widgetViewportResizeHandler = null;
        app.widgetDefaultWidth = null;
        app.widgetDefaultHeight = null;
        app.widgetOffcanvasResizerElement = null;
        app.widgetIsInitialized = false;
        app.widgetDisplayMode = normalizeWidgetDisplayMode(config.widget.displayMode);
        app.widgetOffcanvasPlacement = normalizeWidgetOffcanvasPlacement(config.widget.offcanvasPlacement);

        app.isWidgetOffcanvas = function () {
            return this.widgetDisplayMode === WIDGET_DISPLAY_MODE_OFFCANVAS;
        };

        app.getStoredWidgetLayout = function () {
            if (!this.chatWidgetLayoutKey || !config.widget.persistLayout) {
                return {};
            }

            try {
                var storedLayout = localStorage.getItem(this.chatWidgetLayoutKey);
                return storedLayout ? JSON.parse(storedLayout) || {} : {};
            }
            catch (error) {
                console.warn('Failed to read widget layout state.', error);
                return {};
            }
        };

        app.saveStoredWidgetLayout = function (partialLayout) {
            if (!this.chatWidgetLayoutKey || !config.widget.persistLayout) {
                return;
            }

            var currentLayout = this.getStoredWidgetLayout();
            var nextLayout = Object.assign({}, currentLayout);

            if (partialLayout.panel !== undefined) {
                nextLayout.panel = Object.assign({}, currentLayout.panel || {}, partialLayout.panel || {});
            }

            if (partialLayout.position !== undefined) {
                nextLayout.position = Object.assign({}, currentLayout.position || {}, partialLayout.position || {});
            }

            // The docked panel keeps its own width, so switching between the two modes never hands one the
            // other's size.
            if (partialLayout.offcanvas !== undefined) {
                nextLayout.offcanvas = Object.assign({}, currentLayout.offcanvas || {}, partialLayout.offcanvas || {});
            }

            localStorage.setItem(this.chatWidgetLayoutKey, JSON.stringify(nextLayout));
        };

        app.getElementSize = function (element, fallbackWidth, fallbackHeight) {
            if (!element) {
                return {
                    width: fallbackWidth || 0,
                    height: fallbackHeight || 0
                };
            }

            var rect = element.getBoundingClientRect();
            var computed = window.getComputedStyle(element);

            return {
                width: Math.round(rect.width || parsePixelValue(computed.width) || fallbackWidth || 0),
                height: Math.round(rect.height || parsePixelValue(computed.height) || fallbackHeight || 0)
            };
        };

        app.getElementPosition = function (element) {
            if (!element) {
                return {
                    left: 0,
                    top: 0
                };
            }

            var rect = element.getBoundingClientRect();
            var computed = window.getComputedStyle(element);
            var inlineLeft = parsePixelValue(element.style.left);
            var inlineTop = parsePixelValue(element.style.top);
            var computedLeft = parsePixelValue(computed.left);
            var computedTop = parsePixelValue(computed.top);
            var isHidden = computed.display === 'none';

            return {
                left: Math.round(isHidden && Number.isFinite(inlineLeft) ? inlineLeft : rect.left || inlineLeft || computedLeft || 0),
                top: Math.round(isHidden && Number.isFinite(inlineTop) ? inlineTop : rect.top || inlineTop || computedTop || 0)
            };
        };

        app.getAvailableWidgetPositionRange = function (width, height) {
            var viewportPadding = 8;
            return {
                padding: viewportPadding,
                maxLeft: Math.max(viewportPadding, window.innerWidth - width - viewportPadding),
                maxTop: Math.max(viewportPadding, window.innerHeight - height - viewportPadding)
            };
        };

        app.createStoredPosition = function (left, top, width, height) {
            var range = this.getAvailableWidgetPositionRange(width, height);
            var leftSpan = Math.max(0, range.maxLeft - range.padding);
            var topSpan = Math.max(0, range.maxTop - range.padding);

            return {
                left: Math.round(left),
                top: Math.round(top),
                leftRatio: leftSpan === 0 ? 0 : (left - range.padding) / leftSpan,
                topRatio: topSpan === 0 ? 0 : (top - range.padding) / topSpan
            };
        };

        app.resolveStoredPosition = function (storedPosition, width, height) {
            if (!storedPosition) {
                return null;
            }

            var range = this.getAvailableWidgetPositionRange(width, height);
            var left = Number(storedPosition.left);
            var top = Number(storedPosition.top);
            var leftRatio = Number(storedPosition.leftRatio);
            var topRatio = Number(storedPosition.topRatio);

            if (Number.isFinite(leftRatio)) {
                left = range.padding + Math.max(0, range.maxLeft - range.padding) * leftRatio;
            }

            if (Number.isFinite(topRatio)) {
                top = range.padding + Math.max(0, range.maxTop - range.padding) * topRatio;
            }

            if (!Number.isFinite(left) || !Number.isFinite(top)) {
                return null;
            }

            return this.clampWidgetPosition(left, top, width, height);
        };

        app.clampWidgetPosition = function (left, top, width, height) {
            var range = this.getAvailableWidgetPositionRange(width, height);

                return {
                left: Math.round(clampWidgetValue(left, range.padding, range.maxLeft)),
                top: Math.round(clampWidgetValue(top, range.padding, range.maxTop))
            };
        };

        app.getStoredWidgetDocuments = function () {
            this.clearStoredWidgetDocuments();
            return [];
        };

        app.saveStoredWidgetDocuments = function () {
            this.clearStoredWidgetDocuments();
        };

        app.clearStoredWidgetDocuments = function () {
            if (!this.chatWidgetStateDocuments) {
                return;
            }

            localStorage.removeItem(this.chatWidgetStateDocuments);
        };

        app.applyAbsolutePosition = function (element, left, top) {
            if (!element) {
                return;
            }

            element.style.left = left + 'px';
            element.style.top = top + 'px';
            element.style.right = 'auto';
            element.style.bottom = 'auto';
        };

        app.getWidgetDefaultSize = function () {
            return {
                width: this.widgetDefaultWidth || parsePixelValue(config.widget.defaultWidth) || 380,
                height: this.widgetDefaultHeight || parsePixelValue(config.widget.defaultHeight) || 520
            };
        };

        app.getWidgetToggleGap = function () {
            return 8;
        };

        app.getOffcanvasMinWidth = function () {
            return parsePixelValue(config.widget.minWidth) || 320;
        };

        app.getOffcanvasMaxWidth = function () {
            // Always leave a strip of the page visible so the panel can still be told apart from a full page.
            return Math.max(this.getOffcanvasMinWidth(), window.innerWidth - 48);
        };

        app.getOffcanvasDefaultWidth = function () {
            if (this.widgetContainerElement) {
                var cssWidth = parsePixelValue(window.getComputedStyle(this.widgetContainerElement).getPropertyValue('--ai-widget-offcanvas-width'));

                if (Number.isFinite(cssWidth) && cssWidth > 0) {
                    return cssWidth;
                }
            }

            return 420;
        };

        app.applyOffcanvasWidth = function (width) {
            if (!this.widgetContainerElement) {
                return;
            }

            if (!Number.isFinite(width)) {
                this.widgetContainerElement.style.removeProperty('width');
            }
            else {
                var clampedWidth = Math.round(clampWidgetValue(width, this.getOffcanvasMinWidth(), this.getOffcanvasMaxWidth()));
                this.widgetContainerElement.style.width = clampedWidth + 'px';
            }

            publishWidgetOffcanvasInset(this.widgetContainerElement);
        };

        app.persistOffcanvasWidth = function () {
            if (!this.widgetContainerElement || !config.widget.enableResizing || !config.widget.persistLayout) {
                return;
            }

            var inlineWidth = parsePixelValue(this.widgetContainerElement.style.width);
            var isDefault = !Number.isFinite(inlineWidth) || Math.abs(inlineWidth - this.getOffcanvasDefaultWidth()) <= 1;

            this.saveStoredWidgetLayout({ offcanvas: { width: isDefault ? null : Math.round(inlineWidth) } });
        };

        app.attachOffcanvasResizer = function () {
            if (!this.widgetContainerElement || this.widgetOffcanvasResizerElement) {
                return;
            }

            var self = this;
            var container = this.widgetContainerElement;
            var resizer = document.createElement('div');
            var activePointerId = null;
            var startX = 0;
            var startWidth = 0;
            var growsTowardLeft = true;
            var keyboardStep = 24;

            resizer.className = 'ai-chat-widget-offcanvas-resizer';
            resizer.setAttribute('role', 'separator');
            resizer.setAttribute('aria-orientation', 'vertical');
            resizer.setAttribute('aria-label', 'Resize chat panel');
            resizer.setAttribute('title', 'Drag to resize');
            resizer.tabIndex = 0;
            container.appendChild(resizer);
            this.widgetOffcanvasResizerElement = resizer;

            function finishResize() {
                container.classList.remove('ai-chat-widget-resizing');
                self.persistOffcanvasWidth();
                self.updateWidgetResetSizeButtonVisibility();
            }

            function onPointerMove(event) {
                if (activePointerId === null || event.pointerId !== activePointerId) {
                    return;
                }

                var delta = growsTowardLeft ? startX - event.clientX : event.clientX - startX;
                self.applyOffcanvasWidth(startWidth + delta);
            }

            function stopResizing(event) {
                if (activePointerId === null || (event && event.pointerId !== activePointerId)) {
                    return;
                }

                activePointerId = null;
                document.removeEventListener('pointermove', onPointerMove);
                document.removeEventListener('pointerup', stopResizing);
                document.removeEventListener('pointercancel', stopResizing);
                finishResize();
            }

            resizer.addEventListener('pointerdown', function (event) {
                if (event.button !== 0) {
                    return;
                }

                var rect = container.getBoundingClientRect();

                // Work the direction out from where the panel sits rather than from the placement, so the handle
                // behaves the same in a right-to-left page, where "end" is the left edge.
                growsTowardLeft = rect.left + (rect.width / 2) >= window.innerWidth / 2;
                startX = event.clientX;
                startWidth = rect.width;
                activePointerId = event.pointerId;
                container.classList.add('ai-chat-widget-resizing');

                if (resizer.setPointerCapture) {
                    resizer.setPointerCapture(event.pointerId);
                }

                document.addEventListener('pointermove', onPointerMove);
                document.addEventListener('pointerup', stopResizing);
                document.addEventListener('pointercancel', stopResizing);
                event.preventDefault();
            });

            resizer.addEventListener('keydown', function (event) {
                if (event.key !== 'ArrowLeft' && event.key !== 'ArrowRight') {
                    return;
                }

                var rect = container.getBoundingClientRect();
                var anchoredRight = rect.left + (rect.width / 2) >= window.innerWidth / 2;
                var towardPage = anchoredRight ? event.key === 'ArrowLeft' : event.key === 'ArrowRight';

                self.applyOffcanvasWidth(rect.width + (towardPage ? keyboardStep : -keyboardStep));
                finishResize();
                event.preventDefault();
            });
        };

        app.isWidgetPanelVisible = function () {
            if (!this.widgetContainerElement) {
                return false;
            }

            var computed = window.getComputedStyle(this.widgetContainerElement);
            return this.widgetContainerElement.classList.contains('open') && computed.display !== 'none';
        };

        app.persistWidgetPanelPosition = function () {
            if (!this.widgetContainerElement || !config.widget.persistLayout || this.isWidgetOffcanvas()) {
                return;
            }

            var panelDefaultSize = this.getWidgetDefaultSize();
            var panelPosition = this.getElementPosition(this.widgetContainerElement);
            var panelSize = this.getElementSize(this.widgetContainerElement, panelDefaultSize.width, panelDefaultSize.height);
            var toggleSize = this.getElementSize(this.widgetToggleButtonElement, 52, 52);
            var linkedPosition = this.clampWidgetPosition(
                panelPosition.left + panelSize.width - toggleSize.width,
                panelPosition.top + panelSize.height + this.getWidgetToggleGap(),
                toggleSize.width,
                toggleSize.height);

            this.saveStoredWidgetLayout({ position: this.createStoredPosition(linkedPosition.left, linkedPosition.top, toggleSize.width, toggleSize.height) });
        };

        app.persistWidgetTogglePosition = function () {
            if (!this.widgetToggleButtonElement || !config.widget.persistLayout || this.isWidgetOffcanvas()) {
                return;
            }

            var togglePosition = this.getElementPosition(this.widgetToggleButtonElement);
            var toggleSize = this.getElementSize(this.widgetToggleButtonElement, 52, 52);
            this.saveStoredWidgetLayout({ position: this.createStoredPosition(togglePosition.left, togglePosition.top, toggleSize.width, toggleSize.height) });
        };

        app.persistWidgetPanelSize = function () {
            if (this.isWidgetOffcanvas()) {
                this.persistOffcanvasWidth();
                return;
            }

            if (!this.widgetContainerElement || !config.widget.enableResizing || !config.widget.persistLayout) {
                return;
            }

            var defaultSize = this.getWidgetDefaultSize();
            var currentSize = this.getElementSize(this.widgetContainerElement, defaultSize.width, defaultSize.height);

            this.saveStoredWidgetLayout({
                panel: {
                    width: Math.abs(currentSize.width - defaultSize.width) <= 1 ? null : currentSize.width,
                    height: Math.abs(currentSize.height - defaultSize.height) <= 1 ? null : currentSize.height
                }
            });
        };

        app.syncTogglePositionToPanel = function (persistLayout) {
            if (persistLayout === undefined) {
                persistLayout = true;
            }

            // The docked panel and the toggle button are not linked: each keeps its own place.
            if (!this.widgetContainerElement || !this.widgetToggleButtonElement || this.isWidgetOffcanvas()) {
                return;
            }

            var panelDefaultSize = this.getWidgetDefaultSize();
            var panelSize = this.getElementSize(this.widgetContainerElement, panelDefaultSize.width, panelDefaultSize.height);
            var toggleSize = this.getElementSize(this.widgetToggleButtonElement, 52, 52);
            var panelPosition = this.getElementPosition(this.widgetContainerElement);
            var linkedPosition = this.clampWidgetPosition(
                panelPosition.left + panelSize.width - toggleSize.width,
                panelPosition.top + panelSize.height + this.getWidgetToggleGap(),
                toggleSize.width,
                toggleSize.height);

            this.applyAbsolutePosition(this.widgetToggleButtonElement, linkedPosition.left, linkedPosition.top);

            if (persistLayout && config.widget.persistLayout) {
                this.persistWidgetTogglePosition();
            }
        };

        app.syncPanelPositionToToggle = function (persistLayout) {
            if (persistLayout === undefined) {
                persistLayout = true;
            }

            if (!this.widgetContainerElement || !this.widgetToggleButtonElement || this.isWidgetOffcanvas()) {
                return;
            }

            var panelDefaultSize = this.getWidgetDefaultSize();
            var panelSize = this.getElementSize(this.widgetContainerElement, panelDefaultSize.width, panelDefaultSize.height);
            var toggleSize = this.getElementSize(this.widgetToggleButtonElement, 52, 52);
            var togglePosition = this.getElementPosition(this.widgetToggleButtonElement);
            var linkedPosition = this.clampWidgetPosition(
                togglePosition.left + toggleSize.width - panelSize.width,
                togglePosition.top - panelSize.height - this.getWidgetToggleGap(),
                panelSize.width,
                panelSize.height);

            this.applyAbsolutePosition(this.widgetContainerElement, linkedPosition.left, linkedPosition.top);

            if (persistLayout && config.widget.persistLayout) {
                this.persistWidgetPanelPosition();
            }
        };

        app.updateWidgetResetSizeButtonVisibility = function () {
            if (!this.widgetResetSizeButtonElement) {
                return;
            }

            if (!config.widget.enableResizing || !this.widgetContainerElement) {
                this.widgetResetSizeButtonElement.classList.add('d-none');
                return;
            }

            if (this.isWidgetOffcanvas()) {
                var inlineWidth = parsePixelValue(this.widgetContainerElement.style.width);
                var isWidened = Number.isFinite(inlineWidth) && Math.abs(inlineWidth - this.getOffcanvasDefaultWidth()) > 1;

                this.widgetResetSizeButtonElement.classList.toggle('d-none', !isWidened);
                return;
            }

            var defaultSize = this.getWidgetDefaultSize();
            var currentSize = this.getElementSize(this.widgetContainerElement, defaultSize.width, defaultSize.height);
            var isResized =
                Math.abs(currentSize.width - defaultSize.width) > 1 ||
                Math.abs(currentSize.height - defaultSize.height) > 1 ||
                !!this.widgetContainerElement.style.width ||
                !!this.widgetContainerElement.style.height;

            this.widgetResetSizeButtonElement.classList.toggle('d-none', !isResized);
        };

        app.resetWidgetSize = function () {
            if (!this.widgetContainerElement || !config.widget.enableResizing) {
                return;
            }

            if (this.isWidgetOffcanvas()) {
                this.applyOffcanvasWidth(null);
                this.persistOffcanvasWidth();
                this.updateWidgetResetSizeButtonVisibility();
                return;
            }

            this.widgetContainerElement.style.removeProperty('width');
            this.widgetContainerElement.style.removeProperty('height');
            this.persistWidgetPanelSize();
            this.constrainWidgetElementsToViewport();
            this.updateWidgetResetSizeButtonVisibility();
        };

        app.restoreWidgetLayout = function () {
            var storedLayout = this.getStoredWidgetLayout();

            if (this.isWidgetOffcanvas()) {
                var storedWidth = Number(storedLayout.offcanvas && storedLayout.offcanvas.width);

                if (this.widgetContainerElement && config.widget.enableResizing && storedLayout.offcanvas && Number.isFinite(storedWidth) && storedWidth > 0) {
                    this.applyOffcanvasWidth(storedWidth);
                }
                else {
                    this.applyOffcanvasWidth(null);
                }

                this.updateWidgetResetSizeButtonVisibility();
                return;
            }

            if (this.widgetContainerElement && config.widget.enableResizing) {
                if (Number.isFinite(storedLayout.panel && storedLayout.panel.width)) {
                    this.widgetContainerElement.style.width = storedLayout.panel.width + 'px';
                }
                else {
                    this.widgetContainerElement.style.removeProperty('width');
                }

                if (Number.isFinite(storedLayout.panel && storedLayout.panel.height)) {
                    this.widgetContainerElement.style.height = storedLayout.panel.height + 'px';
                }
                else {
                    this.widgetContainerElement.style.removeProperty('height');
                }
            }

            var toggleSize = this.getElementSize(this.widgetToggleButtonElement, 52, 52);
            var storedTogglePosition = this.resolveStoredPosition(storedLayout.position, toggleSize.width, toggleSize.height);
            if (this.widgetToggleButtonElement && config.widget.enableDragging && storedTogglePosition) {
                this.applyAbsolutePosition(this.widgetToggleButtonElement, storedTogglePosition.left, storedTogglePosition.top);
                this.syncPanelPositionToToggle(false);
            }
            else if (this.widgetToggleButtonElement && config.widget.enableDragging &&
                Number.isFinite(storedLayout.toggle && storedLayout.toggle.left) &&
                Number.isFinite(storedLayout.toggle && storedLayout.toggle.top)) {
                this.applyAbsolutePosition(this.widgetToggleButtonElement, storedLayout.toggle.left, storedLayout.toggle.top);
                this.syncPanelPositionToToggle(false);
            }
            else if (this.widgetContainerElement && config.widget.enableDragging &&
                Number.isFinite(storedLayout.panel && storedLayout.panel.left) &&
                Number.isFinite(storedLayout.panel && storedLayout.panel.top)) {
                this.applyAbsolutePosition(this.widgetContainerElement, storedLayout.panel.left, storedLayout.panel.top);
                this.syncTogglePositionToPanel(false);
            }

            this.constrainWidgetElementsToViewport();
            this.updateWidgetResetSizeButtonVisibility();
        };

        app.attachDraggableWidgetElement = function (element, handle, layoutKey, suppressClickOnDrag) {
            if (!element || !handle || !config.widget.enableDragging) {
                return;
            }

            var activePointerId = null;
            var startX = 0;
            var startY = 0;
            var startLeft = 0;
            var startTop = 0;
            var dragged = false;
            var dragThreshold = 4;
            var interactiveSelector = 'button, a, input, textarea, select, option, label';
            var self = this;

            function stopDragging(event) {
                if (activePointerId === null) {
                    return;
                }

                if (event && event.pointerId !== undefined && event.pointerId !== activePointerId) {
                    return;
                }

                document.removeEventListener('pointermove', onPointerMove);
                document.removeEventListener('pointerup', stopDragging);
                document.removeEventListener('pointercancel', stopDragging);
                element.classList.remove('ai-chat-widget-dragging');
                activePointerId = null;

                if (!dragged) {
                    return;
                }

                if (layoutKey === 'panel') {
                    self.syncTogglePositionToPanel(false);
                    self.persistWidgetPanelPosition();
                }
                else if (layoutKey === 'toggle') {
                    self.syncPanelPositionToToggle(false);
                    self.persistWidgetTogglePosition();
                }

                if (config.widget.persistLayout) {
                    self.persistWidgetPanelPosition();
                    self.persistWidgetTogglePosition();
                }

                if (suppressClickOnDrag) {
                    element.dataset.dragSuppressClick = 'true';
                    window.setTimeout(function () {
                        if (element.dataset.dragSuppressClick === 'true') {
                            element.dataset.dragSuppressClick = 'false';
                        }
                    }, 0);
                }
            }

            function onPointerMove(event) {
                if (activePointerId === null || event.pointerId !== activePointerId) {
                    return;
                }

                var deltaX = event.clientX - startX;
                var deltaY = event.clientY - startY;

                if (!dragged && Math.hypot(deltaX, deltaY) < dragThreshold) {
                    return;
                }

                dragged = true;

                var defaultSize = self.getWidgetDefaultSize();
                var currentSize = self.getElementSize(
                    element,
                    layoutKey === 'panel' ? defaultSize.width : 52,
                    layoutKey === 'panel' ? defaultSize.height : 52);
                var nextPosition = self.clampWidgetPosition(startLeft + deltaX, startTop + deltaY, currentSize.width, currentSize.height);

                self.applyAbsolutePosition(element, nextPosition.left, nextPosition.top);

                if (layoutKey === 'panel') {
                    self.syncTogglePositionToPanel(false);
                }
                else if (layoutKey === 'toggle') {
                    self.syncPanelPositionToToggle(false);
                }
            }

            handle.addEventListener('pointerdown', function (event) {
                if (event.button !== 0) {
                    return;
                }

                if (layoutKey === 'panel' && event.target.closest(interactiveSelector)) {
                    return;
                }

                var rect = element.getBoundingClientRect();
                startX = event.clientX;
                startY = event.clientY;
                startLeft = rect.left;
                startTop = rect.top;
                dragged = false;
                activePointerId = event.pointerId;
                element.classList.add('ai-chat-widget-dragging');

                if (handle.setPointerCapture) {
                    handle.setPointerCapture(event.pointerId);
                }

                document.addEventListener('pointermove', onPointerMove);
                document.addEventListener('pointerup', stopDragging);
                document.addEventListener('pointercancel', stopDragging);
                event.preventDefault();
            });
        };

        app.constrainWidgetElementsToViewport = function () {
            if (this.isWidgetOffcanvas()) {
                var currentWidth = this.widgetContainerElement ? parsePixelValue(this.widgetContainerElement.style.width) : null;

                if (Number.isFinite(currentWidth)) {
                    this.applyOffcanvasWidth(currentWidth);
                }

                return;
            }

            if (this.widgetContainerElement && this.widgetContainerElement.style.left && this.isWidgetPanelVisible()) {
                var panelDefaultSize = this.getWidgetDefaultSize();
                var panelSize = this.getElementSize(this.widgetContainerElement, panelDefaultSize.width, panelDefaultSize.height);
                var panelPosition = this.getElementPosition(this.widgetContainerElement);
                var clampedPanel = this.clampWidgetPosition(panelPosition.left, panelPosition.top, panelSize.width, panelSize.height);

                this.applyAbsolutePosition(this.widgetContainerElement, clampedPanel.left, clampedPanel.top);
                this.syncTogglePositionToPanel(false);

                if (config.widget.persistLayout) {
                    this.persistWidgetPanelPosition();
                    this.persistWidgetTogglePosition();
                }
            }
            else if (this.widgetToggleButtonElement && this.widgetToggleButtonElement.style.left) {
                var toggleSize = this.getElementSize(this.widgetToggleButtonElement, 52, 52);
                var togglePosition = this.getElementPosition(this.widgetToggleButtonElement);
                var clampedToggle = this.clampWidgetPosition(togglePosition.left, togglePosition.top, toggleSize.width, toggleSize.height);

                this.applyAbsolutePosition(this.widgetToggleButtonElement, clampedToggle.left, clampedToggle.top);
                this.syncPanelPositionToToggle(false);

                if (config.widget.persistLayout) {
                    this.persistWidgetTogglePosition();
                    this.persistWidgetPanelPosition();
                }
            }
        };

        app.showChatScreen = function () {
            if (!this.chatHistorySection) {
                return;
            }

            this.chatHistorySection.classList.remove('show');
        };
    }

    function initialize(app, config) {
        if (!app || app.widgetIsInitialized) {
            return;
        }

        if (!config.widget.chatWidgetContainer) {
            console.error('The widget chatWidgetContainer is required.');
            return;
        }

        if (!config.widget.chatWidgetStateName) {
            console.error('The widget chatWidgetStateName is required.');
            return;
        }

        var chatWidgetContainer = document.querySelector(config.widget.chatWidgetContainer);
        if (!chatWidgetContainer) {
            return;
        }

        if (config.widget.chatHistorySection) {
            app.chatHistorySection = document.querySelector(config.widget.chatHistorySection);
        }

            app.chatWidgetStateName = config.widget.chatWidgetStateName;
            app.chatWidgetStateSession = config.widget.chatWidgetStateName + 'Session';
            app.chatWidgetStateDocuments = config.widget.chatWidgetStateName + 'Documents';
            app.chatWidgetLayoutKey = config.widget.chatWidgetStateName + 'Layout';
            app.widgetContainerElement = chatWidgetContainer;
        app.widgetToggleButtonElement = config.widget.toggleButtonSelector ? document.querySelector(config.widget.toggleButtonSelector) : null;
        app.widgetResetSizeButtonElement = config.widget.resetSizeButtonSelector ? document.querySelector(config.widget.resetSizeButtonSelector) : null;
        // The panel may already be open at the size the user left it, so its default comes from the stylesheets.
        var styleSheetSize = getWidgetStyleSheetSize(chatWidgetContainer);
        app.widgetDefaultWidth = parsePixelValue(config.widget.defaultWidth) || styleSheetSize.width || 380;
            app.widgetDefaultHeight = parsePixelValue(config.widget.defaultHeight) || styleSheetSize.height || 520;
            app.widgetIsInitialized = true;
            app.clearStoredWidgetDocuments();
            app.documents = [];

        applyWidgetDisplayMode(chatWidgetContainer, app.widgetToggleButtonElement, app.widgetDisplayMode, app.widgetOffcanvasPlacement);

        if (config.widget.enableResizing && app.isWidgetOffcanvas()) {
            // A docked panel is always full height, so only its width can change, from the edge facing the page.
            app.attachOffcanvasResizer();
        }
        else if (config.widget.enableResizing) {
            chatWidgetContainer.classList.add('ai-chat-widget-resizable');
            chatWidgetContainer.style.minWidth = (parsePixelValue(config.widget.minWidth) || 320) + 'px';
            chatWidgetContainer.style.minHeight = (parsePixelValue(config.widget.minHeight) || 420) + 'px';

            if (typeof ResizeObserver !== 'undefined') {
                app.widgetResizeObserver = new ResizeObserver(function () {
                    app.persistWidgetPanelSize();
                    app.constrainWidgetElementsToViewport();
                    app.updateWidgetResetSizeButtonVisibility();
                });

                app.widgetResizeObserver.observe(chatWidgetContainer);
            }
        }

        var dragHandleSelector = config.widget.dragHandleSelector || '.ai-chat-widget-header';
        var dragHandle = chatWidgetContainer.querySelector(dragHandleSelector);

        // A docked panel stays on its edge, and its toggle stays in the corner where the panel opens.
        var enableDragging = config.widget.enableDragging && !app.isWidgetOffcanvas();

        if (enableDragging && dragHandle) {
            dragHandle.classList.add('ai-chat-widget-drag-handle');
            chatWidgetContainer.classList.add('ai-chat-widget-draggable');
            app.attachDraggableWidgetElement(chatWidgetContainer, dragHandle, 'panel', false);
        }

        if (enableDragging && app.widgetToggleButtonElement) {
            app.widgetToggleButtonElement.classList.add('ai-chat-widget-draggable');
            app.attachDraggableWidgetElement(app.widgetToggleButtonElement, app.widgetToggleButtonElement, 'toggle', true);
        }

        if (app.widgetResetSizeButtonElement) {
            app.widgetResetSizeButtonElement.addEventListener('click', function (event) {
                event.preventDefault();
                app.resetWidgetSize();
            });
        }

            app.restoreWidgetLayout();

            if (!app.widgetViewportResizeHandler) {
                app.widgetViewportResizeHandler = function () {
                    if (config.widget.persistLayout) {
                        app.restoreWidgetLayout();
                    } else {
                        app.constrainWidgetElementsToViewport();
                    }

                    app.updateWidgetResetSizeButtonVisibility();
                };

            window.addEventListener('resize', app.widgetViewportResizeHandler);
        }

        app.reloadCurrentSession();

        if (config.widget.showHistoryButton && app.chatHistorySection) {
            var showHistoryButton = document.querySelector(config.widget.showHistoryButton);
            if (showHistoryButton) {
                showHistoryButton.addEventListener('click', function () {
                    app.chatHistorySection.classList.toggle('show');
                });
            }

            if (config.widget.closeHistoryButton) {
                var closeHistoryButton = document.querySelector(config.widget.closeHistoryButton);
                if (closeHistoryButton) {
                    closeHistoryButton.addEventListener('click', function () {
                        app.showChatScreen();
                    });
                }
            }
        }

        if (config.widget.newChatButton) {
            var newChatButton = document.querySelector(config.widget.newChatButton);
            if (newChatButton) {
                newChatButton.addEventListener('click', function () {
                    app.resetSession();
                    app.showChatScreen();
                });
            }
        }
    }

    function resolveSessionId(app) {
        if (!app || !app.widgetIsInitialized) {
            return null;
        }

        return localStorage.getItem(app.chatWidgetStateSession);
    }

    function isPanelClosed(app) {
        return !!app && !!app.widgetContainerElement && !app.widgetContainerElement.classList.contains('open');
    }

    function onSessionInitialized(app, sessionId) {
        if (app && app.widgetIsInitialized) {
            localStorage.setItem(app.chatWidgetStateSession, sessionId);
        }
    }

    function onSessionReset(app) {
        if (app && app.widgetIsInitialized) {
            localStorage.removeItem(app.chatWidgetStateSession);
            app.clearStoredWidgetDocuments();
        }
    }

    function onDocumentsChanged(app, documents) {
        if (app && app.widgetIsInitialized) {
            app.saveStoredWidgetDocuments(documents);
        }
    }

    function handleReceiveError(app) {
        if (app && app.widgetIsInitialized && !app.isSessionStarted && !app._attemptedSessionRecovery) {
            app._attemptedSessionRecovery = true;
            localStorage.removeItem(app.chatWidgetStateSession);
            app.clearStoredWidgetDocuments();
            app.startNewSession();
        }
    }

    function dispose(app) {
        if (!app) {
            return;
        }

        if (app.widgetResizeObserver) {
            app.widgetResizeObserver.disconnect();
            app.widgetResizeObserver = null;
        }

        if (app.widgetViewportResizeHandler) {
            window.removeEventListener('resize', app.widgetViewportResizeHandler);
            app.widgetViewportResizeHandler = null;
        }
    }

    return {
        attach: attach,
        initialize: initialize,
        onMounted: initialize,
        resolveSessionId: resolveSessionId,
        isPanelClosed: isPanelClosed,
        onSessionInitialized: onSessionInitialized,
        onSessionReset: onSessionReset,
        onDocumentsChanged: onDocumentsChanged,
        handleReceiveError: handleReceiveError,
        dispose: dispose,
        onBeforeUnmount: dispose
    };
}();

window.coreAIChatWidgetManager = window.coreAIChatWidgetManager || function () {
    function getAttributeValue(element, attributeName) {
        var value = element.getAttribute(attributeName);
        return value === null || value === '' ? null : value;
    }

    function parseBooleanAttributeValue(value) {
        if (value === null || value === undefined) {
            return null;
        }

        if (typeof value === 'boolean') {
            return value;
        }

        var normalized = String(value).trim().toLowerCase();
        if (normalized === 'true') {
            return true;
        }

        if (normalized === 'false') {
            return false;
        }

        return null;
    }

    function parseJsonAttribute(element, attributeName, description) {
        var rawValue = getAttributeValue(element, attributeName);
        if (!rawValue) {
            return null;
        }

        try {
            return JSON.parse(rawValue);
        }
        catch (error) {
            console.error('Failed to parse ' + description + ' JSON.', error);
            return null;
        }
    }

    function buildOptionsFromDataAttributes(element) {
        var widgetContainerSelector = getAttributeValue(element, 'data-coreai-chat-widget-container-selector');
        if (!widgetContainerSelector) {
            return null;
        }

        var chatConfig = null;
        if (window.coreAIChatManager && typeof window.coreAIChatManager.buildConfigFromElement === 'function') {
            chatConfig = window.coreAIChatManager.buildConfigFromElement(element, { allowWidgetHost: true });
        }

        var profileId = getAttributeValue(element, 'data-coreai-chat-widget-profile-id');
        var profileName = getAttributeValue(element, 'data-coreai-chat-widget-profile-name');
        var profileDisplayText = getAttributeValue(element, 'data-coreai-chat-widget-profile-display-text');
        var profileWelcomeMessage = getAttributeValue(element, 'data-coreai-chat-widget-profile-welcome-message');
        var profileInitialPrompt = getAttributeValue(element, 'data-coreai-chat-widget-profile-initial-prompt');
        var profileChatMode = getAttributeValue(element, 'data-coreai-chat-widget-profile-chat-mode');
        var profileTtsVoiceName = getAttributeValue(element, 'data-coreai-chat-widget-profile-tts-voice-name');
        var profileRealtimeVoiceName = getAttributeValue(element, 'data-coreai-chat-widget-profile-realtime-voice-name');
        var profileMetricsEnabled = parseBooleanAttributeValue(getAttributeValue(element, 'data-coreai-chat-widget-profile-enable-session-metrics'));
        var profileSessionDocuments = parseBooleanAttributeValue(getAttributeValue(element, 'data-coreai-chat-widget-profile-allow-session-documents'));
        var profile = null;

        if (profileId || profileName || profileDisplayText || profileWelcomeMessage || profileChatMode || profileTtsVoiceName || profileRealtimeVoiceName || profileMetricsEnabled !== null || profileSessionDocuments !== null) {
            profile = {
                id: profileId,
                name: profileName,
                displayText: profileDisplayText,
                welcomeMessage: profileWelcomeMessage,
                initialPrompt: profileInitialPrompt,
                chatMode: profileChatMode,
                ttsVoiceName: profileTtsVoiceName,
                realtimeVoiceName: profileRealtimeVoiceName,
                enableSessionMetrics: profileMetricsEnabled === true,
                allowSessionDocuments: profileSessionDocuments === true
            };
        }

        var enableDragging = parseBooleanAttributeValue(getAttributeValue(element, 'data-coreai-chat-widget-enable-dragging'));
        var enableResizing = parseBooleanAttributeValue(getAttributeValue(element, 'data-coreai-chat-widget-enable-resizing'));
        var persistLayout = parseBooleanAttributeValue(getAttributeValue(element, 'data-coreai-chat-widget-persist-layout'));
        var displayMode = getAttributeValue(element, 'data-coreai-chat-widget-display-mode');
        var offcanvasPlacement = getAttributeValue(element, 'data-coreai-chat-widget-offcanvas-placement');

        return {
            shellSelector: getAttributeValue(element, 'data-coreai-chat-widget-shell-selector'),
            widgetContainerSelector: widgetContainerSelector,
            toggleButtonSelector: getAttributeValue(element, 'data-coreai-chat-widget-toggle-button-selector'),
            closeButtonSelector: getAttributeValue(element, 'data-coreai-chat-widget-close-button-selector'),
            inputSelector: getAttributeValue(element, 'data-coreai-chat-widget-input-selector'),
            messageTemplateSelector: getAttributeValue(element, 'data-coreai-chat-widget-message-template-selector'),
            indicatorTemplateSelector: getAttributeValue(element, 'data-coreai-chat-widget-indicator-template-selector'),
            profile: profile,
            widgetStateName: getAttributeValue(element, 'data-coreai-chat-widget-state-name'),
            openStateValue: getAttributeValue(element, 'data-coreai-chat-widget-open-state-value'),
            closedStateValue: getAttributeValue(element, 'data-coreai-chat-widget-closed-state-value'),
            openIconHtml: getAttributeValue(element, 'data-coreai-chat-widget-open-icon-html'),
            closedIconHtml: getAttributeValue(element, 'data-coreai-chat-widget-closed-icon-html'),
            displayMode: displayMode || undefined,
            offcanvasPlacement: offcanvasPlacement || undefined,
            // Also read before the chat configuration exists, to put the widget back the way the user left it.
            enableResizing: enableResizing === null ? undefined : enableResizing,
            persistLayout: persistLayout === null ? undefined : persistLayout,
            chatConfig: chatConfig ? Object.assign({}, chatConfig, {
                initialPrompt: profileInitialPrompt || chatConfig.initialPrompt,
                realtimeVoiceName: profileRealtimeVoiceName || chatConfig.realtimeVoiceName,
                widget: Object.assign({}, chatConfig.widget || {}, {
                    chatWidgetContainer: widgetContainerSelector,
                    chatWidgetStateName: getAttributeValue(element, 'data-coreai-chat-widget-state-name'),
                    newChatButton: getAttributeValue(element, 'data-coreai-chat-widget-new-chat-button-selector'),
                    toggleButtonSelector: getAttributeValue(element, 'data-coreai-chat-widget-toggle-button-selector'),
                    resetSizeButtonSelector: getAttributeValue(element, 'data-coreai-chat-widget-reset-size-button-selector'),
                    dragHandleSelector: getAttributeValue(element, 'data-coreai-chat-widget-drag-handle-selector'),
                    enableDragging: enableDragging === null ? undefined : enableDragging,
                    enableResizing: enableResizing === null ? undefined : enableResizing,
                    persistLayout: persistLayout === null ? undefined : persistLayout,
                    displayMode: displayMode || undefined,
                    offcanvasPlacement: offcanvasPlacement || undefined,
                })
            }) : null
        };
    }

    function resolveElementOptions(element) {
        var jsonOptions = parseJsonAttribute(element, 'data-coreai-chat-widget-config', 'CoreAI chat widget config');
        var attributeOptions = buildOptionsFromDataAttributes(element);
        if (!jsonOptions && !attributeOptions) {
            return null;
        }

        return Object.assign({}, jsonOptions || {}, attributeOptions || {});
    }

    function firstDefined(first, second) {
        return first === undefined || first === null ? second : first;
    }

    // What decides how the widget looks before its chat starts: its elements, where it keeps its state, its display
    // mode and whether it remembers its size. None of it needs the chat app or its libraries.
    function resolveRestoreSettings(options) {
        var chatConfig = options.chatConfig;
        if (!chatConfig && options.configElementSelector) {
            var configElement = document.querySelector(options.configElementSelector);
            chatConfig = configElement ? parseJsonAttribute(configElement, 'data-config', 'AI chat widget config') : null;
        }

        var widget = (chatConfig && chatConfig.widget) || {};
        var widgetStateName = options.widgetStateName || widget.chatWidgetStateName;
        if (!widgetStateName) {
            return null;
        }

        var minWidth = parseFloat(widget.minWidth);

        return {
            shell: options.shellSelector ? document.querySelector(options.shellSelector) : null,
            container: options.widgetContainerSelector ? document.querySelector(options.widgetContainerSelector) : null,
            toggleButton: options.toggleButtonSelector ? document.querySelector(options.toggleButtonSelector) : null,
            openStateKey: options.widgetOpenStateKey || (widgetStateName + 'Open'),
            layoutKey: widgetStateName + 'Layout',
            openStateValue: options.openStateValue || 'open',
            iconHtml: { open: options.openIconHtml, closed: options.closedIconHtml },
            displayMode: normalizeWidgetDisplayMode(options.displayMode || widget.displayMode),
            placement: normalizeWidgetOffcanvasPlacement(options.offcanvasPlacement || widget.offcanvasPlacement),
            restoreSize: firstDefined(options.enableResizing, widget.enableResizing) === true &&
                firstDefined(options.persistLayout, widget.persistLayout) === true,
            offcanvasMinWidth: Number.isFinite(minWidth) && minWidth > 0 ? minWidth : 320,
        };
    }

    function restoreFloatingLayout(settings, layout) {
        var container = settings.container;
        var toggleButton = settings.toggleButton;
        var position = layout.position || {};
        var panelLayout = layout.panel || {};
        var storedWidth = Number(panelLayout.width);
        var storedHeight = Number(panelLayout.height);
        var hasStoredSize = Number.isFinite(storedWidth) && storedWidth > 0 && Number.isFinite(storedHeight) && storedHeight > 0;

        if (settings.restoreSize && hasStoredSize) {
            container.style.width = storedWidth + 'px';
            container.style.height = storedHeight + 'px';
        }

        var styleSheetSize = getWidgetStyleSheetSize(container);
        var panelWidth = Number.isFinite(storedWidth) && storedWidth > 0 ? storedWidth : Math.round(styleSheetSize.width || 380);
        var panelHeight = Number.isFinite(storedHeight) && storedHeight > 0 ? storedHeight : Math.round(styleSheetSize.height || 520);
        var toggleSize = 52;
        var toggleGap = 8;
        var viewportPadding = 8;
        var toggleLeft = Number(position.left);
        var toggleTop = Number(position.top);
        var maxLeft = Math.max(viewportPadding, window.innerWidth - toggleSize - viewportPadding);
        var maxTop = Math.max(viewportPadding, window.innerHeight - toggleSize - viewportPadding);

        if (Number.isFinite(Number(position.leftRatio))) {
            toggleLeft = viewportPadding + Math.max(0, maxLeft - viewportPadding) * Number(position.leftRatio);
        }

        if (Number.isFinite(Number(position.topRatio))) {
            toggleTop = viewportPadding + Math.max(0, maxTop - viewportPadding) * Number(position.topRatio);
        }

        if (!Number.isFinite(toggleLeft) || !Number.isFinite(toggleTop)) {
            return;
        }

        toggleLeft = Math.round(clampWidgetValue(toggleLeft, viewportPadding, maxLeft));
        toggleTop = Math.round(clampWidgetValue(toggleTop, viewportPadding, maxTop));

        toggleButton.style.left = toggleLeft + 'px';
        toggleButton.style.top = toggleTop + 'px';
        toggleButton.style.right = 'auto';
        toggleButton.style.bottom = 'auto';

        container.style.left = (toggleLeft + toggleSize - panelWidth) + 'px';
        container.style.top = (toggleTop - panelHeight - toggleGap) + 'px';
        container.style.right = 'auto';
        container.style.bottom = 'auto';
    }

    function restoreOffcanvasWidth(settings, layout) {
        var storedWidth = Number(layout.offcanvas && layout.offcanvas.width);

        if (!settings.restoreSize || !Number.isFinite(storedWidth) || storedWidth <= 0) {
            settings.container.style.removeProperty('width');
            return;
        }

        // The same bounds the resizer keeps: never narrower than the minimum, and a strip of the page stays visible.
        var maxWidth = Math.max(settings.offcanvasMinWidth, window.innerWidth - 48);
        settings.container.style.width = Math.round(clampWidgetValue(storedWidth, settings.offcanvasMinWidth, maxWidth)) + 'px';
    }

    // Puts the widget back the way the user left it (floating or docked, open or closed, its size and position) and
    // shows it. It only reads the page and the browser's storage, so it can run the moment the widget's markup is
    // parsed, before the page first paints and long before the chat app loads. Running it again changes nothing.
    function restoreWidgetState(options) {
        var settings = resolveRestoreSettings(options);
        if (!settings || !settings.container || !settings.toggleButton) {
            return null;
        }

        var isOpen = false;
        applyWidgetDisplayMode(settings.container, settings.toggleButton, settings.displayMode, settings.placement);

        try {
            isOpen = localStorage.getItem(settings.openStateKey) === settings.openStateValue;

            var storedLayout = localStorage.getItem(settings.layoutKey);
            var layout = storedLayout ? JSON.parse(storedLayout) || {} : {};

            if (settings.displayMode === WIDGET_DISPLAY_MODE_OFFCANVAS) {
                restoreOffcanvasWidth(settings, layout);
            }
            else {
                restoreFloatingLayout(settings, layout);
            }
        }
        catch (error) {
            console.warn('Failed to restore the widget state.', error);
        }

        applyWidgetOpenState(settings.container, settings.toggleButton, isOpen, settings.iconHtml);

        if (settings.shell) {
            settings.shell.style.visibility = '';
        }

        return { isOpen: isOpen };
    }

    function initialize(options) {
        if (!options) {
            return null;
        }

        var chatConfig = options.chatConfig;
        if (!chatConfig && options.configElementSelector) {
            var configElement = document.querySelector(options.configElementSelector);
            chatConfig = configElement ? parseJsonAttribute(configElement, 'data-config', 'AI chat widget config') : null;
        }

        if (!chatConfig) {
            return null;
        }

        if (options.messageTemplateSelector) {
            var messageTemplate = document.querySelector(options.messageTemplateSelector);
            if (messageTemplate) {
                chatConfig.messageTemplate = messageTemplate.innerHTML;
            }
        }

        if (options.indicatorTemplateSelector) {
            var indicatorTemplate = document.querySelector(options.indicatorTemplateSelector);
            if (indicatorTemplate) {
                chatConfig.indicatorTemplate = indicatorTemplate.innerHTML;
            }
        }

        var shell = document.querySelector(options.shellSelector);
        var widgetContainer = document.querySelector(options.widgetContainerSelector);
        var toggleButton = document.querySelector(options.toggleButtonSelector);
        var closeButton = document.querySelector(options.closeButtonSelector);
        var profileInput = options.inputSelector ? document.querySelector(options.inputSelector) : null;
        var widgetStateName = options.widgetStateName || chatConfig.widget.chatWidgetStateName;
        var widgetOpenStateKey = options.widgetOpenStateKey || (widgetStateName + 'Open');
        var openStateValue = options.openStateValue || 'open';
        var closedStateValue = options.closedStateValue || 'closed';

        chatConfig.widget = chatConfig.widget || {};
        var displayMode = normalizeWidgetDisplayMode(options.displayMode || chatConfig.widget.displayMode);
        var offcanvasPlacement = normalizeWidgetOffcanvasPlacement(options.offcanvasPlacement || chatConfig.widget.offcanvasPlacement);
        chatConfig.widget.displayMode = displayMode;
        chatConfig.widget.offcanvasPlacement = offcanvasPlacement;

        // Applied before the chat app mounts so the panel never paints in the other mode's place first.
        applyWidgetDisplayMode(widgetContainer, toggleButton, displayMode, offcanvasPlacement);

        if (profileInput && options.profile && options.profile.id) {
            profileInput.setAttribute('data-profile-id', options.profile.id);
        }

        // Usually done already, the moment the widget's markup was parsed. Doing it again changes nothing, and it
        // covers a widget added to the page after it loaded.
        var restoredState = restoreWidgetState(Object.assign({}, options, { chatConfig: chatConfig })) || { isOpen: false };

        var widgetApp = window.coreAIChatManager.initialize(chatConfig);
        if (options.applySessionProfilePatch !== false && window.crestAppsAIChat && window.crestAppsAIChat.patchSessionProfileSync) {
            window.crestAppsAIChat.patchSessionProfileSync(widgetApp);
        }

        function updateTtsPlaybackButtons() {
            if (!widgetContainer) {
                return;
            }

            var buttons = widgetContainer.querySelectorAll('[data-tts-message-index]');
            buttons.forEach(function (button) {
                var buttonIndex = Number(button.getAttribute('data-tts-message-index'));
                var isPlaying = buttonIndex === widgetApp.ttsPlayingMessageIndex;
                button.classList.toggle('tts-playing', isPlaying);
                button.setAttribute('title', isPlaying ? 'Pause audio' : 'Read aloud');
            });
        }

        function queueTtsPlaybackButtonUpdate() {
            requestAnimationFrame(updateTtsPlaybackButtons);
        }

        function setWidgetOpen(isOpen) {
            var isCurrentlyOpen = widgetContainer.classList.contains('open');

            if (widgetApp) {
                if (isOpen && !isCurrentlyOpen && typeof widgetApp.syncPanelPositionToToggle === 'function') {
                    widgetApp.syncPanelPositionToToggle();
                }
                else if (!isOpen && isCurrentlyOpen && typeof widgetApp.syncTogglePositionToPanel === 'function') {
                    widgetApp.syncTogglePositionToPanel();
                }
            }

            applyWidgetOpenState(widgetContainer, toggleButton, isOpen, { open: options.openIconHtml, closed: options.closedIconHtml });

            if (isOpen && !isCurrentlyOpen) {
                widgetContainer.classList.add('ai-chat-widget-opening');
            }

            localStorage.setItem(widgetOpenStateKey, isOpen ? openStateValue : closedStateValue);

            // A closed widget has not loaded its messages yet.
            if (isOpen && !isCurrentlyOpen && widgetApp && typeof widgetApp.showHistory === 'function') {
                widgetApp.showHistory();
            }

            if (isOpen && typeof window.renderPendingCharts === 'function') {
                setTimeout(function () { window.renderPendingCharts(); }, 100);
            }
        }

        setWidgetOpen(restoredState.isOpen);

        if (shell) {
            shell.style.visibility = '';
        }

        widgetContainer.addEventListener('animationend', function (event) {
            if (event.target === widgetContainer) {
                widgetContainer.classList.remove('ai-chat-widget-opening');
            }
        });

        if (widgetApp && typeof widgetApp.$watch === 'function') {
            widgetApp.$watch('ttsPlayingMessageIndex', function () {
                queueTtsPlaybackButtonUpdate();
            });
        }

        queueTtsPlaybackButtonUpdate();

        if (toggleButton) {
            toggleButton.addEventListener('click', function () {
                if (toggleButton.dataset.dragSuppressClick === 'true') {
                    toggleButton.dataset.dragSuppressClick = 'false';
                    return;
                }

                setWidgetOpen(!widgetContainer.classList.contains('open'));
            });
        }

        if (closeButton) {
            closeButton.addEventListener('click', function () {
                setWidgetOpen(false);
            });
        }

        return widgetApp;
    }

    function initializeFromElement(element) {
        if (!element || element.dataset.coreAiChatWidgetInitialized === 'true') {
            return element ? element.__coreAIChatWidgetApp || null : null;
        }

        var options = resolveElementOptions(element);
        if (!options) {
            return null;
        }

        var widgetApp = initialize(options);
        if (!widgetApp) {
            return null;
        }

        element.dataset.coreAiChatWidgetInitialized = 'true';
        element.__coreAIChatWidgetApp = widgetApp;

        return widgetApp;
    }

    function scanForAutoInitialization(root) {
        if (!root || typeof root.querySelectorAll !== 'function') {
            return;
        }

        if (typeof root.matches === 'function' && root.matches('[data-coreai-chat-widget-config],[data-coreai-chat-widget-container-selector]')) {
            initializeFromElement(root);
        }

        root.querySelectorAll('[data-coreai-chat-widget-config],[data-coreai-chat-widget-container-selector]').forEach(initializeFromElement);
    }

    function startAutoInitialization() {
        scanForAutoInitialization(document);

        if (typeof MutationObserver === 'undefined') {
            return;
        }

        var observer = new MutationObserver(function (mutations) {
            mutations.forEach(function (mutation) {
                mutation.addedNodes.forEach(function (node) {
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

    // Returns false while the widget's elements are not all in the page yet, so the caller tries again.
    function restoreWidgetFromElement(element) {
        if (element.dataset.coreAiChatWidgetRestored === 'true' || element.dataset.coreAiChatWidgetInitialized === 'true') {
            return true;
        }

        var options = resolveElementOptions(element);
        if (!options) {
            return true;
        }

        if (!restoreWidgetState(options)) {
            return false;
        }

        element.dataset.coreAiChatWidgetRestored = 'true';

        return true;
    }

    // The chat starts once the page and its libraries have loaded, but how the widget looks only needs its markup
    // and the browser's storage. So while the page is parsed, each widget is put back the way the user left it as
    // soon as its markup arrives, before the browser first paints it: a refresh never shows it closed and then
    // opening. This needs the script in the <head>; loaded later, it restores the widgets parsed so far right away.
    function restoreWidgetsWhileLoading() {
        var widgetSelector = '[data-coreai-chat-widget-config],[data-coreai-chat-widget-container-selector]';
        var pending = [];

        function collect(root) {
            if (typeof root.matches === 'function' && root.matches(widgetSelector) && pending.indexOf(root) < 0) {
                pending.push(root);
            }

            root.querySelectorAll(widgetSelector).forEach(function (element) {
                if (pending.indexOf(element) < 0) {
                    pending.push(element);
                }
            });
        }

        function restorePending() {
            pending = pending.filter(function (element) {
                return !restoreWidgetFromElement(element);
            });
        }

        collect(document);
        restorePending();

        if (document.readyState !== 'loading' || typeof MutationObserver === 'undefined') {
            return;
        }

        // Observer callbacks run before the browser renders again, so each widget is restored before it is seen.
        // A widget's settings element can arrive before the elements it names, so it is retried until they exist.
        var observer = new MutationObserver(function (mutations) {
            mutations.forEach(function (mutation) {
                mutation.addedNodes.forEach(function (node) {
                    if (node && node.nodeType === 1) {
                        collect(node);
                    }
                });
            });

            restorePending();
        });

        observer.observe(document.documentElement, {
            childList: true,
            subtree: true,
        });

        document.addEventListener('DOMContentLoaded', function () {
            observer.disconnect();
        }, { once: true });
    }

    restoreWidgetsWhileLoading();

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', startAutoInitialization, { once: true });
    } else {
        startAutoInitialization();
    }

    return {
        initialize: initialize,
        initializeFromElement: initializeFromElement,
        restoreWidgetState: restoreWidgetState,
    };
}();
