// The tool src/RefFilter.targets runs in a project's build: filters each reference assembly into the output directory (Filter), then touches the marker that the target's incremental check compares against.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Buckminster.RefFilter;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length != 6)
        {
            Console.Error.WriteLine("usage: Buckminster.RefFilter <marker> <output directory> <opted diagnostic ids, ';'-separated> <granted audiences, ';'-separated> <file listing the compile's references, one a line> <file listing the reference assemblies to filter, one a line>");
            return 2;
        }
        string marker = args[0];
        string outputDirectory = args[1];
        HashSet<string> opted = args[2].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
        HashSet<string> granted = args[3].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
        string[] references = ReadLines(args[4]);
        Directory.CreateDirectory(outputDirectory);
        foreach (string input in ReadLines(args[5]))
        {
            Filter.WriteIfChanged(Path.Combine(outputDirectory, Path.GetFileName(input)), Filter.Filtered(input, opted, granted, references));
        }
        File.WriteAllText(marker, "");
        return 0;
    }

    private static string[] ReadLines(string path)
    {
        return File.ReadAllLines(path).Where(line => line.Length > 0).ToArray();
    }
}
