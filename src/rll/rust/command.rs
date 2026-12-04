//! Recording and submitting GPU work, WebGPU's way: a command encoder records render passes, finishing it yields a command buffer, and the queue submits command buffers. Encoders, passes and command buffers are transients, ended by consuming (Finish, End, Submit) or abandoned early by Destroy, webgpu.h's release; one left alive leaks until demesne teardown, with a leak report.

use std::ptr;

use buckminster_core::ffi::{FfiError, buckminster_export, buckminster_object};
use buckminster_core::rid::Rid;
use buckminster_webgpu_sys::webgpu as wg;

use crate::handle;
use crate::render::{DeviceCtx, PassCtx, QueueCtx, resolve};
use crate::render::{RenderDevice, RenderQueue};
use crate::vocab::{RenderPassDescriptor, no_label};

pub(crate) struct CommandEncoderEntry {
    encoder: wg::WGPUCommandEncoder,
}
// Raw wgpu handles; same justification as RenderCore.
unsafe impl Send for CommandEncoderEntry {}

impl Drop for CommandEncoderEntry {
    fn drop(&mut self) {
        if !self.encoder.is_null() {
            unsafe { wg::wgpuCommandEncoderRelease(self.encoder) };
        }
    }
}

/// Records GPU work into a command buffer: begin render passes on it, then Finish it.
#[buckminster_object(prefix = render_command_encoder, marker = crate::handle::CommandEncoder, access = crate::render::command_encoder_children, scope = crate::render::DeviceScope, cs_class)]
impl CommandEncoderEntry {
    /// Creates a command encoder.
    #[object(create(on = RenderDevice, name = create_command_encoder))]
    pub(crate) fn create(ctx: DeviceCtx) -> Result<CommandEncoderEntry, FfiError> {
        let gpu = ctx.ready("render_command_encoder_create")?;
        let encoder = unsafe { wg::wgpuDeviceCreateCommandEncoder(gpu.device, ptr::null()) };
        Ok(CommandEncoderEntry { encoder })
    }

    /// Abandons the encoder and the work recorded on it, releasing it now rather than at demesne teardown. Finish is the normal end.
    #[object(destroy)]
    fn destroy(self) {}
}

pub(crate) struct CommandBufferEntry {
    commands: wg::WGPUCommandBuffer,
}
unsafe impl Send for CommandBufferEntry {}

impl Drop for CommandBufferEntry {
    fn drop(&mut self) {
        if !self.commands.is_null() {
            unsafe { wg::wgpuCommandBufferRelease(self.commands) };
        }
    }
}

/// Finished GPU work, ready for the queue's Submit, which consumes it.
#[buckminster_object(prefix = render_command_buffer, marker = crate::handle::CommandBuffer, access = crate::render::command_buffer_children, scope = crate::render::DeviceScope, cs_class)]
impl CommandBufferEntry {
    /// Finishes recording, ending the encoder; a pass still open on it fails the call.
    #[object(create(on = encoder, name = finish))]
    pub(crate) fn finish(
        _ctx: DeviceCtx,
        #[buckminster(consumes)] encoder: CommandEncoderEntry,
    ) -> CommandBufferEntry {
        let commands = unsafe { wg::wgpuCommandEncoderFinish(encoder.encoder, ptr::null()) };
        CommandBufferEntry { commands }
    }

    /// Abandons the command buffer unsubmitted, releasing it now rather than at demesne teardown. Submit is the normal end.
    #[object(destroy)]
    fn destroy(self) {}
}

pub(crate) struct RenderPassEncoderEntry {
    pass: wg::WGPURenderPassEncoder,
}
unsafe impl Send for RenderPassEncoderEntry {}

impl Drop for RenderPassEncoderEntry {
    fn drop(&mut self) {
        if !self.pass.is_null() {
            unsafe { wg::wgpuRenderPassEncoderRelease(self.pass) };
        }
    }
}

/// Records one render pass's draws; End it before its encoder's Finish.
#[buckminster_object(prefix = render_pass_encoder, marker = crate::handle::RenderPassEncoder, access = crate::render::render_pass_encoder_children, scope = crate::render::PassScope, cs_class)]
impl RenderPassEncoderEntry {
    /// Begins a render pass.
    #[object(create(on = encoder, name = begin_render_pass))]
    pub(crate) fn begin(
        ctx: PassCtx<'_>,
        encoder: Rid<handle::CommandEncoder>,
        descriptor: RenderPassDescriptor<'_>,
    ) -> Result<RenderPassEncoderEntry, FfiError> {
        const CALL: &str = "render_pass_encoder_begin";
        let raw_encoder = resolve(ctx.encoders, encoder, CALL, "command encoder")?.encoder;
        let attachments = descriptor
            .color_attachments
            .iter()
            .map(|attachment| {
                let view = resolve(ctx.views, attachment.view, CALL, "texture view")?.view;
                let clear = attachment.clear_value;
                Ok(wg::WGPURenderPassColorAttachment {
                    nextInChain: ptr::null_mut(),
                    view,
                    depthSlice: wg::WGPU_DEPTH_SLICE_UNDEFINED,
                    resolveTarget: ptr::null_mut(),
                    loadOp: attachment.load_op.to_wgpu(),
                    storeOp: attachment.store_op.to_wgpu(),
                    clearValue: wg::WGPUColor {
                        r: clear.r,
                        g: clear.g,
                        b: clear.b,
                        a: clear.a,
                    },
                })
            })
            .collect::<Result<Vec<_>, FfiError>>()?;
        let raw = wg::WGPURenderPassDescriptor {
            nextInChain: ptr::null_mut(),
            label: no_label(),
            colorAttachmentCount: attachments.len(),
            colorAttachments: attachments.as_ptr(),
            depthStencilAttachment: ptr::null(),
            occlusionQuerySet: ptr::null_mut(),
            timestampWrites: ptr::null(),
        };
        let pass = unsafe { wg::wgpuCommandEncoderBeginRenderPass(raw_encoder, &raw) };
        Ok(RenderPassEncoderEntry { pass })
    }

