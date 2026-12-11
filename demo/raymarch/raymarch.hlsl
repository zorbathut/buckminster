// The raymarch demo's scene, all of it in the pixel shader: a signed-distance field sphere-traced per pixel, with soft shadows, ambient occlusion, a reflection bounce and fog. Outputs linear colour; the surface's sRGB format encodes it.
cbuffer Draw : register(b0, space1)
{
    // x, y: the frame's size in pixels; z: seconds; w: the scene (0, 1 or 2).
    float4 frame;
    // x: yaw, y: pitch, z: distance; w: seconds since the last pulse.
    float4 camera;
    // xyz: where the last pulse started; w: unused.
    float4 pulse;
};

struct VertexInput
{
    float2 position : POSITION;
};

struct VertexOutput
{
    float4 position : SV_Position;
};

[shader("vertex")]
VertexOutput vs_main(VertexInput input)
{
    VertexOutput output;
    output.position = float4(input.position, 0.0, 1.0);
    return output;
}

static const float Far = 60.0;
static const float Pi = 3.14159265;

float smin(float a, float b, float k)
{
    float h = saturate(0.5 + 0.5 * (b - a) / k);
    return lerp(b, a, h) - k * h * (1.0 - h);
}

float3 rotateY(float3 p, float a)
{
    float c = cos(a);
    float s = sin(a);
    return float3(c * p.x + s * p.z, p.y, -s * p.x + c * p.z);
}

// The pulse: a ring wave spreading from the pulse's origin, fading as it goes.
float wave(float3 p)
{
    float age = camera.w;
    float r = length(p.xz - pulse.xz);
    float front = age * 6.0;
    return 0.35 * exp(-age * 0.8) * exp(-(r - front) * (r - front) * 1.5) * step(0.0, age);
}

// Metaballs: smooth-unioned spheres on orbits.
float sceneBlobs(float3 p, float t)
{
    float d = Far;
    for (int i = 0; i < 7; i++)
    {
        float fi = float(i);
        float3 c = float3(sin(t * 0.7 + fi * 1.7) * 2.2, 1.4 + sin(t * 1.1 + fi * 2.3) * 0.9, cos(t * 0.5 + fi * 2.9) * 2.2);
        d = smin(d, length(p - c) - (0.55 + 0.15 * sin(fi * 3.1 + t)), 0.7);
    }
    return d;
}

// A sphere carved by a drifting gyroid shell.
float sceneGyroid(float3 p, float t)
{
    float3 q = rotateY(p - float3(0.0, 1.8, 0.0), t * 0.3);
    float sphere = length(q) - 1.9;
    float3 g = q * 3.0 + float3(0.0, t * 0.8, 0.0);
    float gyroid = abs(dot(sin(g), cos(g.yzx))) / 3.0 - 0.06;
    return max(sphere, gyroid * 0.7);
}

// A folded box fractal (a few Mandelbox-style iterations), slowly breathing.
float sceneFold(float3 p, float t)
{
    float3 z = rotateY(p - float3(0.0, 2.0, 0.0), t * 0.2) * 1.2;
    float3 offset = z;
    float dr = 1.0;
    float scale = -2.0 + 0.25 * sin(t * 0.4);
    for (int i = 0; i < 9; i++)
    {
        z = clamp(z, -1.0, 1.0) * 2.0 - z;
        float r2 = dot(z, z);
        float k = r2 < 0.25 ? 4.0 : (r2 < 1.0 ? 1.0 / r2 : 1.0);
        z *= k;
        dr *= k;
        z = z * scale + offset;
        dr = dr * abs(scale) + 1.0;
    }
    return (length(z) / abs(dr)) / 1.2;
}

// x: distance; y: material (0 floor, 1 object).
float2 map(float3 p)
{
    float t = frame.z;
    float floorDistance = p.y + wave(p);
    float object;
    if (frame.w < 0.5)
    {
        object = sceneBlobs(p, t);
    }
    else if (frame.w < 1.5)
    {
        object = sceneGyroid(p, t);
    }
    else
    {
        object = sceneFold(p, t);
    }
    object -= wave(p) * 0.5;
    return floorDistance < object ? float2(floorDistance, 0.0) : float2(object, 1.0);
}

float3 normalAt(float3 p)
{
    float2 e = float2(0.0015, 0.0);
    return normalize(float3(map(p + e.xyy).x - map(p - e.xyy).x, map(p + e.yxy).x - map(p - e.yxy).x, map(p + e.yyx).x - map(p - e.yyx).x));
}

// x: distance travelled (Far when nothing was hit); y: material.
float2 march(float3 origin, float3 direction)
{
    float travelled = 0.0;
    for (int i = 0; i < 160; i++)
    {
        float2 hit = map(origin + direction * travelled);
        if (hit.x < 0.0008 * travelled)
        {
            return float2(travelled, hit.y);
        }
        travelled += hit.x * 0.85;
        if (travelled > Far)
        {
            break;
        }
    }
    return float2(Far, -1.0);
}

