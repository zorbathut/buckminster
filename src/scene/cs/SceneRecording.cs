using System;
using System.Runtime.ExceptionServices;

namespace Buckminster.Scene;

// What a tree's Clone, Checksum, Write and Read hand Dec, which nodes read back while recording: the tree being written, so a node can refuse being reached from another, what for, and how deep the node records nest.
internal sealed class SceneRecording : Dec.Recorder.IUserSettings
{
    public enum Use
    {
        Clone,
        Checksum,
        Write,
        Read,
    }

    public SceneRecording(SceneTree? tree, Use purpose)
    {
        Tree = tree;
        Purpose = purpose;
    }

    // The tree being written; null when reading.
    public SceneTree? Tree { get; }

    public Use Purpose { get; }

    // NaN has many bit patterns, and Dec checksums floats by their bits, so a NaN in sim state makes equal states checksum apart (PLAN.md "Determinism").
    public static void CheckFinite(Dec.Recorder recorder, float value, string what)
    {
        if (recorder.UserSettings is SceneRecording { Purpose: Use.Checksum } && float.IsNaN(value))
        {
            throw new InvalidOperationException($"{what} is {value}, which can't be checksummed");
        }
    }
}

/// <summary>Marks a node field that isn't state: always reset before a call returns, so never recorded. The recording meta-test skips it.</summary>
[AttributeUsage(AttributeTargets.Field)]
public sealed class SceneTransientAttribute : Attribute
{
}

// Dec's process-global configuration, set once for the scene: recorder_enumerator's converters (delegates, closures, iterators) and Dec's reports routed into the engine's log. Process infrastructure, the same for every tree.
internal static class SceneDec
{
    private static readonly object gate = new object();
    private static bool done;

    public static void SetUp()
    {
        lock (gate)
        {
            if (done)
            {
                return;
            }
            Dec.RecorderEnumerator.Config.Setup();
            Dec.Config.InfoHandler = message => Log.Info(message, "dec");
            Dec.Config.WarningHandler = message => Log.Warn(message, "dec");
            // Errors and exceptions throw, as Dec's defaults do, without the defaults' console dump: sim state that records wrong must not carry on, and the scene's own refusals (a node outside the tree) reach the caller through Dec's exception handler.
            Dec.Config.ErrorHandler = message => throw new InvalidOperationException($"Dec: {message}");
            Dec.Config.ExceptionHandler = exception => ExceptionDispatchInfo.Capture(exception).Throw();
            done = true;
        }
    }
}

/// <summary>Handles from nodes.</summary>
public static class NodeHandles
{
    /// <summary>The node's handle: its tree's lineage and its id. Throws when the node isn't in a tree.</summary>
    public static Handle<T> ToHandle<T>(this T node) where T : Node
    {
        if (node.Tree == null)
        {
            throw new InvalidOperationException($"{node.Describe()} {(node.IsDestroyed ? "is destroyed" : "has never been attached")}, so it has no handle");
        }
        return new Handle<T>(node.Tree.Id, node.Id);
    }
}
