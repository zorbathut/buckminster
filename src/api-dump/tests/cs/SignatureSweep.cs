using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace Buckminster.Tests;

// What the API fences sweep: the types a type's visible members name.
internal static class SignatureSweep
{
    // The type and everything it's built from: generic arguments, array and pointer elements.
    public static IEnumerable<Type> Constituents(Type type)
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

    public static IEnumerable<(MemberInfo Member, Type Type)> SignatureTypes(Type owner)
    {
        const BindingFlags visible = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (MemberInfo member in owner.GetMembers(visible | BindingFlags.NonPublic))
        {
            switch (member)
            {
                case MethodBase method when method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly:
                    if (method is MethodInfo info)
                    {
                        yield return (member, info.ReturnType);
                        if (info.IsGenericMethodDefinition)
                        {
                            foreach (Type constraint in info.GetGenericArguments().SelectMany(argument => argument.GetGenericParameterConstraints()))
                            {
                                yield return (member, constraint);
                            }
                        }
                    }
                    foreach (ParameterInfo parameter in method.GetParameters())
                    {
                        yield return (member, parameter.ParameterType);
                    }
                    break;
                case FieldInfo field when field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly:
                    yield return (member, field.FieldType);
                    break;
                case PropertyInfo property when (property.GetMethod?.IsPublic ?? false) || (property.SetMethod?.IsPublic ?? false):
                    yield return (member, property.PropertyType);
                    break;
                case EventInfo e when e.AddMethod?.IsPublic ?? false:
                    yield return (member, e.EventHandlerType!);
                    break;
            }
        }
    }

    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    // What a type's own shape names apart from its interfaces: its base type and generic constraints.
    public static IEnumerable<Type> BaseAndConstraints(Type type)
    {
        if (type.BaseType != null)
        {
            yield return type.BaseType;
        }
        if (type.IsGenericTypeDefinition)
        {
            foreach (Type constraint in type.GetGenericArguments().SelectMany(argument => argument.GetGenericParameterConstraints()))
            {
                yield return constraint;
            }
        }
    }

    // The property or event an accessor method belongs to, whose tag covers it: a tag sits there, never on the accessor.
    public static MemberInfo? Owner(MemberInfo member)
    {
        if (member is not MethodInfo { IsSpecialName: true } method || method.DeclaringType == null)
        {
            return null;
        }
        MemberInfo? property = method.DeclaringType.GetProperties(Declared).FirstOrDefault(candidate => Accessors(candidate).Contains(method));
        return property ?? method.DeclaringType.GetEvents(Declared).FirstOrDefault(candidate => Accessors(candidate).Contains(method));
    }

    // The methods that carry a member's accessibility: a method itself, or a property's or event's accessors.
    public static IEnumerable<MethodInfo> Accessors(MemberInfo member)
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

    // Why the reference filter can't hide a tagged member without breaking its type, or null when it can.
    public static string? WhyNotHideable(MemberInfo item)
    {
        Type? owner = item.DeclaringType;
        MethodInfo[] accessors = Accessors(item).ToArray();
        return item switch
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
    }

    // The repo's src/, found above the test binary.
    public static string SourceRoot()
    {
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Buckminster.slnx")))
        {
            dir = dir.Parent;
        }
        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException($"could not locate the repo root (Buckminster.slnx) above {AppContext.BaseDirectory}"), "src");
    }

    // The packages' assemblies, by name: src/<package>/cs/*.csproj beside a src/<package>/package.xml, as projectgen.load_packages finds them. What a game library compiles against; every other engine assembly reaches only hosts and tests.
    public static HashSet<string> PackageAssemblies()
    {
        return Directory.GetDirectories(SourceRoot()).Where(dir => File.Exists(Path.Combine(dir, "package.xml"))).Select(dir => Path.GetFileNameWithoutExtension(Directory.GetFiles(Path.Combine(dir, "cs"), "*.csproj").Single())).ToHashSet(StringComparer.Ordinal);
    }
}
