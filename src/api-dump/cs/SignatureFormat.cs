// Renders types and members in C#-source spelling. Type names are namespace-free because the dump is namespace-sectioned, so they read like source under its usings.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace Buckminster.ApiDump;

internal static class SignatureFormat
{
    private static readonly Dictionary<Type, string> Keywords = new Dictionary<Type, string>
    {
        [typeof(void)] = "void",
        [typeof(bool)] = "bool",
        [typeof(byte)] = "byte",
        [typeof(sbyte)] = "sbyte",
        [typeof(short)] = "short",
        [typeof(ushort)] = "ushort",
        [typeof(int)] = "int",
        [typeof(uint)] = "uint",
        [typeof(long)] = "long",
        [typeof(ulong)] = "ulong",
        [typeof(float)] = "float",
        [typeof(double)] = "double",
        [typeof(decimal)] = "decimal",
        [typeof(char)] = "char",
        [typeof(string)] = "string",
        [typeof(object)] = "object",
        [typeof(nint)] = "nint",
        [typeof(nuint)] = "nuint",
    };

    private static readonly Dictionary<string, string> Operators = new Dictionary<string, string>
    {
        ["op_Equality"] = "==",
        ["op_Inequality"] = "!=",
        ["op_Addition"] = "+",
        ["op_Subtraction"] = "-",
        ["op_Multiply"] = "*",
        ["op_Division"] = "/",
        ["op_Modulus"] = "%",
        ["op_LessThan"] = "<",
        ["op_GreaterThan"] = ">",
        ["op_LessThanOrEqual"] = "<=",
        ["op_GreaterThanOrEqual"] = ">=",
        ["op_BitwiseAnd"] = "&",
        ["op_BitwiseOr"] = "|",
        ["op_ExclusiveOr"] = "^",
        ["op_OnesComplement"] = "~",
        ["op_LogicalNot"] = "!",
        ["op_UnaryNegation"] = "-",
        ["op_UnaryPlus"] = "+",
    };

    private static readonly NullabilityInfoContext Nullability = new NullabilityInfoContext();

    // Attributes that are caller-visible obligations; everything else is filtered as noise.
    private static readonly Dictionary<string, string> ApiAttributes = new Dictionary<string, string>
    {
        ["System.ObsoleteAttribute"] = "Obsolete",
        ["System.Diagnostics.CodeAnalysis.RequiresUnreferencedCodeAttribute"] = "RequiresUnreferencedCode",
        ["System.Diagnostics.CodeAnalysis.ExperimentalAttribute"] = "Experimental",
    };

    /// <summary>The sort/display name of a type: nested dotted, generic arity as angle brackets.</summary>
    public static string TypeDisplayName(Type type)
    {
        string name = StripArity(type.Name);
        if (type.IsGenericTypeDefinition)
        {
            name += "<" + string.Join(", ", type.GetGenericArguments().Select(argument => argument.Name)) + ">";
        }
        for (Type? outer = type.DeclaringType; outer != null; outer = outer.DeclaringType)
        {
            name = StripArity(outer.Name) + "." + name;
        }
        return name;
    }

