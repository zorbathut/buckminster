using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Buckminster.Ffi;

namespace Buckminster;

// Process-global engine state (log pipeline, module list, exit flag); per-instance state lives in Demesne. Lifecycle: Initialize -> PumpEvents until IsReady -> MainLoop -> Shutdown. Init is async-shaped: hosts must not assume it completes in one pump. Cycles are supported; Initialize (not Shutdown) resets the statics, so post-Shutdown reads stay valid. Host-thread only.
public static class Engine
{
    private static bool initialized;
    // The fault that left the engine unable to continue, refused by PumpEvents, Tick and Render until Shutdown + Initialize. A failed module init or start sets it, since re-pumping would re-run what already succeeded; so does an internal fault escaping one of those entry points, since the state it leaves is suspect. First fault wins.
    private static Exception? latched;
    private static readonly List<IModule> modules = new List<IModule>();
    // Actual init order (topo order isn't unique); Shutdown walks it in reverse.
    private static readonly List<IModule> initOrder = new List<IModule>();
    // How many of initOrder have started (IModuleStart); a module without the interface has once its turn comes.
    private static int startedCount;

    // What the Info record logged once every module has initialized starts with, before the modules' full type names in init order, joined by ", ". The project smokes (tools/lib/projectsmoke.py MODULES_INITIALIZED, which a test pins to this) read it to check each of a project's package modules started.
    internal const string ModulesInitialized = "modules initialized:";

    // What the Info record logged as the engine becomes ready is. The headless project smokes (tools/lib/projectsmoke.py ENGINE_READY, which a test pins to this) wait for it, since a game loads before it.
    internal const string Ready = "engine ready";

    /// <summary>Whether every module has started (<see cref="IModuleStart"/>), and the usergame's Started with them. Nothing ticks or renders before.</summary>
    public static bool IsReady { get; private set; }

    // Whether every module has initialized, from when their events are pumped.
    internal static bool IsInitialized { get; private set; }

    // Whether a module's Start is running, which a pump inside it would run again.
    private static bool starting;

    // Deferred because the caller is usually a module mid-Tick, where synchronous teardown is impossible; the host loop honors it. The engine itself never acts on it, and ticking past it is legal.
    public static bool ExitQueued { get; private set; }

    // Mirrors the native tick counter; a throwing module Tick advances neither.
    public static ulong TickCount { get; private set; }

    /// <summary>Raised when the system suspends the app and when it resumes, during the event pump, after the input and focus changes that came with it (see LifecycleEvent). Suspended is the last call a game is sure to get, so it saves there, before its handler returns; on the web it also saves as it goes, since what a closing page writes can be lost (<see cref="Storage.AreKept"/>). It can come before the usergame's Started has run, when the app leaves the screen while a module still starts (IModuleStart): a game with nothing loaded yet mustn't save over what it has. Every subscriber is called, even after one throws. Cleared by the next Initialize, so subscribers never carry over between cycles.</summary>
    public static event Action<LifecycleEvent>? Lifecycle;

    /// <summary>Whether the app is suspended: from just before Lifecycle raises Suspended until just before it raises Resumed. MainLoop runs no tick or render meanwhile, and the time away never reaches the sim.</summary>
    public static bool IsSuspended { get; private set; }

    // Test observability: identical stack text can't distinguish one capture from two.
    internal static int ManagedStackCaptures;

