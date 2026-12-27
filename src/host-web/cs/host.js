// The web host's page side (Buckminster.Host.Web), imported by HostWeb.Start as the module "buckminster-host". Windows are canvases appended to the page; frames come from the host's Rust half (src/host-web/rust/frames.rs). Page events are pulled, never pushed: listeners append plain records to their platform's queue, and the platform module takes the queue once per pump (ModulePlatformWeb), so no page event re-enters C#. Records are raw: the platform's Rust half does the translation and keeps the state (held keys, modifiers).

// Element ids are minted here, once per page, because the DOM's id namespace is the page's: platforms created one after another (the wasm test host makes one per test) must never mint the same id. Ids are the host's bookkeeping, not a styling hook: a page styles windows through the buckminster-window class.
let nextCanvas = 1;

// The host's default CSS, at zero specificity, so any page rule on the same class replaces it. A window: no focus ring (a focused game would otherwise wear one over its frame), no touch gestures of the browser's (it would take a drag for scrolling or zooming the page, cancelling the touch), and the size it was created at in CSS pixels, so the page decides how big a window is shown, and the window's size follows; the custom properties carry the default and are not a hook either. The render-failure notice: over the whole viewport, the canvases included.
let defaultStyleInstalled = false;

function installDefaultStyle() {
    if (defaultStyleInstalled) {
        return;
    }
    const style = document.createElement('style');
    style.textContent = [
        ':where(canvas.buckminster-window) { display: block; outline: none; touch-action: none; width: var(--buckminster-created-width); height: var(--buckminster-created-height); }',
        ':where(.buckminster-notice) { position: fixed; inset: 0; z-index: 1; overflow: auto; box-sizing: border-box; padding: 2em; background: #fff; color: #000; font: 16px/1.5 system-ui, sans-serif; }',
        ':where(.buckminster-notice pre) { white-space: pre-wrap; }',
    ].join('\n');
    document.head.prepend(style);
    defaultStyleInstalled = true;
}

// Where the browser lacks devicePixelContentBoxSize (Safari), a window's size is its CSS box times the pixel ratio, rounded. On purpose: it can be a pixel off the true device size, the accepted limitation for those browsers. A ratio change that leaves the CSS box alone (zoom, moving between monitors) fires no resize observation there, so the ratio's own listener re-derives the size (attachWindow).
const devicePixelBoxes = typeof ResizeObserverEntry !== 'undefined' && 'devicePixelContentBoxSize' in ResizeObserverEntry.prototype;

function deviceSizeOfCss(cssWidth, cssHeight) {
    return [Math.round(cssWidth * window.devicePixelRatio), Math.round(cssHeight * window.devicePixelRatio)];
}

function deviceSize(entry) {
    if (devicePixelBoxes) {
        const box = entry.devicePixelContentBoxSize[0];
        return [box.inlineSize, box.blockSize];
    }
    const box = entry.contentBoxSize[0];
    return deviceSizeOfCss(box.inlineSize, box.blockSize);
}

// The page's device pixel ratio when a window is created, which C# makes the window's starting scale and sizes its canvas by.
export function pageDevicePixelRatio() {
    return window.devicePixelRatio;
}

// One platform module's page state: its event queue, in the order events happened across all its canvases, and its canvases' observers.
// unattached: the canvases made (createCanvas) but not yet attached (attachWindow), by element id, kept out of the page until their listeners are on them, so nothing the browser sends one on arriving (the mouse's enter, when it arrives under a still pointer) goes unheard: on a threaded build creating and attaching are separate tasks of the page's, with the worker's work between them.
// hidden: whether the page was hidden when last looked at (trackVisibility).
export function createPlatform() {
    const platform = { queue: [], canvases: new Map(), unattached: new Map(), pads: null, hidden: false };
    platform.onVisibility = () => trackVisibility(platform);
    document.addEventListener('visibilitychange', platform.onVisibility);
    return platform;
}

export function destroyPlatform(platform) {
    document.removeEventListener('visibilitychange', platform.onVisibility);
}

// The app is suspended while the page is hidden. Called both as the page hears it change, so a hide and a show between two takes are both told, and at each take, so the frame run as the page hides (frames.rs) finds it whichever listener ran first. A resume goes ahead of what was queued while hidden, for a running app to hear; the Rust half does the rest, taking focus from the windows and giving it back.
function trackVisibility(platform) {
    const hidden = document.visibilityState === 'hidden';
    if (hidden === platform.hidden) {
        return;
    }
    platform.hidden = hidden;
    if (hidden) {
        platform.queue.push({ kind: 'lifecycle', window: '-', suspended: true });
    } else {
        const suspended = platform.queue.findLastIndex((event) => event.kind === 'lifecycle');
        platform.queue.splice(suspended + 1, 0, { kind: 'lifecycle', window: '-', suspended: false });
    }
}

// Takes every event queued since the last take, oldest first, encoded as one string, so a pump crosses to the engine once however many events it carries (on a threaded build every crossing is a round trip to this thread). Records are { kind, window, ... }, window being the window's handle as a decimal string (a handle is 64 bits, past what a number holds exactly): 'resized' (width, height in device pixels, every observation, deduped by the Rust half), 'scale' (scale: the page's devicePixelRatio), 'safearea' (left, top, right, bottom in device pixels, every observation, deduped by the Rust half), 'focus' (focused), 'key' (code, key, pressed, repeat, composing, and the modifiers), 'text' (session, how: typed, commit or paste, and the text), 'preedit' (session, text, hasCursor, cursorStart, cursorEnd in UTF-16 units), 'delete' (backward), 'mouse' (a position, pointer: the pointer event it came from, 'down', 'up' or 'move', button: the DOM's changed button or -1, buttons: the DOM mask, and the modifiers), 'crossed' (over), 'wheel' (a position, deltaX, deltaY, deltaMode, and the modifiers), 'cancel', 'touch' (a position, pointerId: the DOM's, touch: the pointer event it came from, 'down', 'move', 'up' or 'cancel'), 'semantics' (active), 'action' (node, a mirrored node's id as a decimal string, action, number, text), and, with '-' for the window since a pad addresses none, 'pad' (index, id, mapping, buttons and axes: arrays of values) and 'padgone' (index), and, as '-' too, 'lifecycle' (suspended). A position is x, y in CSS pixels from the canvas's content box, with that box's cssWidth and cssHeight and its size in device pixels as last observed (deviceWidth, deviceHeight); the platform's Rust half scales it. A canvas under a CSS transform is not accounted for. The encoding, and each kind's field order, is the Rust half's (web_events_push in src/host-web/rust/lib.rs): a line per record, tab-separated, booleans as 0 or 1, strings percent-encoded.
const recordFields = {
    resized: ['width', 'height'],
    scale: ['scale'],
    safearea: ['left', 'top', 'right', 'bottom'],
    focus: ['focused'],
    key: ['code', 'key', 'pressed', 'repeat', 'composing', 'shift', 'control', 'alt', 'meta'],
    text: ['session', 'how', 'text'],
    preedit: ['session', 'text', 'hasCursor', 'cursorStart', 'cursorEnd'],
    delete: ['backward'],
    mouse: ['x', 'y', 'cssWidth', 'cssHeight', 'deviceWidth', 'deviceHeight', 'pointer', 'button', 'buttons', 'shift', 'control', 'alt', 'meta'],
    crossed: ['over'],
    wheel: ['x', 'y', 'cssWidth', 'cssHeight', 'deviceWidth', 'deviceHeight', 'wheelDeltaX', 'wheelDeltaY', 'shift', 'control', 'alt', 'meta'],
    cancel: [],
    touch: ['x', 'y', 'cssWidth', 'cssHeight', 'deviceWidth', 'deviceHeight', 'pointerId', 'touch'],
    semantics: ['active'],
    action: ['node', 'action', 'number', 'text'],
    pad: ['index', 'id', 'mapping', 'buttons', 'axes'],
    padgone: ['index'],
    lifecycle: ['suspended'],
};

