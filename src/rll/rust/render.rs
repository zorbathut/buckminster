//! Per-demesne WebGPU initialization as an async state machine: `render_init_start` requests the adapter, and `render_pump` processes completions and advances adapter -> device -> Ready. Nothing here blocks on the GPU: the browser can't, so desktop doesn't either.
//!
//! Callback discipline: every request uses AllowProcessEvents, so completions fire only inside wgpuInstanceProcessEvents, on the pumping thread, while the pump holds the demesne mutex. Callbacks therefore never touch the demesne; they write into the completion slot (a leaf mutex) and return. Uncaptured-error (modeless) and device-lost (which also fires on device release) may fire from any thread at any time and only call `log::`, which is thread-safe.

use std::ffi::c_void;
use std::panic::catch_unwind;
use std::ptr;
use std::sync::{Arc, Mutex};

use buckminster_core::demesne::{Demesne, with_demesne};
use buckminster_core::ffi::{CallScope, FfiCode, FfiError, buckminster_enum, buckminster_export};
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

buckminster_core::buckminster_roots!(
    /// A demesne's WebGPU device, handed out by RenderContext once initialization is Ready: it creates every render resource, and its Queue submits work.
    public RenderDevice(queue: RenderQueue),
    /// The device's queue: submits finished command buffers and writes buffer data.
    public RenderQueue,
);

type Registry<M, E> = RidAllocator<M, E>;

// Field order is teardown order: transients before what they record into, every child before `core` releases the device chain, and surfaces (which hold their windows) after the textures their frames came from. webgpu.h objects are refcounted, so the order is tidiness rather than safety, except surface-before-window, which SurfaceEntry's Drop owns.
pub(crate) struct RenderState {
    pub(crate) passes:
        Registry<crate::handle::RenderPassEncoder, crate::command::RenderPassEncoderEntry>,
    pub(crate) command_buffers:
        Registry<crate::handle::CommandBuffer, crate::command::CommandBufferEntry>,
    pub(crate) encoders:
        Registry<crate::handle::CommandEncoder, crate::command::CommandEncoderEntry>,
    pub(crate) pipelines:
        Registry<crate::handle::RenderPipeline, crate::resource::RenderPipelineEntry>,
    pub(crate) modules: Registry<crate::handle::ShaderModule, crate::resource::ShaderModuleEntry>,
    pub(crate) views: Registry<crate::handle::TextureView, crate::resource::TextureViewEntry>,
    pub(crate) textures: Registry<crate::handle::Texture, crate::resource::TextureEntry>,
    pub(crate) buffers: Registry<crate::handle::Buffer, crate::resource::BufferEntry>,
    pub(crate) surfaces: Registry<crate::handle::Surface, crate::surface::SurfaceEntry>,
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
            passes: RidAllocator::new("rll::render_pass_encoders"),
            command_buffers: RidAllocator::new("rll::command_buffers"),
            encoders: RidAllocator::new("rll::command_encoders"),
            pipelines: RidAllocator::new("rll::render_pipelines"),
            modules: RidAllocator::new("rll::shader_modules"),
            views: RidAllocator::new("rll::texture_views"),
            textures: RidAllocator::new("rll::textures"),
            buffers: RidAllocator::new("rll::buffers"),
            surfaces: RidAllocator::new("rll::surfaces"),
            core: RenderCore {
                stage,
                completions,
                instance,
            },
        }
    }

    // Present exactly when init reached Ready.
    fn ready(&self) -> Option<Gpu> {
        match self.core.stage {
            Stage::Ready {
                adapter,
                device,
                queue,
            } => Some(Gpu {
                adapter,
                device,
                queue,
            }),
            _ => None,
        }
    }

    fn device_ctx(&self, demesne: Rid<handle::Demesne>) -> DeviceCtx {
        DeviceCtx {
            demesne,
            gpu: self.ready(),
            instance: self.core.instance,
        }
    }
}

// None when init was never started.
pub(crate) fn state_mut(
    demesne: &mut buckminster_core::demesne::Demesne,
) -> Option<&mut RenderState> {
    demesne.state_mut::<RenderState>()
}

/// A ready device's handles. The adapter is for surface capability queries.
#[derive(Clone, Copy)]
pub(crate) struct Gpu {
    pub(crate) adapter: wg::WGPUAdapter,
    pub(crate) device: wg::WGPUDevice,
    pub(crate) queue: wg::WGPUQueue,
}

