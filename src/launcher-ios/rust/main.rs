//! An iOS app's executable: starts the .NET runtime the app carries and runs the project's Main in it, on this thread, the process's main one, where UIKit needs it. .NET's own launchers don't exist for iOS outside Microsoft's iOS SDK, so this does their part: it hands the runtime its assemblies, its native libraries' dir and the options in the published runtimeconfig.json, which the runtime doesn't read itself.
//!
//! What it runs is the output of `dotnet publish`, self-contained, in managed/ beside it. Nothing here but READY_TO_RUN_OFF is iOS's, so it builds everywhere. Its tests cover what it reads and refuses; only an app in the simulator starts a runtime with it.

use std::ffi::{CString, c_char, c_int, c_uint, c_void};
use std::path::{Path, PathBuf};
use std::ptr;

use serde::Deserialize;

const MANAGED_DIR: &str = "managed";
const RUNTIME_CONFIG_SUFFIX: &str = ".runtimeconfig.json";

// The framework's precompiled code for iOS is a separate library, which `dotnet publish` leaves out and without which the runtime aborts on the first assembly that names it. Read once, as the runtime starts.
const READY_TO_RUN_OFF: (&str, &str) = ("DOTNET_ReadyToRun", "0");

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct RuntimeConfig {
    runtime_options: RuntimeOptions,
}

#[derive(Deserialize, Default)]
#[serde(rename_all = "camelCase", default)]
struct RuntimeOptions {
    config_properties: serde_json::Map<String, serde_json::Value>,
}

/// What a published project needs to start.
struct Launch {
    assembly: PathBuf,
    runtime: PathBuf,
    properties: Vec<(String, String)>,
}

fn main() {
    if cfg!(target_os = "ios") {
        // SAFETY: nothing else runs yet that could read the environment.
        unsafe { std::env::set_var(READY_TO_RUN_OFF.0, READY_TO_RUN_OFF.1) };
    }
    let outcome = std::env::current_exe()
        .map_err(|error| format!("can't tell where the app is: {error}"))
        .and_then(|executable| plan(&executable.with_file_name(MANAGED_DIR)))
        .and_then(|launch| run(&launch, std::env::args().skip(1)));
    match outcome {
        Ok(code) => std::process::exit(code),
        Err(message) => {
            eprintln!("the app can't start: {message}");
            std::process::exit(1);
        }
    }
}

/// Reads what the published project in `managed` needs. Its one runtimeconfig.json names it.
fn plan(managed: &Path) -> Result<Launch, String> {
    let shown = managed.display();
    let mut names: Vec<String> = std::fs::read_dir(managed)
        .map_err(|error| format!("{shown} can't be read: {error}"))?
        .map(|entry| entry.map(|entry| entry.file_name().to_string_lossy().into_owned()))
        .collect::<Result<_, _>>()
        .map_err(|error| format!("{shown} can't be read: {error}"))?;
    names.sort();
    let mut projects = names
        .iter()
        .filter_map(|name| name.strip_suffix(RUNTIME_CONFIG_SUFFIX));
    let (Some(project), None) = (projects.next(), projects.next()) else {
        return Err(format!(
            "{shown} must hold exactly one *{RUNTIME_CONFIG_SUFFIX}, the project's"
        ));
    };
    let config = managed.join(format!("{project}{RUNTIME_CONFIG_SUFFIX}"));
    let text = std::fs::read_to_string(&config)
        .map_err(|error| format!("{} can't be read: {error}", config.display()))?;
    let config: RuntimeConfig = serde_json::from_str(&text)
        .map_err(|error| format!("{} can't be understood: {error}", config.display()))?;
    let runtime = managed.join(libloading::library_filename("coreclr"));
    if !runtime.is_file() {
        return Err(format!(
            "the .NET runtime is missing: there's no {}",
            runtime.display()
        ));
    }
    let assemblies: Vec<String> = names
        .iter()
        .filter(|name| name.ends_with(".dll"))
        .map(|name| managed.join(name).to_string_lossy().into_owned())
        .collect();
    let separator = if cfg!(windows) { ";" } else { ":" };
    // The runtime wants a trailing separator on both dirs.
    let dir = managed.join("").to_string_lossy().into_owned();
    let mut properties = vec![
        (
            "TRUSTED_PLATFORM_ASSEMBLIES".to_string(),
            assemblies.join(separator),
        ),
        ("NATIVE_DLL_SEARCH_DIRECTORIES".to_string(), dir.clone()),
        // Where a culture's resource assemblies are, each culture in a dir of its own.
        ("PLATFORM_RESOURCE_ROOTS".to_string(), dir.clone()),
        ("APP_CONTEXT_BASE_DIRECTORY".to_string(), dir),
    ];
    for (name, value) in config.runtime_options.config_properties {
        // As .NET's own launchers pass them: a string bare, a switch or a number as JSON writes it.
        let value = match value {
            serde_json::Value::String(text) => text,
            other => other.to_string(),
        };
        properties.push((name, value));
    }
    Ok(Launch {
        assembly: managed.join(format!("{project}.dll")),
        runtime,
        properties,
    })
}

