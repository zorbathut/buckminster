//! The desktop's assistive-tech bridge: AccessKit, fed the engine's semantics updates translated here, its requests queued for the pump to report. AccessKit calls its handlers on threads of its own (always another on Unix, the main thread on macOS, either on Windows), so they only queue, or read the window's tree; nothing here calls into C#.

use std::collections::{HashMap, HashSet};
use std::sync::Arc;

use buckminster_core::lock::{Mutex, MutexGuard};
use buckminster_core::lock_class;

use accesskit::{
    Action, ActionData, ActionHandler, ActionRequest, ActivationHandler, Affine,
    DeactivationHandler, Node, NodeId, Rect, Role, TextPosition, TextSelection, Toggled, TreeId,
    TreeInfo, TreeUpdate,
};
use buckminster_general::unicode::byte_index;
use buckminster_input::semantics::{
    SemanticAction, SemanticNodeDesc, SemanticRole, SemanticToggled, SemanticUpdate,
};
use winit::window::WindowId;

/// A text field's run gets its field's id with this bit set: the engine's ids are minted from 1 upward and never reach it.
const RUN_BIT: u64 = 1 << 63;

// Taken from AccessKit's threads and the platform thread, never under another engine lock.
lock_class! { LOCK_ACCESSKIT_REQUESTS }
lock_class! { LOCK_ACCESSKIT_TREE }

// Nothing panics while holding these locks, so a poisoned one still holds whole data.
#[track_caller]
fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex
        .lock()
        .unwrap_or_else(|poisoned| poisoned.into_inner())
}

/// What assistive tech asked of a window's nodes, from AccessKit's threads, for the pump to report.
#[derive(Clone)]
pub struct Requests(Arc<Mutex<Vec<(WindowId, ActionRequest)>>>);

impl Default for Requests {
    fn default() -> Requests {
        Requests(Arc::new(Mutex::new(&LOCK_ACCESSKIT_REQUESTS, Vec::new())))
    }
}

impl Requests {
    pub fn take(&self) -> Vec<(WindowId, ActionRequest)> {
        std::mem::take(&mut *lock(&self.0))
    }
}

/// A window's whole tree as AccessKit last took it, kept so an adapter asking for the tree (when assistive tech first reads the window, or starts over) gets it at once, from whatever thread it asks on.
#[derive(Clone)]
pub struct Tree(Arc<Mutex<TreeState>>);

impl Default for Tree {
    fn default() -> Tree {
        Tree(Arc::new(Mutex::new(
            &LOCK_ACCESSKIT_TREE,
            TreeState::default(),
        )))
    }
}

#[derive(Default)]
struct TreeState {
    nodes: HashMap<NodeId, Node>,
    root: Option<NodeId>,
    focus: Option<NodeId>,
}

impl Tree {
    /// Takes in an update as AccessKit does: listed nodes replace their old selves, and a child no listed node keeps leaves with everything beneath it.
    pub fn apply(&self, update: &TreeUpdate) {
        let mut state = lock(&self.0);
        let kept: HashSet<NodeId> = update
            .nodes
            .iter()
            .flat_map(|(_, node)| node.children().iter().copied())
            .collect();
        let mut gone: Vec<NodeId> = Vec::new();
        for (id, _) in &update.nodes {
            if let Some(old) = state.nodes.get(id) {
                gone.extend(old.children().iter().filter(|child| !kept.contains(child)));
            }
        }
        while let Some(id) = gone.pop() {
            if let Some(node) = state.nodes.remove(&id) {
                gone.extend(node.children().iter().filter(|child| !kept.contains(child)));
            }
        }
        for (id, node) in &update.nodes {
            state.nodes.insert(*id, node.clone());
        }
        if let Some(info) = &update.tree {
            state.root = Some(info.root);
        }
        state.focus = Some(update.focus);
    }

    /// The whole tree, or None before the engine pushed any.
    fn full(&self) -> Option<TreeUpdate> {
        let state = lock(&self.0);
        let root = state.root?;
        Some(TreeUpdate {
            nodes: state
                .nodes
                .iter()
                .map(|(id, node)| (*id, node.clone()))
                .collect(),
            tree: Some(tree_info(root)),
            tree_id: TreeId::ROOT,
            focus: state.focus.unwrap_or(root),
        })
    }
}

/// One window's handlers.
pub struct Handler {
    window: WindowId,
    requests: Requests,
    tree: Tree,
}

impl Handler {
    pub fn new(window: WindowId, requests: &Requests, tree: &Tree) -> Handler {
        Handler {
            window,
            requests: requests.clone(),
            tree: tree.clone(),
        }
    }
}

