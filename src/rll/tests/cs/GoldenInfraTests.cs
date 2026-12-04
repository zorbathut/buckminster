using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using NUnit.Framework;

namespace Buckminster.Tests;

// Coverage for the PNG codec and Golden's branches, against scratch directories.
[TestFixture]
public class GoldenInfraTests
{
    // GUID-unique: the per-module test runners are concurrent processes (see EngineScope). The dump dir is not pre-created because CheckCore owns creating it.
    private sealed class Scratch : IDisposable
    {
        public string GoldensDir { get; }
        public string DumpDir { get; }
        private readonly string root;

        public Scratch()
        {
            root = Path.Combine(Path.GetTempPath(), "buckminster-golden-test-" + Guid.NewGuid().ToString("N"));
            GoldensDir = Path.Combine(root, "goldens");
            DumpDir = Path.Combine(root, "golden-failures");
            Directory.CreateDirectory(GoldensDir);
        }

        public void Dispose()
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static byte[] Pattern(int width, int height)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int i = 0; i < rgba.Length; i++)
        {
            rgba[i] = (byte)(i * 31 + 7);
        }
        return rgba;
    }

    [Test]
    public void PngRoundTripPreservesPixels()
    {
        byte[] rgba = Pattern(7, 3);
        byte[] file = Png.Encode(rgba, 7, 3);
        (byte[] decoded, int width, int height) = Png.Decode(file);
        // Not file-byte equality: ZLibStream's output may change across runtime versions.
        Assert.That(width, Is.EqualTo(7));
        Assert.That(height, Is.EqualTo(3));
        Assert.That(decoded, Is.EqualTo(rgba));
    }

    [Test]
    public void PngDecodeRejectsFilteredRows()
    {
        // A valid 2x2 PNG using filter Sub, which our encoder never writes, so the strict decoder must refuse it.
        using MemoryStream file = new MemoryStream();
        file.Write(Png.Signature, 0, Png.Signature.Length);
        byte[] header = new byte[13];
        header[3] = 2;
        header[7] = 2;
        header[8] = 8;
        header[9] = 6;
        Png.WriteChunk(file, "IHDR", header);
        byte[] scanlines = new byte[(2 * 4 + 1) * 2];
        scanlines[0] = 1;
        scanlines[9] = 1;
        using MemoryStream compressed = new MemoryStream();
        using (ZLibStream deflate = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(scanlines, 0, scanlines.Length);
        }
        Png.WriteChunk(file, "IDAT", compressed.ToArray());
        Png.WriteChunk(file, "IEND", Array.Empty<byte>());
        InvalidDataException error = Assert.Throws<InvalidDataException>(() => Png.Decode(file.ToArray()))!;
        Assert.That(error.Message, Does.Contain("filter"));
    }

    [Test]
    public void PngDecodeRejectsForeignFlavors()
    {
        // The likeliest real accident: an external tool re-saving a reference as 8-bit RGB (color type 2).
        using MemoryStream file = new MemoryStream();
        file.Write(Png.Signature, 0, Png.Signature.Length);
        byte[] header = new byte[13];
        header[3] = 1;
        header[7] = 1;
        header[8] = 8;
        header[9] = 2;
        Png.WriteChunk(file, "IHDR", header);
        InvalidDataException error = Assert.Throws<InvalidDataException>(() => Png.Decode(file.ToArray()))!;
        Assert.That(error.Message, Does.Contain("RGBA"));
    }

    [Test]
    public void PngDecodeRejectsCorruptionLoudly()
    {
        byte[] file = Png.Encode(Pattern(2, 2), 2, 2);
        byte[] flipped = (byte[])file.Clone();
        // Byte 16 sits inside the IHDR chunk data, so the chunk's CRC no longer matches.
        flipped[16] ^= 0xFF;
        InvalidDataException crcError = Assert.Throws<InvalidDataException>(() => Png.Decode(flipped))!;
        Assert.That(crcError.Message, Does.Contain("CRC"));
        byte[] truncated = file.Take(file.Length - 5).ToArray();
        InvalidDataException truncationError = Assert.Throws<InvalidDataException>(() => Png.Decode(truncated))!;
        Assert.That(truncationError.Message, Does.Contain("truncated"));
    }

    [Test]
    public void CheckCorePassesIdenticalPixelsAndDiffsAtTolerance()
    {
        using Scratch scratch = new Scratch();
        byte[] reference = Pattern(4, 4);
        File.WriteAllBytes(Path.Combine(scratch.GoldensDir, "pat.png"), Png.Encode(reference, 4, 4));
        Assert.That(Golden.CheckCore(scratch.GoldensDir, scratch.DumpDir, "pat", reference, 4, 4, tolerance: 0), Is.Null);
        byte[] nudged = (byte[])reference.Clone();
        nudged[5] = (byte)(nudged[5] + 2);
        Assert.That(Golden.CheckCore(scratch.GoldensDir, scratch.DumpDir, "pat", nudged, 4, 4, tolerance: 2), Is.Null, "a diff exactly at tolerance must pass");
        Assert.That(Golden.CheckCore(scratch.GoldensDir, scratch.DumpDir, "pat", nudged, 4, 4, tolerance: 1), Is.Not.Null, "a diff beyond tolerance must fail");
    }

    [Test]
    public void CheckCoreFailureReportsTheDamageAndDumpsActualPlusDiffMask()
    {
        using Scratch scratch = new Scratch();
        byte[] reference = Pattern(4, 4);
        string referencePath = Path.Combine(scratch.GoldensDir, "pat.png");
        File.WriteAllBytes(referencePath, Png.Encode(reference, 4, 4));
        byte[] nudged = (byte[])reference.Clone();
        // Pixel (1,0) is bytes 4..7; push its green channel 10 steps.
        nudged[5] = (byte)(nudged[5] + 10);
        string? failure = Golden.CheckCore(scratch.GoldensDir, scratch.DumpDir, "pat", nudged, 4, 4, tolerance: 0);
        Assert.That(failure, Is.Not.Null);
        Assert.That(failure, Does.Contain("1 of 16"));
        Assert.That(failure, Does.Contain("(1, 0)"));
        Assert.That(failure, Does.Contain(referencePath));
        string actualPath = Path.Combine(scratch.DumpDir, "pat.actual.png");
        string diffPath = Path.Combine(scratch.DumpDir, "pat.diff.png");
        Assert.That(failure, Does.Contain(actualPath));
        Assert.That(failure, Does.Contain(diffPath));
        (byte[] actual, _, _) = Png.Decode(File.ReadAllBytes(actualPath));
        Assert.That(actual, Is.EqualTo(nudged));
        (byte[] mask, _, _) = Png.Decode(File.ReadAllBytes(diffPath));
        for (int pixel = 0; pixel < 16; pixel++)
        {
            byte expected = pixel == 1 ? (byte)255 : (byte)0;
            Assert.That(mask[pixel * 4 + 0], Is.EqualTo(expected), $"mask red at pixel {pixel}");
            Assert.That(mask[pixel * 4 + 3], Is.EqualTo(255), $"mask alpha at pixel {pixel}");
        }
    }

    [Test]
    public void CheckCoreAllowsUpToTheGivenOutliers()
    {
        using Scratch scratch = new Scratch();
        byte[] reference = Pattern(4, 4);
        File.WriteAllBytes(Path.Combine(scratch.GoldensDir, "pat.png"), Png.Encode(reference, 4, 4));
        byte[] twoOff = (byte[])reference.Clone();
        twoOff[0] = (byte)(twoOff[0] + 50);
        twoOff[20] = (byte)(twoOff[20] + 50);
        Assert.That(Golden.CheckCore(scratch.GoldensDir, scratch.DumpDir, "pat", twoOff, 4, 4, tolerance: 0, outliersAllowed: 2), Is.Null, "as many outliers as allowed must pass");
        Assert.That(Golden.CheckCore(scratch.GoldensDir, scratch.DumpDir, "pat", twoOff, 4, 4, tolerance: 0, outliersAllowed: 1), Is.Not.Null, "one more than allowed must fail");
    }

    [Test]
    public void CheckCoreSizeMismatchFailsAndDumpsTheActual()
    {
        using Scratch scratch = new Scratch();
        File.WriteAllBytes(Path.Combine(scratch.GoldensDir, "pat.png"), Png.Encode(Pattern(4, 4), 4, 4));
        string? failure = Golden.CheckCore(scratch.GoldensDir, scratch.DumpDir, "pat", Pattern(2, 2), 2, 2, tolerance: 0);
        Assert.That(failure, Is.Not.Null);
        Assert.That(failure, Does.Contain("4x4"));
        Assert.That(failure, Does.Contain("2x2"));
        Assert.That(File.Exists(Path.Combine(scratch.DumpDir, "pat.actual.png")), Is.True);
    }

    [Test]
    public void CheckCoreMissingReferenceNamesTheBlessWorkflowAndDumpsTheActual()
    {
        using Scratch scratch = new Scratch();
        string? failure = Golden.CheckCore(scratch.GoldensDir, scratch.DumpDir, "absent", Pattern(2, 2), 2, 2, tolerance: 0);
        Assert.That(failure, Is.Not.Null);
        Assert.That(failure, Does.Contain(Golden.UpdateEnvVar));
        Assert.That(File.Exists(Path.Combine(scratch.DumpDir, "absent.actual.png")), Is.True);
    }

    [Test]
    public void CheckCoreCorruptReferenceNamesTheBlessWorkflow()
    {
        using Scratch scratch = new Scratch();
        File.WriteAllBytes(Path.Combine(scratch.GoldensDir, "pat.png"), new byte[] { 1, 2, 3 });
        string? failure = Golden.CheckCore(scratch.GoldensDir, scratch.DumpDir, "pat", Pattern(2, 2), 2, 2, tolerance: 0);
        Assert.That(failure, Is.Not.Null);
        Assert.That(failure, Does.Contain(Golden.UpdateEnvVar));
        Assert.That(File.Exists(Path.Combine(scratch.DumpDir, "pat.actual.png")), Is.True);
    }

    [Test]
    public void CheckCoreCleansStaleDumpsOnTheNextRun()
    {
        using Scratch scratch = new Scratch();
        byte[] reference = Pattern(4, 4);
        File.WriteAllBytes(Path.Combine(scratch.GoldensDir, "pat.png"), Png.Encode(reference, 4, 4));
        byte[] nudged = (byte[])reference.Clone();
        nudged[0] = (byte)(nudged[0] + 5);
        Assert.That(Golden.CheckCore(scratch.GoldensDir, scratch.DumpDir, "pat", nudged, 4, 4, tolerance: 0), Is.Not.Null);
        Assert.That(File.Exists(Path.Combine(scratch.DumpDir, "pat.actual.png")), Is.True);
        Assert.That(Golden.CheckCore(scratch.GoldensDir, scratch.DumpDir, "pat", reference, 4, 4, tolerance: 0), Is.Null);
        Assert.That(File.Exists(Path.Combine(scratch.DumpDir, "pat.actual.png")), Is.False, "a passing run must not leave stale failure dumps behind");
        Assert.That(File.Exists(Path.Combine(scratch.DumpDir, "pat.diff.png")), Is.False);
    }

    [Test]
    public void CheckRoutesTheEnvVarToBlessAndFailsTheTest()
    {
        if (OperatingSystem.IsBrowser())
        {
            Assert.Ignore("bless writes the source tree, which a wasm host doesn't have");
        }
        // With the variable set, Check must write the reference and fail; with "0" it must compare. The bless leg writes into the real src/rll/tests/goldens/, so the name is GUID-unique and removed in finally.
        string name = "routing-pin-" + Guid.NewGuid().ToString("N");
        string referencePath = Path.GetFullPath(Path.Combine(Golden.RepoRoot(), Path.GetDirectoryName(ThisFilePath())!, "..", "goldens", name + ".png"));
        string dumpedActualPath = Path.Combine(AppContext.BaseDirectory, "golden-failures", name + ".actual.png");
        string? saved = Environment.GetEnvironmentVariable(Golden.UpdateEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(Golden.UpdateEnvVar, "1");
            AssertionException blessed = Assert.Throws<AssertionException>(() => Golden.Check(name, new byte[4], 1, 1, tolerance: 0))!;
            Assert.That(blessed.Message, Does.Contain("reference written"));
            Assert.That(File.Exists(referencePath), Is.True);
            File.Delete(referencePath);
            Environment.SetEnvironmentVariable(Golden.UpdateEnvVar, "0");
            AssertionException compared = Assert.Throws<AssertionException>(() => Golden.Check(name, new byte[4], 1, 1, tolerance: 0))!;
            Assert.That(compared.Message, Does.Contain("no reference"), "\"=0\" must mean off: compare (and here fail on the missing reference), never overwrite the reference");
            Assert.That(File.Exists(referencePath), Is.False);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Golden.UpdateEnvVar, saved);
            File.Delete(referencePath);
            File.Delete(dumpedActualPath);
        }
    }

    // The two halves of the embedding agree: the name Golden derives from a test file's compile-time path is the LogicalName src/Goldens.props gave the file.
    [Test]
    public void ResourceNameFindsTheEmbeddedReferences()
    {
        string goldensRelative = Path.Combine(Path.GetDirectoryName(ThisFilePath())!, "..", "goldens");
        string[] embedded = typeof(GoldenInfraTests).Assembly.GetManifestResourceNames();
        Assert.That(embedded, Does.Contain(Golden.ResourceName(goldensRelative, "triangle")));
        Assert.That(embedded, Does.Contain(Golden.ResourceName(goldensRelative, "clear-color")));
    }

    private static string ThisFilePath([CallerFilePath] string path = "")
    {
        return path;
    }

    [Test]
    public void BlessWritesTheReferenceAndStillFails()
    {
        using Scratch scratch = new Scratch();
        // Bless must replace a wrong existing reference, not just create missing ones.
        File.WriteAllBytes(Path.Combine(scratch.GoldensDir, "pat.png"), new byte[] { 1, 2, 3 });
        byte[] rgba = Pattern(3, 2);
        string failure = Golden.Bless(scratch.GoldensDir, "pat", rgba, 3, 2);
        // The message must say how to get out.
        Assert.That(failure, Does.Contain(Golden.UpdateEnvVar));
        (byte[] blessed, int width, int height) = Png.Decode(File.ReadAllBytes(Path.Combine(scratch.GoldensDir, "pat.png")));
        Assert.That(width, Is.EqualTo(3));
        Assert.That(height, Is.EqualTo(2));
        Assert.That(blessed, Is.EqualTo(rgba));
    }
}
