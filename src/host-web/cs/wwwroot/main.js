// Browser entry point: boot the runtime, run the in-host test suite, render the report into the page. A failure must land on the page, not just the console, with a failing sentinel so the driver sees a failure rather than a timeout.
import { dotnet } from './_framework/dotnet.js'

// Not "out": emscripten-generated code declares a global `var out` that clobbers page variables of that name.
const buckminsterTestOut = document.getElementById('out');
try {
    const { getAssemblyExports, getConfig, runMain } = await dotnet.create();
    const exports = await getAssemblyExports(getConfig().mainAssemblyName);
    buckminsterTestOut.textContent = exports.Buckminster.Host.Web.ExportsTest.RunTests();
    await runMain();
} catch (error) {
    buckminsterTestOut.textContent = 'in-host test run FAILED:\n' + error + '\nBUCKMINSTER-TEST-EXIT:1';
    buckminsterTestOut.style.color = 'red';
    throw error;
}