    public static string TypeDeclaration(Type type, DocXml docs)
    {
        string text;
        if (typeof(MulticastDelegate).IsAssignableFrom(type))
        {
            MethodInfo invoke = type.GetMethod("Invoke") ?? throw new ApiDumpException($"delegate type {type.FullName} has no Invoke method");
            text = $"public delegate {TypeDisplay(invoke.ReturnType, Nullability.Create(invoke.ReturnParameter))} {TypeDisplayName(type)}({ParameterList(invoke.GetParameters())});";
        }
        else if (type.IsEnum)
        {
            Type underlying = Enum.GetUnderlyingType(type);
            string suffix = underlying == typeof(int) ? "" : $" : {TypeDisplay(underlying, null)}";
            text = $"public enum {TypeDisplayName(type)}{suffix}";
        }
        else
        {
            List<string> words = new List<string> { "public" };
            if (type.IsInterface)
            {
                words.Add("interface");
            }
            else if (type.IsValueType)
            {
                if (type.GetCustomAttributes().Any(attribute => attribute.GetType().FullName == "System.Runtime.CompilerServices.IsReadOnlyAttribute"))
                {
                    words.Add("readonly");
                }
                words.Add("struct");
            }
            else
            {
                if (type.IsAbstract && type.IsSealed)
                {
                    words.Add("static");
                }
                else if (type.IsAbstract)
                {
                    words.Add("abstract");
                }
                else if (type.IsSealed)
                {
                    words.Add("sealed");
                }
                words.Add("class");
            }
            words.Add(TypeDisplayName(type));
            List<string> bases = new List<string>();
            if (type.BaseType != null && type.BaseType != typeof(object) && type.BaseType != typeof(ValueType))
            {
                bases.Add(TypeDisplay(type.BaseType, null));
            }
            // Direct interfaces only, as source reads; reflection flattens inherited ones in.
            IEnumerable<Type> inheritedInterfaces = type.BaseType?.GetInterfaces() ?? Array.Empty<Type>();
            foreach (Type implemented in type.GetInterfaces().Except(inheritedInterfaces).Where(implemented => implemented.IsPublic).OrderBy(implemented => implemented.Name, StringComparer.Ordinal))
            {
                bases.Add(TypeDisplay(implemented, null));
            }
            text = string.Join(" ", words) + (bases.Count > 0 ? " : " + string.Join(", ", bases) : "");
        }
        return Decorate(text, docs.SummaryFor(DocIds.TypeId(type)), type);
    }

    public static List<string> TypeMembers(Type type, DocXml docs)
    {
        List<string> members = new List<string>();
        if (typeof(MulticastDelegate).IsAssignableFrom(type))
        {
            return members;
        }
        if (type.IsEnum)
        {
            // Value order, since the discriminant is the stable contract; name as tie-break for duplicates. Decimal covers every underlying type, ulong's high range included.
            foreach (FieldInfo field in type.GetFields(BindingFlags.Public | BindingFlags.Static).OrderBy(field => Convert.ToDecimal(field.GetRawConstantValue(), CultureInfo.InvariantCulture)).ThenBy(field => field.Name, StringComparer.Ordinal))
            {
                string value = Convert.ToString(field.GetRawConstantValue(), CultureInfo.InvariantCulture) ?? "";
                members.Add(Decorate($"{field.Name} = {value},", docs.SummaryFor(DocIds.MemberId(field)), field));
            }
            return members;
        }
        List<(int Bucket, string Name, string Text)> collected = new List<(int, string, string)>();
        const BindingFlags declared = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        foreach (FieldInfo field in type.GetFields(declared))
        {
            if (IsVisible(field.IsPublic, field.IsFamily, field.IsFamilyOrAssembly) && !IsCompilerGenerated(field))
            {
                collected.Add((field.IsLiteral ? 0 : 1, field.Name, RenderField(field, type, docs)));
            }
        }
        foreach (ConstructorInfo constructor in type.GetConstructors(declared & ~BindingFlags.Static))
        {
            if (IsVisible(constructor.IsPublic, constructor.IsFamily, constructor.IsFamilyOrAssembly) && !IsCompilerGenerated(constructor))
            {
                collected.Add((2, StripArity(type.Name), RenderConstructor(constructor, type, docs)));
            }
        }
        foreach (PropertyInfo property in type.GetProperties(declared))
        {
            bool visible = (property.GetMethod != null && property.GetMethod.IsPublicOrProtected()) || (property.SetMethod != null && property.SetMethod.IsPublicOrProtected());
            if (visible && !IsCompilerGenerated(property))
            {
                collected.Add((3, property.Name, RenderProperty(property, type, docs)));
            }
        }
        foreach (EventInfo eventInfo in type.GetEvents(declared))
        {
            MethodInfo? add = eventInfo.AddMethod;
            if (add != null && add.IsPublicOrProtected() && !IsCompilerGenerated(eventInfo))
            {
                collected.Add((4, eventInfo.Name, RenderEvent(eventInfo, type, docs)));
            }
        }
        foreach (MethodInfo method in type.GetMethods(declared))
        {
            if (!method.IsPublicOrProtected() || IsCompilerGenerated(method))
            {
                continue;
            }
            // Accessors and event adders/removers render as their property/event; operators are the special names that survive.
            if (method.IsSpecialName && !method.Name.StartsWith("op_", StringComparison.Ordinal))
            {
                continue;
            }
            collected.Add((5, method.Name, RenderMethod(method, type, docs)));
        }
        // Reflection order is unguaranteed and source reorders must not churn the dump. Name before signature keeps a member in place when its type changes; the signature line, not the doc-prefixed text, so a doc edit can't reorder.
        foreach ((int _, string _, string text) in collected.OrderBy(entry => entry.Bucket).ThenBy(entry => entry.Name, StringComparer.Ordinal).ThenBy(entry => entry.Text.Split('\n').Last(), StringComparer.Ordinal))
        {
            members.Add(text);
        }
        return members;
    }

