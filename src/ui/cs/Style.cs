using System;
using System.Collections.Generic;
using Buckminster.Text;

namespace Buckminster.Ui;

// Style types are immutable records with a no-argument constructor and init members, holding only data (fonts are named, never held), and check nothing as they are built: a data layer that builds them without running a constructor (Dec) must produce exactly what code does. Validation runs where both meet a root: when a theme is assigned to it (Theme.Validate), when a style is set on one of its nodes, and when a node with a style joins it. A family is checked against the root's fonts at that point; one a later change of fonts no longer has fails that text's layout, reported.

/// <summary>How text is set: its font, size, weight and colour. Text takes its own style (<see cref="UiLabel.LabelStyle"/>, <see cref="UiTextField.FieldStyle"/>), else that of the nearest node up its parent chain that sets one (<see cref="UiNode.TextStyle"/>, or a <see cref="StyleBox.Text"/>), else the theme's <see cref="Theme.Text"/>; popup content starts again from the theme rather than taking its owner's.</summary>
public sealed record class StyleText
{
    /// <summary>The font family's own name, registered in the root's <see cref="UiRoot.Fonts"/>; null for the library's default font.</summary>
    public string? Family { get; init; }

    /// <summary>The size in logical units (an em). Finite and positive.</summary>
    public float Size { get; init; } = 16;

    /// <summary>The weight, 1 to 1000 (400 regular, 700 bold).</summary>
    public float Weight { get; init; } = 400;

    /// <summary>The colour (straight alpha). Text whose own style this is takes it; text inheriting it takes the nearest look's ink (<see cref="StyleLook.Ink"/>) first, if there is one.</summary>
    public Color Color { get; init; } = Color.Black;

    // The family is checked against root's fonts when there is a root to check it against.
    internal void Validate(string where, UiRoot? root)
    {
        if (!float.IsFinite(Size) || Size <= 0)
        {
            throw new ArgumentException($"UI style: {where}'s Size must be finite and positive, not {Size}.");
        }
        if (!float.IsFinite(Weight) || Weight < 1 || Weight > 1000)
        {
            throw new ArgumentException($"UI style: {where}'s Weight must be between 1 and 1000, not {Weight}.");
        }
        if (Family != null && root != null)
        {
            root.FamilyOf(Family, where);
        }
    }
}

/// <summary>A box's look in one interaction state. Every field is optional: in <see cref="StyleBox.Normal"/> a null means none (no fill, square corners, no border, no ink), and in the other states it means Normal's value.</summary>
public sealed record class StyleLook
{
    /// <summary>The colour inside the border.</summary>
    public Color? Fill { get; init; }

    /// <summary>The corners' radius, capped by half the box's smaller side when drawn. Finite and non-negative.</summary>
    public float? CornerRadius { get; init; }

    /// <summary>The border's width, inside the box's edge. Finite and non-negative.</summary>
    public float? BorderWidth { get; init; }

    /// <summary>The border's colour.</summary>
    public Color? Border { get; init; }

    /// <summary>The colour of text inside the box that sets no colour of its own: a button's label follows its button's hover and press through it. A box whose style gives no ink in any state passes its ancestors' through.</summary>
    public Color? Ink { get; init; }

    internal void Validate(string where)
    {
        if (CornerRadius is float radius && !Lengths.IsLength(radius))
        {
            throw new ArgumentException($"UI style: {where}'s CornerRadius must be finite and non-negative, not {radius}.");
        }
        if (BorderWidth is float width && !Lengths.IsLength(width))
        {
            throw new ArgumentException($"UI style: {where}'s BorderWidth must be finite and non-negative, not {width}.");
        }
    }

    internal bool HasInk
    {
        get
        {
            return Ink != null;
        }
    }
}

/// <summary>A node's look (<see cref="UiNode.Style"/>): its padding, a box per interaction state, a focus ring, and the text style its subtree takes. The box changes with the node's state (disabled, then pressed, then hovered, then normal, the first that applies), field by field over <see cref="Normal"/>; padding and text never change with state, so a state change only repaints.</summary>
public sealed record class StyleBox
{
    /// <summary>Space between the node's edges and its content, unless the node sets its own <see cref="UiNode.Padding"/>.</summary>
    public Thickness Padding { get; init; }

