using System;
using Buckminster.Tests;

namespace Buckminster.Host.WasmNode;

// The Node-hosted wasm host (the wasm-desktop run target): runs the C# test suite in-host and exits with Main's return value (runMainAndExit in main.mjs), since Environment.Exit is broken under wasm. The matrix's cs-wasm-node cell, a permanent role; real wasm-desktop hosting will sit alongside it, not replace it.
internal static class Program
{
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "WasmHost.props publishes untrimmed (PublishTrimmed=false) and roots this assembly besides; no fixture can be trimmed away")]
    private static int Main()
    {
        (int failures, string report) = RunnerWasm.Run(typeof(Program).Assembly);
        Console.WriteLine(report);
        return failures > 0 ? 1 : 0;
    }
}
