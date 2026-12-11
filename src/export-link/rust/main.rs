//! The Windows export's linker (tools/lib/buildtargets.py export_cargo): LLVM's lld-link, run so that the PDB it writes names no path of the build machine. lld-link copies every absolute input path into the PDB (module names, /LIBPATH, natvis, the command line, the linker's own path), and `/pdbsourcepath` rewrites only relative ones. So each link runs in a fresh staging folder holding one directory link per machine root (the checkout, cargo's home, the toolchain, cargo's build-dir), with every argument under a root rewritten to a path through its link, relative to the folder; `/pdbsourcepath:.` then keeps the relative paths relative. The roots come from the tool (tools/lib/pathleaks.py machine_roots), which scans the export for any that still leak.
//!
//! Environment, set by the tool:
//! - BUCKMINSTER_EXPORT_LINK_ROOTS: `name=path` pairs, separated by \x1f (no path holds it).
//! - BUCKMINSTER_EXPORT_LINK_LLD: the toolchain's rust-lld.
//! - BUCKMINSTER_EXPORT_LINK_STAGES: where staging folders are made, outside every root, so no root's link leads back into the stage.

use std::env;
use std::fs;
use std::io;
use std::path::{Path, PathBuf};
use std::process::{Command, ExitCode};
use std::time::{SystemTime, UNIX_EPOCH};

const ROOTS_VAR: &str = "BUCKMINSTER_EXPORT_LINK_ROOTS";
const LLD_VAR: &str = "BUCKMINSTER_EXPORT_LINK_LLD";
const STAGES_VAR: &str = "BUCKMINSTER_EXPORT_LINK_STAGES";
const RESPONSE_FILE: &str = "link.rsp";

#[derive(Clone, Debug, PartialEq)]
struct Root {
    name: String,
    path: String,
}

/// Maps absolute paths under a root to the same path through that root's link in the stage.
struct Rewriter {
    // Longest first, so a root inside another (a target dir inside the checkout) wins.
    roots: Vec<Root>,
    // Windows paths compare whatever their case.
    case_insensitive: bool,
}

fn is_separator(c: char) -> bool {
    c == '/' || c == '\\'
}

fn chars_equal(a: char, b: char, case_insensitive: bool) -> bool {
    if is_separator(a) && is_separator(b) {
        return true;
    }
    if case_insensitive {
        return a.to_lowercase().eq(b.to_lowercase());
    }
    a == b
}

/// The rest of `path` after `root` (without the separator between them), when `path` is `root` or lies under it.
fn under<'a>(path: &'a str, root: &str, case_insensitive: bool) -> Option<&'a str> {
    let root = root.trim_end_matches(is_separator);
    let mut path_chars = path.char_indices();
    for root_char in root.chars() {
        let (_, path_char) = path_chars.next()?;
        if !chars_equal(path_char, root_char, case_insensitive) {
            return None;
        }
    }
    match path_chars.next() {
        None => Some(""),
        Some((index, c)) if is_separator(c) => Some(&path[index + c.len_utf8()..]),
        Some(_) => None,
    }
}

impl Rewriter {
    fn new(mut roots: Vec<Root>, case_insensitive: bool) -> Self {
        roots.sort_by(|a, b| {
            b.path
                .len()
                .cmp(&a.path.len())
                .then_with(|| a.name.cmp(&b.name))
        });
        Rewriter {
            roots,
            case_insensitive,
        }
    }