    /// <summary>The look with no state applying.</summary>
    public StyleLook Normal { get; init; } = new StyleLook();

    /// <summary>Overrides while a pointer hovers the node.</summary>
    public StyleLook? Hovered { get; init; }

    /// <summary>Overrides while the node is pressed, by a pointer or a held Accept (<see cref="UiNode.IsPressed"/>).</summary>
    public StyleLook? Pressed { get; init; }

    /// <summary>Overrides while the node isn't enabled (<see cref="UiNode.IsEnabled"/>).</summary>
    public StyleLook? Disabled { get; init; }

    /// <summary>A box drawn over the node and its children, inside its edge, while any user focuses it with focus visible (<see cref="UiUser.FocusVisible"/>); null for none. Its null fields mean none, except the corner radius, which follows the box's. Its ink is unused.</summary>
    public StyleLook? Focus { get; init; }

    /// <summary>The text style the node's subtree takes, unless the node sets its own <see cref="UiNode.TextStyle"/>; null to pass its ancestors' through.</summary>
    public StyleText? Text { get; init; }

    internal void Validate(string where, UiRoot? root)
    {
        if (!Lengths.IsThickness(Padding))
        {
            throw new ArgumentException($"UI style: {where}'s Padding must be finite and non-negative on every side, not {Padding}.");
        }
        if (Normal == null)
        {
            throw new ArgumentException($"UI style: {where} has no Normal look.");
        }
        Normal.Validate(where + ".Normal");
        Hovered?.Validate(where + ".Hovered");
        Pressed?.Validate(where + ".Pressed");
        Disabled?.Validate(where + ".Disabled");
        Focus?.Validate(where + ".Focus");
        Text?.Validate(where + ".Text", root);
    }

    // Whether the box sets ink in any state, which makes it the ink source for its subtree.
    internal bool HasInk
    {
        get
        {
            return Normal.HasInk || (Hovered?.HasInk ?? false) || (Pressed?.HasInk ?? false) || (Disabled?.HasInk ?? false);
        }
    }

    internal StyleLook? LookFor(BoxState state)
    {
        return state switch
        {
            BoxState.Disabled => Disabled,
            BoxState.Pressed => Pressed,
            BoxState.Hovered => Hovered,
            _ => null,
        };
    }

    internal ResolvedBox Resolve(BoxState state)
    {
        StyleLook? over = LookFor(state);
        return new ResolvedBox(
            over?.Fill ?? Normal.Fill ?? Color.Transparent,
            over?.CornerRadius ?? Normal.CornerRadius ?? 0,
            over?.BorderWidth ?? Normal.BorderWidth ?? 0,
            over?.Border ?? Normal.Border ?? Color.Transparent);
    }

    internal Color? InkFor(BoxState state)
    {
        return LookFor(state)?.Ink ?? Normal.Ink;
    }

    internal ResolvedBox ResolveFocus(BoxState state)
    {
        StyleLook focus = Focus!;
        return new ResolvedBox(focus.Fill ?? Color.Transparent, focus.CornerRadius ?? Resolve(state).CornerRadius, focus.BorderWidth ?? 0, focus.Border ?? Color.Transparent);
    }
}

/// <summary>How tooltips look: the box their content sits in (its text style included), and where it sits against the node it describes. How long the pointer must rest before one shows is input's (<see cref="UiInput.TooltipDelay"/>).</summary>
public sealed record class StyleTooltip
{
    /// <summary>The tooltip's box, and through its <see cref="StyleBox.Text"/>, its text.</summary>
    public StyleBox Box { get; init; } = new StyleBox();

    /// <summary>Where the tooltip sits from the bottom-start corner of the node it describes, in logical units; it flips above and is kept on the surface when it doesn't fit.</summary>
    public Vector2F Offset { get; init; }

    /// <summary>The widest a text tooltip asks to be, in ems of its text size, before it wraps.</summary>
    public float WrapWidth { get; init; } = 35;

