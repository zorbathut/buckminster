using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Buckminster.ApiDump;
using NUnit.Framework;

namespace Buckminster.Tests;

// The audience convention (ARCHITECTURE "API audiences"): the binding-facing API (Buckminster.Ffi, <namespace>.Ffi) and the host-facing API (Buckminster.Host) stay out of game-facing signatures, so a game sees them only by importing them. Swept over every engine assembly the API dump covers.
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
                foreach ((MemberInfo member, Type signature) in SignatureSweep.SignatureTypes(type))
                {
                    foreach (Type part in SignatureSweep.Constituents(signature).Where(part => IsBindingOrHostFacing(part.Namespace)))
                    {
                        leaks.Add($"{type.FullName}.{member.Name} names {part.FullName}");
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
