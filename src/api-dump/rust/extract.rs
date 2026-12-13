//! Source-level extraction of a crate's reachable public API. Follows the module tree from lib.rs and keeps an item iff it is unrestricted `pub` through an all-`pub` module chain. Impl blocks are collected from every module (coherence makes them API wherever they live) and attached to the type they implement. Anything outside the handled vocabulary is a loud error, never a silent omission.

use std::collections::{BTreeMap, BTreeSet, HashMap};
use std::path::{Path, PathBuf};

use crate::render;

/// Source access seam, so tests can feed in-memory trees.
pub trait SourceLoader {
    fn load(&self, path: &Path) -> Result<String, String>;
}

pub struct LoaderFs;

impl SourceLoader for LoaderFs {
    fn load(&self, path: &Path) -> Result<String, String> {
        std::fs::read_to_string(path)
            .map_err(|error| format!("failed to read {}: {error}", path.display()))
    }
}

/// In-memory tree for tests.
#[cfg(test)]
pub struct LoaderMap(pub HashMap<PathBuf, String>);

#[cfg(test)]
impl SourceLoader for LoaderMap {
    fn load(&self, path: &Path) -> Result<String, String> {
        self.0
            .get(path)
            .cloned()
            .ok_or_else(|| format!("no such file in the test tree: {}", path.display()))
    }
}

#[derive(serde::Serialize, Debug)]
pub struct DumpedCrate {
    #[serde(rename = "crate")]
    pub crate_name: String,
    pub modules: Vec<DumpedModule>,
}

#[derive(serde::Serialize, Debug)]
pub struct DumpedModule {
    pub path: String,
    pub doc: Option<String>,
    pub items: Vec<String>,
}

// Module-level invocations of these only declare private plumbing, so they get no elision marker. Any other module-scope macro may generate public items and is marked.
const PRIVATE_ITEM_MACROS: &[&str] = &["thread_local", "inventory::collect", "inventory::submit"];

struct ModuleAcc {
    doc: Option<String>,
    entries: Vec<String>,
}

struct TypeSite {
    module: String,
    // Some(index into that module's entries) when the type itself is dumped; None for local types that are not API.
    entry_index: Option<usize>,
}

struct Walker<'a> {
    loader: &'a dyn SourceLoader,
    // Positive fence for `pub use`: a re-export may only lead with a declared dependency (or std/core/alloc), because an intra-crate re-export would hide the item's signature behind a use line.
    dependencies: &'a BTreeSet<String>,
    modules: BTreeMap<String, ModuleAcc>,
    types: HashMap<String, Vec<TypeSite>>,
    impls: Vec<(String, syn::ItemImpl)>,
}

pub fn extract_crate(
    loader: &dyn SourceLoader,
    crate_name: &str,
    root_file: &Path,
    dependencies: &BTreeSet<String>,
) -> Result<DumpedCrate, String> {
    let source = loader.load(root_file)?;
    let file = syn::parse_file(&source)
        .map_err(|error| format!("failed to parse {}: {error}", root_file.display()))?;
    let mut walker = Walker {
        loader,
        dependencies,
        modules: BTreeMap::new(),
        types: HashMap::new(),
        impls: Vec::new(),
    };
    let root_dir = root_file
        .parent()
        .expect("a crate root file always has a parent directory")
        .to_path_buf();
    walker.walk_module(
        &root_dir,
        "crate",
        true,
        file.items,
        first_doc_line(&file.attrs, true),
    )?;
    let attachments = walker.attach_impls()?;
    let modules = walker
        .modules
        .into_iter()
        .map(|(path, acc)| {
            let mut items = Vec::new();
            for (index, entry) in acc.entries.into_iter().enumerate() {
                items.push(entry);
                if let Some(extra) = attachments.get(&(path.clone(), index)) {
                    items.extend(extra.iter().cloned());
                }
            }
            DumpedModule {
                path,
                doc: acc.doc,
                items,
            }
        })
        .collect();
    Ok(DumpedCrate {
        crate_name: crate_name.to_string(),
        modules,
    })
}

