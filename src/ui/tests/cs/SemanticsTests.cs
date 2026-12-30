using System;
using System.Collections.Generic;
using System.Linq;
using Buckminster.Input;
using Buckminster.Text;
using Buckminster.Ui;
using NUnit.Framework;

namespace Buckminster.Tests;

[TestFixture]
public class UiSemanticsTests : UiInputFixture
{
    private static SemanticTree Tree(UiInputRig rig)
    {
        rig.Layout();
        rig.Input.Update(rig.Input.Time + 1);
        return rig.Input.SemanticsOf(rig.Surface);
    }

    private static UiNode Labelled(UiInputRig rig, UiNode parent, SemanticRole role, string label, float x, float y)
    {
        UiNode node = rig.Box(parent, x, y, 40, 20);
        node.Semantics = new Semantics { Role = role, Label = label };
        return node;
    }

    private static UiNode Text(UiInputRig rig, UiNode parent, FontLibrary fonts, string text, float x, float y)
    {
        UiNode node = rig.Box(parent, x, y, 40, 20);
        node.Layout = new LayoutText(text) { Families = [fonts.Default] };
        return node;
    }

    [Test]
    public void Tree_NodesWithoutSemantics_AreHoisted_AndTheirClipCarried()
    {
        UiInputRig rig = new UiInputRig();
        UiNode panel = rig.Box(rig.Page, 0, 0, 100, 100);
        UiNode clip = rig.Box(panel, 0, 0, 100, 100);
        clip.ClipChildren = true;
        Labelled(rig, clip, SemanticRole.Button, "OK", 0, 0);
        SemanticTree tree = Tree(rig);
        SemanticNode ok = tree.Get(SemanticRole.Button, "OK");
        Assert.That(ok.Parent, Is.SameAs(tree.Root));
        Assert.That(tree.Root.Role, Is.EqualTo(SemanticRole.Window));
        Assert.That(tree.Root.ClipsChildren, Is.True, "the clip of a node left out is carried by the nearest node in the tree");
        Assert.That(tree.Nodes.Count(), Is.EqualTo(2));
    }

    [Test]
    public void Tree_LeavesOut_UnplacedNodes_AndWhatsUnderAModal()
    {
        UiInputRig rig = new UiInputRig();
        Labelled(rig, rig.Page, SemanticRole.Button, "behind", 0, 0);
        UiNode dialog = Labelled(rig, rig.Page, SemanticRole.Dialog, "dialog", 0, 50);
        dialog.Modal = true;
        Labelled(rig, dialog, SemanticRole.Button, "inside", 0, 0);
        SemanticTree tree = Tree(rig);
        Labelled(rig, rig.Page, SemanticRole.Button, "unplaced", 0, 100);
        Assert.That(tree.Query(name: "behind"), Is.Null);
        Assert.That(tree.Get(SemanticRole.Button, "inside").Parent, Is.SameAs(tree.Get(SemanticRole.Dialog)));
        Assert.That(rig.Input.SemanticsOf(rig.Surface).Query(name: "unplaced"), Is.Null, "a node not laid out yet isn't in the tree");
    }

    [Test]
    public void Tree_APopupSitsRightAfterItsOwner()
    {
        UiInputRig rig = new UiInputRig();
        UiNode opener = Labelled(rig, rig.Page, SemanticRole.Button, "opener", 0, 0);
        UiNode menu = new UiNode();
        menu.Layout = new UiPlaceLayout();
        menu.Width = SizeSpec.Fixed(60);
        menu.Height = SizeSpec.Fixed(60);
        menu.Semantics = new Semantics { Role = SemanticRole.Menu, Label = "menu" };
        Labelled(rig, menu, SemanticRole.MenuItem, "item", 0, 0);
        Labelled(rig, rig.Page, SemanticRole.Button, "later", 0, 100);
        rig.Layer.Open(menu, opener, new Placement(opener, PlacementSide.Bottom, Align.Start, Vector2F.Zero, false, false));
        SemanticTree tree = Tree(rig);
        Assert.That(tree.Root.Children.Select(child => child.Name), Is.EqualTo(new[] { "opener", "menu", "later" }), "beside its owner, so a button's menu isn't the button's presentational content");
        Assert.That(tree.Get(SemanticRole.MenuItem, "item").Parent, Is.SameAs(tree.Get(SemanticRole.Menu)));
    }

