using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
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

    private static string TextOf(Node node)
    {
        return ((LayoutText)node.Layout!).Text;
    }

    private static List<string> Labels(Node parent)
    {
        return parent.Children.Where(child => child.Layout is LayoutText).Select(TextOf).ToList();
    }

    // ---------- Re-running

    // Every builder call, so a run of it again shows what re-running costs; the vocabulary test below keeps it complete.
    private static void EveryCall(UiBuilder ui, RxRig rig, RxCountingColumn[] column)
    {
        using (ui.Layer(rig.Main))
        {
            using (UiScope counted = ui.Container(static root =>
            {
                Node node = root.CreateNode();
                node.Layout = new RxCountingColumn();
                return node;
            }))
            {
                column[0] = (RxCountingColumn)counted.Node.Layout!;
                Node label = ui.Label("label").Node;
                using (ui.Stack(Axis.Horizontal, 2))
                {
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
                ui.Dropdown(1, Options, static chosen => { });
                ui.TextField("text", static text => { });
                ui.Island(static root => root.CreateNode());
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
    private static readonly string[] EveryCallMakes = ["Button", "CheckBox", "Component", "Container", "Dropdown", "Island", "Key", "Label", "Layer", "Panel", "Popup", "Progress", "Radio", "RadioGroup", "Scroll", "Slider", "Stack", "State", "TextField"];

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
        using RxRig rig = new RxRig((ui, rig) => EveryCall(ui, rig, column));
        rig.Frame();
        List<Node> before = Subtree(rig.Main.Root);
        int measures = column[0].Measures;
        Assert.That(rig.Popups.Popups, Has.Count.EqualTo(1));

        rig.Rerun();
        Assert.That(rig.Runs, Is.EqualTo(2));
        Assert.That(Subtree(rig.Main.Root), Is.EqualTo(before), "every node was kept, in place");
        Assert.That(column[0].Measures, Is.EqualTo(measures), "nothing under the column changed size");
        Assert.That(rig.Popups.Popups, Has.Count.EqualTo(1));
    }

    [Test]
    [RequiresCoreClr]
    public void Rerun_OfTheSameBuild_AllocatesNothing()
    {
        RxCountingColumn[] column = new RxCountingColumn[1];
        using RxRig rig = new RxRig((ui, rig) => EveryCall(ui, rig, column));
        rig.Frame();
        rig.Rerun();
        Action rebuild = rig.Root.Rebuild!;
        rebuild();
        long before = GC.GetAllocatedBytesForCurrentThread();
        rebuild();
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
    }

    private static List<Node> Subtree(Node node)
    {
        List<Node> nodes = new List<Node> { node };
        foreach (Node child in node.Children)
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
        Node? field = null;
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
        Node firstField = field!;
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
        Dictionary<string, Node> rows = rig.Main.Root.Children.ToDictionary(TextOf);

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
        Node? first = null;
        Node? island = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                first = model.Flag ? ui.Island(static root => root.CreateNode()).Node : ui.Label("label").Node;
                island = ui.Island(root =>
                {
                    creates++;
                    return root.CreateNode();
                }).Node;
            }
        });
        rig.Frame();
        Node label = first!;
        Node firstIsland = island!;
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
        List<Node> before = Subtree(rig.Main.Root);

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
                        _ = args.Model.Flag ? ui.Island(static root => root.CreateNode()) : ui.Label("dropped");
                    }
                    if (args.Model.Throw)
                    {
                        throw new InvalidOperationException("boom");
                    }
                });
            }
        });
        rig.Frame();
        Node dropped = rig.Main.Root.Children.Single();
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
    }

    // ---------- Runs the layer asks for itself

    [Test]
    public void Handler_WritingAPlainModel_ShowsWithoutARequest()
    {
        RxModel model = new RxModel();
        Node? button = null;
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
        Node? box = null;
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
        Node? stack = null;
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
        Node? stack = null;
        Node? island = null;
        using RxRig rig = new RxRig((ui, rig) =>
        {
            using (ui.Layer(rig.Main))
            {
                using (UiScope scope = ui.Stack(Axis.Vertical))
                {
                    stack = scope.Node;
                    ui.Label("built");
                }
                island = ui.Island(static root =>
                {
                    Node node = root.CreateNode();
                    node.Layout = new LayoutStack(Axis.Vertical);
                    return node;
                }).Node;
            }
        });
        rig.Frame();
        Node foreign = rig.Root.CreateNode();
        stack!.Add(foreign);
        Node owned = rig.Root.CreateNode();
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
                Node owner = ui.Label("owner").Node;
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
                Node owner = ui.Label("owner").Node;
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
                    scope.Node.Width = SizeSpec.Fixed(300);
                    scope.Node.SizeChanged = change => state.Value = change.Current.X > 200;
                    if (state.Value)
                    {
                        ui.Label("wide");
                    }
                }
            }
        });
        rig.Root.Update();
        Assert.That(wide!.Value, Is.True);
        Node label = rig.Main.Root.Children[0].Children.Single();
        Assert.That(TextOf(label), Is.EqualTo("wide"));
        Assert.That(label.IsPlaced, Is.True, "built and laid out within the one Update");
        Assert.That(rig.Runs, Is.EqualTo(2));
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
