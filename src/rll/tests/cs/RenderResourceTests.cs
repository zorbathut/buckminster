using System;
using Buckminster;
using Buckminster.Ffi;
using Buckminster.Rll.Ffi;
using NUnit.Framework;
using RllNative = Buckminster.Rll.Ffi.Native;

namespace Buckminster.Tests;

// The v0 resource surface through the generated bindings: texture create, clear pass, submit, readback -- the exact cycle the golden tests (M6 item 3) wrap in image-compare infrastructure -- plus the fail-soft null-handle convention's C#-visible shape.
[TestFixture]
public class RenderResourceTests
{
    private static RidDemesne PumpToReady(Demesne demesne)
    {
        RllNative.RenderInitStart(demesne.Handle);
        int pumps = 0;
        while (true)
        {
            (bool ready, bool failed) = RllNative.RenderPump(demesne.Handle);
            Assert.That(failed, Is.False, "render init failed while preparing a test demesne");
            if (ready)
            {
                return demesne.Handle;
            }
            pumps += 1;
            Assert.That(pumps, Is.LessThan(1000), "render init never became ready");
        }
    }

    [Test]
    public void ClearReadbackRoundTripsThroughTheGeneratedBindings()
    {
        using Demesne demesne = new Demesne();
        RidDemesne handle = PumpToReady(demesne);
        RidTexture texture = RllNative.RenderTextureCreate(handle, 8, 8);
        Assert.That(texture.Raw, Is.Not.Zero);
        RidEncoder encoder = RllNative.RenderEncoderCreate(handle);
        Assert.That(encoder.Raw, Is.Not.Zero);
        RllNative.RenderEncoderClearPass(handle, encoder, texture, 0.0, 1.0, 0.5, 1.0);
        RllNative.RenderEncoderSubmit(handle, encoder);
        byte[] pixels = new byte[8 * 8 * 4];
        RllNative.RenderTextureReadRgba8(handle, texture, pixels);
        // Unorm rounding latitude on the 0.5 channel only; 0 and 1 convert exactly.
        Assert.That(pixels[0], Is.EqualTo(0), "red");
        Assert.That(pixels[1], Is.EqualTo(255), "green");
        Assert.That(pixels[2], Is.InRange(127, 129), "blue");
        Assert.That(pixels[3], Is.EqualTo(255), "alpha");
    }

    [Test]
    public void TextureCreateWithoutDeviceFailsSoftThenTheCascadeIsLoud()
    {
        using Demesne demesne = new Demesne();
        // No render init: the create fail-softs to the null handle (the reason is logged, though delivery needs a configured pipeline and these tests run engine-less); feeding that handle onward is the lifecycle-bug branch and throws.
        RidTexture texture = RllNative.RenderTextureCreate(demesne.Handle, 4, 4);
        Assert.That(texture.Raw, Is.Zero);
        Assert.Throws<InvalidOperationException>(() => RllNative.RenderTextureDestroy(demesne.Handle, texture));
    }
}
