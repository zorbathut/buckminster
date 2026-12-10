//! Per-demesne WebGPU initialization as an async state machine: `render_init_start` requests the adapter, and `render_pump` processes completions and advances adapter -> device -> Ready. Nothing here blocks on the GPU: the browser can't, so desktop doesn't either.
//!
//! Callback discipline: every request uses AllowProcessEvents, so completions fire only inside wgpuInstanceProcessEvents, on the pumping thread, while the pump holds the demesne mutex. Callbacks therefore never touch the demesne; they write into the completion slot (a leaf mutex) and return. Uncaptured-error (modeless) and device-lost (which also fires on device release) may fire from any thread at any time and only call `log::`, which is thread-safe.

use std::collections::BTreeMap;
use std::ffi::c_void;
use std::panic::catch_unwind;
use std::ptr;
use std::sync::atomic::{AtomicBool, Ordering};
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
    /// The device's queue: submits finished command buffers and writes buffer and texture data.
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
    pub(crate) bind_groups: Registry<crate::handle::BindGroup, crate::binding::BindGroupEntry>,
    pub(crate) pipeline_layouts:
        Registry<crate::handle::PipelineLayout, crate::binding::PipelineLayoutEntry>,
    pub(crate) bind_group_layouts:
        Registry<crate::handle::BindGroupLayout, crate::binding::BindGroupLayoutEntry>,
    pub(crate) samplers: Registry<crate::handle::Sampler, crate::binding::SamplerEntry>,
    pub(crate) modules: Registry<crate::handle::ShaderModule, crate::resource::ShaderModuleEntry>,
    pub(crate) views: Registry<crate::handle::TextureView, crate::resource::TextureViewEntry>,
    pub(crate) textures: Registry<crate::handle::Texture, crate::resource::TextureEntry>,
    pub(crate) buffers: Registry<crate::handle::Buffer, crate::resource::BufferEntry>,
    pub(crate) surfaces: Registry<crate::handle::Surface, crate::surface::SurfaceEntry>,
    // Before core: its pipelines belong to the device.
    pub(crate) workarounds: crate::workaround::Workarounds,
    // Before core: its teardown report needs nothing from the device, and pops still in flight die with the instance.
    deferred: DeferredReports,
    core: RenderCore,
}

/// The provider's error reports for calls whose error-scope pops resolve after the call returned, which is every scoped call on web: DeviceScope queues the pops, render_pump delivers what resolved, as log records naming the call. Native pops resolve inside the call, so nothing is ever queued there.
struct DeferredReports {
    demesne_raw: u64,
    pending: Vec<PendingPop>,
    // Per (call, message): when it was last logged and how many repeats were held back since. An invalid object used every frame would otherwise log every frame, flooding the log ring and evicting the first report, the one worth reading; so a repeat is logged again, with its count, at most once per REPEAT_WINDOW. A BTreeMap so the teardown summary's order is stable.
    reported: BTreeMap<(&'static str, String), Reported>,
}

struct Reported {
    logged_at: std::time::Instant,
    held_back: u64,
}

const REPEAT_WINDOW: std::time::Duration = std::time::Duration::from_secs(10);

struct PendingPop {
    call: &'static str,
    slot: Arc<Mutex<PopDone>>,
}

impl DeferredReports {
    fn new(demesne_raw: u64) -> DeferredReports {
        DeferredReports {
            demesne_raw,
            pending: Vec::new(),
            reported: BTreeMap::new(),
        }
    }

    // Logs every pop that resolved since the last delivery, in queue order; the rest stay queued.
    fn deliver(&mut self) {
        let mut still_pending = Vec::new();
        for pop in std::mem::take(&mut self.pending) {
            let resolved = pop
                .slot
                .lock()
                .expect("error-scope slot poisoned: a panic escaped the pop callback")
                .result
                .take();
            match resolved {
                None => still_pending.push(pop),
                Some((status, kind, message)) => self.report(pop.call, status, kind, message),
            }
        }
        self.pending = still_pending;
    }

