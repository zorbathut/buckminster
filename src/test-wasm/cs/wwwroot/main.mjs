// Node entry point: boot the runtime, run the in-host test suite, print the report and exit with the sentinel's code. Run from the publish output's wwwroot, where _framework/ sits beside it.
import { readdirSync } from 'node:fs';

// The publish fingerprints dotnet.js (the browser reaches it through index.html's import map, which Node doesn't read), so find it by shape.
const loaders = readdirSync(new URL('./_framework/', import.meta.url)).filter(name => /^dotnet\.[a-z0-9]+\.js$/.test(name));
if (loaders.length !== 1) {
    console.error(`expected exactly one fingerprinted dotnet.js in _framework, found: ${loaders.join(', ') || 'none'}`);
    process.exit(1);
}
const { dotnet } = await import(`./_framework/${loaders[0]}`);

const { getAssemblyExports, getConfig, setModuleImports } = await dotnet.create();
// TestTurn's yield (src/test-support/cs/TestTurn.cs): a fresh event-loop turn.
setModuleImports('buckminster-test', { nextTurn: () => new Promise(resolve => setTimeout(resolve, 0)) });
const exports = await getAssemblyExports(getConfig().mainAssemblyName);
// Node has no WebGPU and no page, so the runner leaves out [RequiresGpu] and [RequiresBrowser] fixtures and says how many.
const report = await exports.Buckminster.Tests.Wasm.ExportsTest.RunTests(false, false);
console.log(report);
const code = /BUCKMINSTER-TEST-EXIT:(\d+)$/.exec(report);
process.exit(code ? Number(code[1]) : 1);
