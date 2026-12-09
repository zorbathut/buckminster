using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Buckminster.Ui;

// The builder's vocabulary: one call per widget and container, each finding its node at its place (a different call there replaces the node) and setting everything it takes.
public sealed partial class UiBuilder
{
    // What made a node, so a different call at the same place replaces it. Generic widgets use their layout's closed type.
    private static readonly object KindLabel = new object();
    private static readonly object KindStack = new object();
    private static readonly object KindPanel = new object();
    private static readonly object KindScroll = new object();
    private static readonly object KindButton = new object();
    private static readonly object KindCheckBox = new object();
    private static readonly object KindSlider = new object();
    private static readonly object KindProgress = new object();
    private static readonly object KindTextField = new object();
    private static readonly object KindContainer = new object();

    /// <summary>A label showing <paramref name="text"/> in the text style it inherits.</summary>
    public UiNode Label(string text, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiSite site = new UiSite(file, line);
        UiNodeEntry entry = FindNode(site, KindLabel, out UiEntry? old) ?? AddNode(site, old, KindLabel, Widgets.Label(Root, text), null);
        ((LayoutText)entry.Node.Layout!).Text = text;
        Emit(entry.Node);
        return new UiNode(this, entry.Target);
    }

    /// <summary>A stack of what's built inside, along <paramref name="axis"/> with <paramref name="gap"/> between items.</summary>
    public UiScope Stack(Axis axis, float gap = 0, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        return StackLike(KindStack, axis, gap, new UiSite(file, line));
    }

    /// <summary>A panel (the theme's panel look) stacking what's built inside along <paramref name="axis"/>, with <paramref name="gap"/> between items.</summary>
    public UiScope Panel(Axis axis, float gap = 0, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        return StackLike(KindPanel, axis, gap, new UiSite(file, line));
    }

