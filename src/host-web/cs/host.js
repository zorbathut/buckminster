// The web host's page side (Buckminster.Host.Web), imported by HostWeb.Start as the module "buckminster-host". Windows are canvases appended to the page; frames come from requestAnimationFrame. Page events are pulled, never pushed: listeners append plain records to their platform's queue, and the platform module takes the queue once per pump (ModulePlatformWeb), so no page event re-enters C#. Records are raw: the platform's Rust half does the translation and keeps the state (held keys, modifiers).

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

// Takes every event queued since the last take, oldest first. Records are { kind, window, ... }, window being the window's handle as a decimal string (a handle is 64 bits, past what a number holds exactly): 'resized' (width, height in device pixels), 'focus' (focused), 'key' (code, key, pressed, repeat, shift, control, alt, meta).
export function takeEvents(platform) {
    const events = platform.queue;
    platform.queue = [];
    return events;
}

// A window's canvas, put in the page, returning its element id: a backing store of width x height device pixels, the unit Window.Width/Height use on every host, shown by default at that size in CSS pixels divided by the device pixel ratio, so it is sharp on high-DPI screens. Its size afterwards is whatever the page shows it at, reported as resizes; the backing store is the render surface's to set (its Configure), never the host's, so a page's CSS must give the canvas a definite size: an auto-sized canvas takes its size from the backing store, which a window reconfigured on every resize would then grow without end.
export function createCanvas(width, height) {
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

// Calls frame() once per animation frame until it returns false. Rendering inside the animation-frame callback is what makes the browser show the canvas's new frame when the callback returns.
export function requestFrames(frame) {
    const step = () => {
        if (frame()) {
            requestAnimationFrame(step);
        }
    };
    requestAnimationFrame(step);
}
