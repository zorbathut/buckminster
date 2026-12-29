// Browser entry point: boot the runtime, run the in-host test suite, render the report into the page. A failure must land on the page, not just the console, with a failing sentinel so the driver sees a failure rather than a timeout.
import { dotnet } from './_framework/dotnet.js'

// Not "out": emscripten-generated code declares a global `var out` that clobbers page variables of that name.
const buckminsterTestOut = document.getElementById('out');
function fail(error) {
    buckminsterTestOut.textContent = 'in-host test run FAILED:\n' + error + '\nBUCKMINSTER-TEST-EXIT:1';
    buckminsterTestOut.style.color = 'red';
}
// Some failures to start never settle create()'s promise and show only as a rejection nothing handles (src/host-web/cs/page-start.js start).
async function createRuntime() {
    const stray = (event) => fail(event.reason);
    addEventListener('unhandledrejection', stray);
    try {
        return await dotnet.create();
    } finally {
        removeEventListener('unhandledrejection', stray);
    }
}
try {
    const { getAssemblyExports, getConfig, setModuleImports } = await createRuntime();
    // TestTurn's yield (src/test-support/cs/TestTurn.cs): a fresh event-loop turn, where WebGPU's promises resolve.
    setModuleImports('buckminster-test', { nextTurn: () => new Promise(resolve => setTimeout(resolve, 0)) });
    const exports = await getAssemblyExports(getConfig().mainAssemblyName);
    buckminsterTestOut.textContent = await exports.Buckminster.Tests.Wasm.ExportsTest.RunTests(true, true);
} catch (error) {
    fail(error);
    throw error;
}
