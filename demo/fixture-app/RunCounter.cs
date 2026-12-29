using System.Collections.Generic;
using System.Linq;
using Buckminster.Scene;

namespace Buckminster.Usergame.FixtureApp;

// The node that a save keeps the count of the game's runs in, with a coroutine and a LINQ query partway through, which Dec records by reflection into what the compiler and .NET made of them.
public sealed class RunCounter : Node2D
{
    private int runs;
    private IEnumerator<int> countdown = Countdown().GetEnumerator();
    private IEnumerator<int> evens = Enumerable.Range(1, 100).Where(IsEven).GetEnumerator();

    public int Runs
    {
        get { return runs; }
    }

    // How far the coroutine and the query came, one step a run.
    public (int Countdown, int Even) Steps
    {
        get { return (countdown.Current, evens.Current); }
    }

    public void Begin()
    {
        runs++;
        countdown.MoveNext();
        evens.MoveNext();
    }

    protected override void RecordState(Dec.Recorder recorder)
    {
        base.RecordState(recorder);
        recorder.Record(ref runs, nameof(runs));
        recorder.Record(ref countdown, nameof(countdown));
        recorder.Record(ref evens, nameof(evens));
    }

    private static bool IsEven(int value)
    {
        return value % 2 == 0;
    }

    [Dec.RecorderEnumerator.RecordableEnumerable]
    private static IEnumerable<int> Countdown()
    {
        for (int left = 100; left > 0; left--)
        {
            yield return left;
        }
    }
}
