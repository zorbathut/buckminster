//! Per-demesne WebGPU initialization as an async state machine: `render_init_start` requests the adapter, and `render_pump` processes completions and advances adapter -> device -> Ready. Nothing here blocks on the GPU: the browser can't, so desktop doesn't either.
//!
//! Callback discipline: every request uses AllowProcessEvents, so completions fire only inside wgpuInstanceProcessEvents, on the pumping thread, while the pump holds the demesne mutex. Callbacks therefore never touch the demesne; they write into the completion slot (a leaf mutex) and return. Uncaptured-error (modeless) and device-lost (which also fires on device release) may fire from any thread at any time and only call `log::`, which is thread-safe.

use std::ffi::c_void;
use std::panic::catch_unwind;
use std::ptr;
use std::sync::{Arc, Mutex};

use buckminster_core::demesne::with_demesne;
use buckminster_core::ffi::{FfiError, buckminster_enum, buckminster_export};
use buckminster_core::handle;
use buckminster_core::rid::{Rid, RidAllocator};
use buckminster_webgpu_sys::webgpu as wg;

const SLOT_POISON: &str = "render completion slot poisoned: a panic escaped a completion callback";
pub(crate) const LIVE_CHILD_IMPLIES_READY: &str = "a live render child implies Stage::Ready, which is terminal; a future device-lost transition out of Ready must revisit every method that relies on this";

/// Where a demesne's render initialization stands, as each pump reports it.
#[buckminster_enum(public)]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum RenderInitStatus {
    /// Initialization is in flight: keep pumping.
    Pending = 0,
    /// The device is up. Terminal: further pumps keep reporting it.
    Ready = 1,
    /// Initialization can never complete, including when it was never started. Terminal; the log has the reason.
    Failed = 2,
}

// Field order is teardown order: child entries release their GPU objects (and surfaces their windows) before `core` releases the device chain.
pub(crate) struct RenderState {
    pub(crate) encoders: RidAllocator<crate::handle::Encoder, crate::resource::EncoderEntry>,
    pub(crate) textures: RidAllocator<crate::handle::Texture, crate::resource::TextureEntry>,
    pub(crate) surfaces: RidAllocator<crate::handle::Surface, crate::surface::SurfaceEntry>,
    core: RenderCore,
}

// Raw wgpu handles are plain pointers, so Send doesn't derive; RenderState derives it once this and the entry types carry it. Send is sound: wgpu-native's objects are internally synchronized (wgpu's Rust API exposes them as Send+Sync). It is required because demesne destroy may drop this state on another thread.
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

    // Present exactly when init reached Ready. The adapter is for surface capability queries.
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

// None when init was never started.
pub(crate) fn state_mut(
    demesne: &mut buckminster_core::demesne::Demesne,
) -> Option<&mut RenderState> {
    demesne.render.as_mut().map(|slot| {
        slot.downcast_mut::<RenderState>()
            .expect("the demesne render slot holds a foreign type; only the RLL may populate it")
    })
}

// Per-call contexts for child method bodies: copies, never borrows, except EncoderCtx's textures, a split borrow that lets an encoder body resolve a texture while its wrapper holds the encoder registry mutably.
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

// Child accessors named by the generated wrappers: a child type's registry plus its ctx, or None when render init was never started.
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

// Copy so match arms and Drop can read variants out of borrowed state.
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
// Raw wgpu handles; same justification as RenderCore.
unsafe impl Send for Completions {}

