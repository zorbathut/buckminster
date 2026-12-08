// The web host's page side (Buckminster.Host.Web), imported by HostWeb.Start as the module "buckminster-host". Windows are canvases appended to the page; frames come from the host's Rust half (src/host-web/rust/frames.rs). Page events are pulled, never pushed: listeners append plain records to their platform's queue, and the platform module takes the queue once per pump (ModulePlatformWeb), so no page event re-enters C#. Records are raw: the platform's Rust half does the translation and keeps the state (held keys, modifiers).

// Element ids are minted here, once per page, because the DOM's id namespace is the page's: platforms created one after another (the wasm test host makes one per test) must never mint the same id. Ids are the host's bookkeeping, not a styling hook: a page styles windows through the buckminster-window class.
let nextCanvas = 1;

// A window's default CSS: no focus ring (a focused game would otherwise wear one over its frame), and the size it was created at (backing store / devicePixelRatio), applied at zero specificity, so any page rule on .buckminster-window replaces it: the page decides how big a window is shown, and the window's size follows. The custom properties carry the default and are not a hook either.
let defaultStyleInstalled = false;

function installDefaultStyle() {
    if (defaultStyleInstalled) {
        return;
    }
    const style = document.createElement('style');
    style.textContent = ':where(canvas.buckminster-window) { display: block; outline: none; width: var(--buckminster-created-width); height: var(--buckminster-created-height); }';
    document.head.prepend(style);
    defaultStyleInstalled = true;
}

// Where the browser lacks devicePixelContentBoxSize (Safari), a window's size is its CSS box times the pixel ratio, rounded. On purpose: it can be a pixel off the true device size, and misses a pixel-ratio change that leaves the CSS box alone (zoom, moving between monitors), which is the accepted limitation for those browsers.
const devicePixelBoxes = typeof ResizeObserverEntry !== 'undefined' && 'devicePixelContentBoxSize' in ResizeObserverEntry.prototype;

function deviceSize(entry) {
    if (devicePixelBoxes) {
        const box = entry.devicePixelContentBoxSize[0];
        return [box.inlineSize, box.blockSize];
    }
    const ratio = window.devicePixelRatio || 1;
    const box = entry.contentBoxSize[0];
    return [Math.round(box.inlineSize * ratio), Math.round(box.blockSize * ratio)];
}

// One platform module's page state: its event queue, in the order events happened across all its canvases, and its canvases' observers.
export function createPlatform() {
    return { queue: [], canvases: new Map() };
}

// Takes every event queued since the last take, oldest first, encoded as one string, so a pump crosses to the engine once however many events it carries (on a threaded build every crossing is a round trip to this thread). Records are { kind, window, ... }, window being the window's handle as a decimal string (a handle is 64 bits, past what a number holds exactly): 'resized' (width, height in device pixels), 'focus' (focused), 'key' (code, key, pressed, repeat, composing, and the modifiers), 'text' (session, how: typed, commit or paste, and the text), 'preedit' (session, text, hasCursor, cursorStart, cursorEnd in UTF-16 units), 'delete' (backward), 'mouse' (a position, button: the DOM's changed button or -1, buttons: the DOM mask, and the modifiers), 'crossed' (over), 'wheel' (a position, deltaX, deltaY, deltaMode, and the modifiers), 'cancel'. A position is x, y in CSS pixels from the canvas's content box, with that box's cssWidth and cssHeight and its size in device pixels as last reported (deviceWidth, deviceHeight); the platform's Rust half scales it. A canvas under a CSS transform is not accounted for. The encoding, and each kind's field order, is the Rust half's (web_events_push in src/host-web/rust/lib.rs): a line per record, tab-separated, booleans as 0 or 1, strings percent-encoded.
const recordFields = {
    resized: ['width', 'height'],
    focus: ['focused'],
    key: ['code', 'key', 'pressed', 'repeat', 'composing', 'shift', 'control', 'alt', 'meta'],
    text: ['session', 'how', 'text'],
    preedit: ['session', 'text', 'hasCursor', 'cursorStart', 'cursorEnd'],
    delete: ['backward'],
    mouse: ['x', 'y', 'cssWidth', 'cssHeight', 'deviceWidth', 'deviceHeight', 'button', 'buttons', 'shift', 'control', 'alt', 'meta'],
    crossed: ['over'],
    wheel: ['x', 'y', 'cssWidth', 'cssHeight', 'deviceWidth', 'deviceHeight', 'deltaX', 'deltaY', 'deltaMode', 'shift', 'control', 'alt', 'meta'],
    cancel: [],
};

