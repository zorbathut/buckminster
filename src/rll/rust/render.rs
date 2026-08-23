//! Per-demesne WebGPU initialization: the async Create/pump/Ready state machine the foundation decision mandates. `render_init_start` kicks off the adapter request; `render_pump` processes completions and advances adapter -> device -> Ready; readiness is per-demesne state the caller polls. Nothing here ever blocks on the GPU -- the browser can't, so desktop doesn't either.
//!
//! Callback discipline: every request uses WGPUCallbackMode_AllowProcessEvents, so completion callbacks fire only inside wgpuInstanceProcessEvents, on the pumping thread, while the pump body holds the demesne's own mutex. Callbacks therefore never touch the demesne -- they write into the dedicated completion slot (a leaf mutex, never held while calling anything) and return. The two callbacks webgpu.h gives no mode (uncaptured-error, device-lost) may fire from any thread at any time; they only route into `log::`, which the buffered log pipeline makes thread-safe by design.

use std::ffi::c_void;
use std::panic::catch_unwind;
use std::ptr;
use std::sync::{Arc, Mutex};

use buckminster_core::demesne::with_demesne;
use buckminster_core::ffi::{FfiError, buckminster_export};
use buckminster_core::handle;
use buckminster_core::rid::{Rid, RidAllocator};
use buckminster_webgpu_sys::webgpu as wg;

const SLOT_POISON: &str = "render completion slot poisoned: a panic escaped a completion callback";

// The demesne's render residency: the child-object registries plus the device chain. Field order is drop order and drop order is teardown order -- load-bearing: child entries release their GPU objects (surfaces also their native-window keep-alives) before `core` releases the device chain.
pub(crate) struct RenderState {
    pub(crate) encoders: RidAllocator<crate::handle::Encoder, crate::resource::EncoderEntry>,
    pub(crate) textures: RidAllocator<crate::handle::Texture, crate::resource::TextureEntry>,
    pub(crate) surfaces: RidAllocator<crate::handle::Surface, crate::surface::SurfaceEntry>,
    core: RenderCore,
}

// Raw wgpu object handles are plain pointers, so Send doesn't derive; wgpu-native's objects are internally synchronized (wgpu's own Rust API exposes the same objects as Send+Sync), and the demesne destroy semantics may drop this state on the destroying thread, so Send is both required and sound. (RenderState itself derives Send once this and the entry types carry it.)
struct RenderCore {
    stage: Stage,
    completions: Arc<Mutex<Completions>>,
    instance: wg::WGPUInstance,
}
unsafe impl Send for RenderCore {}

impl RenderState {
    fn new(
        stage: Stage,
        completions: Arc<Mutex<Completions>>,
        instance: wg::WGPUInstance,
    ) -> RenderState {
        RenderState {
            encoders: RidAllocator::new("rll::encoders"),
            textures: RidAllocator::new("rll::textures"),
            surfaces: RidAllocator::new("rll::surfaces"),
            core: RenderCore {
                stage,
                completions,
                instance,
            },
        }
    }

    // The adapter/device/queue triple, present exactly when init reached Ready; resource and surface bodies gate on it (the adapter is what surface capability queries need).
    pub(crate) fn ready(&self) -> Option<(wg::WGPUAdapter, wg::WGPUDevice, wg::WGPUQueue)> {
        match self.core.stage {
            Stage::Ready {
                adapter,
                device,
                queue,
            } => Some((adapter, device, queue)),
            _ => None,
        }
    }
}

// The render slot's typed view. None when init was never started; the foreign-type expect can only fire if something other than the RLL populated the slot.
pub(crate) fn state_mut(
    demesne: &mut buckminster_core::demesne::Demesne,
) -> Option<&mut RenderState> {
    demesne.render.as_mut().map(|slot| {
        slot.downcast_mut::<RenderState>()
            .expect("the demesne render slot holds a foreign type; only the RLL may populate it")
    })
}

