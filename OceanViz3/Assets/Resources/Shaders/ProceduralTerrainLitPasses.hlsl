// Copy of URP 17 Shaders/Terrain/TerrainLitPasses.hlsl for the procedural seabed.
// Changes: layers are sampled with hex-tiling (ProceduralTerrainHexTiling.hlsl), the albedo gets
// large-scale world-space variation, and height-blended terrain can use a one-step parallax offset
// (ApplyParallaxOffset). The depth-normals pass (SurfaceDepthNormalsFragment) writes the same surface
// normal as the lit pass instead of URP's mesh normal. Keep the rest in sync with URP on upgrades.
#ifndef OCEANVIZ_PROCEDURAL_TERRAIN_LIT_PASSES_INCLUDED
#define OCEANVIZ_PROCEDURAL_TERRAIN_LIT_PASSES_INCLUDED

// Parallax needs layer heights (mask maps), the height blend that defines the visible surface,
// and instanced terrain data to convert metres to terrain UVs.
#if defined(_TERRAIN_PARALLAX) && defined(_MASKMAP) && defined(_TERRAIN_BLEND_HEIGHT) && defined(UNITY_INSTANCING_ENABLED)
    #define PROCEDURAL_TERRAIN_PARALLAX
#endif

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/GBufferOutput.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DBuffer.hlsl"
#include "ProceduralTerrainHexTiling.hlsl"

float4 _HexRotationStrength;
float4 _HexPatchScale;
float _HexContrast;
float _HexSharpness;
float _MacroVariationStrength;
float _MacroVariationScale;
float _OpacityBlend;
float _ParallaxDepth;
float _ParallaxFadeStart;
float _ParallaxFadeEnd;

struct Attributes
{
    float4 positionOS : POSITION;
    float3 normalOS : NORMAL;
    float2 texcoord : TEXCOORD0;
    UNITY_VERTEX_INPUT_INSTANCE_ID
};

struct Varyings
{
    float4 uvMainAndLM              : TEXCOORD0; // xy: control, zw: lightmap
    #ifndef TERRAIN_SPLAT_BASEPASS
        float4 uvSplat01                : TEXCOORD1; // xy: splat0, zw: splat1
        float4 uvSplat23                : TEXCOORD2; // xy: splat2, zw: splat3
    #endif

    #if defined(_NORMALMAP) && !defined(ENABLE_TERRAIN_PERPIXEL_NORMAL)
        half4 normal                    : TEXCOORD3;    // xyz: normal, w: viewDir.x
        half4 tangent                   : TEXCOORD4;    // xyz: tangent, w: viewDir.y
        half4 bitangent                 : TEXCOORD5;    // xyz: bitangent, w: viewDir.z
    #else
        half3 normal                    : TEXCOORD3;
        half3 vertexSH                  : TEXCOORD4; // SH
    #endif

    #ifdef _ADDITIONAL_LIGHTS_VERTEX
        half4 fogFactorAndVertexLight   : TEXCOORD6; // x: fogFactor, yzw: vertex light
    #else
        half  fogFactor                 : TEXCOORD6;
    #endif

    float3 positionWS               : TEXCOORD7;

    #if defined(REQUIRES_VERTEX_SHADOW_COORD_INTERPOLATOR)
        float4 shadowCoord              : TEXCOORD8;
    #endif

#if defined(DYNAMICLIGHTMAP_ON)
    float2 dynamicLightmapUV        : TEXCOORD9;
#endif

#ifdef USE_APV_PROBE_OCCLUSION
    float4 probeOcclusion           : TEXCOORD10;
#endif

    float4 clipPos                  : SV_POSITION;
    UNITY_VERTEX_OUTPUT_STEREO
};

#if defined(ENABLE_TERRAIN_PERPIXEL_NORMAL)
// Terrain surface normal from the instanced terrain normal map, before layer normal maps.
half3 SampleTerrainPerPixelNormalWS(float2 terrainUV)
{
    float2 sampleCoords = (terrainUV / _TerrainHeightmapRecipSize.zw + 0.5f) * _TerrainHeightmapRecipSize.xy;
    return TransformObjectToWorldNormal(normalize(SAMPLE_TEXTURE2D(_TerrainNormalmapTexture, sampler_TerrainNormalmapTexture, sampleCoords).rgb * 2 - 1));
}
#endif

// World-space surface normal: the terrain normal (per pixel when instanced) with the blended layer normal
// map applied. Shared by the lit and depth-normals passes so screen-space effects see the lit surface.
half3 SurfaceNormalWS(Varyings IN, half3 normalTS)
{
    #if defined(_NORMALMAP) && !defined(ENABLE_TERRAIN_PERPIXEL_NORMAL)
        half3 normalWS = TransformTangentToWorld(normalTS, half3x3(-IN.tangent.xyz, IN.bitangent.xyz, IN.normal.xyz));
    #elif defined(ENABLE_TERRAIN_PERPIXEL_NORMAL)
        half3 terrainNormalWS = SampleTerrainPerPixelNormalWS(IN.uvMainAndLM.xy);
        half3 tangentWS = cross(GetObjectToWorldMatrix()._13_23_33, terrainNormalWS);
        half3 normalWS = TransformTangentToWorld(normalTS, half3x3(-tangentWS, cross(terrainNormalWS, tangentWS), terrainNormalWS));
    #else
        half3 normalWS = IN.normal;
    #endif
    return NormalizeNormalPerPixel(normalWS);
}

