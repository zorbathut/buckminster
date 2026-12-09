using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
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
    private static readonly IReadOnlyList<NodeSlot> ItemsOnly = new[] { NodeSlot.Items };

    public int Measures { get; private set; }

    public override IReadOnlyList<NodeSlot> Slots
    {
        get
        {
            return ItemsOnly;
        }
    }

    public override Type? ParamsType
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
        for (int i = 0; i < context.Children(NodeSlot.Items).Count; i++)
        {
            Extent child = context.Children(NodeSlot.Items)[i].MeasureWidth();
            min = Math.Max(min, child.Min);
            natural = Math.Max(natural, child.Natural);
        }
        return new Extent(min, natural);
    }

    public override ExtentHeight MeasureHeight(MeasureContext context, float width)
    {
        Measures++;
        float height = 0;
        for (int i = 0; i < context.Children(NodeSlot.Items).Count; i++)
        {
            height += context.Children(NodeSlot.Items)[i].MeasureHeight(width).Natural;
        }
        return new ExtentHeight(height, height, null);
    }

    public override void Arrange(ArrangeContext context, Vector2F size)
    {
        float y = 0;
        for (int i = 0; i < context.Children(NodeSlot.Items).Count; i++)
        {
            LayoutChild child = context.Children(NodeSlot.Items)[i];
            float height = child.MeasureHeight(size.X).Natural;
            child.Place(0, y, size.X, height);
            y += height;
        }
    }
}

// A custom widget built as an app would: a gauge (a slider's node) with a controlled value and an optional ping handler, whose state counts its disposals.
internal sealed class RxGaugeState : IDisposable
{
    public RxGaugeState(UiWidgetContext context, LayoutSlider slider, UiValue<double> value, UiHandler ping)
    {
        Context = context;
        Slider = slider;
        Value = value;
        Ping = ping;
    }

    // Kept only so a test can try making a cell after the widget was created.
    public UiWidgetContext Context { get; }

    public bool ThrowOnDispose;

    public LayoutSlider Slider { get; }

    public UiValue<double> Value { get; }

    public UiHandler Ping { get; }

    public int Disposals { get; private set; }

    public void Dispose()
    {
        Disposals++;
        if (ThrowOnDispose)
        {
            throw new InvalidOperationException("gauge dispose");
        }
    }
}

// What the tab widgets share: a tab finds its bar's through UiBuilder.Enclosing.
internal sealed class RxTabsState
{
    public string Name = "";
}

internal static class RxWidgets
{
    // `seen` gets the gauge's state, which a widget keeps to itself, so tests can look at it. A null `changed` leaves the value cell unset this run; a negative value throws after the gauge is made.
    public static UiNode RxGauge(this UiBuilder ui, double value, Action<double>? changed, Action? ping, RxGaugeState[]? seen, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<RxGaugeState> gauge = ui.Widget(static (UiWidgetContext context) =>
        {
            LayoutSlider slider = new LayoutSlider();
            return (Widgets.Slider(context.Root, slider), new RxGaugeState(context, slider, context.Value(slider.Value), context.Handler()));
        }, file, line);
        if (seen != null)
        {
            seen[0] = gauge.State;
        }
        if (value < 0)
        {
            throw new InvalidOperationException("negative gauge");
        }
        if (changed != null)
        {
            gauge.State.Value.Set(value, changed);
        }
        if (ping != null)
        {
            gauge.State.Ping.Set(ping);
        }
        return gauge.Leaf();
    }

    public static UiScope RxTabs(this UiBuilder ui, string name, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<RxTabsState> tabs = ui.Widget(static (UiWidgetContext context) =>
        {
            Node node = context.Root.CreateNode();
            node.Layout = new LayoutStack(Axis.Horizontal);
            return (node, new RxTabsState());
        }, file, line);
        tabs.State.Name = name;
        return tabs.Open(tabs.State);
    }

    // A tab shows its bar's name, found from what encloses it.
    public static UiNode RxTab(this UiBuilder ui, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        RxTabsState tabs = ui.Enclosing<RxTabsState>();
        UiWidget<LayoutText> tab = ui.Widget(static (UiWidgetContext context) =>
        {
            Node node = Widgets.Label(context.Root, "");
            return (node, (LayoutText)node.Layout!);
        }, file, line);
        tab.State.Text = tabs.Name;
        return tab.Leaf();
    }

    // A widget whose create function sets its cell, which only runs may.
    public static UiNode RxEager(this UiBuilder ui, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<UiHandler> eager = ui.Widget(static (UiWidgetContext context) =>
        {
            UiHandler handler = context.Handler();
            handler.Set(static () => { });
            return (context.Root.CreateNode(), handler);
        }, file, line);
        return eager.Leaf();
    }

    // A container when `open`, holding one label, and a leaf otherwise; `twice` opens it twice in one run.
    public static void RxSwitch(this UiBuilder ui, bool open, bool twice, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<Node> widget = ui.Widget(static (UiWidgetContext context) =>
        {
            Node node = context.Root.CreateNode();
            node.Layout = new LayoutStack(Axis.Vertical);
            return (node, node);
        }, file, line);
        if (!open)
        {
            widget.Leaf();
            return;
        }
        using (widget.Open(null))
        {
            ui.Label("inside");
        }
        if (twice)
        {
            using (widget.Open(null))
            {
            }
        }
    }

    // A widget whose create function always throws.
    public static UiNode RxBroken(this UiBuilder ui, [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
    {
        UiWidget<Node> broken = ui.Widget<Node>(static (UiWidgetContext context) =>
        {
            throw new InvalidOperationException("broken create");
        }, file, line);
        return broken.Leaf();
    }
}
