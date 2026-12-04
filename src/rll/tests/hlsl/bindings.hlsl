// What the RLL's binding tests draw with: a uniform tint (group 0, read at a dynamic offset), and a sampled texture (group 1). Bindings are spelled out with vk::binding, so these tests stand apart from any register convention a higher layer adopts.
[[vk::binding(0, 0)]] cbuffer Tint
{
    float4 tint;
};

[[vk::binding(0, 1)]] Texture2D image;
[[vk::binding(1, 1)]] SamplerState imageSampler;

[shader("vertex")]
float4 vs_position(float3 position : POSITION) : SV_Position
{
    return float4(position, 1.0);
}

[shader("pixel")]
float4 fs_tint() : SV_Target0
{
    return tint;
}

struct TexturedOutput
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};

[shader("vertex")]
TexturedOutput vs_textured(float2 position : POSITION, float2 uv : TEXCOORD0)
{
    TexturedOutput output;
    output.position = float4(position, 0.0, 1.0);
    output.uv = uv;
    return output;
}

[shader("pixel")]
float4 fs_textured(TexturedOutput input) : SV_Target0
{
    return image.Sample(imageSampler, input.uv);
}
