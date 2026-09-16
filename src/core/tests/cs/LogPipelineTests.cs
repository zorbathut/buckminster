using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Buckminster;
using Buckminster.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// The unified log pipeline: C# and Rust records share one buffer and one delivery path, and the exit-drain at the tail of every buckminster_* call delivers records synchronously within the emitting call -- causal C# stacks, records-before-result on failures. Log.* is the C# entry point and round-trips through Rust (buckminster_log), so these tests exercise the real pipeline end to end.
[TestFixture]
public class LogPipelineTests
{
    private static EngineScope CreateEngine(Action<LogRecord> logSink, LogLevelFilter levelMax = LogLevelFilter.Trace, uint capacity = 1024, LogLevelFilter stacktraceMax = LogLevelFilter.Error)
    {
        // Stderr echo off in tests: the echo channel is verified by eye via the desktop host; asserting our own process stderr isn't worth the contortion.
        return new EngineScope(logSink, config: new EngineConfig { LogLevelMax = levelMax, LogBufferCapacity = capacity, LogStderrLevelMax = LogLevelFilter.Off, LogStacktraceLevelMax = stacktraceMax });
    }

    [Test]
    public void DeliveryIsSynchronousWithinTheEmittingCall()
    {
        List<(LogLevel Level, string Message)> received = new List<(LogLevel, string)>();
        using EngineScope engine = CreateEngine(record => received.Add((record.Level, record.Message)));
        Log.Info("first");
        // The record arrived before Log.Info returned -- delivered by that call's own exit-drain, not some later pump.
        Assert.That(received, Is.EqualTo(new[] { (LogLevel.Info, "first") }));
        Log.Warn("second");
        Assert.That(received, Is.EqualTo(new[] { (LogLevel.Info, "first"), (LogLevel.Warn, "second") }));
    }

