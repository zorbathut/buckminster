//! The RLL's public vocabulary: WebGPU's enums, flag sets and descriptors with `GPU` renamed `Render`, carrying only the values the RLL honors, plus their mapping onto webgpu.h. Descriptors are in-only parameter trees (ffi/desc.rs); a descriptor's lifetime is the borrow of one call.

use std::marker::PhantomData;

use buckminster_core::ffi::desc::DescList;
use buckminster_core::ffi::{Flags, buckminster_descriptor, buckminster_enum};
use buckminster_core::rid::Rid;
use buckminster_webgpu_sys::webgpu as wg;

use crate::handle;

/// A texture's texel format.
#[buckminster_enum(public)]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum RenderTextureFormat {
    Rgba8Unorm = 0,
    Rgba8UnormSrgb = 1,
    Bgra8Unorm = 2,
    Bgra8UnormSrgb = 3,
}

impl RenderTextureFormat {
    pub(crate) fn to_wgpu(self) -> wg::WGPUTextureFormat {
        match self {
            RenderTextureFormat::Rgba8Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_RGBA8Unorm,
            RenderTextureFormat::Rgba8UnormSrgb => {
                wg::WGPUTextureFormat_WGPUTextureFormat_RGBA8UnormSrgb
            }
            RenderTextureFormat::Bgra8Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_BGRA8Unorm,
            RenderTextureFormat::Bgra8UnormSrgb => {
                wg::WGPUTextureFormat_WGPUTextureFormat_BGRA8UnormSrgb
            }
        }
    }

    /// Every format, for the reverse mapping; `to_wgpu`'s exhaustive match is what a new variant must update first, and the vocabulary test pins this list to it.
    pub(crate) const ALL: [RenderTextureFormat; 4] = [
        RenderTextureFormat::Rgba8Unorm,
        RenderTextureFormat::Rgba8UnormSrgb,
        RenderTextureFormat::Bgra8Unorm,
        RenderTextureFormat::Bgra8UnormSrgb,
    ];

    /// None for a provider format outside the vocabulary.
    pub(crate) fn from_wgpu(format: wg::WGPUTextureFormat) -> Option<RenderTextureFormat> {
        RenderTextureFormat::ALL
            .into_iter()
            .find(|candidate| candidate.to_wgpu() == format)
    }
}

/// How a buffer may be used.
#[buckminster_enum(public, flags)]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum RenderBufferUsage {
    CopySrc = 1,
    CopyDst = 2,
    Vertex = 4,
}

impl RenderBufferUsage {
    pub(crate) const ALL: [RenderBufferUsage; 3] = [
        RenderBufferUsage::CopySrc,
        RenderBufferUsage::CopyDst,
        RenderBufferUsage::Vertex,
    ];

    fn to_wgpu(self) -> wg::WGPUBufferUsage {
        match self {
            RenderBufferUsage::CopySrc => wg::WGPUBufferUsage_CopySrc,
            RenderBufferUsage::CopyDst => wg::WGPUBufferUsage_CopyDst,
            RenderBufferUsage::Vertex => wg::WGPUBufferUsage_Vertex,
        }
    }
}

pub(crate) fn buffer_usage_to_wgpu(usage: Flags<RenderBufferUsage>) -> wg::WGPUBufferUsage {
    RenderBufferUsage::ALL
        .into_iter()
        .filter(|flag| usage.contains(*flag))
        .fold(wg::WGPUBufferUsage_None, |bits, flag| bits | flag.to_wgpu())
}

/// How a texture may be used.
#[buckminster_enum(public, flags)]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum RenderTextureUsage {
    CopySrc = 1,
    CopyDst = 2,
    RenderAttachment = 4,
}

impl RenderTextureUsage {
    pub(crate) const ALL: [RenderTextureUsage; 3] = [
        RenderTextureUsage::CopySrc,
        RenderTextureUsage::CopyDst,
        RenderTextureUsage::RenderAttachment,
    ];

    fn to_wgpu(self) -> wg::WGPUTextureUsage {
        match self {
            RenderTextureUsage::CopySrc => wg::WGPUTextureUsage_CopySrc,
            RenderTextureUsage::CopyDst => wg::WGPUTextureUsage_CopyDst,
            RenderTextureUsage::RenderAttachment => wg::WGPUTextureUsage_RenderAttachment,
        }
    }
}

pub(crate) fn texture_usage_to_wgpu(usage: Flags<RenderTextureUsage>) -> wg::WGPUTextureUsage {
    RenderTextureUsage::ALL
        .into_iter()
        .filter(|flag| usage.contains(*flag))
        .fold(wg::WGPUTextureUsage_None, |bits, flag| {
            bits | flag.to_wgpu()
        })
}

/// The type and component count of one vertex attribute.
#[buckminster_enum(public)]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum RenderVertexFormat {
    Float32x2 = 0,
    Float32x3 = 1,
    Float32x4 = 2,
}

