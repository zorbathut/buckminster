using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Buckminster.Ui;

// The builder's vocabulary, each call a widget (Widget) like any an app writes: made once by a static create function from the call's arguments, then given this run's values.
public sealed partial class UiBuilder
{
    // A widget's node and its controlled value.
    private sealed record Valued<TNode, TValue>(TNode Node, UiValue<TValue> Value) where TNode : UiNode;

    private sealed record RadioGroupParts<T>(UiStack Stack, RadioGroup<T> Group, UiValue<T> Value);

    private static readonly UiCreate<Func<UiNode>, UiNode> CreateIsland = static (UiWidgetContext context, in Func<UiNode> create) =>
    {
        UiNode node = create();
        return (node, node);
    };

    /// <summary>A label showing <paramref name="text"/> in the text style it inherits.</summary>
    public UiLeaf Label(string text, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<UiLabel> label = Widget(text, static (UiWidgetContext context, in string text) =>
        {
            UiLabel node = new UiLabel(text);
            return (node, node);
        }, file, line);
        label.State.Text = text;
        return label.Leaf();
    }

    /// <summary>A stack of what's built inside, along <paramref name="axis"/> with <paramref name="gap"/> between items.</summary>
    public UiScope Stack(Axis axis, float gap = 0, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<UiStack> stack = Widget(axis, static (UiWidgetContext context, in Axis axis) =>
        {
            UiStack node = new UiStack(axis);
            return (node, node);
        }, file, line);
        stack.State.Axis = axis;
        stack.State.Gap = gap;
        return stack.Open(null);
    }

    /// <summary>A panel (the theme's panel look) stacking what's built inside along <paramref name="axis"/>, with <paramref name="gap"/> between items.</summary>
    public UiScope Panel(Axis axis, float gap = 0, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<UiStack> panel = Widget(axis, static (UiWidgetContext context, in Axis axis) =>
        {
            UiStack node = new UiStack(axis) { StyleSlot = StyleSlot.Panel };
            return (node, node);
        }, file, line);
        panel.State.Axis = axis;
        panel.State.Gap = gap;
        return panel.Open(null);
    }

