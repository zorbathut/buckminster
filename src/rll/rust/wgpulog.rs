//! wgpu-native's own log, forwarded into the engine's. wgpu-native links its own copy of the `log` crate, so wgpu-core's warnings and wgpu-hal's backend messages (the Vulkan validation layer's and D3D12's debug layer's among them) reach nobody unless its log callback is set.

use std::cell::Cell;
use std::ffi::c_void;
use std::panic::catch_unwind;
use std::sync::Once;

use buckminster_webgpu_sys::webgpu as wg;
use buckminster_webgpu_sys::wgpu_native as wgn;

/// The category forwarded records carry: wgpu-native's callback gives a level and a message, not the module that logged it.
const CATEGORY: &str = "wgpu";

/// Installs the forwarder, once per process: wgpu-native's logger is process-global. Below Warn, wgpu-core's per-call chatter would bury everything else.
///
/// Call it before creating any instance: wgpu-hal asks the Vulkan validation layer for the severities this level lets through when the instance is created (Warn: errors and warnings, each failing a test), so an instance created first, or a level changed later, would hear a different set of the layer's messages.
pub(crate) fn install() {
    static INSTALLED: Once = Once::new();
    INSTALLED.call_once(|| unsafe {
        // vendor: webgpu.h has no logging; only wgpu-native's extension delivers its log.
        wgn::wgpuSetLogCallback(Some(forward), std::ptr::null_mut());
        wgn::wgpuSetLogLevel(wgn::WGPULogLevel_WGPULogLevel_Warn);
    });
}

/// The engine level a wgpu-native level forwards at, or None for one that isn't forwarded (Off, and anything unknown, which wgpuSetLogLevel never lets through).
fn level_from_wgpu(level: wgn::WGPULogLevel) -> Option<log::Level> {
    match level {
        wgn::WGPULogLevel_WGPULogLevel_Error => Some(log::Level::Error),
        wgn::WGPULogLevel_WGPULogLevel_Warn => Some(log::Level::Warn),
        wgn::WGPULogLevel_WGPULogLevel_Info => Some(log::Level::Info),
        wgn::WGPULogLevel_WGPULogLevel_Debug => Some(log::Level::Debug),
        wgn::WGPULogLevel_WGPULogLevel_Trace => Some(log::Level::Trace),
        _ => None,
    }
}

// What the Vulkan loader reports through the validation messenger on a machine with no Vulkan driver (GitHub's Windows runners, which render on D3D12): about the machine rather than the engine's GPU use, so it arrives at Info instead of failing every test there.
const LOADER_NO_DRIVER: [&str; 3] = [
    "Found no drivers",
    "Registry lookup failed to get ICD manifest files",
    "Registry lookup failed to get layer manifest files",
];

// What wgpu-core reports of every adapter short of full WebGPU, as two records. A phone made of software always is: the iOS Simulator, whatever Mac it runs on (no comparison samplers, cube array textures, base vertices or indirect draws), and the Android emulator (no 16-bit float packing in shaders), so there it arrives at Info. A real device's stays a warning. Using what's missing is still refused, loudly.
const DOWNLEVEL_ADAPTER: [&str; 2] = ["Missing downlevel flags: ", "DownlevelCapabilities {"];

/// Whether this is a phone made of software, which the simulator's builds are for alone, and the emulator's Android says of itself.
fn virtual_phone() -> bool {
    #[cfg(target_os = "android")]
    {
        // One of Android's system properties, so it never changes.
        static EMULATOR: std::sync::OnceLock<bool> = std::sync::OnceLock::new();
        *EMULATOR.get_or_init(|| {
            let mut value = [0u8; libc::PROP_VALUE_MAX as usize];
            // SAFETY: the name is NUL-terminated and the buffer is as long as a value may be.
            let length = unsafe {
                libc::__system_property_get(c"ro.boot.qemu".as_ptr(), value.as_mut_ptr().cast())
            };
            length == 1 && value[0] == b'1'
        })
    }
    #[cfg(not(target_os = "android"))]
    {
        cfg!(all(target_os = "ios", target_abi = "sim"))
    }
}

thread_local! {
    // Whether the last message wgpu-hal logged on this thread was a downgraded one. On purpose, a value carried from one callback into the next: wgpu-hal logs one messenger message as several records in a row on the calling thread, the message and then its tab-led objects, queues and command buffers, and those follow it down.
    static FOLLOWING_DOWNGRADED: Cell<bool> = const { Cell::new(false) };
}