/// The per-call device context every RLL body gets, alone or inside a ctx that also split-borrows sibling registries.
#[derive(Clone, Copy)]
pub(crate) struct DeviceCtx {
    pub(crate) demesne: Rid<handle::Demesne>,
    gpu: Option<Gpu>,
    pub(crate) instance: wg::WGPUInstance,
}

impl DeviceCtx {
    /// The ready device, for a create: RenderContext hands the device out only once Ready, so a missing one is a raw-FFI caller's bug.
    pub(crate) fn ready(&self, call: &str) -> Result<Gpu, FfiError> {
        self.gpu.ok_or_else(|| {
            FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "{call}: demesne {:#x} has no ready render device",
                    self.demesne.raw()
                ),
            )
        })
    }

    /// The device, if init reached Ready.
    pub(crate) fn gpu(&self) -> Option<Gpu> {
        self.gpu
    }

    /// The device of a call on a live child, which implies Ready.
    pub(crate) fn live(&self) -> Gpu {
        self.gpu.expect(LIVE_CHILD_IMPLIES_READY)
    }
}

/// Resolves a handle a body takes as a plain parameter, through a split-borrowed sibling registry.
pub(crate) fn resolve<'r, M, E>(
    registry: &'r Registry<M, E>,
    rid: Rid<M>,
    call: &str,
    what: &str,
) -> Result<&'r E, FfiError> {
    registry.try_get(rid).map_err(|why| {
        FfiError::new(
            FfiCode::InvalidArgument,
            format!("{call}: invalid {what} handle {:#x}: {why}", rid.raw()),
        )
    })
}

pub(crate) struct TextureCtx<'a> {
    pub(crate) device: DeviceCtx,
    pub(crate) surfaces: &'a mut Registry<crate::handle::Surface, crate::surface::SurfaceEntry>,
}

pub(crate) struct TextureViewCtx<'a> {
    pub(crate) textures: &'a Registry<crate::handle::Texture, crate::resource::TextureEntry>,
}

pub(crate) struct PipelineCtx<'a> {
    pub(crate) device: DeviceCtx,
    pub(crate) modules:
        &'a Registry<crate::handle::ShaderModule, crate::resource::ShaderModuleEntry>,
}

pub(crate) struct PassCtx<'a> {
    pub(crate) encoders:
        &'a Registry<crate::handle::CommandEncoder, crate::command::CommandEncoderEntry>,
    pub(crate) views: &'a Registry<crate::handle::TextureView, crate::resource::TextureViewEntry>,
    pub(crate) pipelines:
        &'a Registry<crate::handle::RenderPipeline, crate::resource::RenderPipelineEntry>,
    pub(crate) buffers: &'a Registry<crate::handle::Buffer, crate::resource::BufferEntry>,
}

pub(crate) struct QueueCtx<'a> {
    pub(crate) device: DeviceCtx,
    pub(crate) buffers: &'a Registry<crate::handle::Buffer, crate::resource::BufferEntry>,
}

// Child accessors named by the generated wrappers: a child type's registry plus its ctx, or None when render init was never started.
pub(crate) fn buffer_children(
    demesne: Rid<handle::Demesne>,
    d: &mut Demesne,
) -> Option<(
    &mut Registry<crate::handle::Buffer, crate::resource::BufferEntry>,
    DeviceCtx,
)> {
    let state = state_mut(d)?;
    let ctx = state.device_ctx(demesne);
    Some((&mut state.buffers, ctx))
}

pub(crate) fn texture_children(
    demesne: Rid<handle::Demesne>,
    d: &mut Demesne,
) -> Option<(
    &mut Registry<crate::handle::Texture, crate::resource::TextureEntry>,
    TextureCtx<'_>,
)> {
    let state = state_mut(d)?;
    let device = state.device_ctx(demesne);
    let RenderState {
        textures, surfaces, ..
    } = state;
    Some((textures, TextureCtx { device, surfaces }))
}

pub(crate) fn texture_view_children(
    _demesne: Rid<handle::Demesne>,
    d: &mut Demesne,
) -> Option<(
    &mut Registry<crate::handle::TextureView, crate::resource::TextureViewEntry>,
    TextureViewCtx<'_>,
)> {
    let RenderState {
        views, textures, ..
    } = state_mut(d)?;
    Some((views, TextureViewCtx { textures }))
}

pub(crate) fn shader_module_children(
    demesne: Rid<handle::Demesne>,
    d: &mut Demesne,
) -> Option<(
    &mut Registry<crate::handle::ShaderModule, crate::resource::ShaderModuleEntry>,
    DeviceCtx,
)> {
    let state = state_mut(d)?;
    let ctx = state.device_ctx(demesne);
    Some((&mut state.modules, ctx))
}

