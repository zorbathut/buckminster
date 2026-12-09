using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Buckminster.Ui;

// The builder's vocabulary, each call a widget (Widget) like any an app writes: made once by a static create function from the call's arguments, then given this run's values.
public sealed partial class UiBuilder
{
    // A widget's part (its layout, or a radio group) and its controlled value.
    private sealed record Valued<TPart, TValue>(TPart Part, UiValue<TValue> Value) where TPart : class;

    private static readonly UiCreate<Func<UiRoot, Node>, Node> CreateIsland = static (UiWidgetContext context, in Func<UiRoot, Node> create) =>
    {
        Node node = create(context.Root);
        return (node, node);
    };

    /// <summary>A label showing <paramref name="text"/> in the text style it inherits.</summary>
    public UiNode Label(string text, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<LayoutText> label = Widget(text, static (UiWidgetContext context, in string text) =>
        {
            Node node = Widgets.Label(context.Root, text);
            return (node, (LayoutText)node.Layout!);
        }, file, line);
        label.State.Text = text;
        return label.Leaf();
    }

    /// <summary>A stack of what's built inside, along <paramref name="axis"/> with <paramref name="gap"/> between items.</summary>
    public UiScope Stack(Axis axis, float gap = 0, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<LayoutStack> stack = Widget(axis, static (UiWidgetContext context, in Axis axis) =>
        {
            LayoutStack layout = new LayoutStack(axis);
            Node node = context.Root.CreateNode();
            node.Layout = layout;
            return (node, layout);
        }, file, line);
        stack.State.Axis = axis;
        stack.State.Gap = gap;
        return stack.Open(null);
    }

    /// <summary>A panel (the theme's panel look) stacking what's built inside along <paramref name="axis"/>, with <paramref name="gap"/> between items.</summary>
    public UiScope Panel(Axis axis, float gap = 0, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<LayoutStack> panel = Widget(axis, static (UiWidgetContext context, in Axis axis) =>
        {
            LayoutStack layout = new LayoutStack(axis);
            Node node = Widgets.Panel(context.Root);
            node.Layout = layout;
            return (node, layout);
        }, file, line);
        panel.State.Axis = axis;
        panel.State.Gap = gap;
        return panel.Open(null);
    }

