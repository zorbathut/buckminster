using System;
using System.Globalization;

namespace Buckminster.Scene;

/// <summary>A tree's lineage: the id a tree and every clone of it share, which a handle names to say which tree it resolves in.</summary>
public struct TreeId : IEquatable<TreeId>, Dec.IRecordable
{
    private uint value;

    /// <summary>A tree id; zero is no tree.</summary>
    public TreeId(uint value)
    {
        if (value == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "a tree id is never zero, which means no tree");
        }
        this.value = value;
    }

    /// <summary>Whether this names a tree.</summary>
    public readonly bool IsValid
    {
        get
        {
            return value != 0;
        }
    }

    /// <summary>The raw value.</summary>
    public readonly uint Value
    {
        get
        {
            return value;
        }
    }

    void Dec.IRecordable.Record(Dec.Recorder recorder)
    {
        recorder.Record(ref value, "value");
    }

    public readonly bool Equals(TreeId other)
    {
        return value == other.value;
    }

    public override readonly bool Equals(object? obj)
    {
        return obj is TreeId other && Equals(other);
    }

    public override readonly int GetHashCode()
    {
        return value.GetHashCode();
    }

    public static bool operator ==(TreeId left, TreeId right)
    {
        return left.Equals(right);
    }

    public static bool operator !=(TreeId left, TreeId right)
    {
        return !left.Equals(right);
    }

    public override readonly string ToString()
    {
        return "tree " + value.ToString(CultureInfo.InvariantCulture);
    }
}

/// <summary>A node's id within its tree: a slot in the tree's node table plus the slot's generation, so an id outlives its node without ever naming the slot's next occupant.</summary>
public struct NodeId : IEquatable<NodeId>, Dec.IRecordable
{
    // The slot index plus one in the low half, so the default is no node; the generation in the high half.
    private ulong value;

    internal NodeId(int index, uint generation)
    {
        value = ((ulong)generation << 32) | (uint)(index + 1);
    }

    /// <summary>Whether this names a node.</summary>
    public readonly bool IsValid
    {
        get
        {
            return value != 0;
        }
    }

    /// <summary>The node's slot in its tree's node table, which a later node reuses once it's destroyed.</summary>
    public readonly int Index
    {
        get
        {
            return (int)(uint)value - 1;
        }
    }

    /// <summary>How many nodes held the slot before this one.</summary>
    public readonly uint Generation
    {
        get
        {
            return (uint)(value >> 32);
        }
    }

    void Dec.IRecordable.Record(Dec.Recorder recorder)
    {
        recorder.Record(ref value, "value");
    }

    public readonly bool Equals(NodeId other)
    {
        return value == other.value;
    }

    public override readonly bool Equals(object? obj)
    {
        return obj is NodeId other && Equals(other);
    }

    public override readonly int GetHashCode()
    {
        return value.GetHashCode();
    }

    public static bool operator ==(NodeId left, NodeId right)
    {
        return left.Equals(right);
    }

    public static bool operator !=(NodeId left, NodeId right)
    {
        return !left.Equals(right);
    }

    public override readonly string ToString()
    {
        return IsValid ? $"node {Index.ToString(CultureInfo.InvariantCulture)}#{Generation.ToString(CultureInfo.InvariantCulture)}" : "no node";
    }
}

/// <summary>A reference to a node that survives cloning: its tree's lineage and its id there, resolved against whichever clone of that lineage is active on the thread (<see cref="SceneTree.Activate"/>).</summary>
public struct Handle<T> : IEquatable<Handle<T>>, Dec.IRecordable where T : Node
{
    private TreeId tree;
    private NodeId node;

    internal Handle(TreeId tree, NodeId node)
    {
        this.tree = tree;
        this.node = node;
    }

    /// <summary>The lineage this handle resolves in.</summary>
    public readonly TreeId Tree
    {
        get
        {
            return tree;
        }
    }

    /// <summary>The node's id in that lineage.</summary>
    public readonly NodeId Id
    {
        get
        {
            return node;
        }
    }

    /// <summary>Whether this names a node at all; the default handle doesn't.</summary>
    public readonly bool IsValid
    {
        get
        {
            return node.IsValid;
        }
    }

    /// <summary>The node in the active clone of the handle's tree; throws when the node is destroyed, the handle is empty, or no clone of the tree is active.</summary>
    public readonly T Get()
    {
        T? found = TryGet();
        if (found == null)
        {
            throw new InvalidOperationException($"{this} names a destroyed node");
        }
        return found;
    }

    /// <summary>The node in the active clone of the handle's tree, or null when it's destroyed; throws when the handle is empty or no clone of the tree is active.</summary>
    public readonly T? TryGet()
    {
        if (!node.IsValid)
        {
            throw new InvalidOperationException("an empty handle names no node");
        }
        Node? found = SceneTree.ActiveOf(tree).Lookup(node);
        if (found == null)
        {
            return null;
        }
        if (found is not T typed)
        {
            throw new InvalidOperationException($"{this} names a {found.GetType().Name}, not a {typeof(T).Name}");
        }
        return typed;
    }

    void Dec.IRecordable.Record(Dec.Recorder recorder)
    {
        recorder.Record(ref tree, "tree");
        recorder.Record(ref node, "node");
    }

    public readonly bool Equals(Handle<T> other)
    {
        return tree == other.tree && node == other.node;
    }

    public override readonly bool Equals(object? obj)
    {
        return obj is Handle<T> other && Equals(other);
    }

    public override readonly int GetHashCode()
    {
        return tree.GetHashCode() * 31 + node.GetHashCode();
    }

    public static bool operator ==(Handle<T> left, Handle<T> right)
    {
        return left.Equals(right);
    }

    public static bool operator !=(Handle<T> left, Handle<T> right)
    {
        return !left.Equals(right);
    }

    public override readonly string ToString()
    {
        return $"Handle<{typeof(T).Name}>({tree}, {node})";
    }
}
