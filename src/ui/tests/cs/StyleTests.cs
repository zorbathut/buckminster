using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Buckminster.Input;
using Buckminster.Text;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

// Looks: themes and their checks, a look per interaction state, the focus ring, padding from a look, and text and ink a look passes to its subtree.
[TestFixture]
public class UiStyleTests : UiInputFixture
{
    private static readonly Color NormalFill = Color.Linear(0.1f, 0, 0, 1);
    private static readonly Color HoveredFill = Color.Linear(0.2f, 0, 0, 1);
    private static readonly Color PressedFill = Color.Linear(0.3f, 0, 0, 1);
    private static readonly Color DisabledFill = Color.Linear(0.4f, 0, 0, 1);
    private static readonly Color NormalInk = Color.Linear(0, 0.1f, 0, 1);
    private static readonly Color HoveredInk = Color.Linear(0, 0.2f, 0, 1);
    private static readonly Color Ring = Color.Linear(0, 0, 1, 1);

    private static StyleBox Stately()
    {
        return new StyleBox
        {
            Normal = new StyleLook { Fill = NormalFill, CornerRadius = 5, Ink = NormalInk },
            Hovered = new StyleLook { Fill = HoveredFill, Ink = HoveredInk },
            Pressed = new StyleLook { Fill = PressedFill },
            Disabled = new StyleLook { Fill = DisabledFill },
            Focus = new StyleLook { BorderWidth = 2, Border = Ring },
        };
    }

    private static Color FillOf(UiNode node)
    {
        node.Root!.Paint();
        return node.DrawList[0].Fill;
    }

    // ---------- Themes

    [Test]
    public void Theme_AStyleThatFailsItsChecks_IsRefusedNamingIt()
    {
        UiRoot root = UiTest.Root(100, 100);
        Theme bad = new Theme { Button = new StyleBox { Hovered = new StyleLook { CornerRadius = -1 } } };
        ArgumentException error = Assert.Throws<ArgumentException>(() => root.Theme = bad)!;
        Assert.That(error.Message, Does.Contain("Theme.Button.Hovered"));
        Theme family = new Theme { Text = new StyleText { Family = "Nowhere Sans" } };
        Assert.That(() => new UiRoot(new Vector2F(10, 10), 1, null, family), Throws.ArgumentException.With.Message.Contains("Theme.Text"));
        using FontLibrary fonts = new FontLibrary();
        root.Fonts = fonts;
        Assert.That(() => root.Theme = family, Throws.ArgumentException.With.Message.Contains("Nowhere Sans"));
        UiNode node = new UiNode();
        root.Join(node);
        Assert.That(() => node.Style = new StyleBox { Padding = new Thickness(-1, 0, 0, 0) }, Throws.ArgumentException.With.Message.Contains($"node {node.Id}"));
    }

    // Theme.Validate lists its members by hand: each must be there, or a theme missing that look (a Dec record leaving it out) would be taken and fail somewhere far from its cause.
    [Test]
    public void Theme_EveryMemberIsChecked()
    {
        UiRoot root = UiTest.Root(100, 100);
        PropertyInfo[] members = typeof(Theme).GetProperties(BindingFlags.Public | BindingFlags.Instance).OrderBy(property => property.Name, StringComparer.Ordinal).ToArray();
        Assert.That(members.Select(member => member.Name), Is.SupersetOf(new[] { "Text", "Panel", "Button", "Tooltip" }));
        foreach (PropertyInfo member in members)
        {
            Theme missing = new Theme();
            member.SetValue(missing, null);
            Assert.That(() => root.Theme = missing, Throws.ArgumentException.With.Message.Contains(member.Name), member.Name);
        }
    }

    [Test]
    public void Theme_AWidgetsPartThatFailsItsChecks_IsRefusedNamingIt()
    {
        UiRoot root = UiTest.Root(100, 100);
        Assert.That(() => root.Theme = new Theme { Progress = new StyleProgress { Thickness = -1 } }, Throws.ArgumentException.With.Message.Contains("Theme.Progress's Thickness"));
        Assert.That(() => root.Theme = new Theme { CheckBoxParts = new StyleIndicator { Size = -1 } }, Throws.ArgumentException.With.Message.Contains("Theme.CheckBoxParts's Size"));
        Assert.That(() => root.Theme = new Theme { RadioParts = new StyleIndicator { Mark = new StyleBox { Padding = new Thickness(-1, 0, 0, 0) } } }, Throws.ArgumentException.With.Message.Contains("Theme.RadioParts.Mark"));
        Assert.That(() => root.Theme = new Theme { SliderParts = new StyleSlider { Thumb = null! } }, Throws.ArgumentException.With.Message.Contains("Theme.SliderParts has no Thumb"));
        Assert.That(() => root.Theme = new Theme { DropdownParts = new StyleDropdown { Arrow = null! } }, Throws.ArgumentException.With.Message.Contains("Theme.DropdownParts"));
        LayoutSlider slider = new LayoutSlider();
        Assert.That(() => slider.Style = new StyleSlider { Width = float.NaN }, Throws.ArgumentException.With.Message.Contains("a slider's Style"));
    }