    /// <summary>A vertical scroll view of what's built inside. Its offset is the user's (<see cref="LayoutScroll.Offset"/>, on the returned node's layout).</summary>
    public UiScope Scroll([CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiSite site = new UiSite(file, line);
        UiNodeEntry? entry = FindNode(site, KindScroll, out UiEntry? old);
        if (entry == null)
        {
            Node node = Root.CreateNode();
            node.Layout = new LayoutScroll();
            entry = AddNode(site, old, KindScroll, node, null);
        }
        Emit(entry.Node);
        return OpenContent(entry, null);
    }

    /// <summary>A button calling <paramref name="activated"/> when activated, then asking for a run; what's built inside is its content, laid out in a row.</summary>
    public UiScope Button(Action activated, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiSite site = new UiSite(file, line);
        UiNodeEntry? entry = FindNode(site, KindButton, out UiEntry? old);
        if (entry == null)
        {
            InputButton input = new InputButton();
            Node node = Widgets.Button(Root, input);
            node.Layout = new LayoutStack(Axis.Horizontal);
            entry = AddNode(site, old, KindButton, node, input);
            UiNodeEntry made = entry;
            input.Activated = user =>
            {
                try
                {
                    ((Action)made.Handler!)();
                }
                finally
                {
                    reactive.Request();
                }
            };
        }
        entry.Handler = activated;
        Emit(entry.Node);
        return OpenContent(entry, null);
    }

    /// <summary>A check box showing <paramref name="value"/>, controlled: a user's toggle calls <paramref name="changed"/> and shows as pending until the app's value follows (<see cref="UserValue{T}.Controlled"/>). What's built inside is its label.</summary>
    public UiScope CheckBox(bool value, Action<bool> changed, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiSite site = new UiSite(file, line);
        UiNodeEntry? entry = FindNode(site, KindCheckBox, out UiEntry? old);
        if (entry == null)
        {
            LayoutCheck check = new LayoutCheck();
            entry = AddNode(site, old, KindCheckBox, Widgets.CheckBox(Root, check), check);
        }
        Bind(entry, ((LayoutCheck)entry.Widget!).Checked, value, changed);
        Emit(entry.Node);
        return OpenContent(entry, null);
    }

    /// <summary>A radio group whose chosen value is <paramref name="value"/>, controlled as <see cref="CheckBox"/> is, its buttons (<see cref="Radio{T}"/>) built inside and stacked along <paramref name="axis"/>, which is also the axis its arrows move along.</summary>
    public UiScope RadioGroup<T>(T value, Action<T> changed, Axis axis, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiSite site = new UiSite(file, line);
        Type kind = typeof(RadioGroup<T>);
        UiNodeEntry? entry = FindNode(site, kind, out UiEntry? old);
        if (entry == null)
        {
            RadioGroup<T> made = new RadioGroup<T>(value);
            Node node = Widgets.RadioGroup(Root, made);
            node.Layout = new LayoutStack(axis);
            entry = AddNode(site, old, kind, node, made);
        }
        RadioGroup<T> group = (RadioGroup<T>)entry.Widget!;
        group.Axis = axis;
        ((LayoutStack)entry.Node.Layout!).Axis = axis;
        Bind(entry, group.Value, value, changed);
        Emit(entry.Node);
        return OpenContent(entry, group);
    }

    /// <summary>A radio button choosing <paramref name="value"/> in the innermost enclosing <see cref="RadioGroup{T}"/> of the same type. What's built inside is its label.</summary>
    public UiScope Radio<T>(T value, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        RadioGroup<T> group = EnclosingRadioGroup<T>();
        UiSite site = new UiSite(file, line);
        Type kind = typeof(LayoutRadio<T>);
        UiNodeEntry? entry = FindNode(site, kind, out UiEntry? old);
        if (entry == null)
        {
            LayoutRadio<T> made = new LayoutRadio<T>(group, value);
            entry = AddNode(site, old, kind, Widgets.Radio(Root, made), made);
        }
        LayoutRadio<T> radio = (LayoutRadio<T>)entry.Widget!;
        radio.Group = group;
        radio.Value = value;
        Emit(entry.Node);
        return OpenContent(entry, null);
    }

    /// <summary>A slider over <paramref name="range"/> showing <paramref name="value"/>, controlled as <see cref="CheckBox"/> is: <paramref name="changed"/> hears every step of a drag.</summary>
    public UiNode Slider(double value, SliderRange range, Action<double> changed, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiSite site = new UiSite(file, line);
        UiNodeEntry? entry = FindNode(site, KindSlider, out UiEntry? old);
        if (entry == null)
        {
            LayoutSlider made = new LayoutSlider();
            entry = AddNode(site, old, KindSlider, Widgets.Slider(Root, made), made);
        }
        LayoutSlider slider = (LayoutSlider)entry.Widget!;
        slider.Range = range;
        Bind(entry, slider.Value, value, changed);
        Emit(entry.Node);
        return new UiNode(this, entry.Target);
    }

    /// <summary>A progress bar showing <paramref name="value"/> between <paramref name="min"/> and <paramref name="max"/>.</summary>
    public UiNode Progress(double value, double min, double max, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiSite site = new UiSite(file, line);
        UiNodeEntry? entry = FindNode(site, KindProgress, out UiEntry? old);
        if (entry == null)
        {
            LayoutProgress made = new LayoutProgress();
            entry = AddNode(site, old, KindProgress, Widgets.Progress(Root, made), made);
        }
        LayoutProgress progress = (LayoutProgress)entry.Widget!;
        progress.Min = min;
        progress.Max = max;
        progress.Value = value;
        Emit(entry.Node);
        return new UiNode(this, entry.Target);
    }

    /// <summary>A dropdown choosing among <paramref name="options"/>, showing <paramref name="value"/>, controlled as <see cref="CheckBox"/> is. An equal options list each run costs nothing.</summary>
    public UiNode Dropdown<T>(T value, IReadOnlyList<DropdownOption<T>> options, Action<T> changed, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiSite site = new UiSite(file, line);
        Type kind = typeof(LayoutDropdown<T>);
        UiNodeEntry? entry = FindNode(site, kind, out UiEntry? old);
        if (entry == null)
        {
            LayoutDropdown<T> made = new LayoutDropdown<T>(value);
            entry = AddNode(site, old, kind, Widgets.Dropdown(Root, made), made);
        }
        LayoutDropdown<T> dropdown = (LayoutDropdown<T>)entry.Widget!;
        dropdown.Options = options;
        Bind(entry, dropdown.Value, value, changed);
        Emit(entry.Node);
        return new UiNode(this, entry.Target);
    }

    /// <summary>A text field showing <paramref name="text"/>, controlled as <see cref="CheckBox"/> is: <paramref name="changed"/> hears the text when an edit is committed.</summary>
    public UiNode TextField(string text, Action<string> changed, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiSite site = new UiSite(file, line);
        UiNodeEntry? entry = FindNode(site, KindTextField, out UiEntry? old);
        if (entry == null)
        {
            LayoutTextField made = new LayoutTextField(text);
            Node node = Root.CreateNode();
            node.Layout = made;
            node.Hit = HitMode.Self;
            node.Focusable = Focusable.NavigationAndPress;
            entry = AddNode(site, old, KindTextField, node, made);
        }
        Bind(entry, ((LayoutTextField)entry.Widget!).Text, text, changed);
        Emit(entry.Node);
        return new UiNode(this, entry.Target);
    }

    /// <summary>An island: a node <paramref name="create"/> makes once, whose children (and everything else) the app manages itself, for UI the builder has no call for. A property the build code sets on it through a modifier (<see cref="UiModifiers"/>) <paramref name="create"/> must leave unset: a run that stops setting it puts it back to unset. A different <paramref name="create"/> method at the same place makes a new node; a capturing lambda stays the same method each run.</summary>
    public UiNode Island(Func<UiRoot, Node> create, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiNodeEntry entry = Make(create, new UiSite(file, line));
        Emit(entry.Node);
        return new UiNode(this, entry.Target);
    }

    /// <summary>A container <paramref name="create"/> makes once (a grid, a flow, a node with a custom layout), whose children are what's built inside, as for <see cref="Stack"/>. As for an island, a property set through a modifier <paramref name="create"/> must leave unset.</summary>
    public UiScope Container(Func<UiRoot, Node> create, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiNodeEntry entry = Make(create, new UiSite(file, line));
        Emit(entry.Node);
        return OpenContent(entry, null);
    }

    private UiNodeEntry Make(Func<UiRoot, Node> create, UiSite site)
    {
        object kind = create.Method;
        UiNodeEntry? entry = FindNode(site, kind, out UiEntry? old);
        if (entry != null)
        {
            return entry;
        }
        Node node = create(Root);
        if (node.Parent != null || node.Root != Root)
        {
            throw new InvalidOperationException("UI reactive: a create function must return a new detached node of the root it's given.");
        }
        return AddNode(site, old, kind, node, null);
    }

    private UiScope StackLike(object kind, Axis axis, float gap, UiSite site)
    {
        UiNodeEntry? entry = FindNode(site, kind, out UiEntry? old);
        if (entry == null)
        {
            Node node = kind == KindPanel ? Widgets.Panel(Root) : Root.CreateNode();
            node.Layout = new LayoutStack(axis);
            entry = AddNode(site, old, kind, node, null);
        }
        LayoutStack stack = (LayoutStack)entry.Node.Layout!;
        stack.Axis = axis;
        stack.Gap = gap;
        Emit(entry.Node);
        return OpenContent(entry, null);
    }

    // Makes value controlled by the app's value, routing the user's changes to changed (the handler of this run) and asking for a run after each; a value left pending asks for runs until its echo lands.
    private void Bind<T>(UiNodeEntry entry, UserValue<T> value, T current, Action<T> changed)
    {
        entry.Handler = changed;
        if (entry.Wrapper == null)
        {
            value.Controlled = true;
            UiNodeEntry made = entry;
            Action<T, int> wrapper = (proposed, revision) =>
            {
                try
                {
                    ((Action<T>)made.Handler!)(proposed);
                }
                finally
                {
                    reactive.Request();
                }
            };
            entry.Wrapper = wrapper;
            value.UserChanged = wrapper;
        }
        value.Value = current;
        if (value.IsPending)
        {
            reactive.PendingSeen = true;
        }
    }

    private RadioGroup<T> EnclosingRadioGroup<T>()
    {
        for (int i = frames.Count - 1; i >= 0; i--)
        {
            if (frames[i]?.Widget is RadioGroup<T> group)
            {
                return group;
            }
        }
        throw new InvalidOperationException($"UI reactive: a radio button of {typeof(T).Name} was built outside every radio group of {typeof(T).Name}; build it inside one (ui.RadioGroup).");
    }
}