// Per-call context handed to child-object method bodies by the generated wrappers: copies of what the parent state provides (the demesne rid for log messages, the readiness triple, the instance) -- never borrows, with the one deliberate exception of EncoderCtx's sibling-registry reference, a split borrow of disjoint RenderState fields that lets an encoder body resolve a texture while its wrapper holds the encoder registry mutably.
pub(crate) struct SurfaceCtx {
    pub(crate) demesne: Rid<handle::Demesne>,
    pub(crate) ready: Option<(wg::WGPUAdapter, wg::WGPUDevice, wg::WGPUQueue)>,
    pub(crate) instance: wg::WGPUInstance,
}

pub(crate) struct TextureCtx {
    pub(crate) demesne: Rid<handle::Demesne>,
    pub(crate) ready: Option<(wg::WGPUAdapter, wg::WGPUDevice, wg::WGPUQueue)>,
    pub(crate) instance: wg::WGPUInstance,
}

pub(crate) struct EncoderCtx<'a> {
    pub(crate) demesne: Rid<handle::Demesne>,
    pub(crate) ready: Option<(wg::WGPUAdapter, wg::WGPUDevice, wg::WGPUQueue)>,
    pub(crate) textures: &'a RidAllocator<crate::handle::Texture, crate::resource::TextureEntry>,
}

// The child accessors the generated wrappers name: given the demesne, its registry for one child type plus that type's ctx, or None exactly when render init was never started (the wrapper's no-render-state branch).
pub(crate) fn surface_children(
    demesne: Rid<handle::Demesne>,
    d: &mut buckminster_core::demesne::Demesne,
) -> Option<(
    &mut RidAllocator<crate::handle::Surface, crate::surface::SurfaceEntry>,
    SurfaceCtx,
)> {
    let state = state_mut(d)?;
    let ctx = SurfaceCtx {
        demesne,
        ready: state.ready(),
        instance: state.core.instance,
    };
    Some((&mut state.surfaces, ctx))
}

pub(crate) fn texture_children(
    demesne: Rid<handle::Demesne>,
    d: &mut buckminster_core::demesne::Demesne,
) -> Option<(
    &mut RidAllocator<crate::handle::Texture, crate::resource::TextureEntry>,
    TextureCtx,
)> {
    let state = state_mut(d)?;
    let ctx = TextureCtx {
        demesne,
        ready: state.ready(),
        instance: state.core.instance,
    };
    Some((&mut state.textures, ctx))
}

pub(crate) fn encoder_children<'a>(
    demesne: Rid<handle::Demesne>,
    d: &'a mut buckminster_core::demesne::Demesne,
) -> Option<(
    &'a mut RidAllocator<crate::handle::Encoder, crate::resource::EncoderEntry>,
    EncoderCtx<'a>,
)> {
    let state = state_mut(d)?;
    let ready = state.ready();
    let RenderState {
        encoders, textures, ..
    } = state;
    Some((
        encoders,
        EncoderCtx {
            demesne,
            ready,
            textures,
        },
    ))
}

// Copy so match arms and Drop can read variants out of borrowed state; every payload is a raw wgpu handle.
#[derive(Clone, Copy)]
enum Stage {
    RequestingAdapter,
    RequestingDevice {
        adapter: wg::WGPUAdapter,
    },
    Ready {
        adapter: wg::WGPUAdapter,
        device: wg::WGPUDevice,
        queue: wg::WGPUQueue,
    },
    Failed,
}

#[derive(Default)]
struct Completions {
    adapter: Option<(wg::WGPURequestAdapterStatus, wg::WGPUAdapter, String)>,
    device: Option<(wg::WGPURequestDeviceStatus, wg::WGPUDevice, String)>,
}
// Same justification as RenderState: the payloads are raw wgpu handles, internally synchronized by the provider.
unsafe impl Send for Completions {}