void InitializeInputData(Varyings IN, half3 normalTS, out InputData inputData)
{
    inputData = (InputData)0;

    inputData.positionWS = IN.positionWS;
    inputData.positionCS = IN.clipPos;

    #if defined(_NORMALMAP) && !defined(ENABLE_TERRAIN_PERPIXEL_NORMAL)
        half3 viewDirWS = half3(IN.normal.w, IN.tangent.w, IN.bitangent.w);
        inputData.tangentToWorld = half3x3(-IN.tangent.xyz, IN.bitangent.xyz, IN.normal.xyz);
        half3 SH = 0;
    #else
        half3 viewDirWS = GetWorldSpaceNormalizeViewDir(IN.positionWS);
        half3 SH = IN.vertexSH;
    #endif

    inputData.normalWS = SurfaceNormalWS(IN, normalTS);
    inputData.viewDirectionWS = viewDirWS;

    #if defined(REQUIRES_VERTEX_SHADOW_COORD_INTERPOLATOR)
        inputData.shadowCoord = IN.shadowCoord;
    #elif defined(MAIN_LIGHT_CALCULATE_SHADOWS)
        inputData.shadowCoord = TransformWorldToShadowCoord(inputData.positionWS);
    #else
        inputData.shadowCoord = float4(0, 0, 0, 0);
    #endif

    #ifdef _ADDITIONAL_LIGHTS_VERTEX
        inputData.fogCoord = InitializeInputDataFog(float4(IN.positionWS, 1.0), IN.fogFactorAndVertexLight.x);
        inputData.vertexLighting = IN.fogFactorAndVertexLight.yzw;
    #else
    inputData.fogCoord = InitializeInputDataFog(float4(IN.positionWS, 1.0), IN.fogFactor);
    #endif

    inputData.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(IN.clipPos);

    #if defined(DEBUG_DISPLAY)
    #if defined(DYNAMICLIGHTMAP_ON)
    inputData.dynamicLightmapUV = IN.dynamicLightmapUV;
    #endif
    #if defined(LIGHTMAP_ON)
    inputData.staticLightmapUV = IN.uvMainAndLM.zw;
    #else
    inputData.vertexSH = SH;
    #endif
    #if defined(USE_APV_PROBE_OCCLUSION)
    inputData.probeOcclusion = IN.probeOcclusion;
    #endif
    #endif
}

void InitializeBakedGIData(Varyings IN, inout InputData inputData)
{
    #if defined(_NORMALMAP) && !defined(ENABLE_TERRAIN_PERPIXEL_NORMAL)
    half3 SH = 0;
    #else
    half3 SH = IN.vertexSH;
    #endif

#if defined(_SCREEN_SPACE_IRRADIANCE)
    inputData.bakedGI = SAMPLE_GI(_ScreenSpaceIrradiance, inputData.positionCS.xy);
#elif defined(DYNAMICLIGHTMAP_ON)
    inputData.bakedGI = SAMPLE_GI(IN.uvMainAndLM.zw, IN.dynamicLightmapUV, SH, inputData.normalWS);
    inputData.shadowMask = SAMPLE_SHADOWMASK(IN.uvMainAndLM.zw);
#elif !defined(LIGHTMAP_ON) && (defined(PROBE_VOLUMES_L1) || defined(PROBE_VOLUMES_L2))
    inputData.bakedGI = SAMPLE_GI(SH,
        GetAbsolutePositionWS(inputData.positionWS),
        inputData.normalWS,
        inputData.viewDirectionWS,
        inputData.positionCS.xy,
        IN.probeOcclusion,
        inputData.shadowMask);
#else
    inputData.bakedGI = SAMPLE_GI(IN.uvMainAndLM.zw, SH, inputData.normalWS);
    inputData.shadowMask = SAMPLE_SHADOWMASK(IN.uvMainAndLM.zw);
#endif
}

#ifndef TERRAIN_SPLAT_BASEPASS

void CreateHexTiles(float4 uvSplat01, float4 uvSplat23, out HexTile tiles[4])
{
    tiles[0] = CreateHexTile(uvSplat01.xy, _HexRotationStrength.x, _HexPatchScale.x);
    tiles[1] = CreateHexTile(uvSplat01.zw, _HexRotationStrength.y, _HexPatchScale.y);
    tiles[2] = CreateHexTile(uvSplat23.xy, _HexRotationStrength.z, _HexPatchScale.z);
    tiles[3] = CreateHexTile(uvSplat23.zw, _HexRotationStrength.w, _HexPatchScale.w);
}