    fn report(
        &mut self,
        call: &'static str,
        status: wg::WGPUPopErrorScopeStatus,
        kind: wg::WGPUErrorType,
        message: String,
    ) {
        let text = if status != wg::WGPUPopErrorScopeStatus_WGPUPopErrorScopeStatus_Success {
            format!("an error-scope pop failed with status {status}: {message}")
        } else if kind == wg::WGPUErrorType_WGPUErrorType_NoError {
            return;
        } else if kind == wg::WGPUErrorType_WGPUErrorType_Validation {
            format!("validation error: {message}")
        } else if kind == wg::WGPUErrorType_WGPUErrorType_OutOfMemory {
            format!("out of memory: {message}")
        } else {
            format!("the provider reported an error of type {kind}: {message}")
        };
        let now = std::time::Instant::now();
        let raw = self.demesne_raw;
        match self.reported.get_mut(&(call, text.clone())) {
            None => {
                // Unattributed: the delivering pump's managed stack would point at the wrong code.
                buckminster_core::ffi::unattributed(|| {
                    log::error!("{call} on demesne {raw:#x} (reported at pump): {text}")
                });
                self.reported.insert(
                    (call, text),
                    Reported {
                        logged_at: now,
                        held_back: 0,
                    },
                );
            }
            Some(reported) if now.duration_since(reported.logged_at) >= REPEAT_WINDOW => {
                let held_back = reported.held_back;
                buckminster_core::ffi::unattributed(|| {
                    log::error!(
                        "{call} on demesne {raw:#x} (reported at pump, again; {held_back} repeats held back since it was last logged): {text}"
                    )
                });
                reported.logged_at = now;
                reported.held_back = 0;
            }
            Some(reported) => reported.held_back += 1,
        }
    }
}

// Teardown can't wait for pops still in flight: on web they resolve on a later turn, after the demesne is gone. Every web exit has some (the last frame's calls), so discarding them is the expected race, logged at Debug; they only report on calls already made, and tests settle first (RenderTest.Settle) so nothing they caused goes unchecked. Repeats held back since their last report go out at Warn, since they are errors nothing later will report.
impl Drop for DeferredReports {
    fn drop(&mut self) {
        if !self.pending.is_empty() {
            log::debug!(
                "{} WebGPU error reports for demesne {:#x} were still in flight at teardown and are discarded",
                self.pending.len(),
                self.demesne_raw
            );
        }
        for ((call, text), reported) in &self.reported {
            if reported.held_back > 0 {
                log::warn!(
                    "{call} on demesne {:#x}: the error \"{text}\" repeated {} more times after it was last reported",
                    self.demesne_raw,
                    reported.held_back
                );
            }
        }
    }
}

// Raw wgpu handles are plain pointers, so Send doesn't derive; RenderState derives it once this and the entry types carry it. Send is sound: wgpu-native's objects are internally synchronized (wgpu's Rust API exposes them as Send+Sync). It is required because demesne destroy may drop this state on another thread.
struct RenderCore {
    stage: Stage,
    completions: Arc<Mutex<Completions>>,
    instance: wg::WGPUInstance,
    lost_watch: Arc<DeviceLostWatch>,
}

// What the device-lost callback reads. Shared rather than owned by RenderCore because the callback can outlive it: Dawn delivers the loss its own teardown causes on a later event-loop turn, after Drop returned.
struct DeviceLostWatch {
    demesne_raw: u64,
    // Set first thing in RenderCore's Drop: a loss after that is the expected result of releasing the device, not a fault.
    tearing_down: AtomicBool,
}
unsafe impl Send for RenderCore {}

impl RenderState {
    fn new(
        stage: Stage,
        completions: Arc<Mutex<Completions>>,
        instance: wg::WGPUInstance,
        demesne_raw: u64,
    ) -> RenderState {
        RenderState {
            passes: RidAllocator::new("rll::render_pass_encoders"),
            command_buffers: RidAllocator::new("rll::command_buffers"),
            encoders: RidAllocator::new("rll::command_encoders"),
            pipelines: RidAllocator::new("rll::render_pipelines"),
            bind_groups: RidAllocator::new("rll::bind_groups"),
            pipeline_layouts: RidAllocator::new("rll::pipeline_layouts"),
            bind_group_layouts: RidAllocator::new("rll::bind_group_layouts"),
            samplers: RidAllocator::new("rll::samplers"),
            modules: RidAllocator::new("rll::shader_modules"),
            views: RidAllocator::new("rll::texture_views"),
            textures: RidAllocator::new("rll::textures"),
            buffers: RidAllocator::new("rll::buffers"),
            surfaces: RidAllocator::new("rll::surfaces"),
            workarounds: crate::workaround::Workarounds::default(),
            deferred: DeferredReports::new(demesne_raw),
            core: RenderCore {
                stage,
                completions,
                instance,
                lost_watch: Arc::new(DeviceLostWatch {
                    demesne_raw,
                    tearing_down: AtomicBool::new(false),
                }),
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
    pub(crate) pipeline_layouts:
        &'a Registry<crate::handle::PipelineLayout, crate::binding::PipelineLayoutEntry>,
}

pub(crate) struct PipelineLayoutCtx<'a> {
    pub(crate) device: DeviceCtx,
    pub(crate) bind_group_layouts:
        &'a Registry<crate::handle::BindGroupLayout, crate::binding::BindGroupLayoutEntry>,
}

pub(crate) struct BindGroupCtx<'a> {
    pub(crate) device: DeviceCtx,
    pub(crate) bind_group_layouts:
        &'a Registry<crate::handle::BindGroupLayout, crate::binding::BindGroupLayoutEntry>,
    pub(crate) buffers: &'a Registry<crate::handle::Buffer, crate::resource::BufferEntry>,
    pub(crate) samplers: &'a Registry<crate::handle::Sampler, crate::binding::SamplerEntry>,
    pub(crate) views: &'a Registry<crate::handle::TextureView, crate::resource::TextureViewEntry>,
}

pub(crate) struct PassCtx<'a> {
    pub(crate) encoders:
        &'a Registry<crate::handle::CommandEncoder, crate::command::CommandEncoderEntry>,
    pub(crate) views: &'a Registry<crate::handle::TextureView, crate::resource::TextureViewEntry>,
    pub(crate) pipelines:
        &'a Registry<crate::handle::RenderPipeline, crate::resource::RenderPipelineEntry>,
    pub(crate) buffers: &'a Registry<crate::handle::Buffer, crate::resource::BufferEntry>,
    pub(crate) bind_groups: &'a Registry<crate::handle::BindGroup, crate::binding::BindGroupEntry>,
    pub(crate) workarounds: &'a crate::workaround::Workarounds,
}

pub(crate) struct QueueCtx<'a> {
    pub(crate) device: DeviceCtx,
    pub(crate) buffers: &'a Registry<crate::handle::Buffer, crate::resource::BufferEntry>,
    pub(crate) textures: &'a Registry<crate::handle::Texture, crate::resource::TextureEntry>,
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
        pipelines,
        modules,
        pipeline_layouts,
        ..
    } = state;
    Some((
        pipelines,
        PipelineCtx {
            device,
            modules,
            pipeline_layouts,
        },
    ))
}

