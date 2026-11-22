using System;
using Buckminster;
using Buckminster.Ffi;
using Buckminster.Rll.Ffi;
using NUnit.Framework;
using RllNative = Buckminster.Rll.Ffi.Native;

namespace Buckminster.Tests;

// The v0 resource surface through the generated bindings, plus the null-handle convention's C#-visible shape.
[TestFixture]
public class RenderResourceTests
{
    private static RidDemesne PumpToReady(Demesne demesne)
    {
        RllNative.RenderInitStart(demesne.Handle);
        int pumps = 0;
        while (true)
        {
            RenderInitStatus status = RllNative.RenderPump(demesne.Handle);
            Assert.That(status, Is.Not.EqualTo(RenderInitStatus.Failed), "render init failed while preparing a test demesne");
            if (status == RenderInitStatus.Ready)
            {
                return demesne.Handle;
            }
            pumps += 1;
            Assert.That(pumps, Is.LessThan(1000), "render init never became ready");
        }
    }

    [Test]
    public void ClearMatchesTheCommittedGolden()
    {
        using Demesne demesne = new Demesne();
        RidDemesne handle = PumpToReady(demesne);
        // 6 wide keeps bytesPerRow off the 256-aligned stride, covering the readback repack.
        RidTexture texture = RllNative.RenderTextureCreate(handle, 6, 4);
        Assert.That(texture.Raw, Is.Not.Zero);
        RidEncoder encoder = RllNative.RenderEncoderCreate(handle);
        Assert.That(encoder.Raw, Is.Not.Zero);
        RllNative.RenderEncoderClearPass(handle, encoder, texture, 0.0, 1.0, 0.5, 1.0);
        RllNative.RenderEncoderSubmit(handle, encoder);
        byte[] pixels = new byte[6 * 4 * 4];
        RllNative.RenderTextureReadRgba8(handle, texture, pixels);
        // Teardown release is a backstop that prints a leak report, not the contract.
        RllNative.RenderTextureDestroy(handle, texture);
        // 0.5 (127.5) legitimately rounds either way per driver; 0 and 1 convert exactly.
        Golden.Check("clear-color", pixels, 6, 4, tolerance: 1);
    }

    [Test]
    public void TextureCreateWithoutDeviceFailsSoftThenTheCascadeIsLoud()
    {
        using Demesne demesne = new Demesne();
        // No render init: create returns the null handle (the log record is dropped engine-less), and feeding it onward throws.
        RidTexture texture = RllNative.RenderTextureCreate(demesne.Handle, 4, 4);
        Assert.That(texture.Raw, Is.Zero);
        Assert.Throws<InvalidOperationException>(() => RllNative.RenderTextureDestroy(demesne.Handle, texture));
    }
}