// Samples each layer's albedo and sharpens that layer's hex weights from the samples.
void SampleHexAlbedo(inout HexTile tiles[4], out half4 diffAlbedo[4])
{
    half4 samples[3];
    SampleHexTile(TEXTURE2D_ARGS(_Splat0, sampler_Splat0), tiles[0], samples);
    FinalizeHexTileWeights(tiles[0], samples, _HexContrast, _HexSharpness);
    diffAlbedo[0] = BlendHexTile(tiles[0], samples);
    SampleHexTile(TEXTURE2D_ARGS(_Splat1, sampler_Splat0), tiles[1], samples);
    FinalizeHexTileWeights(tiles[1], samples, _HexContrast, _HexSharpness);
    diffAlbedo[1] = BlendHexTile(tiles[1], samples);
    SampleHexTile(TEXTURE2D_ARGS(_Splat2, sampler_Splat0), tiles[2], samples);
    FinalizeHexTileWeights(tiles[2], samples, _HexContrast, _HexSharpness);
    diffAlbedo[2] = BlendHexTile(tiles[2], samples);
    SampleHexTile(TEXTURE2D_ARGS(_Splat3, sampler_Splat0), tiles[3], samples);
    FinalizeHexTileWeights(tiles[3], samples, _HexContrast, _HexSharpness);
    diffAlbedo[3] = BlendHexTile(tiles[3], samples);
}

void NormalMapMix(HexTile tiles[4], inout half4 splatControl, inout half3 mixedNormal)
{
    #if defined(_NORMALMAP)
        half3 nrm = half(0.0);
        nrm += splatControl.r * SampleHexTileNormal(TEXTURE2D_ARGS(_Normal0, sampler_Normal0), tiles[0], _NormalScale0);
        nrm += splatControl.g * SampleHexTileNormal(TEXTURE2D_ARGS(_Normal1, sampler_Normal0), tiles[1], _NormalScale1);
        nrm += splatControl.b * SampleHexTileNormal(TEXTURE2D_ARGS(_Normal2, sampler_Normal0), tiles[2], _NormalScale2);
        nrm += splatControl.a * SampleHexTileNormal(TEXTURE2D_ARGS(_Normal3, sampler_Normal0), tiles[3], _NormalScale3);

        // avoid risk of NaN when normalizing.
        #if !HALF_IS_FLOAT
            nrm.z += half(0.01);
        #else
            nrm.z += 1e-5f;
        #endif

        mixedNormal = normalize(nrm.xyz);
    #endif
}

void SplatmapMix(HexTile tiles[4], half4 diffAlbedo[4], inout half4 splatControl, out half weight, out half4 mixedDiffuse, out half4 defaultSmoothness, inout half3 mixedNormal)
{
    // This might be a bit of a gamble -- the assumption here is that if the diffuseMap has no
    // alpha channel, then diffAlbedo[n].a = 1.0 (and _DiffuseHasAlphaN = 0.0)
    // Prior to coming in, _SmoothnessN is actually set to max(_DiffuseHasAlphaN, _SmoothnessN)
    // This means that if we have an alpha channel, _SmoothnessN is locked to 1.0 and
    // otherwise, the true slider value is passed down and diffAlbedo[n].a == 1.0.
    defaultSmoothness = half4(diffAlbedo[0].a, diffAlbedo[1].a, diffAlbedo[2].a, diffAlbedo[3].a);
    defaultSmoothness *= half4(_Smoothness0, _Smoothness1, _Smoothness2, _Smoothness3);

#ifndef _TERRAIN_BLEND_HEIGHT // density blending
    if(_NumLayersCount <= 4)
    {
        // 20.0 is the number of steps in inputAlphaMask (Density mask. We decided 20 empirically)
        half4 opacityAsDensity = saturate((half4(diffAlbedo[0].a, diffAlbedo[1].a, diffAlbedo[2].a, diffAlbedo[3].a) - (1 - splatControl)) * 20.0);
        opacityAsDensity += 0.001h * splatControl;      // if all weights are zero, default to what the blend mask says
        half4 useOpacityAsDensityParam = { _DiffuseRemapScale0.w, _DiffuseRemapScale1.w, _DiffuseRemapScale2.w, _DiffuseRemapScale3.w }; // 1 is off
        splatControl = lerp(opacityAsDensity, splatControl, useOpacityAsDensityParam);
    }
#endif

    // Now that splatControl has changed, we can compute the final weight and normalize
    weight = dot(splatControl, 1.0h);

#ifdef TERRAIN_SPLAT_ADDPASS
    clip(weight <= 0.005h ? -1.0h : 1.0h);
#endif

#ifndef _TERRAIN_BASEMAP_GEN
    // Normalize weights before lighting and restore weights in final modifier functions so that the overal
    // lighting result can be correctly weighted.
    splatControl /= (weight + HALF_MIN);
#endif

    mixedDiffuse = 0.0h;
    mixedDiffuse += diffAlbedo[0] * half4(_DiffuseRemapScale0.rgb * splatControl.rrr, 1.0h);
    mixedDiffuse += diffAlbedo[1] * half4(_DiffuseRemapScale1.rgb * splatControl.ggg, 1.0h);
    mixedDiffuse += diffAlbedo[2] * half4(_DiffuseRemapScale2.rgb * splatControl.bbb, 1.0h);
    mixedDiffuse += diffAlbedo[3] * half4(_DiffuseRemapScale3.rgb * splatControl.aaa, 1.0h);

    NormalMapMix(tiles, splatControl, mixedNormal);
}