    // The log sink is mandatory: a host that wants to discard logs passes a discarding delegate. The registration is process-global and last-wins on the Rust side.
    public static void Initialize(EngineConfig config, Action<LogRecord> logSink, IReadOnlyList<IModule> bootModules)
    {
        if (initialized)
        {
            throw new InvalidOperationException("Engine is already initialized; Shutdown first (Initialize/Shutdown cycles are supported)");
        }
        // Validated before anything irreversible happens.
        HashSet<Type> moduleTypes = new HashSet<Type>();
        foreach (IModule module in bootModules)
        {
            if (!moduleTypes.Add(module.GetType()))
            {
                throw new InvalidOperationException($"module type {module.GetType().Name} appears twice in the boot list; a lookup or dependency by that type would be ambiguous, so the boot refuses it up front");
            }
        }
        Native.GlobalsInit(config);
        LogSinkVtable vtable = LogSinkThunks.Create(new SinkAdapter(logSink));
        try
        {
            // The set call's exit-drain is the first delivery and may carry a previous cycle's residue; if the sink throws on it, the globals and registration must not leak.
            Native.LogSinkSet(in vtable);
        }
        catch
        {
            // Order matters: clear the registration first so nothing later can fire a dead callback key. Return codes are unchecked so the sink's original exception wins. Accepted gap: if the set failed before storing (poisoned mutex), the key leaks.
            NativeMethods.buckminster_log_sink_clear();
            NativeMethods.buckminster_globals_shutdown();
            throw;
        }
        // Reset statics only after the fallible work, so a failed Initialize leaves the previous cycle's reads intact.
        initialized = true;
        latched = null;
        IsReady = false;
        IsInitialized = false;
        starting = false;
        startedCount = 0;
        ExitQueued = false;
        TickCount = 0;
        Lifecycle = null;
        IsSuspended = false;
        Log.ResetOnceLatches();
        modules.Clear();
        modules.AddRange(bootModules);
        initOrder.Clear();
        MainLoop.ResetPacing();
    }

    public static void Shutdown()
    {
        if (!initialized)
        {
            // Idempotent.
            return;
        }
        initialized = false;
        try
        {
            // Modules shut down first, in reverse init order, while logging still works. A throwing module Shutdown is logged and the walk continues; only native teardown (or a throwing sink) throws out of Shutdown.
            for (int i = initOrder.Count - 1; i >= 0; i--)
            {
                try
                {
                    initOrder[i].Shutdown();
                }
                catch (Exception exception)
                {
                    Log.Error($"module {initOrder[i].GetType().Name} threw during Shutdown (continuing teardown): {exception}");
                }
            }
        }
        finally
        {
            try
            {
                // Its exit-drain delivers the buffered tail, including module Shutdown logs, through the still-registered sink.
                Native.GlobalsShutdown();
            }
            finally
            {
                // Also unregisters the callback key, via the proxy's release thunk.
                Native.LogSinkClear();
            }
        }
    }

    // Idempotent, and legal pre-Ready.
    public static void QueueExit()
    {
        ThrowIfNotInitialized();
        ExitQueued = true;
    }

    // From the event dispatcher, which claims the hosts' EventLifecycle records.
    internal static void DeliverLifecycle(LifecycleEvent lifecycleEvent)
    {
        bool suspended = lifecycleEvent == LifecycleEvent.Suspended;
        if (suspended == IsSuspended)
        {
            Log.Error($"the host reported {lifecycleEvent} with the app {(suspended ? "already suspended" : "not suspended")}; ignoring it");
            return;
        }
        IsSuspended = suspended;
        if (!suspended)
        {
            MainLoop.DropElapsed();
        }
        // One subscriber's failure mustn't cost another its last chance to save, so what one throws goes on only once all have run, and any others are logged.
        Exception? thrown = null;
        foreach (Action<LifecycleEvent> subscriber in Lifecycle?.GetInvocationList() ?? Array.Empty<Delegate>())
        {
            try
            {
                subscriber(lifecycleEvent);
            }
            catch (Exception exception)
            {
                // An internal fault goes on in place of an ordinary one, since it latches the engine.
                bool outranks = thrown == null || (exception is EngineInternalException && thrown is not EngineInternalException);
                Exception? logged = outranks ? thrown : exception;
                thrown = outranks ? exception : thrown;
                if (logged != null)
                {
                    Log.Error($"another handler of {lifecycleEvent} threw too: {logged}");
                }
            }
        }
        if (thrown != null)
        {
            ExceptionDispatchInfo.Capture(thrown).Throw();
        }
    }

