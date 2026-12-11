// The RLL's code inside the emscripten module (src/WasmLink.props links it): what has to run in the calling thread's own JS context. The Rust halves are src/rll/rust/surface.rs and render.rs.
addToLibrary({
  // Whether the canvas `selector` (a C string) names is reachable from the calling thread: emscripten's canvas lookup, the one emdawnwebgpu's surface creation makes, so a surface created when this says yes finds its canvas. Not libhtml5's emscripten_get_canvas_element_size, which on a threaded build asks the page when the calling thread has no such canvas, and the page still has the element after handing the canvas itself to a worker.
  buckminster_rll_canvas_found__deps: ['$findCanvasEventTarget'],
  buckminster_rll_canvas_found__sig: 'ip',
  buckminster_rll_canvas_found: (selector) => !!findCanvasEventTarget(selector),

  // A demesne's render initialization failed (src/rll/rust/render.rs): `stage` (a C string) is the step that failed, the message is the log's, and `adapterUnavailable` says the adapter request ended Unavailable rather than in an error. The facts that depend on the JS context are gathered here, in the one whose request failed, since on a threaded build a worker's WebGPU can differ from the page's; then the page is told.
  buckminster_rll_render_failed__deps: ['buckminster_rll_render_failed_page'],
  buckminster_rll_render_failed__sig: 'vpppi',
  buckminster_rll_render_failed: (stage, message, messageLength, adapterUnavailable) => {
    const worker = typeof WorkerGlobalScope !== 'undefined' && globalThis instanceof WorkerGlobalScope;
    _buckminster_rll_render_failed_page(stage, message, messageLength, adapterUnavailable, 'gpu' in navigator, !!globalThis.isSecureContext, worker);
  },

  // The page's half, on the page's thread where the DOM is: a buckminster-render-failed event on the window, whose detail the web host's page module draws the player's notice from (src/host-web/cs/host.js): stage (instance, adapter, device or probe), message, adapterUnavailable, gpu and secureContext (the failing context's navigator.gpu and isSecureContext), and worker (whether that context was a worker). The event is the RLL's word to the host, not a hook for pages. Proxied synchronously, so the message is still in the heap when it is read here; that relies on emscripten's main thread being the page's, servicing the proxy queue (docs/wasm-toolchain.md checklist step 8).
  buckminster_rll_render_failed_page__proxy: 'sync',
  buckminster_rll_render_failed_page__deps: ['$UTF8ToString'],
  buckminster_rll_render_failed_page__sig: 'vpppiiii',
  buckminster_rll_render_failed_page: (stage, message, messageLength, adapterUnavailable, gpu, secureContext, worker) => {
    // Node (the wasm test host's Node cell) has no page to tell; the log already carries the failure.
    if (ENVIRONMENT_IS_NODE) {
      return;
    }
    if (typeof window === 'undefined') {
      throw new Error(`buckminster: render init failed (${UTF8ToString(message, messageLength)}), and emscripten's main thread has no page to tell the player on`);
    }
    const detail = {
      stage: UTF8ToString(stage),
      message: UTF8ToString(message, messageLength),
      adapterUnavailable: !!adapterUnavailable,
      gpu: !!gpu,
      secureContext: !!secureContext,
      worker: !!worker,
    };
    window.dispatchEvent(new CustomEvent('buckminster-render-failed', { detail }));
  },
});