impl Walker<'_> {
    fn walk_module(
        &mut self,
        dir: &Path,
        mod_path: &str,
        reachable: bool,
        items: Vec<syn::Item>,
        inner_doc: Option<String>,
    ) -> Result<(), String> {
        if reachable {
            self.modules.insert(
                mod_path.to_string(),
                ModuleAcc {
                    doc: inner_doc,
                    entries: Vec::new(),
                },
            );
        }
        for item in items {
            self.walk_item(dir, mod_path, reachable, item)?;
        }
        Ok(())
    }

    fn walk_item(
        &mut self,
        dir: &Path,
        mod_path: &str,
        reachable: bool,
        item: syn::Item,
    ) -> Result<(), String> {
        match item {
            syn::Item::Mod(m) => self.walk_mod_decl(dir, mod_path, reachable, m),
            syn::Item::Use(u) => {
                if reachable && is_pub(&u.vis) {
                    self.check_use_is_cross_crate(mod_path, &u)?;
                    let mut pruned = u;
                    pruned.attrs = prepared_attrs(&pruned.attrs);
                    self.push_entry(mod_path, render::item(syn::Item::Use(pruned)));
                }
                Ok(())
            }
            syn::Item::Fn(mut f) => {
                if reachable && is_pub(&f.vis) {
                    f.attrs = prepared_attrs(&f.attrs);
                    f.block = Box::new(render::elided_body());
                    self.push_entry(mod_path, render::item(syn::Item::Fn(f)));
                }
                Ok(())
            }
            syn::Item::Struct(mut s) => {
                let dumped = reachable && is_pub(&s.vis);
                let ident = s.ident.to_string();
                let entry_index = if dumped {
                    s.attrs = prepared_attrs(&s.attrs);
                    prune_struct_fields(&mut s);
                    Some(self.push_entry(mod_path, render::item(syn::Item::Struct(s))))
                } else {
                    None
                };
                self.register_type(ident, mod_path, entry_index);
                Ok(())
            }
            syn::Item::Enum(mut e) => {
                let dumped = reachable && is_pub(&e.vis);
                let ident = e.ident.to_string();
                let entry_index = if dumped {
                    e.attrs = prepared_attrs(&e.attrs);
                    for variant in &mut e.variants {
                        variant.attrs = prepared_attrs(&variant.attrs);
                    }
                    Some(self.push_entry(mod_path, render::item(syn::Item::Enum(e))))
                } else {
                    None
                };
                self.register_type(ident, mod_path, entry_index);
                Ok(())
            }
            syn::Item::Trait(mut t) => {
                let dumped = reachable && is_pub(&t.vis);
                let ident = t.ident.to_string();
                let entry_index = if dumped {
                    t.attrs = prepared_attrs(&t.attrs);
                    for entry in &mut t.items {
                        if let syn::TraitItem::Fn(method) = entry {
                            method.attrs = prepared_attrs(&method.attrs);
                            // Default bodies are implementation, not signature.
                            if method.default.take().is_some() {
                                method.semi_token = Some(Default::default());
                            }
                        }
                    }
                    Some(self.push_entry(mod_path, render::item(syn::Item::Trait(t))))
                } else {
                    None
                };
                self.register_type(ident, mod_path, entry_index);
                Ok(())
            }
            syn::Item::Type(mut t) => {
                let dumped = reachable && is_pub(&t.vis);
                let ident = t.ident.to_string();
                let entry_index = if dumped {
                    t.attrs = prepared_attrs(&t.attrs);
                    Some(self.push_entry(mod_path, render::item(syn::Item::Type(t))))
                } else {
                    None
                };
                self.register_type(ident, mod_path, entry_index);
                Ok(())
            }
            syn::Item::Const(mut c) => {
                if reachable && is_pub(&c.vis) {
                    c.attrs = prepared_attrs(&c.attrs);
                    self.push_entry(mod_path, render::item(syn::Item::Const(c)));
                }
                Ok(())
            }
            syn::Item::Static(mut s) => {
                if reachable && is_pub(&s.vis) {
                    s.attrs = prepared_attrs(&s.attrs);
                    self.push_entry(mod_path, render::item(syn::Item::Static(s)));
                }
                Ok(())
            }
            syn::Item::Impl(i) => {
                if cfg_test_status(&i.attrs, &format!("an impl block in {mod_path}"))? {
                    return Ok(());
                }
                // A buckminster_* impl is binding-generator input. Its self type is typically crate-private, so type attachment would drop it, but the block itself declares the module's API; render it in place.
                if i.attrs.iter().any(is_buckminster_attr) {
                    if reachable {
                        let rendered = render_generator_impl(i);
                        self.push_entry(mod_path, rendered);
                    }
                    return Ok(());
                }
                self.impls.push((mod_path.to_string(), i));
                Ok(())
            }
            syn::Item::Macro(m) => {
                if !reachable {
                    return Ok(());
                }
                match &m.ident {
                    // Only #[macro_export] macros are API. They are crate-root-public, but are dumped where they live.
                    Some(name) => {
                        if m.attrs
                            .iter()
                            .any(|attr| attr.path().is_ident("macro_export"))
                        {
                            let mut text = String::new();
                            if let Some(line) = first_doc_line(&m.attrs, false) {
                                text.push_str(&format!("///{line}\n"));
                            }
                            text.push_str(&format!(
                                "#[macro_export]\nmacro_rules! {name} {{ /* body elided */ }}"
                            ));
                            self.push_entry(mod_path, text);
                        }
                        Ok(())
                    }
                    // A module-level invocation may generate public items this walk cannot see: an engine generator's are restated, and any other gets a marker.
                    None => {
                        // Not registered as types: impls attach by the type's last ident, and a marker shares its name with the payload type of the same name (handle::Demesne, demesne::Demesne), so an impl on a marker would land on the payload.
                        if let Some(items) = generated_items(&m.mac, &m.attrs, mod_path)? {
                            for item in items {
                                self.push_entry(mod_path, render::item(item));
                            }
                            return Ok(());
                        }
                        let path_text = path_to_string(&m.mac.path);
                        if !PRIVATE_ITEM_MACROS.contains(&path_text.as_str()) {
                            let mut text = String::new();
                            if let Some(line) = first_doc_line(&m.attrs, false) {
                                text.push_str(&format!("///{line}\n"));
                            }
                            text.push_str(&format!(
                                "{path_text}! {{ /* generated items elided */ }}"
                            ));
                            self.push_entry(mod_path, text);
                        }
                        Ok(())
                    }
                }
            }
            syn::Item::ExternCrate(e) => {
                if reachable && is_pub(&e.vis) {
                    let mut pruned = e;
                    pruned.attrs = prepared_attrs(&pruned.attrs);
                    self.push_entry(mod_path, render::item(syn::Item::ExternCrate(pruned)));
                }
                Ok(())
            }
            // An extern block declares foreign functions for its module's own use: private ones are no API. A public item in one would be, and no dumped crate has one, so it is refused rather than dropped.
            syn::Item::ForeignMod(f) => {
                let public = f.items.iter().any(|item| match item {
                    syn::ForeignItem::Fn(x) => is_pub(&x.vis),
                    syn::ForeignItem::Static(x) => is_pub(&x.vis),
                    syn::ForeignItem::Type(x) => is_pub(&x.vis),
                    _ => true,
                });
                if reachable && public {
                    return Err(format!(
                        "unsupported public item in an extern block in {mod_path}"
                    ));
                }
                Ok(())
            }
            other => {
                // Unions, trait aliases, verbatim: none exist in the dumped crates, and erroring beats silently dropping API.
                if reachable {
                    return Err(format!(
                        "unsupported module-level item in {mod_path}: {}",
                        item_kind_name(&other)
                    ));
                }
                Ok(())
            }
        }
    }

    fn walk_mod_decl(
        &mut self,
        dir: &Path,
        mod_path: &str,
        reachable: bool,
        m: syn::ItemMod,
    ) -> Result<(), String> {
        if cfg_test_status(&m.attrs, &format!("mod {} in {mod_path}", m.ident))? {
            return Ok(());
        }
        let child_reachable = reachable && is_pub(&m.vis);
        if child_reachable {
            // The `pub mod name;` declaration belongs to the parent's section.
            let decl = syn::ItemMod {
                attrs: prepared_attrs(&m.attrs),
                vis: m.vis.clone(),
                unsafety: m.unsafety,
                mod_token: m.mod_token,
                ident: m.ident.clone(),
                content: None,
                semi: Some(Default::default()),
            };
            self.push_entry(mod_path, render::item(syn::Item::Mod(decl)));
        }
        let child_path = format!("{mod_path}::{}", m.ident);
        let child_dir = dir.join(m.ident.to_string());
        match m.content {
            Some((_, items)) => self.walk_module(
                &child_dir,
                &child_path,
                child_reachable,
                items,
                first_doc_line(&m.attrs, true),
            ),
            None => {
                let file_path = self.resolve_module_file(dir, &m)?;
                let source = self.loader.load(&file_path)?;
                let file = syn::parse_file(&source)
                    .map_err(|error| format!("failed to parse {}: {error}", file_path.display()))?;
                self.walk_module(
                    &child_dir,
                    &child_path,
                    child_reachable,
                    file.items,
                    first_doc_line(&file.attrs, true),
                )
            }
        }
    }

    fn resolve_module_file(&self, dir: &Path, m: &syn::ItemMod) -> Result<PathBuf, String> {
        for attr in &m.attrs {
            if attr.path().is_ident("path") {
                if let syn::Meta::NameValue(nv) = &attr.meta
                    && let syn::Expr::Lit(syn::ExprLit {
                        lit: syn::Lit::Str(s),
                        ..
                    }) = &nv.value
                {
                    return Ok(dir.join(s.value()));
                }
                return Err(format!("unparseable #[path] attribute on mod {}", m.ident));
            }
        }
        let name = m.ident.to_string();
        let flat = dir.join(format!("{name}.rs"));
        let nested = dir.join(&name).join("mod.rs");
        if self.loader.load(&flat).is_ok() {
            return Ok(flat);
        }
        if self.loader.load(&nested).is_ok() {
            return Ok(nested);
        }
        Err(format!(
            "cannot resolve module file for mod {} (tried {} and {})",
            m.ident,
            flat.display(),
            nested.display()
        ))
    }

    fn check_use_is_cross_crate(&self, mod_path: &str, u: &syn::ItemUse) -> Result<(), String> {
        if contains_glob(&u.tree) {
            return Err(format!(
                "glob re-export in {mod_path}: `pub use ...::*` is not supported (the dump cannot see what it exposes)"
            ));
        }
        if u.leading_colon.is_some() {
            return Ok(());
        }
        let mut leading = Vec::new();
        collect_leading_idents(&u.tree, &mut leading);
        for ident in leading {
            let name = ident.to_string();
            let is_dependency = self.dependencies.contains(&name)
                || name == "std"
                || name == "core"
                || name == "alloc";
            if !is_dependency {
                return Err(format!(
                    "re-export in {mod_path}: `pub use {name}::...` does not lead with a declared dependency, so it is (or cannot be told apart from) an intra-crate re-export, which would hide the re-exported item's signature from the dump; dump the item where it is defined instead"
                ));
            }
        }
        Ok(())
    }

    fn attach_impls(&mut self) -> Result<HashMap<(String, usize), Vec<String>>, String> {
        let mut attachments: HashMap<(String, usize), Vec<String>> = HashMap::new();
        for (found_in, impl_item) in std::mem::take(&mut self.impls) {
            let ident = impl_attach_ident(&found_in, &impl_item, &self.types)?;
            let sites = self
                .types
                .get(&ident)
                .expect("impl_attach_ident only returns idents of local types");
            let dumped: Vec<&TypeSite> = sites
                .iter()
                .filter(|site| site.entry_index.is_some())
                .collect();
            let site = match dumped.len() {
                // Crate-local but not API, so its impls are not API either.
                0 => continue,
                1 => dumped[0],
                _ => {
                    return Err(format!(
                        "impl attachment for `{ident}` is ambiguous: the ident names a dumped type in more than one module"
                    ));
                }
            };
            let key = (
                site.module.clone(),
                site.entry_index.expect("dumped sites carry an entry index"),
            );
            let mut pruned = impl_item;
            pruned.attrs = prepared_attrs(&pruned.attrs);
            if pruned.trait_.is_some() {
                pruned.items.clear();
                attachments
                    .entry(key)
                    .or_default()
                    .push(render::trait_impl_header(pruned));
            } else {
                pruned.items.retain(|entry| match entry {
                    syn::ImplItem::Fn(method) => is_pub(&method.vis),
                    syn::ImplItem::Const(constant) => is_pub(&constant.vis),
                    syn::ImplItem::Type(alias) => is_pub(&alias.vis),
                    _ => false,
                });
                if pruned.items.is_empty() {
                    continue;
                }
                for entry in &mut pruned.items {
                    if let syn::ImplItem::Fn(method) = entry {
                        method.attrs = prepared_attrs(&method.attrs);
                        method.block = render::elided_body();
                    }
                }
                attachments
                    .entry(key)
                    .or_default()
                    .push(render::item(syn::Item::Impl(pruned)));
            }
        }
        Ok(attachments)
    }

    fn push_entry(&mut self, mod_path: &str, text: String) -> usize {
        let acc = self.modules.get_mut(mod_path).expect(
            "entries are only pushed into reachable modules, which are always registered first",
        );
        acc.entries.push(text);
        acc.entries.len() - 1
    }

    fn register_type(&mut self, ident: String, mod_path: &str, entry_index: Option<usize>) {
        self.types.entry(ident).or_default().push(TypeSite {
            module: mod_path.to_string(),
            entry_index,
        });
    }
}