    /// `path` through its root's link, relative to the stage, or None when it lies under no root. A verbatim `\\?\` path (rustc can hand a canonicalized one to an MSVC-style linker) matches as its plain form.
    fn path(&self, path: &str) -> Option<String> {
        let unc;
        let path = if let Some(rest) = path.strip_prefix(r"\\?\UNC\") {
            unc = format!(r"\\{rest}");
            unc.as_str()
        } else {
            path.strip_prefix(r"\\?\").unwrap_or(path)
        };
        for root in &self.roots {
            if let Some(rest) = under(path, &root.path, self.case_insensitive) {
                if rest.is_empty() {
                    return Some(root.name.clone());
                }
                // Keep the separator the path uses.
                let separator = path[..path.len() - rest.len()]
                    .chars()
                    .next_back()
                    .unwrap_or('/');
                return Some(format!("{}{}{}", root.name, separator, rest));
            }
        }
        None
    }

    /// One linker argument rewritten: a path under a root, or an option whose value is one (`/LIBPATH:<path>`, `/OUT:<path>`). Anything else (MSVC's libraries come through LIB, not arguments) passes unchanged; the export's scan catches whatever still names the machine.
    fn arg(&self, arg: &str) -> String {
        if let Some(rewritten) = self.path(arg) {
            return rewritten;
        }
        if (arg.starts_with('/') || arg.starts_with('-'))
            && let Some(colon) = arg.find(':')
            && let Some(rewritten) = self.path(&arg[colon + 1..])
        {
            return format!("{}{}", &arg[..=colon], rewritten);
        }
        arg.to_string()
    }
}

fn parse_roots(text: &str) -> Result<Vec<Root>, String> {
    text.split('\x1f')
        .filter(|entry| !entry.is_empty())
        .map(|entry| match entry.split_once('=') {
            Some((name, path)) if !name.is_empty() && !path.is_empty() => Ok(Root {
                name: name.to_string(),
                path: path.to_string(),
            }),
            _ => Err(format!("{ROOTS_VAR} holds '{entry}', not name=path")),
        })
        .collect()
}

/// A response file's text: UTF-16LE after its byte-order mark (as rustc writes them for MSVC-style linkers), otherwise UTF-8, with or without its mark.
fn decode_response_file(bytes: &[u8]) -> Result<String, String> {
    if let Some(rest) = bytes.strip_prefix(&[0xFF, 0xFE]) {
        if rest.len() % 2 != 0 {
            return Err("a UTF-16 response file with an odd byte count".to_string());
        }
        let units: Vec<u16> = rest
            .chunks_exact(2)
            .map(|pair| u16::from_le_bytes([pair[0], pair[1]]))
            .collect();
        return String::from_utf16(&units)
            .map_err(|error| format!("a UTF-16 response file that doesn't decode: {error}"));
    }
    let rest = bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(bytes);
    String::from_utf8(rest.to_vec()).map_err(|error| {
        format!("a response file that is neither UTF-16 with a byte-order mark nor UTF-8: {error}")
    })
}

fn is_whitespace(c: char) -> bool {
    matches!(c, ' ' | '\t' | '\r' | '\n')
}

/// Splits a response file as lld-link reads it (LLVM's TokenizeWindowsCommandLine): whitespace separates arguments outside quotes; 2n backslashes before a quote are n backslashes and the quote toggles quoting, 2n+1 are n and a literal quote; other backslashes are literal; `""` inside quotes is a literal quote.
fn tokenize_windows(text: &str) -> Vec<String> {
    let chars: Vec<char> = text.chars().collect();
    let mut tokens = Vec::new();
    let mut index = 0;
    while index < chars.len() {
        while index < chars.len() && is_whitespace(chars[index]) {
            index += 1;
        }
        if index >= chars.len() {
            break;
        }
        let mut token = String::new();
        let mut quoted = false;
        while index < chars.len() {
            let c = chars[index];
            if !quoted && is_whitespace(c) {
                break;
            }
            if c == '\\' {
                let run = chars[index..]
                    .iter()
                    .take_while(|&&next| next == '\\')
                    .count();
                if chars.get(index + run) == Some(&'"') {
                    token.extend(std::iter::repeat_n('\\', run / 2));
                    if run % 2 == 1 {
                        token.push('"');
                        index += run + 1;
                    } else {
                        index += run;
                    }
                } else {
                    token.extend(std::iter::repeat_n('\\', run));
                    index += run;
                }
                continue;
            }
            if c == '"' {
                if quoted && chars.get(index + 1) == Some(&'"') {
                    token.push('"');
                    index += 2;
                } else {
                    quoted = !quoted;
                    index += 1;
                }
                continue;
            }
            token.push(c);
            index += 1;
        }
        tokens.push(token);
    }
    tokens
}

/// An argument quoted so tokenize_windows reads it back unchanged.
fn quote_windows(arg: &str) -> String {
    let mut quoted = String::from("\"");
    let mut backslashes = 0;
    for c in arg.chars() {
        if c == '\\' {
            backslashes += 1;
            continue;
        }
        if c == '"' {
            quoted.extend(std::iter::repeat_n('\\', backslashes * 2 + 1));
        } else {
            quoted.extend(std::iter::repeat_n('\\', backslashes));
        }
        backslashes = 0;
        quoted.push(c);
    }
    quoted.extend(std::iter::repeat_n('\\', backslashes * 2));
    quoted.push('"');
    quoted
}

/// The arguments with every `@file` replaced by the arguments it holds, nested ones included.
fn expand(
    args: Vec<String>,
    read: &dyn Fn(&str) -> Result<Vec<u8>, String>,
) -> Result<Vec<String>, String> {
    let mut expanded = Vec::new();
    for arg in args {
        match arg.strip_prefix('@') {
            Some(file) => {
                let text = decode_response_file(&read(file)?)
                    .map_err(|error| format!("{file}: {error}"))?;
                expanded.extend(expand(tokenize_windows(&text), read)?);
            }
            None => expanded.push(arg),
        }
    }
    Ok(expanded)
}

/// The arguments without the `-flavor <name>` rustc leads with when it treats the linker as an lld (`-C linker-flavor=lld-link`); this linker passes lld its own.
fn without_flavor(mut args: Vec<String>) -> Vec<String> {
    if args.first().map(String::as_str) == Some("-flavor") && args.len() >= 2 {
        args.drain(..2);
    }
    args
}

fn link_dir(link: &Path, target: &str) -> io::Result<()> {
    #[cfg(windows)]
    {
        // A junction, which needs neither admin rights nor developer mode (tools/lib/provision.py link_dir makes them the same way).
        let output = Command::new("cmd")
            .arg("/c")
            .arg("mklink")
            .arg("/J")
            .arg(link)
            .arg(target)
            .output()?;
        if !output.status.success() {
            return Err(io::Error::other(format!(
                "mklink /J {} {} failed: {}{}",
                link.display(),
                target,
                String::from_utf8_lossy(&output.stdout),
                String::from_utf8_lossy(&output.stderr)
            )));
        }
        Ok(())
    }
    #[cfg(not(windows))]
    {
        std::os::unix::fs::symlink(target, link)
    }
}

fn unlink_dir(link: &Path) -> io::Result<()> {
    // Removes the link itself, never what it leads to.
    #[cfg(windows)]
    {
        fs::remove_dir(link)
    }
    #[cfg(not(windows))]
    {
        fs::remove_file(link)
    }
}

fn required_var(name: &str) -> Result<String, String> {
    env::var(name).map_err(|error| match error {
        env::VarError::NotPresent => format!("{name} isn't set; this linker runs only under ./tool.bat export (tools/lib/buildtargets.py export_cargo)"),
        env::VarError::NotUnicode(value) => format!("{name} isn't Unicode: {value:?}"),
    })
}

fn link_in(stage: &Path, roots: &[Root], args: &[String], lld: &Path) -> Result<ExitCode, String> {
    for root in roots {
        link_dir(&stage.join(&root.name), &root.path)
            .map_err(|error| format!("can't link {} in the stage: {error}", root.path))?;
    }
    let response: String = args.iter().map(|arg| quote_windows(arg) + "\n").collect();
    fs::write(stage.join(RESPONSE_FILE), response)
        .map_err(|error| format!("can't write the response file: {error}"))?;
    let directory = lld
        .parent()
        .ok_or_else(|| format!("{LLD_VAR} names no folder"))?;
    let program = lld
        .file_name()
        .ok_or_else(|| format!("{LLD_VAR} names no file"))?;
    let path = env::join_paths(
        std::iter::once(directory.to_path_buf())
            .chain(env::split_paths(&env::var_os("PATH").unwrap_or_default())),
    )
    .map_err(|error| format!("can't build PATH: {error}"))?;
    // Found through PATH, so lld's own record of its path (the PDB's `exe`) is the bare name.
    let status = Command::new(program)
        .env("PATH", path)
        .current_dir(stage)
        .args(["-flavor", "link"])
        .arg(format!("@{RESPONSE_FILE}"))
        .arg("/pdbsourcepath:.")
        .status()
        .map_err(|error| format!("can't run {}: {error}", lld.display()))?;
    Ok(match status.code() {
        Some(0) => ExitCode::SUCCESS,
        Some(code) => ExitCode::from(u8::try_from(code).unwrap_or(1).max(1)),
        None => ExitCode::from(1),
    })
}

fn remove_stage(stage: &Path, roots: &[Root]) -> Vec<String> {
    let mut problems = Vec::new();
    for root in roots {
        let link = stage.join(&root.name);
        if fs::symlink_metadata(&link).is_ok()
            && let Err(error) = unlink_dir(&link)
        {
            problems.push(format!("can't remove the link {}: {error}", link.display()));
        }
    }
    let response = stage.join(RESPONSE_FILE);
    if response.exists()
        && let Err(error) = fs::remove_file(&response)
    {
        problems.push(format!("can't remove {}: {error}", response.display()));
    }
    if let Err(error) = fs::remove_dir(stage) {
        problems.push(format!(
            "can't remove the stage {}: {error}",
            stage.display()
        ));
    }
    problems
}

fn run() -> Result<ExitCode, String> {
    let roots = parse_roots(&required_var(ROOTS_VAR)?)?;
    let lld = PathBuf::from(required_var(LLD_VAR)?);
    let stages = PathBuf::from(required_var(STAGES_VAR)?);
    let args: Vec<String> = env::args_os()
        .skip(1)
        .map(|arg| {
            arg.into_string()
                .map_err(|arg| format!("an argument that isn't Unicode: {arg:?}"))
        })
        .collect::<Result<_, _>>()?;
    let args = without_flavor(args);
    let read = |file: &str| {
        fs::read(file).map_err(|error| format!("can't read the response file {file}: {error}"))
    };
    let rewriter = Rewriter::new(roots.clone(), cfg!(windows));
    let rewritten: Vec<String> = expand(args, &read)?
        .iter()
        .map(|arg| rewriter.arg(arg))
        .collect();
    fs::create_dir_all(&stages)
        .map_err(|error| format!("can't create {}: {error}", stages.display()))?;
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_err(|error| format!("the clock reads before 1970: {error}"))?
        .as_nanos();
    let stage = stages.join(format!("{}-{nanos}", std::process::id()));
    fs::create_dir(&stage)
        .map_err(|error| format!("can't create the stage {}: {error}", stage.display()))?;
    let result = link_in(&stage, &roots, &rewritten, &lld);
    for problem in remove_stage(&stage, &roots) {
        eprintln!("buckminster-export-link: warning: {problem}");
    }
    result
}

fn main() -> ExitCode {
    match run() {
        Ok(code) => code,
        Err(message) => {
            eprintln!("buckminster-export-link: {message}");
            ExitCode::from(1)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn windows_rewriter() -> Rewriter {
        Rewriter::new(
            vec![
                Root {
                    name: "checkout".into(),
                    path: r"C:\Users\Someone\werk\engine".into(),
                },
                Root {
                    name: "cargo".into(),
                    path: r"C:\Users\Someone\.cargo".into(),
                },
                Root {
                    name: "toolchain".into(),
                    path: r"C:\Users\Someone\.rustup\toolchains\1.0-x86_64-pc-windows-msvc".into(),
                },
                Root {
                    name: "target".into(),
                    path: r"C:\Users\Someone\werk\engine\src\target".into(),
                },
            ],
            true,
        )
    }

    #[buckminster_test_support::test]
    fn a_path_under_a_root_goes_through_its_link_longest_root_first() {
        let rewriter = windows_rewriter();
        assert_eq!(
            rewriter.arg(r"C:\Users\Someone\werk\engine\src\target\export\deps\liblog.rlib"),
            r"target\export\deps\liblog.rlib"
        );
        assert_eq!(
            rewriter.arg(r"C:\Users\Someone\werk\engine\src\core\lib.rs"),
            r"checkout\src\core\lib.rs"
        );
        assert_eq!(rewriter.arg(r"C:\Users\Someone\werk\engine"), "checkout");
    }

    #[buckminster_test_support::test]
    fn windows_roots_match_whatever_the_case_and_either_slash() {
        let rewriter = windows_rewriter();
        assert_eq!(
            rewriter.arg("c:/users/SOMEONE/.cargo/registry/x.lib"),
            "cargo/registry/x.lib"
        );
        assert_eq!(
            rewriter.arg(r"C:\Users\Someone\werk\engine\src\webgpu-sys\..\..\.tools\lib"),
            r"checkout\src\webgpu-sys\..\..\.tools\lib"
        );
        let posix = Rewriter::new(
            vec![Root {
                name: "home".into(),
                path: "/home/someone".into(),
            }],
            false,
        );
        assert_eq!(posix.arg("/HOME/someone/x"), "/HOME/someone/x");
        assert_eq!(posix.arg("/home/someone/x"), "home/x");
    }

    #[buckminster_test_support::test]
    fn verbatim_paths_match_as_their_plain_form() {
        let rewriter = windows_rewriter();
        assert_eq!(
            rewriter.arg(r"\\?\C:\Users\Someone\.cargo\x.lib"),
            r"cargo\x.lib"
        );
        assert_eq!(
            rewriter.arg(r"/LIBPATH:\\?\C:\Users\Someone\.cargo\lib"),
            r"/LIBPATH:cargo\lib"
        );
        let unc = Rewriter::new(
            vec![Root {
                name: "share".into(),
                path: r"\\server\share".into(),
            }],
            true,
        );
        assert_eq!(unc.arg(r"\\?\UNC\server\share\a.rlib"), r"share\a.rlib");
        assert_eq!(unc.arg(r"\\server\share\a.rlib"), r"share\a.rlib");
    }

    #[buckminster_test_support::test]
    fn a_longer_name_beside_a_root_isnt_under_it() {
        let rewriter = windows_rewriter();
        assert_eq!(
            rewriter.arg(r"C:\Users\Someone\.cargo-old\x"),
            r"C:\Users\Someone\.cargo-old\x"
        );
    }

    #[buckminster_test_support::test]
    fn option_values_are_rewritten() {
        let rewriter = windows_rewriter();
        for option in [
            "/LIBPATH:",
            "/NATVIS:",
            "/OUT:",
            "/DEF:",
            "/IMPLIB:",
            "-libpath:",
        ] {
            assert_eq!(
                rewriter.arg(&format!(r"{option}C:\Users\Someone\.cargo\lib")),
                format!(r"{option}cargo\lib")
            );
        }
    }

    #[buckminster_test_support::test]
    fn arguments_under_no_root_pass_unchanged() {
        let rewriter = windows_rewriter();
        for arg in [
            "/DLL",
            "/OPT:REF,ICF",
            "/defaultlib:msvcrt",
            r"C:\Program Files\Microsoft Visual Studio\msvcrt.lib",
            "/PDBALTPATH:%_PDB%",
        ] {
            assert_eq!(rewriter.arg(arg), arg);
        }
    }

    #[buckminster_test_support::test]
    fn quoting_round_trips_through_the_tokenizer() {
        let args = vec![
            r"C:\Program Files\x y\lib.rlib".to_string(),
            r"C:\dir\".to_string(),
            r#"say "hi""#.to_string(),
            r#"a\"b"#.to_string(),
            String::new(),
            "ünïcode".to_string(),
        ];
        let text: String = args.iter().map(|arg| quote_windows(arg) + "\n").collect();
        assert_eq!(tokenize_windows(&text), args);
    }

    #[buckminster_test_support::test]
    fn the_tokenizer_reads_rustcs_response_files() {
        // rustc quotes every argument and escapes only quotes, one per line.
        let text = "\"/NOLOGO\"\n\"C:\\Users\\Someone\\x y.rlib\"\n\"/OUT:C:\\out\\a.dll\"\n";
        assert_eq!(
            tokenize_windows(text),
            vec![
                "/NOLOGO",
                r"C:\Users\Someone\x y.rlib",
                r"/OUT:C:\out\a.dll"
            ]
        );
        assert_eq!(
            tokenize_windows(r#"plain "in ""quoted"" text" tail"#),
            vec!["plain", r#"in "quoted" text"#, "tail"]
        );
    }

    #[buckminster_test_support::test]
    fn response_files_decode_as_utf16_with_a_mark_or_utf8() {
        let text = "\"/OUT:C:\\ü\\a.dll\"\n";
        let mut utf16 = vec![0xFF, 0xFE];
        utf16.extend(text.encode_utf16().flat_map(u16::to_le_bytes));
        assert_eq!(decode_response_file(&utf16).unwrap(), text);
        assert_eq!(decode_response_file(text.as_bytes()).unwrap(), text);
        let mut marked = vec![0xEF, 0xBB, 0xBF];
        marked.extend(text.as_bytes());
        assert_eq!(decode_response_file(&marked).unwrap(), text);
        assert!(decode_response_file(&[0xFF, 0xFE, 0x41]).is_err());
    }

    #[buckminster_test_support::test]
    fn response_files_expand_in_place_nested_ones_included() {
        let read = |file: &str| match file {
            "outer.rsp" => Ok(b"\"/a\" \"@inner.rsp\" \"/c\"".to_vec()),
            "inner.rsp" => Ok(b"\"/b\"".to_vec()),
            _ => Err(format!("no {file}")),
        };
        assert_eq!(
            expand(vec!["/first".into(), "@outer.rsp".into()], &read).unwrap(),
            vec!["/first", "/a", "/b", "/c"]
        );
        assert!(expand(vec!["@missing.rsp".into()], &read).is_err());
    }

    #[buckminster_test_support::test]
    fn rustcs_leading_flavor_is_dropped() {
        assert_eq!(
            without_flavor(vec!["-flavor".into(), "link".into(), "/DLL".into()]),
            vec!["/DLL"]
        );
        assert_eq!(
            without_flavor(vec!["/DLL".into(), "-flavor".into()]),
            vec!["/DLL", "-flavor"]
        );
    }

    #[buckminster_test_support::test]
    fn roots_parse_from_the_environments_list() {
        assert_eq!(
            parse_roots("a=/x\x1fb=C:\\y z").unwrap(),
            vec![
                Root {
                    name: "a".into(),
                    path: "/x".into()
                },
                Root {
                    name: "b".into(),
                    path: r"C:\y z".into()
                }
            ]
        );
        assert!(parse_roots("nameless").is_err());
    }

    #[buckminster_test_support::test]
    fn a_stage_links_each_root_and_removes_only_its_links() {
        let temp = env::temp_dir().join(format!("export-link-test-{}", std::process::id()));
        let target = temp.join("target");
        fs::create_dir_all(target.join("inner")).unwrap();
        let stage = temp.join("stage");
        fs::create_dir(&stage).unwrap();
        let roots = vec![Root {
            name: "root".into(),
            path: target.to_str().unwrap().into(),
        }];
        link_dir(&stage.join("root"), &roots[0].path).unwrap();
        assert!(stage.join("root").join("inner").is_dir());
        fs::write(stage.join(RESPONSE_FILE), "x").unwrap();
        assert_eq!(remove_stage(&stage, &roots), Vec::<String>::new());
        assert!(!stage.exists());
        assert!(target.join("inner").is_dir());
        fs::remove_dir_all(&temp).unwrap();
    }
}
