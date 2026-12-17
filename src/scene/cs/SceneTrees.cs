using System;
using System.Collections.Generic;
using Buckminster.Input;

namespace Buckminster.Scene;

/// <summary>A run's scene trees, which its owner (the stage) ticks: each tree in turn runs all its phases before the next starts, in the order they were added. Trees are added before or after <see cref="Start"/>; each gets the next lineage id, 1 up, in add order, which handles record. One added before Start is built (hooks and all) at Start, and one added after it at once; either ticks from the next tick that starts after it's built.</summary>
public sealed class SceneTrees
{
    private readonly List<SceneTree> trees = new List<SceneTree>();
    private readonly IReadOnlyList<SceneTree> view;
    // Added before Start, built there.
    private readonly List<(TreeId Id, Node Root, ulong Seed)> waiting = new List<(TreeId, Node, ulong)>();
    private uint lastId;
    private bool started;
    private bool ticking;

    /// <summary>No trees yet.</summary>
    public SceneTrees()
    {
        view = trees.AsReadOnly();
    }

    /// <summary>The trees built so far, in add order.</summary>
    public IReadOnlyList<SceneTree> Trees
    {
        get
        {
            return view;
        }
    }

    /// <summary>Adds a tree rooted at <paramref name="root"/>, a node never attached before, with its random stream (<see cref="Node.Random"/>) seeded by <paramref name="seed"/>, and returns its lineage id. Seeds near one another (a base plus the tree's index) give correlated streams, so several trees' seeds come from one through a mixing hash. Built at once once started, otherwise at <see cref="Start"/>.</summary>
    public TreeId Add(Node root, ulong seed)
    {
        if (root.Tree != null || root.Parent != null || root.IsDestroyed || waiting.Exists(entry => entry.Root == root))
        {
            throw new ArgumentException($"{root.Describe()} is already attached, destroyed or added; a tree's root is a new node", nameof(root));
        }
        TreeId id = new TreeId(++lastId);
        if (started)
        {
            trees.Add(new SceneTree(id, root, seed));
        }
        else
        {
            waiting.Add((id, root, seed));
        }
        return id;
    }

    /// <summary>Builds the trees added so far, in add order; from now on <see cref="Add"/> builds at once. Once only.</summary>
    public void Start()
    {
        if (started)
        {
            throw new InvalidOperationException("the scene trees have already started");
        }
        started = true;
        foreach ((TreeId id, Node root, ulong seed) in waiting)
        {
            trees.Add(new SceneTree(id, root, seed));
        }
        waiting.Clear();
    }

    /// <summary>Ticks every tree built before this tick started, in add order, each with <paramref name="input"/>.</summary>
    public void Tick(double dt, InputFrame input)
    {
        if (ticking)
        {
            throw new InvalidOperationException("the scene trees are already ticking: a tree's code can't tick them");
        }
        ticking = true;
        try
        {
            foreach (SceneTree tree in trees.ToArray())
            {
                tree.Tick(dt, input);
            }
        }
        finally
        {
            ticking = false;
        }
    }
}
