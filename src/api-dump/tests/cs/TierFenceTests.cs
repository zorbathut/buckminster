using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Buckminster.ApiDump;
using NUnit.Framework;

namespace Buckminster.Tests;

// The tier convention (ARCHITECTURE "API tiers"): the FFI tier (Buckminster.Ffi, Buckminster.<Module>.Ffi) and the host tier (Buckminster.Hosting) stay out of game-facing signatures, so a game sees them only by importing them. Swept over every engine assembly the API dump covers.
[TestFixture]
public class TierFenceTests
{
    private static bool IsTier(string? ns)
    {
        return ns == "Buckminster.Ffi" || ns == "Buckminster.Hosting" || (ns != null && ns.StartsWith("Buckminster.", StringComparison.Ordinal) && ns.EndsWith(".Ffi", StringComparison.Ordinal));
    }

    // The type and everything it's built from: generic arguments, array and pointer elements.
    private static IEnumerable<Type> Constituents(Type type)
    {
        if (type.HasElementType)
        {
            foreach (Type inner in Constituents(type.GetElementType()!))
            {
                yield return inner;
            }
            yield break;
        }
        yield return type;
        if (type.IsGenericType)
        {
            foreach (Type argument in type.GetGenericArguments())
            {
                foreach (Type inner in Constituents(argument))
                {
                    yield return inner;
                }
            }
        }
    }

    private static IEnumerable<(string Member, Type Type)> SignatureTypes(Type owner)
    {
        const BindingFlags visible = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (MemberInfo member in owner.GetMembers(visible | BindingFlags.NonPublic))
        {
            string name = $"{owner.FullName}.{member.Name}";
            switch (member)
            {
                case MethodBase method when method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly:
                    if (method is MethodInfo info)
                    {
                        yield return (name, info.ReturnType);
                    }
                    foreach (ParameterInfo parameter in method.GetParameters())
                    {
                        yield return (name, parameter.ParameterType);
                    }
                    break;
                case FieldInfo field when field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly:
                    yield return (name, field.FieldType);
                    break;
                case PropertyInfo property when (property.GetMethod?.IsPublic ?? false) || (property.SetMethod?.IsPublic ?? false):
                    yield return (name, property.PropertyType);
                    break;
                case EventInfo e when e.AddMethod?.IsPublic ?? false:
                    yield return (name, e.EventHandlerType!);
                    break;
            }
        }
    }

    [Test]
    public void GameFacingSignatures_NameNoTierType()
    {
        List<string> leaks = new List<string>();
        foreach ((string assemblyName, Type anchor) in Program.Assemblies)
        {
            if (assemblyName.StartsWith("Buckminster.Tests", StringComparison.Ordinal))
            {
                continue;
            }
            foreach (Type type in anchor.Assembly.GetExportedTypes().Where(type => !IsTier(type.Namespace)).OrderBy(type => type.FullName, StringComparer.Ordinal))
            {
                foreach ((string member, Type signature) in SignatureTypes(type))
                {
                    foreach (Type part in Constituents(signature).Where(part => IsTier(part.Namespace)))
                    {
                        leaks.Add($"{member} names {part.FullName}");
                    }
                }
            }
        }
        Assert.That(leaks, Is.Empty, "a game-facing member names an FFI- or host-tier type; move the member into the tier's namespace (an extension method in a static class there, as WindowHosting and DemesneFfi do)");
    }

    [Test]
    public void TheSweepSeesTierTypes()
    {
        // Guards the sweep itself: were IsTier or the assembly list wrong, the fence test would pass vacuously.
        string[] tiers = Program.Assemblies.SelectMany(entry => entry.Anchor.Assembly.GetExportedTypes()).Where(type => IsTier(type.Namespace)).Select(type => type.Name).ToArray();
        Assert.That(tiers, Does.Contain("IPlatformWindowing"));
        Assert.That(tiers, Does.Contain("FfiCall"));
        Assert.That(tiers, Does.Contain("RidWindow"));
    }
}
