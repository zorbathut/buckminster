using System;
using System.IO;

namespace Buckminster.Tests;

/// <summary>Gives a test's game its storage (<see cref="Storage"/>): empty folders of the test's own, deleted when disposed. Without one, a test that asks for storage throws, so none can write among a player's files. The process has one storage, so a test using this is [NonParallelizable].</summary>
public sealed class TemporaryStorage : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("buckminster-storage-").FullName;
    private readonly StorageFolders? before = StorageFolders.Test;

    public TemporaryStorage()
    {
        StorageFolders.Test = StorageFolders.In(root);
    }

    public void Dispose()
    {
        StorageFolders.Test = before;
        Directory.Delete(root, true);
    }
}
