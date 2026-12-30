//! The RLL's public vocabulary: WebGPU's enums, flag sets and descriptors with `GPU` renamed `Render`, with the texture and vertex formats and topologies complete and the rest carrying only the values the RLL honors, plus their mapping onto webgpu.h. Descriptors are in-only parameter trees (ffi/desc.rs); a descriptor's lifetime is the borrow of one call.

use std::marker::PhantomData;

use buckminster_core::ffi::desc::DescList;
use buckminster_core::ffi::{Flags, buckminster_descriptor, buckminster_enum, buckminster_export};
use buckminster_core::rid::Rid;
use buckminster_general::Color;
use buckminster_general::vector::{Vector4I, Vector4U};
use buckminster_webgpu_sys::webgpu as wg;

use crate::handle;

// The webgpu.h mapping of a vocabulary enum written out above it: to_wgpu, the ALL list and from_wgpu all come from one list of variant => constant pairs. The match is exhaustive over the enum, so a variant missing here fails to compile, and ALL is built from the same list, so it is complete whenever the match is.
macro_rules! wgpu_vocabulary {
    ($name:ident: $wgpu:ty { $($variant:ident => $constant:path,)* }) => {
        impl $name {
            /// Every value, in declaration order.
            pub(crate) const ALL: &'static [$name] = &[$($name::$variant,)*];

            pub(crate) fn to_wgpu(self) -> $wgpu {
                match self {
                    $($name::$variant => $constant,)*
                }
            }

            /// None for a provider value outside the vocabulary.
            // Not every vocabulary reads provider values back (vertex formats and topologies never do outside the tests).
            #[allow(dead_code)]
            pub(crate) fn from_wgpu(value: $wgpu) -> Option<$name> {
                $name::ALL.iter().copied().find(|candidate| candidate.to_wgpu() == value)
            }
        }
    };
}

/// Which clear value a color attachment of a format takes: the view of the clear color its texels are read through (Vulkan's VkClearColorValue union).
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(crate) enum ClearKind {
    /// Float, unorm and snorm formats (and depth ones, which never reach a color attachment's clear).
    Float,
    Uint,
    Sint,
}

/// A texture's texel format: every format webgpu.h declares. Some need a device feature the RLL doesn't request yet (the compressed families, Depth32FloatStencil8, the 16-bit norm formats), so a texture in one fails validation.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
// Discriminants are webgpu.h's own values, so 0 stays invalid, as webgpu.h's Undefined.
pub enum RenderTextureFormat {
    R8Unorm = 1,
    R8Snorm = 2,
    R8Uint = 3,
    R8Sint = 4,
    R16Unorm = 5,
    R16Snorm = 6,
    R16Uint = 7,
    R16Sint = 8,
    R16Float = 9,
    Rg8Unorm = 10,
    Rg8Snorm = 11,
    Rg8Uint = 12,
    Rg8Sint = 13,
    R32Float = 14,
    R32Uint = 15,
    R32Sint = 16,
    Rg16Unorm = 17,
    Rg16Snorm = 18,
    Rg16Uint = 19,
    Rg16Sint = 20,
    Rg16Float = 21,
    Rgba8Unorm = 22,
    Rgba8UnormSrgb = 23,
    Rgba8Snorm = 24,
    Rgba8Uint = 25,
    Rgba8Sint = 26,
    Bgra8Unorm = 27,
    Bgra8UnormSrgb = 28,
    Rgb10a2Uint = 29,
    Rgb10a2Unorm = 30,
    Rg11b10Ufloat = 31,
    Rgb9e5Ufloat = 32,
    Rg32Float = 33,
    Rg32Uint = 34,
    Rg32Sint = 35,
    Rgba16Unorm = 36,
    Rgba16Snorm = 37,
    Rgba16Uint = 38,
    Rgba16Sint = 39,
    Rgba16Float = 40,
    Rgba32Float = 41,
    Rgba32Uint = 42,
    Rgba32Sint = 43,
    Stencil8 = 44,
    Depth16Unorm = 45,
    Depth24Plus = 46,
    Depth24PlusStencil8 = 47,
    Depth32Float = 48,
    Depth32FloatStencil8 = 49,
    Bc1RgbaUnorm = 50,
    Bc1RgbaUnormSrgb = 51,
    Bc2RgbaUnorm = 52,
    Bc2RgbaUnormSrgb = 53,
    Bc3RgbaUnorm = 54,
    Bc3RgbaUnormSrgb = 55,
    Bc4RUnorm = 56,
    Bc4RSnorm = 57,
    Bc5RgUnorm = 58,
    Bc5RgSnorm = 59,
    Bc6hRgbUfloat = 60,
    Bc6hRgbFloat = 61,
    Bc7RgbaUnorm = 62,
    Bc7RgbaUnormSrgb = 63,
    Etc2Rgb8Unorm = 64,
    Etc2Rgb8UnormSrgb = 65,
    Etc2Rgb8a1Unorm = 66,
    Etc2Rgb8a1UnormSrgb = 67,
    Etc2Rgba8Unorm = 68,
    Etc2Rgba8UnormSrgb = 69,
    EacR11Unorm = 70,
    EacR11Snorm = 71,
    EacRg11Unorm = 72,
    EacRg11Snorm = 73,
    Astc4x4Unorm = 74,
    Astc4x4UnormSrgb = 75,
    Astc5x4Unorm = 76,
    Astc5x4UnormSrgb = 77,
    Astc5x5Unorm = 78,
    Astc5x5UnormSrgb = 79,
    Astc6x5Unorm = 80,
    Astc6x5UnormSrgb = 81,
    Astc6x6Unorm = 82,
    Astc6x6UnormSrgb = 83,
    Astc8x5Unorm = 84,
    Astc8x5UnormSrgb = 85,
    Astc8x6Unorm = 86,
    Astc8x6UnormSrgb = 87,
    Astc8x8Unorm = 88,
    Astc8x8UnormSrgb = 89,
    Astc10x5Unorm = 90,
    Astc10x5UnormSrgb = 91,
    Astc10x6Unorm = 92,
    Astc10x6UnormSrgb = 93,
    Astc10x8Unorm = 94,
    Astc10x8UnormSrgb = 95,
    Astc10x10Unorm = 96,
    Astc10x10UnormSrgb = 97,
    Astc12x10Unorm = 98,
    Astc12x10UnormSrgb = 99,
    Astc12x12Unorm = 100,
    Astc12x12UnormSrgb = 101,
}