float softShadow(float3 origin, float3 direction)
{
    float result = 1.0;
    float travelled = 0.02;
    for (int i = 0; i < 48; i++)
    {
        float d = map(origin + direction * travelled).x;
        result = min(result, 10.0 * d / travelled);
        travelled += clamp(d, 0.02, 0.4);
        if (result < 0.002 || travelled > 12.0)
        {
            break;
        }
    }
    return saturate(result);
}

float occlusion(float3 p, float3 n)
{
    float total = 0.0;
    float weight = 1.0;
    for (int i = 1; i <= 5; i++)
    {
        float h = 0.06 * float(i);
        total += weight * (h - map(p + n * h).x);
        weight *= 0.7;
    }
    return saturate(1.0 - 2.5 * total);
}

float3 palette(float x)
{
    return 0.5 + 0.5 * cos(2.0 * Pi * (x + float3(0.0, 0.33, 0.67)));
}

float3 sky(float3 direction)
{
    float3 low = float3(0.55, 0.42, 0.50);
    float3 high = float3(0.08, 0.12, 0.30);
    return lerp(low, high, saturate(direction.y * 1.5 + 0.2));
}

// Shades one surface hit, without reflections.
float3 shade(float3 p, float3 direction, float material, float3 light)
{
    float3 n = normalAt(p);
    float3 albedo;
    if (material < 0.5)
    {
        float2 cell = floor(p.xz);
        float checker = fmod(abs(cell.x + cell.y), 2.0);
        albedo = lerp(float3(0.10, 0.10, 0.12), float3(0.55, 0.55, 0.60), checker);
        albedo += palette(length(p.xz - pulse.xz) * 0.1 - camera.w * 0.5) * wave(p) * 4.0;
    }
    else
    {
        albedo = palette(dot(n, float3(0.3, 0.5, 0.2)) * 0.6 + frame.z * 0.05 + frame.w * 0.3) * 0.8;
    }
    float diffuse = saturate(dot(n, light)) * softShadow(p + n * 0.01, light);
    float ao = occlusion(p, n);
    float3 halfway = normalize(light - direction);
    float specular = pow(saturate(dot(n, halfway)), 48.0) * diffuse;
    float rim = pow(1.0 - saturate(dot(n, -direction)), 3.0);
    float3 color = albedo * (diffuse * float3(1.3, 1.15, 0.95) + ao * 0.25 * sky(n)) + specular * 0.8 + rim * ao * 0.15 * sky(direction);
    return color;
}

[shader("pixel")]
float4 fs_main(VertexOutput input) : SV_Target0
{
    float2 size = frame.xy;
    // Pixel position to a centred, y-up screen coordinate, the shorter side spanning -1 to 1.
    float2 uv = (float2(input.position.x, size.y - input.position.y) * 2.0 - size) / min(size.x, size.y);

    float yaw = camera.x;
    float pitch = camera.y;
    float3 target = float3(0.0, 1.4, 0.0);
    float3 origin = target + camera.z * float3(cos(pitch) * sin(yaw), sin(pitch), cos(pitch) * cos(yaw));
    float3 forward = normalize(target - origin);
    float3 right = normalize(cross(float3(0.0, 1.0, 0.0), forward));
    float3 up = cross(forward, right);
    float3 direction = normalize(forward * 1.8 + right * uv.x + up * uv.y);

    float3 light = normalize(float3(0.6, 0.8, 0.3));
    float2 hit = march(origin, direction);
    float3 color = sky(direction);
    if (hit.y >= 0.0)
    {
        float3 p = origin + direction * hit.x;
        color = shade(p, direction, hit.y, light);
        // One reflection bounce, stronger at grazing angles.
        float3 n = normalAt(p);
        float3 reflected = reflect(direction, n);
        float fresnel = 0.04 + 0.6 * pow(1.0 - saturate(dot(n, -direction)), 5.0);
        float3 bounceOrigin = p + n * 0.02;
        float2 bounce = march(bounceOrigin, reflected);
        float3 bounceColor = bounce.y >= 0.0 ? shade(bounceOrigin + reflected * bounce.x, reflected, bounce.y, light) : sky(reflected);
        color = lerp(color, bounceColor, fresnel + (hit.y < 0.5 ? 0.15 : 0.0));
        float fog = 1.0 - exp(-0.0025 * hit.x * hit.x);
        color = lerp(color, sky(direction), fog);
    }
    // Sun glow, a filmic-ish curve, and a vignette.
    color += float3(1.0, 0.7, 0.4) * pow(saturate(dot(direction, light)), 64.0) * 0.6;
    color = color / (1.0 + color);
    color *= 1.0 - 0.25 * dot(uv * 0.5, uv * 0.5);
    return float4(color, 1.0);
}