    [Test]
    public void Names_ComeFromContent_ForRolesThatTakeThem_UnlessLabelled()
    {
        using FontLibrary fonts = new FontLibrary();
        UiInputRig rig = new UiInputRig();
        UiNode save = rig.Box(rig.Page, 0, 0, 80, 20);
        save.Semantics = new Semantics { Role = SemanticRole.Button };
        Text(rig, save, fonts, "Save", 0, 0);
        Text(rig, save, fonts, "now", 40, 0);
        UiNode close = Labelled(rig, rig.Page, SemanticRole.Button, "Close", 0, 30);
        Text(rig, close, fonts, "X", 0, 0);
        UiNode group = rig.Box(rig.Page, 0, 60, 80, 20);
        group.Semantics = new Semantics { Role = SemanticRole.Group };
        Text(rig, group, fonts, "Volume", 0, 0);
        SemanticTree tree = Tree(rig);
        Assert.That(tree.Get(SemanticRole.Button, "Save now").Children, Is.Empty, "a button's text is its name, not its children");
        Assert.That(tree.Query(name: "X"), Is.Null);
        tree.Get(SemanticRole.Button, "Close");
        Assert.That(tree.Get(SemanticRole.Group).Name, Is.Empty, "a group isn't named from its content");
        Assert.That(tree.Get(SemanticRole.Label, value: "Volume").Parent, Is.SameAs(tree.Get(SemanticRole.Group)));
    }

    [Test]
    public void PresentationalChildren_KeepAFocusableDescendant()
    {
        using FontLibrary fonts = new FontLibrary();
        UiInputRig rig = new UiInputRig();
        UiNode tab = rig.Box(rig.Page, 0, 0, 100, 20);
        tab.Semantics = new Semantics { Role = SemanticRole.Tab };
        Text(rig, tab, fonts, "Inventory", 0, 0);
        UiNode closeTab = Labelled(rig, tab, SemanticRole.Button, "Close tab", 60, 0);
        closeTab.Focusable = Focusable.Navigation;
        SemanticTree tree = Tree(rig);
        SemanticNode inventory = tree.Get(SemanticRole.Tab);
        Assert.That(inventory.Name, Is.EqualTo("Inventory"));
        Assert.That(inventory.Children.Select(child => child.Name), Is.EqualTo(new[] { "Close tab" }));
    }

    [Test]
    public void AFocusableNodeWithoutSemantics_IsAGroupNamedForItsContent()
    {
        using FontLibrary fonts = new FontLibrary();
        UiInputRig rig = new UiInputRig();
        UiNode card = rig.Box(rig.Page, 0, 0, 100, 20);
        card.Focusable = Focusable.Navigation;
        Text(rig, card, fonts, "Quest log", 0, 0);
        SemanticTree tree = Tree(rig);
        Assert.That(tree.Get(name: "Quest log").Role, Is.EqualTo(SemanticRole.Group));
    }

    [Test]
    public void Layouts_DescribeThemselves_UnderTheNodesOwnSemantics()
    {
        using UiFieldRig field = new UiFieldRig();
        field.Node.Semantics = new Semantics { Label = "Name" };
        UiNode scroll = field.Rig.Box(field.Rig.Page, 0, 50, 100, 100);
        scroll.Layout = new LayoutScroll();
        SemanticTree tree = Tree(field.Rig);
        SemanticNode input = tree.Get(SemanticRole.TextInput, "Name");
        Assert.That(input.Selection, Is.Null, "nothing is editing it");
        tree.Get(SemanticRole.ScrollView);
        field.Click();
        field.Type("hi");
        SemanticNode editing = field.Input.SemanticsOf(field.Rig.Surface).Get(SemanticRole.TextInput);
        Assert.That(editing.Value, Is.EqualTo("hi"));
        Assert.That(editing.Selection, Is.EqualTo(new SemanticSelection(2, 2)));
        Assert.That(editing.Focused, Is.True);
        Assert.That(editing.Actions, Does.Contain(SemanticAction.SetValue));
    }