/// Renders a `#[buckminster_*]` impl block as generator input: every method signature at any visibility (visibility is part of the generator grammar), bodies elided.
fn render_generator_impl(mut impl_item: syn::ItemImpl) -> String {
    impl_item.attrs = prepared_attrs(&impl_item.attrs);
    for entry in &mut impl_item.items {
        if let syn::ImplItem::Fn(method) = entry {
            method.attrs = prepared_attrs(&method.attrs);
            method.block = render::elided_body();
        }
    }
    render::item(syn::Item::Impl(impl_item))
}

// The type an impl block attaches to: for a blanket impl (`impl<T> LocalTrait for T`), the trait; else its self type when local; otherwise, for a trait impl, the one local type among the trait's generic arguments (`impl From<Local> for Foreign` is Local's API), or failing that the trait itself when it is local (`impl LocalTrait for Foreign` lists an implementor, as rustdoc does). A local type argument takes precedence over a local trait; rustdoc would list such an impl in both places, and the dump has to pick one. A foreign target naming nothing local has nowhere to go.
fn impl_attach_ident(
    found_in: &str,
    impl_item: &syn::ItemImpl,
    types: &HashMap<String, Vec<TypeSite>>,
) -> Result<String, String> {
    let ident = impl_self_ident(found_in, impl_item)?;
    let self_is_bare_ident = matches!(impl_item.self_ty.as_ref(), syn::Type::Path(path) if path.path.segments.len() == 1);
    let is_blanket = self_is_bare_ident
        && impl_item
            .generics
            .params
            .iter()
            .any(|param| matches!(param, syn::GenericParam::Type(t) if t.ident == ident));
    if is_blanket {
        let local_trait = impl_item
            .trait_
            .as_ref()
            .and_then(|(_, trait_path, _)| trait_path.segments.last())
            .map(|segment| segment.ident.to_string())
            .filter(|trait_ident| types.contains_key(trait_ident));
        return local_trait.ok_or_else(|| {
            format!(
                "blanket impl over a type parameter in {found_in} names a trait the extractor did not find among this crate's items; there is nothing to attach it to"
            )
        });
    }
    if types.contains_key(&ident) {
        return Ok(ident);
    }
    let Some((_, trait_path, _)) = &impl_item.trait_ else {
        return Err(format!(
            "impl block in {found_in} targets `{ident}`, which is not a type defined in this crate; an inherent impl has nothing local to attach to"
        ));
    };
    let mut local: Vec<String> = Vec::new();
    if let Some(segment) = trait_path.segments.last()
        && let syn::PathArguments::AngleBracketed(args) = &segment.arguments
    {
        for arg in &args.args {
            if let syn::GenericArgument::Type(syn::Type::Path(arg_path)) = arg {
                let arg_ident = arg_path
                    .path
                    .segments
                    .last()
                    .expect("a type path always has at least one segment")
                    .ident
                    .to_string();
                if types.contains_key(&arg_ident) && !local.contains(&arg_ident) {
                    local.push(arg_ident);
                }
            }
        }
    }
    let local_trait = trait_path
        .segments
        .last()
        .map(|segment| segment.ident.to_string())
        .filter(|trait_ident| types.contains_key(trait_ident));
    match (local.len(), local_trait) {
        (1, _) => Ok(local.remove(0)),
        (0, Some(trait_ident)) => Ok(trait_ident),
        (0, None) => Err(format!(
            "impl block in {found_in} targets foreign type `{ident}` and names no type of this crate, neither as the trait nor in its arguments; there is nothing to attach it to"
        )),
        _ => Err(format!(
            "impl block in {found_in} targets foreign type `{ident}` and names several types of this crate in the trait's arguments ({}); attachment would be ambiguous",
            local.join(", ")
        )),
    }
}

