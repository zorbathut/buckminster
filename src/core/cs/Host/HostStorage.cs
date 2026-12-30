using System;
using Buckminster.Ffi;

namespace Buckminster.Host;

/// <summary>What a host says of the game's storage (<see cref="Storage"/>) where the engine can't know it: Android, whose folders the app alone can name, and the web, whose browser may refuse to keep files.</summary>
[ApiAudience(ApiAudiences.Host)]
public static class HostStorage
{
    /// <summary>Makes these, by absolute path, the folders <see cref="Storage"/> names for a game with an id, before any of the game's code runs. For Android alone: elsewhere the engine knows them.</summary>
    public static void SetDirectories(string saves, string device, string cache)
    {
        StorageFolders.Host = new StorageFolders(saves, device, cache);
    }

    /// <summary>Makes `kept` answer <see cref="Storage.AreKept"/>, which any thread may ask.</summary>
    public static void SetKept(Func<bool> kept)
    {
        StorageFolders.Kept = kept;
    }
}
