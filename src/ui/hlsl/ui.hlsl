// UI boxes and images (src/ui/cs/UiGeometry.cs builds the vertices). Each quad carries its whole command: a rounded rect's coverage and border come from a signed distance to it, and the clip from the pixel's position, so neither needs geometry of its own nor breaks a batch. A box samples a white texel; an image samples its texture over the same shape with no rounding or border.

cbuffer Draw : register(b0, space1)
{
    // Pixels to clip space: xy scales (2 / width, -2 / height), zw offsets (-1, 1).
    float4 viewport;
};

Texture2D image : register(t0, space0);
SamplerState imageSampler : register(s0, space0);

struct VertexInput
{
    float2 position : POSITION;
    float2 local : TEXCOORD0;
    float2 halfSize : TEXCOORD1;
    float2 uv : TEXCOORD2;
    float4 fill : COLOR0;
    float4 border : COLOR1;
    float4 clip : TEXCOORD3;
    float2 shape : TEXCOORD4;
};

struct VertexOutput
{
    float4 position : SV_Position;
    float2 pixel : TEXCOORD0;
    float2 local : TEXCOORD1;
    nointerpolation float2 halfSize : TEXCOORD2;
    float2 uv : TEXCOORD3;
    nointerpolation float4 fill : COLOR0;
    nointerpolation float4 border : COLOR1;
    nointerpolation float4 clip : TEXCOORD4;
    nointerpolation float2 shape : TEXCOORD5;
};

[shader("vertex")]
VertexOutput vs_main(VertexInput input)
{
    VertexOutput output;
    output.position = float4(input.position * viewport.xy + viewport.zw, 0.0, 1.0);
    output.pixel = input.position;
    output.local = input.local;
    output.halfSize = input.halfSize;
    output.uv = input.uv;
    output.fill = input.fill;
    output.border = input.border;
    output.clip = input.clip;
    output.shape = input.shape;
    return output;
}

float4 Premultiply(float4 color)
{
    return float4(color.rgb * color.a, color.a);
}

[shader("pixel")]
float4 fs_main(VertexOutput input) : SV_Target0
{
    // Signed distance to the rounded rect, negative inside (the usual rounded-box SDF), in pixels.
    float radius = min(input.shape.x, min(input.halfSize.x, input.halfSize.y));
    float2 q = abs(input.local) - input.halfSize + radius;
    float distance = length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - radius;
    float coverage = saturate(0.5 - distance);
    // The border is the band within shape.y of the edge.
    float borderMix = input.shape.y > 0.0 ? saturate(distance + input.shape.y + 0.5) : 0.0;
    // Mixed premultiplied, so a border over a fill of another alpha (an outline over a transparent fill) doesn't fringe toward the fill's colour; the blend state takes straight alpha, so it's divided back out.
    float4 mixed = lerp(Premultiply(input.fill), Premultiply(input.border), borderMix) * Premultiply(image.Sample(imageSampler, input.uv));
    // Clip edges are on pixel boundaries, so a pixel centre is wholly in or out.
    float2 inside = min(input.pixel - input.clip.xy, input.clip.zw - input.pixel);
    float alpha = mixed.a * coverage * saturate(min(inside.x, inside.y) + 0.5);
    float3 straight = mixed.a > 0.0 ? mixed.rgb / mixed.a : float3(0.0, 0.0, 0.0);
    return float4(straight, alpha);
}