function encodeField(value) {
    if (typeof value === 'boolean') {
        return value ? '1' : '0';
    }
    if (typeof value === 'string') {
        return encodeURIComponent(value);
    }
    if (Array.isArray(value)) {
        return value.map(String).join(',');
    }
    return String(value);
}

export function takeEvents(platform) {
    trackVisibility(platform);
    const events = platform.queue;
    platform.queue = [];
    return events.map((event) => [event.kind, event.window, ...recordFields[event.kind].map((name) => encodeField(event[name]))].join('\t')).join('\n');
}

// A window's canvas, made for attachWindow to put in the page, returning its element id: a backing store of width x height device pixels, the unit Window.Width/Height use on every host, shown by default at cssWidth x cssHeight CSS pixels, which the caller derives from the window's requested size and the device pixel ratio so the two agree and the canvas is sharp on high-DPI screens. Its size afterwards is whatever the page shows it at, reported as resizes; the backing store is the render surface's to set (its Configure), never the host's, so a page's CSS must give the canvas a definite size: an auto-sized canvas takes its size from the backing store, which a window reconfigured on every resize would then grow without end. `thread` is the emscripten thread the platform runs on when that is a worker, which the canvas is handed to (library_buckminster_host_web.js transferCanvas), or 0 when it is this page's thread, which keeps the canvas; set up before the handover, since the page can't size or draw a canvas it has handed over.
export function createCanvas(platform, width, height, cssWidth, cssHeight, thread) {
    installDefaultStyle();
    const canvas = document.createElement('canvas');
    const id = `buckminster-window-${nextCanvas}`;
    nextCanvas += 1;
    canvas.id = id;
    canvas.className = 'buckminster-window';
    canvas.width = width;
    canvas.height = height;
    canvas.style.setProperty('--buckminster-created-width', `${cssWidth}px`);
    canvas.style.setProperty('--buckminster-created-height', `${cssHeight}px`);
    // Focusable, so key events reach it and a press focuses it; keys go to the focused canvas, as they go to the focused window on desktop.
    canvas.tabIndex = 0;
    if (thread !== 0) {
        globalThis.buckminsterHostWeb.transferCanvas(canvas, thread);
    }
    platform.unattached.set(id, canvas);
    return id;
}

