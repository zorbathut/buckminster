using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using Buckminster.ApiDump;
using NUnit.Framework;

namespace Buckminster.Tests;

// The experimental-feature conventions (ARCHITECTURE.md "Experimental features"), swept over every engine assembly the API dump covers. Each [Experimental] names one of its own package's current features, which the package's generated constants class holds (only a package with features has one, so a tag elsewhere fails too); each feature tags something; a tag sits only where hiding its item leaves the rest whole; and nothing visible names an experimental type of a feature it doesn't share.
[TestFixture]
public class ExperimentalFenceTests
{
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
    // tools/lib/featuregen.py's GENERATOR.
    private const string Generator = "tools/lib/featuregen.py";

    private static IEnumerable<Assembly> EngineAssemblies()
    {
        return Program.Assemblies.Where(entry => !entry.Name.StartsWith("Buckminster.Tests", StringComparison.Ordinal)).Select(entry => entry.Anchor.Assembly).Distinct().OrderBy(assembly => assembly.GetName().Name, StringComparer.Ordinal);
    }

    private static string? IdOf(MemberInfo member)
    {
        return member.GetCustomAttribute<ExperimentalAttribute>(inherit: false)?.DiagnosticId;
    }

    // A type's own tag, else the nearest declaring type's: a tag on a type covers what it declares.
    private static string? EffectiveId(Type type)
    {
        return IdOf(type) ?? (type.DeclaringType == null ? null : EffectiveId(type.DeclaringType));
    }

    private static string? EffectiveId(MemberInfo member)
    {
        return member is Type type ? EffectiveId(type) : IdOf(member) ?? (Owner(member) is MemberInfo owner ? IdOf(owner) : null) ?? (member.DeclaringType == null ? null : EffectiveId(member.DeclaringType));
    }

    // The property or event an accessor method belongs to, whose tag covers it: the tag sits there, never on the accessor.
    private static MemberInfo? Owner(MemberInfo member)
    {
        if (member is not MethodInfo { IsSpecialName: true } method || method.DeclaringType == null)
        {
            return null;
        }
        MemberInfo? property = method.DeclaringType.GetProperties(Declared).FirstOrDefault(candidate => Accessors(candidate).Contains(method));
        return property ?? method.DeclaringType.GetEvents(Declared).FirstOrDefault(candidate => Accessors(candidate).Contains(method));
    }

    // The methods that carry a member's accessibility: a method itself, or a property's or event's accessors.
    private static IEnumerable<MethodInfo> Accessors(MemberInfo member)
    {
        MethodInfo?[] methods = member switch
        {
            MethodInfo method => [method],
            PropertyInfo property => [property.GetGetMethod(nonPublic: true), property.GetSetMethod(nonPublic: true)],
            EventInfo @event => [@event.GetAddMethod(nonPublic: true), @event.GetRemoveMethod(nonPublic: true), @event.GetRaiseMethod(nonPublic: true)],
            _ => [],
        };
        return methods.OfType<MethodInfo>();
    }

    // Whether a method implements an interface member of its type, explicitly or implicitly: hidden, its API would still be in reach through the interface.
    private static bool ImplementsInterface(MethodInfo method)
    {
        Type? owner = method.DeclaringType;
        return owner != null && !owner.IsInterface && owner.GetInterfaces().Any(implemented => owner.GetInterfaceMap(implemented).TargetMethods.Contains(method));
    }

    // The IDs the assembly's generated constants class declares: its package's current features.
    private static HashSet<string> DeclaredIds(Assembly assembly)
    {
        Type[] classes = assembly.GetTypes().Where(type => type.GetCustomAttribute<GeneratedCodeAttribute>()?.Tool == Generator).ToArray();
        Assert.That(classes.Length, Is.LessThanOrEqualTo(1), $"{assembly.GetName().Name} has more than one feature constants class");
        return classes.SelectMany(type => type.GetFields(BindingFlags.Public | BindingFlags.Static)).Select(field => (string)field.GetRawConstantValue()!).ToHashSet();
    }

    private static IEnumerable<(MemberInfo Item, string Id)> Tags(Assembly assembly)
    {
        foreach (Type type in assembly.GetTypes().OrderBy(type => type.FullName, StringComparer.Ordinal))
        {
            if (IdOf(type) is string typeId)
            {
                yield return (type, typeId);
            }
            foreach (MemberInfo member in type.GetMembers(Declared).Where(member => member is not Type).OrderBy(member => member.Name, StringComparer.Ordinal))
            {
                if (IdOf(member) is string memberId)
                {
                    yield return (member, memberId);
                }
            }
        }
    }

    private static string Describe(MemberInfo item)
    {
        return item is Type type ? type.FullName! : $"{item.DeclaringType?.FullName}.{item.Name}";
    }

    [Test]
    public void EachTag_NamesACurrentFeatureOfItsOwnPackage()
    {
        List<string> strays = new List<string>();
        foreach (Assembly assembly in EngineAssemblies())
        {
            HashSet<string> declared = DeclaredIds(assembly);
            strays.AddRange(Tags(assembly).Where(tag => !declared.Contains(tag.Id)).Select(tag => $"{Describe(tag.Item)} is tagged {tag.Id}, which {assembly.GetName().Name}'s package doesn't declare"));
        }
        Assert.That(strays, Is.Empty, "tag an item with its own package's <Package>Features constant, for a feature its package.xml declares in <experimental>");
    }

