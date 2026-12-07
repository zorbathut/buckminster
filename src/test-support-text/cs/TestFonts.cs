using System;
using System.IO;
using System.Reflection;

namespace Buckminster.Tests;

// Fonts tests register, from src/text/tests/fonts, embedded in this assembly by repo-relative path (its csproj) so they read the same natively and in the wasm test host. Each is OFL-licensed, its license text beside it.
internal static class TestFonts
{
    // Covers Hebrew, which the default font lacks: the stand-in for any font a game registers for a script.
    internal static byte[] Hebrew
    {
        get
        {
            return Read("src/text/tests/fonts/NotoSansHebrew[wdth,wght].ttf");
        }
    }

    private static byte[] Read(string resource)
    {
        using Stream stream = typeof(TestFonts).Assembly.GetManifestResourceStream(resource) ?? throw new InvalidOperationException($"test font {resource} is not embedded in {typeof(TestFonts).Assembly.GetName().Name}; it belongs in src/text/tests/fonts (src/test-support-text/cs/Buckminster.Tests.Support.Text.csproj)");
        using MemoryStream bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }
}
