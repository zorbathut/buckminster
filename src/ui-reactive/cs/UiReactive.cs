using System;
using System.Collections.Generic;

namespace Buckminster.Ui;

/// <summary>A component's body: builds its part of the UI with <paramref name="ui"/> from <paramref name="args"/> and whatever model it reads. It must be a static lambda or a static method, so the layer can run it again on its own; give it what it needs through <paramref name="args"/>.</summary>
public delegate void ComponentBody<TArgs>(UiBuilder ui, in TArgs args);

/// <summary>The reactive layer for one <see cref="UiRoot"/>: it runs the app's build code and keeps the tree in step with what that code says, so the app describes its UI as plain C# (<c>if</c>, <c>foreach</c>, reads of its own model) instead of changing nodes. Each run executes the whole build again; every builder call (<see cref="UiBuilder"/>) finds the node it made last run at the same place in the code, and sets its properties, which costs nothing where they're unchanged, and what a run no longer builds goes.</summary>
/// <remarks>
/// <para>A run happens in <see cref="UiRoot.Update"/> when one was asked for: by <see cref="Request"/> (every frame, for UI that shows a changing model), by a write to a state cell (<see cref="UiBuilder.State{T}"/>), after any handler given to a builder call, and every frame while a value the user changed waits for the app's echo, so it always lands.</para>
/// <para>The model must not change while a run reads it, and everything happens on the thread that made the layer.</para>
/// </remarks>
public sealed class UiReactive : IDisposable
{
    private readonly Action<UiBuilder> body;
    private readonly int thread;
    private readonly UiBuilder builder;
    private readonly UiGroup top = new UiGroup();
    // The nodes this layer made and hasn't taken down, telling them from children someone else added.
    private readonly HashSet<UiNode> made = new HashSet<UiNode>();
    // Frames by parent node, and in the order runs first opened them; ones a run didn't open are dropped after it.
    private readonly Dictionary<(UiNode, Slot), UiFrame> frames = new Dictionary<(UiNode, Slot), UiFrame>();
    private readonly List<UiFrame> frameOrder = new List<UiFrame>();
    // The popups this run built, in the order it built them, opened or moved once it is done.
    private readonly List<UiPopupGroup> popupsBuilt = new List<UiPopupGroup>();
    // Widget states that left the build, disposed once the run is done, outside the layer's bookkeeping.
    private readonly List<IDisposable> retired = new List<IDisposable>();
    // Nodes reported as added by someone else, so each is reported once.
    private readonly HashSet<UiNode> reportedForeign = new HashSet<UiNode>();
    private bool disposed;

    /// <summary>Takes over <paramref name="root"/>'s rebuild (<see cref="UiRoot.Rebuild"/>, which must be free), running <paramref name="body"/> to build its UI, first at the next <see cref="UiRoot.Update"/>. The body starts outside every layer: open one with <see cref="UiBuilder.Layer"/> to put nodes in it.</summary>
    public UiReactive(UiRoot root, Action<UiBuilder> body)
    {
        if (root.Rebuild != null)
        {
            throw new InvalidOperationException("UI reactive: that root already has a rebuild; one reactive layer builds a root.");
        }
        Root = root;
        this.body = body;
        thread = Environment.CurrentManagedThreadId;
        builder = new UiBuilder(this);
        root.Rebuild = Run;
        root.RequestRebuild();
    }

    /// <summary>The tree this layer builds.</summary>
    public UiRoot Root { get; }

    /// <summary>Whether a run is under way.</summary>
    public bool IsRunning { get; private set; }

    internal int RunNumber { get; private set; }

    // A value the user changed is waiting for the app's echo; another run is needed next frame for it to land.
    internal bool PendingSeen { get; set; }

    /// <summary>Asks for a run at the next <see cref="UiRoot.Update"/>: call it every frame while the UI shows a model that changes on its own.</summary>
    public void Request()
    {
        CheckThread();
        // A handler running after the layer was disposed is an expected race (a click under lag); its request has nothing to run.
        if (!disposed)
        {
            Root.RequestRebuild();
        }
    }