// Runs after the child registries dropped (RenderState's field order), so every child entry already released its GPU objects; the device chain goes in reverse acquisition order.
impl Drop for RenderCore {
    fn drop(&mut self) {
        // Releasing the instance with a request still in flight is the provider's cancellation path; the completion slot's Arc accounting tolerates the callback firing during release or never (see the callback comment).
        unsafe {
            match self.stage {
                Stage::Ready {
                    adapter,
                    device,
                    queue,
                } => {
                    wg::wgpuQueueRelease(queue);
                    wg::wgpuDeviceRelease(device);
                    wg::wgpuAdapterRelease(adapter);
                }
                Stage::RequestingDevice { adapter } => {
                    wg::wgpuAdapterRelease(adapter);
                }
                Stage::RequestingAdapter | Stage::Failed => {}
            }
            if !self.instance.is_null() {
                wg::wgpuInstanceRelease(self.instance);
            }
            // A completion no pump ever consumed still carries a provider reference (a real adapter arriving after an injected failure, or cancellation-at-release delivering the resolved object): drain the slot AFTER the instance release so cancellation callbacks have fired, and release what they delivered. A poisoned slot leaks the handles instead -- containment already failed there, and a panic inside Drop risks a double-panic abort.
            match self.completions.lock() {
                Ok(mut completions) => {
                    if let Some((status, adapter, _message)) = completions.adapter.take()
                        && status == wg::WGPURequestAdapterStatus_WGPURequestAdapterStatus_Success
                        && !adapter.is_null()
                    {
                        wg::wgpuAdapterRelease(adapter);
                    }
                    if let Some((status, device, _message)) = completions.device.take()
                        && status == wg::WGPURequestDeviceStatus_WGPURequestDeviceStatus_Success
                        && !device.is_null()
                    {
                        wg::wgpuDeviceRelease(device);
                    }
                }
                Err(_poisoned) => {
                    eprintln!(
                        "[buckminster:render] completion slot poisoned during teardown; leaking any undelivered completion rather than aborting"
                    );
                }
            }
        }
    }
}

// webgpu.h string views are only valid for the duration of the call that passes them; this copies one out. {null, WGPU_STRLEN} is the null value; WGPU_STRLEN length means nul-terminated; otherwise the length is explicit.
pub(crate) fn string_view_owned(view: wg::WGPUStringView) -> String {
    if view.data.is_null() {
        return String::new();
    }
    let bytes = if view.length == wg::WGPU_STRLEN as usize {
        unsafe { std::ffi::CStr::from_ptr(view.data) }.to_bytes()
    } else {
        unsafe { std::slice::from_raw_parts(view.data.cast::<u8>(), view.length) }
    };
    String::from_utf8_lossy(bytes).into_owned()
}

fn null_string_view() -> wg::WGPUStringView {
    wg::WGPUStringView {
        data: ptr::null(),
        length: wg::WGPU_STRLEN as usize,
    }
}

// Completion callbacks are exactly-once (AllowProcessEvents: they fire inside wgpuInstanceProcessEvents on the pumping thread, or during instance release as cancellation). Arc::from_raw consumes the +1 the request's into_raw took, balancing the count on whichever firing happens; a callback the provider never fires leaks that one +1 -- bounded, and demesne teardown drops the state behind it regardless. catch_unwind because a panic unwinding out of an extern "C" fn is an immediate abort; there is nothing safe to do from a C frame but shout to stderr.
unsafe extern "C" fn adapter_request_done(
    status: wg::WGPURequestAdapterStatus,
    adapter: wg::WGPUAdapter,
    message: wg::WGPUStringView,
    userdata1: *mut c_void,
    _userdata2: *mut c_void,
) {
    let outcome = catch_unwind(|| {
        let completions = unsafe { Arc::from_raw(userdata1.cast::<Mutex<Completions>>()) };
        let message = string_view_owned(message);
        completions.lock().expect(SLOT_POISON).adapter = Some((status, adapter, message));
    });
    if outcome.is_err() {
        eprintln!(
            "[buckminster:render] panic inside the adapter completion callback; render initialization state is suspect"
        );
    }
}

