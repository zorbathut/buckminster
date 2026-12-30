using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class UiReactiveTests
{
    private EngineScope scope = null!;

    [SetUp]
    public void OpenScope()
    {
        scope = new EngineScope();
    }

    [TearDown]
    public void CloseScope()
    {
        scope.Dispose();
    }

    // What the build code below reads: plain fields, as a game's model is.
    private sealed class RxModel
    {
        public bool Flag;
        public bool Throw;
        public int Count;
        public bool On;
        public bool Rejecting;
        public List<int> Items = new List<int>();
    }

    private static readonly DropdownOption<int>[] Options = [new DropdownOption<int>(1, "One"), new DropdownOption<int>(2, "Two")];

    private static string TextOf(UiNode node)
    {
        return ((LayoutText)node.Layout!).Text;
    }

    private static List<string> Labels(UiNode parent)
    {
        return parent.Children.Where(child => child.Layout is LayoutText).Select(TextOf).ToList();
    }

    // ---------- Re-running

    // Every builder call, so a run of it again shows what re-running costs; the vocabulary test below keeps it complete.
    private static void EveryCall(UiBuilder ui, RxRig rig, RxCountingColumn[] column, bool modifiers)
    {
        using (ui.Layer(rig.Main))
        {
            using (UiScope counted = ui.Container(static () =>
            {
                UiNode node = new UiNode();
                node.Layout = new RxCountingColumn();
                return node;
            }))
            {
                column[0] = (RxCountingColumn)counted.Node.Layout!;
                UiLeaf made = ui.Label("label");
                UiNode label = made.Node;
                if (modifiers)
                {
                    // Every modifier but LayoutParams, which the column takes none of.
                    made.Width(SizeSpec.Fixed(60)).Height(SizeSpec.Fixed(20)).MinWidth(10).MaxWidth(90).MinHeight(5).MaxHeight(30).AlignInline(Align.Center).AlignBlock(Align.End).Padding(new Thickness(1, 1, 1, 1)).Style(RxLook).TextStyle(RxText).Tooltip("[Tip]").Enabled(false).ClipChildren(true).Zoom(2).Direction(Direction.Rtl).SizeChanged(static change => { });
                }
                using (UiScope stack = ui.Stack(Axis.Horizontal, 2))
                {
                    if (modifiers)
                    {
                        stack.Padding(new Thickness(2, 2, 2, 2));
                    }
                    ui.Label("in a stack");
                }
                using (ui.Panel(Axis.Vertical))
                {
                    ui.Label("in a panel");
                }
                using (ui.Scroll())
                {
                    ui.Label("scrolled");
                }
                using (ui.Button(static () => { }))
                {
                    ui.Label("button");
                }
                using (ui.CheckBox(true, static on => { }))
                {
                    ui.Label("check");
                }
                using (ui.RadioGroup(1, static chosen => { }, Axis.Horizontal))
                {
                    using (ui.Radio(1))
                    {
                        ui.Label("one");
                    }
                    using (ui.Radio(2))
                    {
                        ui.Label("two");
                    }
                }
                ui.Slider(0.5, new SliderRange(0, 1, 0.1), static value => { });
                ui.Progress(0.25, 0, 1);
                ui.RxGauge(0.5, static value => { }, static () => { }, null);
                using (ui.RxTabs("bar"))
                {
                    ui.RxTab();
                }
                using (ui.RxFrame("frame"))
                {
                    ui.Label("framed");
                }
                RxSplitHandle split = ui.RxSplit();
                using (split.Start())
                {
                    ui.Label("start");
                }
                using (split.End())
                {
                    ui.Label("end");
                }
                ui.Dropdown(1, Options, static chosen => { });
                ui.TextField("text", static text => { });
                ui.Island(static () => new UiNode());
                using (ui.Key(5))
                {
                    ui.Label("keyed");
                }
                ui.Component(3, static (UiBuilder ui, in int n) =>
                {
                    ui.Label("component");
                });
                ui.State(0);
                using (ui.Popup(rig.Popups, label, new Placement(label, PlacementSide.Bottom, Align.Start, Vector2F.Zero, true, true)))
                {
                    ui.Label("in a popup");
                }
            }
        }
    }

    // The calls EveryCall makes: a builder call it misses fails this, so the re-run tests cover the whole vocabulary.
    private static readonly string[] EveryCallMakes = ["Button", "CheckBox", "Component", "Container", "Dropdown", "Enclosing", "Island", "Key", "Label", "Layer", "Panel", "Popup", "Progress", "Radio", "RadioGroup", "Scroll", "Slider", "Stack", "State", "TextField", "Widget"];

    // An island's node is made before it has a root, and a modifier's style is set once it has one.
    [TestCase(false)]
    [TestCase(true)]
    public void AStyleTheRootCantShow_FailsOnlyItsComponent(bool byModifier)
    {
        StyleText nowhere = new StyleText { Family = "Nowhere Sans" };
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.Label("before");
                ui.Component((byModifier, nowhere), static (UiBuilder ui, in (bool ByModifier, StyleText Style) args) =>
                {
                    StyleText style = args.Style;
                    if (args.ByModifier)
                    {
                        ui.Label("bad").TextStyle(style);
                    }
                    else
                    {
                        ui.Island(() => new UiNode { TextStyle = style });
                    }
                });
                ui.Label("after");
            }
        });
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("Nowhere Sans"));
        rig.Frame();
        string[] texts = rig.Main.Root.Children.Where(node => node.Layout is LayoutText).Select(TextOf).ToArray();
        Assert.That((texts[0], texts[^1]), Is.EqualTo(("before", "after")));
    }

    [Test]
    public void Vocabulary_IsAllExercisedByTheRerunTests()
    {
        string[] calls = typeof(UiBuilder).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Where(method => !method.IsSpecialName).Select(method => method.Name).Distinct().OrderBy(name => name, StringComparer.Ordinal).ToArray();
        Assert.That(calls, Is.EqualTo(EveryCallMakes));
    }

    [Test]
    public void Rerun_OfTheSameBuild_ChangesNothing()
    {
        RxCountingColumn[] column = new RxCountingColumn[1];
        using RxRig rig = new RxRig((ui, rig) => EveryCall(ui, rig, column, true));
        rig.Frame();
        List<UiNode> before = Subtree(rig.Main.Root);
        int measures = column[0].Measures;
        int runs = rig.Runs;
        Assert.That(rig.Popups.Popups, Has.Count.EqualTo(1));

        rig.Rerun();
        Assert.That(rig.Runs, Is.EqualTo(runs + 1));
        Assert.That(Subtree(rig.Main.Root), Is.EqualTo(before), "every node was kept, in place");
        Assert.That(column[0].Measures, Is.EqualTo(measures), "nothing under the column changed size");
        Assert.That(rig.Popups.Popups, Has.Count.EqualTo(1));
    }

    [Test]
    [RequiresCoreClr]
    public void Rerun_OfTheSameBuild_AllocatesNothing()
    {
        RxCountingColumn[] column = new RxCountingColumn[1];
        using RxRig rig = new RxRig((ui, rig) => EveryCall(ui, rig, column, true));
        rig.Frame();
        rig.Rerun();
        Action rebuild = rig.Root.Rebuild!;
        rebuild();
        long before = GC.GetAllocatedBytesForCurrentThread();
        rebuild();
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
    }

    private static List<UiNode> Subtree(UiNode node)
    {
        List<UiNode> nodes = new List<UiNode> { node };
        foreach (UiNode child in node.Children)
        {
            nodes.AddRange(Subtree(child));
        }
        return nodes;
    }

    // ---------- Identity

    [Test]
    public void Conditional_NeverDisturbsWhatFollows()
    {
        RxModel model = new RxModel();
        UiState<int>? state = null;
        UiNode? field = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                if (model.Flag)
                {
                    ui.Label("appears above");
                }
                state = ui.State(0);
                field = ui.TextField("text", static text => { }).Node;
            }
        });
        rig.Frame();
        UiNode firstField = field!;
        UiState<int> firstState = state!;
        firstState.Value = 4;
        rig.Input.PrimaryUser.Focus(firstField);
        rig.Frame();
        Assert.That(firstField.IsFocused(rig.Input.PrimaryUser), Is.True);

        model.Flag = true;
        rig.Rerun();
        Assert.That(field, Is.SameAs(firstField));
        Assert.That(state, Is.SameAs(firstState));
        Assert.That(state!.Value, Is.EqualTo(4));
        Assert.That(firstField.IsFocused(rig.Input.PrimaryUser), Is.True);
        Assert.That(Labels(rig.Main.Root), Is.EqualTo(new[] { "appears above" }));
    }

    [Test]
    public void KeyedRows_ReorderByMoving_AndRemovedRowsLeave()
    {
        RxModel model = new RxModel { Items = [1, 2, 3] };
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                foreach (int item in model.Items)
                {
                    using (ui.Key(item))
                    {
                        ui.Label("row " + item);
                    }
                }
            }
        });
        rig.Frame();
        Dictionary<string, UiNode> rows = rig.Main.Root.Children.ToDictionary(TextOf);

        model.Items = [3, 1, 2];
        rig.Rerun();
        Assert.That(rig.Main.Root.Children, Is.EqualTo(new[] { rows["row 3"], rows["row 1"], rows["row 2"] }));

        model.Items = [3, 2];
        rig.Rerun();
        Assert.That(rig.Main.Root.Children, Is.EqualTo(new[] { rows["row 3"], rows["row 2"] }));
        Assert.That(rows["row 1"].Parent, Is.Null);
    }

    private static void LabelTwice(UiBuilder ui)
    {
        ui.Label("from a helper");
    }

    [TestCase("loop")]
    [TestCase("line")]
    [TestCase("helper")]
    [TestCase("key")]
    public void RepeatedPlace_FailsItsComponent_AndItsSiblingsStillBuild(string repeat)
    {
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.Component(repeat, static (UiBuilder ui, in string repeat) =>
                {
                    switch (repeat)
                    {
                        case "loop":
                            for (int i = 0; i < 2; i++)
                            {
                                ui.Label("looped");
                            }
                            break;
                        case "line":
                            ui.Label("a"); ui.Label("b");
                            break;
                        case "helper":
                            LabelTwice(ui);
                            LabelTwice(ui);
                            break;
                        default:
                            for (int i = 0; i < 2; i++)
                            {
                                using (ui.Key(1))
                                {
                                    ui.Label("keyed");
                                }
                            }
                            break;
                    }
                });
                ui.Label("sibling");
            }
        });
        string expected = repeat == "key" ? "used twice" : "ran twice";
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains(expected) && record.Message.Contains("ReactiveTests.cs"));
        rig.Frame();
        Assert.That(Labels(rig.Main.Root), Does.Contain("sibling"));
        rig.Rerun();
    }

    [Test]
    public void DifferentCallAtOnePlace_ReplacesTheNode_ButACapturingCreateDoesnt()
    {
        RxModel model = new RxModel();
        int creates = 0;
        UiNode? first = null;
        UiNode? island = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                first = model.Flag ? ui.Island(static () => new UiNode()).Node : ui.Label("label").Node;
                island = ui.Island(() =>
                {
                    creates++;
                    return new UiNode();
                }).Node;
            }
        });
        rig.Frame();
        UiNode label = first!;
        UiNode firstIsland = island!;
        model.Flag = true;
        rig.Rerun();
        Assert.That(first, Is.Not.SameAs(label));
        Assert.That(label.Parent, Is.Null);
        Assert.That(island, Is.SameAs(firstIsland));
        Assert.That(creates, Is.EqualTo(1));
    }

    [Test]
    public void CapturingComponentBody_IsRefused()
    {
        int captured = 2;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.Component(0, (UiBuilder ui, in int n) =>
                {
                    ui.Label("captured " + captured);
                });
            }
        });
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("must be a static lambda"));
        rig.Frame();
        Assert.That(Labels(rig.Main.Root), Is.Empty);
    }

    // ---------- State

    [Test]
    public void State_IsKeptWhileItsCallHappens_AndAWriteAsksForARun()
    {
        RxModel model = new RxModel { Flag = true };
        UiState<int>? state = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                if (model.Flag)
                {
                    state = ui.State(0);
                    ui.Label("count " + state.Value);
                }
            }
        });
        rig.Frame();
        UiState<int> first = state!;
        first.Value = 3;
        rig.Frame();
        Assert.That(rig.Runs, Is.EqualTo(2), "the write asked for the run");
        Assert.That(Labels(rig.Main.Root), Is.EqualTo(new[] { "count 3" }));
        first.Value = 3;
        rig.Frame();
        Assert.That(rig.Runs, Is.EqualTo(2), "an equal write asks for nothing");

        model.Flag = false;
        rig.Rerun();
        model.Flag = true;
        rig.Rerun();
        Assert.That(state, Is.Not.SameAs(first));
        Assert.That(state!.Value, Is.Zero, "state whose call stopped starts afresh");
    }

    [Test]
    public void State_WrittenDuringARun_FailsTheComponent()
    {
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.Component(0, static (UiBuilder ui, in int n) =>
                {
                    ui.State(0).Value = 5;
                });
            }
        });
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("during a run"));
        rig.Frame();
    }

    // ---------- Failing components

    [Test]
    public void FailingComponent_KeepsWhatItShowed_AndRecovers()
    {
        RxModel model = new RxModel();
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.Component(model, static (UiBuilder ui, in RxModel model) =>
                {
                    using (ui.Stack(Axis.Vertical))
                    {
                        ui.Label("first");
                        using (ui.Stack(Axis.Vertical))
                        {
                            if (model.Throw)
                            {
                                throw new InvalidOperationException("boom");
                            }
                            ui.Label("inner");
                        }
                        ui.Label("last " + model.Count);
                    }
                    ui.State(0);
                });
                ui.Label("after");
            }
        });
        rig.Frame();
        List<UiNode> before = Subtree(rig.Main.Root);

        model.Throw = true;
        model.Count = 1;
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("boom"));
        rig.Rerun();
        Assert.That(Subtree(rig.Main.Root), Is.EqualTo(before), "the unreached nodes stay, where they were");
        rig.Rerun();

        model.Throw = false;
        rig.Rerun();
        Assert.That(Subtree(rig.Main.Root), Is.EqualTo(before));
        Assert.That(TextOf(before.Single(node => node.Layout is LayoutText text && text.Text.StartsWith("last", StringComparison.Ordinal))), Is.EqualTo("last 1"));
    }

    [TestCase("key")]
    [TestCase("kind")]
    public void FailingComponent_DoesntKeepWhatTheSameRunTookDown(string how)
    {
        RxModel model = new RxModel();
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.Component((model, how), static (UiBuilder ui, in (RxModel Model, string How) args) =>
                {
                    if (args.How == "key")
                    {
                        using (ui.Key(1))
                        {
                            if (!args.Model.Flag)
                            {
                                ui.Label("dropped");
                            }
                        }
                    }
                    else
                    {
                        _ = args.Model.Flag ? ui.Island(static () => new UiNode()) : ui.Label("dropped");
                    }
                    if (args.Model.Throw)
                    {
                        throw new InvalidOperationException("boom");
                    }
                });
            }
        });
        rig.Frame();
        UiNode dropped = rig.Main.Root.Children.Single();
        model.Flag = true;
        model.Throw = true;
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("boom"));
        rig.Rerun();
        Assert.That(dropped.Parent, Is.Null, "taken down by its own scope before the throw, so not kept");
        model.Throw = false;
        rig.Rerun();
        rig.Rerun();
        Assert.That(dropped.Parent, Is.Null);
    }

    [Test]
    public void Builder_UsedOutsideARun_IsRefused()
    {
        UiBuilder? kept = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            kept = ui;
        });
        rig.Frame();
        Assert.That(() => kept!.Label("late"), Throws.InvalidOperationException.With.Message.Contains("outside a run"));
        Assert.That(() => kept!.Key(1), Throws.InvalidOperationException.With.Message.Contains("outside a run"));
        Assert.That(() => kept!.Widget(static (UiWidgetContext context) => (new UiNode(), new object()), "file", 1), Throws.InvalidOperationException.With.Message.Contains("outside a run"));
        Assert.That(() => kept!.Enclosing<object>(), Throws.InvalidOperationException.With.Message.Contains("outside a run"));
    }

    // ---------- Runs the layer asks for itself

    [Test]
    public void Handler_WritingAPlainModel_ShowsWithoutARequest()
    {
        RxModel model = new RxModel();
        UiNode? button = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                using (UiScope scope = ui.Button(() => model.Count++))
                {
                    button = scope.Node;
                    ui.Label("clicked " + model.Count);
                }
            }
        });
        rig.Frame();
        rig.Click(button!);
        rig.Frame();
        Assert.That(Labels(button!), Is.EqualTo(new[] { "clicked 1" }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ControlledValue_LandsAnEchoAtOnce_AndARefusalAfterTheTimeout(bool rejecting)
    {
        RxModel model = new RxModel { Rejecting = rejecting };
        UiNode? box = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                using (UiScope scope = ui.CheckBox(model.On, on =>
                {
                    if (!model.Rejecting)
                    {
                        model.On = on;
                    }
                }))
                {
                    box = scope.Node;
                    ui.Label("check");
                }
            }
        });
        rig.Frame();
        UserValue<bool> value = ((LayoutCheck)box!.Layout!).Checked;
        List<bool> shown = new List<bool>();
        value.Changed = (on, origin) => shown.Add(on);
        rig.Click(box);
        for (int frame = 0; frame < 90; frame++)
        {
            rig.Frame();
        }
        Assert.That(value.Value, Is.EqualTo(!rejecting));
        Assert.That(value.IsPending, Is.False);
        Assert.That(shown, Is.EqualTo(rejecting ? new[] { true, false } : new[] { true }), "an echo never flickers back");
    }

    // ---------- What the layer owns

    [Test]
    public void OmittedArgument_IsSetToItsDefault()
    {
        RxModel model = new RxModel { Flag = true };
        UiNode? stack = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                using (UiScope scope = model.Flag ? ui.Stack(Axis.Vertical, 5) : ui.Stack(Axis.Vertical))
                {
                    stack = scope.Node;
                }
            }
        });
        rig.Frame();
        Assert.That(((LayoutStack)stack!.Layout!).Gap, Is.EqualTo(5));
        model.Flag = false;
        rig.Rerun();
        Assert.That(((LayoutStack)stack.Layout!).Gap, Is.Zero);
    }

    [Test]
    public void ChildAddedBySomeoneElse_IsReportedOnceAndLeft_ButAnIslandsAreTheApps()
    {
        UiNode? stack = null;
        UiNode? island = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                using (UiScope scope = ui.Stack(Axis.Vertical))
                {
                    stack = scope.Node;
                    ui.Label("built");
                }
                island = ui.Island(static () =>
                {
                    UiNode node = new UiNode();
                    node.Layout = new LayoutStack(Axis.Vertical);
                    return node;
                }).Node;
            }
        });
        rig.Frame();
        UiNode foreign = new UiNode();
        stack!.Add(foreign);
        UiNode owned = new UiNode();
        island!.Add(owned);
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("didn't make it"));
        rig.Rerun();
        rig.Rerun();
        Assert.That(foreign.Parent, Is.SameAs(stack));
        Assert.That(owned.Parent, Is.SameAs(island));
    }

    [Test]
    public void Popup_IsOpenWhileBuilt()
    {
        RxModel model = new RxModel { Flag = true };
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                UiNode owner = ui.Label("owner").Node;
                if (model.Flag)
                {
                    using (ui.Popup(rig.Popups, owner, new Placement(owner, PlacementSide.Bottom, Align.Start, Vector2F.Zero, true, true)))
                    {
                        ui.Label("inside");
                    }
                }
            }
        });
        rig.Frame();
        Assert.That(rig.Popups.Popups, Has.Count.EqualTo(1));
        Popup popup = rig.Popups.Popups[0];
        Assert.That(Labels(popup.Content), Is.EqualTo(new[] { "inside" }));
        Assert.That(popup.Content.IsPlaced, Is.True);
        Assert.That(Labels(rig.Main.Root), Is.EqualTo(new[] { "owner" }));

        model.Flag = false;
        rig.Rerun();
        Assert.That(rig.Popups.Popups, Is.Empty);
    }

    [Test]
    public void Dispose_TakesDownWhatTheLayerBuilt()
    {
        RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                UiNode owner = ui.Label("owner").Node;
                using (ui.Popup(rig.Popups, owner, new Placement(owner, PlacementSide.Bottom, Align.Start, Vector2F.Zero, true, true)))
                {
                    ui.Label("inside");
                }
            }
        });
        rig.Frame();
        rig.Dispose();
        Assert.That(rig.Main.Root.Children, Is.Empty);
        Assert.That(rig.Popups.Popups, Is.Empty);
        Assert.That(rig.Root.Rebuild == null, Is.True);
    }

    // ---------- With size observers

    [Test]
    public void ObserverWritingState_ChangesWhatsBuilt_InTheSameUpdate()
    {
        UiState<bool>? wide = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                using (UiScope scope = ui.Stack(Axis.Vertical))
                {
                    UiState<bool> state = ui.State(false);
                    wide = state;
                    scope.Width(SizeSpec.Fixed(300)).SizeChanged(change => state.Value = change.Current.X > 200);
                    if (state.Value)
                    {
                        ui.Label("wide");
                    }
                }
            }
        });
        rig.Root.Update();
        Assert.That(wide!.Value, Is.True);
        UiNode label = rig.Main.Root.Children[0].Children.Single();
        Assert.That(TextOf(label), Is.EqualTo("wide"));
        Assert.That(label.IsPlaced, Is.True, "built and laid out within the one Update");
        Assert.That(rig.Runs, Is.EqualTo(3), "the observer heard the stack grow, and asked for a run that changed nothing");
    }

    // ---------- Modifiers

    private static readonly StyleBox RxLook = new StyleBox { Padding = new Thickness(3, 3, 3, 3) };
    private static readonly StyleText RxText = new StyleText { Size = 20 };

    // Every modifier's name, from the public surface, so a new one joins the sweep below.
    private static IEnumerable<string> ModifierNames()
    {
        return typeof(UiModifiers).GetMethods(BindingFlags.Public | BindingFlags.Static).Select(method => method.Name).Distinct().OrderBy(name => name, StringComparer.Ordinal);
    }

    // Sets the modifier `name` to a value other than unset. A modifier missing here fails the sweep.
    private static void ApplyModifier(UiLeaf node, string name)
    {
        switch (name)
        {
            case "Width":
                node.Width(SizeSpec.Fixed(50));
                break;
            case "Height":
                node.Height(SizeSpec.Fixed(50));
                break;
            case "MinWidth":
                node.MinWidth(40);
                break;
            case "MaxWidth":
                node.MaxWidth(40);
                break;
            case "MinHeight":
                node.MinHeight(40);
                break;
            case "MaxHeight":
                node.MaxHeight(40);
                break;
            case "AlignInline":
                node.AlignInline(Align.Center);
                break;
            case "AlignBlock":
                node.AlignBlock(Align.Center);
                break;
            case "Padding":
                node.Padding(new Thickness(1, 2, 3, 4));
                break;
            case "Style":
                node.Style(RxLook);
                break;
            case "TextStyle":
                node.TextStyle(RxText);
                break;
            case "Tooltip":
                node.Tooltip("[Tip]");
                break;
            case "Enabled":
                node.Enabled(false);
                break;
            case "ClipChildren":
                node.ClipChildren(true);
                break;
            case "Zoom":
                node.Zoom(2);
                break;
            case "Direction":
                node.Direction(Direction.Rtl);
                break;
            case "LayoutParams":
                node.LayoutParams(new ParamsPin([], []));
                break;
            case "SizeChanged":
                node.SizeChanged(static change => { });
                break;
            default:
                throw new InvalidOperationException($"No sample for modifier {name}; add one.");
        }
    }

    private static object? PropertyOf(UiNode node, string name)
    {
        return typeof(UiNode).GetProperty(name)!.GetValue(node);
    }

    [TestCaseSource(nameof(ModifierNames))]
    public void Modifier_NoLongerSet_GoesBackToUnset(string name)
    {
        RxModel model = new RxModel { Flag = true };
        UiNode? label = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                using (ui.Container(static () =>
                {
                    UiNode node = new UiNode();
                    node.Layout = new LayoutPin();
                    node.Width = SizeSpec.Fixed(200);
                    node.Height = SizeSpec.Fixed(200);
                    return node;
                }))
                {
                    UiLeaf made = ui.Label("label");
                    label = made.Node;
                    if (model.Flag)
                    {
                        ApplyModifier(made, name);
                    }
                }
            }
        });
        rig.Frame();
        object? unset = PropertyOf(new UiNode(), name);
        Assert.That(PropertyOf(label!, name), Is.Not.EqualTo(unset), "the modifier applied");

        model.Flag = false;
        rig.Rerun();
        Assert.That(PropertyOf(label!, name), Is.EqualTo(unset));
    }

    [Test]
    public void Modifiers_AreNamedForTheNodePropertiesTheySet()
    {
        foreach (string name in ModifierNames())
        {
            PropertyInfo? property = typeof(UiNode).GetProperty(name);
            Assert.That(property is { CanWrite: true }, Is.True, $"{name} names a settable UiNode property");
        }
    }

    [Test]
    public void BuiltNodes_StartWithEveryModifierUnset()
    {
        RxCountingColumn[] column = new RxCountingColumn[1];
        using RxRig rig = new RxRig((ui, rig) => EveryCall(ui, rig, column, false));
        rig.Frame();
        UiNode fresh = new UiNode();
        List<UiNode> built = Subtree(rig.Main.Root).Skip(1).Concat(rig.Popups.Popups.SelectMany(popup => Subtree(popup.Content))).ToList();
        Assert.That(built.Any(node => node.Layout is LayoutText text && text.Text == "in a popup"), Is.True, "popup content is checked too");
        Assert.That(built, Has.Count.GreaterThan(20));
        foreach (UiNode node in built)
        {
            foreach (string name in ModifierNames())
            {
                Assert.That(PropertyOf(node, name), Is.EqualTo(PropertyOf(fresh, name)), $"node {node.Id} ({node.Layout?.GetType().Name ?? "no layout"}) starts with {name} set; a widget's factory leaves what modifiers set unset");
            }
        }
    }

    [Test]
    public void Modifier_UnderAnIf_FollowsIt()
    {
        RxModel model = new RxModel { Flag = true };
        UiNode? label = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                UiLeaf made = ui.Label("label");
                label = made.Node;
                if (model.Flag)
                {
                    made.Style(RxLook);
                }
            }
        });
        rig.Frame();
        Assert.That(label!.EffectiveStyle, Is.SameAs(RxLook));

        model.Flag = false;
        rig.Rerun();
        Assert.That(label.Style, Is.Null);
        Assert.That(label.EffectivePadding, Is.EqualTo(default(Thickness)), "the look's padding went with it");

        model.Flag = true;
        rig.Rerun();
        Assert.That(label.EffectiveStyle, Is.SameAs(RxLook));
    }

    [Test]
    public void Modifier_OnScopes_AppliesAndGoes()
    {
        RxModel model = new RxModel { Flag = true };
        UiNode? stack = null;
        UiNode? content = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                using (UiScope scope = ui.Stack(Axis.Vertical))
                {
                    stack = scope.Node;
                    if (model.Flag)
                    {
                        scope.Padding(new Thickness(5, 5, 5, 5));
                    }
                    UiNode owner = ui.Label("owner").Node;
                    using (UiScope popup = ui.Popup(rig.Popups, owner, new Placement(owner, PlacementSide.Bottom, Align.Start, Vector2F.Zero, true, true)))
                    {
                        content = popup.Node;
                        if (model.Flag)
                        {
                            popup.Width(SizeSpec.Fixed(77));
                        }
                        ui.Label("in a popup");
                    }
                }
            }
        });
        rig.Frame();
        Assert.That(stack!.Padding, Is.EqualTo(new Thickness(5, 5, 5, 5)));
        Assert.That(content!.Width, Is.EqualTo(SizeSpec.Fixed(77)));

        model.Flag = false;
        rig.Rerun();
        Assert.That(stack.Padding, Is.Null);
        Assert.That(content.Width, Is.EqualTo(SizeSpec.Fit));
    }

    [Test]
    public void Modifier_InAFailingComponent_StaysUntilItRunsThrough()
    {
        RxModel model = new RxModel { Flag = true };
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.Component(model, static (UiBuilder ui, in RxModel model) =>
                {
                    UiLeaf made = ui.Label("label").Width(SizeSpec.Fixed(10));
                    if (model.Throw)
                    {
                        throw new InvalidOperationException("boom");
                    }
                    if (model.Flag)
                    {
                        made.Style(RxLook);
                    }
                });
            }
        });
        rig.Frame();
        UiNode label = rig.Main.Root.Children.Single();
        Assert.That(label.Style, Is.SameAs(RxLook));

        model.Throw = true;
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("boom"));
        rig.Rerun();
        Assert.That(label.Style, Is.SameAs(RxLook), "the failing run never reached the Style call, and keeps it");
        Assert.That(label.Width, Is.EqualTo(SizeSpec.Fixed(10)));
        rig.Rerun();
        Assert.That(label.Style, Is.SameAs(RxLook), "still, on a second failing run");

        model.Throw = false;
        model.Flag = false;
        rig.Rerun();
        Assert.That(label.Style, Is.Null, "the first run through that doesn't set it resets it");
        Assert.That(label.Width, Is.EqualTo(SizeSpec.Fixed(10)));
    }

    [Test]
    public void Modifier_BoundsSetByTurns_NeverClash()
    {
        RxModel model = new RxModel();
        UiNode? label = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                UiLeaf made = ui.Label("label");
                label = made.Node;
                if (model.Flag)
                {
                    made.MinWidth(200).MinHeight(200);
                }
                else
                {
                    made.MaxWidth(100).MaxHeight(100);
                }
            }
        });
        rig.Frame();
        model.Flag = true;
        rig.Rerun();
        Assert.That((label!.MinWidth, label.MaxWidth, label.MinHeight, label.MaxHeight), Is.EqualTo((200f, float.PositiveInfinity, 200f, float.PositiveInfinity)));

        model.Flag = false;
        rig.Rerun();
        Assert.That((label.MinWidth, label.MaxWidth, label.MinHeight, label.MaxHeight), Is.EqualTo((0f, 100f, 0f, 100f)));
    }

    [Test]
    public void Modifier_BoundsClashingInOneRun_AreTheAppsError()
    {
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.Label("label").MaxWidth(100).MinWidth(200);
            }
        });
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("minimum would exceed"));
        rig.Frame();
    }

    [Test]
    public void SizeObserver_HearsChanges_AndAsksForARun()
    {
        RxModel model = new RxModel { Flag = true };
        List<SizeChange> heard = new List<SizeChange>();
        UiNode? label = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                UiLeaf made = ui.Label("label " + model.Count).Width(SizeSpec.Fixed(100 + model.Items.Count));
                label = made.Node;
                if (model.Flag)
                {
                    made.SizeChanged(change =>
                    {
                        heard.Add(change);
                        model.Count++;
                    });
                }
            }
        });
        rig.Frame();
        Assert.That(heard, Has.Count.EqualTo(1), "the first layout");
        Assert.That(TextOf(label!), Is.EqualTo("label 1"), "a plain-model write in it asked for a run, in the same Update");

        rig.Rerun();
        Assert.That(heard, Has.Count.EqualTo(1), "a fresh delegate each run, but no size change");

        model.Flag = false;
        rig.Rerun();
        model.Items.Add(1);
        rig.Rerun();
        Assert.That(heard, Has.Count.EqualTo(1), "unset, it hears nothing");
        Assert.That(label!.SizeChanged, Is.Null);

        model.Flag = true;
        rig.Rerun();
        Assert.That(heard, Has.Count.EqualTo(2), "set again, it hears the current size");
        Assert.That(heard[1].Previous, Is.Null);
        Assert.That(heard[1].Current.X, Is.EqualTo(101));
    }

    [Test]
    public void Modifier_InAComponentAFailingOneNeverReached_Stays()
    {
        RxModel model = new RxModel { Flag = true };
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.Component(model, static (UiBuilder ui, in RxModel model) =>
                {
                    if (model.Throw)
                    {
                        throw new InvalidOperationException("boom");
                    }
                    ui.Component(model, static (UiBuilder ui, in RxModel model) =>
                    {
                        UiLeaf made = ui.Label("inner");
                        if (model.Flag)
                        {
                            made.Style(RxLook);
                        }
                    });
                });
            }
        });
        rig.Frame();
        UiNode label = rig.Main.Root.Children.Single();
        Assert.That(label.Style, Is.SameAs(RxLook));

        model.Throw = true;
        model.Flag = false;
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("boom"));
        rig.Rerun();
        Assert.That(label.Style, Is.SameAs(RxLook), "the inner component never ran, and keeps what it set");

        model.Throw = false;
        rig.Rerun();
        Assert.That(label.Style, Is.Null);
    }

    [Test]
    public void Modifier_WhenTheWholeBodyFails_Stays()
    {
        RxModel model = new RxModel { Flag = true };
        UiNode? label = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                UiLeaf made = ui.Label("label");
                label = made.Node;
                if (model.Throw)
                {
                    throw new InvalidOperationException("boom");
                }
                if (model.Flag)
                {
                    made.Style(RxLook);
                }
            }
        });
        rig.Frame();
        model.Throw = true;
        model.Flag = false;
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("boom"));
        rig.Rerun();
        Assert.That(label!.Style, Is.SameAs(RxLook));

        model.Throw = false;
        rig.Rerun();
        Assert.That(label.Style, Is.Null);
    }

    [Test]
    public void Modifier_AnInvalidBound_ChangesNothing()
    {
        RxModel model = new RxModel();
        UiNode? label = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.Component(model, static (UiBuilder ui, in RxModel model) =>
                {
                    UiLeaf made = ui.Label("label");
                    if (model.Flag)
                    {
                        made.MaxWidth(-1);
                    }
                    else
                    {
                        made.MinWidth(10);
                    }
                });
            }
        });
        rig.Frame();
        label = rig.Main.Root.Children.Single();
        model.Flag = true;
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("maximum must be non-negative"));
        rig.Rerun();
        Assert.That(label.MinWidth, Is.EqualTo(10), "the refused maximum dropped nothing first");
    }

    [Test]
    public void Island_LeavingTheBuild_LeavesWithNothingTheLayerSet()
    {
        RxModel model = new RxModel { Flag = true };
        UiNode kept = null!;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                if (model.Flag)
                {
                    kept = ui.Island(static () => new UiNode()).Width(SizeSpec.Fixed(40)).SizeChanged(static change => { }).Node;
                }
            }
        });
        rig.Frame();
        Assert.That(kept.Width, Is.EqualTo(SizeSpec.Fixed(40)));

        model.Flag = false;
        rig.Rerun();
        Assert.That(kept.Parent, Is.Null);
        Assert.That(kept.Width, Is.EqualTo(SizeSpec.Fit));
        Assert.That(kept.SizeChanged, Is.Null, "no observer of the layer's is left to call a dead run's handler");
    }

    [Test]
    public void Modifier_TakingOverAPropertySetElsewhere_IsReported()
    {
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.Island(static () =>
                {
                    UiNode node = new UiNode();
                    node.Width = SizeSpec.Fixed(200);
                    return node;
                }).Width(SizeSpec.Fixed(100));
            }
        });
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("Width was already set"));
        rig.Frame();
        rig.Rerun();
    }

    // ---------- Custom widgets

    [Test]
    public void CustomWidget_KeepsItsNodeAndState_AndTakesModifiers()
    {
        RxGaugeState[] seen = new RxGaugeState[1];
        UiNode? gauge = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                gauge = ui.RxGauge(0.5, static value => { }, null, seen).Width(SizeSpec.Fixed(90)).Node;
                ui.RxGauge(0.25, static value => { }, null, null);
            }
        });
        rig.Frame();
        UiNode first = gauge!;
        RxGaugeState state = seen[0];
        Assert.That(rig.Main.Root.Children, Has.Count.EqualTo(2), "two gauges side by side are two places");
        Assert.That(state.Slider.Value.Value, Is.EqualTo(0.5));
        Assert.That(first.Width, Is.EqualTo(SizeSpec.Fixed(90)));

        rig.Rerun();
        Assert.That(gauge, Is.SameAs(first));
        Assert.That(seen[0], Is.SameAs(state));
    }

    [Test]
    public void CustomWidget_Handler_IsTheRunsAndGoesWhenNoLongerSet()
    {
        RxModel model = new RxModel { Flag = true };
        RxGaugeState[] seen = new RxGaugeState[1];
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.RxGauge(0.5, static value => { }, model.Flag ? () => model.Count++ : null, seen);
            }
        });
        rig.Frame();
        int runs = rig.Runs;
        seen[0].Ping.Invoke();
        Assert.That(model.Count, Is.EqualTo(1));
        rig.Frame();
        Assert.That(rig.Runs, Is.EqualTo(runs + 1), "the handler asked for a run");

        model.Flag = false;
        rig.Rerun();
        runs = rig.Runs;
        seen[0].Ping.Invoke();
        rig.Frame();
        Assert.That(model.Count, Is.EqualTo(1), "a run stopped setting it, so it fires nothing");
        Assert.That(rig.Runs, Is.EqualTo(runs));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void CustomWidget_Value_LandsAnEchoOrARefusal(bool rejecting)
    {
        RxModel model = new RxModel { Rejecting = rejecting };
        double shown = 0.5;
        RxGaugeState[] seen = new RxGaugeState[1];
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.RxGauge(shown, value =>
                {
                    if (!model.Rejecting)
                    {
                        shown = value;
                    }
                }, null, seen);
            }
        });
        rig.Frame();
        seen[0].Slider.Value.Propose(0.8);
        for (int frame = 0; frame < 90; frame++)
        {
            rig.Frame();
        }
        Assert.That(seen[0].Slider.Value.Value, Is.EqualTo(rejecting ? 0.5 : 0.8));
        Assert.That(seen[0].Slider.Value.IsPending, Is.False);
    }

    [Test]
    public void CustomWidget_Enclosing_FindsTheInnermost()
    {
        List<UiNode> tabs = new List<UiNode>();
        using RxRig rig = new RxRig((ui, rig) =>
        {
            tabs.Clear();
            using (ui.Layer(rig.Main))
            {
                using (ui.RxTabs("outer"))
                {
                    tabs.Add(ui.RxTab().Node);
                    using (ui.RxTabs("inner"))
                    {
                        tabs.Add(ui.RxTab().Node);
                    }
                    using (ui.Stack(Axis.Vertical))
                    {
                        tabs.Add(ui.RxTab().Node);
                    }
                }
            }
        });
        rig.Frame();
        Assert.That(tabs.Select(TextOf), Is.EqualTo(new[] { "outer", "inner", "outer" }), "a nearer widget of another kind doesn't hide it");
    }

    private static int Line([CallerLineNumber] int line = 0)
    {
        return line;
    }

    [Test]
    public void SingleSlot_ASecondNodeBuiltIntoIt_IsRefusedAtItsCall()
    {
        int second = 0;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                using (ui.CheckBox(true, static value => { }))
                {
                    ui.Label("one");
                    second = Line() + 1;
                    ui.Label("two");
                }
            }
        });
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("holds one node") && record.Message.Contains($"ReactiveTests.cs:{second}"));
        rig.Frame();
    }

    [Test]
    public void Composite_PutsWhatsBuiltInsideInItsBody_AndTakesModifiersOnItsNode()
    {
        RxModel model = new RxModel { Flag = true };
        UiNode? frame = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                using (UiScope scope = ui.RxFrame(model.Flag ? "title" : "renamed").Width(SizeSpec.Fixed(150)))
                {
                    frame = scope.Node;
                    ui.Label("a");
                    if (model.Flag)
                    {
                        ui.Label("b");
                    }
                }
            }
        });
        rig.Frame();
        UiNode title = frame!.Children[0];
        UiNode body = frame.Children[1];
        UiNode a = body.Children[0];
        Assert.That(frame.Children, Has.Count.EqualTo(3));
        Assert.That(TextOf(title), Is.EqualTo("title"));
        Assert.That(Labels(body), Is.EqualTo(new[] { "a", "b" }));
        Assert.That(frame.Width, Is.EqualTo(SizeSpec.Fixed(150)));
        model.Flag = false;
        rig.Rerun();
        Assert.That(frame.Children.Take(2), Is.EqualTo(new[] { title, body }));
        Assert.That(TextOf(title), Is.EqualTo("renamed"));
        Assert.That(body.Children, Is.EqualTo(new[] { a }));
    }

    [Test]
    public void Composite_TwoSlots_FillEach_AndWhatARunDoesntOpenGoes()
    {
        RxModel model = new RxModel { Count = 2 };
        UiNode? split = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                RxSplitHandle handle = ui.RxSplit();
                split = handle.Node;
                if (model.Count == 0)
                {
                    handle.Leaf();
                }
                if (model.Count >= 1)
                {
                    using (handle.Start())
                    {
                        ui.Label("start");
                    }
                }
                if (model.Count >= 2)
                {
                    using (handle.End())
                    {
                        ui.Label("end");
                    }
                }
            }
        });
        rig.Frame();
        Assert.That(split!.ChildrenIn(RxSplitLayout.Start).Select(TextOf), Is.EqualTo(new[] { "start" }));
        Assert.That(split.ChildrenIn(RxSplitLayout.End).Select(TextOf), Is.EqualTo(new[] { "end" }));
        UiNode start = split.Children[0];
        model.Count = 1;
        rig.Rerun();
        Assert.That(split.Children, Is.EqualTo(new[] { start }));
        model.Count = 0;
        rig.Rerun();
        Assert.That(split.Children, Is.Empty);
    }

    [Test]
    public void Composite_OpeningASlotTwiceInARun_IsRefused()
    {
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                RxSplitHandle handle = ui.RxSplit();
                using (handle.Start())
                {
                }
                using (handle.Start())
                {
                }
            }
        });
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("twice in one run"));
        rig.Frame();
    }

    [Test]
    public void Composite_OpeningANodeOutsideIt_IsRefused()
    {
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                using (ui.RxFrame("frame", into: rig.Main.Root))
                {
                }
            }
        });
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("isn't its node or a node beneath it"));
        rig.Frame();
    }

    [Test]
    public void Composite_OpeningAnotherNodeInARun_TakesTheOldContentDown()
    {
        RxModel model = new RxModel();
        UiNode? frame = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                using (UiScope scope = ui.RxFrame("title", model.Flag))
                {
                    frame = scope.Node;
                    ui.Label("a");
                }
            }
        });
        rig.Frame();
        UiNode body = frame!.Children[1];
        UiNode aside = frame.Children[2];
        Assert.That(Labels(body), Is.EqualTo(new[] { "a" }));
        model.Flag = true;
        rig.Rerun();
        Assert.That(body.Children, Is.Empty);
        Assert.That(Labels(aside), Is.EqualTo(new[] { "a" }));
    }

    [Test]
    public void Composite_InAFailingComponent_KeepsContentItDidntReopen()
    {
        RxModel model = new RxModel();
        UiNode split;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.Component(model, static (UiBuilder ui, in RxModel model) =>
                {
                    RxSplitHandle handle = ui.RxSplit();
                    using (handle.End())
                    {
                        ui.Label("end");
                    }
                    if (model.Throw)
                    {
                        throw new InvalidOperationException("boom");
                    }
                    using (handle.Start())
                    {
                        ui.Label("start");
                    }
                });
            }
        });
        rig.Frame();
        split = rig.Main.Root.Children[0];
        UiNode start = split.ChildrenIn(RxSplitLayout.Start)[0];
        UiNode end = split.ChildrenIn(RxSplitLayout.End)[0];
        model.Throw = true;
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("boom"));
        rig.Rerun();
        Assert.That(split.Children, Is.EqualTo(new[] { start, end }));
    }

    [Test]
    public void SingleSlot_HeldByANodeTheLayerDidntMake_IsReported_AndTheRunGoesOn()
    {
        RxModel model = new RxModel();
        UiNode? box = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                using (UiScope scope = ui.CheckBox(true, static value => { }))
                {
                    box = scope.Node;
                    if (model.Flag)
                    {
                        ui.Label("built");
                    }
                }
                ui.Label(model.Flag ? "after, again" : "after");
            }
        });
        rig.Frame();
        UiNode foreign = Widgets.Label("foreign");
        box!.Add(foreign);
        model.Flag = true;
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains($"node {foreign.Id}") && record.Message.Contains("didn't make it"));
        rig.Rerun();
        rig.Rerun();
        Assert.That(box.Children, Is.EqualTo(new[] { foreign }));
        Assert.That(Labels(rig.Main.Root), Is.EqualTo(new[] { "after, again" }));
    }

    [Test]
    public void ParamsTheParentDoesntRead_LeaveTheNodeOut_AndTheRestOfTheRunLands()
    {
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                using (ui.Stack(Axis.Vertical))
                {
                    ui.Label("misplaced").LayoutParams(new ParamsGrid(0, 0));
                    ui.Label("kept");
                }
                ui.Label("after");
            }
        });
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("left out") && record.Message.Contains(nameof(ParamsGrid)));
        rig.Frame();
        rig.Rerun();
        UiNode stack = rig.Main.Root.Children[0];
        Assert.That(Labels(stack), Is.EqualTo(new[] { "kept" }));
        Assert.That(Labels(rig.Main.Root), Is.EqualTo(new[] { "after" }));
    }

    [Test]
    public void CustomWidget_Enclosing_OutsideAnyIsRefused()
    {
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.RxTab();
            }
        });
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains(nameof(RxTabsState)));
        rig.Frame();
    }

    [Test]
    public void CustomWidget_ADifferentCreate_ReplacesTheNode()
    {
        RxModel model = new RxModel();
        UiNode? made = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                made = model.Flag ? ui.RxGauge(0.5, static value => { }, null, null).Node : ui.Label("label").Node;
            }
        });
        rig.Frame();
        UiNode label = made!;
        model.Flag = true;
        rig.Rerun();
        Assert.That(made, Is.Not.SameAs(label));
        Assert.That(label.Parent, Is.Null);
        Assert.That(rig.Main.Root.Children.Single(), Is.SameAs(made));
    }

    [Test]
    public void CustomWidget_ACreateThatThrows_PlacesNothing()
    {
        RxModel model = new RxModel();
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.Component(model, static (UiBuilder ui, in RxModel model) =>
                {
                    _ = model.Flag ? ui.RxBroken() : ui.Label("kept");
                });
            }
        });
        rig.Frame();
        UiNode kept = rig.Main.Root.Children.Single();
        model.Flag = true;
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("broken create"));
        rig.Rerun();
        Assert.That(rig.Main.Root.Children.Single(), Is.SameAs(kept), "the failing component keeps what was there");

        model.Flag = false;
        rig.Rerun();
        Assert.That(rig.Main.Root.Children.Single(), Is.SameAs(kept), "and the place still holds it");
    }

    [Test]
    public void CustomWidget_ThrowingAfterItsCreate_IsWholeNextRun()
    {
        RxModel model = new RxModel { Throw = true };
        RxGaugeState[] seen = new RxGaugeState[1];
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.Component((model, seen), static (UiBuilder ui, in (RxModel Model, RxGaugeState[] Seen) args) =>
                {
                    ui.RxGauge(args.Model.Throw ? -1 : 0.3, static value => { }, null, args.Seen);
                });
            }
        });
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("negative gauge"));
        rig.Frame();
        RxGaugeState state = seen[0];

        model.Throw = false;
        rig.Rerun();
        Assert.That(seen[0], Is.SameAs(state), "the next run finds the widget it made");
        Assert.That(state.Slider.Value.Value, Is.EqualTo(0.3));
        Assert.That(rig.Main.Root.Children, Has.Count.EqualTo(1));
    }

    [Test]
    public void CustomWidget_State_IsDisposedWhenItsNodeLeaves_NotWhenItsComponentFails()
    {
        RxModel model = new RxModel { Flag = true };
        RxGaugeState[] seen = new RxGaugeState[1];
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.Component((model, seen), static (UiBuilder ui, in (RxModel Model, RxGaugeState[] Seen) args) =>
                {
                    if (args.Model.Throw)
                    {
                        throw new InvalidOperationException("boom");
                    }
                    if (args.Model.Flag)
                    {
                        ui.RxGauge(0.5, static value => { }, null, args.Seen);
                    }
                });
            }
        });
        rig.Frame();
        RxGaugeState state = seen[0];

        model.Throw = true;
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("boom"));
        rig.Rerun();
        Assert.That(state.Disposals, Is.Zero);

        model.Throw = false;
        model.Flag = false;
        rig.Rerun();
        Assert.That(state.Disposals, Is.EqualTo(1));
        rig.Rerun();
        Assert.That(state.Disposals, Is.EqualTo(1));
    }

    [Test]
    public void CustomWidget_StateThatThrowsOnDispose_IsReported_AndTheRunCompletes()
    {
        RxModel model = new RxModel { Flag = true };
        RxGaugeState[] seen = new RxGaugeState[1];
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                if (model.Flag)
                {
                    ui.RxGauge(0.5, static value => { }, null, seen);
                }
                ui.Label("count " + model.Count);
            }
        });
        rig.Frame();
        seen[0].ThrowOnDispose = true;
        model.Flag = false;
        model.Count = 1;
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("gauge dispose"));
        rig.Rerun();
        Assert.That(TextOf(rig.Main.Root.Children.Single()), Is.EqualTo("count 1"));
        Assert.That(seen[0].Disposals, Is.EqualTo(1));
    }

    [Test]
    public void CustomWidget_State_IsDisposedWithTheLayer()
    {
        RxGaugeState[] seen = new RxGaugeState[1];
        RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.RxGauge(0.5, static value => { }, null, seen);
            }
        });
        rig.Frame();
        rig.Dispose();
        Assert.That(seen[0].Disposals, Is.EqualTo(1));
    }

    [Test]
    public void CustomWidget_CellSetByAnotherComponent_IsRefused()
    {
        RxGaugeState[] seen = new RxGaugeState[1];
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.RxGauge(0.5, static value => { }, null, seen);
                ui.Component(seen, static (UiBuilder ui, in RxGaugeState[] seen) =>
                {
                    seen[0].Ping.Set(static () => { });
                });
            }
        });
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("component that builds the widget"));
        rig.Frame();
    }

    [Test]
    public void CustomWidget_CellSetAfterItsNodeLeft_IsRefused()
    {
        RxModel model = new RxModel { Flag = true };
        RxGaugeState[] seen = new RxGaugeState[1];
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                if (model.Flag)
                {
                    ui.RxGauge(0.5, static value => { }, null, seen);
                }
                else
                {
                    seen[0].Ping.Set(static () => { });
                }
            }
        });
        rig.Frame();
        model.Flag = false;
        rig.Rerun();
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("left the build"));
        rig.Rerun();
    }

    [Test]
    public void CustomWidget_ValueNoLongerSet_RefusesAPendingChange()
    {
        RxModel model = new RxModel { Flag = true };
        RxGaugeState[] seen = new RxGaugeState[1];
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.RxGauge(0.5, model.Flag ? static value => { } : null, null, seen);
            }
        });
        rig.Frame();
        UserValue<double> value = seen[0].Slider.Value;
        value.Propose(0.9);
        Assert.That(value.IsPending, Is.True);
        model.Flag = false;
        rig.Rerun();
        Assert.That(value.IsPending, Is.False);
        Assert.That(value.Value, Is.EqualTo(0.5));
    }

    [Test]
    public void CustomWidget_CellsAreMadeOnlyInCreate()
    {
        RxGaugeState[] seen = new RxGaugeState[1];
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.RxGauge(0.5, static value => { }, null, seen);
            }
        });
        rig.Frame();
        Assert.That(() => seen[0].Context.Handler(), Throws.InvalidOperationException.With.Message.Contains("create function"));
    }

    [Test]
    public void CustomWidget_CellSetInCreate_IsRefused()
    {
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.RxEager();
            }
        });
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("never in it"));
        rig.Frame();
        Assert.That(rig.Main.Root.Children, Is.Empty, "nothing was placed");
    }

    [Test]
    public void CustomWidget_HandlerAFailingRunDidntReach_StaysUntilARunGoesThrough()
    {
        RxModel model = new RxModel { Flag = true };
        RxGaugeState[] seen = new RxGaugeState[1];
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.Component((model, seen), static (UiBuilder ui, in (RxModel Model, RxGaugeState[] Seen) args) =>
                {
                    if (args.Model.Throw)
                    {
                        throw new InvalidOperationException("boom");
                    }
                    RxModel model = args.Model;
                    ui.RxGauge(0.5, static value => { }, model.Flag ? () => model.Count++ : null, args.Seen);
                });
            }
        });
        rig.Frame();
        model.Throw = true;
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("boom"));
        rig.Rerun();
        seen[0].Ping.Invoke();
        Assert.That(model.Count, Is.EqualTo(1), "the failing run keeps it");

        model.Throw = false;
        model.Flag = false;
        rig.Rerun();
        seen[0].Ping.Invoke();
        Assert.That(model.Count, Is.EqualTo(1));
    }

    [Test]
    public void Widget_SameStateADifferentCreate_ReplacesTheNode()
    {
        RxModel model = new RxModel();
        UiNode? made = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                using (UiScope scope = model.Flag ? ui.Panel(Axis.Vertical) : ui.Stack(Axis.Vertical))
                {
                    made = scope.Node;
                }
            }
        });
        rig.Frame();
        UiNode stack = made!;
        model.Flag = true;
        rig.Rerun();
        Assert.That(made, Is.Not.SameAs(stack));
        Assert.That(made!.StyleSlot, Is.EqualTo(StyleSlot.Panel));
    }

    [Test]
    public void Radio_OutsideAGroup_NamesTheGroupItNeeds()
    {
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                using (ui.Radio(1))
                {
                }
            }
        });
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("RadioGroup<Int32>"));
        rig.Frame();
    }

    [Test]
    public void Widget_ALeafThisRun_LosesItsContent()
    {
        RxModel model = new RxModel { Flag = true };
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.RxSwitch(model.Flag, false);
            }
        });
        rig.Frame();
        UiNode widget = rig.Main.Root.Children.Single();
        UiNode inside = widget.Children.Single();
        model.Flag = false;
        rig.Rerun();
        Assert.That(widget.Children, Is.Empty);
        Assert.That(inside.Parent, Is.Null);
    }

    [Test]
    public void Widget_OpenedTwiceInARun_IsRefused()
    {
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                ui.RxSwitch(true, true);
            }
        });
        scope.Expect(LogLevel.Error, record => record.Category == "ui" && record.Message.Contains("twice"));
        rig.Frame();
    }

    // ---------- Cost

    [Test]
    [Explicit("A benchmark: reports how long a whole run takes per node.")]
    public void Benchmark_WholeRun()
    {
        const int rows = 2000;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                for (int i = 0; i < rows; i++)
                {
                    using (ui.Key(i))
                    {
                        ui.Label("row");
                    }
                }
            }
        });
        rig.Frame();
        Action rebuild = rig.Root.Rebuild!;
        for (int i = 0; i < 20; i++)
        {
            rebuild();
        }
        const int runs = 100;
        Stopwatch watch = Stopwatch.StartNew();
        for (int i = 0; i < runs; i++)
        {
            rebuild();
        }
        watch.Stop();
        double perNode = watch.Elapsed.TotalMilliseconds * 1_000_000 / (runs * rows);
        TestContext.Out.WriteLine($"A whole run of {rows} keyed labels: {watch.Elapsed.TotalMilliseconds / runs:F3} ms, {perNode:F0} ns per node.");
    }
}