    /// <summary>Takes down everything the layer built, closes its popups and gives the root's rebuild back.</summary>
    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        CheckThread();
        if (IsRunning)
        {
            throw new InvalidOperationException("UI reactive: disposed during its own run.");
        }
        disposed = true;
        top.Dispose(this);
        frames.Clear();
        frameOrder.Clear();
        made.Clear();
        if (Root.Rebuild == Run)
        {
            Root.Rebuild = null;
        }
        DisposeRetired();
    }

    internal void CheckThread()
    {
        if (Environment.CurrentManagedThreadId != thread)
        {
            throw new InvalidOperationException("UI reactive: used from a thread other than the one that made it.");
        }
    }

    internal void Made(UiNode node)
    {
        made.Add(node);
    }

    internal bool IsMade(UiNode node)
    {
        return made.Contains(node);
    }

    internal void Forget(UiNode node)
    {
        made.Remove(node);
        reportedForeign.Remove(node);
    }

    // This run's frame for parent's slot (as parent's layout declares it), cleared on the run's first visit.
    internal UiFrame FrameFor(UiNode parent, Slot slot)
    {
        if (!frames.TryGetValue((parent, slot), out UiFrame? frame))
        {
            frame = new UiFrame(parent, slot);
            frames.Add((parent, slot), frame);
            frameOrder.Add(frame);
        }
        if (frame.Run != RunNumber)
        {
            frame.Run = RunNumber;
            frame.Slot = slot;
            frame.Children.Clear();
            frame.Incomplete = false;
            frame.Enclosing = null;
        }
        return frame;
    }

    private void Run()
    {
        if (disposed)
        {
            return;
        }
        CheckThread();
        IsRunning = true;
        PendingSeen = false;
        RunNumber++;
        try
        {
            popupsBuilt.Clear();
            builder.RunTop(top, body);
            Reconcile();
            ApplyPopups();
        }
        finally
        {
            IsRunning = false;
        }
        DisposeRetired();
        if (PendingSeen)
        {
            // Asked during the rebuild, so it lands at the next frame's Update.
            Root.RequestRebuild();
        }
    }

    // Resets what a component's code set on its nodes through modifiers and widget cells last run but not this one; a component that failed keeps all it set, this run's joining the last. A component that didn't run (an enclosing one failed first) isn't settled, so it keeps everything too.
    internal void Settle(List<UiTarget> targets, bool failing)
    {
        int kept = 0;
        for (int i = 0; i < targets.Count; i++)
        {
            UiTarget target = targets[i];
            if (!made.Contains(target.Node))
            {
                target.Listed = false;
                continue;
            }
            bool holding = false;
            if (failing)
            {
                target.Last |= target.Now;
            }
            else
            {
                ulong stale = target.Last & ~target.Now;
                if (stale != 0)
                {
                    UiModifiers.Reset(target, stale);
                }
                target.Last = target.Now;
            }
            target.Now = 0;
            if (target.Cells != null)
            {
                foreach (IUiCell cell in target.Cells)
                {
                    if (failing)
                    {
                        // A failing run keeps its cells as they were: one it didn't reach may still hold a handler.
                        holding = true;
                    }
                    else if (!cell.Now)
                    {
                        cell.Clear();
                    }
                    else
                    {
                        holding = true;
                    }
                    cell.Now = false;
                }
            }
            if (target.Last == 0 && !holding)
            {
                target.Listed = false;
                continue;
            }
            targets[kept++] = target;
        }
        targets.RemoveRange(kept, targets.Count - kept);
    }

    internal void Retire(IDisposable state)
    {
        retired.Add(state);
    }

    // App code, so a throw is reported and the rest are still disposed.
    private void DisposeRetired()
    {
        for (int i = 0; i < retired.Count; i++)
        {
            try
            {
                retired[i].Dispose();
            }
            catch (Exception exception)
            {
                Log.Error($"UI reactive: disposing a widget's state threw: {exception}", "ui");
            }
        }
        retired.Clear();
    }

    internal void PopupBuilt(UiPopupGroup group)
    {
        popupsBuilt.Add(group);
    }

    // Opens and places the run's popups now their owners and targets are in the tree. A popup the app pointed at a target it can't use is reported, and stays as it was.
    private void ApplyPopups()
    {
        foreach (UiPopupGroup group in popupsBuilt)
        {
            if (group.Disposed)
            {
                continue;
            }
            try
            {
                group.Apply(this);
                group.ApplyError = null;
            }
            catch (InvalidOperationException exception)
            {
                // The retained layer refuses a target it can't place against (in a later layer, or another root): the app's mistake, reported once while it lasts.
                if (group.ApplyError != exception.Message)
                {
                    group.ApplyError = exception.Message;
                    Log.Error($"UI reactive: the popup built at {group.Site} couldn't open or move there: {exception.Message}", "ui");
                }
            }
        }
        popupsBuilt.Clear();
    }

    // Puts each node's children in the order the run gave them, and drops the frames it didn't open.
    private void Reconcile()
    {
        for (int i = 0; i < frameOrder.Count; i++)
        {
            UiFrame frame = frameOrder[i];
            if (frame.Run != RunNumber)
            {
                frames.Remove((frame.Parent, frame.Slot));
                frameOrder.RemoveAt(i);
                i--;
                continue;
            }
            if (!frame.Incomplete)
            {
                Reconcile(frame);
            }
        }
    }

    private void Reconcile(UiFrame frame)
    {
        UiNode parent = frame.Parent;
        Slot slot = frame.Slot;
        IReadOnlyList<UiNode> current = parent.ChildrenIn(slot);
        int at = 0;
        foreach (UiNode child in frame.Children)
        {
            if (at < current.Count && current[at] == child)
            {
                at++;
                continue;
            }
            if (child.Parent == parent && child.ParentSlot == slot)
            {
                parent.Move(child, at);
            }
            else
            {
                if (!slot.IsMany && current.Count > 0)
                {
                    // Something the layer didn't make holds the slot (a node the app added, or one a create function put there): it stays, and the built node waits outside.
                    ReportForeign(current[0], parent, slot);
                    continue;
                }
                child.Parent?.Remove(child);
                try
                {
                    parent.Insert(slot, at, child);
                }
                catch (InvalidOperationException exception)
                {
                    // The node's parent refuses it (its LayoutParams, say): it is left out, reported, and the rest of the run still lands.
                    Log.ErrorOnce($"UI reactive: node {child.Id} couldn't go into node {parent.Id}'s {slot.Name} slot, so it's left out: {exception.Message}", "ui", child);
                    continue;
                }
            }
            at++;
        }
        for (int i = at; i < current.Count; i++)
        {
            ReportForeign(current[i], parent, slot);
        }
    }

    private void ReportForeign(UiNode other, UiNode parent, Slot slot)
    {
        if (!made.Contains(other) && !other.IsRealized && reportedForeign.Add(other))
        {
            Log.Error($"UI reactive: node {other.Id} is a child of node {parent.Id}, in its {slot.Name} slot, whose children the reactive layer builds, but the layer didn't make it; it stays, {(slot.IsMany ? "after the built children" : "and the node built there is left out")}. Build it with the layer, or put it under an island (UiBuilder.Island).", "ui");
        }
    }
}
