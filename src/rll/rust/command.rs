//! Recording and submitting GPU work, WebGPU's way, plus the queue's uploads: a command encoder records render passes, finishing it yields a command buffer, and the queue submits command buffers. Encoders, passes and command buffers are transients, ended by consuming (Finish, End, Submit) or abandoned early by Destroy, webgpu.h's release; one left alive leaks until demesne teardown, with a leak report.

use std::ptr;

use buckminster_core::ffi::{FfiCode, FfiError, buckminster_export, buckminster_object};
use buckminster_core::rid::Rid;
use buckminster_webgpu_sys::webgpu as wg;

use crate::handle;
use crate::render::{DeviceCtx, PassCtx, QueueCtx, resolve};
use crate::render::{RenderDevice, RenderQueue};
use crate::vocab::{
    ClearKind, RenderExtent3D, RenderIndexFormat, RenderLoadOp, RenderPassColorAttachment,
    RenderPassDescriptor, RenderTexelCopyBufferLayout, RenderTexelCopyTextureInfo, no_label,
};
use crate::workaround::clear_draw_needed;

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
    pub(crate) fn destroy(self) {}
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
        let mut attachments = descriptor
            .color_attachments
            .iter()
            .enumerate()
            .map(|(index, attachment)| {
                let view = resolve(ctx.views, attachment.view, CALL, "texture view")?;
                let clear = clear_color(&attachment, view.format.clear_kind()).map_err(|why| {
                    FfiError::new(
                        FfiCode::InvalidArgument,
                        format!("{CALL}: color_attachments[{index}]: {why}"),
                    )
                })?;
                let drawn = ctx.workarounds.clear_draw.as_ref().and_then(|clear_draw| {
                    integer_clear_bits(&attachment)
                        .filter(|&bits| clear_draw_needed(view.format, bits))
                        .map(|bits| (clear_draw, view.format, bits))
                });
                let raw = wg::WGPURenderPassColorAttachment {
                    nextInChain: ptr::null_mut(),
                    view: view.view,
                    depthSlice: wg::WGPU_DEPTH_SLICE_UNDEFINED,
                    resolveTarget: ptr::null_mut(),
                    loadOp: attachment.load_op.to_wgpu(),
                    storeOp: attachment.store_op.to_wgpu(),
                    clearValue: clear,
                };
                Ok((raw, drawn))
            })
            .collect::<Result<Vec<_>, FfiError>>()?;
        let depth = descriptor
            .depth_stencil_attachment
            .map(|attachment| {
                let view = resolve(ctx.views, attachment.view, CALL, "texture view")?.view;
                Ok::<_, FfiError>(wg::WGPURenderPassDepthStencilAttachment {
                    nextInChain: ptr::null_mut(),
                    view,
                    depthLoadOp: attachment.depth_load_op.to_wgpu(),
                    depthStoreOp: attachment.depth_store_op.to_wgpu(),
                    depthClearValue: attachment.depth_clear_value,
                    depthReadOnly: 0,
                    // Undefined, as WebGPU requires of a format without stencil.
                    stencilLoadOp: wg::WGPULoadOp_WGPULoadOp_Undefined,
                    stencilStoreOp: wg::WGPUStoreOp_WGPUStoreOp_Undefined,
                    stencilClearValue: 0,
                    stencilReadOnly: 0,
                })
            })
            .transpose()?;
        // Recorded only once every attachment, depth included, has passed its checks, so a refused begin leaves the encoder untouched.
        for (raw, drawn) in &mut attachments {
            if let Some((clear_draw, format, bits)) = drawn {
                clear_draw.record(raw_encoder, raw.view, *format, *bits);
                raw.loadOp = wg::WGPULoadOp_WGPULoadOp_Load;
            }
        }
        let attachments: Vec<wg::WGPURenderPassColorAttachment> =
            attachments.into_iter().map(|(raw, _)| raw).collect();
        let raw = wg::WGPURenderPassDescriptor {
            nextInChain: ptr::null_mut(),
            label: no_label(),
            colorAttachmentCount: attachments.len(),
            colorAttachments: attachments.as_ptr(),
            depthStencilAttachment: depth.as_ref().map_or(ptr::null(), |depth| {
                depth as *const wg::WGPURenderPassDepthStencilAttachment
            }),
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

    /// Binds a range of a buffer as the index buffer: from `offset` to the end, or `size` bytes.
    #[expect(unused_variables)]
    pub(crate) fn set_index_buffer(
        &mut self,
        pass: Rid<handle::RenderPassEncoder>,
        ctx: PassCtx<'_>,
        buffer: Rid<handle::Buffer>,
        format: RenderIndexFormat,
        #[buckminster(default = 0)] offset: u64,
        size: Option<u64>,
    ) -> Result<(), FfiError> {
        let raw = resolve(
            ctx.buffers,
            buffer,
            "render_pass_encoder_set_index_buffer",
            "buffer",
        )?
        .buffer;
        unsafe {
            wg::wgpuRenderPassEncoderSetIndexBuffer(
                self.pass,
                raw,
                format.to_wgpu(),
                offset,
                // webgpu.h's WGPU_WHOLE_SIZE (UINT64_MAX), a macro bindgen leaves out.
                size.unwrap_or(u64::MAX),
            )
        };
        Ok(())
    }

    /// Binds a bind group at group `index` for later draws. `dynamic_offsets` holds one byte offset per dynamic-offset binding of its layout, in binding order.
    #[expect(unused_variables)]
    pub(crate) fn set_bind_group(
        &mut self,
        pass: Rid<handle::RenderPassEncoder>,
        ctx: PassCtx<'_>,
        index: u32,
        group: Rid<handle::BindGroup>,
        #[buckminster(default = [])] dynamic_offsets: &[u32],
    ) -> Result<(), FfiError> {
        let raw = resolve(
            ctx.bind_groups,
            group,
            "render_pass_encoder_set_bind_group",
            "bind group",
        )?
        .group;
        unsafe {
            wg::wgpuRenderPassEncoderSetBindGroup(
                self.pass,
                index,
                raw,
                dynamic_offsets.len(),
                dynamic_offsets.as_ptr(),
            )
        };
        Ok(())
    }

    /// Sets the scissor rect: later draws write only the pixels inside it, `width` x `height` from (`x`, `y`), in the attachments' pixels from their top-left. It must lie within the attachments, which is checked as WebGPU's validation, so a rect past them is a device error. A pass starts with the whole attachment.
    #[expect(unused_variables)]
    pub(crate) fn set_scissor_rect(
        &mut self,
        pass: Rid<handle::RenderPassEncoder>,
        ctx: PassCtx<'_>,
        x: u32,
        y: u32,
        width: u32,
        height: u32,
    ) {
        unsafe { wg::wgpuRenderPassEncoderSetScissorRect(self.pass, x, y, width, height) };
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

    /// Draws indexed primitives: `index_count` indices from the bound index buffer, each offset by `base_vertex`, select the vertices.
    #[expect(unused_variables, clippy::too_many_arguments)]
    pub(crate) fn draw_indexed(
        &mut self,
        pass: Rid<handle::RenderPassEncoder>,
        ctx: PassCtx<'_>,
        index_count: u32,
        #[buckminster(default = 1)] instance_count: u32,
        #[buckminster(default = 0)] first_index: u32,
        #[buckminster(default = 0)] base_vertex: i32,
        #[buckminster(default = 0)] first_instance: u32,
    ) {
        unsafe {
            wg::wgpuRenderPassEncoderDrawIndexed(
                self.pass,
                index_count,
                instance_count,
                first_index,
                base_vertex,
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

/// Writes `data`, laid out as `data_layout` describes, into the `size` region of a texture at `destination`, ahead of any work submitted after it. The texture needs CopyDst usage.
#[buckminster_export(on = RenderQueue, name = write_texture, access = crate::render::queue_access, scope = crate::render::DeviceScope)]
pub(crate) fn render_queue_write_texture(
    ctx: QueueCtx<'_>,
    destination: RenderTexelCopyTextureInfo<'_>,
    #[buckminster(bytes_of)] data: &[u8],
    data_layout: RenderTexelCopyBufferLayout<'_>,
    size: RenderExtent3D<'_>,
) -> Result<(), FfiError> {
    // Resolved first: a live texture implies Ready.
    let entry = resolve(
        ctx.textures,
        destination.texture,
        "render_queue_write_texture",
        "texture",
    )?;
    let raw = entry.texture;
    // Checked here rather than left to WebGPU, whose validation errors reach the browser host only later: every host refuses a short write at the call.
    if let Some(texel) = entry.texel_format().texel_bytes() {
        let row = u64::from(size.width) * u64::from(texel);
        let rows = u64::from(size.height) * u64::from(size.depth_or_array_layers);
        let stride = data_layout.bytes_per_row.map_or(row, u64::from);
        if rows > 0 && stride < row {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "render_queue_write_texture: rows of {} texels need {row} bytes each, but bytes_per_row is {stride}",
                    size.width
                ),
            ));
        }
        let needed = if rows == 0 {
            0
        } else {
            data_layout.offset + stride * (rows - 1) + row
        };
        if (data.len() as u64) < needed {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "render_queue_write_texture: a {}x{}x{} write needs {needed} bytes from offset {}, but data holds {}",
                    size.width,
                    size.height,
                    size.depth_or_array_layers,
                    data_layout.offset,
                    data.len()
                ),
            ));
        }
    }
    let gpu = ctx.device.live();
    let origin = destination.origin;
    let raw_destination = wg::WGPUTexelCopyTextureInfo {
        texture: raw,
        mipLevel: destination.mip_level,
        origin: wg::WGPUOrigin3D {
            x: origin.x,
            y: origin.y,
            z: origin.z,
        },
        aspect: wg::WGPUTextureAspect_WGPUTextureAspect_All,
    };
    let raw_layout = wg::WGPUTexelCopyBufferLayout {
        offset: data_layout.offset,
        // webgpu.h's WGPU_COPY_STRIDE_UNDEFINED (UINT32_MAX), a macro bindgen leaves out.
        bytesPerRow: data_layout.bytes_per_row.unwrap_or(u32::MAX),
        rowsPerImage: data_layout.rows_per_image.unwrap_or(u32::MAX),
    };
    let raw_size = wg::WGPUExtent3D {
        width: size.width,
        height: size.height,
        depthOrArrayLayers: size.depth_or_array_layers,
    };
    unsafe {
        wg::wgpuQueueWriteTexture(
            gpu.queue,
            &raw_destination,
            data.as_ptr().cast(),
            data.len(),
            &raw_layout,
            &raw_size,
        )
    };
    Ok(())
}

