// Textured, tinted quads: a material tint and texture, and a per-draw transform and tint. UNTEXTURED drops the texture read, for the mode-selection tests.
cbuffer Material : register(b0, space0)
{
    float4 tint;
};

cbuffer Draw : register(b0, space1)
{
    float4x4 transform;
    float4 drawTint;
};

Texture2D image : register(t0, space0);
SamplerState imageSampler : register(s0, space0);

struct VertexInput
{
    float2 position : POSITION;
    float2 uv : TEXCOORD0;
};

struct VertexOutput
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
};

[shader("vertex")]
VertexOutput vs_main(VertexInput input)
{
    VertexOutput output;
    output.position = mul(transform, float4(input.position, 0.0, 1.0));
    output.uv = input.uv;
    return output;
}

[shader("pixel")]
float4 fs_main(VertexOutput input) : SV_Target0
{
#ifdef UNTEXTURED
    return tint * drawTint;
#else
    return image.Sample(imageSampler, input.uv) * tint * drawTint;
#endif
}
