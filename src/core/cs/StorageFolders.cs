using System;
using System.IO;

namespace Buckminster;

// Where Storage's folders are, which players' files depend on: a change to any path here loses what they saved. What follows each system's own place is the same everywhere, so a store's cloud saves need one rule per system and no more.
internal sealed record StorageFolders(string Saves, string Device, string Cache)
{
    // What the Android host set, whose folders only the app can name (HostStorage).
    internal static StorageFolders? Host { get; set; }

    // A test's, which needs no id (TemporaryStorage).
    internal static StorageFolders? Test { get; set; }

    // Storage.AreKept's answer; a host whose files can fail to last replaces it.
    internal static Func<bool> Kept { get; set; } = () => true;

    internal static StorageFolders Current
    {
        get
        {
            if (Test != null)
            {
                return Test;
            }
            if (AppContext.GetData(Storage.Option) is not string id || id.Length == 0)
            {
                throw new InvalidOperationException("this process has no storage. A game's folders are named by its id, so give project.xml one that will never change (<app><id>com.mystudio.mygame</id></app>); a test makes a TemporaryStorage");
            }
            return For(id);
        }
    }

    internal bool Contains(string path)
    {
        string full = Path.GetFullPath(path);
        return IsInside(Saves, full) || IsInside(Device, full) || IsInside(Cache, full);
    }

    internal static StorageFolders In(string root)
    {
        return new StorageFolders(Path.Combine(root, "saves"), Path.Combine(root, "device"), Path.Combine(root, "cache"));
    }

    private static StorageFolders For(string id)
    {
        if (OperatingSystem.IsBrowser())
        {
            // The page mounts it before the project starts (src/host-web/cs/page-start.js).
            if (!Directory.Exists("/storage"))
            {
                throw new InvalidOperationException("the page never opened the game's storage: it should have before the project started (src/host-web/cs/page-start.js)");
            }
            return In("/storage") with { Cache = "/cache" };
        }
        if (OperatingSystem.IsIOS())
        {
            // The app's own container, which holds nobody else's files.
            string library = Path.Combine(Home(), "Library");
            return In(Path.Combine(library, "Application Support")) with { Cache = Path.Combine(library, "Caches", "game") };
        }
        if (OperatingSystem.IsAndroid())
        {
            return Host ?? throw new InvalidOperationException("the Android host hasn't said where the game's storage is: it does as the game starts, before any of the game's code runs");
        }
        string? elsewhere = Environment.GetEnvironmentVariable(Storage.OverrideVariable);
        if (elsewhere != null)
        {
            if (!Path.IsPathFullyQualified(elsewhere))
            {
                throw new InvalidOperationException($"{Storage.OverrideVariable} is '{elsewhere}', which isn't an absolute path");
            }
            return In(elsewhere);
        }
        // Never empty: the system says where it would be even before it exists.
        string data = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        StorageFolders folders = In(Path.Combine(data, id));
        if (OperatingSystem.IsMacOS())
        {
            return folders with { Cache = Path.Combine(Home(), "Library", "Caches", id) };
        }
        if (OperatingSystem.IsLinux())
        {
            string? caches = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
            // The standard says to pass over a relative one.
            string root = caches != null && Path.IsPathFullyQualified(caches) ? caches : Path.Combine(Home(), ".cache");
            return folders with { Cache = Path.Combine(root, id) };
        }
        return folders;
    }

    private static string Home()
    {
        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
    }

    private static bool IsInside(string folder, string full)
    {
        string relative = Path.GetRelativePath(folder, full);
        return relative != "." && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }
}
