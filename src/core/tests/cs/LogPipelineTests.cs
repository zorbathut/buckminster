using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Buckminster;
using Buckminster.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// The log pipeline end to end, through Log.* and the exit-drain.
[TestFixture]
public class LogPipelineTests
{
    private static EngineConfig ConfigPipeline(LogLevelFilter levelMax = LogLevelFilter.Trace, uint capacity = 1024, LogLevelFilter stacktraceMax = LogLevelFilter.Error)
    {
        return EngineScope.ConfigTest with { LogLevelMax = levelMax, LogBufferCapacity = capacity, LogStacktraceLevelMax = stacktraceMax };
    }

    private static EngineScope CreateEngine(Action<LogRecord> observe, LogLevelFilter levelMax = LogLevelFilter.Trace, uint capacity = 1024, LogLevelFilter stacktraceMax = LogLevelFilter.Error)
    {
        return new EngineScope(config: ConfigPipeline(levelMax, capacity, stacktraceMax), observe: observe);
    }

    // The records these tests emit deliberately: managed ones from this file, and the two the Rust demesne probe logs before its panic.
    // Rust's root is a constant in logging.rs and C#'s is the PathMap; resolving both languages' record paths against the real tree pins them to one form by meaning, which a literal prefix can't (the constant supplies ./src/ wherever the workspace sits). Native only: a wasm host has no source tree.
    private static void AssertNamesARealFileFromTheRepoRoot(string file)
    {
        if (!OperatingSystem.IsBrowser())
        {
            Assert.That(File.Exists(Path.Combine(Golden.RepoRoot(), file)), Is.True, $"{file} names a file under the repo root");
        }
    }

    private static bool IsFromThisFile(LogRecord record)
    {
        return record.File.EndsWith($"/{nameof(LogPipelineTests)}.cs", StringComparison.Ordinal);
    }

    private static bool IsProbeDemesne(LogRecord record)
    {
        return record.Category == "buckminster_core::demesne";
    }

    [Test]
    public void DeliveryIsSynchronousWithinTheEmittingCall()
    {
        List<(LogLevel Level, string Message)> received = new List<(LogLevel, string)>();
        using EngineScope engine = CreateEngine(record => received.Add((record.Level, record.Message)));
        engine.Expect(LogLevel.Warn, IsFromThisFile);
        Log.Info("first");
        // Delivered by Log.Info's own exit-drain, before it returned.
        Assert.That(received, Is.EqualTo(new[] { (LogLevel.Info, "first") }));
        Log.Warn("second");
        Assert.That(received, Is.EqualTo(new[] { (LogLevel.Info, "first"), (LogLevel.Warn, "second") }));
    }

    [Test]
    public void RecordsDeliverBeforeTheFailureResultInOrder()
    {
        List<string> received = new List<string>();
        using EngineScope engine = CreateEngine(record => received.Add(record.Message));
        engine.Expect(LogLevel.Error, IsProbeDemesne);
        engine.Expect(LogLevel.Error, IsProbeDemesne);
        Assert.That(NativeMethods.buckminster_demesne_create(out ulong rawDemesne), Is.EqualTo(FfiCode.Ok));
        // The probe logs two records then panics: both must reach the sink, in order, before the Panic code returns.
        FfiCode code = NativeMethods.buckminster_demesne_test_log_then_panic(rawDemesne);
        Assert.That(code, Is.EqualTo(FfiCode.Panic));
        Assert.That(received, Is.EqualTo(new[] { "first record before the panic", "second record before the panic" }));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("deliberate panic after logging"));
        // The panic still poisoned the demesne; delivery is orthogonal to the poison policy.
        Assert.That(NativeMethods.buckminster_demesne_test_panic(rawDemesne), Is.EqualTo(FfiCode.Poisoned));
        Assert.That(NativeMethods.buckminster_demesne_destroy(rawDemesne), Is.EqualTo(FfiCode.Ok));
    }

    [Test]
    public void LastErrorSurvivesASinkThatReentersTheFfi()
    {
        // The sink's nested call updates last-error, so the outer message survives only if stored after the drain; no other test here distinguishes that.
        List<FfiCode> nestedCodes = new List<FfiCode>();
        using EngineScope engine = CreateEngine(record => nestedCodes.Add(NativeMethods.buckminster_add(1, 2, out _)));
        engine.Expect(LogLevel.Error, IsProbeDemesne);
        engine.Expect(LogLevel.Error, IsProbeDemesne);
        Assert.That(NativeMethods.buckminster_demesne_create(out ulong rawDemesne), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_demesne_test_log_then_panic(rawDemesne), Is.EqualTo(FfiCode.Panic));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("deliberate panic after logging"));
        // Journaled because asserting inside the sink would surface as CallbackError and muddy the path under test.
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
                // The nested buckminster_log's exit-drain must skip (draining flag); the record waits for the next exit.
                Log.Info("from inside the sink");
            }
        });
        Log.Info("outer");
        Assert.That(received, Is.EqualTo(new[] { "outer" }));
        Log.Info("next");
        Assert.That(received, Is.EqualTo(new[] { "outer", "from inside the sink", "next" }));
    }