    internal void Validate(string where, UiRoot? root)
    {
        if (Box == null)
        {
            throw new ArgumentException($"UI style: {where} has no Box.");
        }
        Box.Validate(where + ".Box", root);
        if (!float.IsFinite(Offset.X) || !float.IsFinite(Offset.Y))
        {
            throw new ArgumentException($"UI style: {where}'s Offset must be finite, not {Offset}.");
        }
        if (!float.IsFinite(WrapWidth) || WrapWidth <= 0)
        {
            throw new ArgumentException($"UI style: {where}'s WrapWidth must be finite and positive, not {WrapWidth}.");
        }
    }
}

/// <summary>A check box's or radio button's indicator (<see cref="UiCheckBox"/>, <see cref="UiRadio{T}"/>): a square box at the start of the row, and a mark inside it while checked. Both boxes take their node's interaction state, so the row's hover, press and disabled reach them; checked only picks <see cref="On"/> over <see cref="Off"/>.</summary>
public sealed record class StyleIndicator
{
    /// <summary>The indicator's side, in logical units. Finite and non-negative.</summary>
    public float Size { get; init; } = 16;

    /// <summary>The space between the indicator and the row's content. Finite and non-negative.</summary>
    public float Gap { get; init; } = 4;

    /// <summary>The indicator's box while unchecked. Its padding and text are unused.</summary>
    public StyleBox Off { get; init; } = new StyleBox();

    /// <summary>The indicator's box while checked; null for <see cref="Off"/>'s.</summary>
    public StyleBox? On { get; init; }

    /// <summary>The mark drawn while checked, inset from the indicator's edges by its padding.</summary>
    public StyleBox Mark { get; init; } = new StyleBox();

    internal void Validate(string where, UiRoot? root)
    {
        Lengths.CheckStyle(Size, where, nameof(Size));
        Lengths.CheckStyle(Gap, where, nameof(Gap));
        StyleParts.Check(Off, where, nameof(Off), root);
        On?.Validate(where + ".On", root);
        StyleParts.Check(Mark, where, nameof(Mark), root);
    }
}

/// <summary>A slider's parts (<see cref="UiSlider"/>): a track across its width, the fill from its start to the thumb, and the thumb. The track and fill take the node's interaction state; the thumb its own, pressed while dragged and hovered while a pointer is over it.</summary>
public sealed record class StyleSlider
{
    /// <summary>The width a slider asks for. Finite and non-negative.</summary>
    public float Width { get; init; } = 128;

    /// <summary>The track's thickness, centred across the slider. Finite and non-negative.</summary>
    public float Thickness { get; init; } = 8;

    /// <summary>The thumb's side; the slider is at least this tall. Finite and non-negative.</summary>
    public float ThumbSize { get; init; } = 16;

    /// <summary>The track's box.</summary>
    public StyleBox Track { get; init; } = new StyleBox();

    /// <summary>The fill's box, over the track from its start to the thumb's centre.</summary>
    public StyleBox Fill { get; init; } = new StyleBox();

    /// <summary>The thumb's box.</summary>
    public StyleBox Thumb { get; init; } = new StyleBox();

    internal void Validate(string where, UiRoot? root)
    {
        Lengths.CheckStyle(Width, where, nameof(Width));
        Lengths.CheckStyle(Thickness, where, nameof(Thickness));
        Lengths.CheckStyle(ThumbSize, where, nameof(ThumbSize));
        StyleParts.Check(Track, where, nameof(Track), root);
        StyleParts.Check(Fill, where, nameof(Fill), root);
        StyleParts.Check(Thumb, where, nameof(Thumb), root);
    }
}

/// <summary>A scroll view's bar (<see cref="UiScroll"/>): a track along its inline end and a thumb whose length shows how much of the content is in view. The track takes the node's disabled state; the thumb its own, pressed while dragged and hovered while a pointer is over it.</summary>
public sealed record class StyleScrollBar
{
    /// <summary>The bar's width, reserved beside the content when it overflows, unless the scroll view sets its own <see cref="UiScroll.BarThickness"/>. Finite and non-negative.</summary>
    public float Thickness { get; init; } = 8;

    /// <summary>The shortest the thumb gets, however long the content. Finite and non-negative.</summary>
    public float MinThumb { get; init; } = 16;

    /// <summary>The track's box.</summary>
    public StyleBox Track { get; init; } = new StyleBox();

    /// <summary>The thumb's box.</summary>
    public StyleBox Thumb { get; init; } = new StyleBox();