// Starts a canvas's events, once its window has a handle for them to carry, puts it in the page, and gives it focus, as a new window takes focus on desktop.
export function attachWindow(platform, id, handle) {
    const canvas = platform.unattached.get(id);
    platform.unattached.delete(id);
    const queue = (event) => {
        platform.queue.push({ window: handle, ...event });
    };
    // The canvas's size in device pixels as last observed, for turning positions between CSS and device pixels; every observation goes to the Rust half, which reports only a change.
    let observed = [canvas.width, canvas.height];
    // Its CSS box as last observed, from which the Safari fallback re-derives the device size when only the ratio changes.
    let observedCss = null;
    // What the browser says a notch, a rounded corner or a home indicator may cover, which only a page that asks for the whole screen (viewport-fit=cover) is given: the height of an element out of sight for each edge, since script can't read env() itself. One each, so an inset that only changes sides, as when a phone is turned right round, is still seen to change.
    const probes = {};
    for (const edge of ['left', 'top', 'right', 'bottom']) {
        const probe = document.createElement('div');
        probe.className = 'buckminster-safe-area';
        probe.dataset.edge = edge;
        probe.setAttribute('aria-hidden', 'true');
        probe.style.cssText = `position: fixed; left: 0; top: 0; width: 0; height: env(safe-area-inset-${edge}, 0px); visibility: hidden; pointer-events: none;`;
        document.body.appendChild(probe);
        probes[edge] = probe;
    }
    // The page's insets as they reach into the canvas, wherever the page puts it. A canvas moved without a resize (a scrolled page) keeps the last.
    const reportSafeArea = () => {
        const box = contentBox();
        const ratio = window.devicePixelRatio;
        // Rounded up, so what is safe stays so, but not for a float's last digits.
        const inset = (edge, clear) => Math.ceil(Math.max(0, probes[edge].getBoundingClientRect().height - clear) * ratio - 0.001);
        queue({
            kind: 'safearea',
            left: inset('left', box.left),
            top: inset('top', box.top),
            right: inset('right', document.documentElement.clientWidth - box.left - box.cssWidth),
            bottom: inset('bottom', window.innerHeight - box.top - box.cssHeight),
        });
    };
    const safeAreaObserver = new ResizeObserver(reportSafeArea);
    Object.values(probes).forEach((probe) => safeAreaObserver.observe(probe));
    const observer = new ResizeObserver((entries) => {
        const entry = entries[entries.length - 1];
        observedCss = [entry.contentBoxSize[0].inlineSize, entry.contentBoxSize[0].blockSize];
        observed = deviceSize(entry);
        // Ahead of the size, as everywhere.
        reportSafeArea();
        queue({ kind: 'resized', width: observed[0], height: observed[1] });
    });
    observer.observe(canvas, devicePixelBoxes ? { box: 'device-pixel-content-box' } : {});
    // The page's device pixel ratio is the window's display scale (never the canvas's own measured CSS-to-device ratio, which rounding jitters on every resize). A media query matching the current ratio stops matching when it changes, so each change re-arms the listener at the new ratio.
    let ratioQuery = null;
    // The scale goes first, as everywhere: a size change follows the scale change that caused it.
    const onRatioChange = () => {
        watchRatio();
        // In device pixels, so the ratio changes it.
        reportSafeArea();
        if (!devicePixelBoxes && observedCss !== null) {
            observed = deviceSizeOfCss(observedCss[0], observedCss[1]);
            queue({ kind: 'resized', width: observed[0], height: observed[1] });
        }
    };
    const watchRatio = () => {
        queue({ kind: 'scale', scale: window.devicePixelRatio });
        ratioQuery = window.matchMedia(`(resolution: ${window.devicePixelRatio}dppx)`);
        ratioQuery.addEventListener('change', onRatioChange, { once: true });
    };
    watchRatio();
    const stopRatio = () => {
        ratioQuery.removeEventListener('change', onRatioChange);
    };
    // The window's text agent: a hidden textarea that holds focus while something in the window is editing text, so the browser's IME, its text events and its paste chord work (Flutter's approach). It mirrors the field's committed text and selection as the engine last pushed them (setTextInput), sits at the field's caret so the IME's candidates appear there, and is the window as far as focus goes: the window is focused while the canvas or the textarea is.
    const agent = document.createElement('textarea');
    agent.className = 'buckminster-text-agent';
    agent.setAttribute('autocomplete', 'off');
    agent.setAttribute('autocorrect', 'off');
    agent.setAttribute('autocapitalize', 'off');
    agent.spellcheck = false;
    agent.tabIndex = -1;
    agent.style.cssText = 'position: fixed; left: 0; top: 0; width: 1px; height: 1px; opacity: 0; border: 0; padding: 0; margin: 0; resize: none; overflow: hidden; white-space: pre; pointer-events: none;';
    document.body.appendChild(agent);
    const text = { agent, state: null, composing: false, compositionSession: '0' };
    // The window's accessibility mirror (applySemantics): made on the first update, and always on, since a page can't tell whether a screen reader runs.
    const mirror = { container: null, elements: new Map(), records: new Map(), root: null, focus: null, focusFirst: false, focusLast: false, following: false };
    let focused = false;
    // The window is focused while its canvas, its textarea or any element of its mirror is, and the page has the browser's focus: a page whose browser window is in the background keeps its active element, as a desktop app in the background doesn't keep focus.
    const ownsFocus = () => {
        const active = document.activeElement;
        return document.hasFocus() && (active === canvas || active === agent || (mirror.container !== null && mirror.container.contains(active)));
    };
    const focusChanged = () => {
        const now = ownsFocus();
        if (now !== focused) {
            focused = now;
            queue({ kind: 'focus', focused: now });
        }
    };
    const session = () => {
        return text.state ? text.state.session : '0';
    };
    const modifiers = (event) => {
        return { shift: event.shiftKey, control: event.ctrlKey, alt: event.altKey, meta: event.metaKey };
    };
    const queueKey = (event, pressed, composing) => {
        queue({ kind: 'key', code: event.code, key: event.key, pressed, repeat: event.repeat, composing, ...modifiers(event) });
    };
    // A key that types one character, with nothing held that makes it a command. The command rule is buckminster_input::modifiers::is_command's (Control without Alt, which with it is Windows' AltGr, or Meta), mirrored here.
    const printable = (event) => {
        return [...event.key].length === 1 && !(event.ctrlKey && !event.altKey) && !event.metaKey;
    };
    // The chord that pastes on this platform: the browser's, so the textarea takes it.
    const pasteChord = (event) => {
        return event.code === 'KeyV' && !event.altKey && (navigator.platform.startsWith('Mac') ? event.metaKey : event.ctrlKey);
    };
    // Tab, or Shift+Tab, when Next, or Previous, would find nothing in the topmost navigation scope (the engine pushed that with the focus): the browser takes it, so focus can leave the window for the rest of the page rather than being trapped in it. Seen neither by the engine nor, after the browser moves focus away, at its release.
    const tabLeaves = (event) => {
        return mirror.container !== null && event.key === 'Tab' && !event.ctrlKey && !event.altKey && !event.metaKey && (event.shiftKey ? mirror.focusFirst : mirror.focusLast);
    };
    // On the canvas, every key's default action is blocked (Godot's choice): the game gets arrows, Space and Tab without the page scrolling or moving focus, at the cost of the browser shortcuts a page may block (F5, Ctrl+R). A printable key's text is reported too, as desktop reports a key's text: typing that starts a session arrives before the textarea has focus. The mirror's elements keep the same policy.
    const onCanvasKey = (pressed) => (event) => {
        if (event.target === agent || (pressed && tabLeaves(event))) {
            return;
        }
        event.preventDefault();
        queueKey(event, pressed, false);
        if (pressed && printable(event)) {
            queue({ kind: 'text', session: session(), how: 'typed', text: event.key });
        }
    };
    canvas.addEventListener('keydown', onCanvasKey(true));
    canvas.addEventListener('keyup', onCanvasKey(false));
    // On the textarea, a key the IME is composing with is its own (reported, marked, and dropped beyond); a printable key, a dead key and the paste chord do their default, whose text comes back as input events; everything else is blocked and reported, as on the canvas.
    const onAgentKey = (pressed) => (event) => {
        const composing = event.isComposing || event.keyCode === 229 || text.composing;
        if (!composing && pressed && tabLeaves(event)) {
            return;
        }
        if (!composing && !printable(event) && !pasteChord(event) && event.key !== 'Dead') {
            event.preventDefault();
        }
        queueKey(event, pressed, composing);
    };
    agent.addEventListener('keydown', onAgentKey(true));
    agent.addEventListener('keyup', onAgentKey(false));
    agent.addEventListener('beforeinput', (event) => {
        switch (event.inputType) {
            case 'insertText':
                queue({ kind: 'text', session: session(), how: 'typed', text: event.data || '' });
                break;
            case 'insertFromPaste':
                queue({ kind: 'text', session: session(), how: 'paste', text: event.dataTransfer ? event.dataTransfer.getData('text/plain') : (event.data || '') });
                break;
            // Only a keyboard that sends no key (Android's) gets here: deleting keys are blocked and reported as keys.
            case 'deleteContentBackward':
                queue({ kind: 'delete', backward: true });
                break;
            case 'deleteContentForward':
                queue({ kind: 'delete', backward: false });
                break;
            default:
                break;
        }
    });
    // A composition is stamped with the session it started in, so what it sends after the engine moved on (setTextInput ends it) is recognizably stale.
    agent.addEventListener('compositionstart', () => {
        text.composing = true;
        text.compositionSession = session();
    });
    agent.addEventListener('compositionupdate', (event) => {
        const data = event.data || '';
        queue({ kind: 'preedit', session: text.compositionSession, text: data, hasCursor: false, cursorStart: 0, cursorEnd: 0 });
    });
    agent.addEventListener('compositionend', (event) => {
        text.composing = false;
        queue({ kind: 'text', session: text.compositionSession, how: 'commit', text: event.data || '' });
    });
    // The browser window coming and going: its focused element sees a blur and a focus too, which these back up.
    const onPageBlur = () => setTimeout(focusChanged, 0);
    window.addEventListener('focus', focusChanged);
    window.addEventListener('blur', onPageBlur);
    const stopPageFocus = () => {
        window.removeEventListener('focus', focusChanged);
        window.removeEventListener('blur', onPageBlur);
    };
    canvas.addEventListener('focus', focusChanged);
    agent.addEventListener('focus', focusChanged);
    // Focus moving between the canvas, the textarea and the mirror passes through none of them, so the change is judged once the move is over.
    canvas.addEventListener('blur', () => setTimeout(focusChanged, 0));
    agent.addEventListener('blur', () => setTimeout(focusChanged, 0));
    // The mirror's events, once it exists: its keys as the canvas's, assistive tech moving focus to an element (not the engine's own focus following, which `following` marks), and activating one.
    const attachMirror = (container) => {
        container.addEventListener('keydown', onCanvasKey(true));
        container.addEventListener('keyup', onCanvasKey(false));
        container.addEventListener('focusin', (event) => {
            focusChanged();
            const node = event.target.dataset ? event.target.dataset.node : undefined;
            if (!mirror.following && node !== undefined && node !== mirror.focus) {
                queue({ kind: 'action', node, action: 'focus', number: 0, text: '' });
            }
        });
        container.addEventListener('focusout', () => setTimeout(focusChanged, 0));
        container.addEventListener('click', (event) => {
            const element = event.target.closest('[data-node]');
            if (element === null || element === container) {
                return;
            }
            const actions = mirror.records.get(element.dataset.node)?.actions || [];
            const action = actions.includes('click') ? 'click' : (actions.includes('focus') ? 'focus' : null);
            if (action !== null) {
                queue({ kind: 'action', node: element.dataset.node, action, number: 0, text: '' });
            }
        });
    };
    // Where DOM focus belongs while the window has it: the textarea while a field is editing, else the mirror's element for the engine's focus, else the canvas.
    const focusTarget = () => {
        if (text.state) {
            return agent;
        }
        const element = mirror.focus !== null ? mirror.elements.get(mirror.focus) : undefined;
        return element !== undefined && element.hasAttribute('tabindex') ? element : canvas;
    };
    // The mouse, as the pointer events of a mouse or a pen, and touch, as a finger's, never as the mouse: the mouse events a browser makes up after a tap are not pointer events, so nothing here hears them. Every default is blocked here too: text selection, middle-click autoscroll, the context menu and page scrolling.
    // The content box, measured once per DOM event, and the position of one sample in it.
    const contentBox = () => {
        const style = getComputedStyle(canvas);
        const rect = canvas.getBoundingClientRect();
        return {
            left: rect.left + canvas.clientLeft + parseFloat(style.paddingLeft),
            top: rect.top + canvas.clientTop + parseFloat(style.paddingTop),
            cssWidth: canvas.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight),
            cssHeight: canvas.clientHeight - parseFloat(style.paddingTop) - parseFloat(style.paddingBottom),
        };
    };
    const position = (box, event) => {
        return { x: event.clientX - box.left, y: event.clientY - box.top, cssWidth: box.cssWidth, cssHeight: box.cssHeight, deviceWidth: observed[0], deviceHeight: observed[1] };
    };
    const isMouse = (event) => {
        return event.pointerType === 'mouse' || event.pointerType === 'pen';
    };
    // `pointer` names the pointer event, 'down', 'up' or 'move', since the Rust half takes which way a button went from it (its PointerEvent).
    const onMouse = (event, pointer) => {
        if (!isMouse(event)) {
            return;
        }
        const box = contentBox();
        // Chrome sends one pointermove per frame; the samples it merged into it are every motion the device reported, as desktop gets them. A button change (a chord's, on a pointermove) is the event's own, after its samples.
        const samples = event.type === 'pointermove' && event.getCoalescedEvents ? event.getCoalescedEvents() : [];
        for (const sample of samples) {
            queue({ kind: 'mouse', ...position(box, sample), pointer: 'move', button: -1, buttons: sample.buttons, ...modifiers(sample) });
        }
        if (samples.length === 0 || event.button !== -1) {
            queue({ kind: 'mouse', ...position(box, event), pointer, button: event.button, buttons: event.buttons, ...modifiers(event) });
        }
    };
    const isTouch = (event) => {
        return event.pointerType === 'touch';
    };
    const onTouch = (event, touch) => {
        queue({ kind: 'touch', ...position(contentBox(), event), pointerId: event.pointerId, touch });
    };
    canvas.addEventListener('pointerdown', (event) => {
        if (isTouch(event)) {
            // The focus a touch gives comes with the default blocked here, as a press's does. The browser itself keeps a finger's events coming to the element it touched.
            event.preventDefault();
            focusTarget().focus({ preventScroll: true });
            onTouch(event, 'down');
            return;
        }
        if (!isMouse(event)) {
            return;
        }
        event.preventDefault();
        // Blocking the default blocks the focus a press gives, so it is given here (to the textarea while a field is editing, so the press doesn't end the IME's session, and to the mirror's element for the engine's focus, so assistive tech doesn't lose its place); and the canvas keeps the pointer until the last button is up, as a desktop window does.
        focusTarget().focus({ preventScroll: true });
        canvas.setPointerCapture(event.pointerId);
        onMouse(event, 'down');
    });
    // Blocked on release too: that's when Chrome takes the back and forward buttons as history navigation.
    canvas.addEventListener('pointerup', (event) => {
        if (isTouch(event)) {
            event.preventDefault();
            onTouch(event, 'up');
            return;
        }
        if (!isMouse(event)) {
            return;
        }
        event.preventDefault();
        onMouse(event, 'up');
    });
    canvas.addEventListener('pointermove', (event) => {
        if (isTouch(event)) {
            onTouch(event, 'move');
            return;
        }
        onMouse(event, 'move');
    });
    const onCancel = (event) => {
        if (isTouch(event)) {
            // Also after every lift, whose contact is over by then. The position is no use: a cancel reports 0, 0.
            onTouch(event, 'cancel');
        } else if (isMouse(event)) {
            queue({ kind: 'cancel' });
        }
    };
    canvas.addEventListener('pointercancel', onCancel);
    // Also after every last release, when nothing is held any more and it releases nothing.
    canvas.addEventListener('lostpointercapture', onCancel);
    const onCrossed = (over) => (event) => {
        if (isMouse(event)) {
            queue({ kind: 'crossed', over });
        }
    };
    canvas.addEventListener('pointerenter', onCrossed(true));
    canvas.addEventListener('pointerleave', onCrossed(false));
    canvas.addEventListener('wheel', (event) => {
        event.preventDefault();
        // The legacy wheelDelta, 120 to a notch on every browser, where the standard deltas' units and scale differ by browser and platform (src/host-web/rust/lib.rs wheel_notches).
        queue({ kind: 'wheel', ...position(contentBox(), event), wheelDeltaX: event.wheelDeltaX, wheelDeltaY: event.wheelDeltaY, ...modifiers(event) });
    }, { passive: false });
    canvas.addEventListener('contextmenu', (event) => {
        event.preventDefault();
    });
    platform.canvases.set(id, { observer, safeAreaObserver, probes, stopRatio, stopPageFocus, text, canvas, contentBox, size: () => observed, mirror, attachMirror, focusTarget, ownsFocus });
    // Into the page only now that every listener is on it (createPlatform's unattached), where a window's canvas has always gone: before its text agent.
    agent.before(canvas);
    canvas.focus({ preventScroll: true });
    queue({ kind: 'semantics', active: true });
}

