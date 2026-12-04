// The SPIR-V fixture shader-compile's reflection tests read (reflect.spv beside it), since valid SPIR-V needs DXC and the crate's tests don't run it. Regenerate from src/shader-compile/tests with shadergen's flags: dxc <shadergen.DXC_FLAGS> reflect.hlsl -Fo reflect.spv
cbuffer Material : register(b0, space0)
{
    float4 tint;
    float strength;
    float3 offset;
};

struct Inner
{
    float2 a;
    float b;
};

cbuffer Draw : register(b0, space1)
{
    float4x4 transform;
    Inner inner;
    float4 corners[2];
};

Texture2D image : register(t0, space0);
Texture2D unusedImage : register(t1, space0);
Texture2DArray<uint> layers : register(t3, space0);
StructuredBuffer<float4> items : register(t2, space0);
SamplerState imageSampler : register(s0, space0);
SamplerComparisonState shadowSampler : register(s1, space0);
RWTexture2D<float4> scratch : register(u0, space0);

// A struct input, whose members DXC flattens into separate inputs; the semantics are spelled as HLSL allows, case-insensitive and with an implied index.
struct VertexInput
{
    float4 color : Color;
    float3 position : POSITION;
    float2 uv : texcoord;
    float2 uvDetail : TEXCOORD1;
    float4 unused : TANGENT;
};

struct VertexOutput
{
    float4 position : SV_Position;
    float2 uv : TEXCOORD0;
    float4 color : COLOR;
};

[shader("vertex")]
VertexOutput vs_main(VertexInput input, uint id : SV_VertexID)
{
    VertexOutput output;
    output.position = mul(transform, float4(input.position + offset * inner.b, 1.0)) + corners[id % 2] + items[id];
    output.uv = input.uv + input.uvDetail;
    output.color = input.color;
    return output;
}

[shader("pixel")]
float4 fs_main(VertexOutput input) : SV_Target0
{
    scratch[uint2(0, 0)] = tint;
    return image.Sample(imageSampler, input.uv) * tint * input.color * strength;
}
