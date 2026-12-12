#ifndef OCEANVIZ_PROCEDURAL_TERRAIN_HEX_TILING_INCLUDED
#define OCEANVIZ_PROCEDURAL_TERRAIN_HEX_TILING_INCLUDED

// Hex-tiling after Mikkelsen, "Practical Real-Time Hex-Tiling" (JCGT 2022).
// Each pixel blends three randomly offset and rotated copies of a layer texture
// placed on a hexagonal grid, hiding the regular repeat of terrain layers.
// One HexTile set is computed per layer and shared by its albedo, normal and mask
// samples, so all maps of a layer stay aligned.

#define HEX_TILING_PI 3.14159265359

struct HexTile
{
    float2 uv[3];
    float2 ddxUV[3];
    float2 ddyUV[3];
    float2x2 rotation[3];
    float3 weights;
};

float2 HexTilingHash(float2 p)
{
    float2 r = mul(float2x2(127.1, 311.7, 269.5, 183.3), p);
    return frac(sin(r) * 43758.5453);
}

void HexTilingTriangleGrid(float2 uv, out float3 barycentric, out int2 vertex1, out int2 vertex2, out int2 vertex3)
{
    uv *= 2.0 * sqrt(3.0);
    float2 skewed = mul(float2x2(1.0, -0.57735027, 0.0, 1.15470054), uv);
    int2 baseId = int2(floor(skewed));
    float3 temp = float3(frac(skewed), 0.0);
    temp.z = 1.0 - temp.x - temp.y;
    float s = step(0.0, -temp.z);
    float s2 = 2.0 * s - 1.0;
    barycentric = float3(-temp.z * s2, s - temp.y * s2, s - temp.x * s2);
    vertex1 = baseId + int2(s, s);
    vertex2 = baseId + int2(s, 1.0 - s);
    vertex3 = baseId + int2(1.0 - s, s);
}

float2 HexTilingCenter(int2 vertex)
{
    return mul(float2x2(1.0, 0.5, 0.0, 1.0 / 1.15470054), float2(vertex)) / (2.0 * sqrt(3.0));
}

float2x2 HexTilingRotation(int2 vertex, float rotationStrength)
{
    float angle = abs(vertex.x * vertex.y) + abs(vertex.x + vertex.y) + HEX_TILING_PI;
    angle = fmod(angle, 2.0 * HEX_TILING_PI);
    if (angle < 0.0) angle += 2.0 * HEX_TILING_PI;
    if (angle > HEX_TILING_PI) angle -= 2.0 * HEX_TILING_PI;
    angle *= rotationStrength;
    float c = cos(angle);
    float s = sin(angle);
    return float2x2(c, -s, s, c);
}

// rotationStrength 0 keeps every copy upright (useful for directional patterns such as ripples); 1 allows full rotation.
// patchScale sizes the hexagonal patches: 1 gives patches about 0.3 texture repeats across, which suits fine-grained
// surfaces; larger values show bigger unbroken pieces of the texture, which suits rock with large slabs and joints.
HexTile CreateHexTile(float2 uv, float rotationStrength, float patchScale)
{
    HexTile tile;
    float3 barycentric;
    int2 vertices[3];
    HexTilingTriangleGrid(uv / patchScale, barycentric, vertices[0], vertices[1], vertices[2]);
    float2 ddxUV = ddx(uv);
    float2 ddyUV = ddy(uv);
    [unroll]
    for (int i = 0; i < 3; i++)
    {
        float2x2 rotation = HexTilingRotation(vertices[i], rotationStrength);
        float2 center = HexTilingCenter(vertices[i]) * patchScale;
        tile.uv[i] = mul(uv - center, rotation) + center + HexTilingHash(float2(vertices[i]));
        tile.ddxUV[i] = mul(ddxUV, rotation);
        tile.ddyUV[i] = mul(ddyUV, rotation);
        tile.rotation[i] = rotation;
    }
    tile.weights = barycentric;
    return tile;
}

// Moves all three copies by an offset in the unrotated layer UV space (used by parallax),
// keeping their blend weights so albedo, normal and mask samples stay aligned.
void OffsetHexTile(inout HexTile tile, float2 offset)
{
    [unroll]
    for (int i = 0; i < 3; i++)
        tile.uv[i] += mul(offset, tile.rotation[i]);
}

// Sharpens the barycentric weights, favouring brighter texels so transitions follow
// texture features instead of visible hexagons. Call once per layer using its albedo samples.
void FinalizeHexTileWeights(inout HexTile tile, half4 samples[3], float contrast, float sharpness)
{
    float3 luminance = float3(dot(samples[0].rgb, half3(0.299, 0.587, 0.114)),
                              dot(samples[1].rgb, half3(0.299, 0.587, 0.114)),
                              dot(samples[2].rgb, half3(0.299, 0.587, 0.114)));
    float3 weights = lerp(1.0, luminance, contrast) * pow(max(tile.weights, 1e-6), sharpness);
    tile.weights = weights / (weights.x + weights.y + weights.z);
}

void SampleHexTile(TEXTURE2D_PARAM(tex, samplerTex), HexTile tile, out half4 samples[3])
{
    [unroll]
    for (int i = 0; i < 3; i++)
        samples[i] = SAMPLE_TEXTURE2D_GRAD(tex, samplerTex, tile.uv[i], tile.ddxUV[i], tile.ddyUV[i]);
}

half4 BlendHexTile(HexTile tile, half4 samples[3])
{
    return samples[0] * tile.weights.x + samples[1] * tile.weights.y + samples[2] * tile.weights.z;
}

// Rotates each tangent-space normal back into the unrotated layer space before blending.
half3 SampleHexTileNormal(TEXTURE2D_PARAM(tex, samplerTex), HexTile tile, half scale)
{
    half3 normal = 0.0;
    [unroll]
    for (int i = 0; i < 3; i++)
    {
        half4 packed = SAMPLE_TEXTURE2D_GRAD(tex, samplerTex, tile.uv[i], tile.ddxUV[i], tile.ddyUV[i]);
        half3 n = UnpackNormalScale(packed, scale);
        n.xy = mul(tile.rotation[i], n.xy);
        normal += n * tile.weights[i];
    }
    return normal;
}

#endif