unsafe extern "C" fn device_request_done(
    status: wg::WGPURequestDeviceStatus,
    device: wg::WGPUDevice,
    message: wg::WGPUStringView,
    userdata1: *mut c_void,
    _userdata2: *mut c_void,
) {
    let outcome = catch_unwind(|| {
        let completions = unsafe { Arc::from_raw(userdata1.cast::<Mutex<Completions>>()) };
        let message = string_view_owned(message);
        completions.lock().expect(SLOT_POISON).device = Some((status, device, message));
    });
    if outcome.is_err() {
        eprintln!(
            "[buckminster:render] panic inside the device completion callback; render initialization state is suspect"
        );
    }
}

// webgpu.h gives these two no callback mode: they may fire from any thread at any time, so they must only do what is thread-safe from anywhere -- and the buffered log pipeline is exactly that (records are formatted then queued; no C# runs at emit time). The demesne's raw handle rides in userdata so the record names its owner.
unsafe extern "C" fn uncaptured_error(
    _device: *const wg::WGPUDevice,
    kind: wg::WGPUErrorType,
    message: wg::WGPUStringView,
    userdata1: *mut c_void,
    _userdata2: *mut c_void,
) {
    let outcome = catch_unwind(|| {
        let message = string_view_owned(message);
        log::error!(
            "uncaptured WebGPU error on demesne {:#x} (type {kind}): {message}",
            userdata1 as usize
        );
    });
    if outcome.is_err() {
        eprintln!("[buckminster:render] panic inside the uncaptured-error callback");
    }
}

unsafe extern "C" fn device_lost(
    _device: *const wg::WGPUDevice,
    reason: wg::WGPUDeviceLostReason,
    message: wg::WGPUStringView,
    userdata1: *mut c_void,
    _userdata2: *mut c_void,
) {
    let outcome = catch_unwind(|| {
        let message = string_view_owned(message);
        log::error!(
            "WebGPU device lost on demesne {:#x} (reason {reason}): {message}",
            userdata1 as usize
        );
    });
    if outcome.is_err() {
        eprintln!("[buckminster:render] panic inside the device-lost callback");
    }
}

/// Starts this demesne's WebGPU initialization. Completion is asynchronous by design (browser adapter/device requests only resolve after control returns to the event loop): poll `render_pump` until it reports ready.
#[buckminster_export]
pub(crate) fn render_init_start(demesne: Rid<handle::Demesne>) -> Result<(), FfiError> {
    with_demesne(demesne, |d| {
        if d.render.is_some() {
            // Fail-soft (errors are bugs; the log is the diagnostic): misuse logs and no-ops rather than growing an error taxonomy.
            log::error!(
                "render_init_start: render initialization already started on demesne {:#x}; ignoring",
                demesne.raw()
            );
            return Ok(());
        }
        let completions = Arc::new(Mutex::new(Completions::default()));
        let instance = unsafe { wg::wgpuCreateInstance(ptr::null()) };
        if instance.is_null() {
            log::error!(
                "render_init_start: wgpuCreateInstance returned null on demesne {:#x}; render initialization failed",
                demesne.raw()
            );
            d.render = Some(Box::new(RenderState::new(
                Stage::Failed,
                completions,
                instance,
            )));
            return Ok(());
        }
        let callback_info = wg::WGPURequestAdapterCallbackInfo {
            nextInChain: ptr::null_mut(),
            mode: wg::WGPUCallbackMode_WGPUCallbackMode_AllowProcessEvents,
            callback: Some(adapter_request_done),
            userdata1: Arc::into_raw(Arc::clone(&completions))
                .cast_mut()
                .cast::<c_void>(),
            userdata2: ptr::null_mut(),
        };
        // The returned future is only needed for wgpuInstanceWaitAny, which this crate never uses (ProcessEvents is the one pump shape both providers share).
        let _future =
            unsafe { wg::wgpuInstanceRequestAdapter(instance, ptr::null(), callback_info) };
        d.render = Some(Box::new(RenderState::new(
            Stage::RequestingAdapter,
            completions,
            instance,
        )));
        Ok(())
    })
}