export function removeCanvas(platform, id) {
    const entry = platform.canvases.get(id);
    entry.observer.disconnect();
    entry.safeAreaObserver.disconnect();
    Object.values(entry.probes).forEach((probe) => probe.remove());
    entry.stopRatio();
    entry.stopPageFocus();
    entry.text.agent.remove();
    if (entry.mirror.container !== null) {
        entry.mirror.container.remove();
    }
    platform.canvases.delete(id);
    entry.canvas.remove();
}

// The field being edited in a window, from the engine once per change (Window.SetTextInput), or nothing (active false). The textarea mirrors its text and selection, except while the IME composes, when the textarea's own state is the composition's; it moves to the caret (window device pixels, shown at the canvas's CSS scale), and takes focus from the canvas, never from elsewhere on the page. Ending, it hands focus back to the canvas. On a threaded build this runs a pump after the engine decided it, which the listeners above tolerate.
export function setTextInput(platform, id, active, session, value, selectionStart, selectionEnd, caretX, caretY, caretHeight) {
    const entry = platform.canvases.get(id);
    const text = entry.text;
    const agent = text.agent;
    // A new session (editing moved, the app replaced the text) ends a composition in flight: blurring ends it, and its end goes out stamped with the old session, which the engine drops.
    if (text.composing && (!active || !text.state || text.state.session !== session)) {
        agent.blur();
        if (active) {
            agent.focus({ preventScroll: true });
        }
    }
    if (!active) {
        text.state = null;
        rehost(entry);
        if (document.activeElement === agent) {
            entry.focusTarget().focus({ preventScroll: true });
        }
        return;
    }
    text.state = { session };
    if (!text.composing) {
        agent.value = value;
        agent.setSelectionRange(selectionStart, selectionEnd);
    }
    // From the window's device pixels to the page's, through the content box and the size last observed, as the mouse's positions go the other way.
    const box = entry.contentBox();
    const [deviceWidth, deviceHeight] = entry.size();
    const cssPerDeviceX = deviceWidth > 0 ? box.cssWidth / deviceWidth : 1;
    const cssPerDeviceY = deviceHeight > 0 ? box.cssHeight / deviceHeight : 1;
    agent.style.left = `${box.left + caretX * cssPerDeviceX}px`;
    agent.style.top = `${box.top + caretY * cssPerDeviceY}px`;
    agent.style.height = `${Math.max(1, caretHeight * cssPerDeviceY)}px`;
    rehost(entry);
    if (entry.ownsFocus() && document.activeElement !== agent) {
        agent.focus({ preventScroll: true });
    }
}

