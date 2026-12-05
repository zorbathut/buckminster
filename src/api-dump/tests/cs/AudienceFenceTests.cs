using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Buckminster.ApiDump;
using NUnit.Framework;

namespace Buckminster.Tests;

// The audience convention (ARCHITECTURE "API audiences"): the binding-facing API (Buckminster.Ffi, Buckminster.<Module>.Ffi) and the host-facing API (Buckminster.Host) stay out of game-facing signatures, so a game sees them only by importing them. Swept over every engine assembly the API dump covers.
[TestFixture]
public class AudienceFenceTests
{
    private static bool IsBindingOrHostFacing(string? ns)
    {
        return Audience.Of(ns) != null;
    }

    [Test]
    public void Audience_MapsNamespacesToTheirAudiences()
    {
        Assert.That(Audience.Of("Buckminster.Ffi"), Is.EqualTo(Audience.Binding));
        Assert.That(Audience.Of("Buckminster.Rll.Ffi"), Is.EqualTo(Audience.Binding));
        Assert.That(Audience.Of("Buckminster.Host"), Is.EqualTo(Audience.Host));
        Assert.That(Audience.Of("Buckminster"), Is.Null);
        Assert.That(Audience.Of("Buckminster.Rhl"), Is.Null);
        Assert.That(Audience.Of("Buckminster.FfiLike"), Is.Null);
        Assert.That(Audience.Of("Buckminster.Host.Desktop"), Is.Null);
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
    public void GameFacingSignatures_NameNoBindingOrHostFacingType()
    {
        List<string> leaks = new List<string>();
        foreach ((string assemblyName, Type anchor) in Program.Assemblies)
        {
            if (assemblyName.StartsWith("Buckminster.Tests", StringComparison.Ordinal))
            {
                continue;
            }
            foreach (Type type in anchor.Assembly.GetExportedTypes().Where(type => !IsBindingOrHostFacing(type.Namespace)).OrderBy(type => type.FullName, StringComparer.Ordinal))
            {
                foreach ((string member, Type signature) in SignatureTypes(type))
                {
                    foreach (Type part in Constituents(signature).Where(part => IsBindingOrHostFacing(part.Namespace)))
                    {
                        leaks.Add($"{member} names {part.FullName}");
                    }
                }
            }
        }
        Assert.That(leaks, Is.Empty, "a game-facing member names a binding- or host-facing type; move the member into that API's namespace (an extension method in a static class there, as WindowHost and DemesneFfi do)");
    }

    [Test]
    public void TheSweepSeesBindingAndHostFacingTypes()
    {
        // Guards the sweep itself: were IsBindingOrHostFacing or the assembly list wrong, the fence test would pass vacuously.
        string[] found = Program.Assemblies.SelectMany(entry => entry.Anchor.Assembly.GetExportedTypes()).Where(type => IsBindingOrHostFacing(type.Namespace)).Select(type => type.Name).ToArray();
        Assert.That(found, Does.Contain("IPlatformWindowing"));
        Assert.That(found, Does.Contain("FfiCall"));
        Assert.That(found, Does.Contain("RidWindow"));
    }
}
