using System;
using System.Runtime.InteropServices.JavaScript;
using Buckminster.Tests;

namespace Buckminster.Host.Web;

// The browser host. Its job is running the C# test suite in-host and handing the report to main.js for rendering -- the matrix's cs-wasm-browser cell, a permanent role, not scaffolding. Real browser hosting arrives with the web render target and gets designed then, alongside the runner role rather than replacing it.
internal static class Program
{
    private static int Main()
    {
        Console.WriteLine("Buckminster.Host.Web runtime up");
        return 0;
    }
}

// JS-facing surface (main.js calls this via getAssemblyExports). Host-executable surface, not Buckminster library API.
public partial class ExportsTest
{
    [JSExport]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "WasmHost.props publishes untrimmed (PublishTrimmed=false) and roots this assembly besides; no fixture can be trimmed away")]
    internal static string RunTests()
    {
        // The final line is the driver's sentinel (tools/lib/wasmbrowser.py): the report ends with BUCKMINSTER-TEST-EXIT:<0|1>.
        (int failures, string report) = RunnerWasm.Run(typeof(ExportsTest).Assembly);
        return report + "\nBUCKMINSTER-TEST-EXIT:" + (failures > 0 ? "1" : "0");
    }
}
