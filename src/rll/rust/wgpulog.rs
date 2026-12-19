//! wgpu-native's own log, forwarded into the engine's. wgpu-native links its own copy of the `log` crate, so wgpu-core's warnings and wgpu-hal's backend messages (the Vulkan validation layer's and D3D12's debug layer's among them) reach nobody unless its log callback is set.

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

// Fires on whatever thread wgpu-native logs from, inside its own locks, so it only logs, which just queues a record (no C# runs at emit time).
unsafe extern "C" fn forward(
    level: wgn::WGPULogLevel,
    message: wg::WGPUStringView,
    _userdata: *mut c_void,
) {
    let outcome = catch_unwind(|| {
        let message = crate::render::string_view_owned(message);
        match level_from_wgpu(level) {
            Some(level) => log::log!(target: CATEGORY, level, "{message}"),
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
}
