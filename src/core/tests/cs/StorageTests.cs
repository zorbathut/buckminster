using System;
using System.IO;
using NUnit.Framework;

namespace Buckminster.Tests;

// Storage's folders come from a process-wide runtime option, so each test starts from it unset and puts back whatever the process had.
[TestFixture]
[NonParallelizable]
public class StorageTests
{
    private const string Id = "com.example.storagetest";
    private object? originalId;
    private string? originalOverride;

    [SetUp]
    public void SetUp()
    {
        originalId = AppContext.GetData(Storage.Option);
        AppContext.SetData(Storage.Option, null);
        originalOverride = Environment.GetEnvironmentVariable(Storage.OverrideVariable);
        Environment.SetEnvironmentVariable(Storage.OverrideVariable, null);
        StorageFolders.Test = null;
    }

    [TearDown]
    public void TearDown()
    {
        AppContext.SetData(Storage.Option, originalId);
        Environment.SetEnvironmentVariable(Storage.OverrideVariable, originalOverride);
    }

    [Test]
    public void WithoutAnId_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => _ = Storage.SavesDirectory);
        Assert.Throws<InvalidOperationException>(() => _ = Storage.DeviceDirectory);
        Assert.Throws<InvalidOperationException>(() => _ = Storage.CacheDirectory);
        Assert.Throws<InvalidOperationException>(() => Storage.Write(Path.GetFullPath("x"), "x"u8));
    }

    // Where players' files are: a change to any of these paths loses them. Resolved without making them, among the tester's own.
    [Test]
    public void EachSystem_HasItsPlaces()
    {
        AppContext.SetData(Storage.Option, Id);
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        StorageFolders folders;
        if (OperatingSystem.IsWindows())
        {
            string local = Environment.GetEnvironmentVariable("LOCALAPPDATA")!;
            folders = new StorageFolders($@"{local}\{Id}\saves", $@"{local}\{Id}\device", $@"{local}\{Id}\cache");
        }
        else if (OperatingSystem.IsMacOS())
        {
            folders = new StorageFolders($"{home}/Library/Application Support/{Id}/saves", $"{home}/Library/Application Support/{Id}/device", $"{home}/Library/Caches/{Id}");
        }
        else if (OperatingSystem.IsIOS())
        {
            folders = new StorageFolders($"{home}/Library/Application Support/saves", $"{home}/Library/Application Support/device", $"{home}/Library/Caches/game");
        }
        else if (OperatingSystem.IsLinux())
        {
            string data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") ?? $"{home}/.local/share";
            string cache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME") ?? $"{home}/.cache";
            folders = new StorageFolders($"{data}/{Id}/saves", $"{data}/{Id}/device", $"{cache}/{Id}");
        }
        else
        {
            Assert.Ignore("the web's are its own tests' (WebStorageTests), and Android's its host's to say");
            return;
        }
        Assert.That(StorageFolders.Current, Is.EqualTo(folders));
    }

    [Test]
    public void Override_PutsEveryFolderInOne()
    {
        IgnoreOffDesktop();
        AppContext.SetData(Storage.Option, Id);
        string elsewhere = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "elsewhere"));
        Environment.SetEnvironmentVariable(Storage.OverrideVariable, elsewhere);
        Assert.That(StorageFolders.Current, Is.EqualTo(new StorageFolders(Path.Combine(elsewhere, "saves"), Path.Combine(elsewhere, "device"), Path.Combine(elsewhere, "cache"))));
    }

    [TestCase("elsewhere")]
    [TestCase("")]
    public void Override_NotAbsolute_Throws(string elsewhere)
    {
        IgnoreOffDesktop();
        // .NET unsets a variable set to nothing on some systems, where there is then none to refuse.
        Environment.SetEnvironmentVariable(Storage.OverrideVariable, elsewhere);
        if (Environment.GetEnvironmentVariable(Storage.OverrideVariable) == null)
        {
            Assert.Ignore("this system has no empty variables");
        }
        AppContext.SetData(Storage.Option, Id);
        Assert.Throws<InvalidOperationException>(() => _ = Storage.SavesDirectory);
    }

    [Test]
    public void Folders_AreMadeWhenAskedFor()
    {
        using TemporaryStorage storage = new TemporaryStorage();
        foreach (string folder in new[] { Storage.SavesDirectory, Storage.DeviceDirectory, Storage.CacheDirectory })
        {
            Assert.That(Path.IsPathFullyQualified(folder), Is.True);
            Assert.That(Directory.Exists(folder), Is.True);
        }
    }

    [Test]
    public void Write_ReplacesTheFile()
    {
        using TemporaryStorage storage = new TemporaryStorage();
        string save = Path.Combine(Storage.SavesDirectory, "slots", "one");
        Storage.Write(save, "first, and longer"u8);
        Storage.Write(save, "second"u8);
        Assert.That(File.ReadAllText(save), Is.EqualTo("second"));
        Assert.That(Directory.GetFileSystemEntries(Path.GetDirectoryName(save)!), Has.Length.EqualTo(1));
    }

    [Test]
    public void Write_ThatFails_LeavesTheOldFile()
    {
        using TemporaryStorage storage = new TemporaryStorage();
        string save = Path.Combine(Storage.SavesDirectory, "one");
        Storage.Write(save, "first"u8);
        // Nothing can be written where a folder is.
        Directory.CreateDirectory(save + Storage.PartialSuffix);
        Assert.Throws<UnauthorizedAccessException>(() => Storage.Write(save, "second"u8));
        Assert.That(File.ReadAllText(save), Is.EqualTo("first"));
    }

    [Test]
    public void Write_ThatCannotReplace_LeavesNoPartialFile()
    {
        using TemporaryStorage storage = new TemporaryStorage();
        string folder = Path.Combine(Storage.SavesDirectory, "one");
        Directory.CreateDirectory(Path.Combine(folder, "inside"));
        Assert.Catch<Exception>(() => Storage.Write(folder, "x"u8));
        Assert.That(Directory.GetFileSystemEntries(Storage.SavesDirectory), Is.EqualTo(new[] { folder }));
    }

    // As another process of the game would have it, which finishes its own.
    [Test]
    public void Write_WhileAnotherDoes_LeavesTheOthersFile()
    {
        IgnoreOffDesktop();
        using TemporaryStorage storage = new TemporaryStorage();
        string save = Path.Combine(Storage.SavesDirectory, "one");
        using (FileStream other = new FileStream(save + Storage.PartialSuffix, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            Assert.Throws<IOException>(() => Storage.Write(save, "x"u8));
            Assert.That(File.Exists(save + Storage.PartialSuffix), Is.True);
        }
    }

    [Test]
    public void Write_NotAFileInTheFolders_Throws()
    {
        using TemporaryStorage storage = new TemporaryStorage();
        string saves = Storage.SavesDirectory;
        foreach (string path in new[] { "relative", saves, Path.Combine(saves, "..", "beside"), Path.Combine(saves, "..", "..", "far"), saves + "-beside", Path.Combine(saves, "one") + Path.DirectorySeparatorChar, Path.Combine(saves, "one" + Storage.PartialSuffix) })
        {
            Assert.Throws<ArgumentException>(() => Storage.Write(path, "x"u8), path);
        }
        // A name may start with dots and still be inside.
        Storage.Write(Path.Combine(saves, "..name"), "x"u8);
    }

    [Test]
    public void TemporaryStorage_LeavesNothing()
    {
        string saves;
        using (TemporaryStorage storage = new TemporaryStorage())
        {
            saves = Storage.SavesDirectory;
        }
        Assert.That(Directory.Exists(saves), Is.False);
        Assert.Throws<InvalidOperationException>(() => _ = Storage.SavesDirectory);
    }

    private static void IgnoreOffDesktop()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
        {
            Assert.Ignore("only the desktop has the override, and two processes of one game");
        }
    }
}
