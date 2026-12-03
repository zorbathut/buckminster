// Node entry point: boot the runtime, run the in-host test suite, print the report and exit with the sentinel's code. Run from the publish output's wwwroot, where _framework/ sits beside it.
import { readdirSync } from 'node:fs';

// The publish fingerprints dotnet.js (the browser reaches it through index.html's import map, which Node doesn't read), so find it by shape.
const loaders = readdirSync(new URL('./_framework/', import.meta.url)).filter(name => /^dotnet\.[a-z0-9]+\.js$/.test(name));
if (loaders.length !== 1) {
    console.error(`expected exactly one fingerprinted dotnet.js in _framework, found: ${loaders.join(', ') || 'none'}`);
    process.exit(1);
}
const { dotnet } = await import(`./_framework/${loaders[0]}`);

const { getAssemblyExports, getConfig } = await dotnet.create();
const exports = await getAssemblyExports(getConfig().mainAssemblyName);
const report = exports.Buckminster.Tests.Wasm.ExportsTest.RunTests();
console.log(report);
const code = /BUCKMINSTER-TEST-EXIT:(\d+)$/.exec(report);
process.exit(code ? Number(code[1]) : 1);
