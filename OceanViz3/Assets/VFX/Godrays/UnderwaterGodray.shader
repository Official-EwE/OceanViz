// Additive light shaft for the underwater god rays particle system.
// Colour comes from the particle colour; the texture's brightness (it is greyscale, without alpha) gives the soft
// shaft shape. It draws after the Turbidity pass (transparent queue), so the water haze never cuts the shafts off at
// the terrain edge; instead each pixel fades out with the same water haze as the rest of the scene, at its own
// distance and split view (Assets/ShadersGeneric/Underwater/UnderwaterShading.hlsl). The haze hides the shaft's light
// rather than adding the water colour, since the background already carries it.
Shader "OceanViz/Underwater Godray"
{
    Properties
    {
        _BaseMap ("Shape (greyscale)", 2D) = "white" {}
        _Intensity ("Intensity", Float) = 1
    }
    SubShader
    {
        Tags { "RenderType" = "Transparent" "Queue" = "Transparent+50" "RenderPipeline" = "UniversalPipeline" "IgnoreProjector" = "True" "PreviewType" = "Plane" }
        Pass
        {
            Name "Forward"
            Tags { "LightMode" = "UniversalForward" }
            Blend SrcAlpha One
            ZWrite Off
            Cull Off

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Assets/ShadersGeneric/Underwater/UnderwaterShading.hlsl"

            TEXTURE2D(_BaseMap);
            SAMPLER(sampler_BaseMap);

            CBUFFER_START(UnityPerMaterial)
                float4 _BaseMap_ST;
                half _Intensity;
            CBUFFER_END

            struct Attributes
            {
                float4 positionOS : POSITION;
                half4 color : COLOR;
                float2 uv : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                half4 color : COLOR;
                float2 uv : TEXCOORD0;
                float eyeDepth : TEXCOORD1;
            };

            Varyings Vert(Attributes input)
            {
                Varyings output;
                VertexPositionInputs positions = GetVertexPositionInputs(input.positionOS.xyz);
                output.positionCS = positions.positionCS;
                output.color = input.color;
                output.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                output.eyeDepth = -positions.positionVS.z;
                return output;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                half shape = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv).r;
                float screenX = input.positionCS.x / _ScaledScreenParams.x;
                float3 hazeColor;
                float hazeAmount;
                OceanVizWaterHaze(screenX, input.eyeDepth, hazeColor, hazeAmount);
                half3 color = input.color.rgb * _Intensity * (1.0 - hazeAmount);
                return half4(color, shape * input.color.a);
            }
            ENDHLSL
        }
    }
}
