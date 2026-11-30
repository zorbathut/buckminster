using System;
using System.Collections.Generic;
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
        using EngineScope scope = new EngineScope();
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
        using EngineScope scope = new EngineScope();
        scope.Expect(LogLevel.Error, record => record.Category == "buckminster_rll::resource");
        using Demesne demesne = new Demesne();
        // No render init: create returns the null handle, and feeding it onward throws.
        RidTexture texture = RllNative.RenderTextureCreate(demesne.Handle, 4, 4);
        Assert.That(texture.Raw, Is.Zero);
        Assert.Throws<InvalidOperationException>(() => RllNative.RenderTextureDestroy(demesne.Handle, texture));
    }

    // The one deliberately engine-less RLL test: engine-less consumers are a supported mode (resource.rs's error convention), and resource calls must fail soft without an engine exactly as under one. A process that has run an engine keeps the Rust logger installed, so the record buffers instead of vanishing; the leading cycle makes that true whatever ran before, and a raw sink drains it, since a checked scope rejects residue.
    [Test]
    public void TextureCreate_EngineLess_FailsSoftAndBuffersItsRecord()
    {
        new EngineScope().Dispose();
        using (Demesne demesne = new Demesne())
        {
            Assert.That(RllNative.RenderTextureCreate(demesne.Handle, 4, 4).Raw, Is.Zero);
        }
        List<LogRecord> drained = new List<LogRecord>();
        EngineScope.CreateSinkRaw(drained.Add).Dispose();
        Assert.That(drained.ConvertAll(record => (record.Level, record.Category)), Is.EqualTo(new[] { (LogLevel.Error, "buckminster_rll::resource") }));
    }
}
