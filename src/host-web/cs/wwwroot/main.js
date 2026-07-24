// Browser entry point: boot the runtime, run the in-host test suite, render the report into the page. The final report line is the driver's sentinel (BUCKMINSTER-TEST-EXIT:<code>); a page failure must land on the PAGE too, never just the console -- and the catch path appends its own failing sentinel so the driver sees a loud failure, not a timeout.
import { dotnet } from './_framework/dotnet.js'

// buckminsterTestOut, not "out": emscripten-generated code declares a global `var out` (its print fn) that clobbers page variables of that name, so the name is avoided defensively.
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
