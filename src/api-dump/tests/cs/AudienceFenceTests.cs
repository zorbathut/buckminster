using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Buckminster.ApiDump;
using Buckminster.Ffi;
using NUnit.Framework;

namespace Buckminster.Tests;

// The API audience conventions (ARCHITECTURE "API audiences"), swept over every assembly the API dump covers. An item's audience is its [ApiAudience] tag (a type's covers what it declares); a type's tag and its namespace agree; each tag names an audience and sits where hiding its item leaves the rest whole; and nothing visible names a type its audience can't see, so a project that opted into an audience sees whole what it sees. A package's untagged API is game-facing; any other assembly (the hosts, test-support) is out of a game library's reach and is seen only by hosts and tests, which hold the host-facing API.
[TestFixture]
public class AudienceFenceTests
{
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
    // What hosts and tests hold, the frame a non-package assembly's untagged API is judged in.
    private const string NonPackageFrame = ApiAudiences.Host;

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

    // Whether API of audience `holder` may name a type of audience `target`; null is game-facing, which everyone sees and which sees only itself. An audience sees itself and the ones it implies, transitively.
    private static bool Sees(string? holder, string? target)
    {
        if (target == null || target == holder)
        {
            return true;
        }
        if (holder == null)
        {
            return false;
        }
        return AudienceTable.All.Single(entry => entry.Name == holder).Implies.Any(implied => Sees(implied, target));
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

    // The audience an item is seen with: its own tag, its accessor's property or event's, its type's; else its assembly's frame.
    private static string? HolderOf(MemberInfo member, string? frame)
    {
        return TagOf(member) ?? (SignatureSweep.Owner(member) is MemberInfo owner ? TagOf(owner) : null) ?? (member.DeclaringType == null ? null : Audience.Of(member.DeclaringType)) ?? frame;
    }

    [Test]
    public void VisibleItems_NameOnlyTypesTheirAudienceSees()
    {
        HashSet<string> packages = SignatureSweep.PackageAssemblies();
        List<string> leaks = new List<string>();
        foreach (Assembly assembly in DumpedAssemblies())
        {
            string? frame = packages.Contains(assembly.GetName().Name!) ? null : NonPackageFrame;
            foreach (Type type in assembly.GetExportedTypes().OrderBy(type => type.FullName, StringComparer.Ordinal))
            {
                string? typeHolder = Audience.Of(type) ?? frame;
                // A hidden interface in an interface's or an open class's list leaves a game unable to implement or derive from it whole; a sealed class or struct only carries it.
                IEnumerable<Type> shape = type.IsInterface || (type.IsClass && !type.IsSealed) ? SignatureSweep.BaseAndConstraints(type).Concat(type.GetInterfaces()) : SignatureSweep.BaseAndConstraints(type);
                List<(string Where, string? Holder, Type Named)> uses = shape.Select(named => (type.FullName!, typeHolder, named)).ToList();
                uses.AddRange(SignatureSweep.SignatureTypes(type).Select(use => ($"{type.FullName}.{use.Member.Name}", HolderOf(use.Member, frame), use.Type)));
                foreach ((string where, string? holder, Type named) in uses)
                {
                    foreach (Type part in SignatureSweep.Constituents(named).Where(part => !part.IsGenericParameter))
                    {
                        string? target = Audience.Of(part);
                        if (!Sees(holder, target))
                        {
                            leaks.Add($"{where} ({holder ?? "game"}-facing) names {part.FullName} ({target}-facing)");
                        }
                    }
                }
            }
        }
        Assert.That(leaks, Is.Empty, "a project granted the item's audience but not the named type's would see an item naming a type it can't see; move the member into the named type's audience (an extension method in a static class there, as WindowHost and DemesneFfi do), or tag it");
    }

    [Test]
    public void TheSweepSeesEachAudiencesTypes()
    {
        // Guards the sweep itself: were the assembly list or the tag reading wrong, the fences would pass vacuously.
        Dictionary<string, string> tagged = DumpedAssemblies().SelectMany(Tags).Where(tag => tag.Item is Type).ToDictionary(tag => ((Type)tag.Item).FullName!, tag => tag.Audience);
        Assert.That(tagged["Buckminster.Host.IPlatformWindowing"], Is.EqualTo(ApiAudiences.Host));
        Assert.That(tagged["Buckminster.Ffi.FfiCall"], Is.EqualTo(ApiAudiences.Binding));
        Assert.That(tagged["Buckminster.Os.Ffi.RidWindow"], Is.EqualTo(ApiAudiences.Binding));
        Assert.That(SignatureSweep.PackageAssemblies(), Does.Contain("Buckminster.Core").And.Not.Contain("Buckminster.Host.Desktop"));
    }
}
