using System;
using System.Collections.Generic;

namespace Buckminster.Ui;

/// <summary>Makes a widget's node and the state kept beside it (<see cref="UiBuilder.Widget{TState}"/>), once; as <see cref="UiCreate{TArgs, TState}"/>, without arguments.</summary>
public delegate (Node Node, TState State) UiCreate<TState>(UiWidgetContext context) where TState : class;

/// <summary>Makes a widget's node and the state kept beside it (<see cref="UiBuilder.Widget{TArgs, TState}"/>), once, from the call's <paramref name="args"/>; it makes the widget's handler and value cells through <paramref name="context"/>. The node must be new and detached, of <see cref="UiWidgetContext.Root"/>; properties modifiers set (<see cref="UiModifiers"/>) it must leave unset. It must be a static lambda or method (checked), so calling the widget allocates nothing; its method is the widget's kind, so two widgets sharing one create function are one kind.</summary>
public delegate (Node Node, TState State) UiCreate<TArgs, TState>(UiWidgetContext context, in TArgs args) where TState : class;

/// <summary>What a widget's create function (<see cref="UiCreate{TArgs, TState}"/>) makes its node with: the root, and the cells through which each run hands the widget the app's handlers and values. Cells are made only while the widget is created.</summary>
public sealed class UiWidgetContext
{
    private readonly UiBuilder builder;
    private List<IUiCell>? cells;
    private bool adopted;

    internal UiWidgetContext(UiBuilder builder)
    {
        this.builder = builder;
    }

    /// <summary>The tree the widget is built in, for creating its node.</summary>
    public UiRoot Root
    {
        get
        {
            return builder.Root;
        }
    }

    /// <summary>A cell for a handler taking nothing.</summary>
    public UiHandler Handler()
    {
        return Add(new UiHandler(builder));
    }

    /// <summary>A cell for a handler taking one argument.</summary>
    public UiHandler<T> Handler<T>()
    {
        return Add(new UiHandler<T>(builder));
    }

    /// <summary>A cell for a handler taking two arguments.</summary>
    public UiHandler<T1, T2> Handler<T1, T2>()
    {
        return Add(new UiHandler<T1, T2>(builder));
    }

    /// <summary>A cell controlling <paramref name="value"/>, which it makes controlled (<see cref="UserValue{T}.Controlled"/>), its user's changes going to the handler each run gives it.</summary>
    public UiValue<T> Value<T>(UserValue<T> value)
    {
        return Add(new UiValue<T>(builder, value));
    }

    private TCell Add<TCell>(TCell cell) where TCell : IUiCell
    {
        if (adopted)
        {
            throw new InvalidOperationException("UI reactive: a widget's cells are made while it is created, in its create function, never later.");
        }
        (cells ??= new List<IUiCell>()).Add(cell);
        return cell;
    }

    // The widget was placed: its cells belong to its node from now on.
    internal void Adopt(UiTarget target)
    {
        adopted = true;
        if (cells == null)
        {
            return;
        }
        target.Cells = cells;
        foreach (IUiCell cell in cells)
        {
            cell.Owner = target;
        }
    }
}

// A widget's cell: set by each run, and put back to unset (firing nothing) once a run that runs through stops setting it.
internal interface IUiCell
{
    UiTarget? Owner { get; set; }

    // Set this run.
    bool Now { get; set; }

    void Clear();
}

/// <summary>A widget's handler taking nothing (<see cref="UiWidgetContext.Handler()"/>): give <see cref="Invoke"/> to what calls it, once, and the app's handler to <see cref="Set"/>, each run. Once a run stops setting it, it fires nothing.</summary>
public sealed class UiHandler : IUiCell
{
    private readonly UiBuilder builder;
    private Action? handler;

    internal UiHandler(UiBuilder builder)
    {
        this.builder = builder;
        Invoke = Call;
    }

    /// <summary>Calls this run's handler, then asks for a run.</summary>
    public Action Invoke { get; }

    UiTarget? IUiCell.Owner { get; set; }

    bool IUiCell.Now { get; set; }

    /// <summary>Makes <paramref name="handler"/> this run's.</summary>
    public void Set(Action handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        builder.Touch(this);
        this.handler = handler;
    }

    void IUiCell.Clear()
    {
        handler = null;
    }

    private void Call()
    {
        Action? current = handler;
        // An event arriving after the build stopped setting it (a late click under lag) is expected, and goes nowhere.
        if (current == null)
        {
            return;
        }
        try
        {
            current();
        }
        finally
        {
            builder.AfterHandler();
        }
    }
}

/// <summary>A widget's handler taking one argument (<see cref="UiWidgetContext.Handler{T}()"/>), as <see cref="UiHandler"/>.</summary>
public sealed class UiHandler<T> : IUiCell
{
    private readonly UiBuilder builder;
    private Action<T>? handler;

    internal UiHandler(UiBuilder builder)
    {
        this.builder = builder;
        Invoke = Call;
    }

    /// <summary>Calls this run's handler, then asks for a run.</summary>
    public Action<T> Invoke { get; }

    UiTarget? IUiCell.Owner { get; set; }

    bool IUiCell.Now { get; set; }

    /// <summary>Makes <paramref name="handler"/> this run's.</summary>
    public void Set(Action<T> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        builder.Touch(this);
        this.handler = handler;
    }

    void IUiCell.Clear()
    {
        handler = null;
    }

    private void Call(T argument)
    {
        Action<T>? current = handler;
        // An event arriving after the build stopped setting it is expected, and goes nowhere.
        if (current == null)
        {
            return;
        }
        try
        {
            current(argument);
        }
        finally
        {
            builder.AfterHandler();
        }
    }
}