    /// <summary>A vertical scroll view of what's built inside. Its offset is the user's (<see cref="UiScroll.Offset"/>, on the returned node).</summary>
    public UiScope Scroll([CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<UiScroll> scroll = Widget(static (UiWidgetContext context) =>
        {
            UiScroll node = new UiScroll();
            return (node, node);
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
            UiStack node = new UiStack(Axis.Horizontal);
            Widgets.Button(node, input);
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
            UiCheckBox node = new UiCheckBox();
            return (node, context.Value(node.Checked));
        }, file, line);
        box.State.Set(value, changed);
        return box.Open(null);
    }

    /// <summary>A radio group whose chosen value is <paramref name="value"/>, controlled as <see cref="CheckBox"/> is, its buttons (<see cref="Radio{T}"/>) built inside and stacked along <paramref name="axis"/>, which is also the axis its arrows move along.</summary>
    public UiScope RadioGroup<T>(T value, Action<T> changed, Axis axis, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<RadioGroupParts<T>> radios = Widget((value, axis), static (UiWidgetContext context, in (T Value, Axis Axis) args) =>
        {
            RadioGroup<T> group = new RadioGroup<T>(args.Value);
            UiStack node = new UiStack(args.Axis);
            Widgets.RadioGroup(node, group);
            return (node, new RadioGroupParts<T>(node, group, context.Value(group.Value)));
        }, file, line);
        RadioGroup<T> group = radios.State.Group;
        group.Axis = axis;
        radios.State.Stack.Axis = axis;
        radios.State.Value.Set(value, changed);
        return radios.Open(group);
    }

    /// <summary>A radio button choosing <paramref name="value"/> in the innermost enclosing <see cref="RadioGroup{T}"/> of the same type. What's built inside is its label.</summary>
    public UiScope Radio<T>(T value, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        RadioGroup<T> group = Enclosing<RadioGroup<T>>();
        UiWidget<UiRadio<T>> radio = Widget((group, value), static (UiWidgetContext context, in (RadioGroup<T> Group, T Value) args) =>
        {
            UiRadio<T> node = new UiRadio<T>(args.Group, args.Value);
            return (node, node);
        }, file, line);
        radio.State.Group = group;
        radio.State.Value = value;
        return radio.Open(null);
    }

    /// <summary>A slider over <paramref name="range"/> showing <paramref name="value"/>, controlled as <see cref="CheckBox"/> is: <paramref name="changed"/> hears every step of a drag.</summary>
    public UiLeaf Slider(double value, SliderRange range, Action<double> changed, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<Valued<UiSlider, double>> slider = Widget(static (UiWidgetContext context) =>
        {
            UiSlider node = new UiSlider();
            return (node, new Valued<UiSlider, double>(node, context.Value(node.Value)));
        }, file, line);
        slider.State.Node.Range = range;
        slider.State.Value.Set(value, changed);
        return slider.Leaf();
    }

    /// <summary>A progress bar showing <paramref name="value"/> between <paramref name="min"/> and <paramref name="max"/>.</summary>
    public UiLeaf Progress(double value, double min, double max, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<UiProgress> progress = Widget(static (UiWidgetContext context) =>
        {
            UiProgress node = new UiProgress();
            return (node, node);
        }, file, line);
        progress.State.Min = min;
        progress.State.Max = max;
        progress.State.Value = value;
        return progress.Leaf();
    }

    /// <summary>A dropdown choosing among <paramref name="options"/>, showing <paramref name="value"/>, controlled as <see cref="CheckBox"/> is. An equal options list each run costs nothing.</summary>
    public UiLeaf Dropdown<T>(T value, IReadOnlyList<DropdownOption<T>> options, Action<T> changed, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<Valued<UiDropdown<T>, T>> dropdown = Widget(value, static (UiWidgetContext context, in T value) =>
        {
            UiDropdown<T> node = new UiDropdown<T>(value);
            return (node, new Valued<UiDropdown<T>, T>(node, context.Value(node.Value)));
        }, file, line);
        dropdown.State.Node.Options = options;
        dropdown.State.Value.Set(value, changed);
        return dropdown.Leaf();
    }

    /// <summary>A text field showing <paramref name="text"/>, controlled as <see cref="CheckBox"/> is: <paramref name="changed"/> hears the text when an edit is committed.</summary>
    public UiLeaf TextField(string text, Action<string> changed, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<UiValue<string>> field = Widget(text, static (UiWidgetContext context, in string text) =>
        {
            UiTextField node = new UiTextField(text);
            return (node, context.Value(node.Text));
        }, file, line);
        field.State.Set(text, changed);
        return field.Leaf();
    }

    /// <summary>An island: a node <paramref name="create"/> makes once, whose children (and everything else) the app manages itself, for UI the builder has no call for. A property the build code sets on it through a modifier (<see cref="UiModifiers"/>) <paramref name="create"/> must leave unset: a run that stops setting it puts it back to unset. A different <paramref name="create"/> method at the same place makes a new node; a capturing lambda stays the same method each run.</summary>
    public UiLeaf Island(Func<UiNode> create, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        return MakeWidget(create.Method, in create, CreateIsland, null, new UiSite(file, line)).Leaf();
    }

    /// <summary>A container <paramref name="create"/> makes once (a grid, a flow, a node with a custom layout), whose children are what's built inside, as for <see cref="Stack"/>. As for an island, a property set through a modifier <paramref name="create"/> must leave unset.</summary>
    public UiScope Container(Func<UiNode> create, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        return MakeWidget(create.Method, in create, CreateIsland, null, new UiSite(file, line)).Open(null);
    }
}