// Runs after the child registries dropped; the device chain goes in reverse acquisition order.
impl Drop for RenderCore {
    fn drop(&mut self) {
        // Releasing the instance with a request in flight is the provider's cancellation path; the slot's Arc accounting tolerates the callback firing during release or never (see the callback comment).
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
            // An unconsumed completion still carries a provider reference; drain the slot after the instance release so cancellation callbacks have fired. A poisoned slot leaks instead, since a panic inside Drop risks a double-panic abort.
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

// String views are valid only during the call that passes them. WGPU_STRLEN length means nul-terminated.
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

// Completion callbacks fire exactly once (inside ProcessEvents, or during instance release as cancellation), and Arc::from_raw consumes the +1 the request's into_raw took. A callback the provider never fires leaks that one +1, which is bounded. catch_unwind because unwinding out of an extern "C" fn aborts; from a C frame the only safe report is stderr.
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

// These may fire from any thread at any time (uncaptured-error is modeless; device-lost also fires on device release), so they only log, which just queues a record (no C# runs at emit time). userdata carries the demesne's raw handle for the message.
unsafe extern "C" fn uncaptured_error(
    _device: *const wg::WGPUDevice,
    kind: wg::WGPUErrorType,
    message: wg::WGPUStringView,
    userdata1: *mut c_void,
    _userdata2: *mut c_void,
) {
    let outcome = catch_unwind(|| {
        let message = string_view_owned(message);
        // A validation error means the engine issued an invalid command; out-of-memory is resource exhaustion, nobody's bug; the other kinds are the provider's.
        let fault = if kind == wg::WGPUErrorType_WGPUErrorType_Validation {
            "an engine bug"
        } else if kind == wg::WGPUErrorType_WGPUErrorType_OutOfMemory {
            "resource exhaustion"
        } else {
            "a provider fault"
        };
        log::error!(
            "uncaptured WebGPU error on demesne {:#x} (type {kind}, {fault}): {message}",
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

/// Starts this demesne's WebGPU initialization. Completion is asynchronous because browser requests only resolve after control returns to the event loop: poll `render_pump` until it reports `Ready`.
#[buckminster_export]
pub(crate) fn render_init_start(demesne: Rid<handle::Demesne>) -> Result<(), FfiError> {
    with_demesne(demesne, |d| {
        if d.render.is_some() {
            // Fail-soft: misuse logs and no-ops rather than growing an error taxonomy.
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
        // The future only serves wgpuInstanceWaitAny, unused here: ProcessEvents is the one pump shape both providers share.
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

/// Pumps this demesne's asynchronous render work: fires completed WebGPU callbacks, advances initialization, and reports where it stands. A demesne whose initialization was never started reports `Failed` (the log has the reason).
#[buckminster_export(ret_names(status))]
pub(crate) fn render_pump(demesne: Rid<handle::Demesne>) -> Result<RenderInitStatus, FfiError> {
    with_demesne(demesne, |d| {
        let raw = demesne.raw();
        let Some(state) = state_mut(d) else {
            log::error!("render_pump: render initialization was never started on demesne {raw:#x}");
            return Ok(RenderInitStatus::Failed);
        };
        if !state.core.instance.is_null() {
            unsafe { wg::wgpuInstanceProcessEvents(state.core.instance) };
        }
        advance(&mut state.core, raw);
        Ok(match state.core.stage {
            Stage::Ready { .. } => RenderInitStatus::Ready,
            Stage::Failed => RenderInitStatus::Failed,
            Stage::RequestingAdapter | Stage::RequestingDevice { .. } => RenderInitStatus::Pending,
        })
    })
}

// One step per pump; the device request's callback can only fire in a later ProcessEvents. Split from render_pump so tests can inject completions.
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

// Needs a WebGPU adapter (real driver or lavapipe; CI installs mesa-vulkan-drivers).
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

    // Against the real provider: Ready within bounded pumps, no call blocking.
    #[buckminster_test_support::test]
    fn init_reaches_ready_within_bounded_pumps() {
        let demesne = ok(demesne_create(), "demesne create failed");
        ok(render_init_start(demesne), "init start failed");
        let mut pumps = 0;
        loop {
            let status = ok(render_pump(demesne), "pump failed");
            assert_ne!(
                status,
                RenderInitStatus::Failed,
                "render init reported failure (the log guard prints the provider's record below)"
            );
            if status == RenderInitStatus::Ready {
                break;
            }
            pumps += 1;
            assert!(
                pumps < 1000,
                "render init never became ready after {pumps} pumps"
            );
        }
        // Ready is stable: further pumps keep reporting it.
        assert_eq!(
            ok(render_pump(demesne), "post-ready pump failed"),
            RenderInitStatus::Ready
        );
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    // Injected rather than hoping a provider misbehaves on cue.
    #[buckminster_test_support::test]
    fn injected_adapter_failure_reports_failed_and_stays_failed() {
        log.expect(log::Level::Error, |record| {
            record.target == "buckminster_rll::render"
        });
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
        assert_eq!(
            ok(render_pump(demesne), "pump failed"),
            RenderInitStatus::Failed,
            "an injected adapter failure must report failed"
        );
        assert_eq!(
            ok(render_pump(demesne), "second pump failed"),
            RenderInitStatus::Failed,
            "failure is permanent"
        );
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    // Must neither hang nor crash: the provider's cancellation path runs during instance release.
    #[buckminster_test_support::test]
    fn destroy_mid_init_is_clean() {
        let demesne = ok(demesne_create(), "demesne create failed");
        ok(render_init_start(demesne), "init start failed");
        ok(demesne_destroy(demesne), "destroy mid-init failed");
    }

    // Fail-soft: reported as failed, never an error.
    #[buckminster_test_support::test]
    fn pump_before_init_reports_failed() {
        log.expect(log::Level::Error, |record| {
            record.target == "buckminster_rll::render"
        });
        let demesne = ok(demesne_create(), "demesne create failed");
        assert_eq!(
            ok(render_pump(demesne), "pump failed"),
            RenderInitStatus::Failed
        );
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }
}
