using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Buckminster.Input;
using Buckminster.Rhl;
using Buckminster.Rll;
using Buckminster.Text;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

// The UI drawn through the RHL, and the paint tests that need a real texture.
[TestFixture]
[RequiresGpu]
public class UiRenderTests
{
    private const RenderTextureFormat TargetFormat = RenderTextureFormat.Rgba8UnormSrgb;

    private sealed class Target : IDisposable
    {
        public RenderTexture Texture { get; }
        public RenderTextureView View { get; }

        public Target(RenderDevice device, uint width, uint height)
        {
            Texture = device.CreateTexture(new RenderTextureDescriptor { Width = width, Height = height, Format = TargetFormat, Usage = RenderTextureUsage.RenderAttachment | RenderTextureUsage.CopySrc });
            View = Texture.CreateView();
        }

        public void Dispose()
        {
            View.Destroy();
            Texture.Destroy();
        }
    }

    // A 4x4 sRGB texture: an opaque 2x2 centre of `centre` inside a ring of `ring` at partial alpha, given straight and premultiplied for upload, so linear filtering weighs the opaque centre against the translucent ring by coverage.
    private static Texture Ringed(Renderer renderer, byte[] centre, byte[] ring)
    {
        byte[] texels = new byte[4 * 4 * 4];
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                bool inside = x is 1 or 2 && y is 1 or 2;
                (inside ? centre : ring).CopyTo(texels, (y * 4 + x) * 4);
            }
        }
        Texels.PremultiplyRgba8Srgb(texels);
        return renderer.CreateTexture<byte>(4, 4, RenderTextureFormat.Rgba8UnormSrgb, texels, TextureContents.ColorPremultiplied);
    }

    private static UiNode Fixed(UiNode parent, Layout? layout, float width, float height)
    {
        UiNode node = UiTest.Add(parent, layout);
        node.Width = SizeSpec.Fixed(width);
        node.Height = SizeSpec.Fixed(height);
        return node;
    }

    // A game pass clears the target, then the UI draws over it at scale 1.25: a rounded, bordered, translucent panel holding a filtered image with partial-alpha edges and a scrolled list of coloured rows clipped to its viewport, an outline (a border over a transparent fill), and a popup over the panel's corner. A golden pins the SDF edges and border, the border's blend over a fill of another alpha, the snapped mapping, the clip, the premultiplied image's filtering between opaque and translucent texels, and that the UI loads what the game drew.
    [Test]
    public async Task Panel_Golden()
    {
        const float scale = 1.25f;
        Vector2F surface = new Vector2F(64, 48);
        uint width = (uint)(surface.X * scale);
        uint height = (uint)(surface.Y * scale);
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] pixels;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, width, height);
            using UiRenderer ui = new UiRenderer(renderer);
            using Texture image = Ringed(renderer, [255, 200, 40, 255], [40, 200, 255, 96]);

            UiRoot root = new UiRoot(surface, scale, null, new Theme());
            Layer main = root.AddLayer("main", new UiNode { Layout = new LayoutPin() });
            UiNode panel = UiTest.Add(main.Root, new LayoutStack(Axis.Vertical) { Gap = 2 });
            panel.LayoutParams = new ParamsPin(new[] { new Pin(0, null, 0, 4) }, new[] { new Pin(0, null, 0, 4) });
            panel.Width = SizeSpec.Fixed(52);
            panel.Height = SizeSpec.Fixed(38);
            panel.Padding = new Thickness(4, 4, 4, 4);
            panel.Painter = new PainterBox(Color.FromSrgb(0x30304AE0), 6, 1.5f, Color.FromSrgb(0xD0D0F0FF));
            Fixed(panel, new LayoutImage(image), 12, 12);
            UiNode list = Fixed(panel, new LayoutScroll { Offset = { Value = 5 } }, 40, 14);
            list.Painter = new PainterBox(Color.FromSrgb(0x000000FF), 0, 0, Color.Black);
            UiNode rows = UiTest.Add(list, new LayoutStack(Axis.Vertical));
            uint[] colours = [0xE04040FF, 0x40E040FF, 0x4040E0FF, 0xE0E040FF];
            foreach (uint colour in colours)
            {
                UiNode row = Fixed(rows, null, 30, 6);
                row.Painter = new PainterBox(Color.FromSrgb(colour), 2, 0, Color.Black);
            }
            // An outline: a border over a transparent fill, whose inner edge must not fringe dark.
            UiNode outline = UiTest.Add(main.Root, null);
            outline.LayoutParams = new ParamsPin(new[] { new Pin(0, null, 0, 44) }, new[] { new Pin(0, null, 0, 10) });
            outline.Width = SizeSpec.Fixed(10);
            outline.Height = SizeSpec.Fixed(10);
            outline.Painter = new PainterBox(Color.Transparent, 3, 2, Color.White);
            Layer popups = root.AddLayer("popups", new UiNode());
            UiNode tip = new UiNode();
            tip.Width = SizeSpec.Fixed(14);
            tip.Height = SizeSpec.Fixed(8);
            tip.Painter = new PainterBox(Color.FromSrgb(0xFFFFFFC0), 3, 0, Color.Black);
            popups.Open(tip, panel, new Placement(panel, PlacementSide.Bottom, Align.End, new Vector2F(4, -6), false, false));

            using RenderCommandEncoder encoder = context.Device.CreateCommandEncoder();
            using (Pass game = renderer.BeginPass(encoder, target.View, TargetFormat, Color.Linear(0.02f, 0.05f, 0.1f, 1.0f), null, ModeRequest.None))
            {
                game.End();
            }
            ui.Draw(root, encoder, target.View, TargetFormat, target.Texture.Width, target.Texture.Height);
            context.Device.Queue.Submit([encoder.Finish()]);
            pixels = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        Golden.Check("ui-panel", pixels, (int)width, (int)height, tolerance: 3);
    }

    // Text at scale 1.25 over a game-cleared target: a paragraph wrapped in a padded panel, centred, and a right-to-left Hebrew line from a registered fallback font. A golden pins shaping, wrapping, alignment, bidi, the glyph masks at the scaled size and their baseline snapping, the same on every host since the fonts are bundled.
    [Test]
    public async Task Text_Golden()
    {
        const float scale = 1.25f;
        Vector2F surface = new Vector2F(160, 72);
        uint width = (uint)(surface.X * scale);
        uint height = (uint)(surface.Y * scale);
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] pixels;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, width, height);
            using UiRenderer ui = new UiRenderer(renderer);
            using FontLibrary fonts = new FontLibrary();
            FontFamily hebrew = fonts.Register(TestFonts.Hebrew);

            UiRoot root = new UiRoot(surface, scale, null, new Theme());
            UiNode column = UiTest.Layer(root, Axis.Vertical);
            column.Padding = new Thickness(4, 4, 4, 4);
            UiNode panel = UiTest.Add(column, new LayoutText("Text wraps inside its panel and centres each line.") { Families = [fonts.Default], Size = 12, Align = TextAlign.Center, Color = Color.White });
            panel.Padding = new Thickness(3, 2, 3, 2);
            panel.Painter = new PainterBox(Color.FromSrgb(0x30304AFF), 3, 0, Color.Black);
            UiNode line = UiTest.Add(column, new LayoutText("שלום עולם") { Families = [hebrew], Size = 14, Weight = 700, Color = Color.FromSrgb(0xFFD040FF) });
            line.Direction = Direction.Rtl;
            line.Width = SizeSpec.Fixed(152);

            using RenderCommandEncoder encoder = context.Device.CreateCommandEncoder();
            using (Pass game = renderer.BeginPass(encoder, target.View, TargetFormat, Color.Linear(0.02f, 0.05f, 0.1f, 1.0f), null, ModeRequest.None))
            {
                game.End();
            }
            ui.Draw(root, encoder, target.View, TargetFormat, target.Texture.Width, target.Texture.Height);
            context.Device.Queue.Submit([encoder.Finish()]);
            pixels = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        Golden.Check("ui-text", pixels, (int)width, (int)height, tolerance: 3);
    }

    // The default theme at scale 1.25 over a game-cleared target: a panel with its label, and four buttons, the first focused with focus visible (its ring), the second hovered by the mouse with its tooltip shown below, the third held by a pen and the fourth disabled. A golden pins the default look's numbers in every state, labels taking their button's ink, the ring drawn over the content, and the tooltip's box and text.
    [Test]
    public async Task DefaultTheme_Golden()
    {
        const float scale = 1.25f;
        Vector2F surface = new Vector2F(320, 96);
        uint width = (uint)(surface.X * scale);
        uint height = (uint)(surface.Y * scale);
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] pixels;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, width, height);
            using UiRenderer ui = new UiRenderer(renderer);
            using FontLibrary fonts = new FontLibrary();

            UiRoot root = new UiRoot(surface, scale, fonts, Theme.CreateDefault());
            Layer layer = root.AddLayer("main", new UiNode());
            layer.Navigation = true;
            UiNode column = layer.Root;
            column.Layout = new LayoutStack(Axis.Vertical) { Gap = 4 };
            column.Padding = new Thickness(4, 4, 4, 4);
            UiNode panel = Widgets.Panel();
            panel.Padding = new Thickness(4, 2, 4, 2);
            panel.Layout = new LayoutStack(Axis.Vertical);
            panel.Add(Widgets.Label("Panel"));
            column.Add(panel);
            UiNode row = new UiNode();
            row.Layout = new LayoutStack(Axis.Horizontal) { Gap = 4 };
            column.Add(row);
            UiNode[] buttons = new UiNode[4];
            string[] names = ["Focused", "Hovered", "Pressed", "Disabled"];
            for (int index = 0; index < buttons.Length; index++)
            {
                buttons[index] = Widgets.Button(new InputButton());
                buttons[index].Layout = new LayoutStack(Axis.Vertical);
                buttons[index].Add(Widgets.Label(names[index]));
                row.Add(buttons[index]);
            }
            buttons[1].Tooltip = new Tooltip("A tooltip");
            buttons[3].Enabled = false;
            root.UpdateLayout();

            UiInput input = new UiInput();
            UiSurface inputSurface = input.AddSurface();
            input.Attach(inputSurface, root);
            Pointer pen = input.PrimaryUser.AddPointer(PointerKind.Pen);
            input.Update(0);
            input.PointerMove(inputSurface, input.Mouse, (buttons[1].AbsoluteRect.Min + buttons[1].AbsoluteRect.Max) / 2 * scale, KeyModifiers.None);
            input.PointerButton(inputSurface, pen, MouseButton.Left, true, false, (buttons[2].AbsoluteRect.Min + buttons[2].AbsoluteRect.Max) / 2 * scale, KeyModifiers.None);
            input.Navigate(input.PrimaryUser, NavAction.Left, NavPhase.Pressed, false);
            input.Navigate(input.PrimaryUser, NavAction.Left, NavPhase.Released, false);
            input.Update(1);
            Assert.That((input.PrimaryUser.Focused, input.PrimaryUser.FocusVisible), Is.EqualTo((buttons[0], true)));
            Assert.That((buttons[1].IsHovered, buttons[2].IsPressed, layer.PopupList.Count), Is.EqualTo((true, true, 1)));

            using RenderCommandEncoder encoder = context.Device.CreateCommandEncoder();
            using (Pass game = renderer.BeginPass(encoder, target.View, TargetFormat, Color.Linear(0.02f, 0.05f, 0.1f, 1.0f), null, ModeRequest.None))
            {
                game.End();
            }
            ui.Draw(root, encoder, target.View, TargetFormat, target.Texture.Width, target.Texture.Height);
            context.Device.Queue.Submit([encoder.Finish()]);
            pixels = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        Golden.Check("ui-default-theme", pixels, (int)width, (int)height, tolerance: 3);
    }

    // The default theme's value widgets at scale 1.25: check boxes unchecked, checked and checked but disabled; a radio group with its second button chosen; a slider at 0.4 with focus visible (its ring) and its thumb hovered by the mouse; a progress bar at 0.6; a dropdown; and a scroll view showing its bar. A golden pins their parts' default numbers.
    [Test]
    public async Task DefaultThemeWidgets_Golden()
    {
        const float scale = 1.25f;
        Vector2F surface = new Vector2F(320, 150);
        uint width = (uint)(surface.X * scale);
        uint height = (uint)(surface.Y * scale);
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] pixels;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, width, height);
            using UiRenderer ui = new UiRenderer(renderer);
            using FontLibrary fonts = new FontLibrary();

            UiRoot root = new UiRoot(surface, scale, fonts, Theme.CreateDefault());
            Layer layer = root.AddLayer("main", new UiNode());
            layer.Navigation = true;
            UiNode columns = layer.Root;
            columns.Layout = new LayoutStack(Axis.Horizontal) { Gap = 8 };
            columns.Padding = new Thickness(4, 4, 4, 4);
            UiNode left = new UiNode();
            left.Layout = new LayoutStack(Axis.Vertical) { Gap = 2 };
            columns.Add(left);
            string[] checks = ["Off", "On", "Disabled"];
            foreach (string name in checks)
            {
                LayoutCheck check = new LayoutCheck();
                check.Checked.Value = name != "Off";
                UiNode box = Widgets.CheckBox(check);
                box.Add(Widgets.Label(name));
                box.Enabled = name != "Disabled";
                left.Add(box);
            }
            RadioGroup<int> group = new RadioGroup<int>(1);
            UiNode radios = Widgets.RadioGroup(group);
            radios.Layout = new LayoutStack(Axis.Vertical);
            left.Add(radios);
            for (int index = 0; index < 2; index++)
            {
                UiNode radio = Widgets.Radio(new LayoutRadio<int>(group, index));
                radio.Add(Widgets.Label(index == 0 ? "First" : "Second"));
                radios.Add(radio);
            }
            UiNode right = new UiNode();
            right.Layout = new LayoutStack(Axis.Vertical) { Gap = 6 };
            columns.Add(right);
            LayoutSlider slider = new LayoutSlider();
            slider.Value.Value = 0.4;
            UiNode sliderNode = Widgets.Slider(slider);
            right.Add(sliderNode);
            right.Add(Widgets.Progress(new LayoutProgress { Value = 0.6 }));
            LayoutDropdown<int> dropdown = new LayoutDropdown<int>(0) { Options = [new DropdownOption<int>(0, "Dropdown"), new DropdownOption<int>(1, "Other")] };
            UiNode dropdownRow = new UiNode();
            dropdownRow.Layout = new LayoutStack(Axis.Horizontal);
            dropdownRow.Add(Widgets.Dropdown(dropdown));
            right.Add(dropdownRow);
            UiNode scroll = new UiNode();
            scroll.Layout = new LayoutScroll();
            scroll.Height = SizeSpec.Fixed(30);
            scroll.Width = SizeSpec.Fixed(100);
            UiNode lines = new UiNode();
            lines.Layout = new LayoutStack(Axis.Vertical);
            for (int index = 0; index < 4; index++)
            {
                lines.Add(Widgets.Label($"Line {index + 1}"));
            }
            scroll.Add(lines);
            right.Add(scroll);
            root.UpdateLayout();

            UiInput input = new UiInput();
            UiSurface inputSurface = input.AddSurface();
            input.Attach(inputSurface, root);
            input.Update(0);
            input.PrimaryUser.Focus(sliderNode);
            input.Navigate(input.PrimaryUser, NavAction.Right, NavPhase.Pressed, false);
            input.Navigate(input.PrimaryUser, NavAction.Right, NavPhase.Released, false);
            root.UpdateLayout();
            Rect2F thumb = sliderNode.AbsoluteRect;
            input.PointerMove(inputSurface, input.Mouse, new Vector2F(thumb.Min.X + 0.41f * (thumb.Size.X - 16) + 8, (thumb.Min.Y + thumb.Max.Y) / 2) * scale, KeyModifiers.None);
            input.Update(0.1);
            Assert.That((input.PrimaryUser.Focused, input.PrimaryUser.FocusVisible), Is.EqualTo((sliderNode, true)));
            Assert.That(slider.Value.Value, Is.EqualTo(0.41).Within(1e-9), "Right stepped it a hundredth");

            using RenderCommandEncoder encoder = context.Device.CreateCommandEncoder();
            using (Pass game = renderer.BeginPass(encoder, target.View, TargetFormat, Color.Linear(0.02f, 0.05f, 0.1f, 1.0f), null, ModeRequest.None))
            {
                game.End();
            }
            ui.Draw(root, encoder, target.View, TargetFormat, target.Texture.Width, target.Texture.Height);
            context.Device.Queue.Submit([encoder.Finish()]);
            pixels = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        Golden.Check("ui-default-widgets", pixels, (int)width, (int)height, tolerance: 3);
    }

    // Boxes at every 32nd of a pixel across and down, one per cell: plain, and with a border of half a pixel or a pixel and a quarter over no fill, some of them rounded.
    private sealed record PainterOffsets : Painter
    {
        public const int Cell = 12;
        public const int Columns = 32;
        public const int Rows = 6;

        public static (Rect2F Rect, float Radius, float Border) BoxIn(int column, int row)
        {
            Vector2F min = new Vector2F(column * Cell + 2 + column / 32f, row * Cell + 2 + (column * 5 + row) % 32 / 32f);
            return (new Rect2F(min, min + new Vector2F(6.375f, 5.71875f)), row % 2 * 2, (row / 2) switch { 0 => 0, 1 => 0.5f, _ => 1.25f });
        }

        public override void Paint(PaintContext context, Vector2F size)
        {
            for (int row = 0; row < Rows; row++)
            {
                for (int column = 0; column < Columns; column++)
                {
                    (Rect2F rect, float radius, float border) = BoxIn(column, row);
                    context.Box(rect, border > 0 ? Color.Transparent : Color.White, radius, border, Color.White);
                }
            }
        }

        // What the shader's arithmetic gives the pixel at (x, y) when done on its exact position.
        public static double Expected(int x, int y)
        {
            (Rect2F rect, float radius, float border) = BoxIn(x / Cell, y / Cell);
            double halfX = (rect.Max.X - rect.Min.X) / 2.0;
            double halfY = (rect.Max.Y - rect.Min.Y) / 2.0;
            double qx = Math.Abs(x + 0.5 - (rect.Min.X + halfX)) - halfX + radius;
            double qy = Math.Abs(y + 0.5 - (rect.Min.Y + halfY)) - halfY + radius;
            double distance = Math.Sqrt(Math.Pow(Math.Max(qx, 0), 2) + Math.Pow(Math.Max(qy, 0), 2)) + Math.Min(Math.Max(qx, qy), 0) - radius;
            double inBorder = border > 0 ? Math.Clamp(distance + border + 0.5, 0, 1) : 1;
            return Math.Clamp(0.5 - distance, 0, 1) * inBorder;
        }
    }

    // The shader sees each pixel where it is, wherever between pixels a box's edges fall. SwiftShader is the rasterizer that puts this at risk, with a vertex grid of a 16th of a pixel; the 256ths of the others are too fine for this to notice.
    [Test]
    public async Task Box_EdgesBetweenPixels_ShadeAsTheirExactPositionsSay()
    {
        Vector2F surface = new Vector2F(PainterOffsets.Columns, PainterOffsets.Rows) * PainterOffsets.Cell;
        uint width = (uint)surface.X;
        uint height = (uint)surface.Y;
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] pixels;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, width, height);
            using UiRenderer ui = new UiRenderer(renderer);
            UiRoot root = new UiRoot(surface, 1, null, new Theme());
            root.AddLayer("main", new UiNode()).Root.Painter = new PainterOffsets();
            using RenderCommandEncoder encoder = context.Device.CreateCommandEncoder();
            using (Pass game = renderer.BeginPass(encoder, target.View, TargetFormat, Color.Black, null, ModeRequest.None))
            {
                game.End();
            }
            ui.Draw(root, encoder, target.View, TargetFormat, target.Texture.Width, target.Texture.Height);
            context.Device.Queue.Submit([encoder.Finish()]);
            pixels = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        double worst = 0;
        string worstAt = "";
        int partial = 0;
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                double expected = PainterOffsets.Expected(x, y);
                double covered = Color.LinearFromSrgb(pixels[(y * (int)width + x) * 4] / 255f);
                partial += expected > 0 && expected < 1 ? 1 : 0;
                if (Math.Abs(covered - expected) > worst)
                {
                    worst = Math.Abs(covered - expected);
                    worstAt = $"pixel ({x}, {y}): covered {covered:F4}, expected {expected:F4}";
                }
            }
        }
        Assert.That(partial, Is.GreaterThan(1000), "the boxes' edges fall between pixels");
        // A level of the 8-bit target is up to 0.009 of coverage, so rounding to one takes half that.
        Assert.That(worst, Is.LessThan(0.008), worstAt);
    }

    [Test]
    public async Task Batching_ATextureChangeSplitsABatch_AndImagesLandInLocalCoordinates()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        {
            using Renderer renderer = new Renderer(context);
            using Texture first = renderer.CreateTexture<byte>(2, 1, RenderTextureFormat.Rgba8UnormSrgb, new byte[] { 255, 0, 0, 255, 0, 255, 0, 255 }, TextureContents.ColorPremultiplied);
            using Texture second = renderer.CreateTexture<byte>(1, 1, RenderTextureFormat.Rgba8UnormSrgb, new byte[] { 0, 0, 255, 255 }, TextureContents.ColorPremultiplied);
            UiRoot root = UiTest.Root(200, 200);
            UiNode column = UiTest.Layer(root, Axis.Vertical);
            UiNode image = UiTest.Add(column, new LayoutImage(first));
            image.Padding = new Thickness(3, 4, 5, 6);
            UiTest.Add(column, new LayoutImage(first));
            UiNode box = UiTest.Add(column, null);
            box.Width = SizeSpec.Fixed(10);
            box.Height = SizeSpec.Fixed(10);
            box.Painter = new PainterBox(Color.White, 0, 0, Color.White);
            UiTest.Add(column, null).Painter = new PainterImage(second, new Rect2F(Vector2F.Zero, Vector2F.One), Color.White);
            root.UpdateLayout();
            root.Paint();
            Assert.That(image.DrawList.Single().Rect, Is.EqualTo(UiTest.R(3, 4, 2, 1)), "an image's natural size is its texels, and it paints inside the padding");
            Assert.That(image.DrawList.Single().Texture, Is.SameAs(first));
            List<UiBatch> batches = UiGeometry.Build(root, root.SurfaceSize, new GlyphAtlas());
            Assert.That(batches.Select(batch => batch.Texture), Is.EqualTo(new Texture?[] { first, null }), "two images of one texture share a batch; the zero-height PainterImage node is culled");
        }
        await RenderTest.Settle(context, demesne);
    }

    [Test]
    public async Task Image_AnInvertedUvRectMirrorsTheImage()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        {
            using Renderer renderer = new Renderer(context);
            using Texture texture = renderer.CreateTexture<byte>(1, 1, RenderTextureFormat.Rgba8UnormSrgb, new byte[] { 0, 0, 255, 255 }, TextureContents.ColorPremultiplied);
            UiRoot root = UiTest.Root(100, 100);
            UiNode column = UiTest.Layer(root, Axis.Vertical);
            UiNode node = UiTest.Add(column, null);
            node.Width = SizeSpec.Fixed(10);
            node.Height = SizeSpec.Fixed(10);
            node.Painter = new PainterImage(texture, new Rect2F(new Vector2F(1, 0), new Vector2F(0, 1)), Color.White);
            root.Paint();
            List<VertexUi> vertices = UiGeometry.Build(root, root.SurfaceSize, new GlyphAtlas()).Single().Vertices;
            // The quad's corners lie a pixel outside the 10-pixel rect, where UVs extrapolate: U runs from 1.1 at the left to -0.1 at the right.
            Assert.That(vertices[0].Uv.X, Is.EqualTo(1.1f).Within(1e-5f));
            Assert.That(vertices[1].Uv.X, Is.EqualTo(-0.1f).Within(1e-5f));
            Assert.That(vertices[0].Uv.Y, Is.EqualTo(-0.1f).Within(1e-5f));
        }
        await RenderTest.Settle(context, demesne);
    }

    private sealed record PainterImageAt(Texture Texture, Rect2F Rect) : Painter
    {
        public override void Paint(PaintContext context, Vector2F size)
        {
            context.Image(Rect, Texture, new Rect2F(Vector2F.Zero, Vector2F.One), Color.White);
        }
    }

    [Test]
    public async Task Image_BetweenPixels_KeepsItsTextureUnderItsRect()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        {
            using Renderer renderer = new Renderer(context);
            using Texture texture = renderer.CreateTexture<byte>(1, 1, RenderTextureFormat.Rgba8UnormSrgb, new byte[] { 0, 0, 255, 255 }, TextureContents.ColorPremultiplied);
            Rect2F rect = new Rect2F(new Vector2F(5.03f, 7.5f), new Vector2F(11, 12.97f));
            UiRoot root = UiTest.Root(100, 100);
            Fixed(UiTest.Layer(root, Axis.Vertical), null, 50, 50).Painter = new PainterImageAt(texture, rect);
            root.Paint();
            foreach (VertexUi vertex in UiGeometry.Build(root, root.SurfaceSize, new GlyphAtlas()).Single().Vertices)
            {
                Vector2F expected = (vertex.Position - rect.Min) / rect.Size;
                Assert.That((vertex.Uv - expected).Length, Is.LessThan(1e-5f), "the corners lie on whole pixels past the rect, and the texture is extrapolated to them");
            }
        }
        await RenderTest.Settle(context, demesne);
    }

    [Test]
    public async Task Image_TexturesNotOfPremultipliedColour_AreRefused()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        {
            using Renderer renderer = new Renderer(context);
            using Texture straight = renderer.CreateTexture<byte>(1, 1, RenderTextureFormat.Rgba8UnormSrgb, new byte[] { 255, 0, 0, 128 }, TextureContents.ColorStraight);
            using Texture data = renderer.CreateTexture<byte>(1, 1, RenderTextureFormat.Rgba8Unorm, new byte[] { 1, 2, 3, 4 }, TextureContents.Data);
            using Texture colour = renderer.CreateTexture<byte>(1, 1, RenderTextureFormat.Rgba8UnormSrgb, new byte[] { 255, 0, 0, 255 }, TextureContents.ColorPremultiplied);
            Rect2F all = new Rect2F(Vector2F.Zero, Vector2F.One);
            foreach (Texture wrong in new[] { straight, data })
            {
                ArgumentException refused = Assert.Throws<ArgumentException>(() => new LayoutImage(wrong))!;
                Assert.That(refused.Message, Does.Contain(nameof(Texels.PremultiplyRgba8Srgb)));
                Assert.Throws<ArgumentException>(() => new PainterImage(wrong, all, Color.White));
                Assert.Throws<ArgumentException>(() => new LayoutImage(colour).Texture = wrong);
            }
        }
        await RenderTest.Settle(context, demesne);
    }

    // A game's texture with mip levels shows the level fitting the size an image is drawn at, and blends two of them between sizes. Each level is a colour of its own: 8x8 red, 4x4 green.
    [Test]
    public async Task Image_WithMipLevels_ShrinksThroughThem()
    {
        const uint size = 24;
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] pixels;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, size, size);
            using UiRenderer ui = new UiRenderer(renderer);
            Image<Rgba8> red = new Image<Rgba8>(8, 8);
            red.Pixels.Fill(new Rgba8(255, 0, 0, 255));
            Image<Rgba8> green = new Image<Rgba8>(4, 4);
            green.Pixels.Fill(new Rgba8(0, 255, 0, 255));
            using Texture texture = renderer.CreateTexture([red, green], TextureContents.ColorPremultiplied);
            UiRoot root = UiTest.Root(size, size);
            UiNode column = UiTest.Layer(root, Axis.Vertical);
            foreach (float side in new[] { 8f, 6f, 4f })
            {
                Fixed(column, new LayoutImage(texture), side, side);
            }
            using RenderCommandEncoder encoder = context.Device.CreateCommandEncoder();
            using (Pass game = renderer.BeginPass(encoder, target.View, TargetFormat, Color.Black, null, ModeRequest.None))
            {
                game.End();
            }
            ui.Draw(root, encoder, target.View, TargetFormat, size, size);
            context.Device.Queue.Submit([encoder.Finish()]);
            pixels = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        byte[] At(int x, int y)
        {
            return pixels[((y * (int)size + x) * 4)..((y * (int)size + x) * 4 + 3)];
        }
        // The other level may show through faintly, by how finely a GPU goes between them.
        Assert.That(At(4, 4), Has.ItemAt(0).GreaterThan(235).And.ItemAt(1).LessThan(100), "red at full size");
        Assert.That(At(3, 11), Has.ItemAt(0).InRange(110, 235).And.ItemAt(1).InRange(110, 235), "both between the two sizes");
        Assert.That(At(2, 16), Has.ItemAt(0).LessThan(100).And.ItemAt(1).GreaterThan(235), "green at half size");
    }

    [Test]
    public async Task Image_HeightFollowsWidthAtTheTexturesAspect()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        {
            using Renderer renderer = new Renderer(context);
            using Texture wide = renderer.CreateTexture<byte>(4, 2, RenderTextureFormat.Rgba8UnormSrgb, new byte[4 * 2 * 4], TextureContents.ColorPremultiplied);
            UiRoot root = UiTest.Root(200, 200);
            UiNode column = UiTest.Layer(root, Axis.Vertical);
            UiNode image = UiTest.Add(column, new LayoutImage(wide));
            image.Width = SizeSpec.Fixed(30);
            root.UpdateLayout();
            Assert.That(image.Bounds.Size, Is.EqualTo(new Vector2F(30, 15)));
        }
        await RenderTest.Settle(context, demesne);
    }

    // One renderer, three roots: one bigger than the target, one smaller (a letterboxed root, legitimately), one the target's size, every frame. Only the bigger one warns, and once, not every frame; once it fits, growing it again warns again.
    [Test]
    public async Task Draw_ARootBiggerThanItsTarget_WarnsOncePerRootAndSize()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, 20, 20);
            using UiRenderer ui = new UiRenderer(renderer);
            UiRoot bigger = UiTest.Root(30, 30);
            bigger.AddLayer("main", new UiNode());
            UiRoot smaller = UiTest.Root(10, 10);
            smaller.AddLayer("main", new UiNode());
            UiRoot right = UiTest.Root(20, 20);
            right.AddLayer("main", new UiNode());
            void Frame()
            {
                using RenderCommandEncoder encoder = context.Device.CreateCommandEncoder();
                ui.Draw(bigger, encoder, target.View, TargetFormat, 20, 20);
                ui.Draw(smaller, encoder, target.View, TargetFormat, 20, 20);
                ui.Draw(right, encoder, target.View, TargetFormat, 20, 20);
                context.Device.Queue.Submit([encoder.Finish()]);
            }
            scope.Expect(LogLevel.Warn, record => record.Category == "ui" && record.Message.Contains("set UiRoot.SurfaceSize"));
            for (int frame = 0; frame < 3; frame++)
            {
                Frame();
            }
            bigger.SurfaceSize = new Vector2F(20, 20);
            Frame();
            bigger.SurfaceSize = new Vector2F(30, 30);
            scope.Expect(LogLevel.Warn, record => record.Category == "ui" && record.Message.Contains("set UiRoot.SurfaceSize"));
            Frame();
            Frame();
        }
        await RenderTest.Settle(context, demesne);
    }

    // A texture disposed while a node still draws it: that image is skipped with one error, and the rest of the UI draws.
    [Test]
    public async Task Draw_ATextureDisposedWhileDrawn_IsSkippedAndReportedOnce()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        byte[] pixels;
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, 8, 4);
            using UiRenderer ui = new UiRenderer(renderer);
            Texture doomed = renderer.CreateTexture<byte>(1, 1, RenderTextureFormat.Rgba8UnormSrgb, new byte[] { 0, 0, 255, 255 }, TextureContents.ColorPremultiplied);
            UiRoot root = UiTest.Root(8, 4);
            UiNode row = UiTest.Layer(root, Axis.Horizontal);
            UiNode image = UiTest.Add(row, new LayoutImage(doomed));
            image.Width = SizeSpec.Fixed(4);
            UiNode box = UiTest.Add(row, null);
            box.Width = SizeSpec.Fixed(4);
            box.Height = SizeSpec.Fixed(4);
            box.Painter = new PainterBox(Color.Linear(1, 0, 0, 1), 0, 0, Color.Black);
            void Frame()
            {
                using RenderCommandEncoder encoder = context.Device.CreateCommandEncoder();
                ui.Draw(root, encoder, target.View, TargetFormat, 8, 4);
                context.Device.Queue.Submit([encoder.Finish()]);
            }
            Frame();
            doomed.Dispose();
            scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains($"node {image.Id} draws a texture that was disposed"));
            Frame();
            Frame();
            pixels = await RenderTest.ReadRgba8(context, demesne, target.Texture);
        }
        await RenderTest.Settle(context, demesne);
        Assert.That(pixels.AsSpan(4 * 5, 3).ToArray(), Is.EqualTo(new byte[] { 255, 0, 0 }), "the box beside the dead image still draws");
    }

    // What the UI renderer makes for itself lasts no longer than it should: an image's material goes with the image at once, glyph pages dropped by a reset go with it, and disposing the UI renderer leaves nothing of its own, all without the garbage collector.
    [Test]
    public async Task Draw_ManyImagesAndGlyphSizes_LeavesNothingLoadedBehind()
    {
        using EngineScope scope = new EngineScope();
        using Demesne demesne = new Demesne();
        RenderContext context = await RenderTest.ReadyContext(demesne);
        {
            using Renderer renderer = new Renderer(context);
            using Target target = new Target(context.Device, 64, 64);
            using FontLibrary fonts = new FontLibrary();
            UiRenderer ui = new UiRenderer(renderer);
            void Frame(byte shade, float size)
            {
                using Texture texture = renderer.CreateTexture<byte>(1, 1, RenderTextureFormat.Rgba8UnormSrgb, new byte[] { shade, 0, 0, 255 }, TextureContents.ColorPremultiplied);
                UiRoot root = new UiRoot(new Vector2F(64, 64), 1, fonts, Theme.CreateDefault());
                UiNode column = UiTest.Layer(root, Axis.Vertical);
                UiTest.Add(column, new LayoutImage(texture));
                UiTest.Add(column, new LayoutText("Glyphs") { Size = size, Color = Color.White });
                using RenderCommandEncoder encoder = context.Device.CreateCommandEncoder();
                ui.Draw(root, encoder, target.View, TargetFormat, 64, 64);
                context.Device.Queue.Submit([encoder.Finish()]);
            }
            Frame(0, 12);
            LoadedSnapshot before = renderer.Loaded();
            Assert.That(before.Items.Count(item => item.Type == typeof(Texture) && item.Name == "glyphs"), Is.EqualTo(1));
            for (byte i = 1; i < 40; ++i)
            {
                Frame(i, 12);
            }
            LoadedDiff same = renderer.Loaded().Since(before);
            Assert.That((same.Added.Count, same.Removed.Count), Is.EqualTo((0, 0)), string.Join("; ", same.Added));
            // Sizes enough that the atlas fills and starts over, more than once.
            int pages = 0;
            for (int i = 0; i < 60; ++i)
            {
                Frame(0, 40 + 3 * i);
                pages = Math.Max(pages, renderer.Loaded().Items.Count(item => item.Name == "glyphs"));
            }
            LoadedSnapshot after = renderer.Loaded();
            Assert.That(after.Items.Count(item => item.Name == "glyphs"), Is.LessThanOrEqualTo(pages));
            Assert.That(after.Items.Count(item => item.Type == typeof(Material)), Is.EqualTo(after.Items.Count(item => item.Type == typeof(Texture))), "a material for each texture still there");
            Assert.That(after.Items.Select(item => (item.Owner, System.IO.Path.GetFileName(item.File))), Is.All.EqualTo((nameof(UiRenderer), "UiRenderTests.cs")));
            ui.Dispose();
            Assert.That(renderer.Loaded().Items.Select(item => item.Type), Is.EqualTo(new[] { typeof(ShaderSet) }));
            Assert.That(renderer.Loaded().Collected, Is.EqualTo(0));
        }
        await RenderTest.Settle(context, demesne);
    }
}