impl RenderTextureFormat {
    /// Bytes per texel of an uncompressed color format, the unit a texture write's rows are measured in; None for depth, stencil and block-compressed formats, whose writes WebGPU's validation alone checks.
    pub(crate) fn texel_bytes(self) -> Option<u32> {
        use RenderTextureFormat::*;
        match self {
            R8Unorm | R8Snorm | R8Uint | R8Sint => Some(1),
            R16Unorm | R16Snorm | R16Uint | R16Sint | R16Float | Rg8Unorm | Rg8Snorm | Rg8Uint
            | Rg8Sint => Some(2),
            R32Float | R32Uint | R32Sint | Rg16Unorm | Rg16Snorm | Rg16Uint | Rg16Sint
            | Rg16Float | Rgba8Unorm | Rgba8UnormSrgb | Rgba8Snorm | Rgba8Uint | Rgba8Sint
            | Bgra8Unorm | Bgra8UnormSrgb | Rgb10a2Uint | Rgb10a2Unorm | Rg11b10Ufloat
            | Rgb9e5Ufloat => Some(4),
            Rg32Float | Rg32Uint | Rg32Sint | Rgba16Unorm | Rgba16Snorm | Rgba16Uint
            | Rgba16Sint | Rgba16Float => Some(8),
            Rgba32Float | Rgba32Uint | Rgba32Sint => Some(16),
            // Every other format is depth, stencil or block-compressed; the test over ALL pins that against the variant names.
            _ => None,
        }
    }

    /// Which clear value a color attachment of this format takes.
    pub(crate) fn clear_kind(self) -> ClearKind {
        use RenderTextureFormat::*;
        match self {
            R8Uint | R16Uint | Rg8Uint | R32Uint | Rg16Uint | Rgba8Uint | Rgb10a2Uint
            | Rg32Uint | Rgba16Uint | Rgba32Uint => ClearKind::Uint,
            R8Sint | R16Sint | Rg8Sint | R32Sint | Rg16Sint | Rgba8Sint | Rg32Sint | Rgba16Sint
            | Rgba32Sint => ClearKind::Sint,
            // Every other format is float, unorm, snorm or depth; the test over ALL pins that against the variant names.
            _ => ClearKind::Float,
        }
    }
}

/// Bytes per texel of an uncompressed color format, the unit a texture write's rows are measured in; 0 for depth, stencil and block-compressed formats. A fact about the format, so any thread may ask, with no engine or render device.
#[buckminster_export(ret_names(bytes))]
fn render_texture_format_texel_bytes(format: RenderTextureFormat) -> u32 {
    format.texel_bytes().unwrap_or(0)
}