impl ActivationHandler for Handler {
    // None only before the engine's first push, which then lists the whole tree, as AccessKit asks of the update after a None.
    fn request_initial_tree(&mut self) -> Option<TreeUpdate> {
        self.tree.full()
    }
}

impl ActionHandler for Handler {
    fn do_action(&mut self, request: ActionRequest) {
        lock(&self.requests.0).push((self.window, request));
    }
}

impl DeactivationHandler for Handler {
    // The tree is kept for the next activation: it's the engine's, and current.
    fn deactivate_accessibility(&mut self) {}
}

fn tree_info(root: NodeId) -> TreeInfo {
    TreeInfo {
        root,
        toolkit_name: Some("Buckminster".to_string()),
        toolkit_version: Some(env!("CARGO_PKG_VERSION").to_string()),
    }
}

fn role(role: SemanticRole) -> Role {
    match role {
        SemanticRole::Window => Role::Window,
        SemanticRole::Group => Role::Group,
        SemanticRole::Label => Role::Label,
        SemanticRole::Button => Role::Button,
        SemanticRole::CheckBox => Role::CheckBox,
        SemanticRole::Switch => Role::Switch,
        SemanticRole::RadioButton => Role::RadioButton,
        SemanticRole::RadioGroup => Role::RadioGroup,
        SemanticRole::Slider => Role::Slider,
        SemanticRole::ScrollView => Role::ScrollView,
        SemanticRole::List => Role::List,
        SemanticRole::ListItem => Role::ListItem,
        SemanticRole::TabList => Role::TabList,
        SemanticRole::Tab => Role::Tab,
        SemanticRole::TabPanel => Role::TabPanel,
        SemanticRole::Dialog => Role::Dialog,
        SemanticRole::Menu => Role::Menu,
        SemanticRole::MenuItem => Role::MenuItem,
        SemanticRole::TextInput => Role::TextInput,
        SemanticRole::MultilineTextInput => Role::MultilineTextInput,
        SemanticRole::Image => Role::Image,
        SemanticRole::Heading => Role::Heading,
        SemanticRole::ProgressIndicator => Role::ProgressIndicator,
        SemanticRole::Tooltip => Role::Tooltip,
        SemanticRole::Status => Role::Status,
        SemanticRole::Alert => Role::Alert,
    }
}

fn action(action: SemanticAction) -> Action {
    match action {
        SemanticAction::Focus => Action::Focus,
        SemanticAction::Click => Action::Click,
        SemanticAction::ScrollIntoView => Action::ScrollIntoView,
        SemanticAction::SetValue => Action::SetValue,
        SemanticAction::Increment => Action::Increment,
        SemanticAction::Decrement => Action::Decrement,
        SemanticAction::Expand => Action::Expand,
        SemanticAction::Collapse => Action::Collapse,
    }
}

/// An engine update as AccessKit takes it. Every update says what the tree is, which AccessKit allows, so whichever reaches a fresh adapter first is complete.
pub fn tree_update(update: &SemanticUpdate<'_>) -> TreeUpdate {
    let mut nodes = Vec::with_capacity(update.nodes.len());
    for desc in update.nodes.iter() {
        translate(&desc, &mut nodes);
    }
    TreeUpdate {
        nodes,
        tree: Some(tree_info(NodeId(update.root))),
        tree_id: TreeId::ROOT,
        focus: NodeId(update.focus),
    }
}

