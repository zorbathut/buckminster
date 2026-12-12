"""Throwaway Safari probe for a GitHub macOS runner: drives Safari through safaridriver (WebDriver classic over HTTP) and records what works. Stdlib only.

Usage: safari_probe.py standalone <out-dir>
       safari_probe.py export <game-dir> <out-dir>
"""

import base64
import functools
import http.server
import json
import os
import socket
import subprocess
import sys
import threading
import time
import traceback
import urllib.error
import urllib.request

READBACK = '''const snapshot = (canvas, fx, fy) => { const snap = document.createElement('canvas'); snap.width = canvas.width; snap.height = canvas.height; const s2 = snap.getContext('2d'); s2.drawImage(canvas, 0, 0); return [...s2.getImageData(Math.floor(canvas.width * fx), Math.floor(canvas.height * fy), 1, 1).data]; }; return Array.from(document.querySelectorAll('canvas')).map(canvas => ({id: canvas.id, size: [canvas.width, canvas.height], center: snapshot(canvas, 0.5, 0.5), corner: snapshot(canvas, 0.05, 0.05), quarter: snapshot(canvas, 0.25, 0.5)}));'''
ELEMENT = "element-6066-11e4-a52e-4f735466cecf"
META = ""
SHIFT = ""

CONSOLE_HOOK = """<script>
window.__console = [];
for (const level of ['log', 'info', 'warn', 'error', 'debug']) {
  const original = console[level].bind(console);
  console[level] = (...args) => { window.__console.push(level + ': ' + args.map(String).join(' ')); original(...args); };
}
window.addEventListener('error', e => window.__console.push('uncaught: ' + e.message));
window.addEventListener('unhandledrejection', e => window.__console.push('unhandled rejection: ' + e.reason));
window.__events = [];
for (const t of ['keydown', 'keyup', 'pointerdown', 'pointerup', 'pointermove', 'wheel', 'mousedown', 'mouseup', 'auxclick', 'contextmenu', 'focus', 'blur']) {
  window.addEventListener(t, e => window.__events.push({t, key: e.key, code: e.code, meta: e.metaKey, trusted: e.isTrusted, x: e.clientX, y: e.clientY, button: e.button, buttons: e.buttons, dy: e.deltaY, mode: e.deltaMode, repeat: e.repeat, ms: Math.round(performance.now())}), true);
}
</script>"""