/// <summary>A widget's handler taking two arguments (<see cref="UiWidgetContext.Handler{T1, T2}()"/>), as <see cref="UiHandler"/>.</summary>
public sealed class UiHandler<T1, T2> : IUiCell
{
    private readonly UiBuilder builder;
    private Action<T1, T2>? handler;

    internal UiHandler(UiBuilder builder)
    {
        this.builder = builder;
        Invoke = Call;
    }

    /// <summary>Calls this run's handler, then asks for a run.</summary>
    public Action<T1, T2> Invoke { get; }

    UiTarget? IUiCell.Owner { get; set; }

    bool IUiCell.Now { get; set; }

    /// <summary>Makes <paramref name="handler"/> this run's.</summary>
    public void Set(Action<T1, T2> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        builder.Touch(this);
        this.handler = handler;
    }

    void IUiCell.Clear()
    {
        handler = null;
    }

    private void Call(T1 first, T2 second)
    {
        Action<T1, T2>? current = handler;
        // An event arriving after the build stopped setting it is expected, and goes nowhere.
        if (current == null)
        {
            return;
        }
        try
        {
            current(first, second);
        }
        finally
        {
            builder.AfterHandler();
        }
    }
}

/// <summary>A widget's controlled value (<see cref="UiWidgetContext.Value{T}"/>): each run gives it the app's value and the handler a user's change goes to. A change shows as pending until the app's value follows; while one is pending, runs are asked for every frame, so the echo (or a refusal) always lands. Once a run stops setting it (or its node leaves), a pending change is refused at once, and later ones go nowhere. The cell owns the value's <see cref="UserValue{T}.UserChanged"/>.</summary>
public sealed class UiValue<T> : IUiCell
{
    private readonly UiBuilder builder;
    private readonly UserValue<T> value;
    private Action<T>? changed;
    // The revision of the user's latest change, refused if the cell is cleared while it waits.
    private int proposed;

    internal UiValue(UiBuilder builder, UserValue<T> value)
    {
        if (value.UserChanged != null)
        {
            throw new InvalidOperationException("UI reactive: a widget's value cell takes over the value's UserChanged, which something already set; give each value one cell, and nothing else.");
        }
        this.builder = builder;
        this.value = value;
        value.Controlled = true;
        value.UserChanged = Proposed;
    }

    UiTarget? IUiCell.Owner { get; set; }

    bool IUiCell.Now { get; set; }

    /// <summary>Shows <paramref name="current"/>, the app's value, and sends this run's user changes to <paramref name="changed"/>.</summary>
    public void Set(T current, Action<T> changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        builder.Touch(this);
        this.changed = changed;
        value.Value = current;
        if (value.IsPending)
        {
            builder.PendingSeen();
        }
    }

    void IUiCell.Clear()
    {
        changed = null;
        if (value.IsPending)
        {
            value.Reject(proposed);
        }
    }

    private void Proposed(T proposal, int revision)
    {
        proposed = revision;
        Action<T>? current = changed;
        // A change arriving after the build stopped setting it is expected, and goes nowhere.
        if (current == null)
        {
            return;
        }
        try
        {
            current(proposal);
        }
        finally
        {
            builder.AfterHandler();
        }
    }
}

/// <summary>A widget's handle during the run that built it, for the widget's own code (an extension method on <see cref="UiBuilder"/>), never returned to the app itself (a composite with several slots wraps it in a handle of its own that opens each, and content none opens in a run goes): a leaf widget returns <see cref="Leaf"/>, a container a scope from <see cref="Open(object?)"/>, or from <see cref="Open(object?, Node, NodeSlot)"/> for its content in a node beneath it. It takes modifiers (<see cref="UiModifiers"/>), as the widget's caller does.</summary>
public readonly ref struct UiWidget<TState> : IUiModifiable where TState : class
{
    private readonly UiBuilder builder;
    private readonly UiNodeEntry entry;

    internal UiWidget(UiBuilder builder, UiNodeEntry entry)
    {
        this.builder = builder;
        this.entry = entry;
    }

    /// <summary>The state the create function made, for this run's writes.</summary>
    public TState State
    {
        get
        {
            return (TState)entry.State;
        }
    }

    /// <summary>The widget's node.</summary>
    public Node Node
    {
        get
        {
            return entry.Node;
        }
    }

    /// <summary>The handle a leaf widget returns to the app. Content the node had (from an earlier run's <see cref="Open(object?)"/>) goes.</summary>
    public UiNode Leaf()
    {
        return builder.LeafOf(entry);
    }

    /// <summary>Opens the node's content, what's built inside the scope it returns, in the one slot its layout has, which a container widget returns to the app. Calls inside find <paramref name="enclosing"/> (unless something nearer of its type is) through <see cref="UiBuilder.Enclosing{T}"/>.</summary>
    public UiScope Open(object? enclosing)
    {
        return builder.OpenContent(entry, enclosing);
    }

    /// <summary>Opens content built into <paramref name="slot"/> of <paramref name="into"/>, the widget's node or a node beneath it that its create function made (refused for one the layer built): how a composite widget puts what's built inside where it belongs (a frame's body, not beside its title). The scope's modifiers still go to the widget's node. Each node and slot opens at most once a run, and content a run doesn't open goes, as <see cref="Leaf"/> takes it all. Calls inside find <paramref name="enclosing"/> as with <see cref="Open(object?)"/>.</summary>
    public UiScope Open(object? enclosing, Node into, NodeSlot slot)
    {
        return builder.OpenContent(entry, enclosing, into, slot);
    }

    UiTarget IUiModifiable.Mark(UiModifier which)
    {
        return builder.Mark(entry.Target, which);
    }

    void IUiModifiable.ObserveSize(Action<SizeChange> handler)
    {
        builder.ObserveSize(entry.Target, handler);
    }
}
