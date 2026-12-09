using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Buckminster.Input;
using Buckminster.Text;

namespace Buckminster.Ui;

/// <summary>One choice in a dropdown: the value it chooses, and the label it shows.</summary>
public readonly record struct DropdownOption<T>(T Value, string Label);

/// <summary>A dropdown: it shows the label of the option its <see cref="Value"/> chooses, then an arrow, and activating it (a primary press released over it, or Accept) opens a list of its <see cref="Options"/> below it, in a popup in its own layer. Choosing an option there sets the value and closes the list; a press outside the list, or Back, closes it without choosing. Opened by navigation, focus starts on the chosen option. It has no children: it measures to its widest label, so choosing never resizes it, and sets its text in the style and ink its node gives it. Assistive tech sees a button with the chosen label as its value, expanded while the list is open. Set a node up as one with <see cref="Widgets.Dropdown"/>.</summary>
public sealed class LayoutDropdown<T> : Layout
{
    private readonly DropdownInput behavior;
    private readonly TextGlyphCache labelGlyphs = new TextGlyphCache();
    private readonly TextGlyphCache arrowGlyphs = new TextGlyphCache();
    private DropdownOption<T>[] options = [];
    private StyleDropdown? style;
    private Popup? popup;
    // The input whose updates check the open list still belongs.
    private UiInput? watched;
    private readonly List<(Node Item, T Value)> items = new List<(Node, T)>();

    /// <summary>A dropdown choosing <paramref name="initial"/>, with no options yet.</summary>
    public LayoutDropdown(T initial)
    {
        behavior = new DropdownInput(this);
        Value = new UserValue<T>(initial, () => Owner?.Root.Input?.Time, value => value, apply =>
        {
            Change(nameof(Value), Invalidation.Paint, apply);
            MarkItems();
        });
    }

    /// <summary>The value chosen, which the user changes by choosing an option and the app may set too. Kept as set: a value no option has shows no label, so options and value can be set in either order.</summary>
    public UserValue<T> Value { get; }