    [Test]
    public void Actions_FollowRoleAndState()
    {
        UiInputRig rig = new UiInputRig();
        UiNode button = Labelled(rig, rig.Page, SemanticRole.Button, "go", 0, 0);
        button.Focusable = Focusable.Navigation;
        UiNode off = Labelled(rig, rig.Page, SemanticRole.Button, "off", 0, 30);
        off.Enabled = false;
        UiNode slider = rig.Box(rig.Page, 0, 60, 80, 20);
        slider.Semantics = new Semantics { Role = SemanticRole.Slider, Range = new SemanticRange(5, 0, 10, 1), Expanded = false };
        UiNode progress = rig.Box(rig.Page, 0, 90, 80, 20);
        progress.Semantics = new Semantics { Role = SemanticRole.ProgressIndicator, Range = new SemanticRange(5, 0, 10, 1) };
        SemanticTree tree = Tree(rig);
        Assert.That(tree.Get(name: "go").Actions, Is.EqualTo(new[] { SemanticAction.Focus, SemanticAction.Click, SemanticAction.ScrollIntoView }));
        Assert.That(tree.Get(name: "off").Actions, Is.EqualTo(new[] { SemanticAction.ScrollIntoView }));
        Assert.That(tree.Get(name: "off").Disabled, Is.True);
        Assert.That(tree.Get(SemanticRole.Slider).Actions, Is.EqualTo(new[] { SemanticAction.ScrollIntoView, SemanticAction.SetValue, SemanticAction.Increment, SemanticAction.Decrement, SemanticAction.Expand }));
        Assert.That(tree.Get(SemanticRole.ProgressIndicator).Actions, Is.EqualTo(new[] { SemanticAction.ScrollIntoView }), "a progress bar's range isn't the user's to set");
    }

    [Test]
    public void Queries_AreStrict()
    {
        UiInputRig rig = new UiInputRig();
        Labelled(rig, rig.Page, SemanticRole.Button, "same", 0, 0);
        Labelled(rig, rig.Page, SemanticRole.Button, "same", 0, 30);
        UiNode tagged = Labelled(rig, rig.Page, SemanticRole.CheckBox, "tagged", 0, 60);
        tagged.Semantics = tagged.Semantics! with { TestId = "music" };
        SemanticTree tree = Tree(rig);
        Assert.Throws<InvalidOperationException>(() => tree.Get(SemanticRole.Button, "same"));
        Assert.Throws<InvalidOperationException>(() => tree.Query(SemanticRole.Button));
        Assert.Throws<InvalidOperationException>(() => tree.Get(SemanticRole.Slider));
        Assert.That(tree.Query(SemanticRole.Slider), Is.Null);
        Assert.That(tree.Get(testId: "music").Node, Is.SameAs(tagged));
        Assert.That(tree.Get(nameContains: "tag").Node, Is.SameAs(tagged));
        Assert.That(tree.All(SemanticRole.Button), Has.Count.EqualTo(2));
    }

    [Test]
    public void Click_ReachesAnAncestorsAcceptHandler_WithoutFocusingTheUnfocusable()
    {
        UiInputRig rig = new UiInputRig();
        UiNode row = rig.Button(rig.Page, "row", 0, 0, 100, 20);
        UiNode label = Labelled(rig, row, SemanticRole.Button, "inner", 0, 0);
        Tree(rig);
        rig.Input.Perform(label, SemanticAction.Click);
        Assert.That(rig.Log, Is.EqualTo(new[] { "row accept" }));
        Assert.That(rig.Input.PrimaryUser.Focused, Is.Null);
    }