#pragma warning disable CA1416 // The analyzer knows only single-threaded browser-wasm, where blocking throws; [RequiresMultithreading] keeps these tests off it.
    // Bounded, so a thread that never gets to signal fails the test instead of hanging the run.
    private static void AwaitSignal(ManualResetEventSlim signal)
    {
        if (!signal.Wait(TimeSpan.FromSeconds(10)))
        {
            throw new TimeoutException("the other thread never signaled");
        }
    }

    [Test]
    [RequiresMultithreading]
    public void ConcurrentLoggers_EachReceiveTheirOwnRecordsWithinTheirOwnCalls()
    {
        const int Threads = 8;
        const int RecordsEach = 2000;
        ConcurrentQueue<string> strays = new ConcurrentQueue<string>();
        using ThreadLocal<List<string>> received = new ThreadLocal<List<string>>(() => new List<string>());
        using EngineScope engine = CreateEngine(record => received.Value!.Add(record.Message));
        using Barrier start = new Barrier(Threads);
        Task[] loggers = Enumerable.Range(0, Threads).Select(logger => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            for (int index = 0; index < RecordsEach; ++index)
            {
                string message = $"logger {logger} record {index}";
                received.Value!.Clear();
                Log.Info(message);
                if (received.Value.Count != 1 || received.Value[0] != message)
                {
                    strays.Enqueue($"[{message}] got [{string.Join(", ", received.Value)}]");
                }
            }
        }, TaskCreationOptions.LongRunning)).ToArray();
        Task.WaitAll(loggers);
        Assert.That(strays, Is.Empty);
    }

    [Test]
    [RequiresMultithreading]
    public void ARecordWaitingOnOneThread_IsNotDeliveredByAnothersCall()
    {
        ConcurrentQueue<(string Message, int Thread)> received = new ConcurrentQueue<(string, int)>();
        using ManualResetEventSlim waiting = new ManualResetEventSlim();
        using ManualResetEventSlim otherLogged = new ManualResetEventSlim();
        using EngineScope engine = CreateEngine(record =>
        {
            received.Enqueue((record.Message, Environment.CurrentManagedThreadId));
            if (record.Message == "outer")
            {
                // Logged from inside the sink, so it waits for this thread's next call.
                Log.Info("waiting");
                waiting.Set();
                AwaitSignal(otherLogged);
            }
        });
        int owner = 0;
        Task task = Task.Factory.StartNew(() =>
        {
            owner = Environment.CurrentManagedThreadId;
            Log.Info("outer");
            Log.Info("next");
        }, TaskCreationOptions.LongRunning);
        AwaitSignal(waiting);
        Log.Info("other");
        otherLogged.Set();
        task.GetAwaiter().GetResult();
        Assert.That(received, Is.EqualTo(new[] { ("outer", owner), ("other", Environment.CurrentManagedThreadId), ("waiting", owner), ("next", owner) }));
    }

    [Test]
    [RequiresMultithreading]
    public void AThrowingSink_FailsOnlyTheThreadThatLogged()
    {
        const int RecordsEach = 2000;
        using EngineScope engine = CreateEngine(record =>
        {
            if (record.Message == "bad")
            {
                throw new InvalidOperationException("sink deliberately failing");
            }
        });
        using Barrier start = new Barrier(2);
        // Counts the calls that threw.
        int Run(string message)
        {
            start.SignalAndWait();
            int thrown = 0;
            for (int index = 0; index < RecordsEach; ++index)
            {
                try
                {
                    Log.Info(message);
                }
                catch (InvalidOperationException)
                {
                    ++thrown;
                }
            }
            return thrown;
        }
        // This way round because in a threaded AOT web build, catching on a new thread can abort the page. See WAITING.md ".NET's threaded wasm runtime: catching on a new thread can abort the page".
        Task<int> good = Task.Factory.StartNew(() => Run("good"), TaskCreationOptions.LongRunning);
        Assert.That(Run("bad"), Is.EqualTo(RecordsEach));
        Assert.That(good.GetAwaiter().GetResult(), Is.Zero);
    }

    [Test]
    [RequiresMultithreading]
    public void BackgroundRecords_ArriveWithTheThreadsOwnInTheOrderLogged()
    {
        List<(string Message, bool IsBackground)> received = new List<(string, bool)>();
        using EngineScope engine = CreateEngine(record =>
        {
            received.Add((record.Message, record.IsBackground));
            if (record.Message == "outer")
            {
                Log.Info("one");
                Native.LogTestEmitOffThread("two, from a Rust thread");
                Log.Info("three");
            }
        });
        engine.Expect(LogLevel.Error, record => record.Message.StartsWith("two", StringComparison.Ordinal));
        Log.Info("outer");
        Assert.That(received, Is.EqualTo(new[] { ("outer", false) }));
        Log.Info("next");
        Assert.That(received, Is.EqualTo(new[] { ("outer", false), ("one", false), ("two, from a Rust thread", true), ("three", false), ("next", false) }));
    }

    [Test]
    [RequiresMultithreading]
    public void Dispose_DeliversWhatAFinishedThreadLeftWaiting()
    {
        List<(string Message, bool IsBackground)> received = new List<(string, bool)>();
        EngineScope engine = CreateEngine(record =>
        {
            received.Add((record.Message, record.IsBackground));
            if (record.Message == "outer")
            {
                Log.Info("waiting");
            }
        });
        Task.Factory.StartNew(() => Log.Info("outer"), TaskCreationOptions.LongRunning).GetAwaiter().GetResult();
        Log.Info("next");
        Assert.That(received, Is.EqualTo(new[] { ("outer", false), ("next", false) }));
        engine.Dispose();
        Assert.That(received, Is.EqualTo(new[] { ("outer", false), ("next", false), ("waiting", true) }));
    }

    [Test]
    [RequiresMultithreading]
    public void Initialize_DeliversWhatAnotherThreadLoggedBetweenCycles()
    {
        new EngineScope().Dispose();
        FfiCode[] codes = Task.Factory.StartNew(() => new[]
        {
            NativeMethods.buckminster_demesne_create(out ulong rawDemesne),
            NativeMethods.buckminster_demesne_test_log_then_panic(rawDemesne),
            NativeMethods.buckminster_demesne_destroy(rawDemesne),
        }, TaskCreationOptions.LongRunning).GetAwaiter().GetResult();
        Assert.That(codes, Is.EqualTo(new[] { FfiCode.Ok, FfiCode.Panic, FfiCode.Ok }));
        List<string> received = new List<string>();
        using EngineScope engine = EngineScope.CreateSinkRaw(record => received.Add(record.Message));
        Assert.That(received, Is.EqualTo(new[] { "first record before the panic", "second record before the panic" }));
    }

    [Test]
    [RequiresMultithreading]
    public void AnOverflowingThread_NeitherDropsNorReportsAnothersRecords()
    {
        ConcurrentQueue<(string Message, int Thread)> received = new ConcurrentQueue<(string, int)>();
        using ManualResetEventSlim waiting = new ManualResetEventSlim();
        using ManualResetEventSlim overflowed = new ManualResetEventSlim();
        using EngineScope engine = CreateEngine(record =>
        {
            received.Enqueue((record.Message, Environment.CurrentManagedThreadId));
            if (record.Message == "quiet")
            {
                Log.Info("quiet waiting");
                waiting.Set();
                AwaitSignal(overflowed);
            }
            else if (record.Message == "chatty")
            {
                Log.Info("dropped");
                Log.Info("chatty one");
                Log.Info("chatty two");
            }
        }, capacity: 2);
        engine.Expect(LogLevel.Warn, record => record.Category == "buckminster_core::logging");
        int quiet = 0;
        Task task = Task.Factory.StartNew(() =>
        {
            quiet = Environment.CurrentManagedThreadId;
            Log.Info("quiet");
            Log.Info("quiet next");
        }, TaskCreationOptions.LongRunning);
        AwaitSignal(waiting);
        Log.Info("chatty");
        overflowed.Set();
        task.GetAwaiter().GetResult();
        Assert.That(received.Where(record => record.Thread == quiet).Select(record => record.Message), Is.EqualTo(new[] { "quiet", "quiet waiting", "quiet next" }));
        // The drop is still reported, on the thread that overflowed: "chatty next" evicts a second record.
        Log.Info("chatty next");
        List<string> chatty = received.Where(record => record.Thread != quiet).Select(record => record.Message).ToList();
        Assert.That(chatty, Has.Count.EqualTo(4));
        Assert.That(chatty[1], Does.StartWith("2 log record(s)"));
        Assert.That(chatty.Skip(2), Is.EqualTo(new[] { "chatty two", "chatty next" }));
    }
