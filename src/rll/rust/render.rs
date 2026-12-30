//! Per-demesne WebGPU initialization as an async state machine: `render_init_start` requests the adapter, and `render_pump` processes completions and advances adapter -> device -> clear probe -> Ready. Nothing here blocks on the GPU: the browser can't, so desktop doesn't either.
//!
//! Callback discipline: every request uses AllowProcessEvents, so completions fire only inside wgpuInstanceProcessEvents, on the pumping thread, while the pump holds the demesne mutex. Callbacks therefore never touch the demesne; they write into the completion slot, whose lock class is declared under the demesne's and holds nothing but a log call, and return. Uncaptured-error (modeless) and device-lost (which also fires on device release) may fire from any thread at any time and only call `log::`, which is thread-safe.

use std::collections::BTreeMap;
use std::ffi::c_void;
use std::panic::catch_unwind;
use std::ptr;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};

use buckminster_core::demesne::{Demesne, LOCK_DEMESNE, with_demesne};
use buckminster_core::ffi::{CallScope, FfiCode, FfiError, buckminster_enum, buckminster_export};
use buckminster_core::handle;
use buckminster_core::lock::Mutex;
use buckminster_core::lock_class;
use buckminster_core::rid::{Rid, RidAllocator};
use buckminster_webgpu_sys::webgpu as wg;

const SLOT_POISON: &str = "render completion slot poisoned: a panic escaped a completion callback";
pub(crate) const LIVE_CHILD_IMPLIES_READY: &str = "a live render child implies Stage::Ready, which is terminal; a future device-lost transition out of Ready must revisit every method that relies on this";

/// Where a demesne's render initialization stands, as each pump reports it.
#[buckminster_enum(audience = "game")]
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

