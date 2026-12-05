using System;
using System.Text;
using Buckminster;
using Buckminster.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class FfiTests
{
    // ICallbackDemo implementations that do arithmetic, throw, and reenter the FFI.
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

        // The runtime survived the contained panic.
        FfiCode addCode = NativeMethods.buckminster_add(1, 1, out int sum);
        Assert.That(addCode, Is.EqualTo(FfiCode.Ok));
        Assert.That(sum, Is.EqualTo(2));
    }

    [Test]
    public void ThrowOnError_MapsEachCodeToItsFaultKindAndKeepsTheStashAsInner()
    {
        (FfiCode Code, Type Expected)[] cases =
        {
            (FfiCode.Panic, typeof(EngineInternalException)),
            (FfiCode.Poisoned, typeof(EngineInternalException)),
            (FfiCode.External, typeof(EngineExternalException)),
            (FfiCode.InvalidArgument, typeof(InvalidOperationException)),
            (FfiCode.Validation, typeof(EngineValidationException)),
        };
        foreach ((FfiCode code, Type expected) in cases)
        {
            Exception stashed = new FormatException("stashed by a failing callback");
            CallbackExceptionStash.Stash(stashed);
            Exception thrown = Assert.Catch(() => FfiCall.ThrowOnError(code, "probe"))!;
            Assert.That(thrown, Is.TypeOf(expected), $"{code}");
            Assert.That(thrown.Message, Is.Not.Empty, $"{code}");
            Assert.That(thrown.InnerException, Is.SameAs(stashed), $"{code}");
            Assert.That(CallbackExceptionStash.Take(), Is.Null, $"{code}: the stash is taken on every failure");
        }
    }

    [Test]
    public void ThrowOnError_CallbackErrorRethrowsTheStashedExceptionItself()
    {
        Exception stashed = new FormatException("stashed by a failing callback");
        CallbackExceptionStash.Stash(stashed);
        Exception thrown = Assert.Catch(() => FfiCall.ThrowOnError(FfiCode.CallbackError, "probe"))!;
        Assert.That(thrown, Is.SameAs(stashed));
    }

    [Test]
    public void ThrowOnError_CallbackErrorWithNoStashIsInternal()
    {
        // The generated thunks always stash, so a nonzero callback return with nothing stashed is the engine's own bug.
        CallbackExceptionStash.Take();
        Assert.That(() => FfiCall.ThrowOnError(FfiCode.CallbackError, "probe"), Throws.TypeOf<EngineInternalException>());
    }

    [Test]
    public void ThrowOnError_AnUnknownCodeIsInternal()
    {
        CallbackExceptionStash.Take();
        Assert.That(() => FfiCall.ThrowOnError((FfiCode)99, "probe"), Throws.TypeOf<EngineInternalException>().With.Message.Contains("99"));
    }

    [Test]
    public void FaultExceptionsDeriveDirectlyFromException()
    {
        // Deriving from InvalidOperationException would let a caller-fault catch swallow engine and dependency faults.
        Assert.That(typeof(EngineInternalException).BaseType, Is.EqualTo(typeof(Exception)));
        Assert.That(typeof(EngineExternalException).BaseType, Is.EqualTo(typeof(Exception)));
    }

    [Test]
    public void PanicThroughItsWrapperIsInternal()
    {
        Assert.That(Native.TestPanic, Throws.TypeOf<EngineInternalException>().With.Message.Contains("deliberate panic"));
    }

    [Test]
    public void DemesneFaults_PanicAndPoisonAreInternal()
    {
        RidDemesne demesne = Native.DemesneCreate();
        Assert.That(() => Native.DemesneTestPanic(demesne), Throws.TypeOf<EngineInternalException>());
        Assert.That(NativeMethods.buckminster_demesne_test_panic(demesne.Raw), Is.EqualTo(FfiCode.Poisoned));
        Assert.That(() => Native.DemesneTestPanic(demesne), Throws.TypeOf<EngineInternalException>());
        Native.DemesneDestroy(demesne);
    }

    [Test]
    public void DemesneFaults_ExternalIsExternalAndLeavesTheDemesneUsable()
    {
        RidDemesne demesne = Native.DemesneCreate();
        Assert.That(() => Native.DemesneTestExternalFault(demesne), Throws.TypeOf<EngineExternalException>());
        // Not Poisoned: the same demesne still runs scoped bodies.
        Assert.That(() => Native.DemesneTestExternalFault(demesne), Throws.TypeOf<EngineExternalException>());
        Assert.That(NativeMethods.buckminster_demesne_test_panic(demesne.Raw), Is.EqualTo(FfiCode.Panic));
        Native.DemesneDestroy(demesne);
    }

    [Test]
    public void LastErrorClearsOnSuccess()
    {
        NativeMethods.buckminster_test_panic();
        Assert.That(NativeMethods.LastErrorMessage(), Is.Not.Null);
        NativeMethods.buckminster_add(1, 2, out _);
        Assert.That(NativeMethods.LastErrorMessage(), Is.Null);
    }

    [TestCase("before\0after")]
    [TestCase("")]
    public unsafe void LastErrorCrossesExactly(string message)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(message);
        fixed (byte* ptr = bytes)
        {
            Assert.That(NativeMethods.buckminster_test_fail_with(ptr, (nuint)bytes.Length), Is.EqualTo(FfiCode.InvalidArgument));
        }
        Assert.That(NativeMethods.LastErrorMessage(), Is.EqualTo(message));
    }

    [Test]
    public void LastErrorSurvivesReads()
    {
        // buckminster_last_error_message must not route through the guard (which clears on success), or the first read would destroy the error.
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
        // The thunk recovered this instance from the key table.
        Assert.That(demo.ObservedValue, Is.EqualTo(21));
        // The proxy dropped at export return and fired the release thunk, with no GC involved.
        Assert.That(() => CallbackTable.Get(vtable.Userdata), Throws.TypeOf<EngineInternalException>());
    }

    [Test]
    public void CallbackExceptionIsContained()
    {
        CallbackExceptionStash.Take();
        CallbackDemoVtable vtable = CallbackDemoThunks.Create(new DemoThrows());
        FfiCode code = NativeMethods.buckminster_test_callback_demo(in vtable, 5, out _);

        Assert.That(code, Is.EqualTo(FfiCode.CallbackError));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("CallbackDemo::invoke returned error code 1"));
        // The proxy's drop releases the registration on the failure path too.
        Assert.That(() => CallbackTable.Get(vtable.Userdata), Throws.TypeOf<EngineInternalException>());
    }

    [Test]
    public void NullVtableFunctionPointersAreRejectedBeforeRustFormsAReference()
    {
        // Fn-pointer fields are non-nullable in Rust, so a zeroed vtable must be rejected on the raw bytes, before forming the reference would already be UB.
        CallbackExceptionStash.Take();
        CallbackDemoVtable vtable = default;
        Assert.That(NativeMethods.buckminster_test_callback_demo(in vtable, 1, out _), Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("callback: invoke: null function pointer"));
        // Rejected before any callback could run, so nothing was stashed.
        Assert.That(CallbackExceptionStash.Take(), Is.Null);

        // The runtime survived the contained exception.
        FfiCode addCode = NativeMethods.buckminster_add(2, 2, out int sum);
        Assert.That(addCode, Is.EqualTo(FfiCode.Ok));
        Assert.That(sum, Is.EqualTo(4));
    }

    [Test]
    public void CallbackReentersFfi()
    {
        // Callbacks re-entering buckminster_* on the same thread are normal (PLAN.md), not an edge case. The pre-existing error checks that a nested success handles LAST_ERROR sanely.
        NativeMethods.buckminster_test_panic();
        CallbackDemoVtable vtable = CallbackDemoThunks.Create(new DemoReenters());
        int result = Native.TestCallbackDemo(in vtable, 5);

        Assert.That(result, Is.EqualTo(15));
        Assert.That(NativeMethods.LastErrorMessage(), Is.Null);
    }

    [Test]
    public void CallbackTableGetMissingThrows()
    {
        Assert.That(() => CallbackTable.Get(0), Throws.TypeOf<EngineInternalException>());
        Assert.That(() => CallbackTable.Get(ulong.MaxValue), Throws.TypeOf<EngineInternalException>());
    }

    [Test]
    public void CallbackTableUnregister()
    {
        ulong key = CallbackTable.Register(new object());
        CallbackTable.Unregister(key);
        Assert.That(() => CallbackTable.Get(key), Throws.TypeOf<EngineInternalException>());
        Assert.That(() => CallbackTable.Unregister(key), Throws.TypeOf<EngineInternalException>());
    }

    [Test]
    public void GeneratedBoolMarshalingRoundTrips()
    {
        // The bool-as-u8 paths have no production consumer yet.
        Assert.That(Native.TestBoolNegate(false), Is.True);
        Assert.That(Native.TestBoolNegate(true), Is.False);
    }

    [Test]
    public void GeneratedWrapperReturnsTheOutParamBesideASameNamedParam()
    {
        // The parameter and the return are both named `value` on the Rust side; the increment tells the out-param from the parameter.
        Assert.That(Native.TestValueIncrement(41), Is.EqualTo(42));
    }

    [Test]
    public void GeneratedEnumReturnRoundTrips()
    {
        // Every variant, so a defaulted out value can't pass.
        foreach (LogLevel level in Enum.GetValues<LogLevel>())
        {
            Assert.That(Native.TestLevelEcho(level), Is.EqualTo(level));
        }
    }

    [Test]
    public void GeneratedStructReturnRoundTrips()
    {
        // Same for struct-by-ref and struct-by-value; the enum fields also exercise raw-bytes validation before Rust forms a reference.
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
        // A valid nested payload round-trips; an undeclared discriminant two levels down is rejected on the raw bytes, naming the full field path.
        EventTestNested payload = new EventTestNested { Tag = 5, Inner = new TestInner { Level = LogLevel.Debug, Value = 11, Demesne = new RidDemesne(0x0123456789abcdefUL) } };
        EventTestNested echoed = Native.TestNestedEcho(payload);
        Assert.That(echoed.Tag, Is.EqualTo((byte)5));
        Assert.That(echoed.Inner.Level, Is.EqualTo(LogLevel.Debug));
        Assert.That(echoed.Inner.Value, Is.EqualTo((uint)11));
        // Any handle value crosses unvalidated; staleness is the owning allocator's check at use.
        Assert.That(echoed.Inner.Demesne, Is.EqualTo(new RidDemesne(0x0123456789abcdefUL)));

        payload.Inner.Level = (LogLevel)99;
        Assert.That(NativeMethods.buckminster_test_nested_echo(in payload, out _), Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("payload: inner: level: invalid LogLevel discriminant 99"));
    }

    [Test]
    public void FlagSetsValidateOnTheWayIntoRust()
    {
        // By value: every OR of the declared bits crosses, the empty set included.
        Assert.That(Native.TestFlagsEcho(TestBits.None), Is.EqualTo(TestBits.None));
        Assert.That(Native.TestFlagsEcho(TestBits.A | TestBits.B), Is.EqualTo(TestBits.A | TestBits.B));
        Assert.That(NativeMethods.buckminster_test_flags_echo((TestBits)0x10, out _), Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("bits").And.Contain("TestBits"));

        // As a field two levels down.
        EventTestNested payload = new EventTestNested { Tag = 1, Inner = new TestInner { Level = LogLevel.Info, Value = 2, Bits = TestBits.B } };
        Assert.That(Native.TestNestedEcho(payload).Inner.Bits, Is.EqualTo(TestBits.B));
        payload.Inner.Bits = TestBits.A | (TestBits)0x10;
        Assert.That(NativeMethods.buckminster_test_nested_echo(in payload, out _), Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("payload: inner: bits:").And.Contain("TestBits"));
    }

    [Test]
    public void NestedBoolFieldsValidateOnTheWayIntoRust()
    {
        // Both bool values round-trip two levels down; any other byte is rejected on the raw bytes, naming the full field path.
        EventTestNested payload = new EventTestNested { Tag = 1, Inner = new TestInner { Level = LogLevel.Info, Value = 2, Flag = true } };
        Assert.That(Native.TestNestedEcho(payload).Inner.Flag, Is.True);
        payload.Inner.Flag = false;
        Assert.That(Native.TestNestedEcho(payload).Inner.Flag, Is.False);

        payload.Inner.flagRaw = 2;
        Assert.That(NativeMethods.buckminster_test_nested_echo(in payload, out _), Is.EqualTo(FfiCode.InvalidArgument));
        Assert.That(NativeMethods.LastErrorMessage(), Does.Contain("payload: inner: flag:").And.Contain("bool").And.Contain("2"));
    }

    [Test]
    public void BoolPropertiesWriteOnlyZeroOrOne()
    {
        TestInner inner = new TestInner { Flag = true };
        Assert.That(inner.flagRaw, Is.EqualTo((byte)1));
        inner.Flag = false;
        Assert.That(inner.flagRaw, Is.EqualTo((byte)0));
    }

    [Test]
    public void FlagsEnumsMirrorAsFlagsWithAnEmptySetMember()
    {
        // The api-dump gate renders no attributes, so only this check holds the emitter's [Flags] line.
        Assert.That(typeof(TestBits).IsDefined(typeof(FlagsAttribute), false), Is.True);
        Assert.That((uint)TestBits.None, Is.EqualTo(0u));
        Assert.That(Enum.GetUnderlyingType(typeof(TestBits)), Is.EqualTo(typeof(uint)));
    }
}
