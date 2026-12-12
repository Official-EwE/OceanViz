#ifndef OCEANVIZ_PROCEDURAL_PREVIEW_HEIGHTFIELD
#define OCEANVIZ_PROCEDURAL_PREVIEW_HEIGHTFIELD

// Both diagnostic previews shade the connected physical heightfield, not each
// Terrain tile's independently clamped normal map or its current mesh LOD.
TEXTURE2D(_TerrainMetrics);
SAMPLER(sampler_TerrainMetrics);

float PreviewElevation(float2 gridPosition, float resolution)
{
    float2 uv = (gridPosition + 0.5) / resolution;
    return SAMPLE_TEXTURE2D_LOD(_TerrainMetrics, sampler_TerrainMetrics, uv, 0).a;
}

float3 PreviewNormalWS(float2 worldXZ, float4 mapParameters)
{
    float last = mapParameters.w - 1;
    float2 grid = saturate((worldXZ - mapParameters.xy) / mapParameters.z) * last;
    float left = max(0, grid.x - 1), right = min(last, grid.x + 1);
    float south = max(0, grid.y - 1), north = min(last, grid.y + 1);
    float cellSize = mapParameters.z / last;
    float dx = (PreviewElevation(float2(right, grid.y), mapParameters.w) -
        PreviewElevation(float2(left, grid.y), mapParameters.w)) / ((right - left) * cellSize);
    float dz = (PreviewElevation(float2(grid.x, north), mapParameters.w) -
        PreviewElevation(float2(grid.x, south), mapParameters.w)) / ((north - south) * cellSize);
    return normalize(float3(-dx, 1, -dz));
}

#endif
