//! The semantics vocabulary: what a UI node is to assistive tech (its role, its state, what can be done to it), and the per-window update a UI hands its platform. The engine's own, shaped after AccessKit and named after ARIA; desktop translates it to AccessKit and the web to ARIA, each exhaustively.

use buckminster_core::ffi::buckminster_descriptor;
use buckminster_core::ffi::buckminster_enum;
use buckminster_core::ffi::desc::DescList;

/// What a node is to assistive tech. The names are ARIA's; see each platform's mapping for what a screen reader is told.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum SemanticRole {
    /// A window's root.
    Window = 0,
    /// A group of related nodes with no more specific role.
    Group = 1,
    /// Static text; its text is the value, not the name.
    Label = 2,
    Button = 3,
    CheckBox = 4,
    /// An on/off control.
    Switch = 5,
    RadioButton = 6,
    /// The group a set of radio buttons belongs to.
    RadioGroup = 7,
    Slider = 8,
    /// A scrolled viewport.
    ScrollView = 9,
    List = 10,
    ListItem = 11,
    TabList = 12,
    Tab = 13,
    TabPanel = 14,
    /// A window-like region, modal or not.
    Dialog = 15,
    Menu = 16,
    MenuItem = 17,
    /// A single-line text field.
    TextInput = 18,
    /// A multi-line text field.
    MultilineTextInput = 19,
    Image = 20,
    /// A heading, with its level.
    Heading = 21,
    ProgressIndicator = 22,
    Tooltip = 23,
    /// Advisory status text, read when it changes but without interrupting.
    Status = 24,
    /// Important text, read at once when it appears.
    Alert = 25,
}

/// Something assistive tech can ask a node to do.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum SemanticAction {
    /// Move the keyboard focus to the node.
    Focus = 0,
    /// Activate the node, as a press or Accept would.
    Click = 1,
    /// Scroll the node's enclosing scroll views until it shows.
    ScrollIntoView = 2,
    /// Replace the node's value: text for a text field, a number for a range.
    SetValue = 3,
    Increment = 4,
    Decrement = 5,
    Expand = 6,
    Collapse = 7,
}

/// A checkable node's state.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum SemanticToggled {
    False = 0,
    True = 1,
    /// Partly checked, as a parent check box over a mixed set is.
    Mixed = 2,
}

/// A range's current value and bounds.
#[buckminster_descriptor]
#[derive(Clone, Copy)]
pub struct SemanticRangeDesc<'a> {
    pub value: f64,
    pub min: f64,
    pub max: f64,
    /// The amount Increment and Decrement move by; 0 for none.
    pub step: f64,
    pub lifetime: std::marker::PhantomData<&'a ()>,
}

/// A text field's selection, in UTF-16 code units of its value; a caret when anchor and focus are equal.
#[buckminster_descriptor]
#[derive(Clone, Copy)]
pub struct SemanticSelectionDesc<'a> {
    pub anchor: u32,
    pub focus: u32,
    pub lifetime: std::marker::PhantomData<&'a ()>,
}

/// One node, whole: an update replaces a listed node entirely. Strings are empty when absent.
#[buckminster_descriptor]
#[derive(Clone, Copy)]
pub struct SemanticNodeDesc<'a> {
    /// Unique within the window's tree, and never reused by it.
    pub id: u64,
    pub role: SemanticRole,
    /// The accessible name.
    pub label: &'a str,
    pub description: &'a str,
    /// The text of a Label or a text field, or a range's value as text.
    pub value: &'a str,
    pub range: Option<SemanticRangeDesc<'a>>,
    pub toggled: Option<SemanticToggled>,
    pub expanded: Option<bool>,
    pub selected: bool,
    pub disabled: bool,
    /// A heading's level, from 1; 0 for none.
    pub level: u32,
    /// An author's identifier for tests and automation, unique among its siblings.
    pub test_id: &'a str,
    pub actions: DescList<'a, SemanticAction>,
    /// The node clips its descendants to its bounds.
    pub clips_children: bool,
    /// The node's top-left relative to its semantic parent's, and its size, in physical pixels.
    pub x: f32,
    pub y: f32,
    pub width: f32,
    pub height: f32,
    pub selection: Option<SemanticSelectionDesc<'a>>,
    /// The children, in reading and navigation order.
    pub children: DescList<'a, u64>,
}

/// A change to a window's semantics tree, in AccessKit's shape: each listed node replaces its old self whole, a node is removed by listing its parent without it (never by listing it or its descendants), and the focus comes with every update. The first update after activation lists the whole tree.
#[buckminster_descriptor]
#[derive(Clone, Copy)]
pub struct SemanticUpdate<'a> {
    pub nodes: DescList<'a, SemanticNodeDesc<'a>>,
    /// The tree's root, a Window node.
    pub root: u64,
    /// The node with the keyboard focus, or the root.
    pub focus: u64,
    /// The focus is on the first, or last, focusable node of the topmost navigation scope, so Previous, or Next, would leave it; the web lets Tab leave the canvas then.
    pub focus_first: bool,
    pub focus_last: bool,
}