    public static void PumpEvents()
    {
        ThrowIfNotInitialized();
        ThrowIfLatched();
        if (starting)
        {
            throw new InvalidOperationException("a module's Start (a usergame's Started runs in one) can't pump the engine; to load across frames, return false from an IModuleStart.Start and go on in the next");
        }
        if (!IsInitialized)
        {
            try
            {
                InitializeModules();
            }
            catch (Exception exception) when (Latch(exception))
            {
                throw new UnreachableException();
            }
            Log.Info($"{ModulesInitialized} {string.Join(", ", initOrder.ConvertAll(module => module.GetType().FullName))}");
            IsInitialized = true;
        }
        else
        {
            try
            {
                // The init pump runs no module pumps, so a module's PumpEvents never precedes its Initialize.
                foreach (IModule module in modules)
                {
                    module.PumpEvents();
                }
            }
            catch (EngineInternalException exception) when (Latch(exception))
            {
                throw new UnreachableException();
            }
        }
        if (IsReady)
        {
            return;
        }
        try
        {
            starting = true;
            if (!StartModules())
            {
                return;
            }
        }
        catch (Exception exception) when (Latch(exception))
        {
            throw new UnreachableException();
        }
        finally
        {
            starting = false;
        }
        Log.Info(Ready);
        IsReady = true;
    }

    // Takes the modules' starts as far as they go now; true once all are done.
    private static bool StartModules()
    {
        while (startedCount < initOrder.Count)
        {
            if (initOrder[startedCount] is IModuleStart module)
            {
                // A start can be a game's whole load: not for a run that is ending, nor in the background, where the system may end the app for it.
                if (ExitQueued || IsSuspended || !module.Start())
                {
                    return false;
                }
            }
            startedCount += 1;
        }
        return true;
    }

    public static void Tick(double dt)
    {
        ThrowIfNotInitialized();
        ThrowIfLatched();
        if (!IsReady)
        {
            // Hosts pump and tick until Ready, so a pre-Ready Tick is a no-op rather than an error; tick 0 stays pinned to Ready.
            return;
        }
        try
        {
            foreach (IModule module in modules)
            {
                module.Tick(dt);
            }
            TickCount = Native.GlobalsTick(dt);
        }
        catch (EngineInternalException exception) when (Latch(exception))
        {
            throw new UnreachableException();
        }
    }

    public static void Render()
    {
        ThrowIfNotInitialized();
        ThrowIfLatched();
        if (!IsReady)
        {
            // Same gate as Tick.
            return;
        }
        try
        {
            // Boot-list order, like PumpEvents/Tick; see IModuleRender for why the hook is opt-in.
            foreach (IModule module in modules)
            {
                if (module is IModuleRender renderer)
                {
                    renderer.Render();
                }
            }
        }
        catch (EngineInternalException exception) when (Latch(exception))
        {
            throw new UnreachableException();
        }
    }

    // An exception filter that never matches: it observes the fault without catching it, so the exception propagates with its original stack.
    private static bool Latch(Exception exception)
    {
        latched ??= exception;
        return false;
    }

    // The refusal keeps the latching fault's attribution: only an internal fault is re-raised as internal, so a module init that failed for a caller or dependency reason isn't relabelled an engine bug.
    private static void ThrowIfLatched()
    {
        if (latched is EngineInternalException)
        {
            throw new EngineInternalException("the engine is latched by an earlier internal fault (the inner exception) and cannot continue; Shutdown and Initialize a fresh cycle", latched);
        }
        if (latched != null)
        {
            throw new InvalidOperationException("the engine is latched by an earlier failure (the inner exception) -- Shutdown and Initialize a fresh cycle", latched);
        }
    }

    /// <summary>The boot-listed module that is a T: its concrete type, a base type, or an interface it implements. For modules to find their peers from Initialize onward, so a module naming a peer here names it in its Dependencies too, which initializes the peer first. Throws when no module or more than one is a T, or when that module hasn't initialized yet.</summary>
    public static T Module<T>() where T : class
    {
        ThrowIfNotInitialized();
        IModule found = Resolve(typeof(T), null);
        // A module initialized late hands out a peer that isn't ready: refused here rather than misbehaving there.
        if (!initOrder.Contains(found))
        {
            throw new InvalidOperationException($"{found.GetType().Name} hasn't initialized yet; a module that looks it up lists {typeof(T).Name} in its Dependencies, and others look up after the engine is ready");
        }
        return (T)found;
    }

    // The one module assignable to `type`; `dependent` names the module asking, for the messages, or is null for a Module<T> lookup.
    private static IModule Resolve(Type type, IModule? dependent)
    {
        IModule? found = null;
        foreach (IModule module in modules)
        {
            if (!type.IsInstanceOfType(module))
            {
                continue;
            }
            if (found != null)
            {
                string asker = dependent == null ? "" : $" (needed by {dependent.GetType().Name})";
                throw new InvalidOperationException($"both {found.GetType().Name} and {module.GetType().Name} in the boot list are a {type.Name}{asker}, so which one is meant is ambiguous");
            }
            found = module;
        }
        if (found == null)
        {
            string asker = dependent == null ? "no module" : $"module {dependent.GetType().Name} depends on {type.Name}, but no module";
            throw new InvalidOperationException($"{asker} in the boot list is a {type.Name}");
        }
        return found;
    }

