// Shared underwater shading for effects drawn after the Turbidity pass (transparent queue): the debris particles
// (DebrisParticleShading.hlsl, a VFX Graph Custom HLSL block) and the god rays (UnderwaterGodray.shader).
// Opaque geometry is hazed by the fullscreen Turbidity pass instead; transparent effects cannot be, because that pass
// only knows the depth of the opaque surface behind them and would fog them as if they were that far away.
//
// The values are global shader properties published every frame by UnderwaterShaderGlobals (C#):
// haze and daylight by LocationScript, the camera lamp by SimulationModeCameraRig.
//
// The haze functions mirror the Turbidity shader graph (TurbidityShaderGraph with Subgraph-TurbidityMask in
// Depth + Exponential mode, Subgraph-TurbidityValueToColor and Subgraph-ViewMaskWobblyEdge without noise).
// Keep them in sync when that graph changes.

#ifndef OCEANVIZ_UNDERWATER_SHADING_INCLUDED
#define OCEANVIZ_UNDERWATER_SHADING_INCLUDED

// Haze (water turbidity), one entry per split view.
float4 _OceanVizHazeTurbidity;     // Turbidity value of views 0-3 (-1 to 1).
float4 _OceanVizHazeViewStart;     // Normalized screen x where each view starts.
float4 _OceanVizHazeViewEnd;       // Normalized screen x where each view ends; start == end for unused views.
float4 _OceanVizHazeColorMinusOne; // Water colour at turbidity -1 (linear).
float4 _OceanVizHazeColorZero;     // Water colour at turbidity 0 (linear).
float4 _OceanVizHazeColorOne;      // Water colour at turbidity 1 (linear).
float _OceanVizHazeLightAmount;    // Daylight fraction at the camera depth (Beer-Lambert transmittance).

// Daylight reaching the camera depth: the location's sun lights (colour x depth-faded intensity) plus its
// depth-faded ambient light, in linear RGB. Small particles scatter it in all directions.
float4 _OceanVizDaylight;

// Camera lamp (spotlight).
float4 _OceanVizLampPositionRange;   // xyz world position, w range.
float4 _OceanVizLampDirectionCosOuter; // xyz forward, w cosine of half the outer cone angle.
float4 _OceanVizLampColorCosInner;   // rgb colour x intensity (linear), w cosine of half the inner cone angle.

// How much of the light falling on a small speck it sends towards the camera. A Lambert sphere seen from a
// random direction averages roughly a quarter of the light on it, which keeps specks in the same brightness
// range as sunlit terrain.
#define OCEANVIZ_PARTICLE_SCATTER 0.25

// Turbidity value -> water colour, as Subgraph-TurbidityValueToColor.
float3 OceanVizHazeColorForTurbidity(float turbidity)
{
    float value = clamp(turbidity, -0.9, 0.9);
    float3 towardsOne = lerp(_OceanVizHazeColorZero.rgb, _OceanVizHazeColorOne.rgb, saturate(value));
    float3 towardsMinusOne = lerp(_OceanVizHazeColorOne.rgb, _OceanVizHazeColorMinusOne.rgb, saturate(-value));
    return lerp(towardsOne, towardsMinusOne, abs(value));
}

// Haze amount at a view depth, as Subgraph-TurbidityMask (Depth mode, Exponential density).
float OceanVizHazeMaskForTurbidity(float turbidity, float eyeDepth)
{
    float density = lerp(0.04, 0.5, pow(abs(turbidity), 4.0));
    return saturate(1.0 - exp(-max(eyeDepth * density, 0.0)));
}

// Water haze colour (already darkened by depth) and amount for a point at the given normalized screen x and view depth.
void OceanVizWaterHaze(float screenX, float eyeDepth, out float3 hazeColor, out float hazeAmount)
{
    hazeColor = float3(0.0, 0.0, 0.0);
    hazeAmount = 0.0;
    [unroll]
    for (int view = 0; view < 4; view++)
    {
        // Same test as Subgraph-ViewMaskWobblyEdge: start < x <= end.
        float inView = step(screenX, _OceanVizHazeViewEnd[view]) - step(screenX, _OceanVizHazeViewStart[view]);
        float turbidity = _OceanVizHazeTurbidity[view];
        hazeColor += OceanVizHazeColorForTurbidity(turbidity) * inView;
        hazeAmount += OceanVizHazeMaskForTurbidity(abs(turbidity), eyeDepth) * inView;
    }
    hazeColor *= _OceanVizHazeLightAmount;
}

// Light from the camera lamp falling on a point, with URP's spotlight falloff (inverse square, smooth range end,
// smooth cone edge).
float3 OceanVizLampIrradiance(float3 positionWS)
{
    float3 toPoint = positionWS - _OceanVizLampPositionRange.xyz;
    float distanceSquared = max(dot(toPoint, toPoint), 0.0001);
    float rangeSquared = _OceanVizLampPositionRange.w * _OceanVizLampPositionRange.w;
    float rangeFactor = saturate(1.0 - (distanceSquared * distanceSquared) / (rangeSquared * rangeSquared));
    rangeFactor *= rangeFactor;
    float cosAngle = dot(toPoint * rsqrt(distanceSquared), _OceanVizLampDirectionCosOuter.xyz);
    float coneFactor = smoothstep(_OceanVizLampDirectionCosOuter.w, _OceanVizLampColorCosInner.w, cosAngle);
    return _OceanVizLampColorCosInner.rgb * (rangeFactor * coneFactor / distanceSquared);
}

#endif