float MacroVariationValueNoise(float2 p)
{
    float2 cell = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    float a = HexTilingHash(cell).x;
    float b = HexTilingHash(cell + float2(1.0, 0.0)).x;
    float c = HexTilingHash(cell + float2(0.0, 1.0)).x;
    float d = HexTilingHash(cell + float2(1.0, 1.0)).x;
    return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
}

// Large, soft brightness and tint changes in world space, so the seabed does not read as
// one uniform texture at middle and far distances. World space keeps it continuous across tiles.
half3 ApplyMacroVariation(half3 albedo, float3 positionWS)
{
    float2 p = positionWS.xz / max(_MacroVariationScale, 0.01);
    float noise = MacroVariationValueNoise(p) * 0.5
        + MacroVariationValueNoise(p * 2.03 + 17.1) * 0.3
        + MacroVariationValueNoise(p * 4.11 + 41.7) * 0.2;
    float tintNoise = MacroVariationValueNoise(p * 0.71 + 93.3);
    half3 tint = lerp(half3(1.04, 1.0, 0.94), half3(0.96, 1.0, 1.05), tintNoise);
    tint = lerp(half3(1.0, 1.0, 1.0), tint, saturate(_MacroVariationStrength * 2.0));
    half brightness = 1.0 + _MacroVariationStrength * (noise * 2.0 - 1.0);
    return albedo * tint * brightness;
}

#endif

#ifdef _TERRAIN_BLEND_HEIGHT
half4 HeightBlendWeights(half4 splatControl, half4 heights)
{
    // OceanViz change: heights (mask blue channel) are added to the splat weights instead of multiplied,
    // so wherever two layers have similar weights the taller texel wins (sand fills between pebbles,
    // ripple crests poke through mud) instead of the border just following the smooth splat map.
    // Layers with zero weight stay hidden: the result is multiplied by splatControl below.
    half4 splatHeight = heights + splatControl.rgba;
    half maxHeight = max(splatHeight.r, max(splatHeight.g, max(splatHeight.b, splatHeight.a)));

    // Ensure that the transition height is not zero.
    half transition = max(_HeightTransition, 1e-5);

    // This sets the highest splat to "transition", and everything else to a lower value relative to that, clamping to zero
    // Then we clamp this to zero and normalize everything
    half4 weightedHeights = splatHeight + transition - maxHeight.xxxx;
    weightedHeights = max(0, weightedHeights);

    // We need to add an epsilon here for active layers (hence the blendMask again)
    // so that at least a layer shows up if everything's too low.
    weightedHeights = (weightedHeights + 1e-6) * splatControl;

    // Normalize (and clamp to epsilon to keep from dividing by zero)
    half sumHeight = max(dot(weightedHeights, half4(1, 1, 1, 1)), 1e-6);
    return weightedHeights / sumHeight.xxxx;
}

// OceanViz change: mixes plain opacity (coverage) blending into the height blend. Height blending alone
// lets one layer win outright at every texel, so where the generator's coverage fades gradually (a thin
// veneer of sand over rock) the terrain still shows two hard materials. With _OpacityBlend the losing
// layer stays partly visible in proportion to its coverage, while the height detail of the border remains.
half4 SurfaceBlendWeights(half4 splatControl, half4 heights)
{
    half4 coverage = splatControl / max(dot(splatControl, half4(1, 1, 1, 1)), 1e-6);
    return lerp(HeightBlendWeights(splatControl, heights), coverage, (half)_OpacityBlend);
}

void HeightBasedSplatModify(inout half4 splatControl, in half4 masks[4])
{
    splatControl = SurfaceBlendWeights(splatControl, half4(masks[0].b, masks[1].b, masks[2].b, masks[3].b));
}
#endif

void SplatmapFinalColor(inout half4 color, half fogCoord)
{
    color.rgb *= color.a;

    #ifndef TERRAIN_GBUFFER // Technically we don't need fogCoord, but it is still passed from the vertex shader.

    #ifdef TERRAIN_SPLAT_ADDPASS
        color.rgb = MixFogColor(color.rgb, half3(0,0,0), fogCoord);
    #else
        color.rgb = MixFog(color.rgb, fogCoord);
    #endif

    #endif
}