/// The level a wgpu-native record of `level` is forwarded at: its own, except the Vulkan loader's no-driver reports with the records that belong to them, and on a virtual phone its adapter's shortfall, at Info at most.
fn forwarded_level(level: log::Level, message: &str) -> log::Level {
    let downgraded = if message.starts_with('\t') {
        FOLLOWING_DOWNGRADED.get()
    } else {
        let loader_no_driver = message.starts_with("GENERAL [Loader Message")
            && LOADER_NO_DRIVER
                .iter()
                .any(|report| message.contains(report));
        let virtual_adapter = virtual_phone()
            && DOWNLEVEL_ADAPTER
                .iter()
                .any(|report| message.starts_with(report));
        FOLLOWING_DOWNGRADED.set(loader_no_driver || virtual_adapter);
        loader_no_driver || virtual_adapter
    };
    if downgraded {
        level.max(log::Level::Info)
    } else {
        level
    }
}

// Fires on whatever thread wgpu-native logs from, inside its own locks, so it only logs, which just queues a record (no C# runs at emit time).
unsafe extern "C" fn forward(
    level: wgn::WGPULogLevel,
    message: wg::WGPUStringView,
    _userdata: *mut c_void,
) {
    let outcome = catch_unwind(|| {
        let message = crate::render::string_view_owned(message);
        match level_from_wgpu(level) {
            Some(level) => {
                log::log!(target: CATEGORY, forwarded_level(level, &message), "{message}")
            }
            None => {
                log::error!(target: CATEGORY, "wgpu-native logged at unknown level {level}: {message}")
            }
        }
    });
    if outcome.is_err() {
        eprintln!("[buckminster:wgpu] panic inside the wgpu-native log callback");
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn forward_text(level: wgn::WGPULogLevel, text: &str) {
        let view = wg::WGPUStringView {
            data: text.as_ptr().cast(),
            length: text.len(),
        };
        unsafe { forward(level, view, std::ptr::null_mut()) };
    }

    #[buckminster_test_support::test]
    fn records_arrive_under_wgpu_at_their_level() {
        log.expect(log::Level::Error, |record| {
            record.target == CATEGORY && record.message == "a layer error"
        });
        log.expect(log::Level::Warn, |record| {
            record.target == CATEGORY && record.message == "a layer warning"
        });
        log.expect(log::Level::Error, |record| {
            record.target == CATEGORY && record.message.contains("unknown level 77")
        });
        forward_text(wgn::WGPULogLevel_WGPULogLevel_Error, "a layer error");
        forward_text(wgn::WGPULogLevel_WGPULogLevel_Warn, "a layer warning");
        forward_text(
            wgn::WGPULogLevel_WGPULogLevel_Info,
            "chatter, below what fails a test",
        );
        forward_text(77, "a level wgpu-native doesn't have");
    }

    #[buckminster_test_support::test]
    fn an_adapter_short_of_webgpu_is_a_warning_except_a_virtual_phones() {
        for report in DOWNLEVEL_ADAPTER {
            if !virtual_phone() {
                log.expect(log::Level::Warn, move |record| {
                    record.message.starts_with(report)
                });
            }
            forward_text(wgn::WGPULogLevel_WGPULogLevel_Warn, report);
        }
    }

    #[buckminster_test_support::test]
    fn the_loaders_no_driver_reports_and_their_objects_arrive_below_warn() {
        log.expect(log::Level::Error, |record| {
            record.message.starts_with("VALIDATION")
        });
        log.expect(log::Level::Error, |record| {
            record.message.starts_with("\tobjects: (type: BUFFER")
        });
        forward_text(
            wgn::WGPULogLevel_WGPULogLevel_Error,
            "GENERAL [Loader Message (0x0)]\n\tvkCreateInstance: Found no drivers!",
        );
        forward_text(
            wgn::WGPULogLevel_WGPULogLevel_Error,
            "\tobjects: (type: INSTANCE, hndl: 0x1, name: ?)",
        );
        forward_text(
            wgn::WGPULogLevel_WGPULogLevel_Warn,
            "GENERAL [Loader Message (0x0)]\n\twindows_read_data_files_in_registry: Registry lookup failed to get layer manifest files.",
        );
        // A finding after them keeps its level, objects included.
        forward_text(
            wgn::WGPULogLevel_WGPULogLevel_Error,
            "VALIDATION [VUID-x (0x2)]\n\ta finding",
        );
        forward_text(
            wgn::WGPULogLevel_WGPULogLevel_Error,
            "\tobjects: (type: BUFFER, hndl: 0x3, name: ?)",
        );
    }
}