    internal void Validate(string where, UiRoot? root)
    {
        Lengths.CheckStyle(Thickness, where, nameof(Thickness));
        Lengths.CheckStyle(MinThumb, where, nameof(MinThumb));
        StyleParts.Check(Track, where, nameof(Track), root);
        StyleParts.Check(Thumb, where, nameof(Thumb), root);
    }
}

/// <summary>A progress bar's parts (<see cref="UiProgress"/>): a track, and a fill from its start as far as the value goes. Both take the node's interaction state.</summary>
public sealed record class StyleProgress
{
    /// <summary>The width a progress bar asks for. Finite and non-negative.</summary>
    public float Width { get; init; } = 128;

    /// <summary>The bar's thickness, which is the height it asks for. Finite and non-negative.</summary>
    public float Thickness { get; init; } = 16;

    /// <summary>The track's box.</summary>
    public StyleBox Track { get; init; } = new StyleBox();

    /// <summary>The fill's box.</summary>
    public StyleBox Fill { get; init; } = new StyleBox();

    internal void Validate(string where, UiRoot? root)
    {
        Lengths.CheckStyle(Width, where, nameof(Width));
        Lengths.CheckStyle(Thickness, where, nameof(Thickness));
        StyleParts.Check(Track, where, nameof(Track), root);
        StyleParts.Check(Fill, where, nameof(Fill), root);
    }
}

/// <summary>A dropdown's own parts (<see cref="UiDropdown{T}"/>): the arrow after its label. Its box is a node look (<see cref="Theme.Dropdown"/>), and so are its list's (<see cref="Theme.DropdownList"/>, <see cref="Theme.DropdownItem"/>).</summary>
public sealed record class StyleDropdown
{
    /// <summary>The arrow, as text set in the dropdown's text style and ink; empty for none.</summary>
    public string Arrow { get; init; } = "\u2304";

    /// <summary>The space between the label and the arrow. Finite and non-negative.</summary>
    public float Gap { get; init; } = 4;

    internal void Validate(string where)
    {
        if (Arrow == null)
        {
            throw new ArgumentException($"UI style: {where} has no Arrow; use \"\" for none.");
        }
        Lengths.CheckStyle(Gap, where, nameof(Gap));
    }
}

// A part's box is required: a missing one (a Dec record leaving it out) is refused by name.
internal static class StyleParts
{
    public static void Check(StyleBox? box, string where, string name, UiRoot? root)
    {
        if (box == null)
        {
            throw new ArgumentException($"UI style: {where} has no {name}.");
        }
        box.Validate($"{where}.{name}", root);
    }
}

/// <summary>Which of the theme's default looks a node takes while its own <see cref="UiNode.Style"/> is null. The engine's widgets set their own, so a node assigned no look of its own follows the theme it's shown with.</summary>
public enum StyleSlot
{
    /// <summary>No default: the node has no look unless it sets one.</summary>
    None,

    /// <summary><see cref="Theme.Panel"/>.</summary>
    Panel,

    /// <summary><see cref="Theme.Button"/>.</summary>
    Button,

    /// <summary>The tooltip box, <see cref="Theme.Tooltip"/>'s <see cref="StyleTooltip.Box"/>.</summary>
    Tooltip,

    /// <summary><see cref="Theme.CheckBox"/>.</summary>
    CheckBox,

    /// <summary><see cref="Theme.Radio"/>.</summary>
    Radio,

    /// <summary><see cref="Theme.Slider"/>.</summary>
    Slider,

    /// <summary><see cref="Theme.Dropdown"/>.</summary>
    Dropdown,

    /// <summary><see cref="Theme.DropdownList"/>.</summary>
    DropdownList,

    /// <summary><see cref="Theme.DropdownItem"/>.</summary>
    DropdownItem,
}

/// <summary>A UI's default looks, held by each <see cref="UiRoot"/>: what a node takes when it names no look of its own (<see cref="StyleSlot"/>), and the text style at the top of every chain. Data only, like every style; the fonts it names are the root's (<see cref="UiRoot.Fonts"/>). A game builds one in code, from <see cref="CreateDefault"/>'s looks or its own (each a record, so <c>with</c> derives one look from another); a different palette, such as a high-contrast one, is a second theme assigned to the root.</summary>
public sealed class Theme
{
    /// <summary>The text style where nothing up a text's chain sets one.</summary>
    public StyleText Text { get; init; } = new StyleText();

