using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.Versioning;

namespace Buckminster.Host.Android;

// The game's own files, out of the app's package, where they are one archive that nothing opens as files (tools/lib/androidapp.py), and into a folder of the app's private storage, so a game reads them as on every host. Unpacked at the first start with new content, which takes its space twice from then on, and only read by those after.
// Windows has no such file modes; the tests run on the others.
[UnsupportedOSPlatform("windows")]
internal static class ContentUnpacked
{
    private const string PartialSuffix = ".partial";
    private const UnixFileMode ReadFile = UnixFileMode.UserRead;
    private const UnixFileMode ReadDirectory = UnixFileMode.UserRead | UnixFileMode.UserExecute;
    private const UnixFileMode WriteDirectory = ReadDirectory | UnixFileMode.UserWrite;

    /// <summary>The folder under `root` holding the archive whose content `digest` names, unpacked there unless an earlier start did. Everything else in `root`, an earlier content's folder or one that an app killed at it left half done, is deleted. Read-only, as on the hosts that read the files where they were installed, so a game can't change its own for good by mistake.</summary>
    public static string Prepare(string root, string digest, Func<Stream> openArchive)
    {
        string folder = Path.Combine(root, digest);
        Directory.CreateDirectory(root);
        foreach (string other in Directory.GetDirectories(root))
        {
            if (other != folder)
            {
                Delete(other);
            }
        }
        if (Directory.Exists(folder))
        {
            return folder;
        }
        string partial = folder + PartialSuffix;
        try
        {
            Directory.CreateDirectory(partial);
            using (Stream archive = openArchive())
            {
                ZipFile.ExtractToDirectory(archive, partial);
            }
            // Before the name says that they are whole, or a device that dies soon after could keep the name and lose what is in the files.
            FlushFiles(partial);
        }
        catch (IOException failure)
        {
            // What did fit would only be in the way of the player's making room.
            Delete(partial);
            throw new IOException($"the game's files couldn't be unpacked into {root}; the device may be out of space: {failure.Message}", failure);
        }
        SetReadOnly(partial);
        // Named only once whole, so a folder of that name always is. Renaming one needs it writable.
        File.SetUnixFileMode(partial, WriteDirectory);
        Directory.Move(partial, folder);
        File.SetUnixFileMode(folder, ReadDirectory);
        return folder;
    }

    private static void FlushFiles(string directory)
    {
        foreach (string path in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
        {
            using FileStream file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
            file.Flush(true);
        }
    }

    private static void SetReadOnly(string directory)
    {
        foreach (string file in Directory.GetFiles(directory))
        {
            File.SetUnixFileMode(file, ReadFile);
        }
        foreach (string child in Directory.GetDirectories(directory))
        {
            SetReadOnly(child);
        }
        File.SetUnixFileMode(directory, ReadDirectory);
    }

    private static void Delete(string directory)
    {
        SetWritable(directory);
        Directory.Delete(directory, true);
    }

    private static void SetWritable(string directory)
    {
        File.SetUnixFileMode(directory, WriteDirectory);
        foreach (string child in Directory.GetDirectories(directory))
        {
            SetWritable(child);
        }
    }
}
