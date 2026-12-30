using System;
using System.IO;
using System.Threading;

namespace Buckminster;

/// <summary>Where the running game keeps what it writes: three folders of its own, used with plain <see cref="System.IO"/> on every host, from any thread. They are the game's by project.xml's <c>&lt;app&gt;&lt;id&gt;</c>, which must never change once players have it: under another id a game finds none of its files. Development runs have folders of their own, so they never touch those of the installed game. Each is made when first asked for; asking needs no engine, and throws <see cref="InvalidOperationException"/> when the project has no id, and in a test that made no TemporaryStorage. Never store a folder's own path, which can differ from run to run.</summary>
public static class Storage
{
    // The runtime option the generated project glue sets (tools/lib/projectgen.py): the id, or the development one.
    internal const string Option = "Buckminster.StorageId";
    // Puts all three folders in one it names, by absolute path: for whatever runs a desktop game, an exported one included, and mustn't write among a player's files, as a test does.
    internal const string OverrideVariable = "BUCKMINSTER_STORAGE";
    // What a file being written is called until it is complete. The web never stores one (src/host-web/js/library_buckminster_storage.js).
    internal const string PartialSuffix = ".buckminster-partial";

    private static readonly Lock writing = new Lock();

    /// <summary>The folder for what should follow the player: saves, and options that suit any machine. Android backs it up to the player's Google account and moves it to a new phone, and restores it whenever the game is installed again; above 25 MB it stops backing the game up. A store's cloud saves can be pointed at it.</summary>
    public static string SavesDirectory
    {
        get { return Made(StorageFolders.Current.Saves); }
    }

    /// <summary>The folder for what suits only this machine, such as graphics options. It lasts as <see cref="SavesDirectory"/> does, but the system never copies it to another device; on iOS, which has no exports yet, it still would.</summary>
    public static string DeviceDirectory
    {
        get { return Made(StorageFolders.Current.Device); }
    }

    /// <summary>The folder for what the game can make again. Whatever is in it may be gone at any time: the system empties it when space is short, and on the web it starts empty on every visit.</summary>
    public static string CacheDirectory
    {
        get { return Made(StorageFolders.Current.Cache); }
    }

    /// <summary>Whether everything written to the saves and device folders so far is kept beyond this run, as far as the engine knows. Always true except on the web, where it is false once the browser has refused to store something, until it has stored everything. The browser stores a file shortly after it is closed, so a game there saves as it goes: one closed just before the page is can still be lost. A game that deletes an old save once it has written a new one checks this first, since the browser may refuse the new and still delete the old.</summary>
    public static bool AreKept
    {
        get { return StorageFolders.Kept(); }
    }

    /// <summary>Replaces the file at `path`, or makes it, only once the new one is complete, so a game that dies partway leaves the old one. `path` is absolute and inside one of the three folders; folders missing on the way are made. On Windows it fails while anything holds the old one open for long, the game itself included.</summary>
    public static void Write(string path, ReadOnlySpan<byte> contents)
    {
        StorageFolders folders = StorageFolders.Current;
        if (!Path.IsPathFullyQualified(path) || !folders.Contains(path) || Path.EndsInDirectorySeparator(path))
        {
            throw new ArgumentException($"'{path}' isn't an absolute path of a file inside one of the game's storage folders ({folders.Saves}, {folders.Device}, {folders.Cache})", nameof(path));
        }
        if (path.EndsWith(PartialSuffix, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"'{path}' ends in {PartialSuffix}, which is what a file not yet complete is called", nameof(path));
        }
        string full = Path.GetFullPath(path);
        string partial = full + PartialSuffix;
        // One at a time, since two writes of one file would share its partial one.
        lock (writing)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            // Outside the try: when another process of the game has it open, it is that one's to finish or delete.
            FileStream file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None);
            try
            {
                using (file)
                {
                    file.Write(contents);
                    // Onto the disk before the rename, which could otherwise get there first and, if the power fails, leave a file of nothing.
                    file.Flush(true);
                }
                Replace(partial, full);
            }
            catch
            {
                File.Delete(partial);
                throw;
            }
        }
    }

    private static void Replace(string partial, string full)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(partial, full, true);
                return;
            }
            // Windows won't replace a file that anything has open, and a virus scanner or a cloud's sync opens each new one for a moment.
            catch (Exception error) when (OperatingSystem.IsWindows() && File.Exists(full) && attempt < 20 && (error is IOException || error is UnauthorizedAccessException))
            {
                Thread.Sleep(25);
            }
        }
    }

    private static string Made(string directory)
    {
        Directory.CreateDirectory(directory);
        return directory;
    }
}
