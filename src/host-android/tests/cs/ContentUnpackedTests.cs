using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.Versioning;
using Buckminster.Host.Android;
using NUnit.Framework;

namespace Buckminster.Tests;

// The unpacking of a game's content, on whatever machine builds, whose files have the modes that Android's do.
[TestFixture]
[Platform(Exclude = "Win", Reason = "Windows has no such file modes")]
[UnsupportedOSPlatform("windows")]
public class ContentUnpackedTests
{
    private const UnixFileMode Write = UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;

    [Test]
    public void AGamesFilesAreUnpackedOnce_AndCantBeWrittenTo()
    {
        using Folder root = new Folder();
        string folder = ContentUnpacked.Prepare(root.Path, "one", () => Archive(("a.txt", "a"), ("deep/er/b.txt", "b")));
        Assert.That(File.ReadAllText(Path.Combine(folder, "a.txt")), Is.EqualTo("a"));
        Assert.That(File.ReadAllText(Path.Combine(folder, "deep", "er", "b.txt")), Is.EqualTo("b"));
        // By its mode, since a test may run as root, whom no mode stops.
        foreach (string entry in Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories).Append(folder))
        {
            Assert.That(File.GetUnixFileMode(entry) & Write, Is.EqualTo(UnixFileMode.None), entry);
        }
        Assert.That(ContentUnpacked.Prepare(root.Path, "one", () => throw new InvalidOperationException("unpacked again")), Is.EqualTo(folder));
    }

    [Test]
    public void NewContentReplacesTheOld()
    {
        using Folder root = new Folder();
        string old = ContentUnpacked.Prepare(root.Path, "one", () => Archive(("a/gone.txt", "a")));
        string folder = ContentUnpacked.Prepare(root.Path, "two", () => Archive(("b.txt", "b")));
        Assert.That(Directory.Exists(old), Is.False);
        Assert.That(Directory.GetFileSystemEntries(root.Path), Is.EqualTo(new[] { folder }));
        Assert.That(Directory.GetFileSystemEntries(folder).Select(Path.GetFileName), Is.EqualTo(new[] { "b.txt" }));
    }

    // As when Android kills the app in the middle: what it left is no content, and the next start makes it whole.
    [Test]
    public void AnUnpackingCutShortIsRedone()
    {
        using Folder root = new Folder();
        string left = Path.Combine(ContentUnpacked.Prepare(root.Path, "one", () => Archive(("a/gone.txt", "a"))) + ".partial", "a");
        Directory.CreateDirectory(left);
        File.WriteAllText(Path.Combine(left, "half.txt"), "ha");
        // Cut short once the modes were set.
        File.SetUnixFileMode(left, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        ContentUnpacked.Prepare(root.Path, "two", () => Archive(("b.txt", "b")));
        Assert.That(Directory.GetDirectories(root.Path).Select(Path.GetFileName), Is.EqualTo(new[] { "two" }));
    }

    // A device with no room left fails in the same way as this archive.
    [Test]
    public void AFailureSaysWhatItWasAt_AndLeavesNothing()
    {
        using Folder root = new Folder();
        IOException failure = Assert.Throws<IOException>(() => ContentUnpacked.Prepare(root.Path, "one", () => throw new IOException("the cause")))!;
        Assert.That(failure.Message, Does.Contain("the cause").And.Contain(root.Path));
        Assert.That(Directory.GetFileSystemEntries(root.Path), Is.Empty);
    }

    private static MemoryStream Archive(params (string Name, string Text)[] files)
    {
        MemoryStream stream = new MemoryStream();
        using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, string text) in files)
            {
                using StreamWriter writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write(text);
            }
        }
        stream.Position = 0;
        return stream;
    }

    // A folder of the test's own, gone with it, whatever modes its contents were given.
    private sealed class Folder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("buckminster-content").FullName;

        public void Dispose()
        {
            foreach (string directory in Directory.GetDirectories(Path, "*", SearchOption.AllDirectories))
            {
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            Directory.Delete(Path, true);
        }
    }
}