wgpu_vocabulary! {
    RenderTextureFormat: wg::WGPUTextureFormat {
        R8Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_R8Unorm,
        R8Snorm => wg::WGPUTextureFormat_WGPUTextureFormat_R8Snorm,
        R8Uint => wg::WGPUTextureFormat_WGPUTextureFormat_R8Uint,
        R8Sint => wg::WGPUTextureFormat_WGPUTextureFormat_R8Sint,
        R16Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_R16Unorm,
        R16Snorm => wg::WGPUTextureFormat_WGPUTextureFormat_R16Snorm,
        R16Uint => wg::WGPUTextureFormat_WGPUTextureFormat_R16Uint,
        R16Sint => wg::WGPUTextureFormat_WGPUTextureFormat_R16Sint,
        R16Float => wg::WGPUTextureFormat_WGPUTextureFormat_R16Float,
        Rg8Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_RG8Unorm,
        Rg8Snorm => wg::WGPUTextureFormat_WGPUTextureFormat_RG8Snorm,
        Rg8Uint => wg::WGPUTextureFormat_WGPUTextureFormat_RG8Uint,
        Rg8Sint => wg::WGPUTextureFormat_WGPUTextureFormat_RG8Sint,
        R32Float => wg::WGPUTextureFormat_WGPUTextureFormat_R32Float,
        R32Uint => wg::WGPUTextureFormat_WGPUTextureFormat_R32Uint,
        R32Sint => wg::WGPUTextureFormat_WGPUTextureFormat_R32Sint,
        Rg16Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_RG16Unorm,
        Rg16Snorm => wg::WGPUTextureFormat_WGPUTextureFormat_RG16Snorm,
        Rg16Uint => wg::WGPUTextureFormat_WGPUTextureFormat_RG16Uint,
        Rg16Sint => wg::WGPUTextureFormat_WGPUTextureFormat_RG16Sint,
        Rg16Float => wg::WGPUTextureFormat_WGPUTextureFormat_RG16Float,
        Rgba8Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_RGBA8Unorm,
        Rgba8UnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_RGBA8UnormSrgb,
        Rgba8Snorm => wg::WGPUTextureFormat_WGPUTextureFormat_RGBA8Snorm,
        Rgba8Uint => wg::WGPUTextureFormat_WGPUTextureFormat_RGBA8Uint,
        Rgba8Sint => wg::WGPUTextureFormat_WGPUTextureFormat_RGBA8Sint,
        Bgra8Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_BGRA8Unorm,
        Bgra8UnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_BGRA8UnormSrgb,
        Rgb10a2Uint => wg::WGPUTextureFormat_WGPUTextureFormat_RGB10A2Uint,
        Rgb10a2Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_RGB10A2Unorm,
        Rg11b10Ufloat => wg::WGPUTextureFormat_WGPUTextureFormat_RG11B10Ufloat,
        Rgb9e5Ufloat => wg::WGPUTextureFormat_WGPUTextureFormat_RGB9E5Ufloat,
        Rg32Float => wg::WGPUTextureFormat_WGPUTextureFormat_RG32Float,
        Rg32Uint => wg::WGPUTextureFormat_WGPUTextureFormat_RG32Uint,
        Rg32Sint => wg::WGPUTextureFormat_WGPUTextureFormat_RG32Sint,
        Rgba16Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_RGBA16Unorm,
        Rgba16Snorm => wg::WGPUTextureFormat_WGPUTextureFormat_RGBA16Snorm,
        Rgba16Uint => wg::WGPUTextureFormat_WGPUTextureFormat_RGBA16Uint,
        Rgba16Sint => wg::WGPUTextureFormat_WGPUTextureFormat_RGBA16Sint,
        Rgba16Float => wg::WGPUTextureFormat_WGPUTextureFormat_RGBA16Float,
        Rgba32Float => wg::WGPUTextureFormat_WGPUTextureFormat_RGBA32Float,
        Rgba32Uint => wg::WGPUTextureFormat_WGPUTextureFormat_RGBA32Uint,
        Rgba32Sint => wg::WGPUTextureFormat_WGPUTextureFormat_RGBA32Sint,
        Stencil8 => wg::WGPUTextureFormat_WGPUTextureFormat_Stencil8,
        Depth16Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_Depth16Unorm,
        Depth24Plus => wg::WGPUTextureFormat_WGPUTextureFormat_Depth24Plus,
        Depth24PlusStencil8 => wg::WGPUTextureFormat_WGPUTextureFormat_Depth24PlusStencil8,
        Depth32Float => wg::WGPUTextureFormat_WGPUTextureFormat_Depth32Float,
        Depth32FloatStencil8 => wg::WGPUTextureFormat_WGPUTextureFormat_Depth32FloatStencil8,
        Bc1RgbaUnorm => wg::WGPUTextureFormat_WGPUTextureFormat_BC1RGBAUnorm,
        Bc1RgbaUnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_BC1RGBAUnormSrgb,
        Bc2RgbaUnorm => wg::WGPUTextureFormat_WGPUTextureFormat_BC2RGBAUnorm,
        Bc2RgbaUnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_BC2RGBAUnormSrgb,
        Bc3RgbaUnorm => wg::WGPUTextureFormat_WGPUTextureFormat_BC3RGBAUnorm,
        Bc3RgbaUnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_BC3RGBAUnormSrgb,
        Bc4RUnorm => wg::WGPUTextureFormat_WGPUTextureFormat_BC4RUnorm,
        Bc4RSnorm => wg::WGPUTextureFormat_WGPUTextureFormat_BC4RSnorm,
        Bc5RgUnorm => wg::WGPUTextureFormat_WGPUTextureFormat_BC5RGUnorm,
        Bc5RgSnorm => wg::WGPUTextureFormat_WGPUTextureFormat_BC5RGSnorm,
        Bc6hRgbUfloat => wg::WGPUTextureFormat_WGPUTextureFormat_BC6HRGBUfloat,
        Bc6hRgbFloat => wg::WGPUTextureFormat_WGPUTextureFormat_BC6HRGBFloat,
        Bc7RgbaUnorm => wg::WGPUTextureFormat_WGPUTextureFormat_BC7RGBAUnorm,
        Bc7RgbaUnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_BC7RGBAUnormSrgb,
        Etc2Rgb8Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_ETC2RGB8Unorm,
        Etc2Rgb8UnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_ETC2RGB8UnormSrgb,
        Etc2Rgb8a1Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_ETC2RGB8A1Unorm,
        Etc2Rgb8a1UnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_ETC2RGB8A1UnormSrgb,
        Etc2Rgba8Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_ETC2RGBA8Unorm,
        Etc2Rgba8UnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_ETC2RGBA8UnormSrgb,
        EacR11Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_EACR11Unorm,
        EacR11Snorm => wg::WGPUTextureFormat_WGPUTextureFormat_EACR11Snorm,
        EacRg11Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_EACRG11Unorm,
        EacRg11Snorm => wg::WGPUTextureFormat_WGPUTextureFormat_EACRG11Snorm,
        Astc4x4Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC4x4Unorm,
        Astc4x4UnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC4x4UnormSrgb,
        Astc5x4Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC5x4Unorm,
        Astc5x4UnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC5x4UnormSrgb,
        Astc5x5Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC5x5Unorm,
        Astc5x5UnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC5x5UnormSrgb,
        Astc6x5Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC6x5Unorm,
        Astc6x5UnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC6x5UnormSrgb,
        Astc6x6Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC6x6Unorm,
        Astc6x6UnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC6x6UnormSrgb,
        Astc8x5Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC8x5Unorm,
        Astc8x5UnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC8x5UnormSrgb,
        Astc8x6Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC8x6Unorm,
        Astc8x6UnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC8x6UnormSrgb,
        Astc8x8Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC8x8Unorm,
        Astc8x8UnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC8x8UnormSrgb,
        Astc10x5Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC10x5Unorm,
        Astc10x5UnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC10x5UnormSrgb,
        Astc10x6Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC10x6Unorm,
        Astc10x6UnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC10x6UnormSrgb,
        Astc10x8Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC10x8Unorm,
        Astc10x8UnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC10x8UnormSrgb,
        Astc10x10Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC10x10Unorm,
        Astc10x10UnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC10x10UnormSrgb,
        Astc12x10Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC12x10Unorm,
        Astc12x10UnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC12x10UnormSrgb,
        Astc12x12Unorm => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC12x12Unorm,
        Astc12x12UnormSrgb => wg::WGPUTextureFormat_WGPUTextureFormat_ASTC12x12UnormSrgb,
    }
}

/// How a buffer may be used.
#[buckminster_enum(audience = "game", flags)]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum RenderBufferUsage {
    CopySrc = 1,
    CopyDst = 2,
    Vertex = 4,
    Index = 8,
    Uniform = 16,
}

impl RenderBufferUsage {
    pub(crate) const ALL: [RenderBufferUsage; 5] = [
        RenderBufferUsage::CopySrc,
        RenderBufferUsage::CopyDst,
        RenderBufferUsage::Vertex,
        RenderBufferUsage::Index,
        RenderBufferUsage::Uniform,
    ];

