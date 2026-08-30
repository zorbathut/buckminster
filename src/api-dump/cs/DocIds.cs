// Builds the compiler's XML doc-comment IDs (T:/M:/P:/F:/E:) from reflection, so summaries can be joined back onto members. TryMemberId returns null for shapes outside its vocabulary (e.g. function pointers); DocXml.ValidateAgainst then makes any documented-but-unbuildable ID a hard error instead of a silently missing doc line.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;

namespace Buckminster.ApiDump;

internal static class DocIds
{
    public static string TypeId(Type type)
    {
        string full = type.FullName ?? throw new ApiDumpException($"type {type.Name} has no FullName; cannot build its doc id");
        return "T:" + full.Replace('+', '.');
    }

    public static string? MemberId(MemberInfo member)
    {
        string declaring = member.DeclaringType != null ? (member.DeclaringType.FullName ?? "").Replace('+', '.') : "";
        switch (member)
        {
            case FieldInfo field:
                return $"F:{declaring}.{field.Name}";
            case EventInfo eventInfo:
                return $"E:{declaring}.{eventInfo.Name}";
            case PropertyInfo property:
            {
                ParameterInfo[] indexParameters = property.GetIndexParameters();
                string? suffix = ParameterSuffix(indexParameters);
                if (suffix == null)
                {
                    return null;
                }
                return $"P:{declaring}.{property.Name}{suffix}";
            }
            case MethodBase method:
            {
                string name = method.IsConstructor ? "#ctor" : method.Name.Replace('.', '#');
                if (method is MethodInfo info && info.IsGenericMethodDefinition)
                {
                    name += "``" + info.GetGenericArguments().Length.ToString(CultureInfo.InvariantCulture);
                }
                string? suffix = ParameterSuffix(method.GetParameters());
                if (suffix == null)
                {
                    return null;
                }
                // Conversion operators disambiguate on the return type as well.
                if ((method.Name == "op_Implicit" || method.Name == "op_Explicit") && method is MethodInfo conversion)
                {
                    string? returnId = TryParamTypeId(conversion.ReturnType);
                    if (returnId == null)
                    {
                        return null;
                    }
                    suffix += "~" + returnId;
                }
                return $"M:{declaring}.{name}{suffix}";
            }
            case Type nested:
                return TypeId(nested);
            default:
                return null;
        }
    }

    /// <summary>Every doc ID this builder can construct for the whole assembly, internal members included -- the reference set DocXml validates against.</summary>
    public static HashSet<string> AllIds(Assembly assembly)
    {
        HashSet<string> ids = new HashSet<string>(StringComparer.Ordinal);
        const BindingFlags all = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        foreach (Type type in assembly.GetTypes())
        {
            if (type.FullName == null)
            {
                continue;
            }
            ids.Add(TypeId(type));
            foreach (MemberInfo member in type.GetMembers(all))
            {
                string? id = MemberId(member);
                if (id != null)
                {
                    ids.Add(id);
                }
            }
        }
        return ids;
    }

    private static string? ParameterSuffix(ParameterInfo[] parameters)
    {
        if (parameters.Length == 0)
        {
            return "";
        }
        List<string> rendered = new List<string>();
        foreach (ParameterInfo parameter in parameters)
        {
            string? id = TryParamTypeId(parameter.ParameterType);
            if (id == null)
            {
                return null;
            }
            rendered.Add(id);
        }
        return "(" + string.Join(",", rendered) + ")";
    }

    private static string? TryParamTypeId(Type type)
    {
        if (type.IsByRef)
        {
            string? inner = TryParamTypeId(type.GetElementType()!);
            return inner == null ? null : inner + "@";
        }
        if (type.IsPointer)
        {
            string? inner = TryParamTypeId(type.GetElementType()!);
            return inner == null ? null : inner + "*";
        }
        if (type.IsArray)
        {
            if (type.GetArrayRank() != 1)
            {
                return null;
            }
            string? inner = TryParamTypeId(type.GetElementType()!);
            return inner == null ? null : inner + "[]";
        }
        if (type.IsFunctionPointer)
        {
            return null;
        }
        if (type.IsGenericParameter)
        {
            string prefix = type.DeclaringMethod != null ? "``" : "`";
            return prefix + type.GenericParameterPosition.ToString(CultureInfo.InvariantCulture);
        }
        if (type.IsConstructedGenericType)
        {
            string definition = (type.GetGenericTypeDefinition().FullName ?? "").Replace('+', '.');
            int backtick = definition.IndexOf('`');
            if (backtick < 0)
            {
                return null;
            }
            List<string> arguments = new List<string>();
            foreach (Type argument in type.GenericTypeArguments)
            {
                string? id = TryParamTypeId(argument);
                if (id == null)
                {
                    return null;
                }
                arguments.Add(id);
            }
            return definition.Substring(0, backtick) + "{" + string.Join(",", arguments) + "}";
        }
        string? full = type.FullName;
        return full?.Replace('+', '.');
    }
}