    private static bool IsPublicOrProtected(this MethodBase method)
    {
        return method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly;
    }

    private static bool IsVisible(bool isPublic, bool isFamily, bool isFamilyOrAssembly)
    {
        return isPublic || isFamily || isFamilyOrAssembly;
    }

    private static bool IsCompilerGenerated(MemberInfo member)
    {
        return member.GetCustomAttribute<CompilerGeneratedAttribute>() != null;
    }

    private static string WithDocLine(string text, string? docLine)
    {
        if (docLine == null)
        {
            return text;
        }
        return $"/// {docLine}\n{text}";
    }

    /// <summary>Doc line, then API-contract attribute lines, then the declaration.</summary>
    private static string Decorate(string text, string? docLine, MemberInfo member)
    {
        List<string> lines = new List<string>();
        foreach (CustomAttributeData data in member.GetCustomAttributesData())
        {
            if (ApiAttributes.TryGetValue(data.AttributeType.FullName ?? "", out string? shortName))
            {
                List<string> arguments = new List<string>();
                foreach (CustomAttributeTypedArgument argument in data.ConstructorArguments)
                {
                    if (argument.Value is string message)
                    {
                        arguments.Add("\"" + message.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"");
                    }
                }
                lines.Add(arguments.Count > 0 ? $"[{shortName}({string.Join(", ", arguments)})]" : $"[{shortName}]");
            }
        }
        lines.Add(text);
        return WithDocLine(string.Join("\n", lines), docLine);
    }

    private static bool IsValueTuple(Type type)
    {
        return type.IsGenericType && (type.GetGenericTypeDefinition().FullName ?? "").StartsWith("System.ValueTuple`", StringComparison.Ordinal);
    }

    /// <summary>TypeDisplay, plus tuple element names from TupleElementNamesAttribute when present; only the outermost tuple's names are rendered.</summary>
    private static string TypeDisplayNamedTuples(Type type, NullabilityInfo? nullability, ICustomAttributeProvider source)
    {
        if (IsValueTuple(type))
        {
            TupleElementNamesAttribute? names = source.GetCustomAttributes(typeof(TupleElementNamesAttribute), false).OfType<TupleElementNamesAttribute>().FirstOrDefault();
            Type[] arguments = type.GetGenericArguments();
            if (names != null && names.TransformNames.Count >= arguments.Length)
            {
                NullabilityInfo[]? argumentInfo = nullability != null && nullability.GenericTypeArguments.Length == arguments.Length ? nullability.GenericTypeArguments : null;
                List<string> elements = new List<string>();
                for (int index = 0; index < arguments.Length; index += 1)
                {
                    string element = TypeDisplay(arguments[index], argumentInfo?[index]);
                    string? elementName = names.TransformNames[index];
                    elements.Add(elementName != null ? $"{element} {elementName}" : element);
                }
                return "(" + string.Join(", ", elements) + ")";
            }
        }
        return TypeDisplay(type, nullability);
    }