/// Pumps this demesne's asynchronous render work: fires completed WebGPU callbacks and advances initialization. `ready` reports the device is up; `failed` reports initialization can never complete (the log carries the diagnosis, including the never-started case).
#[buckminster_export(ret_names(ready, failed))]
pub(crate) fn render_pump(demesne: Rid<handle::Demesne>) -> Result<(bool, bool), FfiError> {
    with_demesne(demesne, |d| {
        let raw = demesne.raw();
        let Some(state) = state_mut(d) else {
            log::error!("render_pump: render initialization was never started on demesne {raw:#x}");
            return Ok((false, true));
        };
        if !state.core.instance.is_null() {
            unsafe { wg::wgpuInstanceProcessEvents(state.core.instance) };
        }
        advance(&mut state.core, raw);
        Ok(match state.core.stage {
            Stage::Ready { .. } => (true, false),
            Stage::Failed => (false, true),
            Stage::RequestingAdapter | Stage::RequestingDevice { .. } => (false, false),
        })
    })
}

// One state-machine step per pump: adapter completion kicks the device request (whose callback can only fire inside a LATER ProcessEvents, per AllowProcessEvents); device completion reaches Ready. Split from render_pump so tests can drive the machine with injected completions.
fn advance(core: &mut RenderCore, demesne_raw: u64) {
    match core.stage {
        Stage::RequestingAdapter => {
            let Some((status, adapter, message)) =
                core.completions.lock().expect(SLOT_POISON).adapter.take()
            else {
                return;
            };
            if status != wg::WGPURequestAdapterStatus_WGPURequestAdapterStatus_Success {
                log::error!(
                    "render init failed on demesne {demesne_raw:#x}: adapter request ended with status {status}: {message}"
                );
                core.stage = Stage::Failed;
                return;
            }
            let descriptor = wg::WGPUDeviceDescriptor {
                nextInChain: ptr::null_mut(),
                label: null_string_view(),
                requiredFeatureCount: 0,
                requiredFeatures: ptr::null(),
                requiredLimits: ptr::null(),
                defaultQueue: wg::WGPUQueueDescriptor {
                    nextInChain: ptr::null_mut(),
                    label: null_string_view(),
                },
                deviceLostCallbackInfo: wg::WGPUDeviceLostCallbackInfo {
                    nextInChain: ptr::null_mut(),
                    mode: wg::WGPUCallbackMode_WGPUCallbackMode_AllowProcessEvents,
                    callback: Some(device_lost),
                    userdata1: demesne_raw as usize as *mut c_void,
                    userdata2: ptr::null_mut(),
                },
                uncapturedErrorCallbackInfo: wg::WGPUUncapturedErrorCallbackInfo {
                    nextInChain: ptr::null_mut(),
                    callback: Some(uncaptured_error),
                    userdata1: demesne_raw as usize as *mut c_void,
                    userdata2: ptr::null_mut(),
                },
            };
            let callback_info = wg::WGPURequestDeviceCallbackInfo {
                nextInChain: ptr::null_mut(),
                mode: wg::WGPUCallbackMode_WGPUCallbackMode_AllowProcessEvents,
                callback: Some(device_request_done),
                userdata1: Arc::into_raw(Arc::clone(&core.completions))
                    .cast_mut()
                    .cast::<c_void>(),
                userdata2: ptr::null_mut(),
            };
            let _future =
                unsafe { wg::wgpuAdapterRequestDevice(adapter, &descriptor, callback_info) };
            core.stage = Stage::RequestingDevice { adapter };
        }
        Stage::RequestingDevice { adapter } => {
            let Some((status, device, message)) =
                core.completions.lock().expect(SLOT_POISON).device.take()
            else {
                return;
            };
            if status != wg::WGPURequestDeviceStatus_WGPURequestDeviceStatus_Success {
                log::error!(
                    "render init failed on demesne {demesne_raw:#x}: device request ended with status {status}: {message}"
                );
                unsafe { wg::wgpuAdapterRelease(adapter) };
                core.stage = Stage::Failed;
                return;
            }
            let queue = unsafe { wg::wgpuDeviceGetQueue(device) };
            core.stage = Stage::Ready {
                adapter,
                device,
                queue,
            };
        }
        Stage::Ready { .. } | Stage::Failed => {}
    }
}

