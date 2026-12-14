using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

namespace Buckminster.Tests.DecT;

// Dec's own suite is upstream's; these pin what the engine relies on from the vendored copy on every runtime it ships on (CoreCLR, and Mono in the wasm cells, interpreted, AOT and trimmed): a graph with shared references, closures, an iterator mid-run and a Dictionary survives clone and XML, and checksums the same everywhere.
[Dec.RecorderEnumerator.RecordableClosures]
public sealed class DecTestNode : Dec.IRecordable
{
    public string Name = "";
    public DecTestNode? Parent;
    // Created on first Add: Dec refuses a shared field with a non-null default.
    public List<DecTestNode>? Children;
    public int Counter;
    public float X;
    public Action? OnHit;
    public Func<int>? Probe;
    public IEnumerator<int>? Coroutine;
    public Dictionary<string, int> Scores = new Dictionary<string, int>();

    public void Record(Dec.Recorder recorder)
    {
        recorder.Record(ref Name, "name");
        recorder.Shared().Record(ref Parent, "parent");
        recorder.Shared().Record(ref Children, "children");
        recorder.Record(ref Counter, "counter");
        recorder.Record(ref X, "x");
        recorder.Record(ref OnHit, "onHit");
        recorder.Record(ref Probe, "probe");
        recorder.Record(ref Coroutine, "coroutine");
        recorder.Record(ref Scores, "scores");
    }

    public void Add(DecTestNode child)
    {
        child.Parent = this;
        Children ??= new List<DecTestNode>();
        Children.Add(child);
    }

    public void ArmClosures(int bonus)
    {
        OnHit = () => Counter += bonus;
        int captured = bonus * 2;
        Probe = () => Counter + captured;
    }

    [Dec.RecorderEnumerator.RecordableEnumerable]
    public IEnumerator<int> Count(int start)
    {
        for (int i = start; i < start + 5; ++i)
        {
            Counter += 1;
            yield return i;
        }
    }

    private static int Static42()
    {
        return 42;
    }

    public void ArmStatic()
    {
        Probe = Static42;
    }
}

[TestFixture]
public class DecVendoredTests
{
    // Process-global (Dec.Config's converter factory), set before every test since another fixture in the same process may have changed it; idempotent, and what the engine installs for the process's life, so there's nothing to tear down.
    [SetUp]
    public void SetUp()
    {
        Dec.RecorderEnumerator.Config.Setup();
    }

    private static DecTestNode Build()
    {
        DecTestNode root = new DecTestNode { Name = "root", X = 1.5f };
        DecTestNode a = new DecTestNode { Name = "a", X = 2.25f };
        DecTestNode b = new DecTestNode { Name = "b" };
        root.Add(a);
        root.Add(b);
        a.ArmClosures(3);
        a.Coroutine = a.Count(10);
        a.Coroutine.MoveNext();
        a.Coroutine.MoveNext();
        b.ArmStatic();
        root.Scores["x"] = 1;
        root.Scores["y"] = 2;
        return root;
    }

    private static List<int> Drain(IEnumerator<int> coroutine)
    {
        List<int> values = new List<int>();
        while (coroutine.MoveNext())
        {
            values.Add(coroutine.Current);
        }
        return values;
    }

    [Test]
    public void Clone_KeepsSharedReferencesInsideTheClone()
    {
        DecTestNode root = Build();
        DecTestNode clone = Dec.Recorder.Clone(root);
        Assert.That(clone, Is.Not.SameAs(root));
        Assert.That(clone.Children![0], Is.Not.SameAs(root.Children![0]));
        Assert.That(clone.Children![0].Parent, Is.SameAs(clone));
        Assert.That(clone.Children![0].Name, Is.EqualTo("a"));
        Assert.That(clone.Scores["y"], Is.EqualTo(2));
    }

    [Test]
    public void Clone_ClosuresBindToTheClone()
    {
        DecTestNode root = Build();
        DecTestNode clone = Dec.Recorder.Clone(root);
        DecTestNode a = clone.Children![0];
        int before = root.Children![0].Counter;
        a.OnHit!();
        Assert.That(a.Counter, Is.EqualTo(before + 3));
        Assert.That(root.Children![0].Counter, Is.EqualTo(before), "the original is untouched");
        Assert.That(a.Probe!(), Is.EqualTo(a.Counter + 6));
        Assert.That(clone.Children![1].Probe!(), Is.EqualTo(42));
    }

