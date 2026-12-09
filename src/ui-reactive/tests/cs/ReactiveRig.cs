using System;
using Buckminster.Input;
using Buckminster.Text;
using Buckminster.Ui;

namespace Buckminster.Tests;

// Test helpers for the reactive layer. Names carry an Rx prefix: the wasm host compiles every module's tests into one assembly.

// A root with fonts, a main layer stacking its children vertically and a popup layer above it, on a surface of a fresh input context, built by a reactive layer running `build`.
internal sealed class RxRig : IDisposable
{
    public RxRig(Action<UiBuilder, RxRig> build)
    {
        Fonts = new FontLibrary();
        Root = new UiRoot(new Vector2F(400, 300), 1, Fonts, new Theme());
        Main = Root.AddLayer("main");
        Main.Root.Layout = new LayoutStack(Axis.Vertical);
        Popups = Root.AddLayer("popups");
        Input = new UiInput();
        Surface = Input.AddSurface();
        Input.Attach(Surface, Root);
        Reactive = new UiReactive(Root, ui =>
        {
            Runs++;
            build(ui, this);
        });
    }

    public FontLibrary Fonts { get; }

    public UiRoot Root { get; }

    public Layer Main { get; }

    public Layer Popups { get; }

    public UiInput Input { get; }

    public UiSurface Surface { get; }

    public UiReactive Reactive { get; }

    public int Runs { get; private set; }

    public double Time { get; private set; }

    // One frame: the frame step, then input's update, with the clock advanced by `seconds`.
    public void Frame(double seconds = 1.0 / 60)
    {
        Root.Update();
        Time += seconds;
        Input.Update(Time);
    }

    // Asks for a run and runs a frame.
    public void Rerun()
    {
        Reactive.Request();
        Frame();
    }

    public InputResult Click(Node node)
    {
        Rect2F rect = node.AbsoluteRect;
        Vector2F at = new Vector2F((rect.Min.X + rect.Max.X) / 2, (rect.Min.Y + rect.Max.Y) / 2);
        Input.PointerButton(Surface, Input.Mouse, MouseButton.Left, true, false, at, KeyModifiers.None);
        return Input.PointerButton(Surface, Input.Mouse, MouseButton.Left, false, false, at, KeyModifiers.None);
    }

    public void Dispose()
    {
        Reactive.Dispose();
        Fonts.Dispose();
    }
}

// A column that counts its measures, to show whether anything under it changed size.
internal sealed class RxCountingColumn : Layout
{
    public int Measures { get; private set; }

    public override Type? SlotType
    {
        get
        {
            return null;
        }
    }

    public override Extent MeasureWidth(MeasureContext context)
    {
        Measures++;
        float min = 0;
        float natural = 0;
        for (int i = 0; i < context.ChildCount; i++)
        {
            Extent child = context.Child(i).MeasureWidth();
            min = Math.Max(min, child.Min);
            natural = Math.Max(natural, child.Natural);
        }
        return new Extent(min, natural);
    }

    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        Measures++;
        float height = 0;
        for (int i = 0; i < context.ChildCount; i++)
        {
            height += context.Child(i).MeasureHeight(width).Natural;
        }
        return new ExtentHeight(height, height, null);
    }

    public override void Arrange(ArrangeContext context, Vector2F size)
    {
        float y = 0;
        for (int i = 0; i < context.ChildCount; i++)
        {
            LayoutChild child = context.Child(i);
            float height = child.MeasureHeight(size.X).Natural;
            child.Place(0, y, size.X, height);
            y += height;
        }
    }
}
