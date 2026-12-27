using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;

namespace Buckminster.Tests;

// Golden-image comparison: readback pixels against committed PNGs, per-channel abs-diff tolerance, every pixel must pass, save at most `outliersAllowed` (0 unless a test says otherwise). A golden's references are its first, <name>.png, and any number of extras, <name>.<label>.png, each the whole image as some rasterizer rightly draws it where that is beyond tolerance of the first; matching any one of them passes, on every rasterizer, since not all say which they are (Firefox). The label is for people: nothing matches on it. References live in <module>/tests/goldens/ and are embedded into the test assembly that checks them under their repo-relative path (src/Goldens.props), so the same bytes are read natively and in the wasm test host, which has no source tree. Failures dump the actual image and a diff mask: as files beside the test binary natively, and as BUCKMINSTER-GOLDEN-FAILURE lines in the report in the browser, which the CDP driver decodes into the cell's dump dir (tools/lib/wasmbrowser.py).
// BUCKMINSTER_UPDATE_GOLDENS (any value but empty or "0", which plausibly means off) rewrites the first reference in the source tree and still fails the test; native only, and the rewritten reference is embedded on the next build. An extra is approved by copying a failure's dumped actual image to the path the message names, which works for the browsers and for CI too; CheckExtra refuses the ones that can't be a rasterizer's honest difference.
// References resolve from Check's [CallerFilePath], so call it from the test file itself: a shared helper that forwarded its own path would resolve and bless into the helper's tree, which nothing embeds.
internal static class Golden
{
    internal const string UpdateEnvVar = "BUCKMINSTER_UPDATE_GOLDENS";
    internal const string FailureLinePrefix = "BUCKMINSTER-GOLDEN-FAILURE";

    // The most of an extra reference's pixels that may be beyond tolerance of the first, one in this many: a quarter percent. The extras that prompted it need 0.1%; a whole image shifted by a pixel changes several percent.
    private const int ExtraPixelsPerDifference = 400;

    // The middle parts of a failure's dumps, <name>.actual.png and <name>.diff.png, which no extra's label may be: a dump copied into the goldens dir as it is would otherwise be approved.
    internal const string DumpActual = "actual";
    internal const string DumpDiff = "diff";

    // One committed image: where it is, for messages, and its bytes.
    private readonly record struct Reference(string Location, byte[] Png);

    // A golden's references; the extras are in order of their labels.
    private sealed record ReferenceSet(Reference? First, IReadOnlyList<Reference> Extras);

    private readonly record struct Image(byte[] Rgba, int Width, int Height)
    {
        // The largest channel difference at a pixel.
        public int DifferenceAt(int pixel, Image other)
        {
            int worst = 0;
            for (int channel = 0; channel < 4; channel++)
            {
                worst = Math.Max(worst, Math.Abs(Rgba[pixel * 4 + channel] - other.Rgba[pixel * 4 + channel]));
            }
            return worst;
        }

        public bool Matches(Image other, int tolerance)
        {
            return Width == other.Width && Height == other.Height && CountBeyond(other, tolerance) == 0;
        }

        public int CountBeyond(Image other, int tolerance)
        {
            int count = 0;
            for (int pixel = 0; pixel < Width * Height; pixel++)
            {
                if (DifferenceAt(pixel, other) > tolerance)
                {
                    count += 1;
                }
            }
            return count;
        }
    }

    internal static void Check(string name, byte[] rgba, int width, int height, int tolerance, int outliersAllowed = 0, [CallerFilePath] string callerFilePath = "")
    {
        // Compile-time paths are repo-relative ("./src/...", the build-wide PathMap), which is also how the references are named in the assembly.
        string callerDir = Path.GetDirectoryName(callerFilePath) ?? throw new InvalidOperationException($"caller file path '{callerFilePath}' has no directory to resolve the goldens dir from");
        string goldensRelative = Path.Combine(callerDir, "..", "goldens");
        string? update = Environment.GetEnvironmentVariable(UpdateEnvVar);
        string? failure;
        if (!string.IsNullOrEmpty(update) && update != "0")
        {
            failure = Bless(Path.GetFullPath(Path.Combine(RepoRoot(), goldensRelative)), name, rgba, width, height, tolerance);
        }
        else
        {
            string goldensDir = ResourceDir(goldensRelative);
            failure = Compare(ReadEmbedded(goldensDir, name), goldensDir, OperatingSystem.IsBrowser() ? new ReportDump() : FileDump.Cleaned(Path.Combine(AppContext.BaseDirectory, "golden-failures"), name), name, rgba, width, height, tolerance, outliersAllowed);
        }
        if (failure != null)
        {
            Assert.Fail(failure);
        }
    }

