using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using Buckminster.ApiDump;
using NUnit.Framework;

namespace Buckminster.Tests;

// A package's module, as its package.xml declares it (<module>Full.Type</module>), is constructed by every project's generated executable whose closure holds the package (tools/lib/projectgen.py), so a bad declaration would surface only as a compile error in a game's generated code. Checked here, where every engine assembly is loaded: the type is in the package's own assembly, is a module, and has the public parameterless constructor the generated code calls.
[TestFixture]
public class PackageModuleTests
{
    private static string SourceRoot()
    {
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Buckminster.slnx")))
        {
            dir = dir.Parent;
        }
        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException($"could not locate the repo root (Buckminster.slnx) above {AppContext.BaseDirectory}"), "src");
    }

    private static IEnumerable<(string Package, string Assembly, string Module)> Declarations()
    {
        // src/<module>/package.xml, as projectgen.load_packages finds them.
        foreach (string marker in Directory.GetDirectories(SourceRoot()).Select(dir => Path.Combine(dir, "package.xml")).Where(File.Exists).OrderBy(path => path, StringComparer.Ordinal))
        {
            string? module = XDocument.Load(marker).Root!.Element("module")?.Value.Trim();
            if (module == null)
            {
                continue;
            }
            string packageDir = Path.GetDirectoryName(marker)!;
            string csproj = Directory.GetFiles(Path.Combine(packageDir, "cs"), "*.csproj").Single();
            yield return (Path.GetFileName(packageDir), Path.GetFileNameWithoutExtension(csproj), module);
        }
    }

    [Test]
    public void EachDeclaredModule_IsAParameterlessModuleInItsPackagesAssembly()
    {
        List<(string Package, string Assembly, string Module)> declarations = Declarations().ToList();
        Assert.That(declarations.Select(declaration => declaration.Package), Does.Contain("gamepad"), "the sweep found no gamepad package declaring its module; it is reading the wrong tree");
        List<string> problems = new List<string>();
        foreach ((string package, string assemblyName, string module) in declarations)
        {
            (string Name, Type Anchor) dumped = Program.Assemblies.FirstOrDefault(entry => entry.Name == assemblyName);
            if (dumped.Anchor == null)
            {
                problems.Add($"{package}: its assembly {assemblyName} isn't in the API dump's Program.Assemblies, so its module can't be checked; add it there");
                continue;
            }
            Type? type = dumped.Anchor.Assembly.GetType(module);
            if (type == null || !type.IsPublic)
            {
                problems.Add($"{package}: <module>{module}</module> names no public type in {assemblyName}");
                continue;
            }
            if (!typeof(IModule).IsAssignableFrom(type) || type.IsAbstract)
            {
                problems.Add($"{package}: {module} isn't a concrete IModule");
            }
            if (type.GetConstructor(BindingFlags.Public | BindingFlags.Instance, Type.EmptyTypes) == null)
            {
                problems.Add($"{package}: {module} has no public parameterless constructor, which the generated executables call");
            }
        }
        Assert.That(problems, Is.Empty);
    }
}