fn translate(desc: &SemanticNodeDesc<'_>, nodes: &mut Vec<(NodeId, Node)>) {
    let mut node = Node::new(role(desc.role));
    if !desc.label.is_empty() {
        node.set_label(desc.label);
    }
    if !desc.description.is_empty() {
        node.set_description(desc.description);
    }
    if !desc.value.is_empty() {
        node.set_value(desc.value);
    }
    if !desc.test_id.is_empty() {
        node.set_author_id(desc.test_id);
    }
    if let Some(range) = desc.range {
        node.set_numeric_value(range.value);
        node.set_min_numeric_value(range.min);
        node.set_max_numeric_value(range.max);
        if range.step > 0.0 {
            node.set_numeric_value_step(range.step);
        }
    }
    if let Some(toggled) = desc.toggled {
        node.set_toggled(match toggled {
            SemanticToggled::False => Toggled::False,
            SemanticToggled::True => Toggled::True,
            SemanticToggled::Mixed => Toggled::Mixed,
        });
    }
    if let Some(expanded) = desc.expanded {
        node.set_expanded(expanded);
    }
    if desc.selected {
        node.set_selected(true);
    }
    if desc.disabled {
        node.set_disabled();
    }
    if desc.level > 0 {
        node.set_level(desc.level as usize);
    }
    if desc.clips_children {
        node.set_clips_children();
    }
    for each in desc.actions.iter() {
        node.add_action(action(each));
    }
    // Offsets are from the parent, so the transform carries them to the node and everything beneath it.
    if desc.x != 0.0 || desc.y != 0.0 {
        node.set_transform(Affine::translate((f64::from(desc.x), f64::from(desc.y))));
    }
    let bounds = Rect::new(0.0, 0.0, f64::from(desc.width), f64::from(desc.height));
    node.set_bounds(bounds);
    let mut children: Vec<NodeId> = desc.children.iter().map(NodeId).collect();
    if matches!(
        desc.role,
        SemanticRole::TextInput | SemanticRole::MultilineTextInput
    ) {
        let run_id = NodeId(desc.id | RUN_BIT);
        let lengths = run_lengths(desc.value);
        if let Some(selection) = desc.selection {
            node.set_text_selection(TextSelection {
                anchor: TextPosition {
                    node: run_id,
                    character_index: character_index(desc.value, &lengths, selection.anchor),
                },
                focus: TextPosition {
                    node: run_id,
                    character_index: character_index(desc.value, &lengths, selection.focus),
                },
            });
        }
        let mut run = Node::new(Role::TextRun);
        run.set_value(desc.value);
        run.set_bounds(bounds);
        run.set_character_lengths(lengths);
        children.push(run_id);
        nodes.push((run_id, run));
    }
    node.set_children(children);
    nodes.push((NodeId(desc.id), node));
}

/// The UTF-8 byte length of each grapheme cluster (user-perceived character) of `text`, in order: what assistive tech steps a caret by. Empty text has none.
fn grapheme_lengths(text: &str) -> Vec<usize> {
    let breaks: Vec<usize> = icu_segmenter::GraphemeClusterSegmenter::new()
        .segment_str(text)
        .collect();
    breaks.windows(2).map(|pair| pair[1] - pair[0]).collect()
}

/// A run's characters as AccessKit counts them, grapheme clusters, in UTF-8 bytes; one longer than a byte can count is split at character boundaries.
fn run_lengths(text: &str) -> Vec<u8> {
    let mut lengths = Vec::new();
    let mut at = 0;
    for cluster in grapheme_lengths(text) {
        let end = at + cluster;
        while end - at > usize::from(u8::MAX) {
            let mut cut = at + usize::from(u8::MAX);
            while !text.is_char_boundary(cut) {
                cut -= 1;
            }
            lengths.push((cut - at) as u8);
            at = cut;
        }
        lengths.push((end - at) as u8);
        at = end;
    }
    lengths
}

/// A UTF-16 index of the field's value as a character of its run: the character it starts, or the one it falls inside.
fn character_index(text: &str, lengths: &[u8], utf16: u32) -> usize {
    // The engine's selection always lies on the value's boundaries, so an index that doesn't is a bug: reported, and clamped to the end so the tree still builds.
    let byte = byte_index(text, utf16).unwrap_or_else(|error| {
        log::error!("a text field's selection isn't on its value's boundaries: {error}");
        text.len()
    });
    let mut at = 0;
    for (index, length) in lengths.iter().enumerate() {
        if at + usize::from(*length) > byte {
            return index;
        }
        at += usize::from(*length);
    }
    lengths.len()
}

/// An AccessKit request as the engine's: the node it names, what it asks, and a SetValue's number or text. None for what the engine doesn't do, which AccessKit says to ignore.
pub fn semantic_action(request: &ActionRequest) -> Option<(u64, SemanticAction, f64, String)> {
    let semantic = match request.action {
        Action::Focus => SemanticAction::Focus,
        Action::Click => SemanticAction::Click,
        Action::ScrollIntoView => SemanticAction::ScrollIntoView,
        Action::SetValue => SemanticAction::SetValue,
        Action::Increment => SemanticAction::Increment,
        Action::Decrement => SemanticAction::Decrement,
        Action::Expand => SemanticAction::Expand,
        Action::Collapse => SemanticAction::Collapse,
        _ => return None,
    };
    let (number, text) = match &request.data {
        Some(ActionData::Value(text)) => (0.0, text.to_string()),
        Some(ActionData::NumericValue(number)) => (*number, String::new()),
        _ => (0.0, String::new()),
    };
    // A request on a field's run is the field's.
    Some((request.target_node.0 & !RUN_BIT, semantic, number, text))
}

#[cfg(test)]
mod tests;
