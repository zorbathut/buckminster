// The golden triangle: a position and a color per vertex, the color interpolated across the face.
struct VertexOutput
{
    float4 position : SV_Position;
    [[vk::location(0)]] float3 color : COLOR;
};

[shader("vertex")]
VertexOutput vs_main([[vk::location(0)]] float2 position : POSITION, [[vk::location(1)]] float3 color : COLOR)
{
    VertexOutput output;
    output.position = float4(position, 0.0, 1.0);
    output.color = color;
    return output;
}

[shader("pixel")]
float4 fs_main(VertexOutput input) : SV_Target0
{
    return float4(input.color, 1.0);
}
