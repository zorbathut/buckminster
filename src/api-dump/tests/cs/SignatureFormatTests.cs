using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.ApiDump;
using NUnit.Framework;

namespace Buckminster.Tests;

// Internal fixture types are fine: the renderer filters on member visibility, not type visibility.
internal static class ApiDumpFixtureExtensions
{
    public static int Doubled(this ApiDumpFixture fixture)
    {
        return fixture.Zebra * 2;
    }
}

internal sealed class ApiDumpFixture
{
    public bool Alpha { get; set; }

    public string? MaybeText { get; set; }

    public int Zebra { get; set; }

    public (int Failures, string Report) TupleReturn(IReadOnlyList<string>? maybe)
    {
        _ = maybe;
        return (0, "");
    }

    public void Defaults(int retries = 3, string? label = null)
    {
        _ = retries;
        _ = label;
    }

    public TOut Generic<TIn, TOut>(TIn input)
    {
        _ = input;
        return default!;
    }

    [Obsolete("gone")]
    public void Old()
    {
    }
}

internal static class ApiDumpFixtureOuter<T>
{
    public struct Inner
    {
    }

    public struct Pair<TSecond>
    {
    }

    public static void Take(List<Inner> items, Pair<int> pair)
    {
        _ = items;
        _ = pair;
    }
}

internal readonly struct ApiDumpFixtureValue : IEquatable<ApiDumpFixtureValue>
{
    public static bool operator ==(ApiDumpFixtureValue left, ApiDumpFixtureValue right)
    {
        _ = left;
        _ = right;
        return true;
    }

    public static bool operator !=(ApiDumpFixtureValue left, ApiDumpFixtureValue right)
    {
        return !(left == right);
    }

    public bool Equals(ApiDumpFixtureValue other)
    {
        return this == other;
    }

    public override bool Equals(object? obj)
    {
        return obj is ApiDumpFixtureValue other && this == other;
    }

    public override int GetHashCode()
    {
        return 0;
    }
}

internal enum ApiDumpFixtureFlags : ulong
{
    Low = 0,
    High = 18446744073709551615,
}

// The docs/api dump only covers shapes the engine uses today; shapes it doesn't yet (tuples, generic methods, operators, ulong enums) are pinned here.
[TestFixture]
public class SignatureFormatTests
{
    private static List<string> Members(Type type)
    {
        return SignatureFormat.TypeMembers(type, DocXml.Empty());
    }

    private static string SignatureLine(string member)
    {
        return member.Split('\n').Last();
    }

    [Test]
    public void TupleElementNamesSurviveInReturnTypes()
    {
        Assert.That(Members(typeof(ApiDumpFixture)), Does.Contain("public (int Failures, string Report) TupleReturn(IReadOnlyList<string>? maybe);"));
    }

    [Test]
    public void ParameterDefaultsAndNullabilityRender()
    {
        Assert.That(Members(typeof(ApiDumpFixture)), Does.Contain("public void Defaults(int retries = 3, string? label = null);"));
    }

    [Test]
    public void GenericMethodsRenderTheirTypeParameters()
    {
        Assert.That(Members(typeof(ApiDumpFixture)), Does.Contain("public TOut Generic<TIn, TOut>(TIn input);"));
    }

    [Test]
    public void ExtensionMethodsRenderTheirReceiver()
    {
        Assert.That(Members(typeof(ApiDumpFixtureExtensions)), Does.Contain("public static int Doubled(this ApiDumpFixture fixture);"));
    }

    [Test]
    public void SkippedNamespaceTypes_RenderQualified()
    {
        // Program.SkippedNamespaces skips compat-godot's Godot, whose Rect2I shares its name with Buckminster's.
        Assert.That(Members(typeof(Buckminster.Compat.GodotConversions)), Does.Contain("public static Rect2I ToBuckminster(this Godot.Rect2I rect);"));
        Assert.That(SignatureFormat.TypeDisplay(typeof(Godot.Vector3.Axis), null), Is.EqualTo("Godot.Vector3.Axis"));
    }

    [Test]
    public void OperatorsRenderAsOperators()
    {
        List<string> members = Members(typeof(ApiDumpFixtureValue));
        Assert.That(members, Does.Contain("public static bool operator ==(ApiDumpFixtureValue left, ApiDumpFixtureValue right);"));
        Assert.That(members, Does.Contain("public static bool operator !=(ApiDumpFixtureValue left, ApiDumpFixtureValue right);"));
    }

    [Test]
    public void ApiContractAttributesSurface()
    {
        string old = Members(typeof(ApiDumpFixture)).Single(member => SignatureLine(member) == "public void Old();");
        Assert.That(old.Split('\n'), Does.Contain("[Obsolete(\"gone\")]"));
    }

    [Test]
    public void MembersSortByNameWithinTheirBucket()
    {
        List<string> signatures = Members(typeof(ApiDumpFixture)).Select(SignatureLine).ToList();
        int alpha = signatures.FindIndex(line => line.Contains(" Alpha "));
        int maybe = signatures.FindIndex(line => line.Contains(" MaybeText "));
        int zebra = signatures.FindIndex(line => line.Contains(" Zebra "));
        Assert.That(alpha, Is.GreaterThanOrEqualTo(0));
        // Name order, not rendered-text order: bool/string/int type spellings would sort these differently.
        Assert.That(alpha, Is.LessThan(maybe));
        Assert.That(maybe, Is.LessThan(zebra));
    }

    [Test]
    public void UlongEnumsSortNumericallyWithoutOverflow()
    {
        Assert.That(Members(typeof(ApiDumpFixtureFlags)), Is.EqualTo(new[] { "Low = 0,", "High = 18446744073709551615," }));
    }

    [Test]
    public void DocIdsMatchTheCompilerShapes()
    {
        Assert.That(DocIds.MemberId(typeof(ApiDumpFixture).GetConstructor(Type.EmptyTypes)!), Is.EqualTo("M:Buckminster.Tests.ApiDumpFixture.#ctor"));
        Assert.That(DocIds.MemberId(typeof(ApiDumpFixture).GetMethod("Generic")!), Is.EqualTo("M:Buckminster.Tests.ApiDumpFixture.Generic``2(``0)"));
        Assert.That(DocIds.MemberId(typeof(ApiDumpFixture).GetMethod("TupleReturn")!), Is.EqualTo("M:Buckminster.Tests.ApiDumpFixture.TupleReturn(System.Collections.Generic.IReadOnlyList{System.String})"));
        // A type nested in a generic one takes its share of the type arguments at each level of the nesting.
        Assert.That(DocIds.MemberId(typeof(ApiDumpFixtureOuter<>).GetMethod("Take")!), Is.EqualTo("M:Buckminster.Tests.ApiDumpFixtureOuter`1.Take(System.Collections.Generic.List{Buckminster.Tests.ApiDumpFixtureOuter{`0}.Inner},Buckminster.Tests.ApiDumpFixtureOuter{`0}.Pair{System.Int32})"));
    }
}