fn impl_self_ident(found_in: &str, impl_item: &syn::ItemImpl) -> Result<String, String> {
    // A reference self type (`impl Trait for &'a str`) is named by its referent, so a trait impl on a borrowed foreign type attaches to its local trait like any foreign-type impl.
    let mut self_ty = impl_item.self_ty.as_ref();
    while let syn::Type::Reference(reference) = self_ty {
        self_ty = reference.elem.as_ref();
    }
    let syn::Type::Path(type_path) = self_ty else {
        return Err(format!(
            "impl block in {found_in} has a non-path self type; only local nominal types are supported"
        ));
    };
    if type_path.qself.is_some() {
        return Err(format!(
            "impl block in {found_in} has a qualified self type; only local nominal types are supported"
        ));
    }
    let ident = type_path
        .path
        .segments
        .last()
        .expect("a type path always has at least one segment")
        .ident
        .to_string();
    Ok(ident)
}

fn is_pub(vis: &syn::Visibility) -> bool {
    matches!(vis, syn::Visibility::Public(_))
}

fn is_buckminster_attr(attr: &syn::Attribute) -> bool {
    attr.path()
        .segments
        .last()
        .is_some_and(|segment| segment.ident.to_string().starts_with("buckminster_"))
}

/// Ok(true) for a plain `#[cfg(test)]`. A compound cfg mentioning `test` is a loud error: guessing either way would quietly include test-only items or drop real ones.
fn cfg_test_status(attrs: &[syn::Attribute], what: &str) -> Result<bool, String> {
    for attr in attrs {
        if !attr.path().is_ident("cfg") {
            continue;
        }
        if attr
            .parse_args::<syn::Ident>()
            .is_ok_and(|ident| ident == "test")
        {
            return Ok(true);
        }
        let tokens = attr
            .meta
            .require_list()
            .map(|list| list.tokens.to_string())
            .unwrap_or_default();
        let mentions_test = tokens
            .split(|c: char| !c.is_alphanumeric() && c != '_')
            .any(|word| word == "test");
        if mentions_test {
            return Err(format!(
                "compound cfg involving `test` on {what}; only plain #[cfg(test)] is understood, and misclassifying this would silently include or drop items"
            ));
        }
    }
    Ok(false)
}

/// The engine's own item generators, whose public items are API the walk would otherwise see only as an elided invocation: each restates what its macro declares (src/core/rust/lock.rs `lock_class!`, src/core/rust/rid.rs `buckminster_handle_markers!`; `generator_macros_are_the_ones_the_dump_restates` pins both definitions), matched by the macro's name whatever path names it. The invocation's own attributes (a `#[cfg]`) carry onto each item. None for any other macro; an invocation of one of these in a shape this can't read is an error, never an elision.
fn generated_items(
    mac: &syn::Macro,
    invocation_attrs: &[syn::Attribute],
    mod_path: &str,
) -> Result<Option<Vec<syn::Item>>, String> {
    let Some(last) = mac.path.segments.last() else {
        return Ok(None);
    };
    let name = last.ident.to_string();
    let parsed = match name.as_str() {
        "lock_class" => mac
            .parse_body_with(lock_class_item)
            .map(|item| item.into_iter().collect::<Vec<_>>()),
        "buckminster_handle_markers" => mac.parse_body_with(handle_marker_items),
        _ => return Ok(None),
    };
    let mut items = parsed.map_err(|error| {
        format!("{name}! invocation in {mod_path} the API dump can't read: {error}")
    })?;
    for item in &mut items {
        let attrs = match item {
            syn::Item::Const(c) => &mut c.attrs,
            syn::Item::Struct(s) => &mut s.attrs,
            _ => unreachable!("the generators build only consts and structs"),
        };
        let mut combined = invocation_attrs.to_vec();
        combined.append(attrs);
        *attrs = prepared_attrs(&combined);
    }
    Ok(Some(items))
}

