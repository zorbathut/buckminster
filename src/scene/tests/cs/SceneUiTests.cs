using System;
using Buckminster.Scene;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests.SceneT;

// A scene node holding a UI node, which nothing stops a game writing.
public class UiHolding : Node2D
{
    public UiNode? Held;

    protected override void RecordState(Dec.Recorder recorder)
    {
        base.RecordState(recorder);
        recorder.Shared().Record(ref Held, "Held");
    }
}

// The UI's nodes share the scene's structure but aren't sim state (CLAUDE-ui.md).
[TestFixture]
public class SceneUiTests
{
    [Test]
    public void ATreeReachingAUiNode_RefusesToBeRecorded()
    {
        UiHolding root = new UiHolding();
        SceneTree tree = new SceneTree(Trees.Fresh(), root, 0);
        Assert.That(() => tree.Checksum(), Throws.Nothing);
        root.Held = new UiStack(Axis.Vertical);
        Assert.That(() => tree.Checksum(), Throws.InvalidOperationException);
        Assert.That(() => tree.Clone(), Throws.InvalidOperationException);
        Assert.That(() => tree.Write(), Throws.InvalidOperationException);
    }
}
