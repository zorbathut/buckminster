// The .NET runtime's settings for a threaded web build, applied before the runtime starts: the SDK loads a referenced library's <name>.lib.module.js and calls onRuntimeConfigLoaded, so every page and the test host get them without touching their own scripts. (The WebAssembly SDK's boot config doesn't take them from MSBuild.)
export function onRuntimeConfigLoaded(config) {
    // Only the threaded runtime sizes a pool of Web Workers, so only there is the pool size already set when this runs. The single-threaded runtime must not get these settings: it stops at startup when given a blocking mode.
    if (config.pthreadPoolInitialSize === undefined) {
        return;
    }
    // The frame loop calls C# synchronously from JS, which the default mode refuses; this one allows it and throws instead of hanging when the UI thread would block.
    config.jsThreadBlockingMode = 'ThrowWhenBlockingWait';
    // Workers can only be loaded while the UI thread is free, so every thread must find one already loaded: the runtime's own threads use the default 7 up, and a thread started with none left deadlocks silently. Room for the runtime's threads plus a game's worker threads and Rust's.
    config.pthreadPoolInitialSize = 16;
}
