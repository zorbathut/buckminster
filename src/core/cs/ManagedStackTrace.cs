using System;
using System.Diagnostics;
using System.Text;
using Buckminster.Ffi;

namespace Buckminster;

// The managed stack the log pipeline splices into records. On a wasm AOT build, StackTrace sees no frames at all (Mono can't walk AOT-compiled frames there), so the stack comes from the JS engine instead: its wasm frames name AOT'd methods by their mangled symbols (`Buckminster_Core_..._Method`), which keeps the method names a reader or test looks for. That stack is the whole wasm stack, so it is cut down toward what Mono's walker would show: the frames above the capture, less Rust's (the native trace covers those). Runtime and libc frames stay, since nothing in their names tells them apart. Hidden from its own captures, like the log sink that calls it, so a stack starts at the code that logged.
[StackTraceHidden]
internal static class ManagedStackTrace
{
    // Room for the 200 frames the capture keeps (log_js_stack in src/core/rust/logging.rs) at the length of a typical frame line; a longer stack asks again.
    private const int InitialStackBytes = 64 * 1024;

    public static string Capture()
    {
        string managed = new StackTrace(fNeedFileInfo: true).ToString().TrimEnd();
        if (managed.Length == 0 && OperatingSystem.IsBrowser())
        {
            return ManagedFrames(JsStack());
        }
        return managed;
    }

    // The calling thread's JS stack, taken in its own JS context (Native.LogJsStack): on a threaded build that is the worker running this code, where a [JSImport] would take the page's.
    private static string JsStack()
    {
        byte[] buffer = new byte[InitialStackBytes];
        while (true)
        {
            uint length = Native.LogJsStack(buffer);
            if (length < buffer.Length)
            {
                return Encoding.UTF8.GetString(buffer, 0, (int)length);
            }
            buffer = new byte[checked((int)length + 1)];
        }
    }

    // A JS stack's wasm frames (V8 and Firefox both write `wasm-function[` into one) outward of the capture's last own frame, less Rust's: Rust symbols keep their `::` paths, which an AOT'd method's symbol never has. JS frames and the stack's "Error" header go too. Internal for its tests.
    internal static string ManagedFrames(string jsStack)
    {
        string[] lines = jsStack.Split('\n');
        int start = 0;
        for (int index = 0; index < lines.Length; ++index)
        {
            if (lines[index].Contains(CaptureSymbolPrefix, StringComparison.Ordinal))
            {
                start = index + 1;
            }
        }
        StringBuilder kept = new StringBuilder();
        for (int index = start; index < lines.Length; ++index)
        {
            string line = lines[index];
            if (!line.Contains(WasmFrameMarker, StringComparison.Ordinal) || line.Contains("::", StringComparison.Ordinal))
            {
                continue;
            }
            kept.Append(line.TrimEnd()).Append('\n');
        }
        return kept.ToString().TrimEnd();
    }

    private const string WasmFrameMarker = "wasm-function[";
    // This class's AOT'd methods, and their generated interop stubs, as the JS stack names them.
    private const string CaptureSymbolPrefix = "Buckminster_Core_Buckminster_ManagedStackTrace_";
}