    /// <summary>A panel's look.</summary>
    public StyleBox Panel { get; init; } = new StyleBox();

    /// <summary>A button's look.</summary>
    public StyleBox Button { get; init; } = new StyleBox();

    /// <summary>A tooltip's look.</summary>
    public StyleTooltip Tooltip { get; init; } = new StyleTooltip();

    /// <summary>A check box's row.</summary>
    public StyleBox CheckBox { get; init; } = new StyleBox();

    /// <summary>A check box's indicator.</summary>
    public StyleIndicator CheckBoxParts { get; init; } = new StyleIndicator();

    /// <summary>A radio button's row.</summary>
    public StyleBox Radio { get; init; } = new StyleBox();

    /// <summary>A radio button's indicator.</summary>
    public StyleIndicator RadioParts { get; init; } = new StyleIndicator();

    /// <summary>A slider's own box, around its parts: its focus ring, mainly.</summary>
    public StyleBox Slider { get; init; } = new StyleBox();

    /// <summary>A slider's track, fill and thumb.</summary>
    public StyleSlider SliderParts { get; init; } = new StyleSlider();

    /// <summary>A scroll view's bar.</summary>
    public StyleScrollBar ScrollBar { get; init; } = new StyleScrollBar();

    /// <summary>A progress bar's track and fill.</summary>
    public StyleProgress Progress { get; init; } = new StyleProgress();

    /// <summary>A dropdown's box.</summary>
    public StyleBox Dropdown { get; init; } = new StyleBox();

    /// <summary>A dropdown's arrow.</summary>
    public StyleDropdown DropdownParts { get; init; } = new StyleDropdown();

    /// <summary>The box a dropdown's open list sits in, and through its <see cref="StyleBox.Text"/>, the list's text.</summary>
    public StyleBox DropdownList { get; init; } = new StyleBox();

    /// <summary>Each option in a dropdown's open list.</summary>
    public StyleBox DropdownItem { get; init; } = new StyleBox();