    fn to_wgpu(self) -> wg::WGPUBufferUsage {
        match self {
            RenderBufferUsage::CopySrc => wg::WGPUBufferUsage_CopySrc,
            RenderBufferUsage::CopyDst => wg::WGPUBufferUsage_CopyDst,
            RenderBufferUsage::Vertex => wg::WGPUBufferUsage_Vertex,
            RenderBufferUsage::Index => wg::WGPUBufferUsage_Index,
            RenderBufferUsage::Uniform => wg::WGPUBufferUsage_Uniform,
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
#[buckminster_enum(audience = "game", flags)]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum RenderTextureUsage {
    CopySrc = 1,
    CopyDst = 2,
    RenderAttachment = 4,
    TextureBinding = 8,
}

impl RenderTextureUsage {
    pub(crate) const ALL: [RenderTextureUsage; 4] = [
        RenderTextureUsage::CopySrc,
        RenderTextureUsage::CopyDst,
        RenderTextureUsage::RenderAttachment,
        RenderTextureUsage::TextureBinding,
    ];

    fn to_wgpu(self) -> wg::WGPUTextureUsage {
        match self {
            RenderTextureUsage::CopySrc => wg::WGPUTextureUsage_CopySrc,
            RenderTextureUsage::CopyDst => wg::WGPUTextureUsage_CopyDst,
            RenderTextureUsage::RenderAttachment => wg::WGPUTextureUsage_RenderAttachment,
            RenderTextureUsage::TextureBinding => wg::WGPUTextureUsage_TextureBinding,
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

/// Which shader stages a binding is visible to.
#[buckminster_enum(audience = "game", flags)]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum RenderShaderStage {
    Vertex = 1,
    Fragment = 2,
}

impl RenderShaderStage {
    pub(crate) const ALL: [RenderShaderStage; 2] =
        [RenderShaderStage::Vertex, RenderShaderStage::Fragment];

    fn to_wgpu(self) -> wg::WGPUShaderStage {
        match self {
            RenderShaderStage::Vertex => wg::WGPUShaderStage_Vertex,
            RenderShaderStage::Fragment => wg::WGPUShaderStage_Fragment,
        }
    }
}

pub(crate) fn shader_stage_to_wgpu(stages: Flags<RenderShaderStage>) -> wg::WGPUShaderStage {
    RenderShaderStage::ALL
        .into_iter()
        .filter(|flag| stages.contains(*flag))
        .fold(wg::WGPUShaderStage_None, |bits, flag| bits | flag.to_wgpu())
}

/// The element type of an index buffer.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
// Discriminants are webgpu.h's own values, so 0 stays invalid, as webgpu.h's Undefined.
pub enum RenderIndexFormat {
    Uint16 = 1,
    Uint32 = 2,
}

wgpu_vocabulary! {
    RenderIndexFormat: wg::WGPUIndexFormat {
        Uint16 => wg::WGPUIndexFormat_WGPUIndexFormat_Uint16,
        Uint32 => wg::WGPUIndexFormat_WGPUIndexFormat_Uint32,
    }
}

/// How a bind group layout entry binds a buffer. Only uniform buffers so far.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
// Discriminants are webgpu.h's own values; 0 and 1 are its BindingNotUsed and Undefined.
pub enum RenderBufferBindingType {
    Uniform = 2,
}

wgpu_vocabulary! {
    RenderBufferBindingType: wg::WGPUBufferBindingType {
        Uniform => wg::WGPUBufferBindingType_WGPUBufferBindingType_Uniform,
    }
}

/// How a bind group layout entry binds a sampler. Comparison samplers wait for the sampler's compare function.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
// Discriminants are webgpu.h's own values; 0 and 1 are its BindingNotUsed and Undefined.
pub enum RenderSamplerBindingType {
    Filtering = 2,
    NonFiltering = 3,
}

wgpu_vocabulary! {
    RenderSamplerBindingType: wg::WGPUSamplerBindingType {
        Filtering => wg::WGPUSamplerBindingType_WGPUSamplerBindingType_Filtering,
        NonFiltering => wg::WGPUSamplerBindingType_WGPUSamplerBindingType_NonFiltering,
    }
}

/// What a sampled texture binding's texels read as.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
// Discriminants are webgpu.h's own values; 0 and 1 are its BindingNotUsed and Undefined.
pub enum RenderTextureSampleType {
    Float = 2,
    UnfilterableFloat = 3,
    Depth = 4,
    Sint = 5,
    Uint = 6,
}

wgpu_vocabulary! {
    RenderTextureSampleType: wg::WGPUTextureSampleType {
        Float => wg::WGPUTextureSampleType_WGPUTextureSampleType_Float,
        UnfilterableFloat => wg::WGPUTextureSampleType_WGPUTextureSampleType_UnfilterableFloat,
        Depth => wg::WGPUTextureSampleType_WGPUTextureSampleType_Depth,
        Sint => wg::WGPUTextureSampleType_WGPUTextureSampleType_Sint,
        Uint => wg::WGPUTextureSampleType_WGPUTextureSampleType_Uint,
    }
}

/// What a sampler does with coordinates outside the texture.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
// Discriminants are webgpu.h's own values, so 0 stays invalid, as webgpu.h's Undefined.
pub enum RenderAddressMode {
    ClampToEdge = 1,
    Repeat = 2,
    MirrorRepeat = 3,
}

wgpu_vocabulary! {
    RenderAddressMode: wg::WGPUAddressMode {
        ClampToEdge => wg::WGPUAddressMode_WGPUAddressMode_ClampToEdge,
        Repeat => wg::WGPUAddressMode_WGPUAddressMode_Repeat,
        MirrorRepeat => wg::WGPUAddressMode_WGPUAddressMode_MirrorRepeat,
    }
}

/// How a sampler filters between the texels of a mip level.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
// Discriminants are webgpu.h's own values, so 0 stays invalid, as webgpu.h's Undefined.
pub enum RenderFilterMode {
    Nearest = 1,
    Linear = 2,
}

wgpu_vocabulary! {
    RenderFilterMode: wg::WGPUFilterMode {
        Nearest => wg::WGPUFilterMode_WGPUFilterMode_Nearest,
        Linear => wg::WGPUFilterMode_WGPUFilterMode_Linear,
    }
}

/// How a sampler filters between mip levels.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
// Discriminants are webgpu.h's own values, so 0 stays invalid, as webgpu.h's Undefined.
pub enum RenderMipmapFilterMode {
    /// The nearer level alone.
    Nearest = 1,
    /// A blend of the two nearest levels.
    Linear = 2,
}

wgpu_vocabulary! {
    RenderMipmapFilterMode: wg::WGPUMipmapFilterMode {
        Nearest => wg::WGPUMipmapFilterMode_WGPUMipmapFilterMode_Nearest,
        Linear => wg::WGPUMipmapFilterMode_WGPUMipmapFilterMode_Linear,
    }
}

/// A comparison, such as a depth test's.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
// Discriminants are webgpu.h's own values, so 0 stays invalid, as webgpu.h's Undefined.
pub enum RenderCompareFunction {
    Never = 1,
    Less = 2,
    Equal = 3,
    LessEqual = 4,
    Greater = 5,
    NotEqual = 6,
    GreaterEqual = 7,
    Always = 8,
}

wgpu_vocabulary! {
    RenderCompareFunction: wg::WGPUCompareFunction {
        Never => wg::WGPUCompareFunction_WGPUCompareFunction_Never,
        Less => wg::WGPUCompareFunction_WGPUCompareFunction_Less,
        Equal => wg::WGPUCompareFunction_WGPUCompareFunction_Equal,
        LessEqual => wg::WGPUCompareFunction_WGPUCompareFunction_LessEqual,
        Greater => wg::WGPUCompareFunction_WGPUCompareFunction_Greater,
        NotEqual => wg::WGPUCompareFunction_WGPUCompareFunction_NotEqual,
        GreaterEqual => wg::WGPUCompareFunction_WGPUCompareFunction_GreaterEqual,
        Always => wg::WGPUCompareFunction_WGPUCompareFunction_Always,
    }
}

/// How a blend combines the weighted source and destination.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
// Discriminants are webgpu.h's own values, so 0 stays invalid, as webgpu.h's Undefined.
pub enum RenderBlendOperation {
    Add = 1,
    Subtract = 2,
    ReverseSubtract = 3,
    Min = 4,
    Max = 5,
}

wgpu_vocabulary! {
    RenderBlendOperation: wg::WGPUBlendOperation {
        Add => wg::WGPUBlendOperation_WGPUBlendOperation_Add,
        Subtract => wg::WGPUBlendOperation_WGPUBlendOperation_Subtract,
        ReverseSubtract => wg::WGPUBlendOperation_WGPUBlendOperation_ReverseSubtract,
        Min => wg::WGPUBlendOperation_WGPUBlendOperation_Min,
        Max => wg::WGPUBlendOperation_WGPUBlendOperation_Max,
    }
}

/// A blend weight. The constant factors wait for SetBlendConstant, and the dual-source ones for the feature that enables them.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
// Discriminants are webgpu.h's own values, so 0 stays invalid, as webgpu.h's Undefined.
pub enum RenderBlendFactor {
    Zero = 1,
    One = 2,
    Src = 3,
    OneMinusSrc = 4,
    SrcAlpha = 5,
    OneMinusSrcAlpha = 6,
    Dst = 7,
    OneMinusDst = 8,
    DstAlpha = 9,
    OneMinusDstAlpha = 10,
    SrcAlphaSaturated = 11,
}

wgpu_vocabulary! {
    RenderBlendFactor: wg::WGPUBlendFactor {
        Zero => wg::WGPUBlendFactor_WGPUBlendFactor_Zero,
        One => wg::WGPUBlendFactor_WGPUBlendFactor_One,
        Src => wg::WGPUBlendFactor_WGPUBlendFactor_Src,
        OneMinusSrc => wg::WGPUBlendFactor_WGPUBlendFactor_OneMinusSrc,
        SrcAlpha => wg::WGPUBlendFactor_WGPUBlendFactor_SrcAlpha,
        OneMinusSrcAlpha => wg::WGPUBlendFactor_WGPUBlendFactor_OneMinusSrcAlpha,
        Dst => wg::WGPUBlendFactor_WGPUBlendFactor_Dst,
        OneMinusDst => wg::WGPUBlendFactor_WGPUBlendFactor_OneMinusDst,
        DstAlpha => wg::WGPUBlendFactor_WGPUBlendFactor_DstAlpha,
        OneMinusDstAlpha => wg::WGPUBlendFactor_WGPUBlendFactor_OneMinusDstAlpha,
        SrcAlphaSaturated => wg::WGPUBlendFactor_WGPUBlendFactor_SrcAlphaSaturated,
    }
}

/// The type and component count of one vertex attribute: every format webgpu.h declares.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
// Discriminants are webgpu.h's own values, so 0 stays invalid, as webgpu.h's Undefined.
pub enum RenderVertexFormat {
    Uint8 = 1,
    Uint8x2 = 2,
    Uint8x4 = 3,
    Sint8 = 4,
    Sint8x2 = 5,
    Sint8x4 = 6,
    Unorm8 = 7,
    Unorm8x2 = 8,
    Unorm8x4 = 9,
    Snorm8 = 10,
    Snorm8x2 = 11,
    Snorm8x4 = 12,
    Uint16 = 13,
    Uint16x2 = 14,
    Uint16x4 = 15,
    Sint16 = 16,
    Sint16x2 = 17,
    Sint16x4 = 18,
    Unorm16 = 19,
    Unorm16x2 = 20,
    Unorm16x4 = 21,
    Snorm16 = 22,
    Snorm16x2 = 23,
    Snorm16x4 = 24,
    Float16 = 25,
    Float16x2 = 26,
    Float16x4 = 27,
    Float32 = 28,
    Float32x2 = 29,
    Float32x3 = 30,
    Float32x4 = 31,
    Uint32 = 32,
    Uint32x2 = 33,
    Uint32x3 = 34,
    Uint32x4 = 35,
    Sint32 = 36,
    Sint32x2 = 37,
    Sint32x3 = 38,
    Sint32x4 = 39,
    Unorm10_10_10_2 = 40,
    Unorm8x4Bgra = 41,
}

wgpu_vocabulary! {
    RenderVertexFormat: wg::WGPUVertexFormat {
        Uint8 => wg::WGPUVertexFormat_WGPUVertexFormat_Uint8,
        Uint8x2 => wg::WGPUVertexFormat_WGPUVertexFormat_Uint8x2,
        Uint8x4 => wg::WGPUVertexFormat_WGPUVertexFormat_Uint8x4,
        Sint8 => wg::WGPUVertexFormat_WGPUVertexFormat_Sint8,
        Sint8x2 => wg::WGPUVertexFormat_WGPUVertexFormat_Sint8x2,
        Sint8x4 => wg::WGPUVertexFormat_WGPUVertexFormat_Sint8x4,
        Unorm8 => wg::WGPUVertexFormat_WGPUVertexFormat_Unorm8,
        Unorm8x2 => wg::WGPUVertexFormat_WGPUVertexFormat_Unorm8x2,
        Unorm8x4 => wg::WGPUVertexFormat_WGPUVertexFormat_Unorm8x4,
        Snorm8 => wg::WGPUVertexFormat_WGPUVertexFormat_Snorm8,
        Snorm8x2 => wg::WGPUVertexFormat_WGPUVertexFormat_Snorm8x2,
        Snorm8x4 => wg::WGPUVertexFormat_WGPUVertexFormat_Snorm8x4,
        Uint16 => wg::WGPUVertexFormat_WGPUVertexFormat_Uint16,
        Uint16x2 => wg::WGPUVertexFormat_WGPUVertexFormat_Uint16x2,
        Uint16x4 => wg::WGPUVertexFormat_WGPUVertexFormat_Uint16x4,
        Sint16 => wg::WGPUVertexFormat_WGPUVertexFormat_Sint16,
        Sint16x2 => wg::WGPUVertexFormat_WGPUVertexFormat_Sint16x2,
        Sint16x4 => wg::WGPUVertexFormat_WGPUVertexFormat_Sint16x4,
        Unorm16 => wg::WGPUVertexFormat_WGPUVertexFormat_Unorm16,
        Unorm16x2 => wg::WGPUVertexFormat_WGPUVertexFormat_Unorm16x2,
        Unorm16x4 => wg::WGPUVertexFormat_WGPUVertexFormat_Unorm16x4,
        Snorm16 => wg::WGPUVertexFormat_WGPUVertexFormat_Snorm16,
        Snorm16x2 => wg::WGPUVertexFormat_WGPUVertexFormat_Snorm16x2,
        Snorm16x4 => wg::WGPUVertexFormat_WGPUVertexFormat_Snorm16x4,
        Float16 => wg::WGPUVertexFormat_WGPUVertexFormat_Float16,
        Float16x2 => wg::WGPUVertexFormat_WGPUVertexFormat_Float16x2,
        Float16x4 => wg::WGPUVertexFormat_WGPUVertexFormat_Float16x4,
        Float32 => wg::WGPUVertexFormat_WGPUVertexFormat_Float32,
        Float32x2 => wg::WGPUVertexFormat_WGPUVertexFormat_Float32x2,
        Float32x3 => wg::WGPUVertexFormat_WGPUVertexFormat_Float32x3,
        Float32x4 => wg::WGPUVertexFormat_WGPUVertexFormat_Float32x4,
        Uint32 => wg::WGPUVertexFormat_WGPUVertexFormat_Uint32,
        Uint32x2 => wg::WGPUVertexFormat_WGPUVertexFormat_Uint32x2,
        Uint32x3 => wg::WGPUVertexFormat_WGPUVertexFormat_Uint32x3,
        Uint32x4 => wg::WGPUVertexFormat_WGPUVertexFormat_Uint32x4,
        Sint32 => wg::WGPUVertexFormat_WGPUVertexFormat_Sint32,
        Sint32x2 => wg::WGPUVertexFormat_WGPUVertexFormat_Sint32x2,
        Sint32x3 => wg::WGPUVertexFormat_WGPUVertexFormat_Sint32x3,
        Sint32x4 => wg::WGPUVertexFormat_WGPUVertexFormat_Sint32x4,
        Unorm10_10_10_2 => wg::WGPUVertexFormat_WGPUVertexFormat_Unorm10_10_10_2,
        Unorm8x4Bgra => wg::WGPUVertexFormat_WGPUVertexFormat_Unorm8x4BGRA,
    }
}

/// Whether a vertex buffer advances per vertex or per instance.
#[buckminster_enum(audience = "game")]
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

/// How vertices assemble into primitives: every topology webgpu.h declares.
#[buckminster_enum(audience = "game")]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
// Discriminants are webgpu.h's own values, so 0 stays invalid, as webgpu.h's Undefined.
pub enum RenderPrimitiveTopology {
    PointList = 1,
    LineList = 2,
    LineStrip = 3,
    TriangleList = 4,
    TriangleStrip = 5,
}

wgpu_vocabulary! {
    RenderPrimitiveTopology: wg::WGPUPrimitiveTopology {
        PointList => wg::WGPUPrimitiveTopology_WGPUPrimitiveTopology_PointList,
        LineList => wg::WGPUPrimitiveTopology_WGPUPrimitiveTopology_LineList,
        LineStrip => wg::WGPUPrimitiveTopology_WGPUPrimitiveTopology_LineStrip,
        TriangleList => wg::WGPUPrimitiveTopology_WGPUPrimitiveTopology_TriangleList,
        TriangleStrip => wg::WGPUPrimitiveTopology_WGPUPrimitiveTopology_TriangleStrip,
    }
}

/// What a render pass does with an attachment's contents as it begins.
#[buckminster_enum(audience = "game")]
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
#[buckminster_enum(audience = "game")]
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
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderVertexAttribute<'a> {
    pub format: RenderVertexFormat,
    /// The attribute's byte offset within one vertex.
    pub offset: u64,
    /// The shader input location the attribute feeds.
    pub shader_location: u32,
    pub lifetime: PhantomData<&'a ()>,
}

/// A buffer to create.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderBufferDescriptor<'a> {
    /// The size in bytes.
    pub size: u64,
    pub usage: Flags<RenderBufferUsage>,
    pub lifetime: PhantomData<&'a ()>,
}

/// A two-dimensional texture to create, with one sample.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderTextureDescriptor<'a> {
    pub width: u32,
    pub height: u32,
    /// How many mip levels it has: each is half the size of the one before, rounded down but at least 1. A view covers them all, and a pass can draw only into a view of one, so a render target has one level.
    #[buckminster(default = 1)]
    pub mip_level_count: u32,
    pub format: RenderTextureFormat,
    pub usage: Flags<RenderTextureUsage>,
    pub lifetime: PhantomData<&'a ()>,
}

/// A shader module to create from WGSL source.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderShaderModuleDescriptor<'a> {
    /// The WGSL source, such as a generated `Shader<Name>.Wgsl` constant.
    pub code: &'a str,
}