// Where the textarea lives: inside the mirror's element for the field being edited, so assistive tech finds the editor where the field is, or beside the canvas. One element either way, so editing has one code path. Moving a focused element blurs it, so it is focused again straight after, before the window's focus check runs.
function rehost(entry) {
    const agent = entry.text.agent;
    const mirror = entry.mirror;
    const field = entry.text.state && mirror.focus !== null ? mirror.elements.get(mirror.focus) : undefined;
    const host = field !== undefined && mirror.records.get(mirror.focus)?.role === 'textbox' ? field : document.body;
    if (agent.parentElement === host) {
        tabStop(entry);
        return;
    }
    const hadFocus = document.activeElement === agent;
    host.appendChild(agent);
    if (hadFocus) {
        agent.focus({ preventScroll: true });
    }
    if (host === document.body) {
        agent.removeAttribute('aria-label');
        agent.removeAttribute('aria-multiline');
    }
    for (const [node, element] of mirror.elements) {
        const record = mirror.records.get(node);
        if (record !== undefined && record.role === 'textbox') {
            describeTextbox(element, record, agent);
        }
    }
    tabStop(entry);
}

// A text field's element: a textbox showing the field's text, or, while it hosts the textarea, a plain box around it, the textarea being the textbox, with the field's name.
// One element of the window is in the page's tab order, so Tab from the page enters where the engine's focus is: that focus's element (or the textarea editing it), or the canvas when nothing has focus. The canvas leaves the order while the mirror holds the focus, as it is hidden from assistive tech then.
function tabStop(entry) {
    const target = entry.focusTarget();
    entry.canvas.tabIndex = target === entry.canvas ? 0 : -1;
    for (const element of entry.mirror.elements.values()) {
        if (element.hasAttribute('tabindex')) {
            element.tabIndex = element === target ? 0 : -1;
        }
    }
    entry.text.agent.tabIndex = target === entry.text.agent ? 0 : -1;
}

function describeTextbox(element, record, agent) {
    for (const child of [...element.childNodes]) {
        if (child.nodeType === Node.TEXT_NODE) {
            child.remove();
        }
    }
    if (agent.parentElement === element) {
        element.setAttribute('role', 'none');
        element.removeAttribute('aria-multiline');
        setAttribute(agent, 'aria-label', record.label);
        agent.setAttribute('aria-multiline', String(record.multiline));
        return;
    }
    element.setAttribute('aria-multiline', String(record.multiline));
    element.setAttribute('role', 'textbox');
    element.prepend(document.createTextNode(record.value));
}

function setAttribute(element, name, value) {
    if (value === '' || value === null || value === undefined) {
        element.removeAttribute(name);
    } else {
        element.setAttribute(name, String(value));
    }
}

// One mirrored node's record, as web_semantics_encode (src/host-web/rust/semantics.rs) writes it.
function parseNode(fields) {
    const [id, role, multiline, label, description, value, testId, hasRange, rangeValue, min, max, step, toggled, expanded, selected, disabled, level, actions, clips, x, y, width, height, children] = fields;
    return {
        id,
        role,
        multiline: multiline === '1',
        label: decodeURIComponent(label),
        description: decodeURIComponent(description),
        value: decodeURIComponent(value),
        testId: decodeURIComponent(testId),
        range: hasRange === '1' ? { value: Number(rangeValue), min: Number(min), max: Number(max), step: Number(step) } : null,
        toggled,
        expanded,
        selected: selected === '1',
        disabled: disabled === '1',
        level: Number(level),
        actions: actions === '' ? [] : actions.split(','),
        clips: clips === '1',
        x: Number(x),
        y: Number(y),
        width: Number(width),
        height: Number(height),
        children: children === '' ? [] : children.split(','),
    };
}