    /// <summary>The engine's default theme, set in the root's default font: light text over translucent dark boxes with small rounded corners, a pressed button darker and a hovered one lighter, and a white focus ring.</summary>
    public static Theme CreateDefault()
    {
        // Godot's default theme's numbers (scene/theme/default_theme.cpp), sRGB as authored there, so a game ported from Godot keeps its sizes and its look where it set none of its own.
        Color text = Srgb(0.875f, 0.875f, 0.875f, 1);
        Color textHover = Srgb(0.95f, 0.95f, 0.95f, 1);
        Color textPressed = Srgb(1, 1, 1, 1);
        Color textDisabled = Srgb(0.875f, 0.875f, 0.875f, 0.5f);
        Color normal = Srgb(0.1f, 0.1f, 0.1f, 0.6f);
        Color hover = Srgb(0.225f, 0.225f, 0.225f, 0.6f);
        Color pressed = Srgb(0, 0, 0, 0.6f);
        Color disabled = Srgb(0.1f, 0.1f, 0.1f, 0.3f);
        Color grabber = Srgb(1, 1, 1, 0.4f);
        Color grabberHover = Srgb(1, 1, 1, 0.75f);
        Color grabberPressed = Srgb(0.75f, 0.75f, 0.75f, 0.75f);
        StyleLook focus = new StyleLook { BorderWidth = 2, Border = Srgb(1, 1, 1, 0.75f) };
        StyleBox button = new StyleBox
        {
            Padding = new Thickness(4, 4, 4, 4),
            Normal = new StyleLook { Fill = normal, CornerRadius = 3, Ink = text },
            Hovered = new StyleLook { Fill = hover, Ink = textHover },
            Pressed = new StyleLook { Fill = pressed, Ink = textPressed },
            Disabled = new StyleLook { Fill = disabled, Ink = textDisabled },
            Focus = focus,
        };
        // Godot's check box is an empty box whose text changes with its state, around an icon; the icons here are boxes, white as Godot's.
        StyleBox row = new StyleBox
        {
            Padding = new Thickness(4, 4, 4, 4),
            Normal = new StyleLook { CornerRadius = 3, Ink = text },
            Hovered = new StyleLook { Ink = textHover },
            Pressed = new StyleLook { Ink = textPressed },
            Disabled = new StyleLook { Ink = textDisabled },
            Focus = focus,
        };
        StyleBox indicatorBox = new StyleBox
        {
            Normal = new StyleLook { Fill = normal, CornerRadius = 3, BorderWidth = 1, Border = Srgb(1, 1, 1, 0.6f) },
            Hovered = new StyleLook { Fill = hover, Border = Srgb(1, 1, 1, 0.9f) },
            Pressed = new StyleLook { Fill = pressed },
            Disabled = new StyleLook { Fill = disabled, Border = Srgb(1, 1, 1, 0.3f) },
        };
        StyleBox mark = new StyleBox
        {
            Padding = new Thickness(4, 4, 4, 4),
            Normal = new StyleLook { Fill = Srgb(1, 1, 1, 1), CornerRadius = 1 },
            Disabled = new StyleLook { Fill = Srgb(1, 1, 1, 0.5f) },
        };
        StyleBox round = indicatorBox with { Normal = indicatorBox.Normal with { CornerRadius = 8 } };
        return new Theme
        {
            Text = new StyleText { Size = 16, Weight = 400, Color = Srgb(1, 1, 1, 1) },
            Panel = new StyleBox { Normal = new StyleLook { Fill = normal } },
            Button = button,
            Tooltip = new StyleTooltip
            {
                Box = new StyleBox { Padding = new Thickness(8, 2, 8, 2), Normal = new StyleLook { Fill = Srgb(0, 0, 0, 0.5f) } },
                Offset = new Vector2F(0, 4),
            },
            CheckBox = row,
            CheckBoxParts = new StyleIndicator { Size = 16, Gap = 4, Off = indicatorBox, Mark = mark },
            Radio = row,
            RadioParts = new StyleIndicator { Size = 16, Gap = 4, Off = round, Mark = mark with { Normal = mark.Normal with { CornerRadius = 4 } } },
            Slider = new StyleBox { Focus = focus with { CornerRadius = 4 } },
            SliderParts = new StyleSlider
            {
                Width = 128,
                Thickness = 8,
                ThumbSize = 16,
                Track = new StyleBox { Normal = new StyleLook { Fill = normal, CornerRadius = 4 }, Disabled = new StyleLook { Fill = disabled } },
                Fill = new StyleBox { Normal = new StyleLook { Fill = grabber, CornerRadius = 4 }, Hovered = new StyleLook { Fill = grabberHover }, Disabled = new StyleLook { Fill = disabled } },
                Thumb = new StyleBox { Normal = new StyleLook { Fill = Srgb(1, 1, 1, 1), CornerRadius = 8 }, Hovered = new StyleLook { Fill = Srgb(1, 1, 1, 1), BorderWidth = 2, Border = Srgb(0.6f, 0.6f, 0.6f, 1) }, Pressed = new StyleLook { Fill = Srgb(0.875f, 0.875f, 0.875f, 1) }, Disabled = new StyleLook { Fill = Srgb(1, 1, 1, 0.3f) } },
            },
            ScrollBar = new StyleScrollBar
            {
                Thickness = 8,
                MinThumb = 16,
                Track = new StyleBox { Normal = new StyleLook { Fill = normal, CornerRadius = 4 } },
                Thumb = new StyleBox { Normal = new StyleLook { Fill = grabber, CornerRadius = 4 }, Hovered = new StyleLook { Fill = grabberHover }, Pressed = new StyleLook { Fill = grabberPressed } },
            },
            Progress = new StyleProgress
            {
                Width = 128,
                Thickness = 16,
                Track = new StyleBox { Normal = new StyleLook { Fill = disabled, CornerRadius = 6 } },
                Fill = new StyleBox { Normal = new StyleLook { Fill = grabber, CornerRadius = 6 } },
            },
            Dropdown = button with { Padding = new Thickness(8, 4, 8, 4) },
            DropdownParts = new StyleDropdown { Arrow = "\u2304", Gap = 4 },
            DropdownList = new StyleBox { Padding = new Thickness(4, 4, 4, 4), Normal = new StyleLook { Fill = Srgb(0.25f, 0.25f, 0.25f, 1), CornerRadius = 3, BorderWidth = 2, Border = Srgb(0.175f, 0.175f, 0.175f, 1) } },
            DropdownItem = new StyleBox
            {
                Padding = new Thickness(4, 2, 4, 2),
                Normal = new StyleLook { Ink = text },
                Hovered = new StyleLook { Fill = Srgb(0.4f, 0.4f, 0.4f, 1), Ink = textHover },
                Pressed = new StyleLook { Fill = Srgb(0.4f, 0.4f, 0.4f, 1), Ink = textPressed },
                Disabled = new StyleLook { Ink = textDisabled },
                Focus = focus,
            },
        };
    }