    // "./src/rll/tests/cs/../goldens" -> "src/rll/tests/goldens", the dir of the LogicalNames src/Goldens.props gives the files.
    internal static string ResourceDir(string goldensRelative)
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
        return string.Join("/", parts);
    }

    // The name and label of a reference file: "cube.png" is cube's first, with no label, and "cube.swiftshader.png" an extra of cube's. Null for a file that is neither, which GoldenInfraTests refuses wherever it is committed. A label is lowercase letters, digits and hyphens, so a renamed copy of a dump ("cube.actual (1).png") isn't one either.
    internal static (string Name, string? Label)? ParseFileName(string fileName)
    {
        string[] parts = fileName.Split('.');
        if (parts.Length < 2 || parts.Length > 3 || parts[0] == "" || parts[^1] != "png")
        {
            return null;
        }
        if (parts.Length == 2)
        {
            return (parts[0], null);
        }
        bool isLabel = parts[1] != "" && parts[1] != DumpActual && parts[1] != DumpDiff;
        foreach (char letter in parts[1])
        {
            isLabel &= char.IsAsciiLetterLower(letter) || char.IsAsciiDigit(letter) || letter == '-';
        }
        return isLabel ? (parts[0], parts[1]) : null;
    }

    // `name`'s references among the files `fileNames`, each read by `read`.
    private static ReferenceSet SelectReferences(IEnumerable<string> fileNames, string name, Func<string, Reference> read)
    {
        if (name.Contains('.'))
        {
            throw new ArgumentException($"golden name '{name}' contains a dot, which separates a golden's name from an extra reference's label", nameof(name));
        }
        Reference? first = null;
        List<string> extraNames = new List<string>();
        foreach (string fileName in fileNames)
        {
            (string Name, string? Label)? parsed = ParseFileName(fileName);
            if (parsed == null || parsed.Value.Name != name)
            {
                continue;
            }
            if (parsed.Value.Label == null)
            {
                first = read(fileName);
            }
            else
            {
                extraNames.Add(fileName);
            }
        }
        extraNames.Sort(StringComparer.Ordinal);
        return new ReferenceSet(first, extraNames.ConvertAll(fileName => read(fileName)));
    }

    // The references are embedded into the test assembly calling Check, not this one, so look in every loaded assembly; names are repo-relative paths, which only the one assembly compiling that module's tests carries.
    private static ReferenceSet ReadEmbedded(string goldensDir, string name)
    {
        Dictionary<string, Assembly> owners = new Dictionary<string, Assembly>();
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic)
            {
                continue;
            }
            foreach (string resource in assembly.GetManifestResourceNames())
            {
                if (!resource.StartsWith(goldensDir + "/", StringComparison.Ordinal))
                {
                    continue;
                }
                if (!owners.TryAdd(resource.Substring(goldensDir.Length + 1), assembly))
                {
                    throw new InvalidOperationException($"golden reference {resource} is embedded in more than one loaded assembly, {assembly.GetName().Name} among them; only the assembly compiling a module's tests may embed its goldens (src/Goldens.props)");
                }
            }
        }
        return SelectReferences(owners.Keys, name, fileName =>
        {
            string resource = goldensDir + "/" + fileName;
            using Stream stream = owners[fileName].GetManifestResourceStream(resource) ?? throw new InvalidOperationException($"{owners[fileName].GetName().Name} lists resource {resource} but returned no stream for it");
            using MemoryStream copy = new MemoryStream();
            stream.CopyTo(copy);
            return new Reference(resource, copy.ToArray());
        });
    }

    private static ReferenceSet ReadFiles(string goldensDir, string name)
    {
        List<string> fileNames = new List<string>();
        foreach (string path in Directory.GetFiles(goldensDir))
        {
            fileNames.Add(Path.GetFileName(path));
        }
        return SelectReferences(fileNames, name, fileName =>
        {
            string path = Path.Combine(goldensDir, fileName);
            return new Reference(path, File.ReadAllBytes(path));
        });
    }

    // The file-based comparison GoldenInfraTests drive: reference files in goldensDir, dumps into dumpDir.
    internal static string? CheckCore(string goldensDir, string dumpDir, string name, byte[] rgba, int width, int height, int tolerance, int outliersAllowed = 0)
    {
        return Compare(ReadFiles(goldensDir, name), goldensDir, FileDump.Cleaned(dumpDir, name), name, rgba, width, height, tolerance, outliersAllowed);
    }

    // Always returns a failure message: a bless run is deliberately red, so the variable lingering in a shell or CI can never self-bless a run green. The new reference is embedded by the next build, which is why verifying it means rebuilding.
    // A look that changed beyond tolerance takes the golden's extras with it: they approve the old one, and each rasterizer that needs an extra fails until its new image is approved. An image an extra already approves changes nothing, so blessing a whole suite on a rasterizer with an extra doesn't make its quirk the first.
    internal static string Bless(string goldensDir, string name, byte[] rgba, int width, int height, int tolerance)
    {
        Directory.CreateDirectory(goldensDir);
        Image actual = new Image(rgba, width, height);
        ReferenceSet references = ReadFiles(goldensDir, name);
        bool sameLook = false;
        if (references.First != null && TryDecode(references.First.Value, out Image first, out _))
        {
            sameLook = first.Matches(actual, tolerance);
            foreach (Reference reference in references.Extras)
            {
                // One a run would refuse approves nothing.
                if (!sameLook && TryDecode(reference, out Image extra, out _) && extra.Matches(actual, tolerance) && CheckExtra(extra, [(references.First.Value.Location, first)], tolerance) == null)
                {
                    return $"golden '{name}': nothing written, since {reference.Location} already approves this image -- to make it the first reference, delete that file and bless again; rerun without {UpdateEnvVar} to verify";
                }
            }
        }
        string firstPath = Path.Combine(goldensDir, name + ".png");
        File.WriteAllBytes(firstPath, Png.Encode(rgba, width, height));
        string deleted = "";
        if (!sameLook)
        {
            foreach (Reference extra in references.Extras)
            {
                File.Delete(extra.Location);
                deleted += $"; deleted {extra.Location}, which approved the old look";
            }
        }
        return $"golden '{name}': reference written to {firstPath}{deleted} -- rebuild and rerun without {UpdateEnvVar} to verify against it";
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
                File.Delete(Path.Combine(dir, DumpName(name, DumpActual)));
                File.Delete(Path.Combine(dir, DumpName(name, DumpDiff)));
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

    private static string DumpName(string name, string kind)
    {
        return $"{name}.{kind}.png";
    }

    private static bool TryDecode(Reference reference, out Image image, out string error)
    {
        try
        {
            (byte[] rgba, int width, int height) = Png.Decode(reference.Png);
            image = new Image(rgba, width, height);
            error = "";
            return true;
        }
        catch (InvalidDataException exception)
        {
            image = default;
            error = exception.Message;
            return false;
        }
    }

    // `goldensDir` is only for the message: where to copy the actual image to approve it.
    private static string? Compare(ReferenceSet references, string goldensDir, GoldenDump dump, string name, byte[] rgba, int width, int height, int tolerance, int outliersAllowed)
    {
        string actualName = DumpName(name, DumpActual);
        if (references.First == null)
        {
            string actualAt = dump.Write(actualName, rgba, width, height);
            return $"golden '{name}': no reference at {goldensDir}/{name}.png; inspect the dumped actual at {actualAt}, then run natively with {UpdateEnvVar}=1 to create the reference";
        }
        string firstLocation = references.First.Value.Location;
        if (!TryDecode(references.First.Value, out Image first, out string firstError))
        {
            string actualAt = dump.Write(actualName, rgba, width, height);
            return $"golden '{name}': reference at {firstLocation} is unreadable ({firstError}); actual dumped to {actualAt} -- regenerate the reference with {UpdateEnvVar}=1";
        }
        if (first.Width != width || first.Height != height)
        {
            string actualAt = dump.Write(actualName, rgba, width, height);
            return $"golden '{name}': reference at {firstLocation} is {first.Width}x{first.Height} but the actual is {width}x{height}; actual dumped to {actualAt} -- if the size change is intended, re-bless with {UpdateEnvVar}=1";
        }

        Image actual = new Image(rgba, width, height);
        List<(string Location, Image Image)> approved = new List<(string Location, Image Image)> { (firstLocation, first) };
        foreach (Reference reference in references.Extras)
        {
            string? refusal = TryDecode(reference, out Image extra, out string error) ? CheckExtra(extra, approved, tolerance) : $"it is unreadable ({error})";
            if (refusal != null)
            {
                string actualAt = dump.Write(actualName, rgba, width, height);
                return $"golden '{name}': the extra reference {reference.Location} can't stand: {refusal}. The actual, {first.CountBeyond(actual, tolerance)} pixels beyond tolerance {tolerance} of {firstLocation}, is dumped to {actualAt}";
            }
            approved.Add((reference.Location, extra));
        }

        int closest = 0;
        int failingCount = int.MaxValue;
        for (int index = 0; index < approved.Count; index++)
        {
            int count = approved[index].Image.CountBeyond(actual, tolerance);
            if (count <= outliersAllowed)
            {
                return null;
            }
            if (count < failingCount)
            {
                closest = index;
                failingCount = count;
            }
        }

        (string closestLocation, Image closestImage) = approved[closest];
        int worstDiff = 0;
        int worstPixel = 0;
        byte[] mask = new byte[width * height * 4];
        for (int pixel = 0; pixel < width * height; pixel++)
        {
            int pixelDiff = closestImage.DifferenceAt(pixel, actual);
            if (pixelDiff > worstDiff)
            {
                worstDiff = pixelDiff;
                worstPixel = pixel;
            }
            byte level = pixelDiff > tolerance ? (byte)255 : (byte)0;
            mask[pixel * 4 + 0] = level;
            mask[pixel * 4 + 1] = level;
            mask[pixel * 4 + 2] = level;
            mask[pixel * 4 + 3] = 255;
        }
        string actualPath = dump.Write(actualName, rgba, width, height);
        string diffPath = dump.Write(DumpName(name, DumpDiff), mask, width, height);
        int x = worstPixel % width;
        int y = worstPixel / width;
        string expected = $"({closestImage.Rgba[worstPixel * 4]}, {closestImage.Rgba[worstPixel * 4 + 1]}, {closestImage.Rgba[worstPixel * 4 + 2]}, {closestImage.Rgba[worstPixel * 4 + 3]})";
        string got = $"({rgba[worstPixel * 4]}, {rgba[worstPixel * 4 + 1]}, {rgba[worstPixel * 4 + 2]}, {rgba[worstPixel * 4 + 3]})";
        string? unapprovable = CheckExtra(actual, approved, tolerance);
        string approval = unapprovable == null ? $"if only this rasterizer draws it so, and rightly, copy the actual to {goldensDir}/{name}.<rasterizer>.png" : $"it can't be approved as one rasterizer's own look: {unapprovable}";
        string closestOf = approved.Count > 1 ? $", the closest of {approved.Count}" : "";
        return $"golden '{name}': {failingCount} of {width * height} pixels exceed tolerance {tolerance} ({outliersAllowed} allowed); worst at ({x}, {y}): expected rgba {expected}, got {got}; reference {closestLocation}{closestOf}, actual {actualPath}, diff mask {diffPath} -- if the look was meant to change, re-bless natively with {UpdateEnvVar}=1; {approval}";
    }

    // Why an image can't be an extra reference beside the `approved` ones, the first of them the golden's first; null if it can. The limits stop a badly broken image, not every one: a small element a pixel out of place passes them, and so does a thin one that is gone (a letter), so whoever approves an extra has to look at it.
    private static string? CheckExtra(Image extra, IReadOnlyList<(string Location, Image Image)> approved, int tolerance)
    {
        (string firstLocation, Image first) = approved[0];
        if (extra.Width != first.Width || extra.Height != first.Height)
        {
            return $"it is {extra.Width}x{extra.Height}, and {firstLocation} {first.Width}x{first.Height}";
        }
        foreach ((string location, Image image) in approved)
        {
            if (extra.CountBeyond(image, tolerance) == 0)
            {
                return $"it is within tolerance {tolerance} of {location}, so nothing needs it";
            }
        }
        int pixels = first.Width * first.Height;
        int beyond = 0;
        for (int pixel = 0; pixel < pixels; pixel++)
        {
            if (extra.DifferenceAt(pixel, first) <= tolerance)
            {
                continue;
            }
            beyond += 1;
            if ((long)beyond * ExtraPixelsPerDifference > pixels)
            {
                return $"more than one in {ExtraPixelsPerDifference} of its pixels are beyond tolerance {tolerance} of {firstLocation}";
            }
            if (!InNeighborhood(extra, first, pixel, tolerance))
            {
                return $"its pixel ({pixel % first.Width}, {pixel / first.Width}) is outside the range of colors {firstLocation} has around there, which no edge falling another way explains";
            }
        }
        return null;
    }

    // Whether each channel of `extra` at the pixel lies within the range `first` has there and in the 8 pixels around it, give or take the tolerance.
    private static bool InNeighborhood(Image extra, Image first, int pixel, int tolerance)
    {
        int centerX = pixel % first.Width;
        int centerY = pixel / first.Width;
        for (int channel = 0; channel < 4; channel++)
        {
            int lowest = 255;
            int highest = 0;
            for (int y = Math.Max(centerY - 1, 0); y < Math.Min(centerY + 2, first.Height); y++)
            {
                for (int x = Math.Max(centerX - 1, 0); x < Math.Min(centerX + 2, first.Width); x++)
                {
                    int value = first.Rgba[(y * first.Width + x) * 4 + channel];
                    lowest = Math.Min(lowest, value);
                    highest = Math.Max(highest, value);
                }
            }
            int actual = extra.Rgba[pixel * 4 + channel];
            if (actual < lowest - tolerance || actual > highest + tolerance)
            {
                return false;
            }
        }
        return true;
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