/// `lock_class! { $vis NAME }`, `{ $vis NAME: leaf }` or `{ $vis NAME: under [PATHS] }`: the const it declares, if public, with its place in the order as the macro call that sets it.
fn lock_class_item(input: syn::parse::ParseStream) -> syn::Result<Option<syn::Item>> {
    let attrs = input.call(syn::Attribute::parse_outer)?;
    let vis: syn::Visibility = input.parse()?;
    let name: syn::Ident = input.parse()?;
    let order = if input.peek(syn::Token![:]) {
        input.parse::<syn::Token![:]>()?;
        let kind: syn::Ident = input.parse()?;
        if kind == "leaf" {
            quote::quote!(leaf)
        } else if kind == "under" {
            let content;
            syn::bracketed!(content in input);
            let outers =
                syn::punctuated::Punctuated::<syn::Path, syn::Token![,]>::parse_terminated(
                    &content,
                )?;
            quote::quote!(under [#outers])
        } else {
            return Err(syn::Error::new(kind.span(), "expected `leaf` or `under`"));
        }
    } else {
        quote::quote!()
    };
    if !input.is_empty() {
        return Err(input.error("unexpected tokens after the class"));
    }
    if !is_pub(&vis) {
        return Ok(None);
    }
    Ok(Some(syn::parse_quote! {
        #(#attrs)*
        pub const #name: LockClass = lock_class!(#order);
    }))
}

/// `buckminster_handle_markers!(NAME, ...)`, each with its own attributes: a public unit struct apiece. The ffi-dump identity impl each gets is dump-build plumbing, as the attribute macros' mirror impls are.
fn handle_marker_items(input: syn::parse::ParseStream) -> syn::Result<Vec<syn::Item>> {
    let mut items = Vec::new();
    while !input.is_empty() {
        let attrs = input.call(syn::Attribute::parse_outer)?;
        let name: syn::Ident = input.parse()?;
        items.push(syn::parse_quote! {
            #(#attrs)*
            pub struct #name;
        });
        if input.is_empty() {
            break;
        }
        input.parse::<syn::Token![,]>()?;
    }
    Ok(items)
}

/// First non-empty doc line, raw so re-rendering matches the source.
fn first_doc_line(attrs: &[syn::Attribute], inner: bool) -> Option<String> {
    for attr in attrs {
        let style_matches = match attr.style {
            syn::AttrStyle::Inner(_) => inner,
            syn::AttrStyle::Outer => !inner,
        };
        if !style_matches || !attr.path().is_ident("doc") {
            continue;
        }
        if let syn::Meta::NameValue(nv) = &attr.meta
            && let syn::Expr::Lit(syn::ExprLit {
                lit: syn::Lit::Str(s),
                ..
            }) = &nv.value
            && !s.value().trim().is_empty()
        {
            return Some(s.value());
        }
    }
    None
}

/// Lint levels steer the compiler's warnings about the implementation; they say nothing about the API. Single-segment paths only, so tool and diagnostic attributes are untouched.
fn is_lint_attr(attr: &syn::Attribute) -> bool {
    ["allow", "expect", "warn", "deny", "forbid"]
        .iter()
        .any(|lint| attr.path().is_ident(lint))
}

/// Keeps outer non-doc, non-lint attributes and the first doc line; drops the rest of the docs and inner attributes, which cannot render on a declaration line.
fn prepared_attrs(attrs: &[syn::Attribute]) -> Vec<syn::Attribute> {
    let mut result: Vec<syn::Attribute> = Vec::new();
    if let Some(line) = first_doc_line(attrs, false) {
        result.push(syn::parse_quote!(#[doc = #line]));
    }
    for attr in attrs {
        if matches!(attr.style, syn::AttrStyle::Outer)
            && !attr.path().is_ident("doc")
            && !is_lint_attr(attr)
        {
            result.push(attr.clone());
        }
    }
    result
}

fn prune_struct_fields(s: &mut syn::ItemStruct) {
    match &mut s.fields {
        syn::Fields::Named(named) => {
            let total = named.named.len();
            let mut kept: syn::punctuated::Punctuated<syn::Field, syn::token::Comma> = named
                .named
                .iter()
                .filter(|field| is_pub(&field.vis))
                .cloned()
                .collect();
            for field in &mut kept {
                field.attrs = prepared_attrs(&field.attrs);
            }
            if kept.len() != total {
                kept.push(render::private_fields_named());
            }
            named.named = kept;
        }
        syn::Fields::Unnamed(unnamed) => {
            let total = unnamed.unnamed.len();
            let mut kept: syn::punctuated::Punctuated<syn::Field, syn::token::Comma> = unnamed
                .unnamed
                .iter()
                .filter(|field| is_pub(&field.vis))
                .cloned()
                .collect();
            for field in &mut kept {
                field.attrs = prepared_attrs(&field.attrs);
            }
            if kept.len() != total {
                kept.push(render::private_fields_unnamed());
            }
            unnamed.unnamed = kept;
        }
        syn::Fields::Unit => {}
    }
}

fn contains_glob(tree: &syn::UseTree) -> bool {
    match tree {
        syn::UseTree::Glob(_) => true,
        syn::UseTree::Path(p) => contains_glob(&p.tree),
        syn::UseTree::Group(g) => g.items.iter().any(contains_glob),
        syn::UseTree::Name(_) | syn::UseTree::Rename(_) => false,
    }
}

fn collect_leading_idents<'t>(tree: &'t syn::UseTree, out: &mut Vec<&'t syn::Ident>) {
    match tree {
        syn::UseTree::Path(p) => out.push(&p.ident),
        syn::UseTree::Name(n) => out.push(&n.ident),
        syn::UseTree::Rename(r) => out.push(&r.ident),
        syn::UseTree::Group(g) => {
            for entry in &g.items {
                collect_leading_idents(entry, out);
            }
        }
        syn::UseTree::Glob(_) => {}
    }
}

fn path_to_string(path: &syn::Path) -> String {
    path.segments
        .iter()
        .map(|segment| segment.ident.to_string())
        .collect::<Vec<_>>()
        .join("::")
}

fn item_kind_name(item: &syn::Item) -> &'static str {
    match item {
        syn::Item::Union(_) => "union",
        syn::Item::TraitAlias(_) => "trait alias",
        syn::Item::ForeignMod(_) => "extern block",
        syn::Item::Verbatim(_) => "verbatim (unparsed) item",
        _ => "unrecognized item kind",
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn tree(files: &[(&str, &str)]) -> LoaderMap {
        LoaderMap(
            files
                .iter()
                .map(|(path, text)| (PathBuf::from(format!("/t/{path}")), text.to_string()))
                .collect(),
        )
    }

    fn extract(files: &[(&str, &str)]) -> Result<DumpedCrate, String> {
        let dependencies: BTreeSet<String> = BTreeSet::from(["other_crate".to_string()]);
        extract_crate(
            &tree(files),
            "test-crate",
            Path::new("/t/lib.rs"),
            &dependencies,
        )
    }

    fn module<'c>(dump: &'c DumpedCrate, path: &str) -> &'c DumpedModule {
        dump.modules
            .iter()
            .find(|m| m.path == path)
            .unwrap_or_else(|| {
                panic!(
                    "module {path} missing; have: {:?}",
                    dump.modules.iter().map(|m| &m.path).collect::<Vec<_>>()
                )
            })
    }

    #[buckminster_test_support::test]
    fn pub_items_in_private_modules_are_unreachable_and_absent() {
        let dump = extract(&[
            ("lib.rs", "mod hidden;\npub mod open;"),
            ("hidden.rs", "pub struct Secret;"),
            ("open.rs", "pub struct Shown;"),
        ])
        .unwrap();
        assert_eq!(
            dump.modules
                .iter()
                .map(|m| m.path.as_str())
                .collect::<Vec<_>>(),
            vec!["crate", "crate::open"]
        );
        assert!(!format!("{dump:?}").contains("Secret"));
        assert_eq!(
            module(&dump, "crate::open").items,
            vec!["pub struct Shown;"]
        );
    }

    #[buckminster_test_support::test]
    fn private_extern_blocks_are_not_api_and_public_items_in_one_are_refused() {
        let dump = extract(&[(
            "lib.rs",
            "unsafe extern \"C\" { fn hidden(); }\npub fn shown() {}",
        )])
        .unwrap();
        assert_eq!(module(&dump, "crate").items, vec!["pub fn shown();"]);
        let error = extract(&[("lib.rs", "unsafe extern \"C\" { pub fn exposed(); }")])
            .expect_err("a public foreign item is refused");
        assert!(error.contains("extern block"), "{error}");
    }

    #[buckminster_test_support::test]
    fn lint_attributes_are_not_api() {
        let dump = extract(&[(
            "lib.rs",
            "#[expect(unused_variables)]\npub fn a(x: u32) {}\n#[allow(clippy::too_many_arguments)]\n#[deprecated]\npub fn b() {}\n#[deny(missing_docs)]\n#[must_use]\n#[diagnostic::do_not_recommend]\npub fn c() -> u32 { 0 }",
        )])
        .unwrap();
        assert_eq!(
            module(&dump, "crate").items,
            vec![
                "pub fn a(x: u32);",
                "#[deprecated]\npub fn b();",
                "#[must_use]\n#[diagnostic::do_not_recommend]\npub fn c() -> u32;"
            ]
        );
    }

    #[buckminster_test_support::test]
    fn restricted_visibility_is_not_api() {
        let dump = extract(&[(
            "lib.rs",
            "pub(crate) fn hidden() {}\npub(crate) struct AlsoHidden;\npub fn shown() {}",
        )])
        .unwrap();
        assert_eq!(module(&dump, "crate").items, vec!["pub fn shown();"]);
    }

    #[buckminster_test_support::test]
    fn cfg_test_modules_are_excluded_entirely() {
        let dump = extract(&[(
            "lib.rs",
            "pub fn real() {}\n#[cfg(test)]\nmod tests { pub fn helper() {} pub struct T; }",
        )])
        .unwrap();
        assert_eq!(module(&dump, "crate").items, vec!["pub fn real();"]);
        assert!(!format!("{dump:?}").contains("helper"));
    }

    #[buckminster_test_support::test]
    fn both_module_file_forms_resolve() {
        let dump = extract(&[
            ("lib.rs", "pub mod flat;\npub mod nested;"),
            ("flat.rs", "pub mod deeper;\npub const A: u32 = 1;"),
            ("flat/deeper.rs", "pub const B: u32 = 2;"),
            ("nested/mod.rs", "pub const C: u32 = 3;"),
        ])
        .unwrap();
        assert_eq!(
            module(&dump, "crate::flat::deeper").items,
            vec!["pub const B: u32 = 2;"]
        );
        assert_eq!(
            module(&dump, "crate::nested").items,
            vec!["pub const C: u32 = 3;"]
        );
    }

    #[buckminster_test_support::test]
    fn impls_attach_after_their_type_across_modules() {
        let dump = extract(&[("lib.rs", "pub mod a;\nmod b;"), ("a.rs", "pub struct Thing { secret: u32 }"), ("b.rs", "use crate::a::Thing;\nimpl Thing { pub fn get(&self) -> u32 { self.secret } fn private(&self) {} }\nimpl Clone for Thing { fn clone(&self) -> Self { Thing { secret: self.secret } } }")]).unwrap();
        let items = &module(&dump, "crate::a").items;
        assert_eq!(items[0], "pub struct Thing {\n    /* private fields */\n}");
        assert_eq!(items[1], "impl Thing {\n    pub fn get(&self) -> u32;\n}");
        assert_eq!(items[2], "impl Clone for Thing;");
    }

    #[buckminster_test_support::test]
    fn impls_on_non_api_local_types_are_skipped() {
        let dump = extract(&[("lib.rs", "pub(crate) struct Entry;\nimpl Entry { pub fn touch(&self) {} }\nimpl Drop for Entry { fn drop(&mut self) {} }")]).unwrap();
        assert!(module(&dump, "crate").items.is_empty());
    }

    #[buckminster_test_support::test]
    fn foreign_type_and_foreign_trait_blanket_impls_are_loud() {
        let foreign =
            extract(&[("lib.rs", "impl SomethingElse { pub fn x(&self) {} }")]).unwrap_err();
        assert!(foreign.contains("SomethingElse"), "got: {foreign}");
        // Uncompilable fixture (orphan rule): in real code this arm means the trait is local but the extractor never indexed it.
        let blanket = extract(&[("lib.rs", "impl<T> Clone for T {}")]).unwrap_err();
        assert!(blanket.contains("blanket"), "got: {blanket}");
    }

    #[buckminster_test_support::test]
    fn blanket_impls_of_a_local_trait_attach_to_the_trait() {
        let dump = extract(&[(
            "lib.rs",
            "pub trait Marker {}\nimpl<T: Send> Marker for T {}\ntrait Hidden {}\nimpl<T: Sync> Hidden for T {}",
        )])
        .unwrap();
        assert_eq!(
            module(&dump, "crate").items,
            &["pub trait Marker {}", "impl<T: Send> Marker for T;"]
        );
    }

    #[buckminster_test_support::test]
    fn foreign_type_trait_impls_attach_to_the_local_type_argument() {
        let dump = extract(&[("lib.rs", "pub struct Level;\nimpl From<Level> for u32 { fn from(level: Level) -> u32 { let _ = level; 0 } }")]).unwrap();
        let items = &module(&dump, "crate").items;
        assert_eq!(items[1], "impl From<Level> for u32;");
        let unattached = extract(&[(
            "lib.rs",
            "impl Clone for SomethingElse { fn clone(&self) -> Self { SomethingElse } }",
        )])
        .unwrap_err();
        assert!(unattached.contains("SomethingElse"), "got: {unattached}");
        let ambiguous = extract(&[(
            "lib.rs",
            "pub struct A;\npub struct B;\npub trait Pair<X, Y> {}\nimpl Pair<A, B> for u32 {}",
        )])
        .unwrap_err();
        assert!(ambiguous.contains("ambiguous"), "got: {ambiguous}");
    }

    #[buckminster_test_support::test]
    fn foreign_type_impls_of_a_local_trait_attach_to_the_trait() {
        let dump = extract(&[(
            "lib.rs",
            "pub struct Level;\npub trait Wire {}\nimpl Wire for bool {}\nimpl Wire for Level {}",
        )])
        .unwrap();
        let items = &module(&dump, "crate").items;
        assert_eq!(
            items,
            &[
                "pub struct Level;",
                "impl Wire for Level;",
                "pub trait Wire {}",
                "impl Wire for bool;"
            ]
        );
    }

    #[buckminster_test_support::test]
    fn ambiguous_impl_attachment_is_loud() {
        let error = extract(&[
            (
                "lib.rs",
                "pub mod a;\npub mod b;\nimpl Twin { pub fn x(&self) {} }",
            ),
            ("a.rs", "pub struct Twin;"),
            ("b.rs", "pub struct Twin;"),
        ])
        .unwrap_err();
        assert!(error.contains("ambiguous"), "got: {error}");
    }

    #[buckminster_test_support::test]
    fn docs_keep_only_the_first_line_and_derives_survive() {
        let dump = extract(&[("lib.rs", "/// Summary line.\n/// Detail that the dump elides.\n#[derive(Clone, Copy)]\npub struct Neat { pub value: u32 }")]).unwrap();
        assert_eq!(
            module(&dump, "crate").items[0],
            "/// Summary line.\n#[derive(Clone, Copy)]\npub struct Neat {\n    pub value: u32,\n}"
        );
    }

    #[buckminster_test_support::test]
    fn associated_consts_and_trait_signatures_survive() {
        let dump = extract(&[("lib.rs", "pub struct Rid;\nimpl Rid { pub const NULL: u64 = 0; pub fn raw(&self) -> u64 { 0 } }\npub trait Sink { fn write(&mut self, level: i32); fn flush(&mut self) { let _ = self; } }")]).unwrap();
        let items = &module(&dump, "crate").items;
        assert_eq!(
            items[1],
            "impl Rid {\n    pub const NULL: u64 = 0;\n    pub fn raw(&self) -> u64;\n}"
        );
        assert_eq!(
            items[2],
            "pub trait Sink {\n    fn write(&mut self, level: i32);\n    fn flush(&mut self);\n}"
        );
    }

    #[buckminster_test_support::test]
    fn cfg_gated_pub_mod_keeps_its_cfg_on_the_declaration() {
        let dump = extract(&[
            ("lib.rs", "#[cfg(feature = \"extra\")]\npub mod meta;"),
            ("meta.rs", "pub struct Meta;"),
        ])
        .unwrap();
        assert_eq!(
            module(&dump, "crate").items[0],
            "#[cfg(feature = \"extra\")]\npub mod meta;"
        );
        assert_eq!(module(&dump, "crate::meta").items, vec!["pub struct Meta;"]);
    }

    #[buckminster_test_support::test]
    fn macro_markers_are_emitted_and_private_macros_are_not() {
        let source = "#[macro_export]\nmacro_rules! exported { () => {}; }\nmacro_rules! private_helper { () => {}; }\nsome_generator!(A, B);\nthread_local! { static X: u32 = 0; }";
        let dump = extract(&[("lib.rs", source)]).unwrap();
        let items = &module(&dump, "crate").items;
        assert_eq!(
            items,
            &vec![
                "#[macro_export]\nmacro_rules! exported { /* body elided */ }".to_string(),
                "some_generator! { /* generated items elided */ }".to_string()
            ]
        );
    }

    #[buckminster_test_support::test]
    fn known_generators_render_the_public_items_they_declare() {
        let source = "lock_class! { pub LOCK_A }\nlock_class! {\n    /// Doc of B.\n    pub LOCK_B: under [LOCK_A, other::LOCK_C]\n}\ncrate::lock_class! { pub LOCK_LEAF: leaf }\nlock_class! { LOCK_PRIVATE }\nlock_class! { pub(crate) LOCK_CRATE: under [LOCK_A] }\nbuckminster_core::buckminster_handle_markers!(\n    /// Doc of First.\n    First,\n    Second,\n);";
        let dump = extract(&[("lib.rs", source)]).unwrap();
        assert_eq!(
            module(&dump, "crate").items,
            vec![
                "pub const LOCK_A: LockClass = lock_class!();",
                "/// Doc of B.\npub const LOCK_B: LockClass = lock_class!(under[LOCK_A, other::LOCK_C]);",
                "pub const LOCK_LEAF: LockClass = lock_class!(leaf);",
                "/// Doc of First.\npub struct First;",
                "pub struct Second;",
            ]
        );
    }

    #[buckminster_test_support::test]
    fn generated_items_keep_their_attributes_and_the_invocations() {
        let source = "#[cfg(feature = \"extra\")]\nlock_class! {\n    /// Doc.\n    #[deprecated]\n    #[allow(dead_code)]\n    pub LOCK_D\n}";
        let dump = extract(&[("lib.rs", source)]).unwrap();
        assert_eq!(
            module(&dump, "crate").items,
            vec![
                "/// Doc.\n#[cfg(feature = \"extra\")]\n#[deprecated]\npub const LOCK_D: LockClass = lock_class!();"
            ]
        );
    }

    #[buckminster_test_support::test]
    fn a_known_generator_invoked_in_a_shape_the_dump_cannot_read_is_loud() {
        for source in [
            "lock_class! { pub 3 }",
            "lock_class! { pub LOCK_A: over [LOCK_B] }",
            "buckminster_handle_markers!(First Second);",
        ] {
            let error = extract(&[("lib.rs", source)]).unwrap_err();
            let macro_name = source.split('!').next().unwrap();
            assert!(
                error.contains(&format!("{macro_name}! invocation in crate ")),
                "names the macro and its module: {error}"
            );
        }
    }

    #[buckminster_test_support::test]
    fn cross_crate_reexports_render_and_intra_crate_ones_are_loud() {
        let dump = extract(&[("lib.rs", "pub use other_crate::{a, b};")]).unwrap();
        assert_eq!(
            module(&dump, "crate").items,
            vec!["pub use other_crate::{a, b};"]
        );
        let intra = extract(&[
            ("lib.rs", "mod inner;\npub use inner::Thing;"),
            ("inner.rs", "pub struct Thing;"),
        ])
        .unwrap_err();
        assert!(intra.contains("intra-crate"), "got: {intra}");
        let glob = extract(&[("lib.rs", "pub use other_crate::*;")]).unwrap_err();
        assert!(glob.contains("glob"), "got: {glob}");
    }

    #[buckminster_test_support::test]
    fn non_dependency_reexports_are_loud_even_from_nested_modules() {
        // The leading ident here is a *child* module of crate::a, which no top-level-only fence would catch.
        let error = extract(&[
            ("lib.rs", "pub mod a;"),
            ("a.rs", "pub mod b;\npub use b::Thing;"),
            ("a/b.rs", "pub struct Thing;"),
        ])
        .unwrap_err();
        assert!(error.contains("declared dependency"), "got: {error}");
    }

    #[buckminster_test_support::test]
    fn std_reexports_pass_the_dependency_fence() {
        let dump = extract(&[("lib.rs", "pub use std::fmt::Debug;")]).unwrap();
        assert_eq!(
            module(&dump, "crate").items,
            vec!["pub use std::fmt::Debug;"]
        );
    }

    #[buckminster_test_support::test]
    fn compound_cfg_involving_test_is_loud() {
        let error = extract(&[(
            "lib.rs",
            "#[cfg(all(test, feature = \"x\"))]\nmod maybe_tests {}",
        )])
        .unwrap_err();
        assert!(error.contains("compound cfg"), "got: {error}");
    }

    #[buckminster_test_support::test]
    fn generator_impl_blocks_render_in_place_with_all_method_signatures() {
        let source = "pub(crate) struct SurfaceEntry;\n#[buckminster_object(prefix = render_surface, cs_class)]\nimpl SurfaceEntry {\n    /// Creates.\n    #[object(create(rust_only))]\n    pub fn create(x: u32) -> Option<SurfaceEntry> { None }\n    pub(crate) fn configure(&mut self, w: u32) { let _ = w; }\n}";
        let dump = extract(&[("lib.rs", source)]).unwrap();
        let items = &module(&dump, "crate").items;
        assert_eq!(items.len(), 1);
        let block = &items[0];
        assert!(
            block.starts_with("#[buckminster_object(prefix = render_surface, cs_class)]"),
            "got: {block}"
        );
        assert!(
            block.contains("pub fn create(x: u32) -> Option<SurfaceEntry>;"),
            "got: {block}"
        );
        assert!(
            block.contains("#[object(create(rust_only))]"),
            "got: {block}"
        );
        assert!(block.contains("/// Creates."), "got: {block}");
        assert!(
            block.contains("pub(crate) fn configure(&mut self, w: u32);"),
            "got: {block}"
        );
    }

    #[buckminster_test_support::test]
    fn module_docs_carry_the_first_inner_line() {
        let dump = extract(&[
            (
                "lib.rs",
                "//! The crate summary.\n//! More detail.\npub mod sub;",
            ),
            ("sub.rs", "//! Sub summary.\npub fn f() {}"),
        ])
        .unwrap();
        assert_eq!(
            module(&dump, "crate").doc.as_deref(),
            Some(" The crate summary.")
        );
        assert_eq!(
            module(&dump, "crate::sub").doc.as_deref(),
            Some(" Sub summary.")
        );
    }

    #[buckminster_test_support::test]
    fn unsupported_public_items_are_loud() {
        let error = extract(&[("lib.rs", "pub union U { f: u32 }")]).unwrap_err();
        assert!(error.contains("union"), "got: {error}");
    }
}
