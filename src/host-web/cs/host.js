// The web host's page side (Buckminster.Host.Web), imported by HostWeb.Start as the module "buckminster-host". Windows are canvases appended to the page; frames come from requestAnimationFrame.

// Element ids are minted here, once per page, because the DOM's id namespace is the page's: platforms created one after another (the wasm test host makes one per test) must never mint the same id. Ids are the host's bookkeeping, not a styling hook: a page styles windows through the buckminster-window class.
let nextCanvas = 1;

// A window's default CSS: the size it was created at (backing store / devicePixelRatio), applied at zero specificity, so any page rule on .buckminster-window replaces it: the page decides how big a window is shown, and the window's size follows. The custom properties carry the default and are not a hook either.
let defaultStyleInstalled = false;

function installDefaultStyle() {
    if (defaultStyleInstalled) {
        return;
    }
    const style = document.createElement('style');
    style.textContent = ':where(canvas.buckminster-window) { display: block; width: var(--buckminster-created-width); height: var(--buckminster-created-height); }';
    document.head.prepend(style);
    defaultStyleInstalled = true;
}

// A window's canvas, put in the page, returning its element id: a backing store of width x height device pixels, the unit Window.Width/Height use on every host, shown by default at that size in CSS pixels divided by the device pixel ratio, so it is sharp on high-DPI screens. The backing store is the render surface's to set afterwards (its Configure), never the host's, so a page's CSS must give the canvas a definite size: an auto-sized canvas takes its size from the backing store.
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
    document.body.appendChild(canvas);
    return id;
}

export function removeCanvas(id) {
    document.getElementById(id)?.remove();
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