pub(crate) fn bind_group_layout_children(
    demesne: Rid<handle::Demesne>,
    d: &mut Demesne,
) -> Option<(
    &mut Registry<crate::handle::BindGroupLayout, crate::binding::BindGroupLayoutEntry>,
    DeviceCtx,
)> {
    let state = state_mut(d)?;
    let ctx = state.device_ctx(demesne);
    Some((&mut state.bind_group_layouts, ctx))
}

pub(crate) fn pipeline_layout_children(
    demesne: Rid<handle::Demesne>,
    d: &mut Demesne,
) -> Option<(
    &mut Registry<crate::handle::PipelineLayout, crate::binding::PipelineLayoutEntry>,
    PipelineLayoutCtx<'_>,
)> {
    let state = state_mut(d)?;
    let device = state.device_ctx(demesne);
    let RenderState {
        pipeline_layouts,
        bind_group_layouts,
        ..
    } = state;
    Some((
        pipeline_layouts,
        PipelineLayoutCtx {
            device,
            bind_group_layouts,
        },
    ))
}

pub(crate) fn bind_group_children(
    demesne: Rid<handle::Demesne>,
    d: &mut Demesne,
) -> Option<(
    &mut Registry<crate::handle::BindGroup, crate::binding::BindGroupEntry>,
    BindGroupCtx<'_>,
)> {
    let state = state_mut(d)?;
    let device = state.device_ctx(demesne);
    let RenderState {
        bind_groups,
        bind_group_layouts,
        buffers,
        samplers,
        views,
        ..
    } = state;
    Some((
        bind_groups,
        BindGroupCtx {
            device,
            bind_group_layouts,
            buffers,
            samplers,
            views,
        },
    ))
}