STANDALONE = """<!doctype html><html><head><meta charset=utf-8><title>probe</title>
<style>html,body{margin:0;height:100%;overflow:hidden}canvas{display:block;width:100vw;height:100vh}</style>
HOOK</head><body><canvas id=c tabindex=0></canvas><canvas id=g width=100 height=100 style="position:fixed;left:0;top:0;width:100px;height:100px"></canvas><canvas id=g2 width=100 height=100 style="position:fixed;left:200px;top:0;width:100px;height:100px"></canvas><div style="position:fixed;left:100px;top:0;width:100px;height:100px;background:#00ff00"></div><script>
window.__probe = {done: false};
(async () => {
  const p = window.__probe;
  p.ua = navigator.userAgent; p.dpr = devicePixelRatio; p.inner = [innerWidth, innerHeight]; p.screen = [screen.width, screen.height];
  p.hasGpu = !!navigator.gpu;
  p.devicePixelContentBoxSize = typeof ResizeObserverEntry !== 'undefined' && 'devicePixelContentBoxSize' in ResizeObserverEntry.prototype;
  { const gl = document.createElement('canvas').getContext('webgl2'); p.webgl2 = !!gl; if (gl) { const x = gl.getExtension('WEBGL_debug_renderer_info'); p.webglRenderer = x ? [gl.getParameter(x.UNMASKED_VENDOR_WEBGL), gl.getParameter(x.UNMASKED_RENDERER_WEBGL)] : gl.getParameter(gl.RENDERER); } }
  { const gl = document.getElementById('g').getContext('webgl2'); if (gl) { gl.clearColor(1, 0, 0, 1); gl.clear(gl.COLOR_BUFFER_BIT); } const gl2 = document.getElementById('g2').getContext('webgl2', {preserveDrawingBuffer: true}); if (gl2) { gl2.clearColor(0, 0, 1, 1); gl2.clear(gl2.COLOR_BUFFER_BIT); } }
  try {
    if (navigator.gpu) {
      p.preferredFormat = navigator.gpu.getPreferredCanvasFormat();
      const a = await navigator.gpu.requestAdapter();
      p.adapter = !!a;
      if (a) {
        const i = a.info || {};
        p.info = {vendor: i.vendor, architecture: i.architecture, device: i.device, description: i.description, fallback: i.isFallbackAdapter ?? a.isFallbackAdapter};
        p.features = [...a.features].sort();
        p.limits = {maxTextureDimension2D: a.limits.maxTextureDimension2D, maxBufferSize: a.limits.maxBufferSize, maxStorageBuffersPerShaderStage: a.limits.maxStorageBuffersPerShaderStage, maxComputeWorkgroupStorageSize: a.limits.maxComputeWorkgroupStorageSize};
        const d = await a.requestDevice();
        p.device = true;
        d.lost.then(l => { p.lost = l.reason + ': ' + l.message; });
        d.addEventListener('uncapturederror', e => { (p.gpuErrors = p.gpuErrors || []).push(String(e.error.message)); });
        const c = document.getElementById('c');
        c.width = Math.round(c.clientWidth * devicePixelRatio); c.height = Math.round(c.clientHeight * devicePixelRatio);
        const ctx = c.getContext('webgpu');
        ctx.configure({device: d, format: p.preferredFormat, alphaMode: 'opaque', usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC});
        const readback = d.createBuffer({size: 256, usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ});
        p.frames = 0;
        const frame = () => {
          const e = d.createCommandEncoder();
          const texture = ctx.getCurrentTexture();
          const pass = e.beginRenderPass({colorAttachments: [{view: texture.createView(), loadOp: 'clear', storeOp: 'store', clearValue: {r: 0.2, g: 0.4, b: 0.6, a: 1}}]});
          pass.end();
          if (p.frames === 10) e.copyTextureToBuffer({texture, origin: {x: 5, y: 5}}, {buffer: readback, bytesPerRow: 256}, {width: 1, height: 1});
          d.queue.submit([e.finish()]);
          if (p.frames === 10) {
            const attempt = (name, fn) => { try { const r = fn(); if (r && r.then) { r.then(v => { p[name] = v; }, err => { p[name] = 'rejected: ' + err; }); } else { p[name] = r; } } catch (err) { p[name] = 'threw: ' + err; } };
            attempt('drawImageSameTask', () => { const snap = document.createElement('canvas'); snap.width = 4; snap.height = 4; const s2 = snap.getContext('2d'); s2.drawImage(c, 0, 0, 4, 4); return [...s2.getImageData(1, 1, 1, 1).data]; });
            attempt('toDataUrlSameTask', () => c.toDataURL().slice(0, 40) + '... length ' + c.toDataURL().length);
            attempt('imageBitmapSameTask', () => createImageBitmap(c).then(b => { const snap = document.createElement('canvas'); snap.width = b.width; snap.height = b.height; const s2 = snap.getContext('2d'); s2.drawImage(b, 0, 0); return [b.width, b.height, ...s2.getImageData(5, 5, 1, 1).data]; }));
            attempt('webglDrawImage', () => { const snap = document.createElement('canvas'); snap.width = 4; snap.height = 4; const s2 = snap.getContext('2d'); s2.drawImage(document.getElementById('g2'), 0, 0, 4, 4); return [...s2.getImageData(1, 1, 1, 1).data]; });
            attempt('webglReadPixels', () => { const gl = document.getElementById('g2').getContext('webgl2'); const px = new Uint8Array(4); gl.readPixels(5, 5, 1, 1, gl.RGBA, gl.UNSIGNED_BYTE, px); return [...px]; });
          }
          if (p.frames === 10) readback.mapAsync(GPUMapMode.READ).then(() => { p.readback = [...new Uint8Array(readback.getMappedRange(0, 4))]; readback.unmap(); }, err => { p.readback = String(err); });
          p.frames++;
          requestAnimationFrame(frame);
        };
        frame();
      }
    }
  } catch (e) { p.error = String(e && e.stack || e); }
  p.done = true;
})();
</script></body></html>"""