    [Test]
    public void RecordsDeliverBeforeTheFailureResultInOrder()
    {
        List<string> received = new List<string>();
        using EngineScope engine = CreateEngine(record => received.Add(record.Message));
        Assert.That(NativeMethods.buckminster_demesne_create(out ulong rawDemesne), Is.EqualTo(FfiCode.Ok));
        // The probe logs two records then panics: both must reach the log sink, in emission order, BEFORE the Panic code comes back -- in-order reporting is the hard guarantee, and a failed call's diagnostics deserve delivery MORE, not less.
        FfiCode code = NativeMethods.buckminster_demesne_test_log_then_panic(rawDemesne);
        Assert.That(code, Is.EqualTo(FfiCode.Panic));
        Assert.That(received, Is.EqualTo(new[] { "first record before the panic", "second record before the panic" }));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("deliberate panic after logging"));
        // And the panic still poisoned the demesne (delivery is orthogonal to the poison policy).
        Assert.That(NativeMethods.buckminster_demesne_test_panic(rawDemesne), Is.EqualTo(FfiCode.Poisoned));
        Assert.That(NativeMethods.buckminster_demesne_destroy(rawDemesne), Is.EqualTo(FfiCode.Ok));
    }

    [Test]
    public void LastErrorSurvivesASinkThatReentersTheFfi()
    {
        // The write-last sequencing rule made distinguishable: a sink that re-enters buckminster_* during a failing call's drain runs a nested guard whose own exit updates the thread's last-error state -- so the outer failure's message survives ONLY because it is stored after the drain. An implementation storing it before the drain passes every other test in this fixture.
        List<FfiCode> nestedCodes = new List<FfiCode>();
        using EngineScope engine = CreateEngine(record => nestedCodes.Add(NativeMethods.buckminster_add(1, 2, out _)));
        Assert.That(NativeMethods.buckminster_demesne_create(out ulong rawDemesne), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_demesne_test_log_then_panic(rawDemesne), Is.EqualTo(FfiCode.Panic));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("deliberate panic after logging"));
        // Journal-style check that the nested calls really ran and succeeded (asserting inside the sink would surface as CallbackError and muddy the path under test).
        Assert.That(nestedCodes, Is.Not.Empty);
        Assert.That(nestedCodes, Is.All.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_demesne_destroy(rawDemesne), Is.EqualTo(FfiCode.Ok));
    }

    [Test]
    public void ReentrantSinkNeitherRecursesNorLosesRecords()
    {
        List<string> received = new List<string>();
        bool nested = false;
        using EngineScope engine = CreateEngine(record =>
        {
            received.Add(record.Message);
            if (!nested)
            {
                nested = true;
                // A sink that logs: the nested buckminster_log's own exit-drain must skip (draining flag), the record waits for the next exit -- no recursion, no loss.
                Log.Info("from inside the sink");
            }
        });
        Log.Info("outer");
        Assert.That(received, Is.EqualTo(new[] { "outer" }));
        Log.Info("next");
        Assert.That(received, Is.EqualTo(new[] { "outer", "from inside the sink", "next" }));
    }

    [Test]
    public void LevelFilterDropsBelowThreshold()
    {
        List<LogLevel> received = new List<LogLevel>();
        using EngineScope engine = CreateEngine(record => received.Add(record.Level), levelMax: LogLevelFilter.Warn);
        Log.Error("kept");
        Log.Warn("kept");
        Log.Info("filtered");
        Log.Trace("filtered");
        Assert.That(received, Is.EqualTo(new[] { LogLevel.Error, LogLevel.Warn }));
    }

    [Test]
    public void OverflowDropsOldestAndReportsTheLossLoudly()
    {
        // Overflow requires records to accumulate without a drain between them; the natural accumulation point under exit-drain is nested emission (a sink that logs runs under the draining flag, so its records buffer for the next exit).
        List<(LogLevel Level, string Message)> received = new List<(LogLevel, string)>();
        using EngineScope engine = CreateEngine(record =>
        {
            received.Add((record.Level, record.Message));
            if (record.Message == "outer")
            {
                Log.Info("nested-one");
                Log.Info("nested-two");
                Log.Info("nested-three");
            }
        }, capacity: 2);
        // The three nested records buffer under capacity 2: "nested-one" is dropped-oldest. "final" then pushes "nested-two" out as well before its exit-drain runs.
        Log.Info("outer");
        Log.Info("final");
        Assert.That(received, Has.Count.EqualTo(4));
        Assert.That(received[0].Message, Is.EqualTo("outer"));
        Assert.That(received[1].Level, Is.EqualTo(LogLevel.Warn));
        Assert.That(received[1].Message, Does.Contain("2 log record"));
        Assert.That(received[1].Message, Does.Contain("never reached the log sink"));
        Assert.That(received[2].Message, Is.EqualTo("nested-three"));
        Assert.That(received[3].Message, Is.EqualTo("final"));
    }

    [Test]
    public void ThrowingSinkSurfacesAtTheCausalCallAndTheTailRedelivers()
    {
        List<string> received = new List<string>();
        bool sinkHealthy = true;
        using EngineScope engine = CreateEngine(record =>
        {
            if (!sinkHealthy && record.Message == "boom")
            {
                throw new InvalidOperationException("sink deliberately failing");
            }
            received.Add(record.Message);
        });
        sinkHealthy = false;
        Log.Info("before");
        // "boom"'s own Log.Info throws -- the causal call site, not a later pump. The record is lost with this exception as its marker.
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => Log.Info("boom"))!;
        Assert.That(error.Message, Does.Contain("sink deliberately failing"));
        Assert.That(received, Is.EqualTo(new[] { "before" }));
        sinkHealthy = true;
        Log.Info("after");
        Assert.That(received, Is.EqualTo(new[] { "before", "after" }));
    }

    [Test]
    public void DisposeDeliversTheStrandedTail()
    {
        List<string> received = new List<string>();
        bool sinkHealthy = true;
        EngineScope engine = CreateEngine(record =>
        {
            if (!sinkHealthy)
            {
                throw new InvalidOperationException("sink down");
            }
            received.Add(record.Message);
        });
        // Stranding needs a multi-record batch whose sink fails partway (a single Log call's batch is one record -- its failure leaves no tail). The two-record probe delivers exactly that: sink fails on record one (lost), record two is pushed back stranded.
        Assert.That(NativeMethods.buckminster_demesne_create(out ulong rawDemesne), Is.EqualTo(FfiCode.Ok));
        sinkHealthy = false;
        Assert.That(NativeMethods.buckminster_demesne_test_log_then_panic(rawDemesne), Is.EqualTo(FfiCode.Panic));
        // The sink's exception is stashed (the body's Panic won the return code); take it so it can't misattribute to a later call.
        Assert.That(CallbackExceptionStash.Take(), Is.Not.Null);
        sinkHealthy = true;
        // Disposing the scope (Engine.Shutdown) destroys first; destroy's own exit-drain delivers the stranded tail through the still-registered sink. The raw probe demesne is destroyed after (its exit sees a cleared sink and delivers nothing).
        engine.Dispose();
        Assert.That(received, Is.EqualTo(new[] { "second record before the panic" }));
        Assert.That(NativeMethods.buckminster_demesne_destroy(rawDemesne), Is.EqualTo(FfiCode.Ok));
    }

    [Test]
    public void DropReportSurvivesAThrowingSink()
    {
        // The one record whose loss would defeat the loudness invariant: if the sink throws on the synthesized drop-report itself, the count must persist and be re-reported (with any accrued additions) once delivery works.
        List<string> received = new List<string>();
        bool reportBlocked = true;
        using EngineScope engine = CreateEngine(record =>
        {
            if (reportBlocked && record.Message.Contains("never reached the log sink"))
            {
                throw new InvalidOperationException("report rejected");
            }
            received.Add(record.Message);
            if (record.Message == "outer")
            {
                Log.Info("nested-one");
                Log.Info("nested-two");
                Log.Info("nested-three");
            }
        }, capacity: 2);
        Log.Info("outer");
        // nested-one was dropped (capacity 2); "mid" evicts nested-two; the drain leads with the report, which the sink rejects -- report lost from the batch but its count persists, tail pushed back.
        Assert.Throws<InvalidOperationException>(() => Log.Info("mid"));
        reportBlocked = false;
        // "post" evicts nested-three (count now 3); this drain's report must claim all three.
        Log.Info("post");
        Assert.That(received, Is.EqualTo(new[] { "outer", "3 log record(s) never reached the log sink: buffer capacity exceeded (stderr may have carried them)", "mid", "post" }));
    }

    [Test]
    public void TailRedeliversAheadOfFreshRecords()
    {
        List<string> received = new List<string>();
        bool sinkHealthy = true;
        using EngineScope engine = CreateEngine(record =>
        {
            if (!sinkHealthy)
            {
                throw new InvalidOperationException("sink down");
            }
            received.Add(record.Message);
        });
        Assert.That(NativeMethods.buckminster_demesne_create(out ulong rawDemesne), Is.EqualTo(FfiCode.Ok));
        sinkHealthy = false;
        // Probe batch of two: sink fails on record one (lost), record two is the pushed-back tail.
        Assert.That(NativeMethods.buckminster_demesne_test_log_then_panic(rawDemesne), Is.EqualTo(FfiCode.Panic));
        Assert.That(CallbackExceptionStash.Take(), Is.Not.Null);
        sinkHealthy = true;
        // One batch, two records: the redelivered tail must precede the fresh record -- it is chronologically older.
        Log.Info("fresh");
        Assert.That(received, Is.EqualTo(new[] { "second record before the panic", "fresh" }));
        Assert.That(NativeMethods.buckminster_demesne_destroy(rawDemesne), Is.EqualTo(FfiCode.Ok));
    }

    [Test]
    public void CreateFailureCleansUpTheSinkRegistration()
    {
        // The regression test for the create-failure path: a new sink that throws on buffered residue during registration must leave NO dangling Rust-side registration -- reversed cleanup order once left a dead key installed, breaking every subsequent create in the process.
        List<string> received = new List<string>();
        bool sinkHealthy = true;
        EngineScope first = CreateEngine(record =>
        {
            if (!sinkHealthy)
            {
                throw new InvalidOperationException("first sink down");
            }
        });
        // Three fresh raw demesnes (the probe poisons its demesne, so each round needs its own), created while the sink is healthy and the buffer empty.
        ulong[] rawDemesnes = new ulong[3];
        for (int i = 0; i < rawDemesnes.Length; i++)
        {
            Assert.That(NativeMethods.buckminster_demesne_create(out rawDemesnes[i]), Is.EqualTo(FfiCode.Ok));
        }
        sinkHealthy = false;
        // Three probe rounds: each drain loses exactly one record to the down sink and pushes the rest back, netting a growing tail. After round three the tail is three records; shutting down (loses one) leaves two -- enough residue to survive the rejecting sink below (which loses one more) and still prove delivery to the healthy create.
        foreach (ulong rawDemesne in rawDemesnes)
        {
            Assert.That(NativeMethods.buckminster_demesne_test_log_then_panic(rawDemesne), Is.EqualTo(FfiCode.Panic));
            Assert.That(CallbackExceptionStash.Take(), Is.Not.Null);
        }
        Assert.Throws<InvalidOperationException>(first.Dispose);
        // Residue is in the buffer, no sink registered. A create whose sink rejects the residue must fail cleanly...
        Assert.Throws<InvalidOperationException>(() => new EngineScope(record => throw new InvalidOperationException("rejects residue"), config: new EngineConfig { LogLevelMax = LogLevelFilter.Trace, LogBufferCapacity = 16, LogStderrLevelMax = LogLevelFilter.Off }));
        // ...and the process must remain fully usable: a healthy create succeeds and receives the residue at registration.
        using EngineScope second = new EngineScope(record => received.Add(record.Message), config: new EngineConfig { LogLevelMax = LogLevelFilter.Trace, LogBufferCapacity = 16, LogStderrLevelMax = LogLevelFilter.Off });
        Assert.That(received, Does.Contain("second record before the panic"));
        foreach (ulong rawDemesne in rawDemesnes)
        {
            Assert.That(NativeMethods.buckminster_demesne_destroy(rawDemesne), Is.EqualTo(FfiCode.Ok));
        }
    }

    [Test]
    public void ExLogsTheFullExceptionAtErrorLevel()
    {
        List<(LogLevel Level, string Message)> received = new List<(LogLevel, string)>();
        using EngineScope engine = CreateEngine(record => received.Add((record.Level, record.Message)));
        Log.Ex(new InvalidOperationException("the thing broke"));
        Assert.That(received, Has.Count.EqualTo(1));
        Assert.That(received[0].Level, Is.EqualTo(LogLevel.Error));
        Assert.That(received[0].Message, Does.Contain("InvalidOperationException"));
        Assert.That(received[0].Message, Does.Contain("the thing broke"));
    }

    [Test]
    public void EmptyMessageIsSafe()
    {
        // C#'s fixed on an empty array pins NULL; the Rust side must handle (null, 0) without touching the pointer (from_raw_parts(null, 0) is a non-unwinding abort no guard can contain).
        List<string> received = new List<string>();
        using EngineScope engine = CreateEngine(record => received.Add(record.Message));
        Log.Info("");
        Assert.That(received, Is.EqualTo(new[] { "" }));
    }

    [Test]
    public void ManagedRecordsCarrySiteAndContextFields()
    {
        List<LogRecord> received = new List<LogRecord>();
        using EngineScope engine = CreateEngine(record => received.Add(record));
        Log.Info("sited");
        Log.Info("categorized", category: "Game");
        Assert.That(received, Has.Count.EqualTo(2));
        // Relational, not exact: the caller attributes must name THIS file (repo-relative via PathMap, so no absolute build path) at a real line, and two call sites must differ.
        Assert.That(received[0].Category, Is.EqualTo("cs"));
        Assert.That(received[0].File, Does.Contain("LogPipelineTests.cs"));
        Assert.That(received[0].File, Does.Not.StartWith("/"));
        Assert.That(received[0].Line, Is.GreaterThan(0));
        Assert.That(received[0].ThreadId, Is.Not.Zero);
        Assert.That(received[0].Trace, Is.Null);
        Assert.That(received[1].Category, Is.EqualTo("Game"));
        Assert.That(received[1].Line, Is.Not.EqualTo(received[0].Line));
        // The one-line rendering carries the site; the trace never rides it.
        Assert.That(received[0].Format(), Does.Contain("LogPipelineTests.cs"));
        Assert.That(received[0].Format(), Does.Contain("sited"));
    }

    [Test]
    public void RustRecordsCarryTheirOwnSite()
    {
        List<LogRecord> received = new List<LogRecord>();
        using EngineScope engine = CreateEngine(record => received.Add(record));
        Assert.That(NativeMethods.buckminster_demesne_create(out ulong rawDemesne), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_demesne_test_log_then_panic(rawDemesne), Is.EqualTo(FfiCode.Panic));
        // The probe's records were emitted by log::error! in demesne.rs: category is the Rust module path, file the Rust source -- stamped by the macro, not by anything C# passed.
        Assert.That(received, Has.Count.EqualTo(2));
        Assert.That(received[0].Category, Is.EqualTo("buckminster_core::demesne"));
        Assert.That(received[0].File, Does.Contain("demesne.rs"));
        Assert.That(received[0].Line, Is.GreaterThan(0));
        Assert.That(NativeMethods.buckminster_demesne_destroy(rawDemesne), Is.EqualTo(FfiCode.Ok));
    }

    [Test]
    public void TickAndTimestampFlowIntoRecords()
    {
        List<LogRecord> received = new List<LogRecord>();
        using EngineScope engine = CreateEngine(record => received.Add(record));
        Log.Info("at tick zero");
        Assert.That(NativeMethods.buckminster_globals_tick(0.016, out ulong tickCount), Is.EqualTo(FfiCode.Ok));
        Assert.That(tickCount, Is.EqualTo(1));
        Log.Info("at tick one");
        Assert.That(received, Has.Count.EqualTo(2));
        Assert.That(received[0].Tick, Is.Zero);
        Assert.That(received[1].Tick, Is.EqualTo(1));
        // Process-relative microseconds: monotonic across records, no wall-clock claim.
        Assert.That(received[1].TimeMicros, Is.GreaterThanOrEqualTo(received[0].TimeMicros));
    }

    [Test]
    public void CategoryOverridesFilterAndOpenTheBufferedChannel()
    {
        List<LogRecord> received = new List<LogRecord>();
        // Base threshold Warn: Info is normally dropped, so an override ABOVE the base proves the global gate widens, and one below proves per-category quieting.
        using EngineScope engine = CreateEngine(record => received.Add(record), levelMax: LogLevelFilter.Warn);
        Log.CategoryLevelSet("chatty", LogLevelFilter.Trace);
        Log.CategoryLevelSet("noisy", LogLevelFilter.Off);
        Log.Debug("opened above base", category: "chatty");
        Log.Error("silenced entirely", category: "noisy");
        Log.Warn("base still applies", category: "other");
        Log.Info("base still drops", category: "other");
        Log.CategoryLevelsClear();
        Log.Debug("cleared", category: "chatty");
        Assert.That(received.ConvertAll(record => record.Message), Is.EqualTo(new[] { "opened above base", "base still applies" }));
    }

    [Test]
    public void CategoryOverridesMatchBySegmentPrefixLongestFirst()
    {
        List<LogRecord> received = new List<LogRecord>();
        using EngineScope engine = CreateEngine(record => received.Add(record));
        Log.CategoryLevelSet("game", LogLevelFilter.Off);
        Log.CategoryLevelSet("game::ui", LogLevelFilter.Trace);
        Log.Info("parent silenced", category: "game::net");
        Log.Info("child reopened", category: "game::ui::button");
        Log.Info("not a segment match", category: "gameplay");
        Log.CategoryLevelsClear();
        Assert.That(received.ConvertAll(record => record.Message), Is.EqualTo(new[] { "child reopened", "not a segment match" }));
    }

    [Test]
    public void RustErrorRecordsCarryAPrunedNativeTrace()
    {
        List<LogRecord> received = new List<LogRecord>();
        using EngineScope engine = CreateEngine(record => received.Add(record));
        Assert.That(NativeMethods.buckminster_demesne_create(out ulong rawDemesne), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_demesne_test_log_then_panic(rawDemesne), Is.EqualTo(FfiCode.Panic));
        Assert.That(NativeMethods.buckminster_demesne_destroy(rawDemesne), Is.EqualTo(FfiCode.Ok));
        Assert.That(received, Has.Count.GreaterThanOrEqualTo(2));
        if (RuntimeInformation.ProcessArchitecture == Architecture.Wasm)
        {
            // Native capture is Unsupported on wasm, but Mono's walker crosses the reverse-P/Invoke, so a same-call record still carries the MANAGED half (proven empirically -- the plan expected neither).
            Assert.That(received[0].Trace, Does.StartWith("--- managed ---"));
            Assert.That(received[0].Trace, Does.Not.Contain("ffi::guard"));
            return;
        }
        // The probe's Error records cleared the default threshold: a symbolized trace naming the emitting Rust code, with the capture noise and FFI rails pruned away.
        Assert.That(received[0].Trace, Is.Not.Null);
        Assert.That(received[0].Trace, Does.Contain("demesne"));
        Assert.That(received[0].Trace, Does.Not.Contain("ffi::guard"));
        Assert.That(received[0].Trace, Does.Not.Contain("force_capture"));
    }

    [Test]
    public void TraceCaptureHonorsTheThresholdAndSkipsManagedRecords()
    {
        List<LogRecord> received = new List<LogRecord>();
        // Threshold Off: never capture -- the same Rust Error records now arrive bare on every cell.
        using (EngineScope quiet = CreateEngine(record => received.Add(record), stacktraceMax: LogLevelFilter.Off))
        {
            Assert.That(NativeMethods.buckminster_demesne_create(out ulong rawDemesne), Is.EqualTo(FfiCode.Ok));
            Assert.That(NativeMethods.buckminster_demesne_test_log_then_panic(rawDemesne), Is.EqualTo(FfiCode.Panic));
            Assert.That(NativeMethods.buckminster_demesne_destroy(rawDemesne), Is.EqualTo(FfiCode.Ok));
            Assert.That(received, Is.Not.Empty);
            Assert.That(received.TrueForAll(record => record.Trace == null), Is.True);
        }
        received.Clear();
        // Managed-originated records skip NATIVE capture even under a permissive threshold -- their interesting stack is managed and arrives via the splice; the native side would only photograph the log export's plumbing, so the trace is the managed block alone.
        using (EngineScope open = CreateEngine(record => received.Add(record), stacktraceMax: LogLevelFilter.Trace))
        {
            Log.Error("managed error");
            Assert.That(received, Has.Count.EqualTo(1));
            Assert.That(received[0].Trace, Does.StartWith("--- managed ---"));
        }
    }

    [Test]
    public void SpliceAttachesTheManagedStackToSameCallRecords()
    {
        List<LogRecord> received = new List<LogRecord>();
        using EngineScope engine = CreateEngine(record => received.Add(record));
        if (RuntimeInformation.ProcessArchitecture == Architecture.Wasm)
        {
            // Mono's wasm walker crosses the reverse-P/Invoke in practice, so the managed splice holds here too; only the native half is absent (backtrace Unsupported).
            Log.Error("wasm managed splice");
            Assert.That(received, Has.Count.EqualTo(1));
            Assert.That(received[0].Trace, Does.StartWith("--- managed ---"));
            Assert.That(received[0].Trace, Does.Contain(nameof(SpliceAttachesTheManagedStackToSameCallRecords)));
            return;
        }
        // A managed Error record: no native half, but the delivery-time managed stack is provably this call's -- the trace is the managed block alone, naming this test method and not the engine glue.
        Log.Error("managed spliced");
        Assert.That(received, Has.Count.EqualTo(1));
        Assert.That(received[0].Trace, Is.Not.Null);
        Assert.That(received[0].Trace, Does.StartWith("--- managed ---"));
        Assert.That(received[0].Trace, Does.Contain(nameof(SpliceAttachesTheManagedStackToSameCallRecords)));
        Assert.That(received[0].Trace, Does.Not.Contain("SinkAdapter"));
        Assert.That(received[0].Trace, Does.Not.Contain("NativeMethods"));
        received.Clear();
        // A Rust-side Error record emitted under this same call: both halves, native first, seam marked.
        int capturesBefore = Engine.ManagedStackCaptures;
        Assert.That(NativeMethods.buckminster_demesne_create(out ulong rawDemesne), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_demesne_test_log_then_panic(rawDemesne), Is.EqualTo(FfiCode.Panic));
        Assert.That(NativeMethods.buckminster_demesne_destroy(rawDemesne), Is.EqualTo(FfiCode.Ok));
        Assert.That(received[0].Trace, Is.Not.Null);
        Assert.That(received[0].Trace, Does.Contain("demesne"));
        Assert.That(received[0].Trace, Does.Contain("--- managed ---"));
        Assert.That(received[0].Trace, Does.Contain(nameof(SpliceAttachesTheManagedStackToSameCallRecords)));
        // Both probe records rode one drain batch: exactly ONE managed capture happened (the counter is the proof -- identical strings alone cannot distinguish one capture from two identical ones), and both records carry it.
        Assert.That(received, Has.Count.EqualTo(2));
        Assert.That(Engine.ManagedStackCaptures - capturesBefore, Is.EqualTo(1));
        string ManagedHalf(string trace)
        {
            int seam = trace.IndexOf("--- managed ---", StringComparison.Ordinal);
            Assert.That(seam, Is.GreaterThanOrEqualTo(0));
            return trace.Substring(seam);
        }
        Assert.That(ManagedHalf(received[1].Trace!), Is.EqualTo(ManagedHalf(received[0].Trace!)));
    }

    [Test]
    public void OffThreadRecordsNeverGetAManagedSplice()
    {
        if (RuntimeInformation.ProcessArchitecture == Architecture.Wasm)
        {
            // std::thread::spawn fails on this emscripten configuration (no thread support); the probe export is native-cell machinery.
            Assert.Pass("no threads on wasm");
        }
        List<LogRecord> received = new List<LogRecord>();
        using EngineScope engine = CreateEngine(record => received.Add(record));
        Native.LogTestEmitOffThread("from a worker");
        Assert.That(received, Has.Count.EqualTo(1));
        Assert.That(received[0].Message, Is.EqualTo("from a worker"));
        // The worker's record carries its own native trace but no managed block: the delivery-time managed stack belongs to THIS call, not to the emitter, and a wrong splice is worse than none.
        Assert.That(received[0].Trace, Is.Not.Null);
        Assert.That(received[0].Trace, Does.Not.Contain("--- managed ---"));
    }

    [Test]
    public void ReentrantSinkDoesNotBreakBatchCorrelation()
    {
        List<LogRecord> received = new List<LogRecord>();
        bool reentered = false;
        using EngineScope engine = CreateEngine(record =>
        {
            received.Add(record);
            if (!reentered)
            {
                reentered = true;
                // A nested FFI call mid-drain runs a nested guard; its token scope must RESTORE the outer token, or the batch's remaining records lose their splice.
                NativeMethods.buckminster_add(1, 2, out _);
            }
        });
        Assert.That(NativeMethods.buckminster_demesne_create(out ulong rawDemesne), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_demesne_test_log_then_panic(rawDemesne), Is.EqualTo(FfiCode.Panic));
        Assert.That(NativeMethods.buckminster_demesne_destroy(rawDemesne), Is.EqualTo(FfiCode.Ok));
        Assert.That(received, Has.Count.EqualTo(2));
        Assert.That(received[0].Trace, Does.Contain("--- managed ---"));
        Assert.That(received[1].Trace, Does.Contain("--- managed ---"));
    }

    [Test]
    public void PanicErrorsCarryLocationAndRustTrace()
    {
        using EngineScope engine = CreateEngine(record => { });
        Assert.That(NativeMethods.buckminster_test_panic(), Is.EqualTo(FfiCode.Panic));
        string message = NativeMethods.LastErrorMessage()!;
        // The payload text leads unchanged; the hook's capture appends the panic's source location, and (where capture is supported) the pruned Rust frames -- so the exception a panic becomes C#-side carries the Rust half of the story alongside its own managed stack.
        Assert.That(message, Does.Contain("deliberate panic for FFI containment testing"));
        Assert.That(message, Does.Contain("panicked at"));
        Assert.That(message, Does.Contain("lib.rs"));
        if (RuntimeInformation.ProcessArchitecture != Architecture.Wasm)
        {
            Assert.That(message, Does.Contain("test_panic"));
        }
    }

    [Test]
    public void OnceVariantsFireOncePerSiteAndKey()
    {
        List<LogRecord> received = new List<LogRecord>();
        using EngineScope engine = CreateEngine(record => received.Add(record));
        bool firstFired = false;
        for (int i = 0; i < 3; i++)
        {
            // One call site executed three times: exactly one delivery, and the return value reports who fired.
            bool fired = Log.WarnOnce("site-latched");
            firstFired = firstFired || (i == 0 && fired);
            if (i > 0)
            {
                Assert.That(fired, Is.False);
            }
        }
        Assert.That(firstFired, Is.True);
        for (int i = 0; i < 2; i++)
        {
            // Same site, two keys: the key partitions the latch.
            Log.WarnOnce("keyed", key: 1UL);
            Log.WarnOnce("keyed", key: 2UL);
        }
        Log.ErrorOnce("error latched");
        Assert.That(received.ConvertAll(record => (record.Level, record.Message)), Is.EqualTo(new[]
        {
            (LogLevel.Warn, "site-latched"),
            (LogLevel.Warn, "keyed"),
            (LogLevel.Warn, "keyed"),
            (LogLevel.Error, "error latched"),
        }));
    }

    [Test]
    public void OnceLatchesResetPerInitialize()
    {
        static void EmitFromOneSite()
        {
            Log.WarnOnce("cycle-scoped");
        }
        List<LogRecord> received = new List<LogRecord>();
        using (EngineScope first = CreateEngine(record => received.Add(record)))
        {
            EmitFromOneSite();
            EmitFromOneSite();
        }
        using (EngineScope second = CreateEngine(record => received.Add(record)))
        {
            // Same call site, fresh engine cycle: Initialize cleared the latch.
            EmitFromOneSite();
        }
        Assert.That(received.ConvertAll(record => record.Message), Is.EqualTo(new[] { "cycle-scoped", "cycle-scoped" }));
    }

    [Test]
    public void CategoryOverrideRejectsInvalidLevels()
    {
        // An undeclared LogLevelFilter value is rejected by the generated enum-parameter glue, naming the enum.
        using EngineScope engine = CreateEngine(record => { });
        Assert.That(() => Log.CategoryLevelSet("x", (LogLevelFilter)6), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("LogLevelFilter"));
        Assert.That(() => Log.CategoryLevelSet("x", (LogLevelFilter)(-1)), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("LogLevelFilter"));
    }

    [Test]
    public void InvalidConfigLevelsAreRejected()
    {
        // Each threshold is validated by the generated raw-bytes walk over EngineConfig before Rust forms a reference, and the error names the offending field -- so the five cases are distinguishable, not one blanket throw.
        Assert.That(() => CreateEngine(record => { }, levelMax: (LogLevelFilter)6), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("log_level_max"));
        Assert.That(() => CreateEngine(record => { }, levelMax: (LogLevelFilter)(-1)), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("log_level_max"));
        Assert.That(() => new EngineScope(record => { }, config: new EngineConfig { LogLevelMax = LogLevelFilter.Trace, LogBufferCapacity = 16, LogStderrLevelMax = (LogLevelFilter)9 }), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("log_stderr_level_max"));
        Assert.That(() => CreateEngine(record => { }, stacktraceMax: (LogLevelFilter)6), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("log_stacktrace_level_max"));
        Assert.That(() => CreateEngine(record => { }, stacktraceMax: (LogLevelFilter)(-1)), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("log_stacktrace_level_max"));
    }

    // A deliberately-discarding sink: silent log dropping is banned as a DEFAULT, and writing the discard down as an implementation is the sanctioned form.
    private sealed class SinkNull : ILogSink
    {
        public void Write(ReadOnlySpan<byte> record)
        {
        }
    }

    [Test]
    public void SinkReplacementReleasesTheSupersededRegistration()
    {
        // The no-manual-bookkeeping lifetime claim, pinned: every transition (set-over-set, clear) must release exactly the superseded key via the Rust proxy's drop firing the release thunk.
        LogSinkVtable first = LogSinkThunks.Create(new SinkNull());
        Native.LogSinkSet(in first);
        LogSinkVtable second = LogSinkThunks.Create(new SinkNull());
        Native.LogSinkSet(in second);
        Assert.That(() => CallbackTable.Get(first.Userdata), Throws.TypeOf<System.Collections.Generic.KeyNotFoundException>());
        Assert.That(CallbackTable.Get(second.Userdata), Is.Not.Null);
        Native.LogSinkClear();
        Assert.That(() => CallbackTable.Get(second.Userdata), Throws.TypeOf<System.Collections.Generic.KeyNotFoundException>());
    }
}
