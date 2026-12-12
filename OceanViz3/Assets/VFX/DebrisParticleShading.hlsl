// VFX Graph Custom HLSL block (output context) of the floating debris (DebrisEffectGraph and the Messinian Salinity
// Crisis copy). The output is an unlit, alpha-blended soft quad; this block replaces its colour with lit and hazed
// colour, per particle:
//  - Lighting: each speck scatters the daylight and the camera lamp's light in all directions (no facing), so specks
//    look light even when the sun is behind them. Light from the lamp is capped, so specks right in front of it do
//    not blow out; near that cap they grow a little, which reads as a soft glow (bloom runs before transparent
//    effects, so it does not touch them).
//    Specks are never darker than the water around them: suspended matter scatters the underwater light more than
//    clear water does, so a speck shows at least as a slightly lighter dot on the water colour. This matters where a
//    location lights its terrain with little or no sun (e.g. Pelagic) but its water colour is bright.
//  - Haze: the same water haze as the fullscreen Turbidity pass, at the particle's own distance and split view.
// Globals and shared functions: Assets/ShadersGeneric/Underwater/UnderwaterShading.hlsl.

#include "Assets/ShadersGeneric/Underwater/UnderwaterShading.hlsl"

// Most lamp light a speck takes, in light units: well under the daylight of a sunlit speck near the surface, so
// deep specks stay a faint, soft glow.
#define OCEANVIZ_DEBRIS_LAMP_CAP 1.5
// Extra size of a speck lit at the lamp cap (1 = twice as large).
#define OCEANVIZ_DEBRIS_GLOW_GROWTH 0.5
// Opacity multiplier on the graph's particle alpha, to keep the debris subtle. Each speck gets a fixed random share
// of it between OCEANVIZ_DEBRIS_MIN_OPACITY_SHARE and 1, so some specks are much fainter than others.
#define OCEANVIZ_DEBRIS_OPACITY 0.5
#define OCEANVIZ_DEBRIS_MIN_OPACITY_SHARE 0.2
// Salt for the per-speck random opacity, so it does not repeat the graph's other per-particle randoms.
#define OCEANVIZ_DEBRIS_OPACITY_SEED 0x2F6B9A1Du
// Darkest a speck gets, relative to the water colour around it: 1 + the speck's own (grey) colour, so 1.2-1.8x.
#define OCEANVIZ_DEBRIS_MIN_WATER_CONTRAST 1.0

void ShadeUnderwaterDebris(inout VFXAttributes attributes)
{
    float3 positionWS = attributes.position;
    float4 positionCS = VFXTransformPositionWorldToClip(positionWS);
    float screenX = positionCS.x / positionCS.w * 0.5 + 0.5;
    float eyeDepth = -VFXTransformPositionWorldToView(positionWS).z;

    float3 lamp = OceanVizLampIrradiance(positionWS);
    float lampLevel = max(lamp.r, max(lamp.g, lamp.b));
    lamp *= min(1.0, OCEANVIZ_DEBRIS_LAMP_CAP / max(lampLevel, 0.0001));
    float glow = saturate(lampLevel / OCEANVIZ_DEBRIS_LAMP_CAP);

    float3 hazeColor;
    float hazeAmount;
    OceanVizWaterHaze(screenX, eyeDepth, hazeColor, hazeAmount);

    float3 litColor = attributes.color * (_OceanVizDaylight.rgb + lamp) * OCEANVIZ_PARTICLE_SCATTER;
    litColor = max(litColor, hazeColor * (OCEANVIZ_DEBRIS_MIN_WATER_CONTRAST + attributes.color));
    attributes.color = lerp(litColor, hazeColor, hazeAmount);
    attributes.size *= 1.0 + OCEANVIZ_DEBRIS_GLOW_GROWTH * glow * glow;
    float opacityShare = lerp(OCEANVIZ_DEBRIS_MIN_OPACITY_SHARE, 1.0, FixedRand(attributes.particleId ^ OCEANVIZ_DEBRIS_OPACITY_SEED));
    attributes.alpha *= OCEANVIZ_DEBRIS_OPACITY * opacityShare;
}
