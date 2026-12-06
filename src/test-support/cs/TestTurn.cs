using System;
using System.Runtime.InteropServices.JavaScript;
using System.Threading.Tasks;

namespace Buckminster.Tests;

/// <summary>How a test waits for work that completes on a later event-loop turn (WebGPU init, buffer maps, error-scope pops): <c>await TestTurn.Next()</c> between pumps. In the browser and on Node it yields to the JS event loop, which is the only way those completions arrive, and the test resumes on its own thread; natively nothing needs the yield, so there it completes at once and the test carries on where it is. A test that awaits this is an async test, which the wasm runner runs itself (see AsyncTestSubset).</summary>
// Natively not even Task.Yield: NUnit runs async tests with no synchronization context, so a yield would resume the test on a thread-pool thread, and a demesne refuses every thread but the one that made it (ARCHITECTURE.md threading). A native test that awaits real asynchronous work resumes on a pool thread all the same, so it keeps demesne calls on one side of that await.
public static partial class TestTurn
{
    public static Task Next()
    {
        if (OperatingSystem.IsBrowser())
        {
            return NextJsTurn();
        }
        return Task.CompletedTask;
    }

    // Registered by the wasm test host's entry scripts (src/test-wasm/wwwroot): a setTimeout(0) promise, so the continuation runs on a fresh event-loop turn after pending promise work.
    [JSImport("nextTurn", "buckminster-test")]
    private static partial Task NextJsTurn();
}