/// The layout of one vertex buffer a pipeline reads.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderVertexBufferLayout<'a> {
    /// The byte stride between consecutive elements.
    pub array_stride: u64,
    #[buckminster(default = Vertex)]
    pub step_mode: RenderVertexStepMode,
    pub attributes: DescList<'a, RenderVertexAttribute<'a>>,
}

/// A pipeline's vertex stage.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderVertexState<'a> {
    pub module: Rid<handle::ShaderModule>,
    pub entry_point: &'a str,
    pub buffers: DescList<'a, RenderVertexBufferLayout<'a>>,
}

/// One weighted term of a blend: `operation(source * src_factor, destination * dst_factor)`.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderBlendComponent<'a> {
    #[buckminster(default = Add)]
    pub operation: RenderBlendOperation,
    #[buckminster(default = One)]
    pub src_factor: RenderBlendFactor,
    #[buckminster(default = Zero)]
    pub dst_factor: RenderBlendFactor,
    pub lifetime: PhantomData<&'a ()>,
}

/// How a color target blends what a fragment writes with what it holds: color and alpha separately.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderBlendState<'a> {
    pub color: RenderBlendComponent<'a>,
    pub alpha: RenderBlendComponent<'a>,
}

/// One color target a fragment stage writes. Without a blend, writes replace the target's contents. Every channel is written.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderColorTargetState<'a> {
    pub format: RenderTextureFormat,
    pub blend: Option<RenderBlendState<'a>>,
}

