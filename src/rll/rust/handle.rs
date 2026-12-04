//! RID handle markers for this crate. See buckminster_core::handle for why markers are distinct from allocator payloads; the generated C# handle types land in this crate's assembly because identity follows the marker's owner.

buckminster_core::buckminster_handle_markers!(
    Buffer,
    Texture,
    TextureView,
    ShaderModule,
    RenderPipeline,
    CommandEncoder,
    CommandBuffer,
    RenderPassEncoder,
    Surface,
    BindGroupLayout,
    PipelineLayout,
    BindGroup,
    Sampler
);
