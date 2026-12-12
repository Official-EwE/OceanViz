Shader "OceanViz3/Procedural Material Types"
{
    Properties
    {
        _MaterialMap ("Surface Material Coverage", 2D) = "white" {}
        _TerrainMetrics ("Shared Terrain Metrics", 2D) = "black" {}
        _MapParameters ("World Min X/Z, Domain Size, Resolution", Vector) = (-320,-320,640,641)
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Opaque" "Queue"="Geometry" "UniversalMaterialType"="Unlit" }
        Pass
        {
            Name "Material Types"
            Tags { "LightMode"="UniversalForwardOnly" }
            Cull Back
            ZWrite On
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"
            #include "ProceduralPreviewHeightfield.hlsl"
            TEXTURE2D(_MaterialMap);
            SAMPLER(sampler_MaterialMap);
            CBUFFER_START(UnityPerMaterial)
                float4 _MapParameters;
            CBUFFER_END
            struct Attributes
            {
                float4 positionOS : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 worldXZ : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };
            Varyings Vert(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
                float3 world = TransformObjectToWorld(input.positionOS.xyz);
                output.positionCS = TransformWorldToHClip(world);
                output.worldXZ = world.xz;
                return output;
            }
            half4 Frag(Varyings input) : SV_Target
            {
                float2 gridUV = saturate((input.worldXZ - _MapParameters.xy) / _MapParameters.z);
                float2 uv = (gridUV * (_MapParameters.w - 1.0) + 0.5) / _MapParameters.w;
                half4 coverage = SAMPLE_TEXTURE2D(_MaterialMap, sampler_MaterialMap, uv);
                half3 color = coverage.r * half3(0.43,0.48,0.53) + coverage.g * half3(0.89,0.77,0.42);
                color += coverage.b * half3(0.48,0.39,0.31) + coverage.a * half3(0.30,0.20,0.12);
                half diffuse = saturate(dot(PreviewNormalWS(input.worldXZ, _MapParameters), normalize(half3(-0.48,0.78,0.40))));
                color *= 0.42 + 0.75 * diffuse;
                #ifndef UNITY_COLORSPACE_GAMMA
                    color = SRGBToLinear(color);
                #endif
                return half4(color,1.0);
            }
            ENDHLSL
        }
    }
}