function encodeField(value) {
    if (typeof value === 'boolean') {
        return value ? '1' : '0';
    }
    if (typeof value === 'string') {
        return encodeURIComponent(value);
    }
    return String(value);
}

export function takeEvents(platform) {
    const events = platform.queue;
    platform.queue = [];
    return events.map((event) => [event.kind, event.window, ...recordFields[event.kind].map((name) => encodeField(event[name]))].join('\t')).join('\n');
}

// A window's canvas, put in the page, returning its element id: a backing store of width x height device pixels, the unit Window.Width/Height use on every host, shown by default at that size in CSS pixels divided by the device pixel ratio, so it is sharp on high-DPI screens. Its size afterwards is whatever the page shows it at, reported as resizes; the backing store is the render surface's to set (its Configure), never the host's, so a page's CSS must give the canvas a definite size: an auto-sized canvas takes its size from the backing store, which a window reconfigured on every resize would then grow without end. `thread` is the emscripten thread the platform runs on when that is a worker, which the canvas is handed to (library_buckminster_host_web.js transferCanvas), or 0 when it is this page's thread, which keeps the canvas; set up before the handover, since the page can't size or draw a canvas it has handed over.
export function createCanvas(width, height, thread) {
    installDefaultStyle();
    const canvas = document.createElement('canvas');
    const id = `buckminster-window-${nextCanvas}`;
    nextCanvas += 1;
    canvas.id = id;
    canvas.className = 'buckminster-window';
    canvas.width = width;
    canvas.height = height;
    const ratio = window.devicePixelRatio || 1;
    canvas.style.setProperty('--buckminster-created-width', `${width / ratio}px`);
    canvas.style.setProperty('--buckminster-created-height', `${height / ratio}px`);
    // Focusable, so key events reach it and a press focuses it; keys go to the focused canvas, as they go to the focused window on desktop.
    canvas.tabIndex = 0;
    document.body.appendChild(canvas);
    if (thread !== 0) {
        globalThis.buckminsterHostWeb.transferCanvas(id, thread);
    }
    return id;
}

