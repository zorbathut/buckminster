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
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: Buckminster.RefFilter <marker> <output directory> <opted diagnostic ids, ';'-separated> <reference assembly>...");
            return 2;
        }
        string marker = args[0];
        string outputDirectory = args[1];
        HashSet<string> opted = args[2].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
        Directory.CreateDirectory(outputDirectory);
        foreach (string input in args.Skip(3))
        {
            Filter.WriteIfChanged(Path.Combine(outputDirectory, Path.GetFileName(input)), Filter.Filtered(input, opted));
        }
        File.WriteAllText(marker, "");
        return 0;
    }
}
