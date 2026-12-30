using NUnit.Framework;

namespace Buckminster.Tests.SharedEngine;

// Ordinary tests on the shared engine: each has a demesne of its own on its own thread, and logs.
[TestFixture]
public class DemesneTests
{
    [Test]
    public void EachTestHasItsOwn([Range(1, 50)] int copy)
    {
        using Demesne demesne = new Demesne();
        Demesne.Current = demesne;
        Log.Info($"[demesne {copy}]");
        Assert.That(Demesne.Current, Is.SameAs(demesne));
        Demesne.Current = null;
    }
}