pub(crate) fn sampler_children(
    demesne: Rid<handle::Demesne>,
    d: &mut Demesne,
) -> Option<(
    &mut Registry<crate::handle::Sampler, crate::binding::SamplerEntry>,
    DeviceCtx,
)> {
    let state = state_mut(d)?;
    let ctx = state.device_ctx(demesne);
    Some((&mut state.samplers, ctx))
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
        bind_groups,
        workarounds,
        ..
    } = state_mut(d)?;
    Some((
        passes,
        PassCtx {
            encoders,
            views,
            pipelines,
            buffers,
            bind_groups,
            workarounds,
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
        textures: &state.textures,
    })
}

/// The RLL's call scope: WebGPU error scopes around every generated call. Natively, wgpu-native validates synchronously and delivers the pops on the spot, so a provider's validation error surfaces as an exception from the call that caused it (FfiCode::Validation), and its out-of-memory errors as External. On web the pops resolve on a later event-loop turn, after the call returned, so the call succeeds and the next RenderContext.Pump logs the error naming it (DeferredReports); web creates therefore never fail on the provider's say-so (the RLL's own argument checks still refuse). Errors raised outside any call (pumping, teardown, device loss) reach the uncaptured-error callback, which logs them.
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
        #[cfg(target_os = "emscripten")]
        {
            // Innermost first, like the native path. The body can't detach the render state, so it is still there.
            let pops: Vec<PendingPop> = SCOPE_FILTERS
                .iter()
                .map(|_| PendingPop {
                    call,
                    slot: start_pop(gpu.device),
                })
                .collect();
            state_mut(d)
                .expect("the body can't detach the render state it ran against")
                .deferred
                .pending
                .extend(pops);
            let _ = (demesne, instance);
            return result;
        }
        #[cfg(not(target_os = "emscripten"))]
        {
            DeviceScope::finish_native(demesne, gpu.device, instance, call, result)
        }
    }
}

/// The scope of render-pass calls. WebGPU reports a pass's recording errors through its encoder, at Finish, never at the recording call, so on web, where every scope costs two JS promises resolved on a later turn, the pass's calls run unscoped and Finish's scope reports them. The cost: an error WebGPU raises at a pass call itself (End on a pass whose encoder already finished) arrives as an uncaptured error that names no call. Natively a scope is free and wgpu-native reports some errors at End, so it is DeviceScope.
pub(crate) struct PassScope;

impl CallScope for PassScope {
    fn run<R>(
        demesne: Rid<handle::Demesne>,
        d: &mut Demesne,
        call: &'static str,
        body: impl FnOnce(&mut Demesne) -> Result<R, FfiError>,
    ) -> Result<R, FfiError> {
        #[cfg(target_os = "emscripten")]
        {
            let _ = (demesne, call);
            body(d)
        }
        #[cfg(not(target_os = "emscripten"))]
        {
            DeviceScope::run(demesne, d, call, body)
        }
    }
}

// Starts one pop whose result a later turn's ProcessEvents (render_pump) delivers into the returned slot.
#[cfg(target_os = "emscripten")]
fn start_pop(device: wg::WGPUDevice) -> Arc<Mutex<PopDone>> {
    let slot: Arc<Mutex<PopDone>> = Arc::new(Mutex::new(PopDone::default()));
    let callback_info = wg::WGPUPopErrorScopeCallbackInfo {
        nextInChain: ptr::null_mut(),
        mode: wg::WGPUCallbackMode_WGPUCallbackMode_AllowProcessEvents,
        callback: Some(pop_error_scope_done),
        userdata1: Arc::into_raw(Arc::clone(&slot)).cast_mut().cast::<c_void>(),
        userdata2: ptr::null_mut(),
    };
    let _future = unsafe { wg::wgpuDevicePopErrorScope(device, callback_info) };
    slot
}