    /// <summary>A vertical scroll view of what's built inside. Its offset is the user's (<see cref="LayoutScroll.Offset"/>, on the returned node's layout).</summary>
    public UiScope Scroll([CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<LayoutScroll> scroll = Widget(static (UiWidgetContext context) =>
        {
            LayoutScroll layout = new LayoutScroll();
            Node node = context.Root.CreateNode();
            node.Layout = layout;
            return (node, layout);
        }, file, line);
        return scroll.Open(null);
    }

    /// <summary>A button calling <paramref name="activated"/> when activated, then asking for a run; what's built inside is its content, laid out in a row.</summary>
    public UiScope Button(Action activated, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<UiHandler> button = Widget(static (UiWidgetContext context) =>
        {
            UiHandler handler = context.Handler();
            InputButton input = new InputButton();
            input.Activated = user => handler.Invoke();
            Node node = Widgets.Button(context.Root, input);
            node.Layout = new LayoutStack(Axis.Horizontal);
            return (node, handler);
        }, file, line);
        button.State.Set(activated);
        return button.Open(null);
    }

    /// <summary>A check box showing <paramref name="value"/>, controlled: a user's toggle calls <paramref name="changed"/> and shows as pending until the app's value follows (<see cref="UserValue{T}.Controlled"/>). What's built inside is its label.</summary>
    public UiScope CheckBox(bool value, Action<bool> changed, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<UiValue<bool>> box = Widget(static (UiWidgetContext context) =>
        {
            LayoutCheck check = new LayoutCheck();
            return (Widgets.CheckBox(context.Root, check), context.Value(check.Checked));
        }, file, line);
        box.State.Set(value, changed);
        return box.Open(null);
    }

    /// <summary>A radio group whose chosen value is <paramref name="value"/>, controlled as <see cref="CheckBox"/> is, its buttons (<see cref="Radio{T}"/>) built inside and stacked along <paramref name="axis"/>, which is also the axis its arrows move along.</summary>
    public UiScope RadioGroup<T>(T value, Action<T> changed, Axis axis, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<Valued<RadioGroup<T>, T>> radios = Widget((value, axis), static (UiWidgetContext context, in (T Value, Axis Axis) args) =>
        {
            RadioGroup<T> group = new RadioGroup<T>(args.Value);
            Node node = Widgets.RadioGroup(context.Root, group);
            node.Layout = new LayoutStack(args.Axis);
            return (node, new Valued<RadioGroup<T>, T>(group, context.Value(group.Value)));
        }, file, line);
        RadioGroup<T> group = radios.State.Part;
        group.Axis = axis;
        ((LayoutStack)radios.Node.Layout!).Axis = axis;
        radios.State.Value.Set(value, changed);
        return radios.Open(group);
    }

    /// <summary>A radio button choosing <paramref name="value"/> in the innermost enclosing <see cref="RadioGroup{T}"/> of the same type. What's built inside is its label.</summary>
    public UiScope Radio<T>(T value, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        RadioGroup<T> group = Enclosing<RadioGroup<T>>();
        UiWidget<LayoutRadio<T>> radio = Widget((group, value), static (UiWidgetContext context, in (RadioGroup<T> Group, T Value) args) =>
        {
            LayoutRadio<T> layout = new LayoutRadio<T>(args.Group, args.Value);
            return (Widgets.Radio(context.Root, layout), layout);
        }, file, line);
        radio.State.Group = group;
        radio.State.Value = value;
        return radio.Open(null);
    }

    /// <summary>A slider over <paramref name="range"/> showing <paramref name="value"/>, controlled as <see cref="CheckBox"/> is: <paramref name="changed"/> hears every step of a drag.</summary>
    public UiNode Slider(double value, SliderRange range, Action<double> changed, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<Valued<LayoutSlider, double>> slider = Widget(static (UiWidgetContext context) =>
        {
            LayoutSlider layout = new LayoutSlider();
            return (Widgets.Slider(context.Root, layout), new Valued<LayoutSlider, double>(layout, context.Value(layout.Value)));
        }, file, line);
        slider.State.Part.Range = range;
        slider.State.Value.Set(value, changed);
        return slider.Leaf();
    }

    /// <summary>A progress bar showing <paramref name="value"/> between <paramref name="min"/> and <paramref name="max"/>.</summary>
    public UiNode Progress(double value, double min, double max, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<LayoutProgress> progress = Widget(static (UiWidgetContext context) =>
        {
            LayoutProgress layout = new LayoutProgress();
            return (Widgets.Progress(context.Root, layout), layout);
        }, file, line);
        progress.State.Min = min;
        progress.State.Max = max;
        progress.State.Value = value;
        return progress.Leaf();
    }

    /// <summary>A dropdown choosing among <paramref name="options"/>, showing <paramref name="value"/>, controlled as <see cref="CheckBox"/> is. An equal options list each run costs nothing.</summary>
    public UiNode Dropdown<T>(T value, IReadOnlyList<DropdownOption<T>> options, Action<T> changed, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<Valued<LayoutDropdown<T>, T>> dropdown = Widget(value, static (UiWidgetContext context, in T value) =>
        {
            LayoutDropdown<T> layout = new LayoutDropdown<T>(value);
            return (Widgets.Dropdown(context.Root, layout), new Valued<LayoutDropdown<T>, T>(layout, context.Value(layout.Value)));
        }, file, line);
        dropdown.State.Part.Options = options;
        dropdown.State.Value.Set(value, changed);
        return dropdown.Leaf();
    }

    /// <summary>A text field showing <paramref name="text"/>, controlled as <see cref="CheckBox"/> is: <paramref name="changed"/> hears the text when an edit is committed.</summary>
    public UiNode TextField(string text, Action<string> changed, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<UiValue<string>> field = Widget(text, static (UiWidgetContext context, in string text) =>
        {
            LayoutTextField layout = new LayoutTextField(text);
            Node node = context.Root.CreateNode();
            node.Layout = layout;
            node.Hit = HitMode.Self;
            node.Focusable = Focusable.NavigationAndPress;
            return (node, context.Value(layout.Text));
        }, file, line);
        field.State.Set(text, changed);
        return field.Leaf();
    }

    /// <summary>An island: a node <paramref name="create"/> makes once, whose children (and everything else) the app manages itself, for UI the builder has no call for. A property the build code sets on it through a modifier (<see cref="UiModifiers"/>) <paramref name="create"/> must leave unset: a run that stops setting it puts it back to unset. A different <paramref name="create"/> method at the same place makes a new node; a capturing lambda stays the same method each run.</summary>
    public UiNode Island(Func<UiRoot, Node> create, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        return MakeWidget(create.Method, in create, CreateIsland, null, new UiSite(file, line)).Leaf();
    }

    /// <summary>A container <paramref name="create"/> makes once (a grid, a flow, a node with a custom layout), whose children are what's built inside, as for <see cref="Stack"/>. As for an island, a property set through a modifier <paramref name="create"/> must leave unset.</summary>
    public UiScope Container(Func<UiRoot, Node> create, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        return MakeWidget(create.Method, in create, CreateIsland, null, new UiSite(file, line)).Open(null);
    }
}
