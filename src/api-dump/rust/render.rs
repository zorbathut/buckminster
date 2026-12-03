//! Item-to-text rendering. The extractor replaces bodies and private parts with sentinel tokens (comments cannot live in an AST); this module unparses with prettyplease and rewrites the sentinels into elision forms.

use quote::quote;
use syn::parse::Parser;

const ELIDED_BODY: &str = "__api_dump_elided_body";
const PRIVATE_FIELDS: &str = "__api_dump_private_fields";

/// The sentinel block an elided fn body is replaced with before unparsing; postprocess turns the rendered form into a bare `;`.
pub fn elided_body() -> syn::Block {
    syn::parse_quote!({ __api_dump_elided_body })
}

/// The sentinel field standing in for a struct's pruned private named fields.
pub fn private_fields_named() -> syn::Field {
    syn::Field::parse_named
        .parse2(quote!(__api_dump_private_fields: ()))
        .expect("the named private-fields sentinel must parse")
}

/// The sentinel field standing in for a tuple struct's pruned private fields.
pub fn private_fields_unnamed() -> syn::Field {
    syn::Field::parse_unnamed
        .parse2(quote!(__api_dump_private_fields))
        .expect("the unnamed private-fields sentinel must parse")
}

/// Renders one item to dump text.
pub fn item(item: syn::Item) -> String {
    let file = syn::File {
        shebang: None,
        attrs: Vec::new(),
        items: vec![item],
    };
    space_documented_members(&postprocess(&prettyplease::unparse(&file)))
}

/// A blank line ahead of each documented member inside a block (an impl's, trait's, struct's or enum's), unless it opens the block, so its doc comment never reads as part of the member above. Top-level items are already blank-separated.
fn space_documented_members(text: &str) -> String {
    let mut out: Vec<&str> = Vec::new();
    for line in text.lines() {
        let trimmed = line.trim_start();
        if trimmed.starts_with("///") && line.len() > trimmed.len() {
            let opens_run = out.last().is_some_and(|previous| {
                let previous = previous.trim();
                !previous.is_empty() && !previous.starts_with("///") && !previous.ends_with('{')
            });
            if opens_run {
                out.push("");
            }
        }
        out.push(line);
    }
    out.join("\n")
}

/// Renders a trait impl as its one-line header; the caller clears its items, and the empty `{}` becomes `;`.
pub fn trait_impl_header(impl_item: syn::ItemImpl) -> String {
    let text = item(syn::Item::Impl(impl_item));
    match text.strip_suffix("{}") {
        Some(head) => format!("{};", head.trim_end()),
        None => text,
    }
}

fn postprocess(text: &str) -> String {
    let mut out: Vec<String> = Vec::new();
    let mut lines = text.lines().peekable();
    while let Some(line) = lines.next() {
        // Elided body, single-line render: `fn foo() { __api_dump_elided_body }` -> `fn foo();`.
        if let Some(head) = line.strip_suffix(&format!("{{ {ELIDED_BODY} }}")) {
            out.push(format!("{};", head.trim_end()));
            continue;
        }
        // Elided body, expanded render: the three lines collapse into `...;`.
        if line.trim() == ELIDED_BODY {
            let prev = out
                .last_mut()
                .expect("an elided-body sentinel line cannot open the render");
            let head = prev
                .strip_suffix('{')
                .expect("the line before an elided-body sentinel must open a block")
                .trim_end()
                .to_string();
            *prev = format!("{head};");
            let close = lines
                .next()
                .expect("an elided-body sentinel line must be followed by its closing brace");
            if close.trim() != "}" {
                panic!(
                    "expected a bare closing brace after the elided-body sentinel, got: {close}"
                );
            }
            continue;
        }
        // Private-fields sentinel, as a named field, tuple field or inline: all become the comment marker.
        if line.contains(PRIVATE_FIELDS) {
            let replaced = line
                .replace(&format!("{PRIVATE_FIELDS}: (),"), "/* private fields */")
                .replace(&format!("{PRIVATE_FIELDS}: ()"), "/* private fields */")
                .replace(&format!("{PRIVATE_FIELDS},"), "/* private fields */")
                .replace(PRIVATE_FIELDS, "/* private fields */");
            out.push(replaced);
            continue;
        }
        out.push(line.to_string());
    }
    let mut result = out.join("\n");
    while result.ends_with('\n') {
        result.pop();
    }
    result
}

