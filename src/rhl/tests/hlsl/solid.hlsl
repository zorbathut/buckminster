// A full-target triangle in a color the defines pick: mode selection shows which shader drew by the color it left. The whole file compiles for each stage, the vertex stage without the color defines, so they default.
#ifndef RED
#define RED 0
#define GREEN 0
#define BLUE 0
#endif
struct VertexOutput
{
    float4 position : SV_Position;
};

[shader("vertex")]
VertexOutput vs_main(float2 position : POSITION)
{
    VertexOutput output;
    output.position = float4(position, 0.0, 1.0);
    return output;
}

[shader("pixel")]
float4 fs_main(VertexOutput input) : SV_Target0
{
    return float4(RED, GREEN, BLUE, 1.0);
}
