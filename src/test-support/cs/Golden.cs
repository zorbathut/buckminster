using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;

namespace Buckminster.Tests;

// Golden-image comparison: readback pixels against a committed PNG, per-channel abs-diff tolerance, every pixel must pass, save at most `outliersAllowed` (0 unless a test says otherwise: a geometry golden's silhouette edges may round to a pixel either way between rasterizers, lavapipe natively and SwiftShader in the browser). References live in <module>/tests/goldens/ and are embedded into the test assembly that checks them under their repo-relative path (src/Goldens.props), so the same bytes are read natively and in the wasm test host, which has no source tree. Failures dump the actual image and a diff mask: as files beside the test binary natively, and as BUCKMINSTER-GOLDEN-FAILURE lines in the report in the browser, which the CDP driver decodes into the cell's dump dir (tools/lib/wasmbrowser.py). BUCKMINSTER_UPDATE_GOLDENS (any value but empty or "0", which plausibly means off) rewrites the reference in the source tree and still fails the test; native only, and the rewritten reference is embedded on the next build.
// References resolve from Check's [CallerFilePath], so call it from the test file itself: a shared helper that forwarded its own path would resolve and bless into the helper's tree, which nothing embeds.
internal static class Golden
{
    internal const string UpdateEnvVar = "BUCKMINSTER_UPDATE_GOLDENS";
    internal const string FailureLinePrefix = "BUCKMINSTER-GOLDEN-FAILURE";

    internal static void Check(string name, byte[] rgba, int width, int height, int tolerance, int outliersAllowed = 0, [CallerFilePath] string callerFilePath = "")
    {
        // Compile-time paths are repo-relative ("./src/...", the build-wide PathMap), which is also how the references are named in the assembly.
        string callerDir = Path.GetDirectoryName(callerFilePath) ?? throw new InvalidOperationException($"caller file path '{callerFilePath}' has no directory to resolve the goldens dir from");
        string goldensRelative = Path.Combine(callerDir, "..", "goldens");
        string? update = Environment.GetEnvironmentVariable(UpdateEnvVar);
        string? failure;
        if (!string.IsNullOrEmpty(update) && update != "0")
        {
            failure = Bless(Path.GetFullPath(Path.Combine(RepoRoot(), goldensRelative)), name, rgba, width, height);
        }
        else
        {
            string resource = ResourceName(goldensRelative, name);
            failure = Compare(ReadEmbedded(resource), $"embedded resource {resource}", OperatingSystem.IsBrowser() ? new ReportDump() : FileDump.Cleaned(Path.Combine(AppContext.BaseDirectory, "golden-failures"), name), name, rgba, width, height, tolerance, outliersAllowed);
        }
        if (failure != null)
        {
            Assert.Fail(failure);
        }
    }

    // "./src/rll/tests/cs/../goldens" + "triangle" -> "src/rll/tests/goldens/triangle.png", the LogicalName src/Goldens.props gives the file.
    internal static string ResourceName(string goldensRelative, string name)
    {
        List<string> parts = new List<string>();
        foreach (string part in goldensRelative.Replace('\\', '/').Split('/'))
        {
            if (part == "..")
            {
                parts.RemoveAt(parts.Count - 1);
            }
            else if (part != "." && part != "")
            {
                parts.Add(part);
            }
        }
        parts.Add(name + ".png");
        return string.Join("/", parts);
    }