    // Godot authors its colours as sRGB floats; the UI's colours are linear.
    private static Color Srgb(float r, float g, float b, float a)
    {
        return Color.FromSrgb((byte)MathF.Round(r * 255), (byte)MathF.Round(g * 255), (byte)MathF.Round(b * 255), (byte)MathF.Round(a * 255));
    }

    /// <summary>The look <paramref name="slot"/> names, or null for <see cref="StyleSlot.None"/>.</summary>
    public StyleBox? Slot(StyleSlot slot)
    {
        return slot switch
        {
            StyleSlot.None => null,
            StyleSlot.Panel => Panel,
            StyleSlot.Button => Button,
            StyleSlot.Tooltip => Tooltip.Box,
            StyleSlot.CheckBox => CheckBox,
            StyleSlot.Radio => Radio,
            StyleSlot.Slider => Slider,
            StyleSlot.Dropdown => Dropdown,
            StyleSlot.DropdownList => DropdownList,
            StyleSlot.DropdownItem => DropdownItem,
            _ => throw new ArgumentOutOfRangeException(nameof(slot), slot, "Not a StyleSlot."),
        };
    }

    // Checks every style the theme holds against root; the root refuses a theme that fails, naming the style.
    internal void Validate(UiRoot root)
    {
        // Every member is listed here; a test holds the list to the type's properties.
        Required(Text, nameof(Text)).Validate("Theme.Text", root);
        Required(Panel, nameof(Panel)).Validate("Theme.Panel", root);
        Required(Button, nameof(Button)).Validate("Theme.Button", root);
        Required(Tooltip, nameof(Tooltip)).Validate("Theme.Tooltip", root);
        Required(CheckBox, nameof(CheckBox)).Validate("Theme.CheckBox", root);
        Required(CheckBoxParts, nameof(CheckBoxParts)).Validate("Theme.CheckBoxParts", root);
        Required(Radio, nameof(Radio)).Validate("Theme.Radio", root);
        Required(RadioParts, nameof(RadioParts)).Validate("Theme.RadioParts", root);
        Required(Slider, nameof(Slider)).Validate("Theme.Slider", root);
        Required(SliderParts, nameof(SliderParts)).Validate("Theme.SliderParts", root);
        Required(ScrollBar, nameof(ScrollBar)).Validate("Theme.ScrollBar", root);
        Required(Progress, nameof(Progress)).Validate("Theme.Progress", root);
        Required(Dropdown, nameof(Dropdown)).Validate("Theme.Dropdown", root);
        Required(DropdownParts, nameof(DropdownParts)).Validate("Theme.DropdownParts");
        Required(DropdownList, nameof(DropdownList)).Validate("Theme.DropdownList", root);
        Required(DropdownItem, nameof(DropdownItem)).Validate("Theme.DropdownItem", root);
    }

    private static T Required<T>(T? style, string name) where T : class
    {
        return style ?? throw new ArgumentException($"UI theme: {name} is required.");
    }
}

// The interaction state a box shows, in priority order.
internal enum BoxState
{
    Normal,
    Hovered,
    Pressed,
    Disabled,
}

internal readonly record struct ResolvedBox(Color Fill, float CornerRadius, float BorderWidth, Color Border)
{
    public bool IsVisible
    {
        get
        {
            return Fill.A > 0 || (BorderWidth > 0 && Border.A > 0);
        }
    }
}
