// The loading picture: a premultiplied image on vertices already in clip space.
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
    output.position = float4(input.position, 0.0, 1.0);
    output.uv = input.uv;
    return output;
}

[shader("pixel")]
float4 fs_main(VertexOutput input) : SV_Target0
{
    return image.Sample(imageSampler, input.uv);
}
