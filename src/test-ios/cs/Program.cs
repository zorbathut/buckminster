using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using Buckminster.Host;

namespace Buckminster.Tests.Ios;

// Runs the suite and reports it on the process's own output and in its exit code, which `simctl spawn` passes on, and last in the file its argument names, so an exit before the suite finished can't pass for one after (tools/test-all.py).
internal static class Program
{
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "published untrimmed; no fixture can be trimmed away")]
    private static int Main(string[] args)
    {
        HostConsole.UseProcessStreams();
        (int failures, string report) = RunnerInProcess.Run(typeof(Program).Assembly, hasGpu: true, hasPage: false).GetAwaiter().GetResult();
        Console.Write(report);
        File.WriteAllText(args[0], report);
        return failures > 0 ? 1 : 0;
    }
}
