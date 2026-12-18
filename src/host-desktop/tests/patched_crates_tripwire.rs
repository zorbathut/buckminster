//! The build script's stale-tree tripwire (build/patched_crates.rs), on series and trees laid out as tools/lib/patchedcrates.py makes them.

#[path = "../build/patched_crates.rs"]
mod patched_crates;

use std::fs;
use std::path::{Path, PathBuf};

/// A scratch dir of the test's own, removed when dropped.
struct Scratch(PathBuf);

impl Scratch {
    fn new(name: &str) -> Scratch {
        let path = std::env::temp_dir().join(format!(
            "buckminster-tripwire-{name}-{}",
            std::process::id()
        ));
        if path.exists() {
            fs::remove_dir_all(&path).expect("a stale scratch dir is removable");
        }
        fs::create_dir_all(&path).expect("the temp dir is writable");
        Scratch(path)
    }
}

impl Drop for Scratch {
    fn drop(&mut self) {
        fs::remove_dir_all(&self.0).expect("the scratch dir is removable");
    }
}

fn write(path: &Path, text: &str) {
    fs::create_dir_all(path.parent().expect("files sit in dirs")).expect("dirs are creatable");
    fs::write(path, text).expect("files are writable");
}

/// src/patches/ with the placeholder and one series, and a tree made from the same series.
fn layout(scratch: &Scratch) -> (PathBuf, PathBuf) {
    let series = scratch.0.join("patches");
    write(&series.join("Cargo.toml"), "[placeholder]");
    write(&series.join("fake+1.0.0").join("sha256"), "abc\n");
    write(
        &series.join("fake+1.0.0").join("0001-fix.patch"),
        "patch one\n",
    );
    let tree = scratch.0.join("tree");
    write(&tree.join("Cargo.toml"), "[package]");
    write(&tree.join(".buckminster/series/fake+1.0.0/sha256"), "abc\n");
    write(
        &tree.join(".buckminster/series/fake+1.0.0/0001-fix.patch"),
        "patch one\n",
    );
    (series, tree)
}

#[buckminster_test_support::test]
fn a_tree_made_from_the_committed_series_passes() {
    let scratch = Scratch::new("same");
    let (series, tree) = layout(&scratch);
    assert_eq!(patched_crates::check(&series, &[tree]), Ok(()));
}

#[buckminster_test_support::test]
fn a_changed_added_or_removed_patch_fails_naming_the_series() {
    for (case, change) in [("changed", "0001-fix.patch"), ("added", "0002-more.patch")] {
        let scratch = Scratch::new(case);
        let (series, tree) = layout(&scratch);
        write(&series.join("fake+1.0.0").join(change), "patch two\n");
        let error = patched_crates::check(&series, &[tree]).expect_err(case);
        assert!(error.contains("(fake+1.0.0 differ)"), "{case}: {error}");
    }
    let scratch = Scratch::new("removed");
    let (series, tree) = layout(&scratch);
    fs::remove_file(series.join("fake+1.0.0").join("0001-fix.patch")).expect("removable");
    assert!(patched_crates::check(&series, &[tree]).is_err());
}

#[buckminster_test_support::test]
fn several_differing_series_are_each_named_once() {
    let scratch = Scratch::new("several");
    let (series, tree) = layout(&scratch);
    write(&series.join("other+2.0.0").join("sha256"), "def\n");
    write(
        &tree.join(".buckminster/series/other+2.0.0/sha256"),
        "changed\n",
    );
    write(
        &series.join("fake+1.0.0").join("0001-fix.patch"),
        "patch two\n",
    );
    let error = patched_crates::check(&series, &[tree]).expect_err("both differ");
    assert!(
        error.contains("(fake+1.0.0, other+2.0.0 differ)"),
        "{error}"
    );
}

#[buckminster_test_support::test]
fn no_trees_fail_while_a_series_exists_and_pass_once_none_does() {
    let scratch = Scratch::new("untold");
    let (series, _tree) = layout(&scratch);
    assert!(patched_crates::check(&series, &patched_crates::trees_from_env(None)).is_err());
    fs::remove_dir_all(series.join("fake+1.0.0")).expect("removable");
    assert_eq!(patched_crates::check(&series, &[]), Ok(()));
}

#[buckminster_test_support::test]
fn the_names_agree_with_the_tool_that_makes_the_trees() {
    let tool = include_str!("../../../tools/lib/patchedcrates.py");
    for line in [
        format!("ENV_VAR = \"{}\"", patched_crates::ENV_VAR),
        format!(
            "TREE_STATE_DIRNAME = \"{}\"",
            patched_crates::TREE_STATE_DIR
        ),
        format!(
            "_SERIES_COPY_DIRNAME = \"{}\"",
            patched_crates::SERIES_COPY_DIR
        ),
    ] {
        assert!(
            tool.lines().any(|candidate| candidate == line),
            "tools/lib/patchedcrates.py has no `{line}`"
        );
    }
}

#[buckminster_test_support::test]
fn the_variable_lists_one_tree_per_line() {
    assert_eq!(
        patched_crates::trees_from_env(Some("/a/one\n/b/two")),
        vec![PathBuf::from("/a/one"), PathBuf::from("/b/two")]
    );
    assert!(patched_crates::trees_from_env(Some("")).is_empty());
}