#pragma warning restore CA1416

    [Test]
    public void LevelFilterDropsBelowThreshold()
    {
        List<LogLevel> received = new List<LogLevel>();
        using EngineScope engine = CreateEngine(record => received.Add(record.Level), levelMax: LogLevelFilter.Warn);
        engine.Expect(LogLevel.Error, IsFromThisFile);
        engine.Expect(LogLevel.Warn, IsFromThisFile);
        Log.Error("kept");
        Log.Warn("kept");
        Log.Info("filtered");
        Log.Trace("filtered");
        Assert.That(received, Is.EqualTo(new[] { LogLevel.Error, LogLevel.Warn }));
    }

    [Test]
    public void OverflowDropsOldestAndReportsTheLossLoudly()
    {
        // In this setup records accumulate only during nested emission, so the sink itself logs.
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
        engine.Expect(LogLevel.Warn, record => record.Category == "buckminster_core::logging");
        // The three nested records buffer under capacity 2, dropping "nested-one"; "final" then evicts "nested-two" before its exit-drain runs.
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
    public void ThrowingSinkSurfacesAtTheCausalCallAlone()
    {
        List<string> received = new List<string>();
        bool sinkHealthy = true;
        using EngineScope engine = EngineScope.CreateSinkRaw(record =>
        {
            if (!sinkHealthy && record.Message == "boom")
            {
                throw new InvalidOperationException("sink deliberately failing");
            }
            received.Add(record.Message);
        });
        sinkHealthy = false;
        Log.Info("before");
        // "boom"'s own Log.Info throws, at the causal call site. The record is lost with this exception as its marker.
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => Log.Info("boom"))!;
        Assert.That(error.Message, Does.Contain("sink deliberately failing"));
        Assert.That(received, Is.EqualTo(new[] { "before" }));
        sinkHealthy = true;
        Log.Info("after");
        Assert.That(received, Is.EqualTo(new[] { "before", "after" }));
    }

    [Test]
    public void DisposeDeliversWhatIsStillWaiting()
    {
        List<string> received = new List<string>();
        EngineScope engine = CreateEngine(record =>
        {
            received.Add(record.Message);
            if (record.Message == "outer")
            {
                Log.Info("waiting");
            }
        });
        Log.Info("outer");
        Assert.That(received, Is.EqualTo(new[] { "outer" }));
        // Engine.Shutdown's GlobalsShutdown exit-drain delivers through the still-registered sink.
        engine.Dispose();
        Assert.That(received, Is.EqualTo(new[] { "outer", "waiting" }));
    }

    [Test]
    public void DropReportSurvivesAThrowingSink()
    {
        // If the sink throws on the synthesized drop report itself, the count must persist and be re-reported, with any additions, once delivery works.
        List<string> received = new List<string>();
        bool reportBlocked = true;
        using EngineScope engine = EngineScope.CreateSinkRaw(record =>
        {
            if (reportBlocked && record.Message.Contains("never reached the log sink"))
            {
                throw new InvalidOperationException("report rejected");
            }
            received.Add(record.Message);
            if (record.Message == "outer" || record.Message == "mid")
            {
                Log.Info("nested-one");
                Log.Info("nested-two");
                Log.Info("nested-three");
            }
        }, ConfigPipeline(capacity: 2));
        Log.Info("outer");
        // nested-one was dropped, "mid" evicts nested-two, and the sink rejects the leading report of both: their count persists. "mid"'s own nested records then drop a third.
        Assert.Throws<InvalidOperationException>(() => Log.Info("mid"));
        reportBlocked = false;
        // "post" evicts nested-two again (count now 4); this drain's report must claim all four.
        Log.Info("post");
        Assert.That(received, Is.EqualTo(new[] { "outer", "nested-three", "mid", "4 log record(s) never reached the log sink: buffer capacity exceeded (stderr may have carried them)", "nested-three", "post" }));
    }

    [Test]
    public void AThrowingSinkStillGetsTheRestOfTheCallsRecords()
    {
        List<string> received = new List<string>();
        using EngineScope engine = EngineScope.CreateSinkRaw(record =>
        {
            received.Add(record.Message);
            if (record.Message.StartsWith("first", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("sink deliberately failing");
            }
        }, ConfigPipeline());
        Assert.That(NativeMethods.buckminster_demesne_create(out ulong rawDemesne), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_demesne_test_log_then_panic(rawDemesne), Is.EqualTo(FfiCode.Panic));
        Assert.That(received, Is.EqualTo(new[] { "first record before the panic", "second record before the panic" }));
        // The body's Panic won the return code, so the sink's exception is still stashed.
        Assert.That(CallbackExceptionStash.Take(), Is.TypeOf<InvalidOperationException>());
        // Nothing is left for a later call to trip over.
        Assert.That(NativeMethods.buckminster_demesne_destroy(rawDemesne), Is.EqualTo(FfiCode.Ok));
        Assert.That(received, Has.Count.EqualTo(2));
    }

    [Test]
    public void ASinkThrowingOnSeveralRecordsSurfacesEveryException()
    {
        using EngineScope engine = CreateEngine(record =>
        {
            if (record.Message == "outer")
            {
                // Waits for the next call, whose delivery then has two records.
                Log.Info("waiting");
                return;
            }
            throw new InvalidOperationException(record.Message);
        });
        Log.Info("outer");
        AggregateException error = Assert.Throws<AggregateException>(() => Log.Info("next"))!;
        Assert.That(error.InnerExceptions.Select(inner => inner.Message), Is.EqualTo(new[] { "waiting", "next" }));
    }

    [Test]
    public void AThrowingSinksLaterEngineCalls_DontTakeItsEarlierExceptions()
    {
        List<Exception> nested = new List<Exception>();
        using EngineScope engine = CreateEngine(record =>
        {
            if (record.Message == "outer")
            {
                Log.Info("bad");
            }
            else if (record.Message == "bad")
            {
                throw new FormatException("sink deliberately failing");
            }
            else
            {
                // Any engine call that fails: the level is undeclared.
                nested.Add(Assert.Catch(() => Log.CategoryLevelSet("probe", (LogLevelFilter)99))!);
            }
        });
        Log.Info("outer");
        Assert.Throws<FormatException>(() => Log.Info("next"));
        Assert.That(nested, Has.Count.EqualTo(1));
        Assert.That(nested[0].InnerException, Is.Null);
    }

    [Test]
    public void AnInternalFaultAmongSeveralExceptionsKeepsItsType()
    {
        using EngineScope engine = CreateEngine(record =>
        {
            if (record.Message == "outer")
            {
                Log.Info("waiting");
                return;
            }
            throw record.Message == "waiting" ? new FormatException("ordinary") : new EngineInternalException("internal");
        });
        Log.Info("outer");
        EngineInternalException error = Assert.Throws<EngineInternalException>(() => Log.Info("next"))!;
        Assert.That(((AggregateException)error.InnerException!).InnerExceptions, Has.Count.EqualTo(2));
    }

    [Test]
    public void InitializeFailureCleansUpTheSinkRegistration()
    {
        // Records logged with no engine alive buffer until the next Initialize.
        EngineScope.CreateSinkRaw(record => { }).Dispose();
        Assert.That(NativeMethods.buckminster_demesne_create(out ulong rawDemesne), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_demesne_test_log_then_panic(rawDemesne), Is.EqualTo(FfiCode.Panic));
        Assert.That(NativeMethods.buckminster_demesne_destroy(rawDemesne), Is.EqualTo(FfiCode.Ok));
        // An Initialize whose sink rejects them must fail cleanly...
        AggregateException error = Assert.Throws<AggregateException>(() => EngineScope.CreateSinkRaw(record => throw new InvalidOperationException("rejects residue")))!;
        Assert.That(error.InnerExceptions, Has.Count.EqualTo(2));
        // ...and the process must remain fully usable, with the rejected records gone.
        List<string> received = new List<string>();
        using EngineScope second = EngineScope.CreateSinkRaw(record => received.Add(record.Message));
        Log.Info("healthy");
        Assert.That(received, Is.EqualTo(new[] { "healthy" }));
    }

    [Test]
    public void ExLogsTheFullExceptionAtErrorLevel()
    {
        List<(LogLevel Level, string Message)> received = new List<(LogLevel, string)>();
        using EngineScope engine = CreateEngine(record => received.Add((record.Level, record.Message)));
        engine.Expect(LogLevel.Error, IsFromThisFile);
        Log.Ex(new InvalidOperationException("the thing broke"));
        Assert.That(received, Has.Count.EqualTo(1));
        Assert.That(received[0].Level, Is.EqualTo(LogLevel.Error));
        Assert.That(received[0].Message, Does.Contain("InvalidOperationException"));
        Assert.That(received[0].Message, Does.Contain("the thing broke"));
    }

    [Test]
    public void EmptyMessageIsSafe()
    {
        // C#'s fixed on an empty array pins NULL; (null, 0) must not reach from_raw_parts, a non-unwinding abort no guard can contain.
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
        // The caller attributes name this file, repo-relative via PathMap, at a real line, and two call sites differ.
        Assert.That(received[0].Category, Is.EqualTo("cs"));
        Assert.That(received[0].File, Does.Contain("LogPipelineTests.cs"));
        Assert.That(received[0].File, Does.StartWith("./src/core/tests/cs/"));
        AssertNamesARealFileFromTheRepoRoot(received[0].File);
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
        engine.Expect(LogLevel.Error, IsProbeDemesne);
        engine.Expect(LogLevel.Error, IsProbeDemesne);
        Assert.That(NativeMethods.buckminster_demesne_create(out ulong rawDemesne), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_demesne_test_log_then_panic(rawDemesne), Is.EqualTo(FfiCode.Panic));
        // Emitted by log::error! in demesne.rs: category and file are stamped by the macro, not passed from C#.
        Assert.That(received, Has.Count.EqualTo(2));
        Assert.That(received[0].Category, Is.EqualTo("buckminster_core::demesne"));
        Assert.That(received[0].File, Is.EqualTo("./src/core/rust/demesne.rs"));
        AssertNamesARealFileFromTheRepoRoot(received[0].File);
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
        // Base threshold Warn: an override above it proves the global gate widens, one below proves per-category quieting.
        using EngineScope engine = CreateEngine(record => received.Add(record), levelMax: LogLevelFilter.Warn);
        engine.Expect(LogLevel.Warn, record => record.Category == "other");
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

    // Asserts that a record's trace (or a panic's message) holds the emitting Rust frame, naming in its failure why the native trace may have come back empty.
    private static void AssertNativeTraceContains(string? trace, string frame)
    {
        Assert.That(trace, Does.Contain(frame), SymbolizerReport);
    }

    private static string SymbolizerReport()
    {
        byte[] buffer = new byte[4096];
        while (true)
        {
            uint length = Native.LogTestSymbolizerReport(buffer);
            if (length < buffer.Length)
            {
                return "the native trace's symbolizer, after the fact:\n" + Encoding.UTF8.GetString(buffer, 0, (int)length);
            }
            buffer = new byte[checked((int)length + 1)];
        }
    }

    [Test]
    public void RustErrorRecordsCarryAPrunedNativeTrace()
    {
        List<LogRecord> received = new List<LogRecord>();
        using EngineScope engine = CreateEngine(record => received.Add(record));
        engine.Expect(LogLevel.Error, IsProbeDemesne);
        engine.Expect(LogLevel.Error, IsProbeDemesne);
        Assert.That(NativeMethods.buckminster_demesne_create(out ulong rawDemesne), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_demesne_test_log_then_panic(rawDemesne), Is.EqualTo(FfiCode.Panic));
        Assert.That(NativeMethods.buckminster_demesne_destroy(rawDemesne), Is.EqualTo(FfiCode.Ok));
        Assert.That(received, Has.Count.GreaterThanOrEqualTo(2));
        if (RuntimeInformation.ProcessArchitecture == Architecture.Wasm)
        {
            // Native capture is Unsupported on wasm, but Mono's walker crosses the reverse-P/Invoke, so the managed half still arrives.
            Assert.That(received[0].Trace, Does.StartWith("--- managed ---"));
            Assert.That(received[0].Trace, Does.Not.Contain("ffi::guard"));
            return;
        }
        // A symbolized trace naming the emitting Rust code, with capture noise and FFI rails pruned.
        Assert.That(received[0].Trace, Is.Not.Null);
        AssertNativeTraceContains(received[0].Trace, "demesne");
        Assert.That(received[0].Trace, Does.Not.Contain("ffi::guard"));
        Assert.That(received[0].Trace, Does.Not.Contain("force_capture"));
    }

    [Test]
    public void TraceCaptureHonorsTheThresholdAndSkipsManagedRecords()
    {
        List<LogRecord> received = new List<LogRecord>();
        // Threshold Off: the same Rust Error records arrive bare on every cell.
        using (EngineScope quiet = CreateEngine(record => received.Add(record), stacktraceMax: LogLevelFilter.Off))
        {
            quiet.Expect(LogLevel.Error, IsProbeDemesne);
            quiet.Expect(LogLevel.Error, IsProbeDemesne);
            Assert.That(NativeMethods.buckminster_demesne_create(out ulong rawDemesne), Is.EqualTo(FfiCode.Ok));
            Assert.That(NativeMethods.buckminster_demesne_test_log_then_panic(rawDemesne), Is.EqualTo(FfiCode.Panic));
            Assert.That(NativeMethods.buckminster_demesne_destroy(rawDemesne), Is.EqualTo(FfiCode.Ok));
            Assert.That(received, Is.Not.Empty);
            Assert.That(received.TrueForAll(record => record.Trace == null), Is.True);
        }
        received.Clear();
        // Managed-originated records skip native capture even under a permissive threshold, so the trace is the managed splice alone.
        using (EngineScope open = CreateEngine(record => received.Add(record), stacktraceMax: LogLevelFilter.Trace))
        {
            open.Expect(LogLevel.Error, IsFromThisFile);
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
        engine.Expect(LogLevel.Error, IsFromThisFile);
        if (RuntimeInformation.ProcessArchitecture == Architecture.Wasm)
        {
            // Mono's wasm walker crosses the reverse-P/Invoke, so the managed splice holds; only the native half is absent.
            Log.Error("wasm managed splice");
            Assert.That(received, Has.Count.EqualTo(1));
            Assert.That(received[0].Trace, Does.StartWith("--- managed ---"));
            Assert.That(received[0].Trace, Does.Contain(nameof(SpliceAttachesTheManagedStackToSameCallRecords)));
            return;
        }
        // A managed Error record has no native half: the trace is the managed block alone, naming this test method and not the engine glue.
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
        engine.Expect(LogLevel.Error, IsProbeDemesne);
        engine.Expect(LogLevel.Error, IsProbeDemesne);
        Assert.That(NativeMethods.buckminster_demesne_create(out ulong rawDemesne), Is.EqualTo(FfiCode.Ok));
        Assert.That(NativeMethods.buckminster_demesne_test_log_then_panic(rawDemesne), Is.EqualTo(FfiCode.Panic));
        Assert.That(NativeMethods.buckminster_demesne_destroy(rawDemesne), Is.EqualTo(FfiCode.Ok));
        Assert.That(received[0].Trace, Is.Not.Null);
        AssertNativeTraceContains(received[0].Trace, "demesne");
        Assert.That(received[0].Trace, Does.Contain("--- managed ---"));
        Assert.That(received[0].Trace, Does.Contain(nameof(SpliceAttachesTheManagedStackToSameCallRecords)));
        // Both probe records rode one drain batch: exactly one managed capture happened, and both records carry it.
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
    [RequiresMultithreading]
    public void OffThreadRecordsNeverGetAManagedSplice()
    {
        List<LogRecord> received = new List<LogRecord>();
        using EngineScope engine = CreateEngine(record => received.Add(record));
        engine.Expect(LogLevel.Error, record => record.Category == "buckminster_core::probe");
        Native.LogTestEmitOffThread("from a worker");
        Assert.That(received, Has.Count.EqualTo(1));
        Assert.That(received[0].Message, Is.EqualTo("from a worker"));
        // No managed block: the delivery-time managed stack belongs to this call, not the emitter. Natively the record carries the worker's own native trace; wasm captures none, so there the record has no trace at all.
        if (RuntimeInformation.ProcessArchitecture == Architecture.Wasm)
        {
            Assert.That(received[0].Trace, Is.Null);
            return;
        }
        AssertNativeTraceContains(received[0].Trace, "log_error_from_worker");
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
                // The nested guard must restore the outer token, or the batch's remaining records lose their splice.
                NativeMethods.buckminster_add(1, 2, out _);
            }
        });
        engine.Expect(LogLevel.Error, IsProbeDemesne);
        engine.Expect(LogLevel.Error, IsProbeDemesne);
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
        using EngineScope engine = new EngineScope(config: ConfigPipeline());
        Assert.That(NativeMethods.buckminster_test_panic(), Is.EqualTo(FfiCode.Panic));
        string message = NativeMethods.LastErrorMessage()!;
        // The payload text leads unchanged; the hook's capture appends the panic's location and, where capture is supported, the pruned Rust frames.
        Assert.That(message, Does.Contain("deliberate panic for FFI containment testing"));
        Assert.That(message, Does.Contain("panicked at"));
        Assert.That(message, Does.Contain("lib.rs"));
        if (RuntimeInformation.ProcessArchitecture != Architecture.Wasm)
        {
            AssertNativeTraceContains(message, "test_panic");
        }
    }

    [Test]
    public void OnceVariantsFireOncePerSiteAndKey()
    {
        List<LogRecord> received = new List<LogRecord>();
        using EngineScope engine = CreateEngine(record => received.Add(record));
        engine.Expect(LogLevel.Warn, IsFromThisFile);
        engine.Expect(LogLevel.Warn, IsFromThisFile);
        engine.Expect(LogLevel.Warn, IsFromThisFile);
        engine.Expect(LogLevel.Error, IsFromThisFile);
        bool firstFired = false;
        for (int i = 0; i < 3; i++)
        {
            // One call site executed three times: exactly one delivery, and the return value reports which call fired.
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
            first.Expect(LogLevel.Warn, IsFromThisFile);
            EmitFromOneSite();
            EmitFromOneSite();
        }
        using (EngineScope second = CreateEngine(record => received.Add(record)))
        {
            second.Expect(LogLevel.Warn, IsFromThisFile);
            // Same call site, fresh engine cycle: Initialize cleared the latch.
            EmitFromOneSite();
        }
        Assert.That(received.ConvertAll(record => record.Message), Is.EqualTo(new[] { "cycle-scoped", "cycle-scoped" }));
    }

    [Test]
    public void CategoryOverrideRejectsInvalidLevels()
    {
        // An undeclared LogLevelFilter value is rejected by the generated enum-parameter glue, naming the enum.
        using EngineScope engine = new EngineScope(config: ConfigPipeline());
        Assert.That(() => Log.CategoryLevelSet("x", (LogLevelFilter)6), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("LogLevelFilter"));
        Assert.That(() => Log.CategoryLevelSet("x", (LogLevelFilter)(-1)), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("LogLevelFilter"));
    }

    [Test]
    public void InvalidConfigLevelsAreRejected()
    {
        // The generated raw-bytes walk over EngineConfig names the offending field, so the five cases are distinguishable.
        Assert.That(() => new EngineScope(config: ConfigPipeline(levelMax: (LogLevelFilter)6)), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("log_level_max"));
        Assert.That(() => new EngineScope(config: ConfigPipeline(levelMax: (LogLevelFilter)(-1))), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("log_level_max"));
        Assert.That(() => new EngineScope(config: EngineScope.ConfigTest with { LogBufferCapacity = 16, LogStderrLevelMax = (LogLevelFilter)9 }), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("log_stderr_level_max"));
        Assert.That(() => new EngineScope(config: ConfigPipeline(stacktraceMax: (LogLevelFilter)6)), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("log_stacktrace_level_max"));
        Assert.That(() => new EngineScope(config: ConfigPipeline(stacktraceMax: (LogLevelFilter)(-1))), Throws.TypeOf<InvalidOperationException>().With.Message.Contains("log_stacktrace_level_max"));
    }

    // A deliberately discarding sink: silent log dropping is banned as a default, and writing the discard down is the sanctioned form.
    private sealed class SinkNull : ILogSink
    {
        public bool Write(ReadOnlySpan<byte> record)
        {
            return true;
        }

        public void Finish()
        {
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void MalformedLogRecordReachesTheCallerAsInternal(bool trailingByte)
    {
        // Through the real sink registration: the decoder's failure (a field overrunning the record, or bytes left after the last field) crosses as CallbackError, and FfiCall rethrows it with its own type.
        using EngineScope engine = new EngineScope(config: ConfigPipeline());
        Assert.That(() => Native.LogTestWriteMalformed(trailingByte), Throws.TypeOf<EngineInternalException>());
    }

    [Test]
    public void SinkReplacementReleasesTheSupersededRegistration()
    {
        // Every transition (set over set, clear) must release exactly the superseded key, via the Rust proxy's drop firing the release thunk.
        LogSinkVtable first = LogSinkThunks.Create(new SinkNull());
        Native.LogSinkSet(in first);
        LogSinkVtable second = LogSinkThunks.Create(new SinkNull());
        Native.LogSinkSet(in second);
        Assert.That(() => CallbackTable.Get(first.Userdata), Throws.TypeOf<EngineInternalException>());
        Assert.That(CallbackTable.Get(second.Userdata), Is.Not.Null);
        Native.LogSinkClear();
        Assert.That(() => CallbackTable.Get(second.Userdata), Throws.TypeOf<EngineInternalException>());
    }

    [Test]
    public void LoggingBetweenEngineCyclesIsALoudError()
    {
        // An earlier cycle configured the pipeline; with no engine alive a C# record would otherwise buffer and land in the next cycle's sink.
        new EngineScope().Dispose();
        Assert.Throws<InvalidOperationException>(() => Log.Info("between cycles"));
        Assert.Throws<InvalidOperationException>(() => Log.Error("between cycles"));
    }

    [Test]
    public void CategoryOverridesBetweenEngineCyclesAreALoudError()
    {
        new EngineScope().Dispose();
        Assert.Throws<InvalidOperationException>(() => Log.CategoryLevelSet("between", LogLevelFilter.Trace));
        Assert.Throws<InvalidOperationException>(() => Log.CategoryLevelsClear());
    }

    private sealed class ModuleLogsAtShutdown : IModule
    {
        public Type[] Dependencies
        {
            get { return Type.EmptyTypes; }
        }

        public void Initialize()
        {
        }

        public void Shutdown()
        {
            Log.Info("from module shutdown");
        }

        public void PumpEvents()
        {
        }

        public void Tick(double dt)
        {
        }
    }

    [Test]
    public void ModuleShutdownLogsStillDeliverAtEngineShutdown()
    {
        // The engine is still alive during the module shutdown walk: native teardown comes after it.
        List<string> received = new List<string>();
        using (EngineScope engine = new EngineScope(modules: new IModule[] { new ModuleLogsAtShutdown() }, observe: record => received.Add(record.Message)))
        {
            Engine.PumpEvents();
            // The pump's own record of the initialized modules isn't what this test is about.
            received.Clear();
        }
        Assert.That(received, Is.EqualTo(new[] { "from module shutdown" }));
    }
}
