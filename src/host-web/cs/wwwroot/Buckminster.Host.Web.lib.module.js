// The .NET runtime's settings for a threaded web build, and its check of the browser, applied before the runtime starts: the SDK loads a referenced library's <name>.lib.module.js and calls onRuntimeConfigLoaded, so every page and the test host get them without touching their own scripts. (The WebAssembly SDK's boot config doesn't take them from MSBuild.)
export async function onRuntimeConfigLoaded(config) {
    // Only the threaded runtime sizes a pool of Web Workers, so only there is the pool size already set when this runs.
    if (config.pthreadPoolInitialSize === undefined) {
        return;
    }
    // A thread that finds a loaded worker starts at once; one past the pool waits for its worker to load, as does the Thread.Start that starts it (src/host-web/js/library_buckminster_host_web.js holdMessagesUntilLoaded), and workers load only while the UI thread is free. Room for the runtime's threads, which use the default 7 up, plus a game's worker threads and Rust's. The blocking mode stays the runtime's default, which refuses synchronous calls from JS into C#: nothing makes one, since managed code runs on a worker whose frames come from its own animation frames (src/host-web/rust/frames.rs), and blocking waits there are allowed.
    config.pthreadPoolInitialSize = 16;
    // How few free workers make the runtime load another, set to its own default. Never 0: a runtime out of free workers makes one, hands it out and leaves it in the pool, so a second thread can be given it too.
    config.pthreadPoolUnusedSize = 1;
    // Last, since .NET calls every library's initializer at once: settings made after a wait would overwrite those of a project's own.
    await refuseUnseenGrowth();
}

// Refuses to start in a browser with WebKit bug 303387 (Safari 26.2; WAITING.md "Safari 26.2: shared memory growth other threads never see"): code in one thread never sees memory that another has added, so a threaded game fails as it starts, or later, once its other threads use memory added since. Only the bug itself refuses: a check that can't tell lets the game start, since a healthy browser would otherwise be shut out.
async function refuseUnseenGrowth() {
    let seen;
    try {
        seen = await sharedGrowthIsSeen();
    } catch (error) {
        console.warn(`buckminster: couldn't tell whether this browser has WebKit bug 303387: ${error}`);
        return;
    }
    if (!seen) {
        // .NET passes on only the text, by which the page's entry script knows this failure (page-start.js diagnoseRuntimeFailure).
        throw new Error('buckminster: this browser has WebKit bug 303387, so a threaded build can\'t run in it: threads don\'t see memory that another has added. Updating Safari, or iOS, to 26.4 or later fixes it, and a single-threaded build runs with it.');
    }
}

// Whether code built on a shared memory sees it grow through a copy of its object, as another thread would have. A message to oneself makes such a copy, so this takes no worker; Safari's structuredClone refuses a memory.
async function sharedGrowthIsSeen() {
    const memory = new WebAssembly.Memory({ initial: 1, maximum: 2, shared: true });
    // Imports the memory as m.m, and exports s, which returns memory.size.
    const module = new WebAssembly.Module(new Uint8Array([0, 0x61, 0x73, 0x6d, 1, 0, 0, 0, 1, 5, 1, 0x60, 0, 1, 0x7f, 2, 9, 1, 1, 0x6d, 1, 0x6d, 2, 3, 0, 2, 3, 2, 1, 0, 7, 5, 1, 1, 0x73, 0, 0, 10, 6, 1, 4, 0, 0x3f, 0, 0x0b]));
    const size = new WebAssembly.Instance(module, { m: { m: memory } }).exports.s;
    const { port1, port2 } = new MessageChannel();
    let deadline;
    try {
        const copy = await new Promise((resolve, reject) => {
            port1.onmessage = (event) => resolve(event.data);
            port1.onmessageerror = () => reject(new Error('the memory didn\'t survive the message'));
            deadline = setTimeout(() => reject(new Error('no message within 5 seconds')), 5000);
            port2.postMessage(memory);
        });
        copy.grow(1);
        return size() === 2;
    } finally {
        clearTimeout(deadline);
        port1.close();
        port2.close();
    }
}