// The slots wgpu-native's completion callbacks write into, which fire inside wgpuInstanceProcessEvents under the pumping demesne's lock. They hold nothing but a log call.
lock_class! { LOCK_RLL_COMPLETIONS: under [LOCK_DEMESNE] }
lock_class! { LOCK_RLL_POP_DONE: under [LOCK_DEMESNE] }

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
    // Present exactly while stage is Probing.
    probe: Option<crate::workaround::ClearProbe>,
    // The clear probe's verdict, which Ready arms the workarounds from (tests may override it).
    clear_draw_needed: bool,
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
                probe: None,
                clear_draw_needed: false,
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

    // The instance and queue from the moment there may be work on it: init's clear probe submits some before the device is ready.
    pub(crate) fn submitting(&self) -> Option<(wg::WGPUInstance, wg::WGPUQueue)> {
        match self.core.stage {
            Stage::Probing { queue, .. } | Stage::Ready { queue, .. } => {
                Some((self.core.instance, queue))
            }
            Stage::RequestingAdapter | Stage::RequestingDevice { .. } | Stage::Failed => None,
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

// Runs before the fields drop, so it names what they're about to release. Reported here rather than by each allocator's Drop, which can only use stderr: a demesne is destroyed by a call of its own, where logging is safe, and a logged report is one a test notices.
impl Drop for RenderState {
    fn drop(&mut self) {
        // Named in full, so a new registry can't be left out of the report.
        let RenderState {
            passes,
            command_buffers,
            encoders,
            pipelines,
            bind_groups,
            pipeline_layouts,
            bind_group_layouts,
            samplers,
            modules,
            views,
            textures,
            buffers,
            surfaces,
            workarounds: _,
            deferred,
            core: _,
        } = self;
        let kinds = [
            leaked(passes),
            leaked(command_buffers),
            leaked(encoders),
            leaked(pipelines),
            leaked(bind_groups),
            leaked(pipeline_layouts),
            leaked(bind_group_layouts),
            leaked(samplers),
            leaked(modules),
            leaked(views),
            leaked(textures),
            leaked(buffers),
            leaked(surfaces),
        ];
        let kinds: Vec<String> = kinds.into_iter().flatten().collect();
        if kinds.is_empty() {
            return;
        }
        let report = format!(
            "demesne {:#x} was destroyed with GPU objects still alive, now released; destroy each once it's done with: {}",
            deferred.demesne_raw,
            kinds.join("; ")
        );
        if buckminster_core::logging::is_heard() {
            log::warn!("{report}");
        } else {
            eprintln!("[buckminster:render] {report}");
        }
    }
}

// One kind's part of the teardown report, or None when none of it is left.
fn leaked<M, E>(registry: &mut Registry<M, E>) -> Option<String> {
    let (kind, live) = registry.leaks_claim();
    if live.is_empty() {
        return None;
    }
    let handles: Vec<String> = live.iter().map(|rid| format!("{:#x}", rid.raw())).collect();
    Some(format!("{} {kind} ({})", live.len(), handles.join(", ")))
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
    let slot: Arc<Mutex<PopDone>> = Arc::new(Mutex::new(&LOCK_RLL_POP_DONE, PopDone::default()));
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
    let slot: Arc<Mutex<PopDone>> = Arc::new(Mutex::new(&LOCK_RLL_POP_DONE, PopDone::default()));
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
    // The device is up, and init's clear probe (core.probe) is in flight.
    Probing {
        adapter: wg::WGPUAdapter,
        device: wg::WGPUDevice,
        queue: wg::WGPUQueue,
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
        // The probe's texture and buffer go before the device they came from.
        self.probe = None;
        // Releasing the instance with a request in flight is the provider's cancellation path; the slot's Arc accounting tolerates the callback firing during release or never (see the callback comment).
        unsafe {
            match self.stage {
                Stage::Probing {
                    adapter,
                    device,
                    queue,
                }
                | Stage::Ready {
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
            // An unconsumed completion still carries a provider reference; drain the slot after the instance release so cancellation callbacks have fired, and release what it held after its lock drops, since a release can fire wgpu-native's callbacks, and one writing into this slot would deadlock on its lock. A poisoned slot leaks instead, since a panic inside Drop risks a double-panic abort.
            let undelivered = match self.completions.lock() {
                Ok(mut completions) => {
                    Some((completions.adapter.take(), completions.device.take()))
                }
                Err(_poisoned) => {
                    eprintln!(
                        "[buckminster:render] completion slot poisoned during teardown; leaking any undelivered completion rather than aborting"
                    );
                    None
                }
            };
            if let Some((adapter, device)) = undelivered {
                if let Some((status, adapter, _message)) = adapter
                    && status == wg::WGPURequestAdapterStatus_WGPURequestAdapterStatus_Success
                    && !adapter.is_null()
                {
                    wg::wgpuAdapterRelease(adapter);
                }
                if let Some((status, device, _message)) = device
                    && status == wg::WGPURequestDeviceStatus_WGPURequestDeviceStatus_Success
                    && !device.is_null()
                {
                    wg::wgpuDeviceRelease(device);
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

// Every native process keeps one instance alive from its first render init to its exit: AMD's Vulkan driver crashes when instances and devices are created and destroyed on several threads at once, most likely because it tears down process-wide state when its last instance goes away and rebuilds it while another thread is mid-creation. Nothing reads the anchor, and its handle is deliberately leaked rather than released, so it is process infrastructure rather than any demesne's state, and it outlives Engine cycles on purpose, since the rebuild is the racy part. It isn't gated on the vendor: that's only known once an instance exists, and every installed Vulkan driver loads at instance creation whichever adapter is later picked. It's made by `instance_create` exactly as a demesne's instance is, DX12 included, because that's the shape the measurement below ran.
//
// Seen on a Radeon RX 570 (Polaris), Windows 10, drivers 31.0.21923.11000 and 31.0.21927.6001: a fastfail (0xc0000409) in amdvlk64.dll in about one in 25 loaded runs of the rll suite's parallel tests. Page heap caught the driver freeing a block and then reading it inside device creation while another thread was in vkDestroyInstance; a lock around every instance and device create and release only cut it to one in 177, and leaving out the implicit Vulkan layers or D3D12 didn't help. With the anchor, none in 300. WAITING.md has how to tell whether a driver still needs it.
//
// Nothing under the Once may panic (it holds FFI and one log call), since a panic would poison the Once and every later render init with it. The lock checker can't see a Once; nothing under it takes an engine lock but logging's leaf locks.
#[cfg(not(target_os = "emscripten"))]
static INSTANCE_ANCHOR: std::sync::Once = std::sync::Once::new();

// GL is left out of every native instance: with it in the set, an AMD Windows driver crashes when instances are created on several threads at once, and GL's init runs in wgpuCreateInstance whichever adapter is later chosen. Without it, a Linux machine with no Vulkan driver fails render init, and one whose only Vulkan driver is software (lavapipe) renders on the CPU where it might have used the GPU through GL.
//
// Seen on a Radeon RX 570 (Polaris), driver 31.0.21923.11000, Windows 10, in the rll suite's parallel tests: heap corruption inside the GL driver (atio6axx.dll) under wgpu-hal's WGL init in wgpuCreateInstance while other threads ran the same init, which bare wgpu-native reproduces with 16 threads each creating an instance. A second shape, an access violation reading 0xffffffffffffffff inside the Vulkan driver (amdvlk64.dll) in wgpuAdapterRequestDevice that a lock around instance and device creation didn't prevent, was first blamed on GL (0 crashes in 60 runs with GL excluded, from 5); it is more likely the Vulkan driver's own race that `INSTANCE_ANCHOR` covers, which runs about one in 25, so that 0 in 60 was partly luck (inferred, not shown). Don't add GL back without rerunning the 16-thread reproduction on such a machine.
#[cfg(not(target_os = "emscripten"))]
/// The demesne's WebGPU instance, or Err for a GPU validation level that can't be read, which fails init as a null instance does.
fn instance_create() -> Result<wg::WGPUInstance, String> {
    use buckminster_webgpu_sys::wgpu_native as wgn;
    crate::wgpulog::install();
    let validation = crate::validation::GpuValidation::process()?;
    // vendor: webgpu.h's own choice (WGPURequestAdapterOptions.backendType) picks the adapter after wgpuCreateInstance has initialized every backend, so only wgpu-native's instance extras keep GL from initializing at all. The web provider has the browser's one backend.
    // Every field is spelled out so a wgpu-native bump that adds one fails to compile here; the rest are what a null descriptor gets (checked against v29.0.1.1's map_instance_descriptor).
    let mut extras = wgn::WGPUInstanceExtras {
        chain: wg::WGPUChainedStruct {
            next: ptr::null_mut(),
            sType: wgn::WGPUNativeSType_WGPUSType_InstanceExtras,
        },
        backends: wgn::WGPUInstanceBackend_Vulkan
            | wgn::WGPUInstanceBackend_Metal
            | wgn::WGPUInstanceBackend_DX12,
        flags: validation.instance_flags(),
        dx12ShaderCompiler: wgn::WGPUDx12Compiler_WGPUDx12Compiler_Undefined,
        gles3MinorVersion: wgn::WGPUGles3MinorVersion_WGPUGles3MinorVersion_Automatic,
        glFenceBehaviour: wgn::WGPUGLFenceBehaviour_WGPUGLFenceBehaviour_Normal,
        dxcPath: null_string_view(),
        dxcMaxShaderModel: wgn::WGPUDxcMaxShaderModel_WGPUDxcMaxShaderModel_V6_0,
        dx12PresentationSystem: wgn::WGPUDx12SwapchainKind_WGPUDx12SwapchainKind_Undefined,
        budgetForDeviceCreation: ptr::null(),
        budgetForDeviceLoss: ptr::null(),
        // Zeroed is WGPUNativeDisplayHandleType_None, no display.
        displayHandle: unsafe { std::mem::zeroed() },
    };
    let descriptor = wg::WGPUInstanceDescriptor {
        nextInChain: &mut extras.chain,
        requiredFeatureCount: 0,
        requiredFeatures: ptr::null(),
        requiredLimits: ptr::null(),
    };
    Ok(unsafe { wg::wgpuCreateInstance(&descriptor) })
}

#[cfg(target_os = "emscripten")]
fn instance_create() -> Result<wg::WGPUInstance, String> {
    Ok(unsafe { wg::wgpuCreateInstance(ptr::null()) })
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
        let completions = Arc::new(Mutex::new(&LOCK_RLL_COMPLETIONS, Completions::default()));
        // Ahead of this demesne's own instance, so the anchor exists before any demesne's can be the last to go. It's made at the process's GPU validation level like every instance, so validation covers it too.
        #[cfg(not(target_os = "emscripten"))]
        INSTANCE_ANCHOR.call_once(|| match instance_create() {
            Ok(anchor) if !anchor.is_null() => {}
            Ok(_) => log::warn!(
                "render_init_start: the process's anchor instance couldn't be created, so parallel demesnes may crash some AMD drivers"
            ),
            // An unreadable GPU validation level: this demesne's own instance_create, next, fails init with the reason.
            Err(_) => {}
        });
        let instance = match instance_create() {
            Ok(instance) if !instance.is_null() => instance,
            outcome => {
                let what = outcome
                    .err()
                    .unwrap_or_else(|| "wgpuCreateInstance returned null".to_owned());
                init_failed(demesne.raw(), InitFailure::Instance, &what);
                d.insert_state(RenderState::new(
                    Stage::Failed,
                    completions,
                    ptr::null_mut(),
                    demesne.raw(),
                ));
                return Ok(());
            }
        };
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
        advance(&mut state.core, raw);
        // Once Ready, the workarounds match the probe's verdict.
        if let Stage::Ready { device, .. } = state.core.stage
            && state.workarounds.clear_draw.is_some() != state.core.clear_draw_needed
        {
            state.workarounds =
                crate::workaround::Workarounds::new(device, state.core.clear_draw_needed);
        }
        Ok(match state.core.stage {
            Stage::Ready { .. } => RenderInitStatus::Ready,
            Stage::Failed => RenderInitStatus::Failed,
            Stage::RequestingAdapter | Stage::RequestingDevice { .. } | Stage::Probing { .. } => {
                RenderInitStatus::Pending
            }
        })
    })
}

// The init step that failed, which the web page's diagnosis starts from.
#[derive(Clone, Copy)]
#[cfg_attr(
    not(target_os = "emscripten"),
    expect(dead_code, reason = "only the web announces a failure")
)]
enum InitFailure {
    Instance,
    Adapter { unavailable: bool },
    Device,
    Probe,
}

// Reports why a demesne's render initialization failed; the caller moves it to Failed.
fn init_failed(demesne_raw: u64, failure: InitFailure, what: &str) {
    log::error!("render init failed on demesne {demesne_raw:#x}: {what}");
    announce_init_failure(failure, what);
}

#[cfg(target_os = "emscripten")]
unsafe extern "C" {
    // src/rll/js/library_buckminster_rll.js.
    fn buckminster_rll_render_failed(
        stage: *const std::ffi::c_char,
        message: *const u8,
        message_len: usize,
        adapter_unavailable: bool,
    );
}

// Tells the page, which shows the player why the game can't draw (src/host-web/cs/host.js). The page's facts are gathered on this thread, the one whose request failed, since a worker's WebGPU can differ from the page's.
#[cfg(target_os = "emscripten")]
fn announce_init_failure(failure: InitFailure, what: &str) {
    let (stage, adapter_unavailable) = match failure {
        InitFailure::Instance => (c"instance", false),
        InitFailure::Adapter { unavailable } => (c"adapter", unavailable),
        InitFailure::Device => (c"device", false),
        InitFailure::Probe => (c"probe", false),
    };
    unsafe {
        buckminster_rll_render_failed(
            stage.as_ptr(),
            what.as_ptr(),
            what.len(),
            adapter_unavailable,
        )
    };
}

// Desktop has no page: the log is its whole report.
#[cfg(not(target_os = "emscripten"))]
fn announce_init_failure(_failure: InitFailure, _what: &str) {}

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
                // Unavailable is the provider's "no WebGPU here" (on the web: no navigator.gpu, or a null adapter), as against an error.
                let unavailable =
                    status == wg::WGPURequestAdapterStatus_WGPURequestAdapterStatus_Unavailable;
                init_failed(
                    demesne_raw,
                    InitFailure::Adapter { unavailable },
                    &format!("adapter request ended with status {status}: {message}"),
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
                init_failed(
                    demesne_raw,
                    InitFailure::Device,
                    &format!("device request ended with status {status}: {message}"),
                );
                unsafe { wg::wgpuAdapterRelease(adapter) };
                core.stage = Stage::Failed;
                return;
            }
            let queue = unsafe { wg::wgpuDeviceGetQueue(device) };
            core.probe = Some(crate::workaround::ClearProbe::start(device, queue));
            core.stage = Stage::Probing {
                adapter,
                device,
                queue,
            };
        }
        Stage::Probing { .. } => {
            let outcome = core
                .probe
                .as_ref()
                .expect("Probing implies a probe")
                .outcome();
            settle_probe(core, outcome, demesne_raw);
        }
        Stage::Ready { .. } | Stage::Failed => {}
    }
}

// The probing step's decision, split out so tests can inject an outcome.
fn settle_probe(
    core: &mut RenderCore,
    outcome: crate::workaround::ClearProbeOutcome,
    demesne_raw: u64,
) {
    use crate::workaround::{
        CLEAR_PROBE_VALUE, ClearProbeOutcome, ClearProbeVerdict, clear_probe_verdict,
    };
    let Stage::Probing {
        adapter,
        device,
        queue,
    } = core.stage
    else {
        panic!("settle_probe outside Probing");
    };
    let failure = match outcome {
        ClearProbeOutcome::Pending => return,
        ClearProbeOutcome::Failed(why) => format!("its readback failed: {why}"),
        ClearProbeOutcome::Read(read) => match clear_probe_verdict(read) {
            ClearProbeVerdict::Unexpected => format!(
                "a clear to {CLEAR_PROBE_VALUE} read back as {read}, neither exact nor an f32 neighbour"
            ),
            verdict => {
                core.clear_draw_needed = verdict == ClearProbeVerdict::ThroughF32;
                log::info!(
                    "render init on demesne {demesne_raw:#x}: a 32-bit integer clear to {CLEAR_PROBE_VALUE} read back as {read}, so integer clears f32 can't hold are {}",
                    if core.clear_draw_needed {
                        "drawn instead"
                    } else {
                        "left to the provider"
                    }
                );
                core.probe = None;
                core.stage = Stage::Ready {
                    adapter,
                    device,
                    queue,
                };
                return;
            }
        },
    };
    init_failed(
        demesne_raw,
        InitFailure::Probe,
        &format!("the integer clear probe {failure}"),
    );
    core.probe = None;
    // A deliberate release, like teardown's: the loss it causes (delivered later, on web) is not a fault.
    core.lost_watch.tearing_down.store(true, Ordering::Release);
    unsafe {
        wg::wgpuQueueRelease(queue);
        wg::wgpuDeviceRelease(device);
        wg::wgpuAdapterRelease(adapter);
    }
    core.stage = Stage::Failed;
}

/// Overrides the clear probe's verdict on a ready demesne, arming or disarming the clear draw, so tests exercise it on providers that clear exactly and can watch an inexact provider without it. Returns the verdict it replaced, which on a fresh demesne is the probe's.
#[cfg(test)]
pub(crate) fn set_clear_draw(demesne: Rid<handle::Demesne>, armed: bool) -> bool {
    with_demesne(demesne, |d| {
        let state = state_mut(d).expect("render init was started");
        let Stage::Ready { device, .. } = state.core.stage else {
            panic!("set_clear_draw needs a ready demesne");
        };
        let was_armed = state.core.clear_draw_needed;
        state.core.clear_draw_needed = armed;
        state.workarounds = crate::workaround::Workarounds::new(device, armed);
        Ok(was_armed)
    })
    .expect("demesne is live")
}

/// A ready demesne's adapter backend.
#[cfg(test)]
pub(crate) fn backend_type(demesne: Rid<handle::Demesne>) -> wg::WGPUBackendType {
    with_demesne(demesne, |d| {
        let state = state_mut(d).expect("render init was started");
        let Stage::Ready { adapter, .. } = state.core.stage else {
            panic!("backend_type needs a ready demesne");
        };
        let mut info: wg::WGPUAdapterInfo = unsafe { std::mem::zeroed() };
        let status = unsafe { wg::wgpuAdapterGetInfo(adapter, &mut info) };
        assert_eq!(
            status,
            wg::WGPUStatus_WGPUStatus_Success,
            "adapter info query failed"
        );
        let backend = info.backendType;
        unsafe { wg::wgpuAdapterInfoFreeMembers(info) };
        Ok(backend)
    })
    .expect("demesne is live")
}

// Needs a WebGPU adapter (real driver or lavapipe; test, test-all and coverage offer them the software Vulkan driver provisioning resolves, for machines with no GPU, tools/lib/softvulkan.py).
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

    // Against the real provider: Ready within bounded time, no call blocking. Bounded by time rather than pump count, since init's clear probe waits on the GPU.
    #[buckminster_test_support::test]
    fn init_reaches_ready_within_bounded_time() {
        let demesne = ok(demesne_create(), "demesne create failed");
        ok(render_init_start(demesne), "init start failed");
        let started = std::time::Instant::now();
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
            assert!(
                started.elapsed() < std::time::Duration::from_secs(30),
                "render init never became ready within 30s"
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

    // A demesne whose init is waiting on its clear probe.
    fn probing_demesne() -> Rid<handle::Demesne> {
        let demesne = ok(demesne_create(), "demesne create failed");
        ok(render_init_start(demesne), "init start failed");
        for _ in 0..1000 {
            ok(render_pump(demesne), "pump failed");
            let probing = ok(
                with_demesne(demesne, |d| {
                    let state = state_mut(d).expect("init_start attached the render state");
                    Ok(matches!(state.core.stage, Stage::Probing { .. }))
                }),
                "stage read failed",
            );
            if probing {
                return demesne;
            }
        }
        panic!("render init never reached its clear probe");
    }

    // The probe's readback completes only inside ProcessEvents, so without the wait's own it would still be pending.
    #[buckminster_test_support::test]
    fn waiting_for_the_gpu_finishes_work_submitted_before_the_device_is_ready() {
        let demesne = probing_demesne();
        // Neither of these has anything to wait for.
        let bare = ok(demesne_create(), "demesne create failed");
        let requesting = ok(demesne_create(), "demesne create failed");
        ok(render_init_start(requesting), "init start failed");
        crate::surface::render_wait_idle();
        let finished = ok(
            with_demesne(demesne, |d| {
                let state = state_mut(d).expect("init_start attached the render state");
                let probe = state
                    .core
                    .probe
                    .as_ref()
                    .expect("a probing demesne has its probe");
                Ok(!matches!(
                    probe.outcome(),
                    crate::workaround::ClearProbeOutcome::Pending
                ))
            }),
            "probe read failed",
        );
        assert!(finished);
        for each in [demesne, bare, requesting] {
            ok(demesne_destroy(each), "demesne destroy failed");
        }
    }

    // Settles a probing demesne's probe with `outcome`, then reports what the next pump says and whether the clear draw was armed.
    fn settle_with(outcome: crate::workaround::ClearProbeOutcome) -> (RenderInitStatus, bool) {
        let demesne = probing_demesne();
        ok(
            with_demesne(demesne, |d| {
                let raw = demesne.raw();
                let state = state_mut(d).expect("init_start attached the render state");
                settle_probe(&mut state.core, outcome, raw);
                Ok(())
            }),
            "injection failed",
        );
        let status = ok(render_pump(demesne), "pump failed");
        let armed = ok(
            with_demesne(demesne, |d| {
                Ok(state_mut(d)
                    .expect("init_start attached the render state")
                    .workarounds
                    .clear_draw
                    .is_some())
            }),
            "workaround read failed",
        );
        ok(demesne_destroy(demesne), "demesne destroy failed");
        (status, armed)
    }

    // An exact clear leaves the clear draw off; an f32 neighbour arms it.
    #[buckminster_test_support::test]
    fn the_clear_probe_arms_the_clear_draw_only_for_an_f32_neighbour() {
        use crate::workaround::ClearProbeOutcome::Read;
        assert_eq!(
            settle_with(Read(16_777_217)),
            (RenderInitStatus::Ready, false)
        );
        assert_eq!(
            settle_with(Read(16_777_216)),
            (RenderInitStatus::Ready, true)
        );
    }

    // A probe that can't gather its evidence fails init rather than guessing.
    #[buckminster_test_support::test]
    fn a_clear_probe_that_proves_nothing_fails_init() {
        for _ in 0..2 {
            log.expect(log::Level::Error, |record| {
                record.target == "buckminster_rll::render"
                    && record.message.contains("integer clear probe")
            });
        }
        use crate::workaround::ClearProbeOutcome::{Failed, Read};
        assert_eq!(settle_with(Read(0)).0, RenderInitStatus::Failed);
        assert_eq!(
            settle_with(Failed(String::from("injected failure"))).0,
            RenderInitStatus::Failed
        );
    }

    // Destroying a demesne with its probe's readback in flight releases the probe before the device.
    #[buckminster_test_support::test]
    fn destroy_mid_probe_is_clean() {
        let demesne = probing_demesne();
        ok(demesne_destroy(demesne), "destroy mid-probe failed");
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
        let slot = Arc::new(Mutex::new(&LOCK_RLL_POP_DONE, PopDone::default()));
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
            slot: Arc::new(Mutex::new(&LOCK_RLL_POP_DONE, PopDone::default())),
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
            slot: Arc::new(Mutex::new(&LOCK_RLL_POP_DONE, PopDone::default())),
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
