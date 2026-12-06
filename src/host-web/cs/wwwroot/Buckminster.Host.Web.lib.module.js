// The .NET runtime's settings for a threaded web build, applied before the runtime starts: the SDK loads a referenced library's <name>.lib.module.js and calls onRuntimeConfigLoaded, so every page and the test host get them without touching their own scripts. (The WebAssembly SDK's boot config doesn't take them from MSBuild.)
export function onRuntimeConfigLoaded(config) {
    // Only the threaded runtime sizes a pool of Web Workers, so only there is the pool size already set when this runs.
    if (config.pthreadPoolInitialSize === undefined) {
        return;
    }
    // Workers can only be loaded while the UI thread is free, so every thread must find one already loaded: the runtime's own threads use the default 7 up, and a thread started with none left deadlocks silently. Room for the runtime's threads plus a game's worker threads and Rust's. The blocking mode stays the runtime's default, which refuses synchronous calls from JS into C#: nothing makes one, since managed code runs on a worker whose frames come from its own animation frames (src/host-web/rust/frames.rs), and blocking waits there are allowed.
    config.pthreadPoolInitialSize = 16;
}