void SetupTerrainDebugTextureData(inout InputData inputData, float2 uv)
{
    #if defined(DEBUG_DISPLAY)
        #if defined(TERRAIN_SPLAT_ADDPASS)
            if (_DebugMipInfoMode != DEBUGMIPINFOMODE_NONE)
            {
                discard; // Layer 4 & beyond are done additively, doesn't make sense for the mipmap streaming debug views -> stop.
            }
        #endif

        switch (_DebugMipMapTerrainTextureMode)
        {
            case DEBUGMIPMAPMODETERRAINTEXTURE_CONTROL:
                SETUP_DEBUG_TEXTURE_DATA_FOR_TEX(inputData, TRANSFORM_TEX(uv, _Control), _Control);
                break;
            case DEBUGMIPMAPMODETERRAINTEXTURE_LAYER0:
                SETUP_DEBUG_TEXTURE_DATA_FOR_TEX(inputData, TRANSFORM_TEX(uv, _Splat0), _Splat0);
                break;
            case DEBUGMIPMAPMODETERRAINTEXTURE_LAYER1:
                SETUP_DEBUG_TEXTURE_DATA_FOR_TEX(inputData, TRANSFORM_TEX(uv, _Splat1), _Splat1);
                break;
            case DEBUGMIPMAPMODETERRAINTEXTURE_LAYER2:
                SETUP_DEBUG_TEXTURE_DATA_FOR_TEX(inputData, TRANSFORM_TEX(uv, _Splat2), _Splat2);
                break;
            case DEBUGMIPMAPMODETERRAINTEXTURE_LAYER3:
                SETUP_DEBUG_TEXTURE_DATA_FOR_TEX(inputData, TRANSFORM_TEX(uv, _Splat3), _Splat3);
                break;
            default:
                break;
        }

        // TERRAIN_STREAM_INFO: no streamInfo will have been set (no MeshRenderer); set status to "6" to reflect in the debug status that this is a terrain
        // also, set the per-material status to "4" to indicate warnings
        inputData.streamInfo = TERRAIN_STREAM_INFO;
    #endif
}

///////////////////////////////////////////////////////////////////////////////
//                  Vertex and Fragment functions                            //
///////////////////////////////////////////////////////////////////////////////

// Used in Standard Terrain shader
Varyings SplatmapVert(Attributes v)
{
    Varyings o = (Varyings)0;

    UNITY_SETUP_INSTANCE_ID(v);
    UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
    TerrainInstancing(v.positionOS, v.normalOS, v.texcoord);

    VertexPositionInputs Attributes = GetVertexPositionInputs(v.positionOS.xyz);

    o.uvMainAndLM.xy = v.texcoord;
    o.uvMainAndLM.zw = v.texcoord * unity_LightmapST.xy + unity_LightmapST.zw;

    #ifndef TERRAIN_SPLAT_BASEPASS
        o.uvSplat01.xy = TRANSFORM_TEX(v.texcoord, _Splat0);
        o.uvSplat01.zw = TRANSFORM_TEX(v.texcoord, _Splat1);
        o.uvSplat23.xy = TRANSFORM_TEX(v.texcoord, _Splat2);
        o.uvSplat23.zw = TRANSFORM_TEX(v.texcoord, _Splat3);
    #endif

#if defined(DYNAMICLIGHTMAP_ON)
    o.dynamicLightmapUV = v.texcoord * unity_DynamicLightmapST.xy + unity_DynamicLightmapST.zw;
#endif

    #if defined(_NORMALMAP) && !defined(ENABLE_TERRAIN_PERPIXEL_NORMAL)
        half3 viewDirWS = GetWorldSpaceNormalizeViewDir(Attributes.positionWS);
        float4 vertexTangent = float4(cross(float3(0, 0, 1), v.normalOS), 1.0);
        VertexNormalInputs normalInput = GetVertexNormalInputs(v.normalOS, vertexTangent);

        o.normal = half4(normalInput.normalWS, viewDirWS.x);
        o.tangent = half4(normalInput.tangentWS, viewDirWS.y);
        o.bitangent = half4(normalInput.bitangentWS, viewDirWS.z);
    #else
        o.normal = TransformObjectToWorldNormal(v.normalOS);
        OUTPUT_SH4(Attributes.positionWS, o.normal.xyz, GetWorldSpaceNormalizeViewDir(Attributes.positionWS), o.vertexSH, o.probeOcclusion);
    #endif

    half fogFactor = 0;
    #if !defined(_FOG_FRAGMENT)
        fogFactor = ComputeFogFactor(Attributes.positionCS.z);
    #endif

    #ifdef _ADDITIONAL_LIGHTS_VERTEX
        o.fogFactorAndVertexLight.x = fogFactor;
        o.fogFactorAndVertexLight.yzw = VertexLighting(Attributes.positionWS, o.normal.xyz);
    #else
        o.fogFactor = fogFactor;
    #endif

    o.positionWS = Attributes.positionWS;
    o.clipPos = Attributes.positionCS;

    #if defined(REQUIRES_VERTEX_SHADOW_COORD_INTERPOLATOR)
        o.shadowCoord = GetShadowCoord(Attributes);
    #endif

    return o;
}