// A node's element, as its record says: its ARIA role and states, and its box, from its parent's top-left, in CSS pixels.
function describe(element, record, cssPerDevice, isRoot) {
    element.dataset.node = record.id;
    if (!isRoot && record.role !== 'textbox') {
        setAttribute(element, 'role', record.role);
    }
    setAttribute(element, 'aria-label', record.role === '' && !isRoot ? '' : record.label);
    setAttribute(element, 'aria-description', record.description);
    setAttribute(element, 'aria-valuenow', record.range ? record.range.value : '');
    setAttribute(element, 'aria-valuemin', record.range ? record.range.min : '');
    setAttribute(element, 'aria-valuemax', record.range ? record.range.max : '');
    setAttribute(element, 'aria-valuetext', record.range ? record.value : '');
    setAttribute(element, 'aria-checked', record.toggled);
    setAttribute(element, 'aria-expanded', record.expanded === '' ? '' : String(record.expanded === '1'));
    setAttribute(element, 'aria-selected', record.selected ? 'true' : '');
    setAttribute(element, 'aria-disabled', record.disabled ? 'true' : '');
    setAttribute(element, 'aria-level', record.level > 0 ? record.level : '');
    setAttribute(element, 'data-testid', record.testId);
    if (record.actions.includes('focus')) {
        element.tabIndex = -1;
    } else {
        element.removeAttribute('tabindex');
    }
    // Static text reads as its text; anything else carries none of its own, whatever it was before.
    for (const child of [...element.childNodes]) {
        if (child.nodeType === Node.TEXT_NODE) {
            child.remove();
        }
    }
    if (record.role === '' && !isRoot && record.children.length === 0) {
        element.prepend(document.createTextNode(record.value));
    }
    if (!isRoot) {
        element.style.cssText = `position: absolute; left: ${record.x * cssPerDevice}px; top: ${record.y * cssPerDevice}px; width: ${record.width * cssPerDevice}px; height: ${record.height * cssPerDevice}px; margin: 0; padding: 0; overflow: ${record.clips ? 'hidden' : 'visible'};`;
    }
}

// A change to a window's semantics, from the engine (Window semantics, web_semantics_encode's form): each listed node replaces its old self, a node leaves when its parent is listed without it (with everything beneath it), and the focus comes with every update. The mirror is a tree of elements beside the canvas, one per node, nested as the nodes are and placed over what they show, carrying ARIA roles and states; the canvas is hidden from assistive tech meanwhile. DOM focus follows the engine's focus while the window has focus, and assistive tech moving it, or activating an element, is reported back.
export function applySemantics(platform, id, update) {
    const entry = platform.canvases.get(id);
    const mirror = entry.mirror;
    // Read before anything moves: removing a focused element drops focus to the page for a moment.
    const hadFocus = entry.ownsFocus();
    const lines = update.split('\n');
    const [kind, root, focus, focusFirst, focusLast] = lines[0].split('\t');
    if (kind !== 'update') {
        throw new Error(`semantics: not an update: ${lines[0]}`);
    }
    if (mirror.container === null) {
        const container = document.createElement('div');
        container.className = 'buckminster-semantics';
        entry.canvas.after(container);
        entry.canvas.setAttribute('aria-hidden', 'true');
        mirror.container = container;
        entry.attachMirror(container);
    }
    if (mirror.root !== root) {
        mirror.root = root;
        mirror.elements.set(root, mirror.container);
    }
    const box = entry.contentBox();
    const [deviceWidth] = entry.size();
    const cssPerDevice = deviceWidth > 0 ? box.cssWidth / deviceWidth : 1;
    const listed = [];
    for (const line of lines.slice(1)) {
        const fields = line.split('\t');
        if (fields[0] !== 'node') {
            throw new Error(`semantics: not a node: ${line}`);
        }
        const record = parseNode(fields.slice(1));
        let element = mirror.elements.get(record.id);
        if (element === undefined) {
            element = document.createElement('div');
            mirror.elements.set(record.id, element);
        }
        const old = mirror.records.get(record.id);
        mirror.records.set(record.id, record);
        listed.push({ record, element, old });
    }
    // What left: children a listed node had and no listed node has now, with everything beneath them.
    const kept = new Set(listed.flatMap(({ record }) => record.children));
    const removed = [];
    for (const { old } of listed) {
        for (const child of old ? old.children : []) {
            if (!kept.has(child)) {
                removed.push(child);
            }
        }
    }
    while (removed.length > 0) {
        const gone = removed.pop();
        // Moved under another listed node, not removed.
        if (kept.has(gone)) {
            continue;
        }
        const record = mirror.records.get(gone);
        const element = mirror.elements.get(gone);
        if (element !== undefined && element.contains(entry.text.agent)) {
            const hadFocus = document.activeElement === entry.text.agent;
            document.body.appendChild(entry.text.agent);
            if (hadFocus) {
                entry.text.agent.focus({ preventScroll: true });
            }
        }
        if (element !== undefined && element !== mirror.container) {
            element.remove();
        }
        mirror.elements.delete(gone);
        mirror.records.delete(gone);
        removed.push(...(record ? record.children : []));
    }
    for (const { record, element } of listed) {
        const isRoot = record.id === root;
        describe(element, record, cssPerDevice, isRoot);
        // In order, moving only what is out of place, so a new sibling never moves (and blurs, ending a composition in) the element holding focus.
        const wanted = record.children.map((child) => mirror.elements.get(child)).filter((child) => child !== undefined);
        const active = document.activeElement;
        for (const child of [...element.children]) {
            if (child !== entry.text.agent && !wanted.includes(child)) {
                child.remove();
            }
        }
        let next = element.firstElementChild;
        for (const child of wanted) {
            if (next === entry.text.agent) {
                next = next.nextElementSibling;
            }
            if (child === next) {
                next = next.nextElementSibling;
            } else {
                element.insertBefore(child, next);
            }
        }
        if (active !== document.activeElement && active instanceof HTMLElement && active.isConnected) {
            active.focus({ preventScroll: true });
        }
        if (record.role === 'textbox') {
            describeTextbox(element, record, entry.text.agent);
        }
    }
    // Placed at every update, so a page that scrolled or moved the canvas meanwhile is caught up with.
    const rootRecord = mirror.records.get(root);
    if (rootRecord !== undefined) {
        mirror.container.style.cssText = `position: fixed; left: ${box.left + rootRecord.x * cssPerDevice}px; top: ${box.top + rootRecord.y * cssPerDevice}px; width: ${rootRecord.width * cssPerDevice}px; height: ${rootRecord.height * cssPerDevice}px; margin: 0; padding: 0; pointer-events: none; opacity: 0; overflow: visible;`;
    }
    mirror.focus = focus;
    mirror.focusFirst = focusFirst === '1';
    mirror.focusLast = focusLast === '1';
    rehost(entry);
    tabStop(entry);
    // The engine's focus, followed while the window has focus; the focus event it raises is the engine's own, not a request.
    if (hadFocus) {
        const target = entry.focusTarget();
        if (document.activeElement !== target) {
            mirror.following = true;
            target.focus({ preventScroll: true });
            mirror.following = false;
        }
    }
}