type Initialize = unsafe extern "C" fn(
    *const c_char,
    *const c_char,
    c_int,
    *const *const c_char,
    *const *const c_char,
    *mut *mut c_void,
    *mut c_uint,
) -> c_int;
type ExecuteAssembly = unsafe extern "C" fn(
    *mut c_void,
    c_uint,
    c_int,
    *const *const c_char,
    *const c_char,
    *mut c_uint,
) -> c_int;

/// Runs the project's Main to its end and returns its exit code. The runtime is never shut down: the process ends right after.
fn run(launch: &Launch, args: impl Iterator<Item = String>) -> Result<c_int, String> {
    let c_string = |text: &str| CString::new(text).map_err(|_| format!("{text:?} holds a NUL"));
    let path = |path: &Path| c_string(&path.to_string_lossy());
    let names = launch
        .properties
        .iter()
        .map(|(name, _)| c_string(name))
        .collect::<Result<Vec<_>, _>>()?;
    let values = launch
        .properties
        .iter()
        .map(|(_, value)| c_string(value))
        .collect::<Result<Vec<_>, _>>()?;
    let args = args
        .map(|arg| c_string(&arg))
        .collect::<Result<Vec<_>, _>>()?;
    let pointers = |strings: &[CString]| -> Vec<*const c_char> {
        strings.iter().map(|text| text.as_ptr()).collect()
    };
    let assembly = path(&launch.assembly)?;

    // SAFETY: the library is the runtime the app carries, and these are its hosting functions' signatures (dotnet/runtime's coreclrhost.h).
    unsafe {
        let library = libloading::Library::new(&launch.runtime)
            .map_err(|error| format!("the .NET runtime can't be loaded: {error}"))?;
        let initialize = *library
            .get::<Initialize>(b"coreclr_initialize\0")
            .map_err(|error| format!("the .NET runtime has no coreclr_initialize: {error}"))?;
        let execute = *library
            .get::<ExecuteAssembly>(b"coreclr_execute_assembly\0")
            .map_err(|error| {
                format!("the .NET runtime has no coreclr_execute_assembly: {error}")
            })?;
        // Loaded for the rest of the process.
        std::mem::forget(library);

        let mut host = ptr::null_mut();
        let mut domain = 0;
        let started = initialize(
            assembly.as_ptr(),
            c"buckminster".as_ptr(),
            names.len() as c_int,
            pointers(&names).as_ptr(),
            pointers(&values).as_ptr(),
            &mut host,
            &mut domain,
        );
        if started < 0 {
            return Err(format!(
                "the .NET runtime failed to start ({started:#010x})"
            ));
        }
        let mut exit_code = 0;
        let ran = execute(
            host,
            domain,
            args.len() as c_int,
            pointers(&args).as_ptr(),
            assembly.as_ptr(),
            &mut exit_code,
        );
        if ran < 0 {
            return Err(format!(
                "{} couldn't be run ({ran:#010x})",
                launch.assembly.display()
            ));
        }
        Ok(exit_code as c_int)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn published(files: &[(&str, &str)]) -> tempfile::TempDir {
        let dir = tempfile::tempdir().expect("a temporary dir");
        for (name, text) in files {
            std::fs::write(dir.path().join(name), text).expect("writes");
        }
        dir
    }

    fn runtime() -> String {
        libloading::library_filename("coreclr")
            .to_string_lossy()
            .into_owned()
    }

    fn refusal(files: &[(&str, &str)]) -> String {
        match plan(published(files).path()) {
            Ok(_) => panic!("planned a launch"),
            Err(message) => message,
        }
    }

    #[buckminster_test_support::test]
    fn the_config_names_the_project_and_its_options_reach_the_runtime() {
        let dir = published(&[
            ("System.Runtime.dll", ""),
            ("My.Game.dll", ""),
            ("My.Game.pdb", ""),
            (&runtime(), ""),
            (
                "My.Game.runtimeconfig.json",
                r#"{"runtimeOptions": {"tfm": "net11.0", "configProperties": {"Text": "a \"b\"", "Switch": false, "Number": 3}}}"#,
            ),
        ]);
        let launch = plan(dir.path()).expect("plans");
        assert_eq!(launch.assembly, dir.path().join("My.Game.dll"));
        let value = |name: &str| {
            launch
                .properties
                .iter()
                .find(|(key, _)| key == name)
                .map(|(_, value)| value.as_str())
                .unwrap_or_else(|| panic!("no {name}"))
        };
        assert_eq!(value("Text"), "a \"b\"");
        assert_eq!(value("Switch"), "false");
        assert_eq!(value("Number"), "3");
        let assemblies = value("TRUSTED_PLATFORM_ASSEMBLIES");
        assert!(assemblies.contains("My.Game.dll") && assemblies.contains("System.Runtime.dll"));
        assert!(!assemblies.contains(".pdb"));
    }

    #[buckminster_test_support::test]
    fn what_an_app_lacks_is_named() {
        let config = ("A.runtimeconfig.json", r#"{"runtimeOptions": {}}"#);
        assert!(refusal(&[config]).contains(&runtime()));
        assert!(refusal(&[]).contains(RUNTIME_CONFIG_SUFFIX));
        assert!(refusal(&[config, ("B.runtimeconfig.json", "{}")]).contains(RUNTIME_CONFIG_SUFFIX));
        assert!(refusal(&[("A.runtimeconfig.json", "{")]).contains("A.runtimeconfig.json"));
    }
}