void ComputeMasks(out half4 masks[4], half4 hasMask, HexTile tiles[4])
{
    masks[0] = 0.5h;
    masks[1] = 0.5h;
    masks[2] = 0.5h;
    masks[3] = 0.5h;

#ifdef _MASKMAP
    half4 samples[3];
    SampleHexTile(TEXTURE2D_ARGS(_Mask0, sampler_Mask0), tiles[0], samples);
    masks[0] = lerp(masks[0], BlendHexTile(tiles[0], samples), hasMask.x);
    SampleHexTile(TEXTURE2D_ARGS(_Mask1, sampler_Mask0), tiles[1], samples);
    masks[1] = lerp(masks[1], BlendHexTile(tiles[1], samples), hasMask.y);
    SampleHexTile(TEXTURE2D_ARGS(_Mask2, sampler_Mask0), tiles[2], samples);
    masks[2] = lerp(masks[2], BlendHexTile(tiles[2], samples), hasMask.z);
    SampleHexTile(TEXTURE2D_ARGS(_Mask3, sampler_Mask0), tiles[3], samples);
    masks[3] = lerp(masks[3], BlendHexTile(tiles[3], samples), hasMask.w);
#endif

    masks[0] *= _MaskMapRemapScale0.rgba;
    masks[0] += _MaskMapRemapOffset0.rgba;
    masks[1] *= _MaskMapRemapScale1.rgba;
    masks[1] += _MaskMapRemapOffset1.rgba;
    masks[2] *= _MaskMapRemapScale2.rgba;
    masks[2] += _MaskMapRemapOffset2.rgba;
    masks[3] *= _MaskMapRemapScale3.rgba;
    masks[3] += _MaskMapRemapOffset3.rgba;
}

#ifdef PROCEDURAL_TERRAIN_PARALLAX
// One-step parallax offset on the height-blended surface. The blended height (0-1 after each
// layer's mask remap, 0.5 = terrain surface) is lifted by up to _ParallaxDepth metres along the
// terrain normal; every layer is shifted by the same world offset, so layer borders and
// height-blend transitions stay aligned. Fades out between _ParallaxFadeStart and _ParallaxFadeEnd.
void ApplyParallaxOffset(Varyings IN, half4 splatControl, half4 hasMask, inout HexTile tiles[4])
{
    float3 toCamera = GetCameraPositionWS() - IN.positionWS;
    float cameraDistance = length(toCamera);
    float fade = saturate((_ParallaxFadeEnd - cameraDistance) / max(_ParallaxFadeEnd - _ParallaxFadeStart, 0.001));
    UNITY_BRANCH
    if (fade > 0.0)
    {
        half4 masks[4];
        ComputeMasks(masks, hasMask, tiles);
        half4 heights = half4(masks[0].b, masks[1].b, masks[2].b, masks[3].b);
        float height = dot(SurfaceBlendWeights(splatControl, heights), heights);

        #if defined(ENABLE_TERRAIN_PERPIXEL_NORMAL)
            float3 normalWS = SampleTerrainPerPixelNormalWS(IN.uvMainAndLM.xy);
        #else
            float3 normalWS = normalize(IN.normal.xyz);
        #endif
        float3 viewDirWS = toCamera / max(cameraDistance, 0.001);
        // 0.42 limits the offset at grazing angles, as in Unity's ParallaxOffset1Step.
        float lift = (height - 0.5) * _ParallaxDepth * fade;
        float2 offsetMetres = viewDirWS.xz * lift / (dot(viewDirWS, normalWS) + 0.42);

        // Terrain UVs map planar X/Z across the terrain; layer UVs repeat _SplatN_ST.xy times.
        float2 terrainUVPerMetre = _TerrainHeightmapRecipSize.zw / _TerrainHeightmapScale.xz;
        float2 offsetTerrainUV = offsetMetres * terrainUVPerMetre;
        OffsetHexTile(tiles[0], offsetTerrainUV * _Splat0_ST.xy);
        OffsetHexTile(tiles[1], offsetTerrainUV * _Splat1_ST.xy);
        OffsetHexTile(tiles[2], offsetTerrainUV * _Splat2_ST.xy);
        OffsetHexTile(tiles[3], offsetTerrainUV * _Splat3_ST.xy);
    }
}
#endif

#ifndef TERRAIN_SPLAT_BASEPASS
// Hex tiles, parallax, layer samples and height-blended splat weights of the visible surface. Shared by the
// lit and depth-normals passes; the albedo samples are needed by both because they sharpen the hex weights.
void PrepareSurfaceLayers(Varyings IN, out half4 hasMask, out HexTile tiles[4], out half4 splatControl,
    out half4 diffAlbedo[4], out half4 masks[4], out half alpha)
{
    hasMask = half4(_LayerHasMask0, _LayerHasMask1, _LayerHasMask2, _LayerHasMask3);
    CreateHexTiles(IN.uvSplat01, IN.uvSplat23, tiles);

    float2 splatUV = (IN.uvMainAndLM.xy * (_Control_TexelSize.zw - 1.0f) + 0.5f) * _Control_TexelSize.xy;
    splatControl = SAMPLE_TEXTURE2D(_Control, sampler_Control, splatUV);
#ifdef PROCEDURAL_TERRAIN_PARALLAX
    ApplyParallaxOffset(IN, splatControl, hasMask, tiles);
#endif

    SampleHexAlbedo(tiles, diffAlbedo);
    ComputeMasks(masks, hasMask, tiles);

    alpha = dot(splatControl, 1.0h);
#ifdef _TERRAIN_BLEND_HEIGHT
    // disable Height Based blend when there are more than 4 layers (multi-pass breaks the normalization)
    if (_NumLayersCount <= 4)
        HeightBasedSplatModify(splatControl, masks);
#endif
}