    // Stable topological order: repeatedly take the first listed module whose dependencies are initialized, so order is fully determined by declarations and boot-list order. Completed inits are recorded even if a later one fails, so Shutdown still unwinds them.
    private static void InitializeModules()
    {
        // Every dependency resolved to its module before anything initializes, so a missing or ambiguous one fails with nothing to unwind.
        Dictionary<IModule, IModule[]> peers = new Dictionary<IModule, IModule[]>(ReferenceEqualityComparer.Instance);
        foreach (IModule module in modules)
        {
            Type[] dependencies = module.Dependencies;
            IModule[] resolved = new IModule[dependencies.Length];
            for (int i = 0; i < dependencies.Length; i++)
            {
                resolved[i] = Resolve(dependencies[i], module);
            }
            peers[module] = resolved;
        }
        List<IModule> remaining = new List<IModule>(modules);
        HashSet<IModule> initialized = new HashSet<IModule>(ReferenceEqualityComparer.Instance);
        while (remaining.Count > 0)
        {
            int nextIndex = -1;
            for (int i = 0; i < remaining.Count; i++)
            {
                bool satisfied = true;
                foreach (IModule dependency in peers[remaining[i]])
                {
                    if (!initialized.Contains(dependency))
                    {
                        satisfied = false;
                        break;
                    }
                }
                if (satisfied)
                {
                    nextIndex = i;
                    break;
                }
            }
            if (nextIndex < 0)
            {
                throw new InvalidOperationException($"module dependency cycle: {DescribeCycle(remaining, peers)}");
            }
            IModule next = remaining[nextIndex];
            remaining.RemoveAt(nextIndex);
            next.Initialize();
            initOrder.Add(next);
            initialized.Add(next);
        }
    }

    // Walk dependency edges among the stuck modules until one repeats; every stuck module has a stuck dependency, so the walk can't escape.
    private static string DescribeCycle(List<IModule> remaining, Dictionary<IModule, IModule[]> peers)
    {
        HashSet<IModule> stuck = new HashSet<IModule>(remaining, ReferenceEqualityComparer.Instance);
        List<IModule> path = new List<IModule>();
        HashSet<IModule> visited = new HashSet<IModule>(ReferenceEqualityComparer.Instance);
        IModule current = remaining[0];
        while (visited.Add(current))
        {
            path.Add(current);
            foreach (IModule dependency in peers[current])
            {
                if (stuck.Contains(dependency))
                {
                    current = dependency;
                    break;
                }
            }
        }
        // Trim the lead-in so the message shows exactly the loop, closed by repeating its first node.
        int loopStart = path.IndexOf(current);
        path.RemoveRange(0, loopStart);
        path.Add(current);
        StringBuilder cycle = new StringBuilder();
        for (int i = 0; i < path.Count; i++)
        {
            if (i > 0)
            {
                cycle.Append(" -> ");
            }
            cycle.Append(path[i].GetType().Name);
        }
        return cycle.ToString();
    }

    // Decodes the wire format documented on the Rust LogSink trait. The producer is our own drain, so a malformed buffer is an engine bug, reported as one by explicit bounds checks. StackTraceHidden so a spliced managed stack starts at the caller.
    [StackTraceHidden]
    private sealed class SinkAdapter : ILogSink
    {
        private const uint FlagSpliceManaged = 1;
        private const uint FlagBackground = 2;

        // Per-drain cache: every record of one drain sees the same live stack, and the call id names the drain uniquely because CALL_TOKEN (ffi.rs) never resets within a process. ThreadStatic because concurrent demesnes invoke the sink from multiple threads.
        [ThreadStatic]
        private static ulong cachedCallId;
        [ThreadStatic]
        private static string? cachedManagedStack;

        // What this thread's delivery under way has thrown. A sink's own engine calls never deliver, so none can add to it or take it.
        private readonly ThreadLocal<List<Exception>> thrown = new ThreadLocal<List<Exception>>(() => new List<Exception>());

