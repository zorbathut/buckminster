using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class ManagedStackTraceTests
{
    // A wasm AOT build's JS stack as V8 wrote it for a log record (shortened URLs): the runtime's JS frames, the capture's own interop stub and methods, the log sink, a Rust frame, then the managed code that logged.
    private const string V8Stack =
        "Error\n" +
        "    at http://h/_framework/dotnet.runtime.js:3:63438\n" +
        "    at xc (http://h/_framework/dotnet.runtime.js:3:176581)\n" +
        "    at dotnet.native.wasm.aot_wrapper_System_Runtime_InteropServices_JavaScript_InvokeJSImportST (http://h/_framework/dotnet.native.wasm:wasm-function[9]:0x1)\n" +
        "    at dotnet.native.wasm.Buckminster_Core_Buckminster_ManagedStackTrace__NewErrorg____InvokeJSFunction_2_0 (http://h/_framework/dotnet.native.wasm:wasm-function[10]:0x2)\n" +
        "    at dotnet.native.wasm.Buckminster_Core_Buckminster_ManagedStackTrace_NewError (http://h/_framework/dotnet.native.wasm:wasm-function[11]:0x3)\n" +
        "    at dotnet.native.wasm.Buckminster_Core_Buckminster_ManagedStackTrace_Capture (http://h/_framework/dotnet.native.wasm:wasm-function[12]:0x4)\n" +
        "    at dotnet.native.wasm.Buckminster_Core_Buckminster_Engine_SinkAdapter_Write (http://h/_framework/dotnet.native.wasm:wasm-function[13]:0x5)\n" +
        "    at dotnet.native.wasm._$LT$buckminster_core..logging..LogSinkVtable$GT$::write::h13b877246724d30f (http://h/_framework/dotnet.native.wasm:wasm-function[14]:0x6)\n" +
        "    at dotnet.native.wasm.buckminster_core::ffi::guard::h0000000000000000 (http://h/_framework/dotnet.native.wasm:wasm-function[15]:0x7)\n" +
        "    at dotnet.native.wasm.Buckminster_Tests_LogPipelineTests_SomeTest (http://h/_framework/dotnet.native.wasm:wasm-function[16]:0x8)";

    [Test]
    public void ManagedFrames_KeepsWhatIsOutwardOfTheCaptureLessRust()
    {
        string frames = ManagedStackTrace.ManagedFrames(V8Stack);
        Assert.That(frames, Does.Contain("Buckminster_Tests_LogPipelineTests_SomeTest"), "the code that logged");
        Assert.That(frames, Does.Contain("Buckminster_Core_Buckminster_Engine_SinkAdapter_Write"), "managed frames between the capture and the logger stay");
        Assert.That(frames, Does.Not.Contain("ManagedStackTrace"), "the capture's own frames");
        Assert.That(frames, Does.Not.Contain("InvokeJSImportST"), "the interop frames inside the capture");
        Assert.That(frames, Does.Not.Contain("ffi::guard"), "Rust's frames");
        Assert.That(frames, Does.Not.Contain("dotnet.runtime.js"), "JS frames");
        Assert.That(frames, Does.Not.StartWith("Error"), "the stack's header");
    }

    [Test]
    public void ManagedFrames_ReadsFirefoxFramesToo()
    {
        const string firefoxStack =
            "Buckminster_Core_Buckminster_ManagedStackTrace_Capture@http://h/_framework/dotnet.native.wasm:wasm-function[12]:0x4\n" +
            "Buckminster_Tests_LogPipelineTests_SomeTest@http://h/_framework/dotnet.native.wasm:wasm-function[16]:0x8\n";
        Assert.That(ManagedStackTrace.ManagedFrames(firefoxStack), Does.Contain("Buckminster_Tests_LogPipelineTests_SomeTest"));
    }

    [Test]
    public void Capture_StartsAtTheCaller()
    {
        string trace = ManagedStackTrace.Capture();
        // The method by its .NET name natively, by its wasm symbol from a JS stack.
        Assert.That(trace, Does.Not.Contain("ManagedStackTrace.Capture").And.Not.Contain("ManagedStackTrace_Capture"));
        if (trace.Length != 0)
        {
            // Empty only where neither walker sees managed frames: never natively, and the JS stack names this method by its symbol.
            Assert.That(trace, Does.Contain(nameof(Capture_StartsAtTheCaller)));
        }
    }
}
