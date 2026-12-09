using System;
using System.Collections.Generic;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class UiUserValueTests : UiInputFixture
{
    // A value with a settable clock, logging both channels as "user v r" and "changed v origin".
    private sealed class Rig
    {
        public Rig(bool controlled)
        {
            Value = new UserValue<int>(0, () => Now, value => value, apply => apply());
            Value.Controlled = controlled;
            Value.UserChanged = (value, revision) => Log.Add($"user {value} r{revision}");
            Value.Changed = (value, origin) => Log.Add($"changed {value} {origin}");
        }

        public double? Now { get; set; } = 0;

        public UserValue<int> Value { get; }

        public List<string> Log { get; } = new List<string>();
    }

    [Test]
    public void AppWrites_NeverRaiseTheUserChannel()
    {
        Rig rig = new Rig(controlled: false);
        rig.Value.Value = 5;
        rig.Value.Value = 5;
        rig.Value.Propose(7);
        Assert.That(rig.Log, Is.EqualTo(new[] { "changed 5 App", "changed 7 User", "user 7 r1" }));
        Assert.That(rig.Value.Value, Is.EqualTo(7));
    }

    [Test]
    [RequiresCoreClr]
    public void AnEqualAppWrite_AllocatesNothing()
    {
        UserValue<int> value = new UserValue<int>(3, () => 0, v => v, apply => apply());
        value.Controlled = true;
        value.Value = 3;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            value.Value = 3;
        }
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
        Assert.That(value.Value, Is.EqualTo(3));
    }

    // A sim that echoes a tick late: the reconciler keeps asserting the old value until it catches up, and nothing snaps back.
    [Test]
    public void AControlledValue_PendsUntilTheEcho_SoALateEchoNeverSnapsBack()
    {
        Rig rig = new Rig(controlled: true);
        rig.Value.Propose(3);
        rig.Value.Propose(4);
        Assert.That(rig.Value.Value, Is.EqualTo(4));
        Assert.That(rig.Value.IsPending, Is.True);
        rig.Value.Value = 0;
        rig.Value.Value = 3;
        Assert.That(rig.Value.Value, Is.EqualTo(4), "stale writes are held while the proposal waits");
        rig.Value.Value = 4;
        Assert.That(rig.Value.IsPending, Is.False);
        Assert.That(rig.Log, Is.EqualTo(new[] { "changed 3 User", "user 3 r1", "changed 4 User", "user 4 r2" }));
    }

    [Test]
    public void AControlledValue_TakesTheAppsCorrection_AfterTheTimeout()
    {
        Rig rig = new Rig(controlled: true);
        rig.Value.Propose(10);
        rig.Now = 0.5;
        rig.Value.Value = 8;
        Assert.That(rig.Value.Value, Is.EqualTo(10));
        rig.Now = 1.5;
        rig.Value.Value = 8;
        Assert.That(rig.Value.Value, Is.EqualTo(8));
        Assert.That(rig.Value.IsPending, Is.False);
    }

    [Test]
    public void Revisions_DropStaleEchoes_AndARejectionReverts()
    {
        Rig rig = new Rig(controlled: true);
        rig.Value.Propose(1);
        rig.Value.Propose(2);
        rig.Value.SetEcho(1, 1);
        Assert.That(rig.Value.Value, Is.EqualTo(2));
        Assert.That(rig.Value.IsPending, Is.True);
        rig.Value.Reject(2);
        Assert.That(rig.Value.Value, Is.EqualTo(0));
        Assert.That(rig.Value.IsPending, Is.False);
        rig.Value.Propose(5);
        rig.Value.SetEcho(5, 3);
        Assert.That(rig.Value.IsPending, Is.False);
    }

    [Test]
    public void AnInteraction_HoldsAppWrites_AndCancelRestores()
    {
        Rig rig = new Rig(controlled: false);
        rig.Value.Value = 1;
        rig.Value.Begin();
        rig.Value.Propose(5);
        rig.Value.Value = 9;
        Assert.That(rig.Value.Value, Is.EqualTo(5));
        rig.Value.Commit();
        Assert.That(rig.Value.Value, Is.EqualTo(9), "the app's write lands when the drag ends");
        rig.Value.Begin();
        rig.Value.Propose(12);
        rig.Value.Cancel();
        Assert.That(rig.Value.Value, Is.EqualTo(9));
        Assert.Throws<InvalidOperationException>(() => rig.Value.Commit());
    }

    [Test]
    public void AControlledDrag_HoldsAppWritesPastTheTimeout()
    {
        Rig rig = new Rig(controlled: true);
        rig.Value.Begin();
        rig.Value.Propose(5);
        rig.Now = 5;
        rig.Value.Value = 0;
        Assert.That(rig.Value.Value, Is.EqualTo(5), "a stale write never snaps a drag held still");
        rig.Value.Value = 5;
        rig.Value.Propose(6);
        rig.Value.Commit();
        Assert.That(rig.Value.Value, Is.EqualTo(6));
    }

    [Test]
    public void Cancel_WithdrawsTheUser_ButNotAnAppWrite()
    {
        Rig rig = new Rig(controlled: false);
        rig.Value.Value = 1;
        rig.Value.Begin();
        rig.Value.Propose(5);
        rig.Value.Value = 9;
        rig.Value.Cancel();
        Assert.That(rig.Value.Value, Is.EqualTo(9));
        rig.Value.Begin();
        rig.Value.Propose(12);
        rig.Value.Cancel();
        Assert.That(rig.Value.Value, Is.EqualTo(9));
    }

    [Test]
    public void Commit_ReportsTheDragsFinalValueOnce()
    {
        Rig rig = new Rig(controlled: false);
        List<int> committed = new List<int>();
        rig.Value.Committed = value => committed.Add(value);
        rig.Value.Begin();
        Assert.That(rig.Value.IsInteracting, Is.True);
        rig.Value.Propose(1);
        rig.Value.Propose(2);
        rig.Value.Commit();
        Assert.That(committed, Is.EqualTo(new[] { 2 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => rig.Value.PendingTimeout = -1);
    }

    [Test]
    public void TheOwnerCanRefuseAValue()
    {
        bool refuse = false;
        UserValue<float> value = new UserValue<float>(0, () => 0, next =>
        {
            if (!float.IsFinite(next))
            {
                throw new ArgumentOutOfRangeException(nameof(next));
            }
            return next;
        }, apply =>
        {
            if (refuse)
            {
                throw new InvalidOperationException("not now");
            }
            apply();
        });
        value.Controlled = true;
        List<string> changed = new List<string>();
        value.Changed = (next, origin) => changed.Add($"{next} {origin}");
        // Refused at the write, even while a proposal pends and the write would only be held.
        value.Propose(3);
        Assert.Throws<ArgumentOutOfRangeException>(() => value.Value = float.NaN);
        // An owner refusing leaves everything as it was, and reports no change.
        refuse = true;
        Assert.Throws<InvalidOperationException>(() => value.Propose(7));
        Assert.That(value.Value, Is.EqualTo(3));
        Assert.That(value.IsPending, Is.True);
        refuse = false;
        value.Value = 3;
        Assert.That(value.IsPending, Is.False);
        Assert.That(changed, Is.EqualTo(new[] { "3 User" }));
        // An owner that never applies is a bug, refused the same way.
        UserValue<int> lazy = new UserValue<int>(0, () => 0, next => next, apply => { });
        Assert.Throws<InvalidOperationException>(() => lazy.Value = 1);
        Assert.That(lazy.Value, Is.EqualTo(0));
    }
}
