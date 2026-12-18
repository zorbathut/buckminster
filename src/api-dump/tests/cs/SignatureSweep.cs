using System;
using System.Collections.Generic;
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
}