    // A data layer (Dec) builds objects through a no-argument constructor and sets their members, skipping any other constructor: every look type must be buildable that way, or a look written as data could never load.
    [Test]
    public void StyleTypes_AreBuildableThroughANoArgumentConstructorAndSetters()
    {
        Type[] types = typeof(Theme).Assembly.GetTypes().Where(type => type.IsPublic && type.IsClass && (type.Name.StartsWith("Style", StringComparison.Ordinal) || type == typeof(StyleLook) || type == typeof(Theme))).OrderBy(type => type.Name, StringComparer.Ordinal).ToArray();
        Assert.That(types.Select(type => type.Name), Is.SupersetOf(new[] { "StyleLook", "StyleBox", "StyleText", "StyleTooltip", "Theme" }));
        foreach (Type type in types)
        {
            Assert.That(type.GetConstructor(Type.EmptyTypes), Is.Not.Null, $"{type.Name} has no public no-argument constructor");
            object built = Activator.CreateInstance(type)!;
            foreach (PropertyInfo property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(property => property.DeclaringType == type && property.Name != "EqualityContract"))
            {
                Assert.That(property.SetMethod, Is.Not.Null, $"{type.Name}.{property.Name} can't be set");
                Assert.That(property.PropertyType.IsInterface, Is.False, $"{type.Name}.{property.Name} is an interface, which a data layer can't build");
            }
            Assert.That(built, Is.Not.Null);
        }
    }

    [Test]
    public void Slot_ShowsTheThemesLook_AndFollowsATheme()
    {
        UiInputRig rig = new UiInputRig();
        rig.Root.Theme = new Theme { Panel = new StyleBox { Normal = new StyleLook { Fill = NormalFill } } };
        UiNode panel = rig.Box(rig.Page, 0, 0, 50, 50);
        panel.StyleSlot = StyleSlot.Panel;
        rig.Layout();
        Assert.That(FillOf(panel), Is.EqualTo(NormalFill));
        rig.Root.Theme = new Theme { Panel = new StyleBox { Normal = new StyleLook { Fill = HoveredFill } } };
        rig.Layout();
        Assert.That(FillOf(panel), Is.EqualTo(HoveredFill));
        panel.Style = new StyleBox { Normal = new StyleLook { Fill = PressedFill } };
        Assert.That(FillOf(panel), Is.EqualTo(PressedFill), "the node's own look wins");
        panel.Style = null;
        panel.StyleSlot = StyleSlot.None;
        rig.Root.Paint();
        Assert.That(panel.DrawList, Is.Empty);
    }

    [Test]
    public void ThemeSwap_LaysOutAgain_ForPaddingFromALook()
    {
        UiRoot root = UiTest.Root(200, 100);
        UiNode row = UiTest.Layer(root, Axis.Horizontal);
        UiNode panel = UiTest.Add(row, new UiPaintProbe(10, 10));
        panel.StyleSlot = StyleSlot.Panel;
        root.UpdateLayout();
        Assert.That(panel.Size.X, Is.EqualTo(10));
        root.Theme = new Theme { Panel = new StyleBox { Padding = new Thickness(1, 2, 3, 4) } };
        Assert.That(panel.IsWidthMeasured, Is.False);
        root.UpdateLayout();
        Assert.That(panel.Size.X, Is.EqualTo(14));
        Assert.That(panel.EffectivePadding, Is.EqualTo(new Thickness(1, 2, 3, 4)));
        panel.Padding = new Thickness(0, 0, 0, 0);
        root.UpdateLayout();
        Assert.That(panel.Size.X, Is.EqualTo(10), "an explicit padding wins over the look's");
    }

    // ---------- States

    [Test]
    public void States_DisabledBeatsPressedBeatsHovered()
    {
        UiInputRig rig = new UiInputRig();
        UiNode button = rig.Box(rig.Page, 0, 0, 50, 50);
        button.Style = Stately();
        rig.Record(button, "button", UiInputRecorder.Join.Track);
        rig.Layout();
        Assert.That(FillOf(button), Is.EqualTo(NormalFill));
        rig.Move(10, 10);
        Assert.That(FillOf(button), Is.EqualTo(HoveredFill));
        rig.Press(10, 10);
        Assert.That(FillOf(button), Is.EqualTo(PressedFill));
        button.Enabled = false;
        Assert.That(FillOf(button), Is.EqualTo(DisabledFill));
        button.Enabled = true;
        rig.Release(10, 10);
        rig.Move(100, 100);
        Assert.That(FillOf(button), Is.EqualTo(NormalFill));
    }

