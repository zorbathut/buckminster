using System;
using System.Collections.Generic;
using System.Text;
using Buckminster;
using Buckminster.Ffi;
using Buckminster.Input;
using Buckminster.Input.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// KeyCode is generated from the Rust enum but still checked exhaustively against the Rust name table (every member, both directions, plus counts): a generator fault transposing two of ~195 entries would produce wrong-key events a spot-check would miss. Runs on every cell: the probe exports ride the wasm archive via the wasm-root link list.
[TestFixture]
public class PlatformInteropTests
{
    [Test]
    public unsafe void KeyCodeMirrorsTheRustEnumExhaustively()
    {
        Assert.That(Buckminster.Input.Ffi.NativeMethods.buckminster_test_keycode_count(out uint rustCount), Is.EqualTo(FfiCode.Ok));
        KeyCode[] values = Enum.GetValues<KeyCode>();
        Assert.That((uint)values.Length, Is.EqualTo(rustCount), "member counts must match both ways -- an extra or missing entry on either side fails here");
        HashSet<uint> seenValues = new HashSet<uint>();
        byte* buf = stackalloc byte[64];
        foreach (KeyCode code in values)
        {
            Assert.That(seenValues.Add((uint)code), Is.True, $"duplicate numeric value {(uint)code} in the C# enum");
            Assert.That(Buckminster.Input.Ffi.NativeMethods.buckminster_test_keycode_name((uint)code, buf, 64, out nuint length), Is.EqualTo(FfiCode.Ok), $"Rust has no keycode with value {(uint)code} ({code})");
            string rustName = Encoding.UTF8.GetString(buf, checked((int)length));
            Assert.That(code.ToString(), Is.EqualTo(rustName), $"value {(uint)code}: C# name {code} vs Rust name {rustName}");
        }
        // A value beyond the enum must be loudly absent.
        byte* probe = stackalloc byte[64];
        Assert.That(Buckminster.Input.Ffi.NativeMethods.buckminster_test_keycode_name(rustCount, probe, 64, out _), Is.EqualTo(FfiCode.InvalidArgument));
    }
}
