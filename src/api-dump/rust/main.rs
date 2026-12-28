//! buckminster-api-dump: the Rust half of `./tool.bat api`. Walks each library crate's source and emits the reachable public API as JSON for tools/lib/apigen.py (modules sorted by path, items in authored source order). Source-level because the toolchain pin has no nightly rustdoc; macro-generated items appear as their invocation lines, and their resulting surface shows in the C# half.

mod extract;
mod render;

use std::collections::BTreeSet;
use std::path::Path;
use std::path::PathBuf;

enum Disposition {
    Dump { package: &'static str },
    Skip { reason: &'static str },
}

// One entry per workspace member, validated against src/Cargo.toml, so a new crate can't be silently omitted (like ffigen's _CRATES).
const CRATES: &[(&str, Disposition)] = &[
    (
        "api-dump",
        Disposition::Skip {
            reason: "tool bin, no library API",
        },
    ),
    (
        "core",
        Disposition::Dump {
            package: "buckminster-core",
        },
    ),
    (
        "ffi-dump",
        Disposition::Skip {
            reason: "tool bin, no library API",
        },
    ),
    (
        "ffi-macros",
        Disposition::Dump {
            package: "buckminster-ffi-macros",
        },
    ),
    (
        "format-png-read",
        Disposition::Dump {
            package: "buckminster-format-png-read",
        },
    ),
    (
        "gamepad",
        Disposition::Dump {
            package: "buckminster-gamepad",
        },
    ),
    (
        "general",
        Disposition::Dump {
            package: "buckminster-general",
        },
    ),
    (
        "host-android",
        Disposition::Dump {
            package: "buckminster-host-android",
        },
    ),
    (
        "host-desktop",
        Disposition::Dump {
            package: "buckminster-host-desktop",
        },
    ),
    (
        "host-ios",
        Disposition::Dump {
            package: "buckminster-host-ios",
        },
    ),
    (
        "host-web",
        Disposition::Dump {
            package: "buckminster-host-web",
        },
    ),
    (
        "input",
        Disposition::Dump {
            package: "buckminster-input",
        },
    ),
    (
        "launcher-ios",
        Disposition::Skip {
            reason: "an iOS app's executable, no library API",
        },
    ),
    (
        "rll",
        Disposition::Dump {
            package: "buckminster-rll",
        },
    ),
    (
        "text",
        Disposition::Dump {
            package: "buckminster-text",
        },
    ),
    (
        "shader-compile",
        Disposition::Skip {
            reason: "tool bin, no library API",
        },
    ),
    (
        "export-link",
        Disposition::Skip {
            reason: "tool bin, no library API",
        },
    ),
    (
        "test-macros",
        Disposition::Skip {
            reason: "test harness, a dev-dependency only; nothing shipped links it",
        },
    ),
    (
        "test-support",
        Disposition::Skip {
            reason: "test harness, a dev-dependency only; nothing shipped links it",
        },
    ),
    (
        "wasm-root",
        Disposition::Skip {
            reason: "wasm executor root, no library API of its own",
        },
    ),
    (
        "windowing",
        Disposition::Dump {
            package: "buckminster-windowing",
        },
    ),
    (
        "webgpu-sys",
        Disposition::Skip {
            reason: "committed bindgen output, guarded by its checksum stamp; dumping ~1900 generated pub items would drown the reviewable files",
        },
    ),
];

#[derive(serde::Serialize)]
struct Dump {
    crates: Vec<extract::DumpedCrate>,
    // Recorded so a reader can tell a deliberate absence from a bug.
    skipped: Vec<SkippedCrate>,
}

#[derive(serde::Serialize)]
struct SkippedCrate {
    member: &'static str,
    reason: &'static str,
}

fn workspace_members(src_dir: &Path) -> Result<BTreeSet<String>, String> {
    let manifest_path = src_dir.join("Cargo.toml");
    let text = std::fs::read_to_string(&manifest_path)
        .map_err(|error| format!("failed to read {}: {error}", manifest_path.display()))?;
    let value: toml::Value = toml::from_str(&text)
        .map_err(|error| format!("failed to parse {}: {error}", manifest_path.display()))?;
    let members = value
        .get("workspace")
        .and_then(|w| w.get("members"))
        .and_then(|m| m.as_array())
        .ok_or_else(|| format!("{} has no workspace.members array", manifest_path.display()))?;
    members
        .iter()
        .map(|entry| {
            entry
                .as_str()
                .map(str::to_string)
                .ok_or_else(|| "non-string entry in workspace.members".to_string())
        })
        .collect()
}

/// A crate's declared dependency names, underscore-normalized as code spells them: the `pub use` fence's reference set.
fn crate_dependencies(src_dir: &Path, member: &str) -> Result<BTreeSet<String>, String> {
    let manifest_path = src_dir.join(member).join("Cargo.toml");
    let text = std::fs::read_to_string(&manifest_path)
        .map_err(|error| format!("failed to read {}: {error}", manifest_path.display()))?;
    let value: toml::Value = toml::from_str(&text)
        .map_err(|error| format!("failed to parse {}: {error}", manifest_path.display()))?;
    let mut dependencies = BTreeSet::new();
    for section in ["dependencies", "dev-dependencies", "build-dependencies"] {
        if let Some(table) = value.get(section).and_then(|entry| entry.as_table()) {
            for key in table.keys() {
                dependencies.insert(key.replace('-', "_"));
            }
        }
    }
    Ok(dependencies)
}

/// The workspace's src dir, as cargo names it to the running dump (`cargo run`, `cargo test`); env! would keep the dir it was compiled in, which a moved checkout leaves behind.
fn src_dir() -> Result<PathBuf, String> {
    let manifest_dir = std::env::var_os("CARGO_MANIFEST_DIR").ok_or("run it with `cargo run -p buckminster-api-dump`, which names its crate's dir in CARGO_MANIFEST_DIR")?;
    Ok(Path::new(&manifest_dir)
        .parent()
        .expect("the api-dump crate always lives one level under the workspace root")
        .to_path_buf())
}

fn run(output_path: &str) -> Result<(), String> {
    let src_dir = src_dir()?;
    let members = workspace_members(&src_dir)?;
    let table: BTreeSet<String> = CRATES
        .iter()
        .map(|(member, _)| member.to_string())
        .collect();
    if members != table {
        let missing: Vec<&String> = members.difference(&table).collect();
        let stale: Vec<&String> = table.difference(&members).collect();
        return Err(format!(
            "the crate table in api-dump/rust/main.rs disagrees with workspace.members (not in table: {missing:?}; not in workspace: {stale:?}); every member needs an explicit dump-or-skip stance"
        ));
    }
    let mut crates = Vec::new();
    let mut skipped = Vec::new();
    for (member, disposition) in CRATES {
        match disposition {
            Disposition::Dump { package } => {
                // Crate root by repo convention, not from [lib], whose name can differ from the package (host-desktop's lib is "buckminster").
                let root = src_dir.join(member).join("rust").join("lib.rs");
                let dependencies = crate_dependencies(&src_dir, member)?;
                crates.push(extract::extract_crate(
                    &extract::LoaderFs,
                    package,
                    &root,
                    &dependencies,
                )?);
            }
            Disposition::Skip { reason } => {
                skipped.push(SkippedCrate { member, reason });
            }
        }
    }
    crates.sort_by(|a, b| a.crate_name.cmp(&b.crate_name));
    let dump = Dump { crates, skipped };
    let json = serde_json::to_string_pretty(&dump)
        .map_err(|error| format!("failed to serialize the dump: {error}"))?;
    std::fs::write(output_path, json + "\n")
        .map_err(|error| format!("failed to write {output_path}: {error}"))?;
    Ok(())
}

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let [output_path] = args.as_slice() else {
        eprintln!("usage: buckminster-api-dump <output-path>");
        std::process::exit(1);
    };
    if let Err(error) = run(output_path) {
        eprintln!("Error: api-dump: {error}");
        std::process::exit(1);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Pins a few load-bearing facts against the real tree; the committed docs/api gate does the exhaustive pinning.
    // extract.rs generated_items restates what these macros declare and can't share their code, so their definitions are pinned here: a changed definition fails until the restatement is checked against it and the fingerprint updated.
    #[buckminster_test_support::test]
    fn generator_macros_are_the_ones_the_dump_restates() {
        let src_dir = &src_dir().unwrap();
        for (file, name, pinned) in [
            ("core/rust/lock.rs", "lock_class", 298170351521995954),
            (
                "core/rust/rid.rs",
                "buckminster_handle_markers",
                10258199030748775763,
            ),
        ] {
            let source = std::fs::read_to_string(src_dir.join(file)).unwrap();
            let parsed = syn::parse_file(&source).unwrap();
            let definition = parsed
                .items
                .iter()
                .find_map(|item| match item {
                    syn::Item::Macro(m) if m.ident.as_ref().is_some_and(|ident| ident == name) => {
                        Some(m.mac.tokens.to_string())
                    }
                    _ => None,
                })
                .unwrap_or_else(|| panic!("{file} defines no macro_rules! {name}"));
            // FNV-1a: stable across toolchains, unlike std's hasher.
            let fingerprint = definition
                .bytes()
                .fold(0xcbf29ce484222325u64, |hash, byte| {
                    (hash ^ u64::from(byte)).wrapping_mul(0x100000001b3)
                });
            assert_eq!(
                fingerprint, pinned,
                "{name}! changed in {file}: update what extract.rs generated_items renders for it, then this fingerprint"
            );
        }
    }

    #[buckminster_test_support::test]
    fn real_workspace_extraction_holds_the_load_bearing_facts() {
        let src_dir = &src_dir().unwrap();
        let members = workspace_members(src_dir).expect("workspace members must parse");
        assert!(members.contains("api-dump"));

        let core = extract::extract_crate(
            &extract::LoaderFs,
            "buckminster-core",
            &src_dir.join("core/rust/lib.rs"),
            &crate_dependencies(src_dir, "core").expect("core deps must parse"),
        )
        .expect("core must extract");
        let rid = core
            .modules
            .iter()
            .find(|m| m.path == "crate::rid")
            .expect("core must have a rid module");
        assert!(
            rid.items
                .iter()
                .any(|item| item.contains("pub struct Rid<")),
            "Rid missing from crate::rid"
        );
        assert!(
            rid.items.iter().any(|item| item.contains("pub const NULL")),
            "the associated const Rid::NULL must survive impl pruning"
        );
        // The engine's item generators render as the items they declare (extract.rs generated_items): a public lock class other crates declare theirs under, a handle marker, and no private class.
        let module_items = |path: &str| {
            core.modules
                .iter()
                .find(|m| m.path == path)
                .unwrap_or_else(|| panic!("core must have {path}"))
                .items
                .join("\n")
        };
        assert!(
            module_items("crate::demesne").contains(
                "pub const LOCK_DEMESNE_REGISTRY: LockClass = lock_class!(under[LOCK_DEMESNE]);"
            ),
            "the demesne registry's lock class missing from crate::demesne"
        );
        assert!(
            module_items("crate::handle").contains("pub struct Demesne;"),
            "the Demesne handle marker missing from crate::handle"
        );
        assert!(
            !format!("{core:?}").contains("LOCK_LOG_BUFFER"),
            "a private lock class leaked into the dump"
        );
        // EngineConfig is `pub` inside the private globals module, so reachability must exclude it; doc prose may still mention the name.
        assert!(
            !format!("{core:?}").contains("struct EngineConfig"),
            "EngineConfig leaked out of the private globals module"
        );

        let rll = extract::extract_crate(
            &extract::LoaderFs,
            "buckminster-rll",
            &src_dir.join("rll/rust/lib.rs"),
            &crate_dependencies(src_dir, "rll").expect("rll deps must parse"),
        )
        .expect("rll must extract");
        let surface = rll
            .modules
            .iter()
            .find(|m| m.path == "crate::surface")
            .expect("rll must have a surface module");
        assert!(
            surface
                .items
                .iter()
                .any(|item| item.contains("buckminster_object")),
            "the surface generator impl block must render in place"
        );
        assert!(
            !rll.modules.iter().any(|m| m.path == "crate::resource"),
            "the private resource module must not be dumped"
        );

        let host = extract::extract_crate(
            &extract::LoaderFs,
            "buckminster-host-desktop",
            &src_dir.join("host-desktop/rust/lib.rs"),
            &crate_dependencies(src_dir, "host-desktop").expect("host-desktop deps must parse"),
        )
        .expect("host-desktop must extract");
        assert!(
            host.modules.iter().any(|m| m.path == "crate"),
            "host-desktop's crate root must be present (empty is correct; absent is not)"
        );

        let macros = extract::extract_crate(
            &extract::LoaderFs,
            "buckminster-ffi-macros",
            &src_dir.join("ffi-macros/rust/lib.rs"),
            &crate_dependencies(src_dir, "ffi-macros").expect("ffi-macros deps must parse"),
        )
        .expect("ffi-macros must extract");
        let root = macros
            .modules
            .iter()
            .find(|m| m.path == "crate")
            .expect("ffi-macros must have a crate root");
        assert!(
            root.items
                .iter()
                .any(|item| item.contains("pub fn buckminster_export")),
            "the proc-macro attributes are ffi-macros' public API"
        );
        assert!(
            !format!("{macros:?}").contains("pascal_to_snake"),
            "the private shared module leaked"
        );
    }
}