// Depth-normals pass (SSAO and other screen-space effects). URP's terrain version writes the interpolated
// mesh normal with the plain, untiled layer normals, so the occlusion showed the terrain triangles (changing
// as the mesh level of detail changed) and the texture repeat. This writes the lit pass's surface normal.
void SurfaceDepthNormalsFragment(
    Varyings IN
    , out half4 outNormalWS : SV_Target0
#ifdef _WRITE_RENDERING_LAYERS
    , out uint outRenderingLayers : SV_Target1
#endif
    )
{
    UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(IN);
#ifdef _ALPHATEST_ON
    ClipHoles(IN.uvMainAndLM.xy);
#endif
    half4 hasMask;
    HexTile tiles[4];
    half4 splatControl;
    half4 diffAlbedo[4];
    half4 masks[4];
    half alpha;
    PrepareSurfaceLayers(IN, hasMask, tiles, splatControl, diffAlbedo, masks, alpha);

    half weight;
    half4 mixedDiffuse;
    half4 defaultSmoothness;
    half3 normalTS = half3(0.0h, 0.0h, 1.0h);
    SplatmapMix(tiles, diffAlbedo, splatControl, weight, mixedDiffuse, defaultSmoothness, normalTS);

    outNormalWS = half4(SurfaceNormalWS(IN, normalTS), 0.0);
#ifdef _WRITE_RENDERING_LAYERS
    outRenderingLayers = EncodeMeshRenderingLayer();
#endif
}
#endif

// Used in Standard Terrain shader
#ifdef TERRAIN_GBUFFER
GBufferFragOutput SplatmapFragment(Varyings IN)
#else
void SplatmapFragment(
    Varyings IN
    , out half4 outColor : SV_Target0
#ifdef _WRITE_RENDERING_LAYERS
    , out uint outRenderingLayers : SV_Target1
#endif
    )
#endif
{
    UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(IN);
#ifdef _ALPHATEST_ON
    ClipHoles(IN.uvMainAndLM.xy);
#endif

    half3 normalTS = half3(0.0h, 0.0h, 1.0h);
#ifdef TERRAIN_SPLAT_BASEPASS
    half3 albedo = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, IN.uvMainAndLM.xy).rgb;
    half smoothness = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, IN.uvMainAndLM.xy).a;
    half metallic = SAMPLE_TEXTURE2D(_MetallicTex, sampler_MetallicTex, IN.uvMainAndLM.xy).r;
    half alpha = 1;
    half occlusion = 1;
#else

    half4 hasMask;
    HexTile tiles[4];
    half4 splatControl;
    half4 diffAlbedo[4];
    half4 masks[4];
    half alpha;
    PrepareSurfaceLayers(IN, hasMask, tiles, splatControl, diffAlbedo, masks, alpha);

    half weight;
    half4 mixedDiffuse;
    half4 defaultSmoothness;
    SplatmapMix(tiles, diffAlbedo, splatControl, weight, mixedDiffuse, defaultSmoothness, normalTS);
    half3 albedo = ApplyMacroVariation(mixedDiffuse.rgb, IN.positionWS);

    half4 defaultMetallic = half4(_Metallic0, _Metallic1, _Metallic2, _Metallic3);
    half4 defaultOcclusion = half4(_MaskMapRemapScale0.g, _MaskMapRemapScale1.g, _MaskMapRemapScale2.g, _MaskMapRemapScale3.g) +
                            half4(_MaskMapRemapOffset0.g, _MaskMapRemapOffset1.g, _MaskMapRemapOffset2.g, _MaskMapRemapOffset3.g);

    half4 maskSmoothness = half4(masks[0].a, masks[1].a, masks[2].a, masks[3].a);
    defaultSmoothness = lerp(defaultSmoothness, maskSmoothness, hasMask);
    half smoothness = dot(splatControl, defaultSmoothness);

    half4 maskMetallic = half4(masks[0].r, masks[1].r, masks[2].r, masks[3].r);
    defaultMetallic = lerp(defaultMetallic, maskMetallic, hasMask);
    half metallic = dot(splatControl, defaultMetallic);

    half4 maskOcclusion = half4(masks[0].g, masks[1].g, masks[2].g, masks[3].g);
    defaultOcclusion = lerp(defaultOcclusion, maskOcclusion, hasMask);
    half occlusion = dot(splatControl, defaultOcclusion);
#endif

    InputData inputData;
    InitializeInputData(IN, normalTS, inputData);
    SetupTerrainDebugTextureData(inputData, IN.uvMainAndLM.xy);

#if defined(_DBUFFER)
    half3 specular = half3(0.0h, 0.0h, 0.0h);
    ApplyDecal(IN.clipPos,
        albedo,
        specular,
        inputData.normalWS,
        metallic,
        occlusion,
        smoothness);
#endif

    InitializeBakedGIData(IN, inputData);