    /// Sets the pipeline later draws use.
    #[expect(unused_variables)]
    pub(crate) fn set_pipeline(
        &mut self,
        pass: Rid<handle::RenderPassEncoder>,
        ctx: PassCtx<'_>,
        pipeline: Rid<handle::RenderPipeline>,
    ) -> Result<(), FfiError> {
        let raw = resolve(
            ctx.pipelines,
            pipeline,
            "render_pass_encoder_set_pipeline",
            "render pipeline",
        )?
        .pipeline;
        unsafe { wg::wgpuRenderPassEncoderSetPipeline(self.pass, raw) };
        Ok(())
    }

    /// Binds a range of a buffer as vertex buffer `slot`: from `offset` to the end, or `size` bytes.
    #[expect(unused_variables)]
    pub(crate) fn set_vertex_buffer(
        &mut self,
        pass: Rid<handle::RenderPassEncoder>,
        ctx: PassCtx<'_>,
        slot: u32,
        buffer: Rid<handle::Buffer>,
        #[buckminster(default = 0)] offset: u64,
        size: Option<u64>,
    ) -> Result<(), FfiError> {
        let raw = resolve(
            ctx.buffers,
            buffer,
            "render_pass_encoder_set_vertex_buffer",
            "buffer",
        )?
        .buffer;
        unsafe {
            wg::wgpuRenderPassEncoderSetVertexBuffer(
                self.pass,
                slot,
                raw,
                offset,
                // webgpu.h's WGPU_WHOLE_SIZE (UINT64_MAX), a macro bindgen leaves out.
                size.unwrap_or(u64::MAX),
            )
        };
        Ok(())
    }

    /// Draws primitives from the bound vertex buffers.
    #[expect(unused_variables)]
    pub(crate) fn draw(
        &mut self,
        pass: Rid<handle::RenderPassEncoder>,
        ctx: PassCtx<'_>,
        vertex_count: u32,
        #[buckminster(default = 1)] instance_count: u32,
        #[buckminster(default = 0)] first_vertex: u32,
        #[buckminster(default = 0)] first_instance: u32,
    ) {
        unsafe {
            wg::wgpuRenderPassEncoderDraw(
                self.pass,
                vertex_count,
                instance_count,
                first_vertex,
                first_instance,
            )
        };
    }

    /// Ends the pass.
    #[object(consume)]
    #[expect(unused_variables)]
    pub(crate) fn end(self, pass: Rid<handle::RenderPassEncoder>, ctx: PassCtx<'_>) {
        unsafe { wg::wgpuRenderPassEncoderEnd(self.pass) };
        // Drop releases the pass.
    }

    /// Abandons the pass without ending it, releasing it now rather than at demesne teardown. Its encoder is then invalid, so the encoder's Finish fails; End is the normal end.
    #[object(destroy)]
    fn destroy(self) {}
}

/// Submits command buffers for execution, in order, consuming them.
#[buckminster_export(on = RenderQueue, name = submit, access = crate::render::queue_access, scope = crate::render::DeviceScope)]
pub(crate) fn render_queue_submit(
    ctx: QueueCtx<'_>,
    #[buckminster(consumes)] command_buffers: Vec<CommandBufferEntry>,
) {
    let Some(gpu) = ctx.device.gpu() else {
        // A live command buffer implies Ready, so before Ready the list is empty and there is nothing to submit.
        return;
    };
    let raw: Vec<wg::WGPUCommandBuffer> = command_buffers
        .iter()
        .map(|buffer| buffer.commands)
        .collect();
    unsafe { wg::wgpuQueueSubmit(gpu.queue, raw.len(), raw.as_ptr()) };
}

/// Writes `data`, the bytes of any plain data (vertices, indices, uniform structs), into the buffer at byte `offset`, ahead of any work submitted after it. WebGPU requires the offset and the data's byte size to be multiples of 4.
#[buckminster_export(on = RenderQueue, name = write_buffer, access = crate::render::queue_access, scope = crate::render::DeviceScope)]
pub(crate) fn render_queue_write_buffer(
    ctx: QueueCtx<'_>,
    buffer: Rid<handle::Buffer>,
    offset: u64,
    #[buckminster(bytes_of)] data: &[u8],
) -> Result<(), FfiError> {
    // Resolved first: a live buffer implies Ready.
    let raw = resolve(ctx.buffers, buffer, "render_queue_write_buffer", "buffer")?.buffer;
    let gpu = ctx.device.live();
    unsafe { wg::wgpuQueueWriteBuffer(gpu.queue, raw, offset, data.as_ptr().cast(), data.len()) };
    Ok(())
}