/// A pipeline's fragment stage.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderFragmentState<'a> {
    pub module: Rid<handle::ShaderModule>,
    pub entry_point: &'a str,
    pub targets: DescList<'a, RenderColorTargetState<'a>>,
}

/// How a pipeline assembles primitives.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderPrimitiveState<'a> {
    #[buckminster(default = TriangleList)]
    pub topology: RenderPrimitiveTopology,
    pub lifetime: PhantomData<&'a ()>,
}

/// A pipeline's depth test, against a depth attachment in `format`. Stencil is off.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderDepthStencilState<'a> {
    pub format: RenderTextureFormat,
    pub depth_write_enabled: bool,
    pub depth_compare: RenderCompareFunction,
    pub lifetime: PhantomData<&'a ()>,
}

/// A render pipeline to create. A null layout is WebGPU's `auto`: the layout is derived from the shaders. The RLL doesn't hand out an auto layout's bind group layouts yet (WebGPU's getBindGroupLayout), so a pipeline whose shaders bind anything needs an explicit layout.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderPipelineDescriptor<'a> {
    pub layout: Option<Rid<handle::PipelineLayout>>,
    pub vertex: RenderVertexState<'a>,
    pub primitive: RenderPrimitiveState<'a>,
    pub depth_stencil: Option<RenderDepthStencilState<'a>>,
    pub fragment: Option<RenderFragmentState<'a>>,
}