    private static string Visibility(bool isPublic, bool isFamily, bool isFamilyOrAssembly)
    {
        if (isPublic)
        {
            return "public";
        }
        if (isFamilyOrAssembly)
        {
            return "protected internal";
        }
        if (isFamily)
        {
            return "protected";
        }
        throw new ApiDumpException("visibility keyword requested for a member that is neither public nor protected");
    }

    private static string RenderField(FieldInfo field, Type declaringType, DocXml docs)
    {
        List<string> words = new List<string> { Visibility(field.IsPublic, field.IsFamily, field.IsFamilyOrAssembly) };
        string tail = ";";
        if (field.IsLiteral)
        {
            words.Add("const");
            tail = $" = {FormatValue(field.GetRawConstantValue(), field.FieldType)};";
        }
        else
        {
            if (field.IsStatic)
            {
                words.Add("static");
            }
            if (field.IsInitOnly)
            {
                words.Add("readonly");
            }
        }
        words.Add(TypeDisplayNamedTuples(field.FieldType, Nullability.Create(field), field));
        words.Add(field.Name);
        return Decorate(string.Join(" ", words) + tail, docs.SummaryFor(DocIds.MemberId(field)), field);
    }

    private static string RenderConstructor(ConstructorInfo constructor, Type declaringType, DocXml docs)
    {
        string visibility = Visibility(constructor.IsPublic, constructor.IsFamily, constructor.IsFamilyOrAssembly);
        string text = $"{visibility} {StripArity(declaringType.Name)}({ParameterList(constructor.GetParameters())});";
        return Decorate(text, docs.SummaryFor(DocIds.MemberId(constructor)), constructor);
    }

    private static string RenderProperty(PropertyInfo property, Type declaringType, DocXml docs)
    {
        // The most-visible accessor carries the property's declared visibility.
        MethodInfo? primaryCandidate = property.GetMethod != null && property.GetMethod.IsPublicOrProtected() ? property.GetMethod : property.SetMethod;
        MethodInfo primary = primaryCandidate ?? throw new ApiDumpException($"property {property.Name} has no visible accessor");
        List<string> words = new List<string>();
        if (!declaringType.IsInterface)
        {
            words.Add(Visibility(primary.IsPublic, primary.IsFamily, primary.IsFamilyOrAssembly));
            if (primary.IsStatic)
            {
                words.Add("static");
            }
        }
        words.Add(TypeDisplayNamedTuples(property.PropertyType, Nullability.Create(property), property));
        ParameterInfo[] indexParameters = property.GetIndexParameters();
        if (indexParameters.Length > 0)
        {
            words.Add($"this[{ParameterList(indexParameters)}]");
        }
        else
        {
            words.Add(property.Name);
        }
        List<string> accessors = new List<string>();
        if (property.GetMethod != null && property.GetMethod.IsPublicOrProtected())
        {
            accessors.Add("get;");
        }
        if (property.SetMethod != null && property.SetMethod.IsPublicOrProtected())
        {
            accessors.Add("set;");
        }
        string text = string.Join(" ", words) + " { " + string.Join(" ", accessors) + " }";
        return Decorate(text, docs.SummaryFor(DocIds.MemberId(property)), property);
    }

    private static string RenderEvent(EventInfo eventInfo, Type declaringType, DocXml docs)
    {
        MethodInfo add = eventInfo.AddMethod ?? throw new ApiDumpException($"event {eventInfo.Name} has no add method");
        List<string> words = new List<string>();
        if (!declaringType.IsInterface)
        {
            words.Add(Visibility(add.IsPublic, add.IsFamily, add.IsFamilyOrAssembly));
            if (add.IsStatic)
            {
                words.Add("static");
            }
        }
        words.Add("event");
        words.Add(TypeDisplay(eventInfo.EventHandlerType ?? typeof(Delegate), Nullability.Create(eventInfo)));
        words.Add(eventInfo.Name + ";");
        return Decorate(string.Join(" ", words), docs.SummaryFor(DocIds.MemberId(eventInfo)), eventInfo);
    }

