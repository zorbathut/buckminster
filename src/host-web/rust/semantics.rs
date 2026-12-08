//! The web's half of assistive tech: the engine's semantics updates in the form host.js's accessibility mirror applies (`applySemantics`), with each role already ARIA's, and the mirror's requests read back. ARIA's names live here, matched exhaustively, so a role the vocabulary gains fails the build until the web says what it is.

use buckminster_core::ffi::buckminster_export;
use buckminster_input::semantics::{
    SemanticAction, SemanticNodeDesc, SemanticRole, SemanticToggled, SemanticUpdate,
};

/// The ARIA role a node's element carries; empty for none (a window's container, static text).
fn aria_role(role: SemanticRole) -> &'static str {
    match role {
        SemanticRole::Window => "",
        SemanticRole::Group => "group",
        SemanticRole::Label => "",
        SemanticRole::Button => "button",
        SemanticRole::CheckBox => "checkbox",
        SemanticRole::Switch => "switch",
        SemanticRole::RadioButton => "radio",
        SemanticRole::RadioGroup => "radiogroup",
        SemanticRole::Slider => "slider",
        // ARIA has no scroll view; a group keeps what it holds together.
        SemanticRole::ScrollView => "group",
        SemanticRole::List => "list",
        SemanticRole::ListItem => "listitem",
        SemanticRole::TabList => "tablist",
        SemanticRole::Tab => "tab",
        SemanticRole::TabPanel => "tabpanel",
        SemanticRole::Dialog => "dialog",
        SemanticRole::Menu => "menu",
        SemanticRole::MenuItem => "menuitem",
        SemanticRole::TextInput => "textbox",
        SemanticRole::MultilineTextInput => "textbox",
        SemanticRole::Image => "img",
        SemanticRole::Heading => "heading",
        SemanticRole::ProgressIndicator => "progressbar",
        SemanticRole::Tooltip => "tooltip",
        SemanticRole::Status => "status",
        SemanticRole::Alert => "alert",
    }
}

/// An action's name between engine and page.
pub fn action_name(action: SemanticAction) -> &'static str {
    match action {
        SemanticAction::Focus => "focus",
        SemanticAction::Click => "click",
        SemanticAction::ScrollIntoView => "scroll-into-view",
        SemanticAction::SetValue => "set-value",
        SemanticAction::Increment => "increment",
        SemanticAction::Decrement => "decrement",
        SemanticAction::Expand => "expand",
        SemanticAction::Collapse => "collapse",
    }
}

/// The action a page names, or None for a name the engine doesn't have.
pub fn action_named(name: &str) -> Option<SemanticAction> {
    [
        SemanticAction::Focus,
        SemanticAction::Click,
        SemanticAction::ScrollIntoView,
        SemanticAction::SetValue,
        SemanticAction::Increment,
        SemanticAction::Decrement,
        SemanticAction::Expand,
        SemanticAction::Collapse,
    ]
    .into_iter()
    .find(|action| action_name(*action) == name)
}

/// encodeURIComponent's encoding: everything but its unreserved characters as %XX of the UTF-8 bytes, which decodeURIComponent reverses.
fn percent_encode(text: &str, out: &mut String) {
    for byte in text.bytes() {
        if byte.is_ascii_alphanumeric() || b"-_.!~*'()".contains(&byte) {
            out.push(byte as char);
        } else {
            out.push_str(&format!("%{byte:02X}"));
        }
    }
}

fn flag(value: bool) -> &'static str {
    if value { "1" } else { "0" }
}

/// An update as host.js `applySemantics` reads it: a line per record, fields split by tabs. First `update`, then the root's id, the focus's id, and whether the focus is first and last in its scope (`0`/`1`); then a `node` record per node: id, ARIA role, multiline, label, description, value, test id (strings percent-encoded), whether it has a range then its value, min, max and step, toggled (empty, `false`, `true` or `mixed`), expanded (empty, `0` or `1`), selected, disabled, level, its actions' names (comma-separated), whether it clips its children, its x, y, width and height (from its parent's top-left, in the window's device pixels), and its children's ids (comma-separated). A text field's selection isn't sent: the textarea holds the edited field's. Ids are decimal, since they're 64 bits.
pub fn encode(update: &SemanticUpdate<'_>) -> String {
    let mut out = format!(
        "update\t{}\t{}\t{}\t{}",
        update.root,
        update.focus,
        flag(update.focus_first),
        flag(update.focus_last)
    );
    for node in update.nodes.iter() {
        out.push('\n');
        encode_node(&node, &mut out);
    }
    out
}