// Starts a canvas's events, once its window has a handle for them to carry, and gives it focus, as a new window takes focus on desktop.
export function attachWindow(platform, id, handle) {
    const canvas = document.getElementById(id);
    const queue = (event) => {
        platform.queue.push({ window: handle, ...event });
    };
    let reported = [canvas.width, canvas.height];
    const observer = new ResizeObserver((entries) => {
        const size = deviceSize(entries[entries.length - 1]);
        // The first observation, at the created size, is no change.
        if (size[0] !== reported[0] || size[1] !== reported[1]) {
            reported = size;
            queue({ kind: 'resized', width: size[0], height: size[1] });
        }
    });
    observer.observe(canvas, devicePixelBoxes ? { box: 'device-pixel-content-box' } : {});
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
    let focused = false;
    const focusChanged = () => {
        const now = document.activeElement === canvas || document.activeElement === agent;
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
    // On the canvas, every key's default action is blocked (Godot's choice): the game gets arrows, Space and Tab without the page scrolling or moving focus, at the cost of the browser shortcuts a page may block (F5, Ctrl+R). A printable key's text is reported too, as desktop reports a key's text: typing that starts a session arrives before the textarea has focus.
    const onCanvasKey = (pressed) => (event) => {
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
    canvas.addEventListener('focus', focusChanged);
    agent.addEventListener('focus', focusChanged);
    // Focus moving between the canvas and the textarea passes through neither, so the change is judged once the move is over.
    canvas.addEventListener('blur', () => setTimeout(focusChanged, 0));
    agent.addEventListener('blur', () => setTimeout(focusChanged, 0));
    // The mouse, as the pointer events of a mouse or a pen; touch is not reported (desktop doesn't either). Every default is blocked here too: text selection, middle-click autoscroll, the context menu and page scrolling.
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
        return { x: event.clientX - box.left, y: event.clientY - box.top, cssWidth: box.cssWidth, cssHeight: box.cssHeight, deviceWidth: reported[0], deviceHeight: reported[1] };
    };
    const isMouse = (event) => {
        return event.pointerType === 'mouse' || event.pointerType === 'pen';
    };
    const onMouse = (event) => {
        if (!isMouse(event)) {
            return;
        }
        const box = contentBox();
        // Chrome sends one pointermove per frame; the samples it merged into it are every motion the device reported, as desktop gets them. A button change (a chord's, on a pointermove) is the event's own, after its samples.
        const samples = event.type === 'pointermove' && event.getCoalescedEvents ? event.getCoalescedEvents() : [];
        for (const sample of samples) {
            queue({ kind: 'mouse', ...position(box, sample), button: -1, buttons: sample.buttons, ...modifiers(sample) });
        }
        if (samples.length === 0 || event.button !== -1) {
            queue({ kind: 'mouse', ...position(box, event), button: event.button, buttons: event.buttons, ...modifiers(event) });
        }
    };
    canvas.addEventListener('pointerdown', (event) => {
        if (!isMouse(event)) {
            return;
        }
        event.preventDefault();
        // Blocking the default blocks the focus a press gives, so it is given here (to the textarea while a field is editing, so the press doesn't end the IME's session); and the canvas keeps the pointer until the last button is up, as a desktop window does.
        (text.state ? agent : canvas).focus({ preventScroll: true });
        canvas.setPointerCapture(event.pointerId);
        onMouse(event);
    });
    // Blocked on release too: that's when Chrome takes the back and forward buttons as history navigation.
    canvas.addEventListener('pointerup', (event) => {
        if (!isMouse(event)) {
            return;
        }
        event.preventDefault();
        onMouse(event);
    });
    canvas.addEventListener('pointermove', onMouse);
    const onCancel = (event) => {
        if (isMouse(event)) {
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
        // deltaMode first: Firefox reports lines when it is read before the deltas.
        const deltaMode = event.deltaMode;
        queue({ kind: 'wheel', ...position(contentBox(), event), deltaX: event.deltaX, deltaY: event.deltaY, deltaMode, ...modifiers(event) });
    }, { passive: false });
    canvas.addEventListener('contextmenu', (event) => {
        event.preventDefault();
    });
    platform.canvases.set(id, { observer, text, canvas, contentBox, size: () => reported });
    canvas.focus({ preventScroll: true });
}

export function removeCanvas(platform, id) {
    const entry = platform.canvases.get(id);
    entry.observer.disconnect();
    entry.text.agent.remove();
    platform.canvases.delete(id);
    document.getElementById(id).remove();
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
        if (document.activeElement === agent) {
            entry.canvas.focus({ preventScroll: true });
        }
        return;
    }
    text.state = { session };
    if (!text.composing) {
        agent.value = value;
        agent.setSelectionRange(selectionStart, selectionEnd);
    }
    // From the window's device pixels to the page's, through the content box and the size the window last reported, as the mouse's positions go the other way.
    const box = entry.contentBox();
    const [deviceWidth, deviceHeight] = entry.size();
    const scaleX = deviceWidth > 0 ? box.cssWidth / deviceWidth : 1;
    const scaleY = deviceHeight > 0 ? box.cssHeight / deviceHeight : 1;
    agent.style.left = `${box.left + caretX * scaleX}px`;
    agent.style.top = `${box.top + caretY * scaleY}px`;
    agent.style.height = `${Math.max(1, caretHeight * scaleY)}px`;
    if (document.activeElement === entry.canvas) {
        agent.focus({ preventScroll: true });
    }
}

// Puts text on the clipboard, from the keystroke that copied, whose user activation the write still has a pump later. A refusal (no activation left, a denied permission) is reported on the console, and the copy is lost.
export function writeClipboard(text) {
    navigator.clipboard.writeText(text).catch((error) => {
        console.warn(`copying to the clipboard failed: ${error}`);
    });
}

export function setTitle(title) {
    document.title = title;
}