// Puts text on the clipboard, from the keystroke that copied, whose user activation the write still has a pump later. A refusal (no activation left, a denied permission) is reported on the console, and the copy is lost.
export function writeClipboard(text) {
    navigator.clipboard.writeText(text).catch((error) => {
        console.warn(`copying to the clipboard failed: ${error}`);
    });
}

// Starts or stops sampling the pads (IPlatformGamepads). While started, every animation frame of this page reads navigator.getGamepads() and queues a 'pad' record for each pad whose data changed since the last sample (the browser stamps every change) and a 'padgone' for each index that emptied; the Rust half turns them into pad records at the next pump. Sampling on the page's own frames rather than at each pump keeps taps longer than a frame, whatever the pump's cadence (on a threaded build the engine's frames run in a worker, and the Gamepad API exists only in the page). A browser shows no pad until a button is pressed or a stick moved on it, and updates none in a hidden page.
export function setGamepads(platform, started) {
    if (!started) {
        if (platform.pads !== null) {
            cancelAnimationFrame(platform.pads.frame);
            platform.pads = null;
        }
        // Samples not yet taken belong to the stopped pads; a later start reports what's present afresh.
        platform.queue = platform.queue.filter((event) => event.kind !== 'pad' && event.kind !== 'padgone');
        return;
    }
    if (platform.pads !== null) {
        return;
    }
    const pads = { frame: 0, known: new Map() };
    platform.pads = pads;
    const sample = () => {
        if (platform.pads !== pads) {
            return;
        }
        let present;
        try {
            // Absent where the browser offers no Gamepad API; refused under a Permissions-Policy without gamepad.
            present = navigator.getGamepads();
        } catch (error) {
            console.error(`buckminster: the page can't read gamepads, so it reports none (${error})`);
            platform.pads = null;
            return;
        }
        const seen = new Set();
        for (const pad of present) {
            if (pad === null || !pad.connected) {
                continue;
            }
            seen.add(pad.index);
            const last = pads.known.get(pad.index);
            if (last !== undefined && last.id === pad.id && last.timestamp === pad.timestamp) {
                continue;
            }
            pads.known.set(pad.index, { id: pad.id, timestamp: pad.timestamp });
            platform.queue.push({ kind: 'pad', window: '-', index: pad.index, id: pad.id, mapping: pad.mapping, buttons: Array.from(pad.buttons, (button) => button.value), axes: Array.from(pad.axes) });
        }
        for (const index of Array.from(pads.known.keys())) {
            if (!seen.has(index)) {
                pads.known.delete(index);
                platform.queue.push({ kind: 'padgone', window: '-', index });
            }
        }
        pads.frame = requestAnimationFrame(sample);
    };
    pads.frame = requestAnimationFrame(sample);
}

export function setTitle(title) {
    document.title = title;
}

// The player's notice when the engine can't draw, in plain DOM since there's no WebGPU to draw it with. The RLL announces each render-init failure as a buckminster-render-failed event on the window, with the facts gathered where the request failed (the detail's fields: src/rll/js/library_buckminster_rll.js). Listened for from this module's first import, so failures of every platform instance, and of demesnes with no window, reach it.
window.addEventListener('buckminster-render-failed', (event) => {
    showRenderFailure(event.detail);
});

