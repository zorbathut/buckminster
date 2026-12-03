// The web host's page side (Buckminster.Host.Web), imported by HostWeb.Start as the module "buckminster-host". Windows are canvases appended to the page; frames come from requestAnimationFrame.

// Element ids are minted here, once per page, because the DOM's id namespace is the page's: platforms created one after another (the wasm test host makes one per test) must never mint the same id.
let nextCanvas = 1;

// A window's canvas, returning its element id: a backing store of width x height device pixels, the unit Window.Width/Height use on every host, shown at that size in CSS pixels divided by the device pixel ratio, so it is sharp on high-DPI screens.
export function createCanvas(width, height) {
    const canvas = document.createElement('canvas');
    canvas.id = `buckminster-window-${nextCanvas}`;
    nextCanvas += 1;
    canvas.width = width;
    canvas.height = height;
    const ratio = window.devicePixelRatio || 1;
    canvas.style.width = `${width / ratio}px`;
    canvas.style.height = `${height / ratio}px`;
    canvas.style.display = 'block';
    document.body.appendChild(canvas);
    return canvas.id;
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