        private readonly Action<LogRecord> sink;

        public SinkAdapter(Action<LogRecord> sink)
        {
            this.sink = sink;
        }

        public bool Write(ReadOnlySpan<byte> record)
        {
            try
            {
                Deliver(record);
                return true;
            }
            catch (Exception exception)
            {
                thrown.Value!.Add(exception);
                return false;
            }
        }

        public void Finish()
        {
            List<Exception> all = thrown.Value!;
            thrown.Value = new List<Exception>();
            if (all.Count == 1)
            {
                ExceptionDispatchInfo.Throw(all[0]);
            }
            AggregateException aggregate = new AggregateException(all);
            // An internal fault keeps its type, which is what latches the engine.
            EngineInternalException? fault = all.OfType<EngineInternalException>().FirstOrDefault();
            throw fault == null ? aggregate : new EngineInternalException(fault.Message, aggregate);
        }

        private void Deliver(ReadOnlySpan<byte> record)
        {
            int cursor = 0;
            // Safe: the drain validates every level before serializing.
            LogLevel level = (LogLevel)MemoryMarshal.Read<int>(Take(record, ref cursor, 4));
            uint line = MemoryMarshal.Read<uint>(Take(record, ref cursor, 4));
            ulong tick = MemoryMarshal.Read<ulong>(Take(record, ref cursor, 8));
            ulong timeMicros = MemoryMarshal.Read<ulong>(Take(record, ref cursor, 8));
            ulong thread = MemoryMarshal.Read<ulong>(Take(record, ref cursor, 8));
            ulong callId = MemoryMarshal.Read<ulong>(Take(record, ref cursor, 8));
            uint flags = MemoryMarshal.Read<uint>(Take(record, ref cursor, 4));
            string category = ReadString(record, ref cursor);
            string file = ReadString(record, ref cursor);
            string trace = ReadString(record, ref cursor);
            string msg = ReadString(record, ref cursor);
            if (cursor != record.Length)
            {
                // A size disagreement can only be our own producer's bug; fail rather than decode past it.
                throw new EngineInternalException($"log record decoded {cursor} bytes but the wire carried {record.Length}: producer and consumer disagree on the record layout");
            }
            // The splice decision is Rust's; C# holds no policy. A capture with file info is worth its cost here: the path is level-gated and per-drain cached.
            string? managed = null;
            if ((flags & FlagSpliceManaged) != 0)
            {
                if (cachedCallId != callId || cachedManagedStack == null)
                {
                    cachedManagedStack = ManagedStackTrace.Capture();
                    cachedCallId = callId;
                    Engine.ManagedStackCaptures++;
                }
                managed = cachedManagedStack;
            }
            string? full;
            if (trace.Length != 0 && managed != null)
            {
                full = trace + "\n--- managed ---\n" + managed;
            }
            else if (trace.Length != 0)
            {
                full = trace;
            }
            else if (managed != null)
            {
                full = "--- managed ---\n" + managed;
            }
            else
            {
                full = null;
            }
            sink(new LogRecord(level, category, msg, file, (int)line, tick, timeMicros, thread, (flags & FlagBackground) != 0, full));
        }

        private static string ReadString(ReadOnlySpan<byte> record, ref int cursor)
        {
            uint length = MemoryMarshal.Read<uint>(Take(record, ref cursor, 4));
            return length == 0 ? "" : Encoding.UTF8.GetString(Take(record, ref cursor, length));
        }

        // Unsigned, so a string's declared length is checked before it is ever narrowed to int.
        private static ReadOnlySpan<byte> Take(ReadOnlySpan<byte> record, ref int cursor, uint length)
        {
            if (length > (uint)(record.Length - cursor))
            {
                throw new EngineInternalException($"log record field at offset {cursor} needs {length} bytes, overrunning the {record.Length}-byte record: producer and consumer disagree on the record layout");
            }
            ReadOnlySpan<byte> field = record.Slice(cursor, (int)length);
            cursor += (int)length;
            return field;
        }
    }

    private static void ThrowIfNotInitialized()
    {
        if (!initialized)
        {
            throw new InvalidOperationException("Engine is not initialized; call Engine.Initialize first");
        }
    }
}
