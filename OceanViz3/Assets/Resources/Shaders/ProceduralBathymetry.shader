Shader "OceanViz3/Procedural Bathymetry"
{
    Properties
    {
        _MinimumHeight ("Minimum Height", Float) = 0
        _MaximumHeight ("Maximum Height", Float) = 200
        _TerrainMetrics ("Shared Terrain Metrics", 2D) = "black" {}
        _MapParameters ("World Min X/Z, Domain Size, Resolution", Vector) = (-320,-320,640,641)
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Opaque"
            "Queue" = "Geometry"
            "UniversalMaterialType" = "Unlit"
        }

        Pass
        {
            Name "Bathymetry"
            Tags { "LightMode" = "UniversalForwardOnly" }
            Cull Back
            ZWrite On
            ZTest LEqual

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"
            #include "ProceduralPreviewHeightfield.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float worldHeight : TEXCOORD0;
                float2 worldXZ : TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            CBUFFER_START(UnityPerMaterial)
                float _MinimumHeight;
                float _MaximumHeight;
                float4 _MapParameters;
            CBUFFER_END

            Varyings Vert(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
                float3 positionWS = TransformObjectToWorld(input.positionOS.xyz);
                output.positionCS = TransformWorldToHClip(positionWS);
                output.worldHeight = positionWS.y;
                output.worldXZ = positionWS.xz;
                return output;
            }

            half3 BathymetricColor(float heightProgress)
            {
                const half3 deepBlue = half3(0.0, 0.078431, 1.0);
                const half3 blue = half3(0.0, 0.403922, 1.0);
                const half3 cyan = half3(0.0, 0.894118, 1.0);
                const half3 green = half3(0.0, 0.949020, 0.219608);
                const half3 yellow = half3(1.0, 0.941176, 0.0);
                const half3 orange = half3(1.0, 0.541176, 0.0);
                const half3 red = half3(0.949020, 0.227451, 0.070588);

                float scaled = saturate(heightProgress) * 6.0;
                if (scaled < 1.0)
                {
                    return lerp(deepBlue, blue, scaled);
                }
                if (scaled < 2.0)
                {
                    return lerp(blue, cyan, scaled - 1.0);
                }
                if (scaled < 3.0)
                {
                    return lerp(cyan, green, scaled - 2.0);
                }
                if (scaled < 4.0)
                {
                    return lerp(green, yellow, scaled - 3.0);
                }
                if (scaled < 5.0)
                {
                    return lerp(yellow, orange, scaled - 4.0);
                }
                return lerp(orange, red, scaled - 5.0);
            }

            half4 Frag(Varyings input) : SV_Target
            {
                float heightRange = max(0.0001, _MaximumHeight - _MinimumHeight);
                float heightProgress = (input.worldHeight - _MinimumHeight) / heightRange;
                half3 color = BathymetricColor(heightProgress);
                // A fixed grazing light makes ridges legible without scene lights or cast shadows.
                half3 normalWS = PreviewNormalWS(input.worldXZ, _MapParameters);
                half3 lightDirection = normalize(half3(-0.48, 0.78, 0.40));
                half diffuse = saturate(dot(normalWS, lightDirection));
                color *= 0.42 + 0.75 * diffuse;
                #ifndef UNITY_COLORSPACE_GAMMA
                    color = SRGBToLinear(color);
                #endif
                return half4(color, 1.0);
            }
            ENDHLSL
        }
    }
}
