// A depth-tested cube: positions and packed per-vertex colors, transformed by a per-draw model-view-projection.
cbuffer Draw : register(b0, space1)
{
    float4x4 transform;
};

struct VertexInput
{
    float3 position : POSITION;
    float4 color : COLOR;
};

struct VertexOutput
{
    float4 position : SV_Position;
    float4 color : COLOR;
};

[shader("vertex")]
VertexOutput vs_main(VertexInput input)
{
    VertexOutput output;
    output.position = mul(transform, float4(input.position, 1.0));
    output.color = input.color;
    return output;
}

[shader("pixel")]
float4 fs_main(VertexOutput input) : SV_Target0
{
    return input.color;
}