    private static string RenderMethod(MethodInfo method, Type declaringType, DocXml docs)
    {
        List<string> words = new List<string>();
        if (!declaringType.IsInterface)
        {
            words.Add(Visibility(method.IsPublic, method.IsFamily, method.IsFamilyOrAssembly));
            if (method.IsStatic)
            {
                words.Add("static");
            }
            if (method.IsAbstract)
            {
                words.Add("abstract");
            }
            else if (method.GetBaseDefinition() != method)
            {
                if (method.IsFinal)
                {
                    words.Add("sealed");
                }
                words.Add("override");
            }
            else if (method.IsVirtual && !method.IsFinal)
            {
                words.Add("virtual");
            }
        }
        string returnDisplay = TypeDisplayNamedTuples(method.ReturnType, Nullability.Create(method.ReturnParameter), method.ReturnParameter);
        string name = method.Name;
        if (name.StartsWith("op_", StringComparison.Ordinal))
        {
            if (name == "op_Implicit" || name == "op_Explicit")
            {
                string kind = name == "op_Implicit" ? "implicit" : "explicit";
                return Decorate($"public static {kind} operator {returnDisplay}({ParameterList(method.GetParameters())});", docs.SummaryFor(DocIds.MemberId(method)), method);
            }
            // Unknown operator names render raw rather than being dropped.
            name = Operators.TryGetValue(name, out string? symbol) ? $"operator {symbol}" : name;
        }
        if (method.IsGenericMethodDefinition)
        {
            name += "<" + string.Join(", ", method.GetGenericArguments().Select(argument => argument.Name)) + ">";
        }
        words.Add(returnDisplay);
        string constraints = method.IsGenericMethodDefinition ? Constraints(method.GetGenericArguments()) : "";
        // An extension method shows its receiver as C# declares it.
        string receiver = method.IsDefined(typeof(System.Runtime.CompilerServices.ExtensionAttribute), false) ? "this " : "";
        words.Add($"{name}({receiver}{ParameterList(method.GetParameters())}){constraints};");
        return Decorate(string.Join(" ", words), docs.SummaryFor(DocIds.MemberId(method)), method);
    }

    // The where clauses of a generic method's type parameters, so adding or dropping a constraint shows in the dump. Reflection encodes `unmanaged` as a struct constraint plus IsUnmanagedAttribute, and both it and `struct` as a ValueType type constraint, which the keyword already says.
    private static string Constraints(Type[] arguments)
    {
        StringBuilder clauses = new StringBuilder();
        foreach (Type argument in arguments)
        {
            List<string> parts = new List<string>();
            GenericParameterAttributes flags = argument.GenericParameterAttributes;
            bool unmanaged = argument.GetCustomAttributes(false).Any(attribute => attribute.GetType().FullName == "System.Runtime.CompilerServices.IsUnmanagedAttribute");
            bool valueType = (flags & GenericParameterAttributes.NotNullableValueTypeConstraint) != 0;
            if (unmanaged)
            {
                parts.Add("unmanaged");
            }
            else if (valueType)
            {
                parts.Add("struct");
            }
            else if ((flags & GenericParameterAttributes.ReferenceTypeConstraint) != 0)
            {
                parts.Add("class");
            }
            foreach (Type constraint in argument.GetGenericParameterConstraints())
            {
                if (valueType && constraint.FullName == "System.ValueType")
                {
                    continue;
                }
                parts.Add(TypeDisplayName(constraint));
            }
            if (!valueType && (flags & GenericParameterAttributes.DefaultConstructorConstraint) != 0)
            {
                parts.Add("new()");
            }
            if (parts.Count > 0)
            {
                clauses.Append($" where {argument.Name} : {string.Join(", ", parts)}");
            }
        }
        return clauses.ToString();
    }

