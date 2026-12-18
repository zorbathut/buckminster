//! The stale-tree tripwire for the patched crates (ARCHITECTURE.md "Patched crates"): a cargo run outside the tool after a pull that changed src/patches/ would otherwise build the trees the last tool run made, from the old series. Each tree keeps a copy of the series it was made from (tools/lib/patchedcrates.py), and the generated cargo config names the trees in BUCKMINSTER_PATCHED_CRATES, so this compares the copies with the committed series byte for byte. Here because this crate is the patched winit's one dependent: a crate depending on a patched crate some other way needs the same check in a build script it runs.

use std::collections::{BTreeMap, BTreeSet};
use std::fs;
use std::path::{Path, PathBuf};

/// The environment variable the generated config sets: the trees, one per line.
pub const ENV_VAR: &str = "BUCKMINSTER_PATCHED_CRATES";
/// In a tree: the dir beside the crate's own files, and in it the copies of the series it was made from.
pub const TREE_STATE_DIR: &str = ".buckminster";
pub const SERIES_COPY_DIR: &str = "series";

/// Each series' files by name, keyed by the series' directory name (<crate>+<version>).
pub type SeriesFiles = BTreeMap<String, BTreeMap<String, Vec<u8>>>;

/// The series directories under `root` and their files; plain files directly under `root` (the placeholder Cargo.toml) aren't series.
pub fn read_series(root: &Path) -> Result<SeriesFiles, String> {
    let mut series = SeriesFiles::new();
    let entries =
        fs::read_dir(root).map_err(|error| format!("can't read {}: {error}", root.display()))?;
    for entry in entries {
        let entry = entry.map_err(|error| format!("can't read {}: {error}", root.display()))?;
        let path = entry.path();
        if !path.is_dir() {
            continue;
        }
        let mut files = BTreeMap::new();
        let inner = fs::read_dir(&path)
            .map_err(|error| format!("can't read {}: {error}", path.display()))?;
        for file in inner {
            let file = file.map_err(|error| format!("can't read {}: {error}", path.display()))?;
            let bytes = fs::read(file.path())
                .map_err(|error| format!("can't read {}: {error}", file.path().display()))?;
            files.insert(file_name(&file.path())?, bytes);
        }
        series.insert(file_name(&path)?, files);
    }
    Ok(series)
}

fn file_name(path: &Path) -> Result<String, String> {
    path.file_name()
        .and_then(|name| name.to_str())
        .map(str::to_owned)
        .ok_or_else(|| {
            format!(
                "{} has no UTF-8 name; a patch series' names are plain ASCII",
                path.display()
            )
        })
}

/// The trees named by the config's variable, as cargo hands it to the build script (None when no tool run has written one).
pub fn trees_from_env(value: Option<&str>) -> Vec<PathBuf> {
    value
        .unwrap_or("")
        .lines()
        .filter(|line| !line.is_empty())
        .map(PathBuf::from)
        .collect()
}

/// Fails, naming the series that differ, unless the trees were made from exactly the committed series under `series_root`.
pub fn check(series_root: &Path, trees: &[PathBuf]) -> Result<(), String> {
    let committed = read_series(series_root)?;
    let mut used = SeriesFiles::new();
    for tree in trees {
        used.extend(read_series(
            &tree.join(TREE_STATE_DIR).join(SERIES_COPY_DIR),
        )?);
    }
    if used == committed {
        return Ok(());
    }
    let differing: BTreeSet<&str> = committed
        .keys()
        .chain(used.keys())
        .filter(|name| committed.get(*name) != used.get(*name))
        .map(String::as_str)
        .collect();
    Err(format!(
        "the patched crates cargo is building with weren't made from the series in {} ({} differ): the last ./tool.bat run predates a change there. Run ./tool.bat build (or any ./tool.bat command that runs cargo), which makes them and points cargo at them.",
        series_root.display(),
        differing.into_iter().collect::<Vec<_>>().join(", ")
    ))
}