    [Test]
    public void SparseLook_FallsBackToNormal_FieldByField()
    {
        UiInputRig rig = new UiInputRig();
        UiNode button = rig.Box(rig.Page, 0, 0, 50, 50);
        button.Style = Stately();
        rig.Layout();
        rig.Move(10, 10);
        rig.Root.Paint();
        Assert.That(button.DrawList[0].Fill, Is.EqualTo(HoveredFill));
        Assert.That(button.DrawList[0].CornerRadius, Is.EqualTo(5), "Hovered gives no radius, so Normal's applies");
    }

    [Test]
    public void FocusRing_DrawsAfterTheChildren_OnlyWhileFocusIsVisible()
    {
        UiInputRig rig = new UiInputRig();
        rig.Layer.Navigation = true;
        UiNode button = rig.Box(rig.Page, 0, 0, 50, 50);
        button.Style = Stately();
        button.Focusable = Focusable.Navigation;
        UiNode child = rig.Box(button, 0, 0, 50, 50);
        child.Painter = new PainterBox(Color.White, 0, 0, Color.White);
        rig.Layout();
        rig.Input.Update(0);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(button));
        rig.Root.Paint();
        Assert.That(button.OverlayList, Is.Empty, "focus isn't visible until keys or navigation are used");
        rig.Down(KeyCode.ArrowDown);
        rig.Up(KeyCode.ArrowDown);
        Assert.That(rig.Input.PrimaryUser.FocusVisible, Is.True);
        rig.Root.Paint();
        Assert.That(button.OverlayList.Select(command => command.Border), Is.EqualTo(new[] { Ring }));
        List<VertexUi> vertices = UiGeometry.Build(rig.Root, rig.Root.SurfaceSize, new GlyphAtlas()).SelectMany(batch => batch.Vertices).ToList();
        Assert.That(vertices[^1].Border, Is.EqualTo(Ring.Premultiply()), "the ring is drawn last, over the child");
        rig.Move(10, 10);
        rig.Move(30, 30);
        Assert.That(rig.Input.PrimaryUser.FocusVisible, Is.False);
        rig.Root.Paint();
        Assert.That(button.OverlayList, Is.Empty);
    }

    // ---------- Text and ink

    private static (UiInputRig Rig, UiNode Button, UiNode Label) LabelledButton(FontLibrary fonts, StyleBox look)
    {
        UiInputRig rig = new UiInputRig();
        rig.Root.Fonts = fonts;
        UiNode button = rig.Box(rig.Page, 0, 0, 100, 40);
        button.Style = look;
        UiNode label = rig.Box(button, 0, 0, 100, 40, HitMode.Children);
        label.Layout = new LayoutText("Go");
        rig.Layout();
        return (rig, button, label);
    }

    private static GlyphRun Run(UiNode label)
    {
        label.Root!.Paint();
        return label.DrawList.Single(command => command.Glyphs != null).Glyphs!;
    }

    private static Color InkOf(UiNode label)
    {
        label.Root!.Paint();
        return label.DrawList.Single(command => command.Glyphs != null).Fill;
    }

    [Test]
    public void Text_ALabelTakesItsButtonsText_AndFollowsItsInk()
    {
        using FontLibrary fonts = new FontLibrary();
        StyleBox look = Stately() with { Text = new StyleText { Size = 30, Color = Color.White } };
        (UiInputRig rig, UiNode button, UiNode label) = LabelledButton(fonts, look);
        Assert.That(Run(label).Size, Is.EqualTo(30));
        Assert.That(InkOf(label), Is.EqualTo(NormalInk), "a look's ink beats its text colour");
        rig.Root.UpdateLayout();
        rig.Move(10, 10);
        Assert.That(label.IsWidthMeasured, Is.True, "hover only repaints the label");
        Assert.That(InkOf(label), Is.EqualTo(HoveredInk));
        button.Style = look with { Text = look.Text! with { Size = 20 } };
        Assert.That(label.IsWidthMeasured, Is.False, "a new inherited size measures the label again");
        rig.Layout();
        Assert.That(Run(label).Size, Is.EqualTo(20));
    }

    [Test]
    public void Text_EachLevelOfTheChain_BeatsTheNext()
    {
        using FontLibrary fonts = new FontLibrary();
        StyleBox look = new StyleBox { Text = new StyleText { Size = 30, Color = HoveredFill } };
        (UiInputRig rig, UiNode button, UiNode label) = LabelledButton(fonts, look);
        LayoutText text = (LayoutText)label.Layout!;
        Assert.That((Run(label).Size, InkOf(label)), Is.EqualTo((30f, HoveredFill)), "the button's look's text, with no ink, gives its own colour");
        button.TextStyle = new StyleText { Size = 25, Color = PressedFill };
        rig.Layout();
        Assert.That((Run(label).Size, InkOf(label)), Is.EqualTo((25f, PressedFill)), "a node's own text style beats its look's");
        text.Style = new StyleText { Size = 22, Color = DisabledFill };
        rig.Layout();
        Assert.That((Run(label).Size, InkOf(label)), Is.EqualTo((22f, DisabledFill)), "the text's own style beats what it inherits");
        text.Size = 18;
        text.Color = Ring;
        rig.Layout();
        Assert.That((Run(label).Size, InkOf(label)), Is.EqualTo((18f, Ring)), "the text's own fields beat its style");
        text.Style = null;
        text.Size = null;
        text.Color = null;
        button.TextStyle = null;
        button.Style = null;
        rig.Layout();
        Assert.That((Run(label).Size, InkOf(label)), Is.EqualTo((16f, Color.Black)), "with nothing set, the theme's text style");
    }

    [Test]
    public void Text_PopupContent_StartsFromTheTheme_NotItsOwner()
    {
        using FontLibrary fonts = new FontLibrary();
        (UiInputRig rig, UiNode button, UiNode label) = LabelledButton(fonts, Stately() with { Text = new StyleText { Size = 30 } });
        UiNode content = new UiNode();
        content.Layout = new LayoutText("menu");
        rig.Layer.Open(content, button, new Placement(button, PlacementSide.Bottom, Align.Start, default, false, false));
        rig.Layout();
        rig.Move(10, 10);
        Assert.That(content.InheritedTextStyle, Is.SameAs(rig.Root.Theme.Text));
        Assert.That(content.InheritedInk, Is.Null);
        Assert.That(InkOf(content), Is.EqualTo(Color.Black));
        Assert.That(label.InheritedInk, Is.EqualTo(HoveredInk));
    }
    [Test]
    public void Text_ATextsOwnStyleColour_BeatsInheritedInk()
    {
        using FontLibrary fonts = new FontLibrary();
        (UiInputRig _, UiNode _, UiNode label) = LabelledButton(fonts, Stately());
        Assert.That(InkOf(label), Is.EqualTo(NormalInk));
        ((LayoutText)label.Layout!).Style = new StyleText { Color = Ring };
        Assert.That(InkOf(label), Is.EqualTo(Ring));
    }

    [Test]
    public void ThemeSwap_ReachesInheritedTextAndInk()
    {
        using FontLibrary fonts = new FontLibrary();
        (UiInputRig rig, UiNode button, UiNode label) = LabelledButton(fonts, Stately());
        button.Style = null;
        button.StyleSlot = StyleSlot.Button;
        rig.Root.Theme = new Theme { Button = Stately() with { Text = new StyleText { Size = 24 } } };
        rig.Layout();
        Assert.That((Run(label).Size, InkOf(label)), Is.EqualTo((24f, NormalInk)));
        rig.Root.Theme = new Theme { Button = Stately() with { Normal = new StyleLook { Ink = Ring }, Text = new StyleText { Size = 12 } } };
        Assert.That(label.IsWidthMeasured, Is.False);
        rig.Layout();
        Assert.That((Run(label).Size, InkOf(label)), Is.EqualTo((12f, Ring)));
    }

    [Test]
    public void APopupReopenedAfterAThemeSwap_ShowsTheNewTheme()
    {
        UiInputRig rig = new UiInputRig();
        UiNode anchor = rig.Box(rig.Page, 0, 0, 10, 10);
        UiNode content = new UiNode();
        content.Layout = new UiPaintProbe(10, 10);
        content.StyleSlot = StyleSlot.Panel;
        Popup popup = rig.Layer.Open(content, anchor, new Placement(anchor, PlacementSide.Bottom, Align.Start, default, false, false));
        rig.Root.Theme = new Theme { Panel = new StyleBox { Normal = new StyleLook { Fill = NormalFill } } };
        rig.Layout();
        Assert.That(FillOf(content), Is.EqualTo(NormalFill));
        rig.Layer.Close(popup);
        rig.Root.Theme = new Theme { Panel = new StyleBox { Padding = new Thickness(5, 5, 5, 5), Normal = new StyleLook { Fill = HoveredFill } } };
        rig.Layer.Open(content, anchor, new Placement(anchor, PlacementSide.Bottom, Align.Start, default, false, false));
        rig.Layout();
        Assert.That(FillOf(content), Is.EqualTo(HoveredFill));
        Assert.That(content.Size, Is.EqualTo(new Vector2F(20, 20)));
    }

}
