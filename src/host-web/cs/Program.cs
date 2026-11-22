using System;
using System.Runtime.InteropServices.JavaScript;
using Buckminster.Tests;

namespace Buckminster.Host.Web;

// The browser host: runs the C# test suite in-host and hands the report to main.js. The matrix's cs-wasm-browser cell, a permanent role; real browser hosting will sit alongside it, not replace it.
internal static class Program
{
    private static int Main()
    {
        Console.WriteLine("Buckminster.Host.Web runtime up");
        return 0;
    }
}

// Called by main.js via getAssemblyExports; host surface, not library API.
internal partial class ExportsTest
{
    [JSExport]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "WasmHost.props publishes untrimmed (PublishTrimmed=false) and roots this assembly besides; no fixture can be trimmed away")]
    internal static string RunTests()
    {
        // The final line is the sentinel tools/lib/wasmbrowser.py reads.
        (int failures, string report) = RunnerWasm.Run(typeof(ExportsTest).Assembly);
        return report + "\nBUCKMINSTER-TEST-EXIT:" + (failures > 0 ? "1" : "0");
    }
}
