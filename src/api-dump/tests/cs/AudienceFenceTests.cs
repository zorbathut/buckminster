using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Buckminster.ApiDump;
using Buckminster.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// The API audience conventions (ARCHITECTURE "API audiences"), swept over every assembly the API dump covers. An item's audience is its [ApiAudience] tag (a type's covers what it declares); a type's tag and its namespace agree; each tag names an audience and sits where hiding its item leaves the rest whole; and no game-facing signature names a type of another audience, so a game sees one only by naming it.
[TestFixture]
public class AudienceFenceTests
{
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static IEnumerable<Assembly> DumpedAssemblies()
    {
        return Program.Assemblies.Select(entry => entry.Anchor.Assembly).Distinct().OrderBy(assembly => assembly.GetName().Name, StringComparer.Ordinal);
    }

    private static string? TagOf(MemberInfo item)
    {
        return item.GetCustomAttribute<ApiAudienceAttribute>(inherit: false)?.Name;
    }

    private static IEnumerable<(MemberInfo Item, string Audience)> Tags(Assembly assembly)
    {
        foreach (Type type in assembly.GetTypes().OrderBy(type => type.FullName, StringComparer.Ordinal))
        {
            if (TagOf(type) is string typeAudience)
            {
                yield return (type, typeAudience);
            }
            foreach (MemberInfo member in type.GetMembers(Declared).Where(member => member is not Type).OrderBy(member => member.Name, StringComparer.Ordinal))
            {
                if (TagOf(member) is string memberAudience)
                {
                    yield return (member, memberAudience);
                }
            }
        }
    }

    private static string Describe(MemberInfo item)
    {
        return item is Type type ? type.FullName! : $"{item.DeclaringType?.FullName}.{item.Name}";
    }

    [Test]
    public void Convention_MapsNamespacesToTheirAudiences()
    {
        Assert.That(Audience.ConventionOf("Buckminster.Ffi"), Is.EqualTo(ApiAudiences.Binding));
        Assert.That(Audience.ConventionOf("Buckminster.Rll.Ffi"), Is.EqualTo(ApiAudiences.Binding));
        Assert.That(Audience.ConventionOf("Buckminster.Host"), Is.EqualTo(ApiAudiences.Host));
        Assert.That(Audience.ConventionOf("Buckminster"), Is.Null);
        Assert.That(Audience.ConventionOf("Buckminster.Rhl"), Is.Null);
        Assert.That(Audience.ConventionOf("Buckminster.FfiLike"), Is.Null);
        Assert.That(Audience.ConventionOf("Buckminster.Host.Desktop"), Is.Null);
    }

    [Test]
    public void EachTag_NamesAnAudience()
    {
        HashSet<string> known = AudienceTable.All.Select(entry => entry.Name).ToHashSet();
        string[] strays = DumpedAssemblies().SelectMany(Tags).Where(tag => !known.Contains(tag.Audience)).Select(tag => $"{Describe(tag.Item)} is tagged '{tag.Audience}'").ToArray();
        Assert.That(strays, Is.Empty, "tag an item with one of ApiAudiences' constants (tools/lib/audiences.py lists the audiences)");
    }

    // The type-level tag is what hides a type; the namespace is where a reader looks for it, and what docs/api sections by.
    [Test]
    public void TopLevelTypes_TaggedExactlyAsTheirNamespaceSays()
    {
        List<string> mismatches = new List<string>();
        foreach (Assembly assembly in DumpedAssemblies())
        {
            foreach (Type type in assembly.GetExportedTypes().Where(type => type.DeclaringType == null).OrderBy(type => type.FullName, StringComparer.Ordinal))
            {
                string? tagged = TagOf(type);
                string? convention = Audience.ConventionOf(type.Namespace);
                if (tagged != convention)
                {
                    mismatches.Add($"{type.FullName} is tagged {tagged ?? "(none)"} in a namespace for {convention ?? "game-facing API"}");
                }
            }
        }
        Assert.That(mismatches, Is.Empty, "a type in an audience's namespace (.Ffi, Buckminster.Host) carries that audience's [ApiAudience], and a tagged type lives in its audience's namespace");
    }

    // A member's own tag carves it out of a game-facing type; inside a type that's already an audience's, it would hide nothing more.
    [Test]
    public void MemberTags_SitOnGameFacingTypes_WhereHidingTheItemLeavesItsTypeWhole()
    {
        List<string> misplaced = new List<string>();
        foreach (Assembly assembly in DumpedAssemblies())
        {
            foreach ((MemberInfo item, string audience) in Tags(assembly))
            {
                Type? owner = item.DeclaringType;
                if (owner == null)
                {
                    continue;
                }
                string? why = item switch
                {
                    _ when Audience.Of(owner) is string ownerAudience => $"inside {owner.FullName}, which is already {ownerAudience}-facing",
                    Type => $"a type nested in the game-facing {owner.FullName}, whose namespace's docs/api section is one audience's",
                    _ => SignatureSweep.WhyNotHideable(item),
                };
                if (why != null)
                {
                    misplaced.Add($"{Describe(item)} ({audience}) is {why}");
                }
            }
        }
        Assert.That(misplaced, Is.Empty, "tag the whole type instead, or move the member to an extension method in its audience's namespace");
    }

    [Test]
    public void GameFacingSignatures_NameNoTypeOfAnotherAudience()
    {
        List<string> leaks = new List<string>();
        foreach (Assembly assembly in DumpedAssemblies().Where(assembly => !assembly.GetName().Name!.StartsWith("Buckminster.Tests", StringComparison.Ordinal)))
        {
            foreach (Type type in assembly.GetExportedTypes().Where(type => Audience.Of(type) == null).OrderBy(type => type.FullName, StringComparer.Ordinal))
            {
                foreach ((MemberInfo member, Type signature) in SignatureSweep.SignatureTypes(type).Where(use => TagOf(use.Member) == null && (SignatureSweep.Owner(use.Member) is not MemberInfo owner || TagOf(owner) == null)))
                {
                    foreach (Type part in SignatureSweep.Constituents(signature).Where(part => !part.IsGenericParameter && Audience.Of(part) != null))
                    {
                        leaks.Add($"{type.FullName}.{member.Name} names {part.FullName} ({Audience.Of(part)}-facing)");
                    }
                }
            }
        }
        Assert.That(leaks, Is.Empty, "a game-facing member names a type of another audience; move the member into that audience (an extension method in a static class there, as WindowHost and DemesneFfi do), or tag it");
    }

    [Test]
    public void TheSweepSeesEachAudiencesTypes()
    {
        // Guards the sweep itself: were the assembly list or the tag reading wrong, the fences would pass vacuously.
        Dictionary<string, string> tagged = DumpedAssemblies().SelectMany(Tags).Where(tag => tag.Item is Type).ToDictionary(tag => ((Type)tag.Item).FullName!, tag => tag.Audience);
        Assert.That(tagged["Buckminster.Host.IPlatformWindowing"], Is.EqualTo(ApiAudiences.Host));
        Assert.That(tagged["Buckminster.Ffi.FfiCall"], Is.EqualTo(ApiAudiences.Binding));
        Assert.That(tagged["Buckminster.Os.Ffi.RidWindow"], Is.EqualTo(ApiAudiences.Binding));
    }
}