    [Test]
    public void Click_FocusesWhatCanTakeIt_AndLeavesAHeldKeysOwnerAlone()
    {
        UiInputRig rig = new UiInputRig();
        rig.Layer.Navigation = true;
        UiNode a = rig.Button(rig.Page, "a", 0, 0);
        UiNode b = rig.Button(rig.Page, "b", 0, 30);
        Tree(rig);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(a));
        rig.Down(KeyCode.Enter);
        rig.Input.Perform(b, SemanticAction.Click);
        Assert.That(rig.Input.PrimaryUser.Focused, Is.SameAs(b));
        rig.Up(KeyCode.Enter);
        Assert.That(rig.Log, Is.EqualTo(new[] { "b accept", "a accept" }), "the held Enter's release still goes to the node that took its press");
    }

    [Test]
    public void Click_NothingTakes_Warns()
    {
        UiInputRig rig = new UiInputRig();
        UiNode mute = Labelled(rig, rig.Page, SemanticRole.Button, "mute", 0, 0);
        Tree(rig);
        Scope.Expect(LogLevel.Warn, record => record.Category == "ui" && record.Message.Contains("nothing took Accept"));
        rig.Input.Perform(mute, SemanticAction.Click);
    }

    [Test]
    public void Focus_IsAssistive_AndStartsEditingAField()
    {
        using UiFieldRig field = new UiFieldRig();
        List<FocusCause> causes = new List<FocusCause>();
        field.Node.Behaviors.Add(new InputSlots { FocusChanging = change => causes.Add(change.Cause) });
        Tree(field.Rig);
        field.Input.Perform(field.Node, SemanticAction.Focus);
        Assert.That(causes, Is.EqualTo(new[] { FocusCause.Assistive }));
        Assert.That(field.User.Editing, Is.SameAs(field.Node));
    }

    [Test]
    public void SetValue_IsTheUsersEdit_ThroughTheFieldsRules()
    {
        using UiFieldRig field = new UiFieldRig();
        field.Field.MaxLength = 5;
        field.Field.Filter = edit => edit.After.Contains('!') ? null : edit.After;
        Tree(field.Rig);
        field.Input.Perform(field.Node, SemanticAction.SetValue, text: "Ada\nLovelace");
        Assert.That(field.User.Editing, Is.SameAs(field.Node), "it edits, as focusing the field from assistive tech would");
        Assert.That(field.Field.Shown, Is.EqualTo("Ada L"), "a single line, cut to the maximum length");
        field.Input.Perform(field.Node, SemanticAction.SetValue, text: "Hi!");
        Assert.That(field.Field.Shown, Is.EqualTo("Ada L"), "the filter refused it");
        field.User.EndEditing(commit: true);
        Assert.That(field.Field.Text.Value, Is.EqualTo("Ada L"));
    }

    [Test]
    public void Names_IncludeANodesOwnText()
    {
        using FontLibrary fonts = new FontLibrary();
        UiInputRig rig = new UiInputRig();
        UiNode go = Text(rig, rig.Page, fonts, "Go", 0, 0);
        go.Semantics = new Semantics { Role = SemanticRole.Button };
        Assert.That(Tree(rig).Get(SemanticRole.Button).Name, Is.EqualTo("Go"));
    }

    [Test]
    public void Tree_SeesAModalOpenedBetweenTwoQueries()
    {
        UiInputRig rig = new UiInputRig();
        Labelled(rig, rig.Page, SemanticRole.Button, "behind", 0, 0);
        Assert.That(Tree(rig).Query(name: "behind"), Is.Not.Null);
        UiNode dialog = Labelled(rig, rig.Page, SemanticRole.Dialog, "dialog", 0, 50);
        dialog.Modal = true;
        rig.Layout();
        Assert.That(rig.Input.SemanticsOf(rig.Surface).Query(name: "behind"), Is.Null);
    }

    [Test]
    public void FocusEdges_SayWhenNextOrPreviousWouldFindNothing()
    {
        UiInputRig hud = new UiInputRig();
        Labelled(hud, hud.Page, SemanticRole.Button, "hud", 0, 0);
        SemanticTree nothing = Tree(hud);
        Assert.That((nothing.FocusFirst, nothing.FocusLast), Is.EqualTo((true, true)), "with nothing to navigate, Tab is the page's");
        UiInputRig rig = new UiInputRig();
        rig.Layer.Navigation = true;
        rig.Button(rig.Page, "a", 0, 0);
        UiNode b = rig.Button(rig.Page, "b", 0, 30);
        rig.Button(rig.Page, "c", 0, 60);
        SemanticTree first = Tree(rig);
        Assert.That((first.FocusFirst, first.FocusLast), Is.EqualTo((true, false)));
        rig.Input.PrimaryUser.Focus(b);
        SemanticTree middle = Tree(rig);
        Assert.That((middle.FocusFirst, middle.FocusLast), Is.EqualTo((false, false)));
        rig.Page.NavEdge = NavEdge.Wrap;
        rig.Tap(KeyCode.Tab);
        SemanticTree wrapping = Tree(rig);
        Assert.That((wrapping.FocusFirst, wrapping.FocusLast), Is.EqualTo((false, false)), "Next wraps");
    }

    [Test]
    public void Semantics_RefusesValuesNoPlatformCouldShow()
    {
        UiInputRig rig = new UiInputRig();
        UiNode node = rig.Box(rig.Page, 0, 0, 10, 10);
        Assert.Throws<ArgumentOutOfRangeException>(() => node.Semantics = new Semantics { Role = SemanticRole.Heading, Level = 0 });
        Assert.Throws<ArgumentOutOfRangeException>(() => node.Semantics = new Semantics { Range = new SemanticRange(1, 5, 0, 1) });
    }

    [Test]
    public void ARequestForANodeThatsGone_IsDroppedQuietly()
    {
        UiInputRig rig = new UiInputRig();
        UiNode gone = rig.Button(rig.Page, "gone", 0, 0);
        Tree(rig);
        rig.Page.Remove(gone);
        rig.Input.Perform(gone, SemanticAction.Click);
        rig.Input.Perform(gone, SemanticAction.SetValue, text: "x");
        Assert.That(rig.Log, Is.Empty);
    }
}
