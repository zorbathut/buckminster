using System;
using System.Collections.Generic;
using System.IO;
using Mono.Cecil;

namespace Buckminster.RefFilter;

// Hides the experimental API a project hasn't opted into from the reference assemblies it compiles against: each item tagged [Experimental(id)] with an id outside the opted set becomes internal in a copy, so the game's compiler can't see it (CS0122), while the one full implementation still ships and runs. See ARCHITECTURE.md "Experimental features".
internal static class Filter
{
    private const string ExperimentalAttribute = "System.Diagnostics.CodeAnalysis.ExperimentalAttribute";

    // The assembly at `input` with the items `opted` doesn't cover made internal: its own bytes when nothing is hidden, otherwise Cecil's deterministic rewrite, so the same input and opt-ins give the same bytes.
    public static byte[] Filtered(string input, IReadOnlySet<string> opted)
    {
        byte[] original = File.ReadAllBytes(input);
        using var module = ModuleDefinition.ReadModule(new MemoryStream(original), new ReaderParameters { ReadingMode = ReadingMode.Immediate });
        bool hidden = false;
        foreach (TypeDefinition type in module.Types)
        {
            hidden |= HideIn(type, opted);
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
    private static bool HideIn(TypeDefinition type, IReadOnlySet<string> opted)
    {
        if (IsHidden(type, opted))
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
            if (IsHidden(method, opted))
            {
                hidden |= HideMethod(method);
            }
        }
        foreach (FieldDefinition field in type.Fields)
        {
            if (IsHidden(field, opted) && (field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly))
            {
                field.IsAssembly = true;
                hidden = true;
            }
        }
        // A property or event has no accessibility of its own: its accessors carry it.
        foreach (PropertyDefinition property in type.Properties)
        {
            if (IsHidden(property, opted))
            {
                hidden |= HideMethods([property.GetMethod, property.SetMethod, .. property.OtherMethods]);
            }
        }
        foreach (EventDefinition @event in type.Events)
        {
            if (IsHidden(@event, opted))
            {
                hidden |= HideMethods([@event.AddMethod, @event.RemoveMethod, @event.InvokeMethod, .. @event.OtherMethods]);
            }
        }
        foreach (TypeDefinition nested in type.NestedTypes)
        {
            hidden |= HideIn(nested, opted);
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

    private static bool IsHidden(ICustomAttributeProvider item, IReadOnlySet<string> opted)
    {
        foreach (CustomAttribute attribute in item.CustomAttributes)
        {
            if (attribute.AttributeType.FullName == ExperimentalAttribute && attribute.ConstructorArguments[0].Value is string id)
            {
                return !opted.Contains(id);
            }
        }
        return false;
    }
}
