//! The one webgpu.h item set the RLL needs on web beyond the shared header: Dawn's canvas surface source, which wgpu-native's header (the bindings' source) doesn't have. Hand-declared from emdawnwebgpu's webgpu.h; the build's header lockstep check holds Dawn's header to exactly these declarations (tools/lib/emdawnwebgpu.py, CANVAS_STRUCT and CANVAS_STYPE).

use super::webgpu::{WGPUChainedStruct, WGPUSType, WGPUStringView};

/// Chained onto a WGPUSurfaceDescriptor: the surface presents to the page's canvas that `selector` (a CSS selector, e.g. "#canvas") names.
#[repr(C)]
#[derive(Debug, Copy, Clone)]
pub struct WGPUEmscriptenSurfaceSourceCanvasHTMLSelector {
    pub chain: WGPUChainedStruct,
    pub selector: WGPUStringView,
}

pub const WGPUSType_EmscriptenSurfaceSourceCanvasHTMLSelector: WGPUSType = 0x00040000;