/// An integer Clear's value as each channel's 32 bits (an i32 as its two's complement), or None for a float clear or a Load.
fn integer_clear_bits(attachment: &RenderPassColorAttachment<'_>) -> Option<[u32; 4]> {
    if attachment.load_op != RenderLoadOp::Clear {
        return None;
    }
    if let Some(clear) = attachment.clear_value_uint {
        return Some([clear.x, clear.y, clear.z, clear.w]);
    }
    attachment
        .clear_value_sint
        .map(|clear| [clear.x, clear.y, clear.z, clear.w].map(|value| value as u32))
}

/// The clear a color attachment writes, widened to WebGPU's doubles (exact for every u32 and i32): a Clear load takes exactly the clear value for its format's kind, and a Load takes none, so a clear that would be ignored or misread is refused rather than guessed at.
fn clear_color(
    attachment: &RenderPassColorAttachment<'_>,
    kind: ClearKind,
) -> Result<wg::WGPUColor, String> {
    let given = [
        (
            ClearKind::Float,
            attachment.clear_value.is_some(),
            "clear_value",
        ),
        (
            ClearKind::Uint,
            attachment.clear_value_uint.is_some(),
            "clear_value_uint",
        ),
        (
            ClearKind::Sint,
            attachment.clear_value_sint.is_some(),
            "clear_value_sint",
        ),
    ];
    if attachment.load_op != RenderLoadOp::Clear {
        if let Some((_, _, name)) = given.iter().find(|(_, present, _)| *present) {
            return Err(format!(
                "{name} given with a {:?}, which clears nothing",
                attachment.load_op
            ));
        }
        return Ok(wg::WGPUColor {
            r: 0.0,
            g: 0.0,
            b: 0.0,
            a: 0.0,
        });
    }
    let (_, _, expected) = given
        .iter()
        .find(|(given_kind, _, _)| *given_kind == kind)
        .expect("every kind has a field");
    if let Some((_, _, name)) = given
        .iter()
        .find(|(given_kind, present, _)| *present && *given_kind != kind)
    {
        return Err(format!(
            "{name} given, but the target's format takes {expected}"
        ));
    }
    match kind {
        ClearKind::Float => attachment.clear_value.map(|color| wg::WGPUColor {
            r: color.r.into(),
            g: color.g.into(),
            b: color.b.into(),
            a: color.a.into(),
        }),
        ClearKind::Uint => attachment.clear_value_uint.map(|clear| wg::WGPUColor {
            r: clear.x.into(),
            g: clear.y.into(),
            b: clear.z.into(),
            a: clear.w.into(),
        }),
        ClearKind::Sint => attachment.clear_value_sint.map(|clear| wg::WGPUColor {
            r: clear.x.into(),
            g: clear.y.into(),
            b: clear.z.into(),
            a: clear.w.into(),
        }),
    }
    .ok_or_else(|| {
        format!("a Clear load needs {expected}, the clear value for the target's format")
    })
}