/// One color attachment of a render pass. A Clear load takes exactly one clear value, the one for the target's format kind, as Vulkan's clear color does: `clear_value` for float, unorm and snorm formats, `clear_value_uint` for `*Uint` and `clear_value_sint` for `*Sint`. A Load takes none.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderPassColorAttachment<'a> {
    pub view: Rid<handle::TextureView>,
    pub load_op: RenderLoadOp,
    pub store_op: RenderStoreOp,
    /// The color a Clear load writes into a float, unorm or snorm target, as given: it is the target's data, so in a premultiplied target a translucent clear is premultiplied.
    pub clear_value: Option<Color>,
    /// The values a Clear load writes into a `*Uint` target.
    pub clear_value_uint: Option<Vector4U>,
    /// The values a Clear load writes into a `*Sint` target.
    pub clear_value_sint: Option<Vector4I>,
    pub lifetime: PhantomData<&'a ()>,
}

/// The depth attachment of a render pass. Its format must have no stencil aspect (not Stencil8, Depth24PlusStencil8 or Depth32FloatStencil8), since stencil is not supported yet.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderPassDepthStencilAttachment<'a> {
    pub view: Rid<handle::TextureView>,
    pub depth_load_op: RenderLoadOp,
    pub depth_store_op: RenderStoreOp,
    /// The depth a Clear load writes. WebGPU has no default; 1.0 is the far plane, what a Less test clears to.
    #[buckminster(default = 1.0)]
    pub depth_clear_value: f32,
    pub lifetime: PhantomData<&'a ()>,
}

/// A render pass to begin.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderPassDescriptor<'a> {
    pub color_attachments: DescList<'a, RenderPassColorAttachment<'a>>,
    pub depth_stencil_attachment: Option<RenderPassDepthStencilAttachment<'a>>,
}

/// How a bind group layout entry binds a buffer.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderBufferBindingLayout<'a> {
    #[buckminster(default = Uniform)]
    pub r#type: RenderBufferBindingType,
    /// Whether SetBindGroup supplies this binding's offset, so one bind group serves many offsets.
    #[buckminster(default = false)]
    pub has_dynamic_offset: bool,
    /// The smallest buffer range a bind group may bind here, 0 for any.
    #[buckminster(default = 0)]
    pub min_binding_size: u64,
    pub lifetime: PhantomData<&'a ()>,
}

/// How a bind group layout entry binds a sampler.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderSamplerBindingLayout<'a> {
    #[buckminster(default = Filtering)]
    pub r#type: RenderSamplerBindingType,
    pub lifetime: PhantomData<&'a ()>,
}

/// How a bind group layout entry binds a sampled two-dimensional texture.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderTextureBindingLayout<'a> {
    #[buckminster(default = Float)]
    pub sample_type: RenderTextureSampleType,
    pub lifetime: PhantomData<&'a ()>,
}

/// One binding of a bind group layout: set exactly one of buffer, sampler and texture.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderBindGroupLayoutEntry<'a> {
    pub binding: u32,
    pub visibility: Flags<RenderShaderStage>,
    pub buffer: Option<RenderBufferBindingLayout<'a>>,
    pub sampler: Option<RenderSamplerBindingLayout<'a>>,
    pub texture: Option<RenderTextureBindingLayout<'a>>,
}

/// A bind group layout to create.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderBindGroupLayoutDescriptor<'a> {
    pub entries: DescList<'a, RenderBindGroupLayoutEntry<'a>>,
}

/// A pipeline layout to create: the bind group layouts of groups 0, 1, and so on.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderPipelineLayoutDescriptor<'a> {
    pub bind_group_layouts: DescList<'a, Rid<handle::BindGroupLayout>>,
}

/// One resource of a bind group: set exactly one of buffer, sampler and texture view, matching the layout entry with the same binding.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderBindGroupEntry<'a> {
    pub binding: u32,
    pub buffer: Option<Rid<handle::Buffer>>,
    /// The buffer range's byte offset.
    #[buckminster(default = 0)]
    pub offset: u64,
    /// The buffer range's size in bytes, or the rest of the buffer.
    pub size: Option<u64>,
    pub sampler: Option<Rid<handle::Sampler>>,
    pub texture_view: Option<Rid<handle::TextureView>>,
    pub lifetime: PhantomData<&'a ()>,
}

/// A bind group to create: resources for each binding of its layout.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderBindGroupDescriptor<'a> {
    pub layout: Rid<handle::BindGroupLayout>,
    pub entries: DescList<'a, RenderBindGroupEntry<'a>>,
}