    [Test]
    public void Clone_CoroutineResumesWhereTheOriginalIs()
    {
        DecTestNode root = Build();
        DecTestNode clone = Dec.Recorder.Clone(root);
        List<int> original = Drain(root.Children![0].Coroutine!);
        List<int> cloned = Drain(clone.Children![0].Coroutine!);
        Assert.That(original, Is.EqualTo(new[] { 12, 13, 14 }));
        Assert.That(cloned, Is.EqualTo(original));
        Assert.That(clone.Children![0].Counter, Is.EqualTo(root.Children![0].Counter), "the coroutine wrote to the clone's node");
    }

    [Test]
    public void Checksum_EqualForACloneAndTheSameOnEveryRuntime()
    {
        DecTestNode root = Build();
        DecTestNode clone = Dec.Recorder.Clone(root);
        ulong checksum = Dec.Recorder.Checksum(root);
        Assert.That(Dec.Recorder.Checksum(clone), Is.EqualTo(checksum));
        clone.Children![0].X += 1f;
        Assert.That(Dec.Recorder.Checksum(clone), Is.Not.EqualTo(checksum));
        // The pin is what compares runtimes: the native and wasm cells each check against it. It moves whenever Build, the recorded type or its name changes, since Dec hashes type names.
        Assert.That(checksum.ToString("x16"), Is.EqualTo("d8351930c2216643"));
    }

    [Test]
    public void Xml_RoundTripsClosuresAndCoroutines()
    {
        DecTestNode root = Build();
        DecTestNode back = Dec.Recorder.Read<DecTestNode>(Dec.Recorder.Write(root));
        Assert.That(back.Children![0].Parent, Is.SameAs(back));
        back.Children![0].OnHit!();
        Assert.That(back.Children![0].Probe!(), Is.EqualTo(back.Children![0].Counter + 6));
        Assert.That(Drain(back.Children![0].Coroutine!), Is.EqualTo(new[] { 12, 13, 14 }));
    }

    // The framework's own enumerators are where recorder_enumerator reflects into runtime internals, which differ between CoreCLR and Mono and which trimming can remove.
    private static DecTestEnumerators CloneMidIteration(IEnumerator<int> enumerator, List<int> source)
    {
        DecTestEnumerators original = new DecTestEnumerators { Source = source, Enumerator = enumerator };
        enumerator.MoveNext();
        return Dec.Recorder.Clone(original);
    }

    [Test]
    public void Clone_ListEnumeratorResumesWhereTheOriginalIs()
    {
        List<int> source = new List<int> { 1, 2, 3 };
        DecTestEnumerators clone = CloneMidIteration(source.GetEnumerator(), source);
        Assert.That(clone.Source, Is.Not.SameAs(source));
        Assert.That(Drain(clone.Enumerator!), Is.EqualTo(new[] { 2, 3 }));
    }

    [Test]
    public void Clone_ArrayEnumeratorResumesWhereTheOriginalIs()
    {
        DecTestEnumerators clone = CloneMidIteration(((IEnumerable<int>)new[] { 10, 20, 30 }).GetEnumerator(), new List<int>());
        Assert.That(Drain(clone.Enumerator!), Is.EqualTo(new[] { 20, 30 }));
    }

    // The engine chooses browser limits for every platform as Dec loads (DecLimits).
    [Test]
    public void TheEngineChoosesBrowserLimitsEverywhere()
    {
        Assert.That(Dec.Config.GetEnvironmentLimits(), Is.EqualTo(Dec.Config.EnvironmentLimits.BrowserLimitsForced));
    }

    [Test]
    public void Clone_LinqIteratorResumesWhereTheOriginalIs()
    {
        List<int> source = new List<int> { 1, 2, 3, 4, 5, 6 };
        IEnumerator<int> linq = source.Where(value => value % 2 == 0).Select(value => value * 100).GetEnumerator();
        Assert.That(Drain(CloneMidIteration(linq, source).Enumerator!), Is.EqualTo(new[] { 400, 600 }));
    }
}

[Dec.RecorderEnumerator.RecordableClosures]
public sealed class DecTestEnumerators : Dec.IRecordable
{
    public List<int>? Source;
    public IEnumerator<int>? Enumerator;

    public void Record(Dec.Recorder recorder)
    {
        recorder.Shared().Record(ref Source, "source");
        recorder.Record(ref Enumerator, "enumerator");
    }
}