impl RenderVertexFormat {
    pub(crate) fn to_wgpu(self) -> wg::WGPUVertexFormat {
        match self {
            RenderVertexFormat::Float32x2 => wg::WGPUVertexFormat_WGPUVertexFormat_Float32x2,
            RenderVertexFormat::Float32x3 => wg::WGPUVertexFormat_WGPUVertexFormat_Float32x3,
            RenderVertexFormat::Float32x4 => wg::WGPUVertexFormat_WGPUVertexFormat_Float32x4,
        }
    }
}

/// Whether a vertex buffer advances per vertex or per instance.
#[buckminster_enum(public)]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum RenderVertexStepMode {
    Vertex = 0,
    Instance = 1,
}

impl RenderVertexStepMode {
    pub(crate) fn to_wgpu(self) -> wg::WGPUVertexStepMode {
        match self {
            RenderVertexStepMode::Vertex => wg::WGPUVertexStepMode_WGPUVertexStepMode_Vertex,
            RenderVertexStepMode::Instance => wg::WGPUVertexStepMode_WGPUVertexStepMode_Instance,
        }
    }
}

/// How vertices assemble into primitives.
#[buckminster_enum(public)]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum RenderPrimitiveTopology {
    TriangleList = 0,
    TriangleStrip = 1,
}

impl RenderPrimitiveTopology {
    pub(crate) fn to_wgpu(self) -> wg::WGPUPrimitiveTopology {
        match self {
            RenderPrimitiveTopology::TriangleList => {
                wg::WGPUPrimitiveTopology_WGPUPrimitiveTopology_TriangleList
            }
            RenderPrimitiveTopology::TriangleStrip => {
                wg::WGPUPrimitiveTopology_WGPUPrimitiveTopology_TriangleStrip
            }
        }
    }
}

/// What a render pass does with an attachment's contents as it begins.
#[buckminster_enum(public)]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum RenderLoadOp {
    Load = 0,
    Clear = 1,
}

impl RenderLoadOp {
    pub(crate) fn to_wgpu(self) -> wg::WGPULoadOp {
        match self {
            RenderLoadOp::Load => wg::WGPULoadOp_WGPULoadOp_Load,
            RenderLoadOp::Clear => wg::WGPULoadOp_WGPULoadOp_Clear,
        }
    }
}

/// What a render pass does with an attachment's contents as it ends.
#[buckminster_enum(public)]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum RenderStoreOp {
    Store = 0,
    Discard = 1,
}

impl RenderStoreOp {
    pub(crate) fn to_wgpu(self) -> wg::WGPUStoreOp {
        match self {
            RenderStoreOp::Store => wg::WGPUStoreOp_WGPUStoreOp_Store,
            RenderStoreOp::Discard => wg::WGPUStoreOp_WGPUStoreOp_Discard,
        }
    }
}

/// One attribute of a vertex buffer layout.
#[buckminster_descriptor(public)]
#[derive(Clone, Copy)]
pub struct RenderVertexAttribute<'a> {
    pub format: RenderVertexFormat,
    /// The attribute's byte offset within one vertex.
    pub offset: u64,
    /// The shader input location the attribute feeds.
    pub shader_location: u32,
    pub lifetime: PhantomData<&'a ()>,
}

/// A color, each channel linear and unclamped.
#[buckminster_descriptor(public)]
#[derive(Clone, Copy)]
pub struct RenderColor<'a> {
    #[buckminster(default = 0.0)]
    pub r: f64,
    #[buckminster(default = 0.0)]
    pub g: f64,
    #[buckminster(default = 0.0)]
    pub b: f64,
    #[buckminster(default = 0.0)]
    pub a: f64,
    pub lifetime: PhantomData<&'a ()>,
}

/// A buffer to create.
#[buckminster_descriptor(public)]
#[derive(Clone, Copy)]
pub struct RenderBufferDescriptor<'a> {
    /// The size in bytes.
    pub size: u64,
    pub usage: Flags<RenderBufferUsage>,
    pub lifetime: PhantomData<&'a ()>,
}

/// A two-dimensional texture to create, with one mip level and one sample.
#[buckminster_descriptor(public)]
#[derive(Clone, Copy)]
pub struct RenderTextureDescriptor<'a> {
    pub width: u32,
    pub height: u32,
    pub format: RenderTextureFormat,
    pub usage: Flags<RenderTextureUsage>,
    pub lifetime: PhantomData<&'a ()>,
}

/// A shader module to create from WGSL source.
#[buckminster_descriptor(public)]
#[derive(Clone, Copy)]
pub struct RenderShaderModuleDescriptor<'a> {
    /// The WGSL source, such as a generated `Shader<Name>.Wgsl` constant.
    pub code: &'a str,
}

/// The layout of one vertex buffer a pipeline reads.
#[buckminster_descriptor(public)]
#[derive(Clone, Copy)]
pub struct RenderVertexBufferLayout<'a> {
    /// The byte stride between consecutive elements.
    pub array_stride: u64,
    #[buckminster(default = Vertex)]
    pub step_mode: RenderVertexStepMode,
    pub attributes: DescList<'a, RenderVertexAttribute<'a>>,
}

