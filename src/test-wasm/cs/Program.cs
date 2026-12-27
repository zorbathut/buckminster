using System;
using System.Runtime.InteropServices.JavaScript;
using System.Threading.Tasks;
using Buckminster.Tests;

namespace Buckminster.Tests.Wasm;

// The wasm test host: both entry scripts (wwwroot/main.mjs under Node, wwwroot/main.js in the browser) boot the runtime and call RunTests, then report its result their own way. Main only exists because the WebAssembly SDK builds an executable.
internal static class Program
{
    private static int Main()
    {
        return 0;
    }
}

// Called by the entry scripts via getAssemblyExports; host surface, not library API.
internal partial class ExportsTest
{
    [JSExport]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "WasmHost.props publishes untrimmed (PublishTrimmed=false) and roots this assembly besides; no fixture can be trimmed away")]
    internal static async Task<string> RunTests(bool hasGpu, bool hasPage)
    {
        // The final line is the sentinel both entry scripts and tools/lib/wasmbrowser.py read.
        (int failures, string report) = await RunnerInProcess.Run(typeof(ExportsTest).Assembly, hasGpu, hasPage);
        return report + "\nBUCKMINSTER-TEST-EXIT:" + (failures > 0 ? "1" : "0");
    }
}
