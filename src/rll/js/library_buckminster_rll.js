// The RLL's code inside the emscripten module (src/WasmLink.props links it): what has to run in the calling thread's own JS context. The Rust half is src/rll/rust/surface.rs.
addToLibrary({
  // Whether the canvas `selector` (a C string) names is reachable from the calling thread: emscripten's canvas lookup, the one emdawnwebgpu's surface creation makes, so a surface created when this says yes finds its canvas. Not libhtml5's emscripten_get_canvas_element_size, which on a threaded build asks the page when the calling thread has no such canvas, and the page still has the element after handing the canvas itself to a worker.
  buckminster_rll_canvas_found__deps: ['$findCanvasEventTarget'],
  buckminster_rll_canvas_found: (selector) => !!findCanvasEventTarget(selector),
});
