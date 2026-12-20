using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Buckminster;
using Buckminster.Ffi;
using Buckminster.RefFilter;
using Buckminster.Tests.RefFilterT;
using Mono.Cecil;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class RefFilterTests
{
    private static readonly HashSet<string> OptedOnly = new HashSet<string> { FixtureIds.Opted };
    private static readonly HashSet<string> NoAudiences = new HashSet<string>();

    private string directory = "";

    [SetUp]
    public void CreateDirectory()
    {
        directory = Path.Combine(TestContext.CurrentContext.WorkDirectory, "ref-filter-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
    }

    [TearDown]
    public void RemoveDirectory()
    {
        Directory.Delete(directory, recursive: true);
    }

    private static string Fixture()
    {
        return typeof(FixtureMembers).Assembly.Location;
    }

    // What a project's compile would pass: everything this test process loads from, the fixture's own references among them.
    private static List<string> References()
    {
        return ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    private static ModuleDefinition Read(byte[] bytes)
    {
        return ModuleDefinition.ReadModule(new MemoryStream(bytes));
    }

    private static TypeDefinition Type(ModuleDefinition module, Type type)
    {
        return module.GetType(type.FullName!.Replace('+', '/'));
    }

    private static MethodDefinition Method(TypeDefinition type, string name)
    {
        return type.Methods.Single(method => method.Name == name);
    }

    [Test]
    public void UnoptedType_BecomesInternal()
    {
        using ModuleDefinition module = Read(Filter.Filtered(Fixture(), OptedOnly, NoAudiences, References()));
        Assert.That(Type(module, typeof(FixtureHiddenType)).IsNotPublic, Is.True);
        Assert.That(Type(module, typeof(FixtureMembers.HiddenNested)).IsNestedAssembly, Is.True);
    }

    [Test]
    public void UnoptedMembers_BecomeInternal()
    {
        using ModuleDefinition module = Read(Filter.Filtered(Fixture(), OptedOnly, NoAudiences, References()));
        TypeDefinition members = Type(module, typeof(FixtureMembers));
        Assert.That(members.IsPublic, Is.True);
        Assert.That(Method(members, nameof(FixtureMembers.HiddenMethod)).IsAssembly, Is.True);
        Assert.That(Method(members, "HiddenProtectedMethod").IsAssembly, Is.True);
        Assert.That(members.Fields.Single(field => field.Name == nameof(FixtureMembers.HiddenField)).IsAssembly, Is.True);
        Assert.That(members.Methods.Single(method => method.IsConstructor && method.Parameters.Count == 1).IsAssembly, Is.True);
        Assert.That(Method(members, "get_" + nameof(FixtureMembers.HiddenProperty)).IsAssembly, Is.True);
        Assert.That(Method(members, "set_" + nameof(FixtureMembers.HiddenProperty)).IsAssembly, Is.True);
        Assert.That(Method(members, "add_" + nameof(FixtureMembers.HiddenEvent)).IsAssembly, Is.True);
        Assert.That(Method(members, "remove_" + nameof(FixtureMembers.HiddenEvent)).IsAssembly, Is.True);
    }

    [Test]
    public void OptedItems_StayPublic()
    {
        using ModuleDefinition module = Read(Filter.Filtered(Fixture(), OptedOnly, NoAudiences, References()));
        Assert.That(Type(module, typeof(FixtureOptedType)).IsPublic, Is.True);
        Assert.That(Method(Type(module, typeof(FixtureMembers)), nameof(FixtureMembers.OptedMethod)).IsPublic, Is.True);
    }

    // Every untagged type and member keeps its attributes, apart from the members of hidden types, which the filter leaves alone too.
    [Test]
    public void UntaggedItems_Unchanged()
    {
        using ModuleDefinition original = Read(File.ReadAllBytes(Fixture()));
        using ModuleDefinition filtered = Read(Filter.Filtered(Fixture(), OptedOnly, NoAudiences, References()));
        Dictionary<string, string> before = Attributes(original);
        Dictionary<string, string> after = Attributes(filtered);
        Assert.That(after.Keys, Is.EquivalentTo(before.Keys));
        List<string> changed = before.Keys.Where(key => before[key] != after[key]).Order(StringComparer.Ordinal).ToList();
        string members = typeof(FixtureMembers).FullName!;
        List<string> expected = new List<string>
        {
            typeof(FixtureHiddenType).FullName!,
            typeof(FixtureHostType).FullName!,
            typeof(FixtureBindingType).FullName!,
            typeof(FixtureHostExperimentalType).FullName!,
            members + "::HostMethod()",
            members + "::.ctor(System.Int32)",
            members + "::add_HiddenEvent(System.Action)",
            members + "::get_HiddenProperty()",
            members + "::HiddenField",
            members + "::HiddenMethod()",
            members + "::HiddenProtectedMethod()",
            members + "::remove_HiddenEvent(System.Action)",
            members + "::set_HiddenProperty(System.Int32)",
            members + "/HiddenNested",
        }.Order(StringComparer.Ordinal).ToList();
        Assert.That(changed, Is.EqualTo(expected));
    }

    // Each type's and member's attributes, by a name stable across the read: the type's full name, and the member's declaring type and signature.
    private static Dictionary<string, string> Attributes(ModuleDefinition module)
    {
        Dictionary<string, string> attributes = new Dictionary<string, string>();
        foreach (TypeDefinition type in module.GetTypes())
        {
            attributes.Add(type.FullName, type.Attributes.ToString());
            foreach (MethodDefinition method in type.Methods)
            {
                attributes.Add(type.FullName + "::" + method.Name + "(" + string.Join(",", method.Parameters.Select(parameter => parameter.ParameterType.FullName)) + ")", method.Attributes.ToString());
            }
            foreach (FieldDefinition field in type.Fields)
            {
                attributes.Add(type.FullName + "::" + field.Name, field.Attributes.ToString());
            }
        }
        return attributes;
    }

    // A reference assembly sits in its own project's obj/, so the fixture's enum default (PlainForeignDefault) resolves only through the references the compile passes, never beside the input or the tool.
    [Test]
    public void Filtered_ResolvesThroughTheReferences()
    {
        string copy = Path.Combine(directory, Path.GetFileName(Fixture()));
        File.Copy(Fixture(), copy);
        using ModuleDefinition module = Read(Filter.Filtered(copy, OptedOnly, NoAudiences, References()));
        Assert.That(Type(module, typeof(FixtureHiddenType)).IsNotPublic, Is.True);
        List<string> withoutCore = References().Where(path => Path.GetFileNameWithoutExtension(path) != typeof(LifecycleEvent).Assembly.GetName().Name).ToList();
        Assert.Throws<AssemblyResolutionException>(() => Filter.Filtered(copy, OptedOnly, NoAudiences, withoutCore));
    }

    // The tool takes the granted audiences as projectgen expanded them (host implies binding there), so each is granted alone here.
    [Test]
    public void AudienceItems_HiddenUnlessGranted()
    {
        using ModuleDefinition bindingOnly = Read(Filter.Filtered(Fixture(), OptedOnly, new HashSet<string> { ApiAudiences.Binding }, References()));
        Assert.That(Type(bindingOnly, typeof(FixtureBindingType)).IsPublic, Is.True);
        Assert.That(Type(bindingOnly, typeof(FixtureHostType)).IsNotPublic, Is.True);
        Assert.That(Method(Type(bindingOnly, typeof(FixtureMembers)), nameof(FixtureMembers.HostMethod)).IsAssembly, Is.True);
        using ModuleDefinition hostOnly = Read(Filter.Filtered(Fixture(), OptedOnly, new HashSet<string> { ApiAudiences.Host }, References()));
        Assert.That(Type(hostOnly, typeof(FixtureBindingType)).IsNotPublic, Is.True);
        Assert.That(Type(hostOnly, typeof(FixtureHostType)).IsPublic, Is.True);
        Assert.That(Method(Type(hostOnly, typeof(FixtureMembers)), nameof(FixtureMembers.HostMethod)).IsPublic, Is.True);
    }

    [Test]
    public void AnItemWithBothTags_SeenOnlyWithBothGranted()
    {
        HashSet<string> host = new HashSet<string> { ApiAudiences.Host };
        using ModuleDefinition both = Read(Filter.Filtered(Fixture(), OptedOnly, host, References()));
        Assert.That(Type(both, typeof(FixtureHostExperimentalType)).IsPublic, Is.True);
        using ModuleDefinition audienceOnly = Read(Filter.Filtered(Fixture(), new HashSet<string>(), host, References()));
        Assert.That(Type(audienceOnly, typeof(FixtureHostExperimentalType)).IsNotPublic, Is.True);
        using ModuleDefinition featureOnly = Read(Filter.Filtered(Fixture(), OptedOnly, NoAudiences, References()));
        Assert.That(Type(featureOnly, typeof(FixtureHostExperimentalType)).IsNotPublic, Is.True);
    }

    // The tool's caller passes audiences from the vocabulary; one outside it is a tool that drifted from its caller.
    [Test]
    public void UnknownAudience_Refused()
    {
        Assert.Throws<ArgumentException>(() => Filter.Filtered(Fixture(), OptedOnly, new HashSet<string> { "hots" }, References()));
    }

    [Test]
    public void AllOpted_ReturnsTheInputUnchanged()
    {
        HashSet<string> all = new HashSet<string> { FixtureIds.Hidden, FixtureIds.Opted };
        HashSet<string> everyAudience = new HashSet<string> { ApiAudiences.Binding, ApiAudiences.Host };
        Assert.That(Filter.Filtered(Fixture(), all, everyAudience, References()), Is.EqualTo(File.ReadAllBytes(Fixture())));
    }

    [Test]
    public void Output_Deterministic()
    {
        Assert.That(Filter.Filtered(Fixture(), OptedOnly, NoAudiences, References()), Is.EqualTo(Filter.Filtered(Fixture(), OptedOnly, NoAudiences, References())));
    }

    [Test]
    public void WriteIfChanged_SameBytes_LeavesTheFileAlone()
    {
        string path = Path.Combine(directory, "copy.dll");
        byte[] bytes = Filter.Filtered(Fixture(), OptedOnly, NoAudiences, References());
        Assert.That(Filter.WriteIfChanged(path, bytes), Is.True);
        DateTime stamp = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, stamp);
        Assert.That(Filter.WriteIfChanged(path, Filter.Filtered(Fixture(), OptedOnly, NoAudiences, References())), Is.False);
        Assert.That(File.GetLastWriteTimeUtc(path), Is.EqualTo(stamp));
        Assert.That(Filter.WriteIfChanged(path, File.ReadAllBytes(Fixture())), Is.True);
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(File.ReadAllBytes(Fixture())));
    }
}