pub(crate) fn render_pipeline_children(
    demesne: Rid<handle::Demesne>,
    d: &mut Demesne,
) -> Option<(
    &mut Registry<crate::handle::RenderPipeline, crate::resource::RenderPipelineEntry>,
    PipelineCtx<'_>,
)> {
    let state = state_mut(d)?;
    let device = state.device_ctx(demesne);
    let RenderState {
        pipelines, modules, ..
    } = state;
    Some((pipelines, PipelineCtx { device, modules }))
}

pub(crate) fn command_encoder_children(
    demesne: Rid<handle::Demesne>,
    d: &mut Demesne,
) -> Option<(
    &mut Registry<crate::handle::CommandEncoder, crate::command::CommandEncoderEntry>,
    DeviceCtx,
)> {
    let state = state_mut(d)?;
    let ctx = state.device_ctx(demesne);
    Some((&mut state.encoders, ctx))
}

pub(crate) fn command_buffer_children(
    demesne: Rid<handle::Demesne>,
    d: &mut Demesne,
) -> Option<(
    &mut Registry<crate::handle::CommandBuffer, crate::command::CommandBufferEntry>,
    DeviceCtx,
)> {
    let state = state_mut(d)?;
    let ctx = state.device_ctx(demesne);
    Some((&mut state.command_buffers, ctx))
}

pub(crate) fn render_pass_encoder_children(
    _demesne: Rid<handle::Demesne>,
    d: &mut Demesne,
) -> Option<(
    &mut Registry<crate::handle::RenderPassEncoder, crate::command::RenderPassEncoderEntry>,
    PassCtx<'_>,
)> {
    let RenderState {
        passes,
        encoders,
        views,
        pipelines,
        buffers,
        ..
    } = state_mut(d)?;
    Some((
        passes,
        PassCtx {
            encoders,
            views,
            pipelines,
            buffers,
        },
    ))
}

pub(crate) fn surface_children(
    demesne: Rid<handle::Demesne>,
    d: &mut Demesne,
) -> Option<(
    &mut Registry<crate::handle::Surface, crate::surface::SurfaceEntry>,
    DeviceCtx,
)> {
    let state = state_mut(d)?;
    let ctx = state.device_ctx(demesne);
    Some((&mut state.surfaces, ctx))
}

pub(crate) fn queue_access(demesne: Rid<handle::Demesne>, d: &mut Demesne) -> Option<QueueCtx<'_>> {
    let state = state_mut(d)?;
    let device = state.device_ctx(demesne);
    Some(QueueCtx {
        device,
        buffers: &state.buffers,
    })
}

/// The RLL's call scope: WebGPU error scopes around every generated call, so a provider's validation error surfaces as an exception from the call that caused it (FfiCode::Validation), and its out-of-memory errors as External. wgpu-native validates synchronously and delivers the pops on the spot; on web (M7) the pops resolve later, which this does not handle yet. Errors raised outside any call (pumping, teardown, device loss) reach the uncaptured-error callback, which logs them.
pub(crate) struct DeviceScope;

// Not Internal: wgpu-native v29 panics on that filter inside a C frame (an instant abort), so internal errors stay with the uncaptured-error callback's log. Revisit when the pin moves.
const SCOPE_FILTERS: [wg::WGPUErrorFilter; 2] = [
    wg::WGPUErrorFilter_WGPUErrorFilter_Validation,
    wg::WGPUErrorFilter_WGPUErrorFilter_OutOfMemory,
];

