using System;
using System.Diagnostics.CodeAnalysis;
using Buckminster;
using Buckminster.Ffi;

namespace Buckminster.Tests.RefFilterT;

// The fixture the tests filter: this test assembly itself, whose types here carry the two fixture ids, one the tests opt into and one they don't, and the audiences' tags.
internal static class FixtureIds
{
    public const string Hidden = "BUCKX_Fixture_Hidden";
    public const string Opted = "BUCKX_Fixture_Opted";
}

[Experimental(FixtureIds.Hidden)]
public class FixtureHiddenType
{
    public int Value;

    public class Nested
    {
    }
}

[Experimental(FixtureIds.Opted)]
public class FixtureOptedType
{
}

[ApiAudience(ApiAudiences.Host)]
public class FixtureHostType
{
}

[ApiAudience(ApiAudiences.Binding)]
public class FixtureBindingType
{
}

// Seen only by a project holding both the host-facing API and the opted feature.
[ApiAudience(ApiAudiences.Host)]
[Experimental(FixtureIds.Opted)]
public class FixtureHostExperimentalType
{
}

public class FixtureMembers
{
    [Experimental(FixtureIds.Hidden)]
    public int HiddenField;

    public FixtureMembers()
    {
    }

    [Experimental(FixtureIds.Hidden)]
    public FixtureMembers(int value)
    {
        HiddenField = value;
    }

    [Experimental(FixtureIds.Hidden)]
    public event Action? HiddenEvent;

    [Experimental(FixtureIds.Hidden)]
    public int HiddenProperty { get; set; }

    public int PlainProperty { get; set; }

    [Experimental(FixtureIds.Hidden)]
    public void HiddenMethod()
    {
        HiddenEvent?.Invoke();
    }

    [Experimental(FixtureIds.Opted)]
    public void OptedMethod()
    {
    }

    [ApiAudience(ApiAudiences.Host)]
    public void HostMethod()
    {
    }

    public void PlainMethod()
    {
    }

    // A default of an enum type from another assembly: rewriting its constant needs that assembly resolved.
    public void PlainForeignDefault(LifecycleEvent lifecycle = LifecycleEvent.Resumed)
    {
    }

    [Experimental(FixtureIds.Hidden)]
    protected void HiddenProtectedMethod()
    {
    }

    [Experimental(FixtureIds.Hidden)]
    public class HiddenNested
    {
    }
}
