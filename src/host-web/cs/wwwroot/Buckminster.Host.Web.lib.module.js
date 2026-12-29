// The .NET runtime's settings for a threaded web build, applied before the runtime starts: the SDK loads a referenced library's <name>.lib.module.js and calls onRuntimeConfigLoaded, so every page and the test host get them without touching their own scripts. (The WebAssembly SDK's boot config doesn't take them from MSBuild.)
export function onRuntimeConfigLoaded(config) {
    // Only the threaded runtime sizes a pool of Web Workers, so only there is the pool size already set when this runs.
    if (config.pthreadPoolInitialSize === undefined) {
        return;
    }
    // A thread that finds a loaded worker starts at once; one past the pool waits for its worker to load, as does the Thread.Start that starts it (src/host-web/js/library_buckminster_host_web.js holdMessagesUntilLoaded), and workers load only while the UI thread is free. Room for the runtime's threads, which use the default 7 up, plus a game's worker threads and Rust's. The blocking mode stays the runtime's default, which refuses synchronous calls from JS into C#: nothing makes one, since managed code runs on a worker whose frames come from its own animation frames (src/host-web/rust/frames.rs), and blocking waits there are allowed.
    config.pthreadPoolInitialSize = 16;
    // How few free workers make the runtime load another, set to its own default. Never 0: a runtime out of free workers makes one, hands it out and leaves it in the pool, so a second thread can be given it too.
    config.pthreadPoolUnusedSize = 1;
}