impl CallScope for DeviceScope {
    fn run<R>(
        demesne: Rid<handle::Demesne>,
        d: &mut Demesne,
        call: &'static str,
        body: impl FnOnce(&mut Demesne) -> Result<R, FfiError>,
    ) -> Result<R, FfiError> {
        let Some((gpu, instance)) = d
            .state::<RenderState>()
            .and_then(|state| Some((state.ready()?, state.core.instance)))
        else {
            // No device yet: the body reports that itself, and there is nothing to scope.
            return body(d);
        };
        for filter in SCOPE_FILTERS {
            unsafe { wg::wgpuDevicePushErrorScope(gpu.device, filter) };
        }
        let result = body(d);
        // Innermost first; every scope is popped whatever the body returned.
        let mut failures: Vec<FfiError> = Vec::new();
        for _ in SCOPE_FILTERS {
            match pop_error_scope(gpu.device, instance, call) {
                Ok(Some((kind, message))) if kind == wg::WGPUErrorType_WGPUErrorType_Validation => {
                    failures.push(FfiError::new(
                        FfiCode::Validation,
                        format!("{call}: {message}"),
                    ));
                }
                Ok(Some((kind, message))) => failures.push(FfiError::new(
                    FfiCode::External,
                    format!("{call}: the provider reported an error of type {kind}: {message}"),
                )),
                Ok(None) => {}
                Err(error) => failures.push(error),
            }
        }
        let value = match result {
            Ok(value) => Some(value),
            Err(error) => {
                failures.push(error);
                None
            }
        };
        // A Validation report outranks the rest, the body's own error included: it names the caller's mistake, which usually caused the others (a rejected copy failing the map that followed it). Every other failure is logged, never dropped.
        let chosen = failures
            .iter()
            .position(|error| error.code == FfiCode::Validation)
            .unwrap_or(0);
        if failures.is_empty() {
            return Ok(value.expect("a body that returned no error returned a value"));
        }
        let error = failures.remove(chosen);
        for other in &failures {
            log::error!(
                "{call} on demesne {:#x} failed ({}); it also reported: {}",
                demesne.raw(),
                error.message,
                other.message
            );
        }
        Err(error)
    }
}

#[derive(Default)]
struct PopDone {
    result: Option<(wg::WGPUPopErrorScopeStatus, wg::WGPUErrorType, String)>,
}

// One pop: Some((type, message)) when the scope caught an error.
fn pop_error_scope(
    device: wg::WGPUDevice,
    instance: wg::WGPUInstance,
    call: &str,
) -> Result<Option<(wg::WGPUErrorType, String)>, FfiError> {
    let slot: Arc<Mutex<PopDone>> = Arc::new(Mutex::new(PopDone::default()));
    let callback_info = wg::WGPUPopErrorScopeCallbackInfo {
        nextInChain: ptr::null_mut(),
        mode: wg::WGPUCallbackMode_WGPUCallbackMode_AllowSpontaneous,
        callback: Some(pop_error_scope_done),
        userdata1: Arc::into_raw(Arc::clone(&slot)).cast_mut().cast::<c_void>(),
        userdata2: ptr::null_mut(),
    };
    let _future = unsafe { wg::wgpuDevicePopErrorScope(device, callback_info) };
    let take = || {
        slot.lock()
            .expect("error-scope slot poisoned: a panic escaped the pop callback")
            .result
            .take()
    };
    let delivered = match take() {
        Some(result) => Some(result),
        None => {
            unsafe { wg::wgpuInstanceProcessEvents(instance) };
            take()
        }
    };
    let Some((status, kind, message)) = delivered else {
        // The callback's +1 on the slot stays with the provider, so a late delivery writes into a live slot.
        return Err(FfiError::new(
            FfiCode::External,
            format!("{call}: the provider never completed an error-scope pop"),
        ));
    };
    if status != wg::WGPUPopErrorScopeStatus_WGPUPopErrorScopeStatus_Success {
        return Err(FfiError::new(
            FfiCode::External,
            format!("{call}: an error-scope pop failed with status {status}: {message}"),
        ));
    }
    if kind == wg::WGPUErrorType_WGPUErrorType_NoError {
        return Ok(None);
    }
    Ok(Some((kind, message)))
}

// Same exactly-once Arc accounting and no-unwind rule as the init completion callbacks.
unsafe extern "C" fn pop_error_scope_done(
    status: wg::WGPUPopErrorScopeStatus,
    kind: wg::WGPUErrorType,
    message: wg::WGPUStringView,
    userdata1: *mut c_void,
    _userdata2: *mut c_void,
) {
    let outcome = catch_unwind(|| {
        let slot = unsafe { Arc::from_raw(userdata1.cast::<Mutex<PopDone>>()) };
        let message = string_view_owned(message);
        slot.lock()
            .expect("error-scope slot poisoned: a panic escaped the pop callback")
            .result = Some((status, kind, message));
    });
    if outcome.is_err() {
        eprintln!("[buckminster:render] panic inside the error-scope pop callback");
    }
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
        if d.state::<RenderState>().is_some() {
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
            d.insert_state(RenderState::new(Stage::Failed, completions, instance));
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
        d.insert_state(RenderState::new(
            Stage::RequestingAdapter,
            completions,
            instance,
        ));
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

// Needs a WebGPU adapter (real driver or lavapipe; GPU-less CI runs on lavapipe, which test-all's windowed-smoke prerequisites install).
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
                    .state_mut::<RenderState>()
                    .expect("init_start attached the render state");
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
