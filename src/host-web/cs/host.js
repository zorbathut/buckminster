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

// Takes every event queued since the last take, oldest first, encoded as one string, so a pump crosses to the engine once however many events it carries (on a threaded build every crossing is a round trip to this thread). Records are { kind, window, ... }, window being the window's handle as a decimal string (a handle is 64 bits, past what a number holds exactly): 'resized' (width, height in device pixels), 'focus' (focused), 'key' (code, key, pressed, repeat, and the modifiers), 'mouse' (a position, button: the DOM's changed button or -1, buttons: the DOM mask, and the modifiers), 'crossed' (over), 'wheel' (a position, deltaX, deltaY, deltaMode, and the modifiers), 'cancel'. A position is x, y in CSS pixels from the canvas's content box, with that box's cssWidth and cssHeight and its size in device pixels as last reported (deviceWidth, deviceHeight); the platform's Rust half scales it. A canvas under a CSS transform is not accounted for. The encoding, and each kind's field order, is the Rust half's (web_events_push in src/host-web/rust/lib.rs): a line per record, tab-separated, booleans as 0 or 1, code and key percent-encoded.
const recordFields = {
    resized: ['width', 'height'],
    focus: ['focused'],
    key: ['code', 'key', 'pressed', 'repeat', 'shift', 'control', 'alt', 'meta'],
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
    // Every key's default action is blocked while a canvas has focus (Godot's choice): the game gets arrows, Space and Tab without the page scrolling or moving focus, at the cost of the browser shortcuts a page may block (F5, Ctrl+R).
    const onKey = (pressed) => (event) => {
        event.preventDefault();
        queue({ kind: 'key', code: event.code, key: event.key, pressed, repeat: event.repeat, shift: event.shiftKey, control: event.ctrlKey, alt: event.altKey, meta: event.metaKey });
    };
    canvas.addEventListener('keydown', onKey(true));
    canvas.addEventListener('keyup', onKey(false));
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
    const modifiers = (event) => {
        return { shift: event.shiftKey, control: event.ctrlKey, alt: event.altKey, meta: event.metaKey };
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
        // Blocking the default blocks the focus a press gives, so it is given here; and the canvas keeps the pointer until the last button is up, as a desktop window does.
        canvas.focus({ preventScroll: true });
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
    canvas.addEventListener('focus', () => {
        queue({ kind: 'focus', focused: true });
    });
    canvas.addEventListener('blur', () => {
        queue({ kind: 'focus', focused: false });
    });
    platform.canvases.set(id, observer);
    canvas.focus({ preventScroll: true });
}

export function removeCanvas(platform, id) {
    platform.canvases.get(id).disconnect();
    platform.canvases.delete(id);
    document.getElementById(id).remove();
}

export function setTitle(title) {
    document.title = title;
}
