// The web host's code inside the emscripten module (src/WasmLink.props links it), for what needs emscripten's own state: handing a window's canvas from the page to the thread whose render device draws it, and seeing that every thread of a threaded build starts (holdMessagesUntilLoaded).
//
// On a threaded build that thread is a worker (.NET runs managed code on one), and a canvas can only be drawn from the JS context that owns it, so the page transfers each window's canvas there as an OffscreenCanvas (host.js createCanvas calls transferCanvas). The worker registers it in specialHTMLTargets, the per-thread table emscripten's canvas lookup checks before the document, where emdawnwebgpu's surface creation finds it by its selector. The Rust half that drives this is src/host-web/rust/page.rs.
//
// Pinned emscripten internals (docs/wasm-toolchain.md checklist): PThread.pthreads, the page's map from a thread to its Worker; PThread.loadWasmModuleToWorker, which .NET replaces and calls for every worker it makes; specialHTMLTargets; and the link leaving the deprecated find-event-target behavior off, which would make the canvas lookup skip specialHTMLTargets for a selector.

// The page realm needs the install whether or not the worker side references anything.
extraLibraryFuncs.push('$BuckminsterHostWeb');

addToLibrary({
  $BuckminsterHostWeb__deps: ['$specialHTMLTargets',
#if PTHREADS
    '$PThread',
#endif
  ],
  // Runs in every JS context that loads the module: the page and each worker.
  $BuckminsterHostWeb__postset: 'BuckminsterHostWeb.install();',
  $BuckminsterHostWeb: {
    // The element ids of the canvases this thread expects (buckminster_host_web_canvas_want).
    wanted: new Set(),

#if PTHREADS
    // Makes a thread started on a worker that hasn't loaded yet start once it has, a workaround for dotnet/runtime#136492 and #133984 (WAITING.md ".NET's threaded wasm runtime: a thread given a booting worker never starts"). A worker drops what is posted to it before its script has installed its handler, the message that starts its thread included, and .NET hands out workers it has only just made. So here a worker's messages wait until it has loaded, and it is then marked `loaded`, by which .NET chooses a worker that has. Runs after .NET has replaced PThread's functions and before it loads the pool, so it covers every worker.
    holdMessagesUntilLoaded() {
      const load = PThread.loadWasmModuleToWorker;
      if (typeof load !== 'function') {
        throw new Error('buckminster: PThread.loadWasmModuleToWorker is missing from this .NET runtime, so threads could silently never start (src/host-web/js/library_buckminster_host_web.js)');
      }
      PThread.loadWasmModuleToWorker = (worker) => {
        // Before the hold, so it isn't held itself: it posts the message to load, which a worker that has already loaded would obey by instantiating the module again.
        const loaded = load(worker);
        const held = [];
        let stalled;
        worker.postMessage = (message, transfer) => {
          if (held.length === 0) {
            stalled = setTimeout(() => console.error(`buckminster: a thread is still waiting for web worker ${worker.info?.workerNumber} to load, after 10 seconds`), 10000);
          }
          held.push([message, transfer]);
        };
        // Resolves just before the worker instantiates the module, which it does within the same task, so whatever is posted from here on finds it ready.
        loaded.then(() => {
          clearTimeout(stalled);
          // Uncovers Worker's own.
          delete worker.postMessage;
          worker.loaded = true;
          for (const [message, transfer] of held) {
            worker.postMessage(message, transfer);
          }
        });
        return loaded;
      };
    },
#endif

    install() {
      globalThis.buckminsterHostWeb = {
        // Hands a window's `canvas`, made but maybe not yet in the page, to emscripten thread `thread`, a worker, as an OffscreenCanvas known by the canvas's id; from then on only that worker draws it, while the element, once in the page, keeps its layout and events.
        transferCanvas(canvas, thread) {
#if PTHREADS
          const worker = PThread.pthreads[thread];
          if (!worker) {
            throw new Error(`buckminster: no worker for thread ${thread} to hand canvas ${canvas.id} to`);
          }
          const offscreen = canvas.transferControlToOffscreen();
          worker.postMessage({ buckminsterCanvas: { id: canvas.id, canvas: offscreen } }, [offscreen]);
#else
          throw new Error(`buckminster: canvas ${canvas.id} was to be handed to thread ${thread}, but this build has no threads`);
#endif
        },
      };
#if PTHREADS
      if (ENVIRONMENT_IS_PTHREAD) {
        // A timer always pending in every worker, a workaround for WebKit bug 325822 (WAITING.md "Safari: lost wakeups in workers"): when Atomics.notify wakes an Atomics.waitAsync in a dedicated worker, WebKit's worker run loop can miss the timer that settles it and sleep with no deadline until something unrelated arrives. Emscripten wakes each thread's proxying mailbox that way, so a lost wake left a proxied call unrun and its caller blocked for good (the threaded test suite hung in Safari about once in 13 runs), and any other deferred work settled in a worker from elsewhere could be lost the same way. With a timer pending the run loop always has a deadline, so a lost wake costs at most this period. Every browser runs it, since no feature test tells WebKit apart; its cost is an idle wakeup per worker per period.
        setInterval(() => {}, 50);
        // Beside emscripten's own handler, which ignores a message with no cmd, as this one does every message but its own.
        self.addEventListener('message', (event) => {
          const arrived = event.data && event.data.buckminsterCanvas;
          if (!arrived) {
            return;
          }
          // A window destroyed before its canvas got here: an expected race, so the canvas is dropped quietly.
          if (!BuckminsterHostWeb.wanted.has(arrived.id)) {
            return;
          }
          specialHTMLTargets['#' + arrived.id] = arrived.canvas;
        });
      } else {
        BuckminsterHostWeb.holdMessagesUntilLoaded();
      }
#endif
    },
  },

  buckminster_host_web_canvas_want__sig: 'vpp',
  buckminster_host_web_canvas_want__deps: ['$BuckminsterHostWeb'],
  buckminster_host_web_canvas_want: (id, length) => {
    BuckminsterHostWeb.wanted.add(UTF8ToString(id, length));
  },

  buckminster_host_web_canvas_forget__sig: 'vpp',
  buckminster_host_web_canvas_forget__deps: ['$BuckminsterHostWeb', '$specialHTMLTargets'],
  buckminster_host_web_canvas_forget: (id, length) => {
    const name = UTF8ToString(id, length);
    BuckminsterHostWeb.wanted.delete(name);
    delete specialHTMLTargets['#' + name];
  },
});