fn encode_node(node: &SemanticNodeDesc<'_>, out: &mut String) {
    let multiline = node.role == SemanticRole::MultilineTextInput;
    out.push_str(&format!(
        "node\t{}\t{}\t{}\t",
        node.id,
        aria_role(node.role),
        flag(multiline)
    ));
    for text in [node.label, node.description, node.value, node.test_id] {
        percent_encode(text, out);
        out.push('\t');
    }
    match node.range {
        Some(range) => out.push_str(&format!(
            "1\t{}\t{}\t{}\t{}\t",
            range.value, range.min, range.max, range.step
        )),
        None => out.push_str("0\t0\t0\t0\t0\t"),
    }
    out.push_str(match node.toggled {
        None => "",
        Some(SemanticToggled::False) => "false",
        Some(SemanticToggled::True) => "true",
        Some(SemanticToggled::Mixed) => "mixed",
    });
    out.push('\t');
    out.push_str(match node.expanded {
        None => "",
        Some(expanded) => flag(expanded),
    });
    let actions: Vec<&str> = node.actions.iter().map(action_name).collect();
    out.push_str(&format!(
        "\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t",
        flag(node.selected),
        flag(node.disabled),
        node.level,
        actions.join(","),
        flag(node.clips_children),
        node.x,
        node.y,
        node.width,
        node.height
    ));
    let children: Vec<String> = node.children.iter().map(|id| id.to_string()).collect();
    out.push_str(&children.join(","));
}

/// Writes `update` as the page's mirror reads it (`encode`) into `out`, returning its full length in bytes; when that's more than `out` holds, nothing is written, and the caller asks again with room.
#[buckminster_export]
fn web_semantics_encode(update: SemanticUpdate<'_>, out: &mut [u8]) -> usize {
    let encoded = encode(&update);
    if encoded.len() <= out.len() {
        out[..encoded.len()].copy_from_slice(encoded.as_bytes());
    }
    encoded.len()
}

#[cfg(test)]
mod tests {
    use super::*;
    use buckminster_core::ffi::desc::DescList;

    #[buckminster_test_support::test]
    fn a_node_encodes_its_role_as_aria_and_its_text_percent_encoded() {
        let children = [7];
        let actions = [SemanticAction::Focus, SemanticAction::Click];
        let nodes = [SemanticNodeDesc {
            id: 3,
            role: SemanticRole::CheckBox,
            label: "Music\tvolume 100%",
            description: "",
            value: "",
            range: None,
            toggled: Some(SemanticToggled::Mixed),
            expanded: None,
            selected: false,
            disabled: true,
            level: 0,
            test_id: "music",
            actions: DescList::slice(&actions),
            clips_children: false,
            x: 1.5,
            y: 2.0,
            width: 30.0,
            height: 10.0,
            selection: None,
            children: DescList::slice(&children),
        }];
        let update = SemanticUpdate {
            nodes: DescList::slice(&nodes),
            root: 1,
            focus: 3,
            focus_first: true,
            focus_last: false,
        };
        assert_eq!(
            encode(&update),
            "update\t1\t3\t1\t0\nnode\t3\tcheckbox\t0\tMusic%09volume%20100%25\t\t\tmusic\t0\t0\t0\t0\t0\tmixed\t\t0\t1\t0\tfocus,click\t0\t1.5\t2\t30\t10\t7"
        );
    }

    #[buckminster_test_support::test]
    fn action_names_round_trip() {
        for action in [
            SemanticAction::Focus,
            SemanticAction::Click,
            SemanticAction::ScrollIntoView,
            SemanticAction::SetValue,
            SemanticAction::Increment,
            SemanticAction::Decrement,
            SemanticAction::Expand,
            SemanticAction::Collapse,
        ] {
            assert_eq!(action_named(action_name(action)), Some(action));
        }
        assert_eq!(action_named("blur"), None);
    }
}
