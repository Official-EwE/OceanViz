using UnityEngine;

/// <summary>
/// Publishes the global shader values that transparent underwater effects (debris particles, god rays) use to light
/// and haze themselves like the rest of the scene. They draw after the fullscreen Turbidity pass, which can only haze
/// opaque surfaces, so they apply the same water haze themselves (Assets/ShadersGeneric/Underwater/UnderwaterShading.hlsl
/// declares the matching properties and mirrors the Turbidity shader's formula).
/// LocationScript publishes the haze and the daylight every frame; SimulationModeCameraRig publishes the camera lamp.
/// </summary>
public static class UnderwaterShaderGlobals
{
    private const int MaxViews = 4;

    private static readonly int HazeTurbidityId = Shader.PropertyToID("_OceanVizHazeTurbidity");
    private static readonly int HazeViewStartId = Shader.PropertyToID("_OceanVizHazeViewStart");
    private static readonly int HazeViewEndId = Shader.PropertyToID("_OceanVizHazeViewEnd");
    private static readonly int HazeColorMinusOneId = Shader.PropertyToID("_OceanVizHazeColorMinusOne");
    private static readonly int HazeColorZeroId = Shader.PropertyToID("_OceanVizHazeColorZero");
    private static readonly int HazeColorOneId = Shader.PropertyToID("_OceanVizHazeColorOne");
    private static readonly int HazeLightAmountId = Shader.PropertyToID("_OceanVizHazeLightAmount");
    private static readonly int DaylightId = Shader.PropertyToID("_OceanVizDaylight");
    private static readonly int LampPositionRangeId = Shader.PropertyToID("_OceanVizLampPositionRange");
    private static readonly int LampDirectionCosOuterId = Shader.PropertyToID("_OceanVizLampDirectionCosOuter");
    private static readonly int LampColorCosInnerId = Shader.PropertyToID("_OceanVizLampColorCosInner");

    /// <summary>
    /// Copies the haze settings of the location's Turbidity material (per-view turbidity and screen range, water colours,
    /// depth light amount), so transparent effects use exactly the values the fullscreen haze uses this frame.
    /// </summary>
    public static void PublishHaze(Material turbidityMaterial)
    {
        Debug.Assert(turbidityMaterial != null, "Publishing the water haze requires the location's Turbidity material.");
        Vector4 turbidity = Vector4.zero;
        Vector4 viewStart = Vector4.zero;
        Vector4 viewEnd = Vector4.zero;
        for (int view = 0; view < MaxViews; view++)
        {
            turbidity[view] = turbidityMaterial.GetFloat("_Turbidity" + view);
            Vector4 mask = turbidityMaterial.GetVector("_MaskView" + view);
            viewStart[view] = mask.x;
            viewEnd[view] = mask.y;
        }
        Shader.SetGlobalVector(HazeTurbidityId, turbidity);
        Shader.SetGlobalVector(HazeViewStartId, viewStart);
        Shader.SetGlobalVector(HazeViewEndId, viewEnd);
        // SetGlobalColor converts the authored (sRGB) colours to linear, as the material does for its colour properties.
        Shader.SetGlobalColor(HazeColorMinusOneId, turbidityMaterial.GetColor("_ColorAtTurbidityValueMinusOne"));
        Shader.SetGlobalColor(HazeColorZeroId, turbidityMaterial.GetColor("_ColorAtTurbidityValueZero"));
        Shader.SetGlobalColor(HazeColorOneId, turbidityMaterial.GetColor("_ColorAtTurbidityValueOne"));
        Shader.SetGlobalFloat(HazeLightAmountId, turbidityMaterial.GetFloat("_LightAmount"));
    }

    /// <summary>Daylight at the camera depth (sun lights plus ambient), in linear RGB.</summary>
    public static void PublishDaylight(Color linearDaylight)
    {
        Shader.SetGlobalVector(DaylightId, new Vector4(linearDaylight.r, linearDaylight.g, linearDaylight.b, 0.0f));
    }

    /// <summary>The camera lamp, a spotlight. A disabled lamp publishes no light.</summary>
    public static void PublishLamp(Light lamp)
    {
        Debug.Assert(lamp != null && lamp.type == LightType.Spot, "The camera lamp must be a spotlight.");
        Transform lampTransform = lamp.transform;
        Color radiance = Color.black;
        if (lamp.isActiveAndEnabled)
        {
            radiance = LinearRadiance(lamp);
        }
        float cosOuter = Mathf.Cos(0.5f * lamp.spotAngle * Mathf.Deg2Rad);
        float cosInner = Mathf.Cos(0.5f * lamp.innerSpotAngle * Mathf.Deg2Rad);
        Shader.SetGlobalVector(LampPositionRangeId, new Vector4(lampTransform.position.x, lampTransform.position.y, lampTransform.position.z, lamp.range));
        Shader.SetGlobalVector(LampDirectionCosOuterId, new Vector4(lampTransform.forward.x, lampTransform.forward.y, lampTransform.forward.z, cosOuter));
        Shader.SetGlobalVector(LampColorCosInnerId, new Vector4(radiance.r, radiance.g, radiance.b, cosInner));
    }

    /// <summary>A light's colour times intensity in linear RGB, as URP lights it.</summary>
    public static Color LinearRadiance(Light light)
    {
        return LinearColor(light) * light.intensity;
    }

    /// <summary>A light's colour in linear RGB including its colour temperature, without its intensity.</summary>
    public static Color LinearColor(Light light)
    {
        Color color = light.color.linear;
        if (light.useColorTemperature && UnityEngine.Rendering.GraphicsSettings.lightsUseColorTemperature)
        {
            color *= Mathf.CorrelatedColorTemperatureToRGB(light.colorTemperature);
        }
        return color;
    }
}