    // The references are embedded into the test assembly calling Check, not this one, so look in every loaded assembly; names are repo-relative paths, which only the one assembly compiling that module's tests carries.
    private static byte[]? ReadEmbedded(string resource)
    {
        Assembly? owner = null;
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic || Array.IndexOf(assembly.GetManifestResourceNames(), resource) < 0)
            {
                continue;
            }
            if (owner != null)
            {
                throw new InvalidOperationException($"golden reference {resource} is embedded in both {owner.GetName().Name} and {assembly.GetName().Name}; only the assembly compiling a module's tests may embed its goldens (src/Goldens.props)");
            }
            owner = assembly;
        }
        if (owner == null)
        {
            return null;
        }
        using Stream stream = owner.GetManifestResourceStream(resource) ?? throw new InvalidOperationException($"{owner.GetName().Name} lists resource {resource} but returned no stream for it");
        using MemoryStream copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    // The file-based comparison GoldenInfraTests drive: a reference file in goldensDir, dumps into dumpDir.
    internal static string? CheckCore(string goldensDir, string dumpDir, string name, byte[] rgba, int width, int height, int tolerance, int outliersAllowed = 0)
    {
        string referencePath = Path.Combine(goldensDir, name + ".png");
        return Compare(File.Exists(referencePath) ? File.ReadAllBytes(referencePath) : null, referencePath, FileDump.Cleaned(dumpDir, name), name, rgba, width, height, tolerance, outliersAllowed);
    }

    // Always returns a failure message: a bless run is deliberately red, so the variable lingering in a shell or CI can never self-bless a run green. The new reference is embedded by the next build, which is why verifying it means rebuilding.
    internal static string Bless(string goldensDir, string name, byte[] rgba, int width, int height)
    {
        string referencePath = Path.Combine(goldensDir, name + ".png");
        Directory.CreateDirectory(goldensDir);
        File.WriteAllBytes(referencePath, Png.Encode(rgba, width, height));
        return $"golden '{name}': reference written to {referencePath} -- rebuild and rerun without {UpdateEnvVar} to verify against it";
    }

    // Where failure dumps go; Write returns where a reader finds the dump, for the failure message.
    internal abstract class GoldenDump
    {
        public abstract string Write(string fileName, byte[] rgba, int width, int height);
    }

    internal sealed class FileDump : GoldenDump
    {
        private readonly string dir;

        private FileDump(string dir)
        {
            this.dir = dir;
        }

        // A since-fixed failure must not leave misleading dumps behind.
        public static FileDump Cleaned(string dir, string name)
        {
            if (Directory.Exists(dir))
            {
                File.Delete(Path.Combine(dir, name + ".actual.png"));
                File.Delete(Path.Combine(dir, name + ".diff.png"));
            }
            return new FileDump(dir);
        }

        public override string Write(string fileName, byte[] rgba, int width, int height)
        {
            string path = Path.Combine(dir, fileName);
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(path, Png.Encode(rgba, width, height));
            return path;
        }
    }

    // A wasm host has no file a test runner can collect, so the PNG rides in the report as one line the driver decodes.
    internal sealed class ReportDump : GoldenDump
    {
        public override string Write(string fileName, byte[] rgba, int width, int height)
        {
            return $"the report line below, which the driver saves as {fileName}\n{FailureLinePrefix} {fileName} {Convert.ToBase64String(Png.Encode(rgba, width, height))}\n";
        }
    }

    internal static string? Compare(byte[]? referencePng, string referenceLabel, GoldenDump dump, string name, byte[] rgba, int width, int height, int tolerance, int outliersAllowed)
    {
        string actualName = name + ".actual.png";
        if (referencePng == null)
        {
            string actualAt = dump.Write(actualName, rgba, width, height);
            return $"golden '{name}': no reference at {referenceLabel}; inspect the dumped actual at {actualAt}, then run natively with {UpdateEnvVar}=1 to create the reference";
        }
        byte[] referenceRgba;
        int referenceWidth;
        int referenceHeight;
        try
        {
            (referenceRgba, referenceWidth, referenceHeight) = Png.Decode(referencePng);
        }
        catch (InvalidDataException error)
        {
            string actualAt = dump.Write(actualName, rgba, width, height);
            return $"golden '{name}': reference at {referenceLabel} is unreadable ({error.Message}); actual dumped to {actualAt} -- regenerate the reference with {UpdateEnvVar}=1";
        }
        if (referenceWidth != width || referenceHeight != height)
        {
            string actualAt = dump.Write(actualName, rgba, width, height);
            return $"golden '{name}': reference at {referenceLabel} is {referenceWidth}x{referenceHeight} but the actual is {width}x{height}; actual dumped to {actualAt} -- if the size change is intended, re-bless with {UpdateEnvVar}=1";
        }
        int failingCount = 0;
        int worstDiff = 0;
        int worstPixel = 0;
        byte[] mask = new byte[width * height * 4];
        for (int pixel = 0; pixel < width * height; pixel++)
        {
            int pixelDiff = 0;
            for (int channel = 0; channel < 4; channel++)
            {
                int diff = Math.Abs(rgba[pixel * 4 + channel] - referenceRgba[pixel * 4 + channel]);
                pixelDiff = Math.Max(pixelDiff, diff);
            }
            bool failing = pixelDiff > tolerance;
            if (failing)
            {
                failingCount += 1;
                if (pixelDiff > worstDiff)
                {
                    worstDiff = pixelDiff;
                    worstPixel = pixel;
                }
            }
            byte level = failing ? (byte)255 : (byte)0;
            mask[pixel * 4 + 0] = level;
            mask[pixel * 4 + 1] = level;
            mask[pixel * 4 + 2] = level;
            mask[pixel * 4 + 3] = 255;
        }
        if (failingCount <= outliersAllowed)
        {
            return null;
        }
        string actualPath = dump.Write(actualName, rgba, width, height);
        string diffPath = dump.Write(name + ".diff.png", mask, width, height);
        int x = worstPixel % width;
        int y = worstPixel / width;
        string expected = $"({referenceRgba[worstPixel * 4]}, {referenceRgba[worstPixel * 4 + 1]}, {referenceRgba[worstPixel * 4 + 2]}, {referenceRgba[worstPixel * 4 + 3]})";
        string actual = $"({rgba[worstPixel * 4]}, {rgba[worstPixel * 4 + 1]}, {rgba[worstPixel * 4 + 2]}, {rgba[worstPixel * 4 + 3]})";
        return $"golden '{name}': {failingCount} of {width * height} pixels exceed tolerance {tolerance} ({outliersAllowed} allowed); worst at ({x}, {y}): expected rgba {expected}, got {actual}; reference {referenceLabel}, actual {actualPath}, diff mask {diffPath}";
    }

    internal static string RepoRoot()
    {
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Buckminster.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException($"could not locate the repo root (Buckminster.slnx) above {AppContext.BaseDirectory}; golden references resolve relative to it");
    }
}