    /// <summary>The options, in the order the list shows them. Setting an equal list changes nothing; a different one while the list is open rebuilds it.</summary>
    public IReadOnlyList<DropdownOption<T>> Options
    {
        get
        {
            return options;
        }
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (SameAsShown(value))
            {
                return;
            }
            DropdownOption<T>[] given = new DropdownOption<T>[value.Count];
            for (int index = 0; index < given.Length; index++)
            {
                given[index] = value[index];
                if (given[index].Label == null)
                {
                    throw new ArgumentException($"Dropdown option {index} has no label.", nameof(value));
                }
            }
            Set(ref options, given, Invalidation.Measure, nameof(Options));
            if (popup != null)
            {
                BuildItems(popup.Content);
            }
        }
    }

    // Whether value equals the options as they are, checked before copying so a list re-asserted every frame allocates nothing. Only an array or a List is compared in place; anything else is copied first.
    // Through a span's SequenceEqual, not an element loop over EqualityComparer: that loop trapped with "function signature mismatch" under Mono's wasm AOT (see WAITING.md).
    private bool SameAsShown(IReadOnlyList<DropdownOption<T>> value)
    {
        ReadOnlySpan<DropdownOption<T>> given;
        if (value is DropdownOption<T>[] array)
        {
            given = array;
        }
        else if (value is List<DropdownOption<T>> list)
        {
            given = CollectionsMarshal.AsSpan(list);
        }
        else
        {
            return false;
        }
        return given.SequenceEqual(options);
    }

    /// <summary>The arrow's look, or null (the default) for the theme's (<see cref="Theme.DropdownParts"/>).</summary>
    public StyleDropdown? Style
    {
        get
        {
            return style;
        }
        set
        {
            if (Equals(style, value))
            {
                return;
            }
            value?.Validate("a dropdown's Style");
            Set(ref style, value, Invalidation.Measure, nameof(Style));
        }
    }

    /// <summary>Whether its list is open.</summary>
    public bool IsOpen
    {
        get
        {
            return popup != null;
        }
    }

    // The open list's popup, while it is open.
    internal Popup? Popup
    {
        get
        {
            return popup;
        }
    }

    /// <summary>The label of the option the value chooses; empty if none does.</summary>
    public string Label
    {
        get
        {
            foreach (DropdownOption<T> option in options)
            {
                if (EqualityComparer<T>.Default.Equals(option.Value, Value.Value))
                {
                    return option.Label;
                }
            }
            return "";
        }
    }

    /// <inheritdoc/>
    public override InputBehavior? Behavior
    {
        get
        {
            return behavior;
        }
    }

    /// <inheritdoc/>
    public override Type? ParamsType
    {
        get
        {
            return null;
        }
    }

    /// <inheritdoc/>
    public override bool MeasuresWithoutChildren
    {
        get
        {
            return true;
        }
    }

    /// <inheritdoc/>
    public override Extent MeasureWidth(MeasureContext context)
    {
        TextSetting setting = Setting;
        float widest = 0;
        foreach (DropdownOption<T> option in options)
        {
            widest = Math.Max(widest, LineWidth(setting, option.Label));
        }
        float width = widest + ArrowSpan(setting);
        return new Extent(width, width);
    }

    /// <inheritdoc/>
    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        TextSetting setting = Setting;
        // The tallest line of any option beside the arrow, so choosing never resizes it, as its width doesn't change either.
        TextMetrics tallest = Line(setting, EffectiveStyle.Arrow);
        foreach (DropdownOption<T> option in options)
        {
            TextMetrics line = Line(setting, EffectiveStyle.Arrow + option.Label);
            if (line.Height > tallest.Height)
            {
                tallest = line;
            }
        }
        return new ExtentHeight(tallest.Height, tallest.Height, tallest.FirstBaseline);
    }

    /// <inheritdoc/>
    public override void Arrange(ArrangeContext context, Vector2F size)
    {
        if (context.ChildCount > 0)
        {
            Log.ErrorOnce($"UI layout: node {context.NodeId} is a dropdown, which has no place for children; they stay unplaced.", "ui", this);
        }
        for (int index = 0; index < context.ChildCount; index++)
        {
            context.Child(index).Skip();
        }
    }

    /// <inheritdoc/>
    public override void Paint(PaintContext context, Vector2F size)
    {
        TextSetting setting = Setting;
        bool rtl = context.Node.EffectiveDirection == Direction.Rtl;
        Color ink = setting.Ink(null, context.Node);
        string arrow = EffectiveStyle.Arrow;
        float arrowWidth = LineWidth(setting, arrow);
        float labelWidth = Math.Max(0, size.X - ArrowSpan(setting));
        labelGlyphs.Paint(context, new Vector2F(WidgetParts.PhysicalX(0, labelWidth, size.X, rtl), 0), Label, setting, labelWidth, TextAlign.Start, ink);
        if (arrow.Length > 0)
        {
            arrowGlyphs.Paint(context, new Vector2F(WidgetParts.PhysicalX(size.X - arrowWidth, arrowWidth, size.X, rtl), 0), arrow, setting, arrowWidth, TextAlign.Start, ink);
        }
    }

    /// <inheritdoc/>
    public override Semantics? Describe()
    {
        return new Semantics { Role = SemanticRole.Button, Value = Label, Expanded = IsOpen };
    }

    /// <summary>Closes the list, if it is open, choosing nothing.</summary>
    public void Close()
    {
        if (popup == null)
        {
            return;
        }
        // Closed elsewhere (its layer's popups are the app's too): only the dropdown's record of it goes.
        if (popup.Layer.PopupList.Contains(popup))
        {
            popup.Layer.Close(popup);
        }
        Forget();
    }

    private void Forget()
    {
        if (popup == null)
        {
            return;
        }
        if (watched != null)
        {
            watched.Updated -= CheckOpen;
            watched = null;
        }
        popup = null;
        items.Clear();
    }

    // The list is open only while its dropdown can still hear it: placed, enabled and still this layout's node, with the popup still open. Checked after every input update, so however the dropdown went (removed, hidden, disabled, its layout replaced), its list goes with it.
    private void CheckOpen(UiInput input)
    {
        if (popup == null)
        {
            return;
        }
        Node owner = popup.Owner;
        if (!popup.Layer.PopupList.Contains(popup))
        {
            Forget();
        }
        else if (Owner != owner || !owner.IsPlaced || !owner.IsEnabled)
        {
            Close();
        }
    }

    private StyleDropdown EffectiveStyle
    {
        get
        {
            Node node = Owner ?? throw new InvalidOperationException("UI dropdown: measured or painted with no node.");
            return style ?? node.Root.Theme.DropdownParts;
        }
    }

    private static TextMetrics Line(TextSetting setting, string text)
    {
        return setting.Library.Break(text, setting.Families, setting.Style, LineWidth(setting, text) + Lengths.FitSlack);
    }

    private TextSetting Setting
    {
        get
        {
            Node node = Owner ?? throw new InvalidOperationException("UI dropdown: measured or painted with no node.");
            return TextSetting.Resolve(node, null, null, null, null);
        }
    }

    // A single line's width: the text unwrapped.
    private static float LineWidth(TextSetting setting, string text)
    {
        return text.Length == 0 ? 0 : setting.Library.Measure(text, setting.Families, setting.Style).Max;
    }

    // The arrow and the gap before it.
    private float ArrowSpan(TextSetting setting)
    {
        StyleDropdown look = EffectiveStyle;
        return look.Arrow.Length == 0 ? 0 : look.Gap + LineWidth(setting, look.Arrow);
    }

    // Opens the list below the dropdown, in the dropdown's own layer.
    private void Open(UiUser user)
    {
        if (popup != null && !popup.Layer.PopupList.Contains(popup))
        {
            Forget();
        }
        if (popup != null || Owner is not Node node || node.Top().RootInfo is not RootInfo placed)
        {
            // Expected: an activation arriving as the list opened, or after the dropdown left the tree.
            return;
        }
        Node list = node.Root.CreateNode();
        list.StyleSlot = StyleSlot.DropdownList;
        list.Layout = new LayoutStack(Axis.Vertical);
        list.Semantics = new Semantics { Role = SemanticRole.List };
        // A press on the list's own padding is inside it, not an outside press that closes it.
        list.Hit = HitMode.Self;
        list.NavEdge = NavEdge.Wrap;
        list.MinWidth = node.Bounds.Size.X;
        list.Behaviors.Add(new ListInput(this));
        BuildItems(list);
        popup = placed.Layer.Open(list, node, new Placement(node, PlacementSide.Bottom, Align.Start, Vector2F.Zero, Flip: true, Clamp: true));
        popup.OutsidePress = pointer =>
        {
            Close();
            // The press that closes the list does nothing else.
            return false;
        };
        watched = node.Root.Input;
        if (watched != null)
        {
            watched.Updated += CheckOpen;
        }
    }

    private void BuildItems(Node list)
    {
        while (list.Children.Count > 0)
        {
            list.Remove(list.Children[^1]);
        }
        items.Clear();
        Node? chosen = null;
        foreach (DropdownOption<T> option in options)
        {
            T value = option.Value;
            Node item = Widgets.Button(list.Root, new InputButton { Activated = user => Choose(value) });
            item.StyleSlot = StyleSlot.DropdownItem;
            item.Width = SizeSpec.Grow(1);
            item.Layout = new LayoutStack(Axis.Vertical);
            item.Add(Widgets.Label(list.Root, option.Label));
            list.Add(item);
            items.Add((item, value));
            if (chosen == null && EqualityComparer<T>.Default.Equals(value, Value.Value))
            {
                chosen = item;
            }
        }
        list.DefaultFocus = chosen;
        MarkItems();
    }

    // Which item is the chosen one, for assistive tech.
    private void MarkItems()
    {
        foreach ((Node item, T value) in items)
        {
            item.Semantics = new Semantics { Role = SemanticRole.ListItem, Selected = EqualityComparer<T>.Default.Equals(value, Value.Value) };
        }
    }

    private void Choose(T value)
    {
        if (!EqualityComparer<T>.Default.Equals(Value.Value, value))
        {
            Value.Propose(value);
        }
        Close();
    }

    // A button's activation opens the list, and assistive tech can open and close it.
    private sealed class DropdownInput : InputBehavior
    {
        private readonly LayoutDropdown<T> dropdown;
        private readonly InputButton button;

        public DropdownInput(LayoutDropdown<T> dropdown)
        {
            this.dropdown = dropdown;
            button = new InputButton { Activated = dropdown.Open };
        }

        public override void Press(PointerPress press)
        {
            button.Press(press);
        }

        public override void Ended(PointerEnd end)
        {
            button.Ended(end);
        }

        public override void Navigate(NavInput nav)
        {
            button.Navigate(nav);
        }

        public override void Assist(SemanticRequest request)
        {
            if (request.Action == SemanticAction.Expand)
            {
                dropdown.Open(request.User);
                request.Use();
            }
            else if (request.Action == SemanticAction.Collapse)
            {
                dropdown.Close();
                request.Use();
            }
        }
    }

    // Back inside the open list closes it.
    private sealed class ListInput : InputBehavior
    {
        private readonly LayoutDropdown<T> dropdown;

        public ListInput(LayoutDropdown<T> dropdown)
        {
            this.dropdown = dropdown;
        }

        public override void Navigate(NavInput nav)
        {
            if (nav.Action != NavAction.Back)
            {
                return;
            }
            nav.Use();
            if (nav.Phase == NavPhase.Released && !nav.Cancelled)
            {
                dropdown.Close();
            }
        }
    }
}
