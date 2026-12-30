// The entry script of a project's generated page, which tools/lib/projectgen.py copies there as main.js, after notice.js, whose showNotice it uses: starts the .NET runtime and the project, and tells the player when either fails, since the page is blank or frozen then. host.js can't: the runtime that may not start is what loads it. It has no static import and no top-level await, either of which could fail before anything here runs.

// The player's words per diagnosis, as host.js's renderFailureCopy.
const startFailureCopy = {
    'browser-too-old': {
        title: 'This browser is too old to run this game',
        paragraphs: ['This game needs a feature that this browser doesn\'t have. Updating the browser or the device may help.'],
        steps: [],
    },
    'wasm-off': {
        title: 'WebAssembly is turned off in this browser',
        paragraphs: ['This game runs on WebAssembly, which this browser has turned off. Lockdown Mode on Apple\'s devices does that, and so can a browser\'s settings or whoever manages this device.'],
        steps: [],
    },
    'insecure-context': {
        title: 'This game can\'t run on this page',
        paragraphs: ['This game needs features browsers offer only to secure pages (https, or a page on this computer), and this page isn\'t one. Whoever hosts the game needs to serve it over https.'],
        steps: [],
    },
    'not-isolated': {
        title: 'This game can\'t run on this page',
        paragraphs: ['This game uses threads, which browsers allow only on pages served with the headers Cross-Origin-Opener-Policy: same-origin and Cross-Origin-Embedder-Policy: require-corp. Whoever hosts the game needs to add them.'],
        steps: [],
    },
    'shared-memory-bug': {
        title: 'This browser can\'t run this game',
        paragraphs: ['A bug in this version of the browser stops the game from working. On an iPhone or iPad, updating to iOS or iPadOS 26.4 or later fixes it. On a Mac, update Safari to 26.4 or later.'],
        steps: [],
    },
    'runtime': {
        title: 'This game couldn\'t start',
        paragraphs: ['Something kept the game from loading. Reloading the page may help. The details below are what went wrong; include them if you report this.'],
        steps: [],
    },
    'project': {
        title: 'This game stopped with an error',
        paragraphs: ['The game broke in some way. Reloading the page may help. The details below are what went wrong; include them if you report this.'],
        steps: [],
    },
};

const wasmPresent = typeof WebAssembly !== 'undefined';

// Whether the browser has the WebAssembly exception handling the .NET runtime is built with (the standard one, with exnref): a module of one function holding a try_table.
function wasmExceptions() {
    return wasmPresent && WebAssembly.validate(new Uint8Array([0, 0x61, 0x73, 0x6d, 1, 0, 0, 0, 1, 4, 1, 0x60, 0, 0, 3, 2, 1, 0, 10, 8, 1, 6, 0, 0x1f, 0x40, 0, 0x0b, 0x0b]));
}

// Why the runtime couldn't start, as far as the browser tells. Asked only once it has failed, never as a condition of starting, so a browser this is wrong about still runs the game. The one check that is such a condition is a threaded build's own, before its runtime starts, and arrives here as a failure.
function diagnoseRuntimeFailure(error) {
    if (!wasmPresent) {
        return 'wasm-off';
    }
    if (!wasmExceptions()) {
        return 'browser-too-old';
    }
    // The runtime needs crypto.subtle, which only a secure page has.
    if (!isSecureContext) {
        return 'insecure-context';
    }
    // Only a threaded build needs isolation, and .NET's message, naming what the page lacks without it, is all that says this is one.
    if (!globalThis.crossOriginIsolated && /SharedArrayBuffer/.test(String(error))) {
        return 'not-isolated';
    }
    // A threaded build's own refusal, known by its text (Buckminster.Host.Web.lib.module.js refuseUnseenGrowth).
    if (/WebKit bug 303387/.test(String(error))) {
        return 'shared-memory-bug';
    }
    return 'runtime';
}

function showStartFailure(diagnosis, error) {
    // The facts as they were, under their own names: not copy.
    showNotice(diagnosis, startFailureCopy[diagnosis], [
        `failed: ${diagnosis}`,
        `message: ${error}`,
        `wasm: ${wasmPresent}`,
        `wasmExceptions: ${wasmExceptions()}`,
        `secureContext: ${isSecureContext}`,
        `crossOriginIsolated: ${globalThis.crossOriginIsolated}`,
        `userAgent: ${navigator.userAgent}`,
    ].join('\n'));
}

function runtimeFailed(error) {
    console.error('the .NET runtime failed to start:', error);
    showStartFailure(diagnoseRuntimeFailure(error), error);
}

async function start() {
    // Some of the runtime's failures never reach the promise create() returns, which then never settles: a browser without a feature the runtime needs is one, reported only as a rejection nothing handles. So any such rejection while it starts counts as its failure.
    let strayed = false;
    const stray = (event) => {
        strayed = true;
        runtimeFailed(event.reason);
    };
    addEventListener('unhandledrejection', stray);
    let runtime;
    try {
        const { dotnet } = await import('./_framework/dotnet.js');
        runtime = await dotnet.create();
        // Before the project, whose code reads its files as plain ones from the start. One without an id has no storage (projectgen.py).
        const storageId = runtime.getConfig().runtimeConfig?.runtimeOptions?.configProperties?.['Buckminster.StorageId'];
        if (storageId !== undefined) {
            await globalThis.buckminsterStorage.open(storageId);
        }
    } catch (error) {
        runtimeFailed(error);
        return;
    } finally {
        removeEventListener('unhandledrejection', stray);
    }
    if (strayed) {
        // The rejection was something else's, since the runtime started.
        document.querySelector('.buckminster-notice')?.remove();
    }
    // Runs Program.Main, which lasts as long as the project does (HostWeb.Start), so it fails with whatever stopped the project. runMain, not dotnet.run, which exits the runtime when Main returns.
    try {
        await runtime.runMain();
    } catch (error) {
        console.error('the project failed:', error);
        showStartFailure('project', error);
    }
}

start();
