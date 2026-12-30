using System;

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
