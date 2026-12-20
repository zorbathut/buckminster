using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;

namespace Buckminster.RefFilter;

// Hides the API a project hasn't opted into from the reference assemblies it compiles against: each item tagged [Experimental(id)] with an id outside the opted set, or [ApiAudience(name)] with an audience outside the granted set, becomes internal in a copy, so the game's compiler can't see it, while the one full implementation still ships and runs. See ARCHITECTURE.md "Experimental features" and "API audiences".
internal static class Filter
{
    private const string ExperimentalAttribute = "System.Diagnostics.CodeAnalysis.ExperimentalAttribute";
    private const string AudienceAttribute = "Buckminster.Ffi.ApiAudienceAttribute";

    // The assembly at `input` with the items `opted` and `granted` don't cover made internal: its own bytes when nothing is hidden, otherwise Cecil's deterministic rewrite, so the same input and opt-ins give the same bytes. `opted` holds experimental diagnostic ids, `granted` audience names (AudienceTable's, implications already expanded by the caller). `references` is the compile's whole reference list, which the rewrite resolves the input's references through (a constant of another assembly's enum type needs its underlying type).
    public static byte[] Filtered(string input, IReadOnlySet<string> opted, IReadOnlySet<string> granted, IReadOnlyList<string> references)
    {
        string[] unknown = granted.Where(name => !AudienceTable.All.Any(entry => entry.Name == name)).Order(StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0)
        {
            throw new ArgumentException($"granted audiences {string.Join(", ", unknown)} aren't in tools/lib/audiences.py's list ({string.Join(", ", AudienceTable.All.Select(entry => entry.Name))}); the tool is older than the glue that runs it, so rebuild it");
        }
        Grant grant = new Grant(opted, granted);
        byte[] original = File.ReadAllBytes(input);
        using var resolver = new ReferenceResolver(references);
        using var module = ModuleDefinition.ReadModule(new MemoryStream(original), new ReaderParameters { ReadingMode = ReadingMode.Immediate, AssemblyResolver = resolver });
        bool hidden = false;
        foreach (TypeDefinition type in module.Types)
        {
            hidden |= HideIn(type, grant);
        }
        if (!hidden)
        {
            return original;
        }
        using var output = new MemoryStream();
        module.Write(output, new WriterParameters { DeterministicMvid = true });
        return output.ToArray();
    }

    // Writes `bytes` to `path` only when they differ from what's there, so an unchanged copy keeps its timestamp and the compile reading it stays up to date. Returns whether it wrote.
    public static bool WriteIfChanged(string path, byte[] bytes)
    {
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
        {
            return false;
        }
        string temporary = path + ".tmp";
        File.WriteAllBytes(temporary, bytes);
        File.Move(temporary, path, overwrite: true);
        return true;
    }

    // Hides `type` if it's hidden, else whatever of its members and nested types is. A hidden type's members need nothing: they're out of reach through it.
    private static bool HideIn(TypeDefinition type, Grant grant)
    {
        if (IsHidden(type, grant))
        {
            if (type.IsNested)
            {
                type.IsNestedAssembly = true;
            }
            else
            {
                type.IsNotPublic = true;
            }
            return true;
        }
        bool hidden = false;
        foreach (MethodDefinition method in type.Methods)
        {
            if (IsHidden(method, grant))
            {
                hidden |= HideMethod(method);
            }
        }
        foreach (FieldDefinition field in type.Fields)
        {
            if (IsHidden(field, grant) && (field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly))
            {
                field.IsAssembly = true;
                hidden = true;
            }
        }
        // A property or event has no accessibility of its own: its accessors carry it.
        foreach (PropertyDefinition property in type.Properties)
        {
            if (IsHidden(property, grant))
            {
                hidden |= HideMethods([property.GetMethod, property.SetMethod, .. property.OtherMethods]);
            }
        }
        foreach (EventDefinition @event in type.Events)
        {
            if (IsHidden(@event, grant))
            {
                hidden |= HideMethods([@event.AddMethod, @event.RemoveMethod, @event.InvokeMethod, .. @event.OtherMethods]);
            }
        }
        foreach (TypeDefinition nested in type.NestedTypes)
        {
            hidden |= HideIn(nested, grant);
        }
        return hidden;
    }

    private static bool HideMethods(IEnumerable<MethodDefinition?> methods)
    {
        bool hidden = false;
        foreach (MethodDefinition? method in methods)
        {
            if (method is not null)
            {
                hidden |= HideMethod(method);
            }
        }
        return hidden;
    }

    // Public and protected members become internal; protected too, since a game's subclass would otherwise still reach it.
    private static bool HideMethod(MethodDefinition method)
    {
        if (!(method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly))
        {
            return false;
        }
        method.IsAssembly = true;
        return true;
    }

    // Hidden when either tag is outside what the project holds: an experimental host-facing item needs both.
    private static bool IsHidden(ICustomAttributeProvider item, Grant grant)
    {
        foreach (CustomAttribute attribute in item.CustomAttributes)
        {
            if (attribute.ConstructorArguments.Count == 0 || attribute.ConstructorArguments[0].Value is not string name)
            {
                continue;
            }
            if (attribute.AttributeType.FullName == ExperimentalAttribute && !grant.Opted.Contains(name))
            {
                return true;
            }
            if (attribute.AttributeType.FullName == AudienceAttribute && !grant.Granted.Contains(name))
            {
                return true;
            }
        }
        return false;
    }

    // What a project holds: its opted experimental ids and its granted audiences.
    private sealed record Grant(IReadOnlySet<string> Opted, IReadOnlySet<string> Granted);
}

// Resolves an assembly by name from the compile's reference list alone: each reference assembly sits in its own project's obj/, so neither the input's directory nor the tool's holds its references, and a search anywhere else could find a different build of the same assembly.
internal sealed class ReferenceResolver : IAssemblyResolver
{
    private readonly Dictionary<string, string> paths = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly Dictionary<string, AssemblyDefinition> loaded = new Dictionary<string, AssemblyDefinition>(StringComparer.Ordinal);

    // A reference's assembly name is its file name's stem, as for every assembly MSBuild references; the first of a repeated name wins, as the compiler's does.
    public ReferenceResolver(IEnumerable<string> references)
    {
        foreach (string reference in references)
        {
            paths.TryAdd(Path.GetFileNameWithoutExtension(reference), reference);
        }
    }

    public AssemblyDefinition Resolve(AssemblyNameReference name)
    {
        return Resolve(name, new ReaderParameters());
    }

    public AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
    {
        if (loaded.TryGetValue(name.Name, out AssemblyDefinition? assembly))
        {
            return assembly;
        }
        if (!paths.TryGetValue(name.Name, out string? path))
        {
            throw new AssemblyResolutionException(name);
        }
        assembly = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { AssemblyResolver = this });
        loaded.Add(name.Name, assembly);
        return assembly;
    }

    public void Dispose()
    {
        foreach (AssemblyDefinition assembly in loaded.Values)
        {
            assembly.Dispose();
        }
        loaded.Clear();
    }
}