class Handler(http.server.SimpleHTTPRequestHandler):
    def log_message(self, format, *args):
        pass

    def end_headers(self):
        if os.environ.get("PROBE_ISOLATED"):
            self.send_header("Cross-Origin-Opener-Policy", "same-origin")
            self.send_header("Cross-Origin-Embedder-Policy", "require-corp")
        super().end_headers()

    def do_GET(self):
        path = self.path.split("?")[0]
        if path in ("/", "/index.html"):
            full = os.path.join(self.directory, "index.html")
            with open(full, encoding="utf-8") as f:
                html = f.read()
            html = html.replace("HOOK", CONSOLE_HOOK) if "HOOK" in html else html.replace("<head>", "<head>" + CONSOLE_HOOK, 1)
            body = html.encode()
            self.send_response(200)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            self.wfile.write(body)
            return
        super().do_GET()


def serve(directory):
    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), functools.partial(Handler, directory=directory))
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return f"http://127.0.0.1:{server.server_address[1]}/"


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


class Driver:
    def __init__(self, log):
        self.log = log
        self.port = free_port()
        started = time.monotonic()
        self.process = subprocess.Popen([os.environ.get("PROBE_DRIVER", "safaridriver"), *([f"--port={self.port}"] if "chromedriver" in os.environ.get("PROBE_DRIVER", "") else ["-p", str(self.port)])], stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        while True:
            try:
                status = self.call("GET", "/status", timeout=2)
                break
            except (urllib.error.URLError, ConnectionError, socket.timeout):
                if time.monotonic() - started > 30:
                    raise
                time.sleep(0.2)
        log["driver_up_s"] = round(time.monotonic() - started, 2)
        log["driver_status"] = status
        self.session = None

    def call(self, method, path, body=None, timeout=60):
        data = None if body is None else json.dumps(body).encode()
        request = urllib.request.Request(f"http://127.0.0.1:{self.port}{path}", data=data, method=method, headers={"Content-Type": "application/json"})
        try:
            with urllib.request.urlopen(request, timeout=timeout) as response:
                return json.loads(response.read() or b"null").get("value")
        except urllib.error.HTTPError as error:
            raise RuntimeError(f"{method} {path}: HTTP {error.code}: {error.read()[:2000]!r}") from None

    def s(self, method, path, body=None, timeout=60):
        return self.call(method, f"/session/{self.session}{path}", body, timeout)

    def new_session(self, capabilities):
        started = time.monotonic()
        value = self.call("POST", "/session", {"capabilities": {"alwaysMatch": capabilities}}, timeout=120)
        self.session = value["sessionId"]
        return value["capabilities"], round(time.monotonic() - started, 2)

    def run(self, script, *args):
        return self.s("POST", "/execute/sync", {"script": script, "args": list(args)})

    def screenshot(self, path, element=None):
        data = self.s("GET", f"/element/{element}/screenshot" if element else "/screenshot")
        with open(path, "wb") as f:
            f.write(base64.b64decode(data))

    def actions(self, actions):
        self.s("POST", "/actions", {"actions": actions})
        self.s("DELETE", "/actions")

    def close(self):
        if self.session:
            try:
                self.call("DELETE", f"/session/{self.session}")
            except Exception as error:
                self.log.setdefault("errors", []).append(f"close session: {error}")
        self.process.terminate()
        try:
            out, _ = self.process.communicate(timeout=10)
            self.log["driver_output"] = out.decode(errors="replace")[-4000:]
        except subprocess.TimeoutExpired:
            self.process.kill()


def screencapture(path):
    completed = subprocess.run(["screencapture", "-x", path], capture_output=True, text=True, timeout=60)
    return [completed.returncode, completed.stdout[-500:], completed.stderr[-500:], os.path.exists(path) and os.path.getsize(path)]


def step(log, name, fn):
    started = time.monotonic()
    try:
        log[name] = {"ok": True, "value": fn()}
    except Exception as error:
        log[name] = {"ok": False, "error": f"{type(error).__name__}: {error}", "trace": traceback.format_exc()[-1500:]}
    log[name]["s"] = round(time.monotonic() - started, 2)
    print(f"{name}: {json.dumps(log[name])[:600]}", flush=True)


def wait_for(driver, script, timeout):
    deadline = time.monotonic() + timeout
    while True:
        value = driver.run(script)
        if value or time.monotonic() > deadline:
            return value
        time.sleep(0.25)


def key(value_list):
    return {"type": "key", "id": "keyboard", "actions": value_list}


def down(k):
    return {"type": "keyDown", "value": k}


def up(k):
    return {"type": "keyUp", "value": k}


def pause(ms):
    return {"type": "pause", "duration": ms}


def pointer(actions, kind="mouse"):
    return {"type": "pointer", "id": "mouse", "parameters": {"pointerType": kind}, "actions": actions}


def input_steps(driver, log, canvas):
    step(log, "focus_click", lambda: driver.actions([pointer([{"type": "pointerMove", "origin": "viewport", "x": 100, "y": 100}, {"type": "pointerDown", "button": 0}, {"type": "pointerUp", "button": 0}])]))
    driver.run("window.__events.length = 0")
    step(log, "key_a", lambda: driver.actions([key([down("a"), pause(50), up("a")])]))
    step(log, "key_a_events", lambda: driver.run("return window.__events.splice(0)"))
    # The macOS Command bug: a key pressed while Command is held gets no keyup in macOS browsers.
    step(log, "cmd_k", lambda: driver.actions([key([down(META), pause(50), down("k"), pause(50), up("k"), pause(50), up(META)])]))
    step(log, "cmd_k_events", lambda: driver.run("return window.__events.splice(0)"))
    step(log, "shift_arrow", lambda: driver.actions([key([down(SHIFT), down(""), pause(30), up(""), up(SHIFT)])]))
    step(log, "shift_arrow_events", lambda: driver.run("return window.__events.splice(0)"))
    step(log, "mouse", lambda: driver.actions([pointer([{"type": "pointerMove", "origin": "viewport", "x": 50, "y": 60}, {"type": "pointerMove", "origin": "viewport", "x": 200, "y": 150, "duration": 100}, {"type": "pointerDown", "button": 0}, {"type": "pointerUp", "button": 0}, {"type": "pointerDown", "button": 2}, {"type": "pointerUp", "button": 2}, {"type": "pointerDown", "button": 1}, {"type": "pointerUp", "button": 1}])]))
    step(log, "mouse_back_forward", lambda: driver.actions([pointer([{"type": "pointerDown", "button": 3}, {"type": "pointerUp", "button": 3}, {"type": "pointerDown", "button": 4}, {"type": "pointerUp", "button": 4}])]))
    step(log, "wheel", lambda: driver.actions([{"type": "wheel", "id": "wheel", "actions": [{"type": "scroll", "x": 200, "y": 150, "deltaX": 0, "deltaY": 120, "origin": "viewport"}]}]))
    step(log, "pointer_events", lambda: driver.run("return window.__events.splice(0)"))
    step(log, "cmd_plus_zoom", lambda: driver.actions([key([down(META), down("="), up("="), up(META)])]))
    step(log, "dpr_after_cmd_plus", lambda: driver.run("return [devicePixelRatio, innerWidth, innerHeight, visualViewport && visualViewport.scale]"))


def window_steps(driver, log, out, tag):
    step(log, f"{tag}_rect_before", lambda: driver.s("GET", "/window/rect"))
    step(log, f"{tag}_set_rect", lambda: driver.s("POST", "/window/rect", {"x": 0, "y": 0, "width": 800, "height": 640}))
    time.sleep(1)
    step(log, f"{tag}_viewport_after_set", lambda: driver.run("return [innerWidth, innerHeight, devicePixelRatio, document.querySelector('canvas') && document.querySelector('canvas').getBoundingClientRect().toJSON(), document.querySelector('canvas') && [document.querySelector('canvas').width, document.querySelector('canvas').height]]"))
    step(log, f"{tag}_shot_resized", lambda: driver.screenshot(os.path.join(out, f"{tag}-resized.png")))
    step(log, f"{tag}_maximize", lambda: driver.s("POST", "/window/maximize", {}))
    step(log, f"{tag}_fullscreen", lambda: driver.s("POST", "/window/fullscreen", {}))
    step(log, f"{tag}_rect_after", lambda: driver.s("GET", "/window/rect"))


def caps():
    if "chromedriver" in os.environ.get("PROBE_DRIVER", ""):
        return {"browserName": "chrome", "goog:chromeOptions": {"args": ["--enable-unsafe-webgpu", "--window-size=800,680"]}}
    return {"browserName": "safari"}


def standalone(out, log):
    page_dir = os.path.join(out, "page")
    os.makedirs(page_dir, exist_ok=True)
    with open(os.path.join(page_dir, "index.html"), "w") as f:
        f.write(STANDALONE)
    url = serve(page_dir)
    driver = Driver(log)
    try:
        try:
            returned, seconds = driver.new_session({"browserName": "safari", "webSocketUrl": True})
            log["bidi_session"] = {"ok": True, "caps": returned, "s": seconds}
            driver.call("DELETE", f"/session/{driver.session}")
            driver.session = None
        except Exception as error:
            log["bidi_session"] = {"ok": False, "error": str(error)}
        step(log, "session", lambda: driver.new_session(caps()))
        step(log, "navigate", lambda: driver.s("POST", "/url", {"url": url}))
        step(log, "probe", lambda: (wait_for(driver, "return window.__probe.done", 60), time.sleep(2), driver.run("return window.__probe"))[2])
        step(log, "shot_viewport", lambda: driver.screenshot(os.path.join(out, "standalone-viewport.png")))
        step(log, "screencapture", lambda: screencapture(os.path.join(out, "standalone-screen.png")))
        step(log, "canvas_readback", lambda: driver.run(READBACK))
        step(log, "find_canvas", lambda: driver.s("POST", "/element", {"using": "css selector", "value": "canvas"}))
        canvas = log["find_canvas"].get("value", {}).get(ELEMENT) if log["find_canvas"]["ok"] else None
        if canvas:
            step(log, "shot_canvas", lambda: driver.screenshot(os.path.join(out, "standalone-canvas.png"), canvas))
        step(log, "log_endpoint", lambda: driver.s("POST", "/se/log", {"type": "browser"}))
        input_steps(driver, log, canvas)
        window_steps(driver, log, out, "standalone")
        step(log, "probe_after", lambda: driver.run("return window.__probe"))
        step(log, "console", lambda: driver.run("return window.__console"))
    finally:
        driver.close()
    # A second session, to see whether a fresh one starts as fast and cleanly.
    driver = Driver(log.setdefault("second", {}))
    try:
        step(log["second"], "session", lambda: driver.new_session(caps()))
    finally:
        driver.close()


def export(game, out, log):
    url = serve(game)
    driver = Driver(log)
    try:
        step(log, "session", lambda: driver.new_session(caps()))
        step(log, "set_rect", lambda: driver.s("POST", "/window/rect", {"x": 0, "y": 0, "width": 640, "height": 560}))
        step(log, "navigate", lambda: driver.s("POST", "/url", {"url": url}))
        step(log, "window_line", lambda: wait_for(driver, "return (window.__console || []).some(l => l.includes('ModuleDemoWindowed: window '))", 120))
        time.sleep(2)
        step(log, "page_state", lambda: driver.run("const c = document.querySelector('canvas'); return {title: document.title, dpr: devicePixelRatio, inner: [innerWidth, innerHeight], canvas: c && c.getBoundingClientRect().toJSON(), backing: c && [c.width, c.height], gpu: !!navigator.gpu}"))
        step(log, "body_text", lambda: driver.run("return [document.body.innerText, document.body.innerHTML.slice(0, 3000)]"))
        step(log, "shot_first", lambda: driver.screenshot(os.path.join(out, "export-first.png")))
        step(log, "screencapture", lambda: screencapture(os.path.join(out, "export-screen.png")))
        step(log, "canvas_readback", lambda: driver.run(READBACK))
        step(log, "find_canvas", lambda: driver.s("POST", "/element", {"using": "css selector", "value": "canvas"}))
        canvas = log["find_canvas"].get("value", {}).get(ELEMENT) if log["find_canvas"]["ok"] else None
        if canvas:
            step(log, "shot_canvas", lambda: driver.screenshot(os.path.join(out, "export-canvas.png"), canvas))
        input_steps(driver, log, canvas)
        window_steps(driver, log, out, "export")
        time.sleep(2)
        step(log, "canvas_readback_last", lambda: driver.run(READBACK))
        step(log, "shot_last", lambda: driver.screenshot(os.path.join(out, "export-last.png")))
        step(log, "console", lambda: driver.run("return window.__console"))
    finally:
        driver.close()


def suite(root, out, log):
    pages = [root] if os.path.exists(os.path.join(root, "index.html")) else [os.path.join(root, name) for name in sorted(os.listdir(root)) if os.path.exists(os.path.join(root, name, "index.html"))]
    driver = Driver(log)
    try:
        step(log, "session", lambda: driver.new_session(caps()))
        for page in pages:
            name = os.path.basename(page.rstrip("/")) or "page"
            started = time.monotonic()
            url = serve(page)
            entry = log.setdefault("pages", {}).setdefault(name, {})
            step(entry, "navigate", lambda: driver.s("POST", "/url", {"url": url}))
            step(entry, "sentinel", lambda: wait_for(driver, "const o = document.getElementById('out'); return o && /BUCKMINSTER-TEST-EXIT:-?\\d+\\s*$/.test(o.textContent.trim()) ? o.textContent.trim().slice(-200) : null", 900))
            step(entry, "text", lambda: driver.run("const o = document.getElementById('out'); return o ? o.textContent : document.body.innerText"))
            step(entry, "console", lambda: driver.run("return window.__console"))
            entry["s"] = round(time.monotonic() - started, 1)
            text = entry["text"].get("value") or ""
            with open(os.path.join(out, f"{name}.txt"), "w") as f:
                f.write(text if isinstance(text, str) else json.dumps(text))
            print(f"{name}: {entry['s']}s, tail {str(entry['sentinel'].get('value'))[-120:]!r}", flush=True)
    finally:
        driver.close()


def isolation(out, log):
    page_dir = os.path.join(out, "page")
    os.makedirs(page_dir, exist_ok=True)
    with open(os.path.join(page_dir, "index.html"), "w") as f:
        f.write("<!doctype html><html><head><title>iso</title></head><body>iso</body></html>")
    url = serve(page_dir)
    for index in range(2):
        driver = Driver(log.setdefault(f"session{index}", {}))
        entry = log[f"session{index}"]
        try:
            step(entry, "session", lambda: driver.new_session(caps()))
            step(entry, "navigate", lambda: driver.s("POST", "/url", {"url": url}))
            step(entry, "read", lambda: driver.s("POST", "/execute/async", {"script": "const done = arguments[arguments.length - 1]; caches.keys().then(keys => done({local: localStorage.getItem('probe'), session: sessionStorage.getItem('probe'), cookie: document.cookie, caches: keys}), e => done({local: localStorage.getItem('probe'), cacheError: String(e)}));", "args": []}))
            step(entry, "write", lambda: driver.s("POST", "/execute/async", {"script": "const done = arguments[arguments.length - 1]; localStorage.setItem('probe', 'set-by-session-' + Date.now()); sessionStorage.setItem('probe', 'x'); document.cookie = 'probe=1; max-age=3600'; caches.open('probe').then(() => done(true), e => done(String(e)));", "args": []}))
        finally:
            driver.close()


def main():
    mode = sys.argv[1]
    out = os.path.abspath(sys.argv[-1])
    os.makedirs(out, exist_ok=True)
    log = {"mode": mode}
    started = time.monotonic()
    try:
        if mode == "standalone":
            standalone(out, log)
        elif mode == "isolation":
            isolation(out, log)
        elif mode == "suite":
            suite(os.path.abspath(sys.argv[2]), out, log)
        else:
            export(os.path.abspath(sys.argv[2]), out, log)
    finally:
        log["total_s"] = round(time.monotonic() - started, 2)
        with open(os.path.join(out, f"{mode}.json"), "w") as f:
            json.dump(log, f, indent=1, default=str)


if __name__ == "__main__":
    main()