/// A point in a texture, in texels.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderOrigin3D<'a> {
    #[buckminster(default = 0)]
    pub x: u32,
    #[buckminster(default = 0)]
    pub y: u32,
    #[buckminster(default = 0)]
    pub z: u32,
    pub lifetime: PhantomData<&'a ()>,
}

/// A size in texels.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderExtent3D<'a> {
    pub width: u32,
    #[buckminster(default = 1)]
    pub height: u32,
    #[buckminster(default = 1)]
    pub depth_or_array_layers: u32,
    pub lifetime: PhantomData<&'a ()>,
}

/// A place in a texture to copy texels to or from: a mip level, and the origin of the region within it.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderTexelCopyTextureInfo<'a> {
    pub texture: Rid<handle::Texture>,
    #[buckminster(default = 0)]
    pub mip_level: u32,
    pub origin: RenderOrigin3D<'a>,
}

/// How texels are laid out in linear memory: where they start, and the byte stride between rows and between images.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderTexelCopyBufferLayout<'a> {
    #[buckminster(default = 0)]
    pub offset: u64,
    /// Required when the copy has more than one row.
    pub bytes_per_row: Option<u32>,
    /// Required when the copy has more than one image.
    pub rows_per_image: Option<u32>,
    pub lifetime: PhantomData<&'a ()>,
}

/// A sampler to create. Comparison and anisotropy are not supported yet.
#[buckminster_descriptor(audience = "game")]
#[derive(Clone, Copy)]
pub struct RenderSamplerDescriptor<'a> {
    #[buckminster(default = ClampToEdge)]
    pub address_mode_u: RenderAddressMode,
    #[buckminster(default = ClampToEdge)]
    pub address_mode_v: RenderAddressMode,
    #[buckminster(default = Nearest)]
    pub mag_filter: RenderFilterMode,
    #[buckminster(default = Nearest)]
    pub min_filter: RenderFilterMode,
    #[buckminster(default = Nearest)]
    pub mipmap_filter: RenderMipmapFilterMode,
    pub lifetime: PhantomData<&'a ()>,
}

/// How a surface presents: its format (one the surface supports, such as its PreferredFormat), its size in pixels, and how its frames may be used.
#[buckminster_descriptor(audience = "game")]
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

    // Each flag set's ALL list must hold every flag: the exhaustive matches below fail to compile when a flag is added, pointing here, and the values pin the lists to them.
    #[buckminster_test_support::test]
    fn every_vocabulary_list_holds_every_variant() {
        let buffers = RenderBufferUsage::ALL.map(|usage| match usage {
            RenderBufferUsage::CopySrc
            | RenderBufferUsage::CopyDst
            | RenderBufferUsage::Vertex
            | RenderBufferUsage::Index
            | RenderBufferUsage::Uniform => usage as u32,
        });
        assert_eq!(
            buffers,
            [1, 2, 4, 8, 16],
            "RenderBufferUsage::ALL lists every flag once, in order"
        );
        let textures = RenderTextureUsage::ALL.map(|usage| match usage {
            RenderTextureUsage::CopySrc
            | RenderTextureUsage::CopyDst
            | RenderTextureUsage::RenderAttachment
            | RenderTextureUsage::TextureBinding => usage as u32,
        });
        assert_eq!(
            textures,
            [1, 2, 4, 8],
            "RenderTextureUsage::ALL lists every flag once, in order"
        );
        let stages = RenderShaderStage::ALL.map(|stage| match stage {
            RenderShaderStage::Vertex | RenderShaderStage::Fragment => stage as u32,
        });
        assert_eq!(
            stages,
            [1, 2],
            "RenderShaderStage::ALL lists every flag once, in order"
        );
        // The macro builds each enum, its ALL list and its mapping from one list; this pins the round trip, which a duplicated webgpu.h constant would break, and the discriminants, which are webgpu.h's own values and cross the FFI as the C# enum's.
        macro_rules! pinned_to_webgpu {
            ($($name:ident),*) => {
                $(for value in $name::ALL {
                    assert_eq!($name::from_wgpu(value.to_wgpu()), Some(*value));
                    assert_eq!(*value as u32, value.to_wgpu() as u32, "{value:?}'s discriminant is webgpu.h's value");
                })*
            };
        }
        pinned_to_webgpu!(
            RenderTextureFormat,
            RenderVertexFormat,
            RenderPrimitiveTopology,
            RenderIndexFormat,
            RenderBufferBindingType,
            RenderSamplerBindingType,
            RenderTextureSampleType,
            RenderAddressMode,
            RenderFilterMode,
            RenderMipmapFilterMode,
            RenderCompareFunction,
            RenderBlendOperation,
            RenderBlendFactor
        );
    }

    // The texel sizes are hand-listed, so the variant names pin them: channels from the prefix (R, Rg, Rgba or Bgra) times each channel's bits, with the packed formats at 4 bytes and depth, stencil and compressed formats unsized.
    #[buckminster_test_support::test]
    fn texel_bytes_follow_the_format_names() {
        for format in RenderTextureFormat::ALL {
            let name = format!("{format:?}");
            let packed = ["Rgb10a2", "Rg11b10", "Rgb9e5"];
            let expected = if name.starts_with("Depth")
                || name.starts_with("Stencil")
                || name.starts_with("Bc")
                || name.starts_with("Etc")
                || name.starts_with("Eac")
                || name.starts_with("Astc")
            {
                None
            } else if packed.iter().any(|prefix| name.starts_with(prefix)) {
                Some(4)
            } else {
                let letters: String = name.chars().take_while(|c| c.is_alphabetic()).collect();
                let channels = letters.to_lowercase().len() as u32;
                let digits: String = name[letters.len()..]
                    .chars()
                    .take_while(|c| c.is_ascii_digit())
                    .collect();
                let bits: u32 = digits
                    .parse()
                    .expect("an uncompressed format names its bits");
                Some(channels * bits / 8)
            };
            assert_eq!(format.texel_bytes(), expected, "{name}");
        }
    }

    // The clear kinds are hand-listed, so the variant names pin them: a format named *Uint or *Sint takes that integer clear, every other one a float clear.
    #[buckminster_test_support::test]
    fn clear_kinds_follow_the_format_names() {
        for format in RenderTextureFormat::ALL {
            let name = format!("{format:?}");
            let expected = if name.ends_with("Uint") {
                ClearKind::Uint
            } else if name.ends_with("Sint") {
                ClearKind::Sint
            } else {
                ClearKind::Float
            };
            assert_eq!(format.clear_kind(), expected, "{name}");
        }
    }
}