#[cfg(not(target_os = "emscripten"))]
impl DeviceScope {
    // The native half of run: every pop resolved by now, so the call's own result can carry the provider's verdict.
    fn finish_native<R>(
        demesne: Rid<handle::Demesne>,
        device: wg::WGPUDevice,
        instance: wg::WGPUInstance,
        call: &'static str,
        result: Result<R, FfiError>,
    ) -> Result<R, FfiError> {
        // Innermost first; every scope is popped whatever the body returned.
        let mut failures: Vec<FfiError> = Vec::new();
        for _ in SCOPE_FILTERS {
            match pop_error_scope(device, instance, call) {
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
#[cfg(not(target_os = "emscripten"))]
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
        self.lost_watch.tearing_down.store(true, Ordering::Release);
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

// These may fire from any thread at any time (uncaptured-error is modeless; device-lost also fires on device release), so they only log, which just queues a record (no C# runs at emit time). Uncaptured-error's userdata carries the demesne's raw handle for the message; device-lost's carries a DeviceLostWatch.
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

// Fires exactly once per requested device, possibly after RenderCore dropped (see DeviceLostWatch); from_raw consumes the +1 the request took. A request that never yields a device may never fire it, which leaks that one +1, bounded as for the completion callbacks.
unsafe extern "C" fn device_lost(
    _device: *const wg::WGPUDevice,
    reason: wg::WGPUDeviceLostReason,
    message: wg::WGPUStringView,
    userdata1: *mut c_void,
    _userdata2: *mut c_void,
) {
    let outcome = catch_unwind(|| {
        let watch = unsafe { Arc::from_raw(userdata1.cast::<DeviceLostWatch>()) };
        report_device_lost(&watch, reason, &string_view_owned(message));
    });
    if outcome.is_err() {
        eprintln!("[buckminster:render] panic inside the device-lost callback");
    }
}

fn report_device_lost(watch: &DeviceLostWatch, reason: wg::WGPUDeviceLostReason, message: &str) {
    if watch.tearing_down.load(Ordering::Acquire) {
        log::debug!(
            "WebGPU device released with demesne {:#x}'s render state (reason {reason}): {message}",
            watch.demesne_raw
        );
    } else {
        log::error!(
            "WebGPU device lost on demesne {:#x} (reason {reason}): {message}",
            watch.demesne_raw
        );
    }
}

/// How many of the provider's error reports are still in flight on this demesne: always 0 natively, where they resolve inside the call; on web, calls made since the reports last resolved. For tests, which pump until it reaches 0 before ending (a demesne torn down with reports in flight discards them with a warning).
#[buckminster_export(ret_names(count))]
pub(crate) fn render_reports_pending(demesne: Rid<handle::Demesne>) -> Result<u32, FfiError> {
    with_demesne(demesne, |d| {
        Ok(state_mut(d).map_or(0, |state| state.deferred.pending.len() as u32))
    })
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
            d.insert_state(RenderState::new(
                Stage::Failed,
                completions,
                instance,
                demesne.raw(),
            ));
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
            demesne.raw(),
        ));
        Ok(())
    })
}

/// Pumps this demesne's asynchronous render work: fires completed WebGPU callbacks, logs the provider's error reports that resolved since the last pump (on web, where they resolve after the call that caused them), advances initialization, and reports where it stands. A demesne whose initialization was never started reports `Failed` (the log has the reason).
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
        state.deferred.deliver();
        let was_ready = matches!(state.core.stage, Stage::Ready { .. });
        advance(&mut state.core, raw);
        // Ready is terminal and only advance reaches it, so this runs once per device.
        if !was_ready
            && let Stage::Ready {
                adapter, device, ..
            } = state.core.stage
        {
            state.workarounds = crate::workaround::Workarounds::for_device(adapter, device, raw);
        }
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
                    userdata1: Arc::into_raw(Arc::clone(&core.lost_watch))
                        .cast_mut()
                        .cast::<c_void>(),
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