    private static string ParameterList(ParameterInfo[] parameters)
    {
        List<string> rendered = new List<string>();
        foreach (ParameterInfo parameter in parameters)
        {
            List<string> words = new List<string>();
            Type parameterType = parameter.ParameterType;
            if (parameterType.IsByRef)
            {
                words.Add(parameter.IsOut ? "out" : parameter.IsIn ? "in" : "ref");
                parameterType = parameterType.GetElementType()!;
            }
            else if (parameter.GetCustomAttribute<ParamArrayAttribute>() != null)
            {
                words.Add("params");
            }
            words.Add(TypeDisplayNamedTuples(parameterType, Nullability.Create(parameter), parameter));
            words.Add(parameter.Name ?? "_");
            string text = string.Join(" ", words);
            if (parameter.HasDefaultValue)
            {
                text += $" = {FormatValue(parameter.DefaultValue, parameterType)}";
            }
            rendered.Add(text);
        }
        return string.Join(", ", rendered);
    }

    /// <summary>C#-source spelling of a type, with nullability annotations where the compiler recorded them.</summary>
    public static string TypeDisplay(Type type, NullabilityInfo? nullability)
    {
        if (type.IsByRef)
        {
            return TypeDisplay(type.GetElementType()!, nullability);
        }
        if (type.IsArray)
        {
            return TypeDisplay(type.GetElementType()!, nullability?.ElementType) + "[]" + NullableSuffix(type, nullability);
        }
        if (type.IsPointer)
        {
            return TypeDisplay(type.GetElementType()!, null) + "*";
        }
        Type? underlying = Nullable.GetUnderlyingType(type);
        if (underlying != null)
        {
            return TypeDisplay(underlying, null) + "?";
        }
        if (Keywords.TryGetValue(type, out string? keyword))
        {
            return keyword + NullableSuffix(type, nullability);
        }
        if (type.IsGenericParameter)
        {
            return type.Name;
        }
        if (type.IsGenericType)
        {
            Type[] arguments = type.GetGenericArguments();
            NullabilityInfo[]? argumentInfo = nullability != null && nullability.GenericTypeArguments.Length == arguments.Length ? nullability.GenericTypeArguments : null;
            List<string> renderedArguments = new List<string>();
            for (int index = 0; index < arguments.Length; index += 1)
            {
                renderedArguments.Add(TypeDisplay(arguments[index], argumentInfo?[index]));
            }
            if (IsValueTuple(type))
            {
                return "(" + string.Join(", ", renderedArguments) + ")" + NullableSuffix(type, nullability);
            }
            return SkippedQualifier(type) + StripArity(type.Name) + "<" + string.Join(", ", renderedArguments) + ">" + NullableSuffix(type, nullability);
        }
        return SkippedQualifier(type) + StripArity(type.Name) + NullableSuffix(type, nullability);
    }

    // A type of a skipped namespace has no listing in the dump to resolve a bare name against, and may share it with a dumped type, so it's named in full: its namespace and, for a nested type, its declaring types.
    private static string SkippedQualifier(Type type)
    {
        if (!Program.IsSkipped(type.Assembly.GetName().Name ?? "", type.Namespace))
        {
            return "";
        }
        string qualifier = "";
        for (Type? outer = type.DeclaringType; outer != null; outer = outer.DeclaringType)
        {
            qualifier = StripArity(outer.Name) + "." + qualifier;
        }
        return type.Namespace + "." + qualifier;
    }

    private static string NullableSuffix(Type type, NullabilityInfo? nullability)
    {
        if (nullability != null && !type.IsValueType && nullability.ReadState == NullabilityState.Nullable)
        {
            return "?";
        }
        return "";
    }

    private static string StripArity(string name)
    {
        int backtick = name.IndexOf('`');
        return backtick < 0 ? name : name.Substring(0, backtick);
    }

    private static string FormatValue(object? value, Type type)
    {
        if (value == null)
        {
            return type.IsValueType && Nullable.GetUnderlyingType(type) == null ? "default" : "null";
        }
        if (type.IsEnum)
        {
            string? name = Enum.GetName(type, value);
            return name != null ? $"{StripArity(type.Name)}.{name}" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        }
        if (value is string text)
        {
            return "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }
        if (value is char character)
        {
            return $"'{character}'";
        }
        if (value is bool flag)
        {
            return flag ? "true" : "false";
        }
        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    }
}
