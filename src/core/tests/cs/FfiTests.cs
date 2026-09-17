using System;
using System.Collections.Generic;
using Buckminster;
using Buckminster.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class FfiTests
{
    // The trait-machinery demonstrators: ICallbackDemo implementations that do arithmetic, throw, and reenter the FFI; the generated CallbackDemoThunks carry them across.
    private sealed class DemoDouble : ICallbackDemo
    {
        public int ObservedValue;

        public int Invoke(int value)
        {
            ObservedValue = value;
            return value * 2;
        }
    }

    private sealed class DemoThrows : ICallbackDemo
    {
        public int Invoke(int value)
        {
            throw new InvalidOperationException("deliberate exception for FFI containment testing");
        }
    }

    private sealed class DemoReenters : ICallbackDemo
    {
        public int Invoke(int value)
        {
            return Native.Add(value, 10);
        }
    }

    [Test]
    public void AddReturnsSum()
    {
        FfiCode code = NativeMethods.buckminster_add(2, 3, out int sum);
        Assert.That(code, Is.EqualTo(FfiCode.Ok));
        Assert.That(sum, Is.EqualTo(5));
        Assert.That(NativeMethods.LastErrorMessage(), Is.Null);
    }

    [Test]
    public void AddOverflowReturnsError()
    {
        FfiCode code = NativeMethods.buckminster_add(int.MaxValue, 1, out _);
        Assert.That(code, Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("overflow"));
    }

    [Test]
    public void PanicIsContained()
    {
        FfiCode code = NativeMethods.buckminster_test_panic();
        Assert.That(code, Is.EqualTo(FfiCode.Panic));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("deliberate panic"));

        // The runtime survived the contained panic: a subsequent call works normally.
        FfiCode addCode = NativeMethods.buckminster_add(1, 1, out int sum);
        Assert.That(addCode, Is.EqualTo(FfiCode.Ok));
        Assert.That(sum, Is.EqualTo(2));
    }

    [Test]
    public void LastErrorClearsOnSuccess()
    {
        NativeMethods.buckminster_test_panic();
        Assert.That(NativeMethods.LastErrorMessage(), Is.Not.Null);
        NativeMethods.buckminster_add(1, 2, out _);
        Assert.That(NativeMethods.LastErrorMessage(), Is.Null);
    }

    [Test]
    public void LastErrorSurvivesReads()
    {
        // Pins the non-destructive-read carve-out: buckminster_last_error_message must not route through the guard (which clears on success) or the first read would destroy the error.
        NativeMethods.buckminster_test_panic();
        string? first = NativeMethods.LastErrorMessage();
        string? second = NativeMethods.LastErrorMessage();
        Assert.That(first, Is.Not.Null);
        Assert.That(second, Is.EqualTo(first));
    }

    [Test]
    public void CallbackRoundTripAndRelease()
    {
        DemoDouble demo = new DemoDouble();
        CallbackDemoVtable vtable = CallbackDemoThunks.Create(demo);
        int result = Native.TestCallbackDemo(in vtable, 21);

        Assert.That(result, Is.EqualTo(42));
        // The key-table-recovery proof: the instance registered up here observed the value inside the thunk.
        Assert.That(demo.ObservedValue, Is.EqualTo(21));
        // The Rust proxy dropped at export return, firing the release thunk: the registration is gone deterministically, no GC involved.
        Assert.That(() => CallbackTable.Get(vtable.Userdata), Throws.TypeOf<KeyNotFoundException>());
    }

    [Test]
    public void CallbackExceptionIsContained()
    {
        CallbackExceptionStash.Take();
        CallbackDemoVtable vtable = CallbackDemoThunks.Create(new DemoThrows());
        FfiCode code = NativeMethods.buckminster_test_callback_demo(in vtable, 5, out _);

        Assert.That(code, Is.EqualTo(FfiCode.CallbackError));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("CallbackDemo::invoke returned error code 1"));
    }

    [Test]
    public void NullVtableFunctionPointersAreRejectedBeforeRustFormsAReference()
    {
        // A vtable's fn-pointer fields are non-nullable on the Rust side, so a zeroed vtable is rejected by the generated raw-bytes validation naming the field -- before Rust forms the reference that would already be UB.
        CallbackDemoVtable vtable = default;
        Assert.That(NativeMethods.buckminster_test_callback_demo(in vtable, 1, out _), Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("callback: invoke: null function pointer"));
        Exception? caught = CallbackExceptionStash.Take();
        Assert.That(caught, Is.InstanceOf<InvalidOperationException>());
        // Take-semantics: consuming the stash empties it, so a stale exception can't be misattributed later.
        Assert.That(CallbackExceptionStash.Take(), Is.Null);
        // Release fires on the ERROR return path too: the proxy dropped during Err propagation.
        Assert.That(() => CallbackTable.Get(vtable.Userdata), Throws.TypeOf<KeyNotFoundException>());

        // The runtime survived the contained exception: a subsequent call works normally.
        FfiCode addCode = NativeMethods.buckminster_add(2, 2, out int sum);
        Assert.That(addCode, Is.EqualTo(FfiCode.Ok));
        Assert.That(sum, Is.EqualTo(4));
    }

    [Test]
    public void CallbackReentersFfi()
    {
        // Pins guard nesting: a callback calling back into buckminster_* on the same thread is the normal future state (PLAN.md: callbacks used freely), not an edge case. The pre-existing error proves nested success handles LAST_ERROR sanely.
        NativeMethods.buckminster_test_panic();
        CallbackDemoVtable vtable = CallbackDemoThunks.Create(new DemoReenters());
        int result = Native.TestCallbackDemo(in vtable, 5);

        Assert.That(result, Is.EqualTo(15));
        Assert.That(NativeMethods.LastErrorMessage(), Is.Null);
    }

    [Test]
    public void CallbackTableGetMissingThrows()
    {
        Assert.That(() => CallbackTable.Get(0), Throws.TypeOf<KeyNotFoundException>());
        Assert.That(() => CallbackTable.Get(ulong.MaxValue), Throws.TypeOf<KeyNotFoundException>());
    }

    [Test]
    public void CallbackTableUnregister()
    {
        ulong key = CallbackTable.Register(new object());
        CallbackTable.Unregister(key);
        Assert.That(() => CallbackTable.Get(key), Throws.TypeOf<KeyNotFoundException>());
        Assert.That(() => CallbackTable.Unregister(key), Throws.TypeOf<KeyNotFoundException>());
    }

    [Test]
    public void GeneratedBoolMarshalingRoundTrips()
    {
        // The emitter's bool-as-u8 paths (param and return, both wrapper conversions) have no production consumer yet; this pins them against the permanent Rust probe on every target.
        Assert.That(Native.TestBoolNegate(false), Is.True);
        Assert.That(Native.TestBoolNegate(true), Is.False);
    }

    [Test]
    public void GeneratedStructReturnRoundTrips()
    {
        // Same for the struct-by-ref parameter and struct-by-value return paths -- and, since the thresholds are enum fields, for the generated raw-bytes validation on the way in: an undeclared discriminant is InvalidArgument naming the field, before Rust ever forms a reference.
        EngineConfig config = new EngineConfig { LogLevelMax = LogLevelFilter.Info, LogBufferCapacity = 64, LogStderrLevelMax = LogLevelFilter.Error };
        EngineConfig echoed = Native.TestConfigEcho(config);
        Assert.That(echoed.LogLevelMax, Is.EqualTo(LogLevelFilter.Info));
        Assert.That(echoed.LogBufferCapacity, Is.EqualTo((uint)64));
        Assert.That(echoed.LogStderrLevelMax, Is.EqualTo(LogLevelFilter.Error));

        config.LogLevelMax = (LogLevelFilter)9;
        Assert.That(NativeMethods.buckminster_test_config_echo(in config, out _), Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("config: log_level_max: invalid LogLevelFilter discriminant 9"));
    }

    [Test]
    public void NestedEnumFieldsValidateOnTheWayIntoRust()
    {
        // The permanent nested probe: a valid payload round-trips through the generated struct-by-ref path, and an undeclared discriminant two levels down is InvalidArgument naming the full field path -- checked on the raw bytes before Rust forms a reference.
        EventTestNested payload = new EventTestNested { Tag = 5, Inner = new TestInner { Level = LogLevel.Debug, Value = 11 } };
        EventTestNested echoed = Native.TestNestedEcho(payload);
        Assert.That(echoed.Tag, Is.EqualTo((byte)5));
        Assert.That(echoed.Inner.Level, Is.EqualTo(LogLevel.Debug));
        Assert.That(echoed.Inner.Value, Is.EqualTo((uint)11));

        payload.Inner.Level = (LogLevel)99;
        Assert.That(NativeMethods.buckminster_test_nested_echo(in payload, out _), Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("payload: inner: level: invalid LogLevel discriminant 99"));
    }

    [Test]
    public void FlagSetsValidateOnTheWayIntoRust()
    {
        // By value: every OR of the declared bits crosses, the empty set included; an undeclared bit is InvalidArgument naming the vocabulary.
        Assert.That(Native.TestFlagsEcho(TestBits.None), Is.EqualTo(0u));
        Assert.That(Native.TestFlagsEcho(TestBits.A | TestBits.B), Is.EqualTo(3u));
        Assert.That(NativeMethods.buckminster_test_flags_echo((TestBits)0x10, out _), Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("bits").And.Contain("TestBits"));

        // As a field two levels down: round-trips when declared, rejected with the full path on the raw bytes when not.
        EventTestNested payload = new EventTestNested { Tag = 1, Inner = new TestInner { Level = LogLevel.Info, Value = 2, Bits = TestBits.B } };
        Assert.That(Native.TestNestedEcho(payload).Inner.Bits, Is.EqualTo(TestBits.B));
        payload.Inner.Bits = TestBits.A | (TestBits)0x10;
        Assert.That(NativeMethods.buckminster_test_nested_echo(in payload, out _), Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("payload: inner: bits:").And.Contain("TestBits"));
    }

    [Test]
    public void FlagsEnumsMirrorAsFlagsWithAnEmptySetMember()
    {
        // The api-dump gate renders no attributes, so this reflection check is the only thing holding the emitter's [Flags] line.
        Assert.That(typeof(TestBits).IsDefined(typeof(FlagsAttribute), false), Is.True);
        Assert.That((uint)TestBits.None, Is.EqualTo(0u));
        Assert.That(Enum.GetUnderlyingType(typeof(TestBits)), Is.EqualTo(typeof(uint)));
    }
}