// Native-only like the other thread-using suites; the run needs a WebGPU adapter (real driver or lavapipe -- CI installs mesa-vulkan-drivers).
#[cfg(test)]
#[cfg(not(target_os = "emscripten"))]
mod tests {
    use buckminster_core::demesne::{demesne_create, demesne_destroy};

    use super::*;

    fn ok<T>(result: Result<T, FfiError>, what: &str) -> T {
        match result {
            Ok(value) => value,
            Err(error) => panic!("{what}: {}", error.message),
        }
    }

    // The whole machine against the real provider: init must reach Ready within a bounded number of pumps, never blocking any single call.
    #[test]
    fn init_reaches_ready_within_bounded_pumps() {
        let demesne = ok(demesne_create(), "demesne create failed");
        ok(render_init_start(demesne), "init start failed");
        let mut pumps = 0;
        loop {
            let (ready, failed) = ok(render_pump(demesne), "pump failed");
            assert!(
                !failed,
                "render init reported failure (the stderr echo above has the provider's message)"
            );
            if ready {
                break;
            }
            pumps += 1;
            assert!(
                pumps < 1000,
                "render init never became ready after {pumps} pumps"
            );
        }
        // Ready is stable: further pumps keep reporting it.
        let (ready, failed) = ok(render_pump(demesne), "post-ready pump failed");
        assert!(ready && !failed);
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    // The Failed path, deterministically: inject a failed adapter completion into the real machine rather than hoping a provider misbehaves on cue.
    #[test]
    fn injected_adapter_failure_reports_failed_and_stays_failed() {
        let demesne = ok(demesne_create(), "demesne create failed");
        ok(render_init_start(demesne), "init start failed");
        ok(
            with_demesne(demesne, |d| {
                let state = d
                    .render
                    .as_mut()
                    .expect("init_start populated the slot")
                    .downcast_mut::<RenderState>()
                    .expect("the slot holds RenderState");
                state.core.completions.lock().expect(SLOT_POISON).adapter = Some((
                    wg::WGPURequestAdapterStatus_WGPURequestAdapterStatus_Error,
                    ptr::null_mut(),
                    String::from("injected failure"),
                ));
                Ok(())
            }),
            "injection failed",
        );
        let (ready, failed) = ok(render_pump(demesne), "pump failed");
        assert!(
            !ready && failed,
            "an injected adapter failure must report failed"
        );
        let (ready, failed) = ok(render_pump(demesne), "second pump failed");
        assert!(!ready && failed, "failure is permanent");
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    // Destroy with requests still in flight: must neither hang nor crash (the provider's cancellation path runs during instance release).
    #[test]
    fn destroy_mid_init_is_clean() {
        let demesne = ok(demesne_create(), "demesne create failed");
        ok(render_init_start(demesne), "init start failed");
        ok(demesne_destroy(demesne), "destroy mid-init failed");
    }

    // Pump before init: fail-soft, reported as failed (the log record carries the why), never an exception-shaped error.
    #[test]
    fn pump_before_init_reports_failed() {
        let demesne = ok(demesne_create(), "demesne create failed");
        let (ready, failed) = ok(render_pump(demesne), "pump failed");
        assert!(!ready && failed);
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }
}