#[cfg(test)]
mod tests {
    use super::*;

    fn render_source_item(source: &str) -> String {
        item(syn::parse_str::<syn::Item>(source).expect("test item must parse"))
    }

    #[buckminster_test_support::test]
    fn elided_fn_body_renders_as_a_signature() {
        let mut f: syn::ItemFn =
            syn::parse_str("pub fn add(a: i32, b: i32) -> i32 { a + b }").unwrap();
        f.block = Box::new(elided_body());
        let text = item(syn::Item::Fn(f));
        assert_eq!(text, "pub fn add(a: i32, b: i32) -> i32;");
    }

    #[buckminster_test_support::test]
    fn elided_method_bodies_collapse_inside_an_impl_block() {
        let mut i: syn::ItemImpl = syn::parse_str(
            "impl Foo { pub fn a(&self) { body() } pub fn b(&mut self, x: u32) -> u32 { x } }",
        )
        .unwrap();
        for entry in &mut i.items {
            if let syn::ImplItem::Fn(method) = entry {
                method.block = elided_body();
            }
        }
        let text = item(syn::Item::Impl(i));
        assert_eq!(
            text,
            "impl Foo {\n    pub fn a(&self);\n    pub fn b(&mut self, x: u32) -> u32;\n}"
        );
    }

    #[buckminster_test_support::test]
    fn private_fields_sentinel_renders_as_the_comment_marker() {
        let mut s: syn::ItemStruct = syn::parse_str("pub struct Rid<M> { pub a: u64 }").unwrap();
        if let syn::Fields::Named(named) = &mut s.fields {
            named.named.push(private_fields_named());
        }
        let text = item(syn::Item::Struct(s));
        assert!(text.contains("/* private fields */"), "got: {text}");
        assert!(!text.contains(PRIVATE_FIELDS), "sentinel leaked: {text}");
    }

    #[buckminster_test_support::test]
    fn tuple_private_fields_sentinel_renders_inline() {
        let mut s: syn::ItemStruct = syn::parse_str("pub struct Wrapper(pub u32);").unwrap();
        if let syn::Fields::Unnamed(unnamed) = &mut s.fields {
            unnamed.unnamed.push(private_fields_unnamed());
        }
        let text = item(syn::Item::Struct(s));
        assert!(text.contains("/* private fields */"), "got: {text}");
        assert!(!text.contains(PRIVATE_FIELDS), "sentinel leaked: {text}");
    }

    #[buckminster_test_support::test]
    fn trait_impl_header_is_a_one_liner() {
        let mut i: syn::ItemImpl =
            syn::parse_str("impl<M> Clone for Rid<M> { fn clone(&self) -> Self { *self } }")
                .unwrap();
        i.items.clear();
        assert_eq!(trait_impl_header(i), "impl<M> Clone for Rid<M>;");
    }

    #[buckminster_test_support::test]
    fn documented_members_get_a_blank_line_unless_they_open_the_block() {
        let text = render_source_item(
            "impl Foo {\n    /// A.\n    pub fn a(&self) {}\n    /// B.\n    pub fn b(&self) {}\n    pub fn c(&self) {}\n}",
        );
        assert_eq!(
            text,
            "impl Foo {\n    /// A.\n    pub fn a(&self) {}\n\n    /// B.\n    pub fn b(&self) {}\n    pub fn c(&self) {}\n}"
        );
    }

    #[buckminster_test_support::test]
    fn ordinary_items_render_unchanged() {
        assert_eq!(
            render_source_item("pub const MAX: u32 = 7;"),
            "pub const MAX: u32 = 7;"
        );
        assert_eq!(
            render_source_item("pub enum E { A, B(u32) }"),
            "pub enum E {\n    A,\n    B(u32),\n}"
        );
    }
}
