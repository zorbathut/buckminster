using System;
using System.IO;
using System.Runtime.CompilerServices;
using NUnit.Framework;

namespace Buckminster.Tests;

// Golden-image comparison for rendering tests: readback pixels against a committed PNG reference, per-channel abs-diff tolerance, every pixel must pass. References live in <module>/tests/goldens/ next to the calling test source (resolved from the caller's compile-time file path, which is also what makes bless-mode write-back into the source tree possible); failures dump the actual image and a white-where-failing diff mask beside the test binary and name every path involved. Setting BUCKMINSTER_UPDATE_GOLDENS (any value except empty or 0 -- "=0" plausibly means "off" and must not overwrite references) rewrites the reference from the actual pixels and STILL fails the test with a rerun-to-verify instruction -- a lingering variable in a shell or CI therefore goes red instead of silently self-blessing everything green. Golden tests are native-only: readback is a native-only export, and this file lives in the wasm-excluded rll test tree.
internal static class Golden
{
    internal const string UpdateEnvVar = "BUCKMINSTER_UPDATE_GOLDENS";

    internal static void Check(string name, byte[] rgba, int width, int height, int tolerance, [CallerFilePath] string callerFilePath = "")
    {
        string callerDir = Path.GetDirectoryName(callerFilePath) ?? throw new InvalidOperationException($"caller file path '{callerFilePath}' has no directory to resolve the goldens dir from");
        // Compile-time paths are repo-relative (the build-wide PathMap), so resolve against the repo root found from the test binary; Path.Combine passes an absolute callerDir through untouched, so a build without the map still works.
        string goldensDir = Path.GetFullPath(Path.Combine(RepoRoot(), callerDir, "..", "goldens"));
        string dumpDir = Path.Combine(AppContext.BaseDirectory, "golden-failures");
        string? update = Environment.GetEnvironmentVariable(UpdateEnvVar);
        string? failure = string.IsNullOrEmpty(update) || update == "0"
            ? CheckCore(goldensDir, dumpDir, name, rgba, width, height, tolerance)
            : Bless(goldensDir, name, rgba, width, height);
        if (failure != null)
        {
            Assert.Fail(failure);
        }
    }

    // Always returns a failure message: a bless run is deliberately red, so the variable lingering in a shell or CI can never self-bless a run green.
    internal static string Bless(string goldensDir, string name, byte[] rgba, int width, int height)
    {
        string referencePath = Path.Combine(goldensDir, name + ".png");
        Directory.CreateDirectory(goldensDir);
        File.WriteAllBytes(referencePath, Png.Encode(rgba, width, height));
        return $"golden '{name}': reference written to {referencePath} -- rerun without {UpdateEnvVar} to verify against it";
    }

    internal static string? CheckCore(string goldensDir, string dumpDir, string name, byte[] rgba, int width, int height, int tolerance)
    {
        string referencePath = Path.Combine(goldensDir, name + ".png");
        string actualPath = Path.Combine(dumpDir, name + ".actual.png");
        string diffPath = Path.Combine(dumpDir, name + ".diff.png");
        // Stale-dump hygiene: a since-fixed failure must not leave misleading dumps behind.
        if (Directory.Exists(dumpDir))
        {
            File.Delete(actualPath);
            File.Delete(diffPath);
        }
        if (!File.Exists(referencePath))
        {
            Dump(actualPath, rgba, width, height);
            return $"golden '{name}': no reference at {referencePath}; inspect the dumped actual at {actualPath}, then run with {UpdateEnvVar}=1 to create the reference";
        }
        byte[] referenceRgba;
        int referenceWidth;
        int referenceHeight;
        try
        {
            (referenceRgba, referenceWidth, referenceHeight) = Png.Decode(File.ReadAllBytes(referencePath));
        }
        catch (InvalidDataException error)
        {
            Dump(actualPath, rgba, width, height);
            return $"golden '{name}': reference at {referencePath} is unreadable ({error.Message}); actual dumped to {actualPath} -- regenerate the reference with {UpdateEnvVar}=1";
        }
        if (referenceWidth != width || referenceHeight != height)
        {
            Dump(actualPath, rgba, width, height);
            return $"golden '{name}': reference at {referencePath} is {referenceWidth}x{referenceHeight} but the actual is {width}x{height}; actual dumped to {actualPath} -- if the size change is intended, re-bless with {UpdateEnvVar}=1";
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
        if (failingCount == 0)
        {
            return null;
        }
        Dump(actualPath, rgba, width, height);
        Dump(diffPath, mask, width, height);
        int x = worstPixel % width;
        int y = worstPixel / width;
        string expected = $"({referenceRgba[worstPixel * 4]}, {referenceRgba[worstPixel * 4 + 1]}, {referenceRgba[worstPixel * 4 + 2]}, {referenceRgba[worstPixel * 4 + 3]})";
        string actual = $"({rgba[worstPixel * 4]}, {rgba[worstPixel * 4 + 1]}, {rgba[worstPixel * 4 + 2]}, {rgba[worstPixel * 4 + 3]})";
        return $"golden '{name}': {failingCount} of {width * height} pixels exceed tolerance {tolerance}; worst at ({x}, {y}): expected rgba {expected}, got {actual}; reference {referencePath}, actual {actualPath}, diff mask {diffPath}";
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

    private static void Dump(string path, byte[] rgba, int width, int height)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Png.Encode(rgba, width, height));
    }
}