// Why the engine can't draw, as far as the facts tell: a key of renderFailureCopy. Pure. pageGpu is the page's own navigator.gpu, which differs from gpu when a worker's WebGPU is off on its own. platform is navigator.userAgentData's, where the browser has it (Chromium), or empty.
export function diagnoseRenderFailure(stage, adapterUnavailable, gpu, secureContext, pageGpu, userAgent, platform) {
    // Every browser keeps WebGPU from a page that isn't a secure context, so nothing else can be told there.
    if (!secureContext) {
        return 'insecure-context';
    }
    if (stage !== 'adapter') {
        return 'unknown';
    }
    // An adapter request that errored, rather than coming back empty, is beyond advice.
    if (gpu && !adapterUnavailable) {
        return 'unknown';
    }
    // The page has WebGPU and the engine's worker doesn't: no advice here covers that.
    if (!gpu && pageGpu) {
        return 'unknown';
    }
    // An Android tablet's Chrome asks for desktop sites, and so says X11 and Linux, but its userAgentData still says Android. Firefox has no userAgentData, so its desktop mode on Android reads as desktop Firefox: an accepted limitation.
    const android = /Android/.test(userAgent) || platform === 'Android';
    // Chromium defines navigator.gpu wherever it's built with WebGPU and answers no adapter where its blocklist keeps WebGPU off, so for Chromium an empty answer means WebGPU is off. Chrome on Linux, and the browsers built on it, keep it off for most graphics cards (all but recent Intel and NVIDIA ones, as of 157), and its flags turn it back on. ChromeOS says Linux too, and isn't that.
    if (/Chrome\//.test(userAgent) && /Linux/.test(userAgent) && !/CrOS/.test(userAgent) && !android) {
        return 'chrome-flag';
    }
    // Chrome on Android offers WebGPU from Android 12 on, and only on graphics hardware its blocklist trusts. Its flags may lift that blocklist too (unverified), but it lists hardware known to fail, so the advice doesn't send players there.
    if (android && !/Firefox\//.test(userAgent)) {
        return 'android-device';
    }
    if (gpu) {
        // WebGPU is there and the browser gave no adapter: Firefox, for one, refuses adapters on its blocklist.
        return 'adapter-refused';
    }
    // Desktop Firefox turns WebGPU off with about:config's dom.webgpu.enabled, which is off by default where it hasn't shipped WebGPU (Linux and Intel Macs, as of 161). Firefox on Android keeps it off, with no about:config to set it in.
    if (/Firefox\//.test(userAgent)) {
        return android || /Mobile|Tablet/.test(userAgent) ? 'firefox-android' : 'firefox-pref';
    }
    // Apple's WebKit offers WebGPU from iOS 26 and macOS 26 on, and every browser on iOS and iPadOS is WebKit. On a Mac, Safari is WebKit, while Chrome, Edge and Firefox say their own names. An iPad's Safari says Macintosh, like a Mac's.
    if (/iPhone|iPad|iPod/.test(userAgent) || (/Macintosh/.test(userAgent) && /Safari\//.test(userAgent) && !/Chrome\/|Chromium\/|Edg\//.test(userAgent))) {
        return 'apple-update';
    }
    // Elsewhere Chrome and Edge ship WebGPU, so their lacking it is a policy or a build no setting of ours fixes.
    return 'api-missing';
}

// The notice's words per diagnosis: a title, paragraphs, and steps to follow, if any.
const renderFailureCopy = {
    'insecure-context': {
        title: 'This game can\'t draw on this page',
        paragraphs: ['Browsers offer WebGPU, which this game draws with, only to secure pages (https, or a page on this computer), and this page isn\'t one. Whoever hosts the game needs to serve it over https.'],
        steps: [],
    },
    'firefox-pref': {
        title: 'WebGPU is turned off in this Firefox',
        paragraphs: ['This game draws with WebGPU, which this Firefox has switched off. To turn it on:'],
        steps: [
            'Open about:config in a new tab, and accept its warning.',
            'Search for dom.webgpu.enabled, and set it to true.',
            'Reload this page.',
        ],
    },
    'chrome-flag': {
        title: 'WebGPU is turned off in this browser',
        paragraphs: ['This game draws with WebGPU, which this browser keeps off on Linux for most graphics cards. To turn it on:'],
        steps: [
            'Open chrome://flags in a new tab.',
            'Search for "Unsafe WebGPU Support" and "Vulkan", and set both to Enabled.',
            'Relaunch the browser, and reload this page.',
            'If both were on already, this browser can\'t use this computer\'s graphics: check that "Use graphics acceleration when available" is on in its settings, and that the graphics driver is up to date.',
        ],
    },
    'api-missing': {
        title: 'This browser doesn\'t offer WebGPU',
        paragraphs: ['This game draws with WebGPU, which this browser doesn\'t offer, or has turned off. A current version of Chrome or Edge can run it, and so can Safari on iOS 26 or macOS 26, and Firefox on Windows or on a Mac with Apple silicon.'],
        steps: [],
    },
    'firefox-android': {
        title: 'Firefox for Android doesn\'t offer WebGPU yet',
        paragraphs: ['This game draws with WebGPU, which Firefox for Android doesn\'t yet offer. Chrome on this device may run it.'],
        steps: [],
    },
    'apple-update': {
        title: 'This system\'s browsers don\'t offer WebGPU yet',
        paragraphs: ['This game draws with WebGPU, which Apple\'s browsers offer from iOS 26, iPadOS 26 and macOS 26 (Tahoe) on. If this device can be updated to them, updating lets it run the game; on an older Mac, a current Chrome or Edge can run it too.'],
        steps: [],
    },
    'android-device': {
        title: 'This device can\'t run WebGPU in this browser',
        paragraphs: ['This game draws with WebGPU, which browsers on Android offer from Android 12 on, and only on some devices\' graphics hardware. Updating Android and the browser may help, as may Chrome if this is another browser; otherwise this device can\'t run the game.'],
        steps: [],
    },
    'adapter-refused': {
        title: 'The browser wouldn\'t give this game a graphics device',
        paragraphs: ['This browser has WebGPU, but refused the game a graphics adapter. Browsers do that for graphics cards or drivers they don\'t trust. Updating the graphics driver or the browser may help.'],
        steps: [],
    },
    'unknown': {
        title: 'This game couldn\'t start its graphics',
        paragraphs: ['Something kept WebGPU, which this game draws with, from starting. The details below are what the game saw; include them if you report this.'],
        steps: [],
    },
};

function renderFailureCopyOf(diagnosis) {
    if (!Object.hasOwn(renderFailureCopy, diagnosis)) {
        throw new Error(`buckminster: no notice words for the render-failure diagnosis '${diagnosis}'`);
    }
    return renderFailureCopy[diagnosis];
}

// Every diagnosis there are words for.
export function renderFailureDiagnoses() {
    return Object.keys(renderFailureCopy);
}

// A diagnosis's words, title first, as one text.
export function renderFailureWords(diagnosis) {
    const copy = renderFailureCopyOf(diagnosis);
    return [copy.title, ...copy.paragraphs, ...copy.steps].join('\n');
}

// While a notice shows, the page's other elements are inert, the windows' canvases, mirrors and text agents among them, and so are those added after it: nothing behind it takes focus, so the browser's own keys (reloading, as its advice may say) work, and assistive tech meets only the notice. A page (or a test) that removes the notice gets back what this made inert, and only that.
const madeInert = new Set();

function quietBehindNotice(element) {
    if (element instanceof HTMLElement && !element.classList.contains('buckminster-notice') && !element.inert) {
        element.inert = true;
        madeInert.add(element);
    }
}

const inertBehindNotice = new MutationObserver((records) => {
    if (!document.querySelector('.buckminster-notice')) {
        for (const element of madeInert) {
            element.inert = false;
        }
        madeInert.clear();
        inertBehindNotice.disconnect();
        return;
    }
    for (const record of records) {
        for (const node of record.addedNodes) {
            quietBehindNotice(node);
        }
    }
});

// The page's one notice, made by the first failure and kept for the page's life, even past the engine's shutdown; a later failure adds its facts beneath, unless the same facts are there already (a game retrying in a loop). Found in the page rather than remembered here, so a page (or a test) that removes it gets a fresh one from the next failure.
function showRenderFailure(detail) {
    installDefaultStyle();
    const pageGpu = 'gpu' in navigator;
    const platform = navigator.userAgentData?.platform ?? '';
    let notice = document.querySelector('.buckminster-notice');
    if (!notice) {
        const diagnosis = diagnoseRenderFailure(detail.stage, detail.adapterUnavailable, detail.gpu, detail.secureContext, pageGpu, navigator.userAgent, platform);
        const copy = renderFailureCopyOf(diagnosis);
        notice = document.createElement('div');
        notice.className = 'buckminster-notice';
        notice.setAttribute('role', 'alert');
        notice.tabIndex = -1;
        notice.dataset.diagnosis = diagnosis;
        const title = document.createElement('h1');
        title.textContent = copy.title;
        notice.append(title);
        for (const text of copy.paragraphs) {
            const paragraph = document.createElement('p');
            paragraph.textContent = text;
            notice.append(paragraph);
        }
        if (copy.steps.length > 0) {
            const steps = document.createElement('ol');
            for (const text of copy.steps) {
                const step = document.createElement('li');
                step.textContent = text;
                steps.append(step);
            }
            notice.append(steps);
        }
        const heading = document.createElement('h2');
        heading.textContent = 'Details';
        notice.append(heading);
        document.body.append(notice);
        for (const element of document.body.children) {
            quietBehindNotice(element);
        }
        inertBehindNotice.observe(document.body, { childList: true });
        notice.focus({ preventScroll: true });
    }
    // The facts as they were, under their own names: not copy.
    const text = [
        `stage: ${detail.stage}`,
        `message: ${detail.message}`,
        `adapterUnavailable: ${detail.adapterUnavailable}`,
        `gpu: ${detail.gpu}`,
        `secureContext: ${detail.secureContext}`,
        `worker: ${detail.worker}`,
        `pageGpu: ${pageGpu}`,
        `userAgent: ${navigator.userAgent}`,
        `platform: ${platform}`,
    ].join('\n');
    if ([...notice.querySelectorAll('pre[data-facts]')].some((shown) => shown.textContent === text)) {
        return;
    }
    const facts = document.createElement('pre');
    facts.dataset.facts = '';
    facts.textContent = text;
    notice.append(facts);
}
