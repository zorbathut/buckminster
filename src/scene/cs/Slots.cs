using System;
using System.Collections.Generic;

namespace Buckminster.Scene;

// The space a kind places its node in. A spatial node's children are in its space or none, so a transform always composes up to the root of its space.
internal enum NodeSpace
{
    None,
    TwoD,
}

internal static class NodeSpaces
{
    // The one place a kind's space is read from its type.
    public static NodeSpace Of(Type kind)
    {
        return typeof(Node2D).IsAssignableFrom(kind) ? NodeSpace.TwoD : NodeSpace.None;
    }
}

// One slot's children as a node stores them: recorded state, in declaration order. The list is shared (every node is: a parent's list and its children's parent fields reach the same objects), and Dec reads a shared field only into null, so the list has no initializer.
internal sealed class SlotChildren : Dec.IRecordable
{
    public string Name = "";
    public List<Node>? Nodes;

    public static SlotChildren Empty(string name)
    {
        return new SlotChildren { Name = name, Nodes = new List<Node>() };
    }

    public void Record(Dec.Recorder recorder)
    {
        recorder.Record(ref Name, "Name");
        recorder.Shared().Record(ref Nodes, "Nodes");
    }
}
