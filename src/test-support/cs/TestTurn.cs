using System;
using System.Runtime.InteropServices.JavaScript;
using System.Threading.Tasks;

namespace Buckminster.Tests;

/// <summary>How a test waits for work that completes on a later event-loop turn (WebGPU init, buffer maps, error-scope pops): <c>await TestTurn.Next()</c> between pumps. In the browser and on Node it yields to the JS event loop, which is the only way those completions arrive; natively it is a plain yield. A test that awaits this is an async test, which the wasm runner runs itself (see AsyncTestSubset).</summary>
public static partial class TestTurn
{
    public static async Task Next()
    {
        if (OperatingSystem.IsBrowser())
        {
            await NextJsTurn();
            return;
        }
        await Task.Yield();
    }

    // Registered by the wasm test host's entry scripts (src/test-wasm/wwwroot): a setTimeout(0) promise, so the continuation runs on a fresh event-loop turn after pending promise work.
    [JSImport("nextTurn", "buckminster-test")]
    private static partial Task NextJsTurn();
}
