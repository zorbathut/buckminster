use std::marker::PhantomData;

use accesskit::Role;
use accesskit_consumer::{NodeRef, Tree, TreeChangeHandler};
use buckminster_core::ffi::desc::DescList;
use buckminster_input::semantics::{
    SemanticNodeDesc, SemanticRole, SemanticSelectionDesc, SemanticUpdate,
};

use accesskit::ActivationHandler;

use super::{Handler, Requests, character_index, grapheme_lengths, run_lengths, tree_update};

fn node<'a>(
    id: u64,
    role: SemanticRole,
    label: &'a str,
    children: &'a [u64],
) -> SemanticNodeDesc<'a> {
    SemanticNodeDesc {
        id,
        role,
        label,
        description: "",
        value: "",
        range: None,
        toggled: None,
        expanded: None,
        selected: false,
        disabled: false,
        level: 0,
        test_id: "",
        actions: DescList::empty(),
        clips_children: false,
        x: 0.0,
        y: 0.0,
        width: 100.0,
        height: 20.0,
        selection: None,
        children: DescList::slice(children),
    }
}

fn update<'a>(nodes: &'a [SemanticNodeDesc<'a>], focus: u64) -> SemanticUpdate<'a> {
    SemanticUpdate {
        nodes: DescList::slice(nodes),
        root: 1,
        focus,
        focus_first: false,
        focus_last: false,
    }
}

struct Ignore;

impl TreeChangeHandler for Ignore {
    fn node_added(&mut self, _node: &NodeRef) {}
    fn node_updated(&mut self, _old: &NodeRef, _new: &NodeRef) {}
    fn focus_moved(&mut self, _old: Option<&NodeRef>, _new: Option<&NodeRef>) {}
    fn node_removed(&mut self, _node: &NodeRef) {}
}

#[buckminster_test_support::test]
fn a_full_tree_then_a_removal_apply_as_accesskit_takes_them() {
    let mut group = node(2, SemanticRole::Group, "options", &[3, 4]);
    group.x = 5.0;
    group.y = 5.0;
    let mut ok = node(3, SemanticRole::Button, "OK", &[]);
    ok.x = 10.0;
    ok.y = 20.0;
    let cancel = node(4, SemanticRole::Button, "Cancel", &[]);
    let full = [node(1, SemanticRole::Window, "", &[2]), group, ok, cancel];
    let mut tree = Tree::new(tree_update(&update(&full, 3)), true);
    let focus = tree.state().focus().expect("focus");
    assert_eq!(focus.role(), Role::Button);
    assert_eq!(focus.label().as_deref(), Some("OK"));
    let bounds = focus.bounding_box().expect("bounds");
    assert_eq!(
        (bounds.x0, bounds.y0),
        (15.0, 25.0),
        "offsets compose down the tree"
    );

    let removal = [node(2, SemanticRole::Group, "options", &[3])];
    tree.update_and_process_changes(tree_update(&update(&removal, 3)), &mut Ignore);
    assert_eq!(tree.state().root().children().count(), 1);
    let group = tree.state().root().children().next().expect("group");
    assert_eq!(group.children().count(), 1);
}

#[buckminster_test_support::test]
fn a_text_fields_run_counts_graphemes_and_its_selection_lands_on_them() {
    // "a", "e" with a combining accent, then a character outside the BMP (two UTF-16 units).
    let text = "ae\u{301}\u{1F600}";
    let lengths = run_lengths(text);
    assert_eq!(lengths, vec![1, 3, 4]);
    assert_eq!(character_index(text, &lengths, 0), 0);
    assert_eq!(character_index(text, &lengths, 1), 1);
    assert_eq!(character_index(text, &lengths, 3), 2);
    assert_eq!(character_index(text, &lengths, 5), 3);
    let long = "e".to_string() + &"\u{301}".repeat(200);
    assert_eq!(
        run_lengths(&long)
            .iter()
            .map(|length| usize::from(*length))
            .sum::<usize>(),
        long.len(),
        "a cluster too long for a byte is split, losing nothing"
    );
}

#[buckminster_test_support::test]
fn a_field_with_a_caret_reads_as_text_empty_or_not() {
    for value in ["", "hello"] {
        let mut field = node(2, SemanticRole::TextInput, "Name", &[]);
        field.value = value;
        let caret = value.len() as u32;
        field.selection = Some(SemanticSelectionDesc {
            anchor: caret,
            focus: caret,
            lifetime: PhantomData,
        });
        let nodes = [node(1, SemanticRole::Window, "", &[2]), field];
        let tree = Tree::new(tree_update(&update(&nodes, 2)), true);
        let focus = tree.state().focus().expect("focus");
        assert_eq!(focus.value().as_deref(), Some(value));
        assert!(focus.has_text_selection());
        // AccessKit's issues #837 and #864: line indices over an empty run once looped forever.
        let range = focus.document_range();
        assert_eq!(range.start().to_line_index(), 0);
        assert_eq!(
            focus.text_selection_focus().expect("caret").to_line_index(),
            0
        );
    }
}

#[buckminster_test_support::test]
fn an_adapter_asking_for_the_tree_gets_it_whole_as_the_pushes_left_it() {
    let tree = super::Tree::default();
    let mut handler = Handler::new(
        winit::window::WindowId::dummy(),
        &Requests::default(),
        &tree,
    );
    assert!(
        handler.request_initial_tree().is_none(),
        "nothing pushed yet"
    );
    let full = [
        node(1, SemanticRole::Window, "", &[2]),
        node(2, SemanticRole::Group, "options", &[3, 4]),
        node(3, SemanticRole::Button, "OK", &[]),
        node(4, SemanticRole::Button, "Cancel", &[]),
    ];
    tree.apply(&tree_update(&update(&full, 3)));
    // Cancel leaves, and a Group keeping OK moves under the window.
    let moved = [
        node(1, SemanticRole::Window, "", &[2, 3]),
        node(2, SemanticRole::Group, "options", &[]),
    ];
    tree.apply(&tree_update(&update(&moved, 3)));
    let initial = handler.request_initial_tree().expect("the tree");
    let mut ids: Vec<u64> = initial.nodes.iter().map(|(id, _)| id.0).collect();
    ids.sort_unstable();
    assert_eq!(
        ids,
        vec![1, 2, 3],
        "the removed node left, the moved one stayed"
    );
    assert_eq!(initial.focus.0, 3);
    let consumer = Tree::new(initial, true);
    assert_eq!(consumer.state().root().children().count(), 2);
}

#[buckminster_test_support::test]
fn grapheme_lengths_count_a_cluster_whole() {
    assert_eq!(grapheme_lengths(""), Vec::<usize>::new());
    // An accented letter built from two code points, then a flag of two regional indicators.
    assert_eq!(grapheme_lengths("ae\u{301}🇫🇷"), vec![1, 3, 8]);
    // A thumbs-up with a skin tone: two code points, one character.
    assert_eq!(grapheme_lengths("👍🏽"), vec![8]);
}

#[buckminster_test_support::test]
fn a_selection_off_the_values_boundaries_is_reported_and_clamped() {
    // Inside the surrogate pair of a character outside the BMP: the engine never sends one, so it's a bug to report.
    let text = "a\u{1F600}";
    let lengths = run_lengths(text);
    log.expect(log::Level::Error, |record| {
        record.message.contains("isn't on its value's boundaries")
    });
    assert_eq!(character_index(text, &lengths, 2), lengths.len());
}
