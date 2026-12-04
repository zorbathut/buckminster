using System;
using System.Collections.Generic;
using Buckminster.Render;
using NUnit.Framework;

namespace Buckminster.Tests;

// Mode selection's rule, on mode sets alone: which shader of a set a request picks.
[TestFixture]
public class ModeRequestTests
{
    private static readonly IReadOnlyList<IReadOnlyList<string>> Shaders = new string[][] { [], ["lowdetail"], ["shadow"], ["shadow", "lowdetail"] };

    [Test]
    public void Select_NoModes_PicksTheShaderServingNone()
    {
        Assert.That(ModeRequest.None.Select(Shaders), Is.EqualTo(0));
    }

    [Test]
    public void Select_MandatoryMode_PicksAShaderServingIt()
    {
        Assert.That(new ModeRequest(["shadow"], []).Select(Shaders), Is.EqualTo(2));
    }

    [Test]
    public void Select_MandatoryModeNoShaderServes_PicksNone()
    {
        Assert.That(new ModeRequest(["portrait"], ["lowdetail"]).Select(Shaders), Is.EqualTo(-1));
    }

    [Test]
    public void Select_OptionalModes_PreferTheEarlierOne()
    {
        Assert.That(new ModeRequest([], ["lowdetail", "shadow"]).Select(Shaders), Is.EqualTo(3), "both optional modes served beats either alone");
        Assert.That(new ModeRequest([], ["lowdetail"]).Select(Shaders), Is.EqualTo(1));
        string[][] eitherOne = [["lowdetail"], ["shadow"]];
        Assert.That(new ModeRequest([], ["shadow", "lowdetail"]).Select(eitherOne), Is.EqualTo(1), "the earlier optional mode wins when only one can be served");
        Assert.That(new ModeRequest([], ["lowdetail", "shadow"]).Select(eitherOne), Is.EqualTo(0));
    }

    [Test]
    public void Select_AShaderServingAModeNotRequested_IsNotACandidate()
    {
        string[][] onlyShadow = [["shadow"]];
        Assert.That(ModeRequest.None.Select(onlyShadow), Is.EqualTo(-1));
    }

    [Test]
    public void Constructor_AModeNamedTwice_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => new ModeRequest(["shadow"], ["shadow"]));
        Assert.Throws<ArgumentException>(() => new ModeRequest([], ["shadow", "shadow"]));
    }

    [Test]
    public void Equals_MandatoryOrderIgnored_OptionalOrderNot()
    {
        Assert.That(new ModeRequest(["a", "b"], ["c", "d"]), Is.EqualTo(new ModeRequest(["b", "a"], ["c", "d"])));
        Assert.That(new ModeRequest(["a", "b"], ["c", "d"]).GetHashCode(), Is.EqualTo(new ModeRequest(["b", "a"], ["c", "d"]).GetHashCode()));
        Assert.That(new ModeRequest([], ["c", "d"]), Is.Not.EqualTo(new ModeRequest([], ["d", "c"])));
    }
}