/// A pipeline's vertex stage.
#[buckminster_descriptor(public)]
#[derive(Clone, Copy)]
pub struct RenderVertexState<'a> {
    pub module: Rid<handle::ShaderModule>,
    pub entry_point: &'a str,
    pub buffers: DescList<'a, RenderVertexBufferLayout<'a>>,
}

/// One color target a fragment stage writes.
#[buckminster_descriptor(public)]
#[derive(Clone, Copy)]
pub struct RenderColorTargetState<'a> {
    pub format: RenderTextureFormat,
    pub lifetime: PhantomData<&'a ()>,
}

/// A pipeline's fragment stage.
#[buckminster_descriptor(public)]
#[derive(Clone, Copy)]
pub struct RenderFragmentState<'a> {
    pub module: Rid<handle::ShaderModule>,
    pub entry_point: &'a str,
    pub targets: DescList<'a, RenderColorTargetState<'a>>,
}

/// How a pipeline assembles primitives.
#[buckminster_descriptor(public)]
#[derive(Clone, Copy)]
pub struct RenderPrimitiveState<'a> {
    #[buckminster(default = TriangleList)]
    pub topology: RenderPrimitiveTopology,
    pub lifetime: PhantomData<&'a ()>,
}

/// A render pipeline to create. Its layout is always derived from the shaders (WebGPU's `auto`).
#[buckminster_descriptor(public)]
#[derive(Clone, Copy)]
pub struct RenderPipelineDescriptor<'a> {
    pub vertex: RenderVertexState<'a>,
    pub primitive: RenderPrimitiveState<'a>,
    pub fragment: Option<RenderFragmentState<'a>>,
}

/// One color attachment of a render pass.
#[buckminster_descriptor(public)]
#[derive(Clone, Copy)]
pub struct RenderPassColorAttachment<'a> {
    pub view: Rid<handle::TextureView>,
    pub load_op: RenderLoadOp,
    pub store_op: RenderStoreOp,
    /// The color a Clear load writes.
    pub clear_value: RenderColor<'a>,
}

/// A render pass to begin.
#[buckminster_descriptor(public)]
#[derive(Clone, Copy)]
pub struct RenderPassDescriptor<'a> {
    pub color_attachments: DescList<'a, RenderPassColorAttachment<'a>>,
}

/// How a surface presents: its format (one the surface supports, such as its PreferredFormat), its size in pixels, and how its frames may be used.
#[buckminster_descriptor(public)]
#[derive(Clone, Copy)]
pub struct RenderSurfaceConfiguration<'a> {
    pub format: RenderTextureFormat,
    pub usage: Flags<RenderTextureUsage>,
    pub width: u32,
    pub height: u32,
    pub lifetime: PhantomData<&'a ()>,
}

/// The view of an empty label, for every webgpu.h descriptor the RLL fills.
pub(crate) fn no_label() -> wg::WGPUStringView {
    wg::WGPUStringView {
        data: std::ptr::null(),
        length: wg::WGPU_STRLEN as usize,
    }
}

pub(crate) fn string_view(text: &str) -> wg::WGPUStringView {
    wg::WGPUStringView {
        data: text.as_ptr().cast(),
        length: text.len(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    // Each ALL list must hold every variant: the exhaustive match below fails to compile when a variant is added, pointing here, and the counts pin the lists to it.
    #[buckminster_test_support::test]
    fn every_vocabulary_list_holds_every_variant() {
        let formats = RenderTextureFormat::ALL.map(|format| match format {
            RenderTextureFormat::Rgba8Unorm
            | RenderTextureFormat::Rgba8UnormSrgb
            | RenderTextureFormat::Bgra8Unorm
            | RenderTextureFormat::Bgra8UnormSrgb => format as u32,
        });
        assert_eq!(
            formats,
            [0, 1, 2, 3],
            "RenderTextureFormat::ALL lists every format once, in order"
        );
        let buffers = RenderBufferUsage::ALL.map(|usage| match usage {
            RenderBufferUsage::CopySrc | RenderBufferUsage::CopyDst | RenderBufferUsage::Vertex => {
                usage as u32
            }
        });
        assert_eq!(
            buffers,
            [1, 2, 4],
            "RenderBufferUsage::ALL lists every flag once, in order"
        );
        let textures = RenderTextureUsage::ALL.map(|usage| match usage {
            RenderTextureUsage::CopySrc
            | RenderTextureUsage::CopyDst
            | RenderTextureUsage::RenderAttachment => usage as u32,
        });
        assert_eq!(
            textures,
            [1, 2, 4],
            "RenderTextureUsage::ALL lists every flag once, in order"
        );
        for format in RenderTextureFormat::ALL {
            assert_eq!(
                RenderTextureFormat::from_wgpu(format.to_wgpu()),
                Some(format)
            );
        }
    }
}