/// Arms or disarms the clear-draw workaround on a ready demesne whatever its backend, so tests exercise it on providers that clear exactly, and can watch D3D12 without it. Returns whether it was armed.
#[cfg(test)]
pub(crate) fn set_clear_draw(demesne: Rid<handle::Demesne>, armed: bool) -> bool {
    with_demesne(demesne, |d| {
        let state = state_mut(d).expect("render init was started");
        let Stage::Ready { device, .. } = state.core.stage else {
            panic!("set_clear_draw needs a ready demesne");
        };
        let was_armed = state.workarounds.clear_draw.is_some();
        state.workarounds.clear_draw = armed.then(|| crate::workaround::ClearDraw::new(device));
        Ok(was_armed)
    })
    .expect("demesne is live")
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

    // A loss nobody asked for is a fault, whatever the provider's reason code says. Called directly: wgpu-native v29 never delivers device-lost for wgpuDeviceDestroy, so no real provider path reaches it natively.
    #[buckminster_test_support::test]
    fn device_lost_outside_teardown_logs_error() {
        log.expect(log::Level::Error, |record| {
            record.target == "buckminster_rll::render" && record.message.contains("device lost")
        });
        let watch = DeviceLostWatch {
            demesne_raw: 0x1,
            tearing_down: AtomicBool::new(false),
        };
        report_device_lost(
            &watch,
            wg::WGPUDeviceLostReason_WGPUDeviceLostReason_Destroyed,
            "destroyed",
        );
    }

    // The loss teardown itself causes (Dawn reports it, on a later turn) is expected; the guard fails the test on any Error.
    #[buckminster_test_support::test]
    fn device_lost_during_teardown_is_not_an_error() {
        let watch = DeviceLostWatch {
            demesne_raw: 0x1,
            tearing_down: AtomicBool::new(true),
        };
        report_device_lost(
            &watch,
            wg::WGPUDeviceLostReason_WGPUDeviceLostReason_Destroyed,
            "released",
        );
    }

    fn resolved_pop(kind: wg::WGPUErrorType, message: &str) -> PendingPop {
        let slot = Arc::new(Mutex::new(PopDone::default()));
        slot.lock().expect("fresh slot").result = Some((
            wg::WGPUPopErrorScopeStatus_WGPUPopErrorScopeStatus_Success,
            kind,
            message.to_string(),
        ));
        PendingPop {
            call: "render_texture_create",
            slot,
        }
    }

    // The web delivery path, with pops resolved by hand since native pops never defer: one record per (call, message), repeats counted and summarized at teardown, clean pops silent, unresolved ones kept.
    #[buckminster_test_support::test]
    fn deferred_reports_log_once_and_summarize_repeats() {
        log.expect(log::Level::Error, |record| {
            record.message.starts_with("render_texture_create on demesne 0x1 (reported at pump): validation error: zero size")
        });
        log.expect(log::Level::Warn, |record| {
            record
                .message
                .contains("repeated 2 more times after it was last reported")
        });
        let mut reports = DeferredReports::new(0x1);
        reports.pending.push(resolved_pop(
            wg::WGPUErrorType_WGPUErrorType_Validation,
            "zero size",
        ));
        reports
            .pending
            .push(resolved_pop(wg::WGPUErrorType_WGPUErrorType_NoError, ""));
        reports.pending.push(PendingPop {
            call: "render_texture_create",
            slot: Arc::new(Mutex::new(PopDone::default())),
        });
        reports.deliver();
        assert_eq!(reports.pending.len(), 1, "the unresolved pop stays queued");
        reports.pending.clear();
        for _ in 0..2 {
            reports.pending.push(resolved_pop(
                wg::WGPUErrorType_WGPUErrorType_Validation,
                "zero size",
            ));
        }
        reports.deliver();
        assert!(reports.pending.is_empty());
    }

    // Teardown can't wait for in-flight pops: discarding them is expected, so no Warn or Error (the guard fails the test on either).
    #[buckminster_test_support::test]
    fn deferred_reports_in_flight_at_teardown_are_discarded_quietly() {
        let mut reports = DeferredReports::new(0x1);
        reports.pending.push(PendingPop {
            call: "render_texture_create",
            slot: Arc::new(Mutex::new(PopDone::default())),
        });
    }

    // A repeat past the window is logged again, with how many were held back.
    #[buckminster_test_support::test]
    fn deferred_reports_relog_a_repeat_after_the_window() {
        log.expect(log::Level::Error, |record| {
            record
                .message
                .contains("(reported at pump): validation error: zero size")
        });
        log.expect(log::Level::Error, |record| {
            record.message.contains("again; 1 repeats held back")
        });
        let mut reports = DeferredReports::new(0x1);
        for _ in 0..2 {
            reports.pending.push(resolved_pop(
                wg::WGPUErrorType_WGPUErrorType_Validation,
                "zero size",
            ));
        }
        reports.deliver();
        for reported in reports.reported.values_mut() {
            reported.logged_at -= REPEAT_WINDOW;
        }
        reports.pending.push(resolved_pop(
            wg::WGPUErrorType_WGPUErrorType_Validation,
            "zero size",
        ));
        reports.deliver();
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