#ifdef TERRAIN_GBUFFER

    BRDFData brdfData;
    InitializeBRDFData(albedo, metallic, /* specular */ half3(0.0h, 0.0h, 0.0h), smoothness, alpha, brdfData);

    // Baked lighting.
    half4 color;
    Light mainLight = GetMainLight(inputData.shadowCoord, inputData.positionWS, inputData.shadowMask);
    MixRealtimeAndBakedGI(mainLight, inputData.normalWS, inputData.bakedGI, inputData.shadowMask);
    color.rgb = GlobalIllumination(brdfData, (BRDFData)0, 0, inputData.bakedGI, occlusion, inputData.positionWS,
                                   inputData.normalWS, inputData.viewDirectionWS, inputData.normalizedScreenSpaceUV);
    color.a = alpha;
    SplatmapFinalColor(color, inputData.fogCoord);

    // Dynamic lighting: emulate SplatmapFinalColor() by scaling gbuffer material properties. This will not give the same results
    // as forward renderer because we apply blending pre-lighting instead of post-lighting.
    // Blending of smoothness and normals is also not correct but close enough?
    brdfData.albedo.rgb *= alpha;
    brdfData.diffuse.rgb *= alpha;
    brdfData.specular.rgb *= alpha;
    brdfData.reflectivity *= alpha;
    inputData.normalWS = inputData.normalWS * alpha;
    smoothness *= alpha;

    return PackGBuffersBRDFData(brdfData, inputData, smoothness, color.rgb, occlusion);
#else

    half4 color = UniversalFragmentPBR(inputData, albedo, metallic, /* specular */ half3(0.0h, 0.0h, 0.0h), smoothness, occlusion, /* emission */ half3(0, 0, 0), alpha);

    SplatmapFinalColor(color, inputData.fogCoord);

    outColor = half4(color.rgb, 1.0h);

#ifdef _WRITE_RENDERING_LAYERS
    outRenderingLayers = EncodeMeshRenderingLayer();
#endif
#endif
}

// Shadow pass

// Shadow Casting Light geometric parameters. These variables are used when applying the shadow Normal Bias and are set by UnityEngine.Rendering.Universal.ShadowUtils.SetupShadowCasterConstantBuffer in com.unity.render-pipelines.universal/Runtime/ShadowUtils.cs
// For Directional lights, _LightDirection is used when applying shadow Normal Bias.
// For Spot lights and Point lights, _LightPosition is used to compute the actual light direction because it is different at each shadow caster geometry vertex.
float3 _LightDirection;
float3 _LightPosition;

struct AttributesLean
{
    float4 position     : POSITION;
    float3 normalOS       : NORMAL;
    float2 texcoord     : TEXCOORD0;
    UNITY_VERTEX_INPUT_INSTANCE_ID
};

struct VaryingsLean
{
    float4 clipPos      : SV_POSITION;
    float2 texcoord     : TEXCOORD0;
    UNITY_VERTEX_OUTPUT_STEREO
};

VaryingsLean ShadowPassVertex(AttributesLean v)
{
    VaryingsLean o = (VaryingsLean)0;
    UNITY_SETUP_INSTANCE_ID(v);
    TerrainInstancing(v.position, v.normalOS, v.texcoord);

    float3 positionWS = TransformObjectToWorld(v.position.xyz);
    float3 normalWS = TransformObjectToWorldNormal(v.normalOS);

#if _CASTING_PUNCTUAL_LIGHT_SHADOW
    float3 lightDirectionWS = normalize(_LightPosition - positionWS);
#else
    float3 lightDirectionWS = _LightDirection;
#endif

    float4 clipPos = TransformWorldToHClip(ApplyShadowBias(positionWS, normalWS, lightDirectionWS));

#if UNITY_REVERSED_Z
    clipPos.z = min(clipPos.z, UNITY_NEAR_CLIP_VALUE);
#else
    clipPos.z = max(clipPos.z, UNITY_NEAR_CLIP_VALUE);
#endif

    o.clipPos = clipPos;

    o.texcoord = v.texcoord;

    return o;
}

half4 ShadowPassFragment(VaryingsLean IN) : SV_TARGET
{
#ifdef _ALPHATEST_ON
    ClipHoles(IN.texcoord);
#endif
    return 0;
}

// Depth pass

VaryingsLean DepthOnlyVertex(AttributesLean v)
{
    VaryingsLean o = (VaryingsLean)0;
    UNITY_SETUP_INSTANCE_ID(v);
    UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
    TerrainInstancing(v.position, v.normalOS);
    o.clipPos = TransformObjectToHClip(v.position.xyz);
    o.texcoord = v.texcoord;
    return o;
}

half4 DepthOnlyFragment(VaryingsLean IN) : SV_TARGET
{
#ifdef _ALPHATEST_ON
    ClipHoles(IN.texcoord);
#endif
#ifdef SCENESELECTIONPASS
    // We use depth prepass for scene selection in the editor, this code allow to output the outline correctly
    return half4(_ObjectId, _PassValue, 1.0, 1.0);
#endif
    return IN.clipPos.z;
}

#endif