    [Test]
    public void EachDeclaredFeature_TagsSomething()
    {
        List<string> unused = new List<string>();
        foreach (Assembly assembly in EngineAssemblies())
        {
            HashSet<string> used = Tags(assembly).Select(tag => tag.Id).ToHashSet();
            unused.AddRange(DeclaredIds(assembly).Where(id => !used.Contains(id)).OrderBy(id => id, StringComparer.Ordinal).Select(id => $"{assembly.GetName().Name}: {id}"));
        }
        Assert.That(unused, Is.Empty, "a declared experimental feature tags nothing; tag its items, or graduate or remove it in package.xml");
    }

    [Test]
    public void Tags_SitOnlyWhereHidingTheItemLeavesItsTypeWhole()
    {
        List<string> misplaced = new List<string>();
        foreach (Assembly assembly in EngineAssemblies())
        {
            foreach ((MemberInfo item, string id) in Tags(assembly))
            {
                Type? owner = item.DeclaringType;
                MethodInfo[] accessors = Accessors(item).ToArray();
                string? why = item switch
                {
                    Type => null,
                    _ when owner != null && owner.IsInterface => "an interface member, which every implementer must supply",
                    _ when accessors.Any(method => method.IsAbstract) => "an abstract member, which every subclass must supply",
                    _ when accessors.Any(method => method.GetBaseDefinition() != method) => "an override, which hiding would leave its base member in reach and a subclass's override unmatched",
                    _ when accessors.Any(ImplementsInterface) => "an interface member's implementation, which hiding would leave in reach through the interface",
                    FieldInfo when owner != null && owner.IsEnum => "an enum member, part of its enum's values",
                    FieldInfo field when owner != null && owner.IsValueType && !field.IsStatic => "a struct field, part of its struct's layout",
                    _ => null,
                };
                if (why != null)
                {
                    misplaced.Add($"{Describe(item)} ({id}) is {why}");
                }
            }
        }
        Assert.That(misplaced, Is.Empty, "tag the whole type instead");
    }

    // The filter hides types and members; a tag on an assembly or module would only raise the diagnostic in every project, hiding nothing.
    [Test]
    public void NoAssemblyOrModule_IsTagged()
    {
        string[] tagged = EngineAssemblies().Where(assembly => assembly.GetCustomAttribute<ExperimentalAttribute>() != null || assembly.Modules.Any(module => module.GetCustomAttribute<ExperimentalAttribute>() != null)).Select(assembly => assembly.GetName().Name!).ToArray();
        Assert.That(tagged, Is.Empty, "tag the types or members that are experimental instead");
    }

    // What a type's own shape names: its base type, interfaces and generic constraints.
    private static IEnumerable<Type> ShapeTypes(Type type)
    {
        if (type.BaseType != null)
        {
            yield return type.BaseType;
        }
        foreach (Type implemented in type.GetInterfaces())
        {
            yield return implemented;
        }
        if (type.IsGenericTypeDefinition)
        {
            foreach (Type constraint in type.GetGenericArguments().SelectMany(argument => argument.GetGenericParameterConstraints()))
            {
                yield return constraint;
            }
        }
    }

    [Test]
    public void VisibleItems_NameNoExperimentalTypeOfAnotherFeature()
    {
        List<string> leaks = new List<string>();
        foreach (Assembly assembly in EngineAssemblies())
        {
            foreach (Type type in assembly.GetExportedTypes().OrderBy(type => type.FullName, StringComparer.Ordinal))
            {
                string? typeId = EffectiveId(type);
                List<(string Where, string? Id, Type Named)> uses = ShapeTypes(type).Select(named => (type.FullName!, typeId, named)).ToList();
                uses.AddRange(SignatureSweep.SignatureTypes(type).Select(use => ($"{type.FullName}.{use.Member.Name}", EffectiveId(use.Member), use.Type)));
                foreach ((string where, string? id, Type named) in uses)
                {
                    foreach (Type part in SignatureSweep.Constituents(named))
                    {
                        string? partId = part.IsGenericParameter ? null : EffectiveId(part);
                        if (partId != null && partId != id)
                        {
                            leaks.Add($"{where} ({id ?? "settled"}) names {part.FullName} ({partId})");
                        }
                    }
                }
            }
        }
        Assert.That(leaks, Is.Empty, "a project that didn't opt into the named type's feature would see an item naming a type it can't see; tag the item with that feature too, or move it");
    }

    [Test]
    public void TheSweepSeesTheProbes()
    {
        // Guards the sweep itself: were the assembly list or the tag reading wrong, the fences would pass vacuously.
        string[] tagged = EngineAssemblies().SelectMany(assembly => Tags(assembly)).Select(tag => Describe(tag.Item)).ToArray();
        Assert.That(tagged, Does.Contain("Buckminster.ExperimentalProbe"));
        Assert.That(tagged, Does.Contain("Buckminster.Ffi.TestRootChild.ExperimentalNext"));
        Assert.That(EngineAssemblies().SelectMany(DeclaredIds), Does.Contain("BUCKX_Core_Probe"));
    }
}
