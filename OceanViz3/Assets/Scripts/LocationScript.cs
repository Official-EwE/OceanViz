using System;
using System.Collections.Generic;
using OceanViz3;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using UnityEngine.Serialization;
using UnityEngine.UIElements;

/// <summary>
/// A location's entry from StreamingAssets/Locations/{name}/location_properties.json.
/// </summary>
[Serializable]
public struct LocationPreset
{
    public string name;
}

/// <summary>
/// Optional authored mask limiting where static species may spawn on a location's terrain. Its green channel
/// is the allowed weight; all masks of a location are combined by maximum. The name only labels the mask.
/// Species placement rules (depth, slope, seabed material) decide what grows inside the allowed area.
/// </summary>
[Serializable]
public struct TerrainPlacementMask
{
    public string name;
    public Texture2D splatmap;
}

/// <summary>
/// Manages location-specific settings and behaviors including terrain, turbidity effects, and habitat management.
/// This script handles the initialization and updates of post-processing effects for water turbidity visualization,
/// including depth-aware bloom weighting controls. The location also owns how fast daylight fades in its water: the
/// water colour, Unity's fog colour and the sun lights (DepthAttenuatedLight) all dim by the same Beer-Lambert
/// transmittance as the camera goes deeper, so the water never stays bright around a dark seabed.
/// Terrain Preview pauses this depth lighting (PauseDepthLighting) while it lights the terrain with its own stage.
/// The fullscreen materials are cloned from the configured renderer
/// data features so each loaded location can safely override effect parameters at runtime.
/// </summary>
public class LocationScript : MonoBehaviour
{
	private const float BloomStrengthMultiplier = 1.25f;
    public const float MinWaterCurrentStrength = 0.0f;
    public const float MaxWaterCurrentStrength = 2.0f;
    /// <summary>Starting strength for locations that don't set their own: 60% of the original calibration.</summary>
    public const float DefaultWaterCurrentStrength = 0.6f;
    /// <summary>
    /// The typical peak current, in m/s, that strength 1 (the calibrated full strength) stands for. Procedural locations
    /// set their strength from their current speed with it; authored locations keep their artistic value.
    /// </summary>
    public const float FullStrengthCurrentSpeed = 0.75f;

    /// <summary>Water current strength for a typical peak current speed in m/s, clamped to the strength range.</summary>
    public static float StrengthFromCurrentSpeed(float speedMetresPerSecond)
    {
        Debug.Assert(speedMetresPerSecond >= 0.0f && !float.IsNaN(speedMetresPerSecond), "A current speed must be zero or positive.");
        return Mathf.Clamp(speedMetresPerSecond / FullStrengthCurrentSpeed, MinWaterCurrentStrength, MaxWaterCurrentStrength);
    }

    /// <summary>
    /// Indicates whether the LocationScript has completed initialization and is ready for use
    /// </summary>
    public static bool IsReady { get; private set; }

    /// <summary>
    /// Readiness for this exact location instance. MainScene uses this during transitions so an
    /// older loaded location cannot satisfy the next location's readiness wait.
    /// </summary>
    public bool InstanceIsReady { get; private set; }

    public bool IsProcedural { get; private set; }
    private ProceduralBoidHabitats proceduralBoidHabitats;
    public string RuntimeLocationId { get; private set; }

    public Terrain terrain;
    /// <summary>Procedural locations only: the detailed terrain tiles static species grow on, see GetStaticPlacementTerrains.</summary>
    private Terrain[,] proceduralStaticPlacementTerrains;
    [HideInInspector] public LocationPreset locationPreset;
    private LocationPreset currentLocationPreset;
    public GameObject dollyCart;
    [FormerlySerializedAs("habitatPresets")]
    public List<TerrainPlacementMask> placementMasks = new List<TerrainPlacementMask>();
    
    private int viewsCount = 1;
    /// <summary>
    /// Turbidity each view starts with when the application launches.
    /// </summary>
    public const float DefaultTurbidity = 0.25f;
    /// <summary>
    /// Current Universal Render Pipeline (URP) asset configuration used by the location.
    /// </summary>
    public UniversalRenderPipelineAsset _pipelineAssetCurrent;
    /// <summary>
    /// Renderer data asset that owns the fullscreen renderer features used by this location.
    /// </summary>
    public ScriptableRendererData pipelineRendererData;
    private bool materialsInitialized = false;
    private MainScene mainScene;
    // The location's authored fog colour (the water colour near the surface), captured once before Update darkens it.
    private Color surfaceFogColor;
    // The location's authored ambient and reflection light (daylight from the sky), captured with the fog colour.
    // Update fades them with depth like the sun lights; reflection probes keep their authored intensity here.
    private UnityEngine.Rendering.SphericalHarmonicsL2 surfaceAmbientProbe;
    private float surfaceReflectionIntensity;
    private readonly List<ReflectionProbe> reflectionProbes = new List<ReflectionProbe>();
    private readonly List<float> surfaceReflectionProbeIntensities = new List<float>();
    /// <summary>
    /// Diffuse attenuation coefficient of very clear ocean water for blue-green light, per metre: light halves about
    /// every 35 m. Typical clear open sea is about 0.04 and coastal or murky water 0.1 to 0.3, but with no exposure
    /// adaptation those values turn the whole view black from about 60 m.
    /// </summary>
    public const float ClearOceanLightAttenuationPerMetre = 0.02f;
    [Tooltip("How fast daylight fades with depth in this location's water, per metre (Beer-Lambert). 0.02 is very clear ocean water (light halves about every 35 m); 0.04 is typical clear sea, 0.1 to 0.3 coastal or murky water.")]
    [Min(0.0f)] public float lightAttenuationPerMetre = ClearOceanLightAttenuationPerMetre;

    /// <summary>
    /// Fraction of the surface daylight that reaches the given world height in this location's water (sea level is
    /// y = 0), following the Beer-Lambert law: exp(-K * depth).
    /// </summary>
    public float LightTransmittance(float worldY)
    {
        float depth = Mathf.Max(0.0f, -worldY);
        return Mathf.Exp(-lightAttenuationPerMetre * depth);
    }

    // The location's sun lights, for the daylight published to transparent effects (debris particles).
    private readonly List<DepthAttenuatedLight> daylights = new List<DepthAttenuatedLight>();
    private bool depthLightingPaused;
    private static readonly Vector3[] AmbientSampleDirections = { Vector3.up, Vector3.down };
    private readonly Color[] ambientSamples = new Color[2];

    public void RegisterDaylight(DepthAttenuatedLight daylight)
    {
        Debug.Assert(daylight != null && !daylights.Contains(daylight), "A daylight registers with its location once.");
        daylights.Add(daylight);
    }

    public void UnregisterDaylight(DepthAttenuatedLight daylight)
    {
        bool removed = daylights.Remove(daylight);
        Debug.Assert(removed, "Only a registered daylight can unregister.");
    }

    /// <summary>
    /// Daylight at a world height in linear RGB: the registered sun lights plus the location's authored ambient light
    /// (average of up and down), all faded by the light transmittance. Small particles scatter it in all directions.
    /// </summary>
    private Color DaylightAt(float worldY)
    {
        Color surfaceDaylight = Color.black;
        foreach (DepthAttenuatedLight daylight in daylights)
        {
            surfaceDaylight += daylight.SurfaceRadiance;
        }
        surfaceAmbientProbe.Evaluate(AmbientSampleDirections, ambientSamples);
        surfaceDaylight += (ambientSamples[0] + ambientSamples[1]) * 0.5f;
        return surfaceDaylight * LightTransmittance(worldY);
    }
    
    // GUI
    public VisualElement turbidityRow;
    public List<Slider> turbiditySliders = new List<Slider>();
    
    // Post effect materials
    private Material turbidityMaterial;
    /// <summary>
    /// Original turbidity material. Used in editor to reset the material to starting state 
    /// </summary>
    private Material originalTurbidityMaterial;
    private Material bloomMaterial;
    /// <summary>
    /// Original bloom material. Used in editor to reset the material to starting state
    /// </summary>
    private Material originalBloomMaterial;
    private FullScreenPassRendererFeature turbidityFeature;
    private FullScreenPassRendererFeature bloomFeature;

#if UNITY_EDITOR
    [Header("Editor Debug")]
    [SerializeField]
    private Material debugTurbidityMaterial;
    [SerializeField]
    private Material debugBloomMaterial;

    public Material DebugTurbidityMaterial
    {
        get { return debugTurbidityMaterial; }
    }

    public Material DebugBloomMaterial
    {
        get { return debugBloomMaterial; }
    }
#endif
    
    // Turbidity colors applied to the turbidity post effect material on load
    public Color colorAtTurbidityValueOne = new Color32(0x30, 0x5C, 0x54, 0xFF);     // #305C54 for value +1
    public Color colorAtTurbidityValueZero = new Color32(0x26, 0x74, 0x7F, 0xFF);    // #26747F for value 0
    public Color colorAtTurbidityValueMinusOne = new Color32(0x57, 0x48, 0x26, 0xFF); // #574826 for value -1

    [Header("Bloom Settings (Turbidity)")]
    public float bloomCutoffAtTurbidityValueOne = 0.0f;
    public float bloomCutoffAtTurbidityValueZero = 0.0f;
    public float bloomCutoffAtTurbidityValueMinusOne = 0.0f;
    public float bloomWeightAtTurbidityValueOne = 1.0f;
    public float bloomWeightAtTurbidityValueZero = 0.0f;
    public float bloomWeightAtTurbidityValueMinusOne = 1.0f;
    public float bloomOffsetAtTurbidityValueOne = 20.0f;
    public float bloomOffsetAtTurbidityValueZero = 0.2f;
    public float bloomOffsetAtTurbidityValueMinusOne = 20.0f;
    [Range(1, 16)] public int bloomSampleCount = 4;
    
    [Header("Bloom Settings (Depth Weight)")]
    [Range(0.0f, 1.0f)] public float depthBloomEnabled = 1.0f;
    [Range(0.0f, 1.0f)] public float depthBloomNear = 0.0f;
    [Range(0.0f, 1.0f)] public float depthBloomFar = 1.0f;
    public float depthBloomWeightNear = 0.0f;
    public float depthBloomWeightFar = 30.0f;
    [Min(0.01f)] public float depthBloomExponent = 1.0f;

    [Header("Water Current")]
    public bool waterCurrentEnabled = true;
    /// <summary>
    /// This location's starting water current strength. It scales fish drift and plant sway together:
    /// 1 is the full calibrated strength set by the two strength multipliers below. Users can change it
    /// in Simulation Mode (Water Current slider), scene setups save it, and loading the location resets it.
    /// </summary>
    [Range(MinWaterCurrentStrength, MaxWaterCurrentStrength)] public float waterCurrentStrength = DefaultWaterCurrentStrength;
    [Min(2)] public int waterCurrentNoiseTextureSize = 512;
    [Min(0.0001f)] public float waterCurrentNoiseTextureFeatureScale = 50.0f;
    [Min(0.0001f)] public float waterCurrentNoiseScale = 400.0f;
    [Min(0.0f)] public float waterCurrentNoiseSpeed = 0.02f;
    /// <summary>Fish drift at Water Current Strength 1, relative to each species' own swim speed.</summary>
    [FormerlySerializedAs("waterCurrentStrengthMultiplier")]
    [Min(0.0f)] public float waterCurrentBoidStrengthMultiplier = 5.0f;
    /// <summary>Plant sway at Water Current Strength 1.</summary>
    [Min(0.0f)] public float waterCurrentStaticShaderStrengthMultiplier = 4.0f;
    [Min(0.0f)] public float waterCurrentStaticLongPlantDamping = 0.02f;
    [Min(0.0001f)] public float waterCurrentSecondaryNoiseScale = 1.0f;
    [Min(0.0f)] public float waterCurrentSecondaryNoiseSpeed = 0.24f;
    [Min(0.0f)] public float waterCurrentSecondaryNoiseStrength = 0.34f;
    public float waterCurrentSecondaryNoiseSeed = 17.0f;
    [Min(0.0f)] public float waterCurrentMaxAffectedBoidSize = 1.0f;
    public Vector2 waterCurrentHorizontalDirection = new Vector2(1.0f, -2.17f);

    private bool bloomSettingsInitialized = false;
    private float lastBloomCutoffAtTurbidityValueOne;
    private float lastBloomCutoffAtTurbidityValueZero;
    private float lastBloomCutoffAtTurbidityValueMinusOne;
    private float lastBloomWeightAtTurbidityValueOne;
    private float lastBloomWeightAtTurbidityValueZero;
    private float lastBloomWeightAtTurbidityValueMinusOne;
    private float lastBloomOffsetAtTurbidityValueOne;
    private float lastBloomOffsetAtTurbidityValueZero;
    private float lastBloomOffsetAtTurbidityValueMinusOne;
    private int lastBloomSampleCount;
    private float lastDepthBloomEnabled;
    private float lastDepthBloomNear;
    private float lastDepthBloomFar;
    private float lastDepthBloomWeightNear;
    private float lastDepthBloomWeightFar;
    private float lastDepthBloomExponent;
    private bool waterCurrentSettingsInitialized = false;
    private bool lastWaterCurrentEnabled;
    private float lastWaterCurrentStrength;
    private int lastWaterCurrentNoiseTextureSize;
    private float lastWaterCurrentNoiseTextureFeatureScale;
    private float lastWaterCurrentNoiseScale;
    private float lastWaterCurrentNoiseSpeed;
    private float lastWaterCurrentBoidStrengthMultiplier;
    private float lastWaterCurrentStaticShaderStrengthMultiplier;
    private float lastWaterCurrentStaticLongPlantDamping;
    private float lastWaterCurrentSecondaryNoiseScale;
    private float lastWaterCurrentSecondaryNoiseSpeed;
    private float lastWaterCurrentSecondaryNoiseStrength;
    private float lastWaterCurrentSecondaryNoiseSeed;
    private float lastWaterCurrentMaxAffectedBoidSize;
    private Vector2 lastWaterCurrentHorizontalDirection;
    
    // Removed camera-driven turbidity color logic
    
    /// <summary>
    /// Initializes the location, sets up terrain settings, and prepares post-processing materials.
    /// Notifies MainScene when initialization is complete.
    /// </summary>
    void Start()
    {
        IsReady = false;
        InstanceIsReady = false;
        Debug.Assert(terrain != null, "LocationScript requires a Terrain reference");
        Debug.Assert(_pipelineAssetCurrent != null, "LocationScript requires a URP asset reference");
        Debug.Assert(pipelineRendererData != null, "LocationScript requires a ScriptableRendererData reference");
        
        SceneManager.SetActiveScene(gameObject.scene);
        CaptureSurfaceLighting();

        //// Terrain
        // Set terrain detail scattering mode
        terrain.terrainData.SetDetailScatterMode(DetailScatterMode.CoverageMode);
        
        InitializeRendererFeatureMaterials();
        ApplyWaterCurrentSettingsIfChanged();

#if UNITY_EDITOR
        debugTurbidityMaterial = turbidityMaterial;
        debugBloomMaterial = bloomMaterial;
#endif
        
        // After all is loaded, notify the MainScene script. It will run Setup()
        GameObject mainSceneScript = GameObject.Find("MainSceneScript");
        if (mainSceneScript != null)
        {
            Debug.Log("MainSceneScript found by LocationScript");
            
            // Send the loaded location Scene to the MainScene script
            mainSceneScript.GetComponent<MainScene>().OnLocationLoaded(this);
        }
        else
        {
            Debug.LogError("MainSceneScript not found by LocationScript");
        }
    }

    private void InitializeRendererFeatureMaterials()
    {
        turbidityFeature = GetFullScreenPassRendererFeature("Turbidity");
        bloomFeature = GetFullScreenPassRendererFeature("Bloom");

        Debug.Assert(turbidityFeature != null, "LocationScript could not find the Turbidity renderer feature");
        Debug.Assert(bloomFeature != null, "LocationScript could not find the Bloom renderer feature");
        Debug.Assert(turbidityFeature.passMaterial != null, "Turbidity renderer feature is missing its material");
        Debug.Assert(bloomFeature.passMaterial != null, "Bloom renderer feature is missing its material");

        originalTurbidityMaterial = turbidityFeature.passMaterial;
        originalBloomMaterial = bloomFeature.passMaterial;

        turbidityMaterial = new Material(originalTurbidityMaterial);
        bloomMaterial = new Material(originalBloomMaterial);

        turbidityFeature.passMaterial = turbidityMaterial;
        bloomFeature.passMaterial = bloomMaterial;
        materialsInitialized = true;
    }

    private FullScreenPassRendererFeature GetFullScreenPassRendererFeature(string featureName)
    {
        Debug.Assert(pipelineRendererData != null, "LocationScript requires a renderer data asset before loading features");

        foreach (ScriptableRendererFeature rendererFeature in pipelineRendererData.rendererFeatures)
        {
            if (rendererFeature == null)
            {
                continue;
            }

            if (rendererFeature.name != featureName)
            {
                continue;
            }

            FullScreenPassRendererFeature fullScreenPassRendererFeature = rendererFeature as FullScreenPassRendererFeature;
            Debug.Assert(fullScreenPassRendererFeature != null, "Renderer feature " + featureName + " must be a FullScreenPassRendererFeature");
            return fullScreenPassRendererFeature;
        }

        Debug.Assert(false, "LocationScript could not find renderer feature " + featureName);
        return null;
    }
    
    /// <summary>
    /// Sets up the location with specified parameters and initializes turbidity controls
    /// </summary>
    public void Setup(VisualElement turbidityRow, LocationPreset locationPreset, List<float> turbidityPerView, int viewsCount, MainScene mainScene)
    {
        IsReady = false;
        InstanceIsReady = false;
        this.locationPreset = locationPreset;
        this.currentLocationPreset = locationPreset;
        this.viewsCount = viewsCount;
        this.mainScene = mainScene;
        
        // GUI
        this.turbidityRow = turbidityRow;
        
        // Turbidity Sliders
        for (int i = 0; i < 4; i++)
        {
            Slider slider = turbidityRow.Q<Slider>("TurbiditySlider" + i);
            if (slider != null)
            {
                slider.RegisterValueChangedCallback((evt) => mainScene.simulationModeManager.OnTurbiditySliderValueChanged(evt));
                turbiditySliders.Add(slider);
            }
            
            // If it's not the first slider, hide it
            if (i >= viewsCount)
            {
                if (slider != null) slider.style.display = DisplayStyle.None;
            }
            
            // Keep the turbidity the user already chose for this view
            Debug.Assert(turbidityPerView != null && i < turbidityPerView.Count, "LocationScript.Setup requires a turbidity value for every view.");
            SetTurbidityForView(i, turbidityPerView[i]);
        }
        
        ShowWaterCurrentStrengthInGui();

        if (materialsInitialized)
        {
            ApplyWaterCurrentSettingsIfChanged();
            ApplyTurbidityColorsIfAvailable();
            UpdateTurbidity();
            IsReady = true;
            InstanceIsReady = true;
            Debug.Log("LocationScript is now ready");
        }
    }

    /// <summary>
    /// Assigns runtime-generated location references before Unity invokes Start.
    /// </summary>
    public void ConfigureProceduralLocation(
        Terrain generatedTerrain,
        Terrain[,] staticPlacementTerrains,
        UniversalRenderPipelineAsset pipelineAsset,
        ScriptableRendererData rendererData,
        TurbidityPalette palette,
        string runtimeLocationId)
    {
        Debug.Assert(generatedTerrain != null, "A generated Terrain is required.");
        Debug.Assert(pipelineAsset != null, "A procedural location URP asset is required.");
        Debug.Assert(rendererData != null, "Procedural location renderer data is required.");
        Debug.Assert(palette != null, "A procedural location turbidity palette is required.");
        Debug.Assert(!string.IsNullOrEmpty(runtimeLocationId), "A procedural location runtime identity is required.");

        terrain = generatedTerrain;
        SetProceduralStaticPlacementTerrains(staticPlacementTerrains);
        _pipelineAssetCurrent = pipelineAsset;
        pipelineRendererData = rendererData;
        colorAtTurbidityValueMinusOne = palette.colorAtMinusOne;
        colorAtTurbidityValueZero = palette.colorAtZero;
        colorAtTurbidityValueOne = palette.colorAtOne;
        IsProcedural = true;
        RuntimeLocationId = runtimeLocationId;
        placementMasks.Clear();
    }

    /// <summary>Assigns the generated fish habitats, which explain habitats this location cannot offer.</summary>
    public void SetProceduralBoidHabitats(ProceduralBoidHabitats boidHabitats)
    {
        Debug.Assert(IsProcedural, "Only a procedural location has generated fish habitats.");
        Debug.Assert(boidHabitats != null, "Generated fish habitats are required.");
        proceduralBoidHabitats = boidHabitats;
    }

    /// <summary>Replaces the runtime terrain and palette after a procedural regeneration.</summary>
    public void ReplaceProceduralTerrain(
        Terrain generatedTerrain,
        Terrain[,] staticPlacementTerrains,
        TurbidityPalette palette,
        string runtimeLocationId)
    {
        Debug.Assert(IsProcedural, "Only a procedural location can replace its terrain.");
        Debug.Assert(generatedTerrain != null && palette != null, "Replacement terrain and palette are required.");
        Debug.Assert(!string.IsNullOrEmpty(runtimeLocationId), "A new runtime location identity is required.");
        terrain = generatedTerrain;
        SetProceduralStaticPlacementTerrains(staticPlacementTerrains);
        terrain.terrainData.SetDetailScatterMode(DetailScatterMode.CoverageMode);
        colorAtTurbidityValueMinusOne = palette.colorAtMinusOne;
        colorAtTurbidityValueZero = palette.colorAtZero;
        colorAtTurbidityValueOne = palette.colorAtOne;
        RuntimeLocationId = runtimeLocationId;
        ApplyTurbidityColorsIfAvailable();
        UpdateTurbidity();
    }

    // Removed Update() turbidity color adjustments

    void Update()
    {
        if (turbidityMaterial == null)
        {
            return;
        }
        if (mainScene == null || mainScene.mainCamera == null)
        {
            return;
        }

        if (!depthLightingPaused)
        {
            ApplyDepthLighting();
        }

        if (HaveBloomSettingsChanged())
        {
            UpdateTurbidity();
        }

        ApplyWaterCurrentSettingsIfChanged();
    }

    /// <summary>
    /// Stops the per-frame depth lighting (water colour, fog colour, ambient and reflected light, the daylight and haze
    /// published to transparent effects) so Terrain Preview can set its own ambient light. Resume reapplies it at once.
    /// </summary>
    public void PauseDepthLighting()
    {
        Debug.Assert(!depthLightingPaused, "Depth lighting is already paused.");
        depthLightingPaused = true;
    }

    public void ResumeDepthLighting()
    {
        Debug.Assert(depthLightingPaused, "Depth lighting is not paused.");
        depthLightingPaused = false;
        if (turbidityMaterial != null && mainScene != null && mainScene.mainCamera != null)
        {
            ApplyDepthLighting();
        }
    }

    private void ApplyDepthLighting()
    {
        // The water colour is daylight scattered by the water, so it darkens with depth exactly like the sun lights.
        // Unity's fog is the same water colour on distant geometry and on transparent effects, so it darkens by the
        // same amount; otherwise deep scenes show far terrain as a bright outline that the bloom turns into a band.
        float lightAmount = LightTransmittance(mainScene.mainCamera.transform.position.y);
        turbidityMaterial.SetFloat("_LightAmount", lightAmount);
        Color dimmedFogColor = surfaceFogColor * lightAmount;
        dimmedFogColor.a = surfaceFogColor.a;
        RenderSettings.fogColor = dimmedFogColor;
        // The sky's ambient and reflected light fade the same way, so every location darkens alike with depth however
        // it splits its daylight between sun lights (DepthAttenuatedLight) and ambient light (Pelagic has no sun).
        RenderSettings.ambientProbe = surfaceAmbientProbe * (lightAmount / AmbientProbeReadScale());
        RenderSettings.reflectionIntensity = surfaceReflectionIntensity * lightAmount;
        for (int i = 0; i < reflectionProbes.Count; i++)
        {
            reflectionProbes[i].intensity = surfaceReflectionProbeIntensities[i] * lightAmount;
        }

        // Transparent effects drawn after the Turbidity pass light and haze themselves with these values.
        UnderwaterShaderGlobals.PublishHaze(turbidityMaterial);
        UnderwaterShaderGlobals.PublishDaylight(DaylightAt(mainScene.mainCamera.transform.position.y));
    }

    /// <summary>
    /// Stores the location's authored surface lighting (fog colour, ambient light, sky and probe reflections), which
    /// Update fades with depth. Call once the location's scene is the active scene, which owns these render settings.
    /// </summary>
    private void CaptureSurfaceLighting()
    {
        Debug.Assert(SceneManager.GetActiveScene() == gameObject.scene, "Surface lighting is read from the location's own (active) scene.");
        surfaceFogColor = RenderSettings.fogColor;
        surfaceAmbientProbe = RenderSettings.ambientProbe;
        surfaceReflectionIntensity = RenderSettings.reflectionIntensity;
        reflectionProbes.Clear();
        surfaceReflectionProbeIntensities.Clear();
        foreach (GameObject root in gameObject.scene.GetRootGameObjects())
        {
            foreach (ReflectionProbe probe in root.GetComponentsInChildren<ReflectionProbe>(true))
            {
                reflectionProbes.Add(probe);
                surfaceReflectionProbeIntensities.Add(probe.intensity);
            }
        }
    }

    /// <summary>
    /// Factor Unity applies to RenderSettings.ambientProbe when it is read back: the scene's Intensity Multiplier,
    /// converted to linear space. A probe that is set is stored as is, so a value read from it must be divided by this
    /// factor before it is set again, or the ambient light darkens.
    /// </summary>
    private static float AmbientProbeReadScale()
    {
        Debug.Assert(QualitySettings.activeColorSpace == ColorSpace.Linear, "The ambient probe read scale assumes the project's linear colour space.");
        float scale = Mathf.GammaToLinearSpace(RenderSettings.ambientIntensity);
        Debug.Assert(scale > 0.0f, "The location's ambient Intensity Multiplier must be above 0.");
        return scale;
    }

    private bool HaveWaterCurrentSettingsChanged()
    {
        if (waterCurrentSettingsInitialized == false)
        {
            return true;
        }

        if (waterCurrentEnabled != lastWaterCurrentEnabled)
        {
            return true;
        }

        if (!Mathf.Approximately(waterCurrentStrength, lastWaterCurrentStrength))
        {
            return true;
        }

        if (waterCurrentNoiseTextureSize != lastWaterCurrentNoiseTextureSize)
        {
            return true;
        }

        if (!Mathf.Approximately(waterCurrentNoiseTextureFeatureScale, lastWaterCurrentNoiseTextureFeatureScale))
        {
            return true;
        }

        if (!Mathf.Approximately(waterCurrentNoiseScale, lastWaterCurrentNoiseScale))
        {
            return true;
        }

        if (!Mathf.Approximately(waterCurrentNoiseSpeed, lastWaterCurrentNoiseSpeed))
        {
            return true;
        }

        if (!Mathf.Approximately(waterCurrentBoidStrengthMultiplier, lastWaterCurrentBoidStrengthMultiplier))
        {
            return true;
        }

        if (!Mathf.Approximately(waterCurrentStaticShaderStrengthMultiplier, lastWaterCurrentStaticShaderStrengthMultiplier))
        {
            return true;
        }

        if (!Mathf.Approximately(waterCurrentStaticLongPlantDamping, lastWaterCurrentStaticLongPlantDamping))
        {
            return true;
        }

        if (!Mathf.Approximately(waterCurrentSecondaryNoiseScale, lastWaterCurrentSecondaryNoiseScale))
        {
            return true;
        }

        if (!Mathf.Approximately(waterCurrentSecondaryNoiseSpeed, lastWaterCurrentSecondaryNoiseSpeed))
        {
            return true;
        }

        if (!Mathf.Approximately(waterCurrentSecondaryNoiseStrength, lastWaterCurrentSecondaryNoiseStrength))
        {
            return true;
        }

        if (!Mathf.Approximately(waterCurrentSecondaryNoiseSeed, lastWaterCurrentSecondaryNoiseSeed))
        {
            return true;
        }

        if (!Mathf.Approximately(waterCurrentMaxAffectedBoidSize, lastWaterCurrentMaxAffectedBoidSize))
        {
            return true;
        }

        if ((waterCurrentHorizontalDirection - lastWaterCurrentHorizontalDirection).sqrMagnitude > 0.000001f)
        {
            return true;
        }

        return false;
    }

    private void ApplyWaterCurrentSettingsIfChanged()
    {
        if (HaveWaterCurrentSettingsChanged() == false)
        {
            return;
        }

        Debug.Assert(waterCurrentStrength >= MinWaterCurrentStrength && waterCurrentStrength <= MaxWaterCurrentStrength, "LocationScript water current strength must be within its slider range");
        Debug.Assert(waterCurrentNoiseTextureSize > 1, "LocationScript water current noise texture size must be greater than 1");
        Debug.Assert(waterCurrentNoiseTextureFeatureScale > 0.0f, "LocationScript water current texture feature scale must be positive");
        Debug.Assert(waterCurrentNoiseScale > 0.0f, "LocationScript water current noise scale must be positive");
        Debug.Assert(waterCurrentNoiseSpeed >= 0.0f, "LocationScript water current noise speed cannot be negative");
        Debug.Assert(waterCurrentBoidStrengthMultiplier >= 0.0f, "LocationScript water current boid strength cannot be negative");
        Debug.Assert(waterCurrentStaticShaderStrengthMultiplier >= 0.0f, "LocationScript water current static shader strength cannot be negative");
        Debug.Assert(waterCurrentStaticLongPlantDamping >= 0.0f, "LocationScript water current static long plant damping cannot be negative");
        Debug.Assert(waterCurrentSecondaryNoiseScale > 0.0f, "LocationScript water current secondary noise scale must be positive");
        Debug.Assert(waterCurrentSecondaryNoiseSpeed >= 0.0f, "LocationScript water current secondary noise speed cannot be negative");
        Debug.Assert(waterCurrentSecondaryNoiseStrength >= 0.0f, "LocationScript water current secondary noise strength cannot be negative");
        Debug.Assert(waterCurrentMaxAffectedBoidSize >= 0.0f, "LocationScript water current max affected boid size cannot be negative");
        Debug.Assert(waterCurrentHorizontalDirection.sqrMagnitude > 0.000001f, "LocationScript water current direction cannot be zero");

        NoiseTextureManager noiseTextureManager = NoiseTextureManager.Instance;
        Debug.Assert(noiseTextureManager != null, "LocationScript requires a NoiseTextureManager instance for water current settings");
        noiseTextureManager.ApplyLocationWaterCurrentSettings(
            waterCurrentEnabled,
            waterCurrentNoiseTextureSize,
            waterCurrentNoiseTextureFeatureScale,
            waterCurrentNoiseScale,
            waterCurrentNoiseSpeed,
            waterCurrentBoidStrengthMultiplier * waterCurrentStrength,
            waterCurrentStaticShaderStrengthMultiplier * waterCurrentStrength,
            waterCurrentStaticLongPlantDamping,
            waterCurrentSecondaryNoiseScale,
            waterCurrentSecondaryNoiseSpeed,
            waterCurrentSecondaryNoiseStrength,
            waterCurrentSecondaryNoiseSeed,
            waterCurrentMaxAffectedBoidSize,
            waterCurrentHorizontalDirection);

        CacheWaterCurrentSettings();
    }

    /// <summary>
    /// Changes this location's water current strength (fish drift and plant sway) and updates the
    /// Simulation Mode slider. The location's authored value returns when the location is loaded again.
    /// </summary>
    public void SetWaterCurrentStrength(float strength)
    {
        Debug.Assert(strength >= MinWaterCurrentStrength && strength <= MaxWaterCurrentStrength,
            "Water current strength must be between " + MinWaterCurrentStrength + " and " + MaxWaterCurrentStrength);
        waterCurrentStrength = strength;
        ApplyWaterCurrentSettingsIfChanged();
        ShowWaterCurrentStrengthInGui();
    }

    /// <summary>
    /// Points the water current along a compass bearing (0 = north/+Z, 90 = east/+X). Procedural locations
    /// use their generated current's direction, so plant sway and fish drift follow the seabed patterns.
    /// </summary>
    public void SetWaterCurrentBearing(float bearingDegrees)
    {
        float radians = bearingDegrees * Mathf.Deg2Rad;
        waterCurrentHorizontalDirection = new Vector2(Mathf.Sin(radians), Mathf.Cos(radians));
        ApplyWaterCurrentSettingsIfChanged();
    }

    private void ShowWaterCurrentStrengthInGui()
    {
        Debug.Assert(mainScene != null && mainScene.simulationModeManager != null,
            "LocationScript requires Setup before showing its water current strength");
        mainScene.simulationModeManager.ShowWaterCurrentStrength(waterCurrentStrength);
    }

    private void CacheWaterCurrentSettings()
    {
        waterCurrentSettingsInitialized = true;
        lastWaterCurrentEnabled = waterCurrentEnabled;
        lastWaterCurrentStrength = waterCurrentStrength;
        lastWaterCurrentNoiseTextureSize = waterCurrentNoiseTextureSize;
        lastWaterCurrentNoiseTextureFeatureScale = waterCurrentNoiseTextureFeatureScale;
        lastWaterCurrentNoiseScale = waterCurrentNoiseScale;
        lastWaterCurrentNoiseSpeed = waterCurrentNoiseSpeed;
        lastWaterCurrentBoidStrengthMultiplier = waterCurrentBoidStrengthMultiplier;
        lastWaterCurrentStaticShaderStrengthMultiplier = waterCurrentStaticShaderStrengthMultiplier;
        lastWaterCurrentStaticLongPlantDamping = waterCurrentStaticLongPlantDamping;
        lastWaterCurrentSecondaryNoiseScale = waterCurrentSecondaryNoiseScale;
        lastWaterCurrentSecondaryNoiseSpeed = waterCurrentSecondaryNoiseSpeed;
        lastWaterCurrentSecondaryNoiseStrength = waterCurrentSecondaryNoiseStrength;
        lastWaterCurrentSecondaryNoiseSeed = waterCurrentSecondaryNoiseSeed;
        lastWaterCurrentMaxAffectedBoidSize = waterCurrentMaxAffectedBoidSize;
        lastWaterCurrentHorizontalDirection = waterCurrentHorizontalDirection;
    }

    private static void SetMaterialColorIfExists(Material targetMaterial, string propertyName, Color color)
    {
        if (targetMaterial.HasProperty(propertyName))
        {
            targetMaterial.SetColor(propertyName, color);
        }
    }
    
    // Applies the public colors to the turbidity material if the shader defines the properties
    private void ApplyTurbidityColorsIfAvailable()
    {
        if (turbidityMaterial == null)
        {
            return;
        }
        
        // Support both underscored and non-underscored property naming
        SetMaterialColorIfExists(turbidityMaterial, "ColorAtTurbidityValueOne", colorAtTurbidityValueOne);
        SetMaterialColorIfExists(turbidityMaterial, "_ColorAtTurbidityValueOne", colorAtTurbidityValueOne);
        
        SetMaterialColorIfExists(turbidityMaterial, "ColorAtTurbidityValueZero", colorAtTurbidityValueZero);
        SetMaterialColorIfExists(turbidityMaterial, "_ColorAtTurbidityValueZero", colorAtTurbidityValueZero);
        
        SetMaterialColorIfExists(turbidityMaterial, "ColorAtTurbidityValueMinusOne", colorAtTurbidityValueMinusOne);
        SetMaterialColorIfExists(turbidityMaterial, "_ColorAtTurbidityValueMinusOne", colorAtTurbidityValueMinusOne);
    }

    private bool HaveBloomSettingsChanged()
    {
        if (!bloomSettingsInitialized)
        {
            return true;
        }

        if (!Mathf.Approximately(bloomCutoffAtTurbidityValueOne, lastBloomCutoffAtTurbidityValueOne))
        {
            return true;
        }
        if (!Mathf.Approximately(bloomCutoffAtTurbidityValueZero, lastBloomCutoffAtTurbidityValueZero))
        {
            return true;
        }
        if (!Mathf.Approximately(bloomCutoffAtTurbidityValueMinusOne, lastBloomCutoffAtTurbidityValueMinusOne))
        {
            return true;
        }
        if (!Mathf.Approximately(bloomWeightAtTurbidityValueOne, lastBloomWeightAtTurbidityValueOne))
        {
            return true;
        }
        if (!Mathf.Approximately(bloomWeightAtTurbidityValueZero, lastBloomWeightAtTurbidityValueZero))
        {
            return true;
        }
        if (!Mathf.Approximately(bloomWeightAtTurbidityValueMinusOne, lastBloomWeightAtTurbidityValueMinusOne))
        {
            return true;
        }
        if (!Mathf.Approximately(bloomOffsetAtTurbidityValueOne, lastBloomOffsetAtTurbidityValueOne))
        {
            return true;
        }
        if (!Mathf.Approximately(bloomOffsetAtTurbidityValueZero, lastBloomOffsetAtTurbidityValueZero))
        {
            return true;
        }
        if (!Mathf.Approximately(bloomOffsetAtTurbidityValueMinusOne, lastBloomOffsetAtTurbidityValueMinusOne))
        {
            return true;
        }
        if (bloomSampleCount != lastBloomSampleCount)
        {
            return true;
        }
        if (!Mathf.Approximately(depthBloomEnabled, lastDepthBloomEnabled))
        {
            return true;
        }
        if (!Mathf.Approximately(depthBloomNear, lastDepthBloomNear))
        {
            return true;
        }
        if (!Mathf.Approximately(depthBloomFar, lastDepthBloomFar))
        {
            return true;
        }
        if (!Mathf.Approximately(depthBloomWeightNear, lastDepthBloomWeightNear))
        {
            return true;
        }
        if (!Mathf.Approximately(depthBloomWeightFar, lastDepthBloomWeightFar))
        {
            return true;
        }
        if (!Mathf.Approximately(depthBloomExponent, lastDepthBloomExponent))
        {
            return true;
        }

        return false;
    }

    private void MarkBloomSettingsApplied()
    {
        bloomSettingsInitialized = true;
        lastBloomCutoffAtTurbidityValueOne = bloomCutoffAtTurbidityValueOne;
        lastBloomCutoffAtTurbidityValueZero = bloomCutoffAtTurbidityValueZero;
        lastBloomCutoffAtTurbidityValueMinusOne = bloomCutoffAtTurbidityValueMinusOne;
        lastBloomWeightAtTurbidityValueOne = bloomWeightAtTurbidityValueOne;
        lastBloomWeightAtTurbidityValueZero = bloomWeightAtTurbidityValueZero;
        lastBloomWeightAtTurbidityValueMinusOne = bloomWeightAtTurbidityValueMinusOne;
        lastBloomOffsetAtTurbidityValueOne = bloomOffsetAtTurbidityValueOne;
        lastBloomOffsetAtTurbidityValueZero = bloomOffsetAtTurbidityValueZero;
        lastBloomOffsetAtTurbidityValueMinusOne = bloomOffsetAtTurbidityValueMinusOne;
        lastBloomSampleCount = bloomSampleCount;
        lastDepthBloomEnabled = depthBloomEnabled;
        lastDepthBloomNear = depthBloomNear;
        lastDepthBloomFar = depthBloomFar;
        lastDepthBloomWeightNear = depthBloomWeightNear;
        lastDepthBloomWeightFar = depthBloomWeightFar;
        lastDepthBloomExponent = depthBloomExponent;
    }

    private static float LerpByTurbidity(float turbidity, float valueAtMinusOne, float valueAtZero, float valueAtOne)
    {
        if (turbidity >= 0f)
        {
            return Mathf.Lerp(valueAtZero, valueAtOne, turbidity);
        }

        return Mathf.Lerp(valueAtZero, valueAtMinusOne, -turbidity);
    }
    
    /// <summary>
    /// Editor only. Resets the turbidity and bloom materials to their original state when the script is destroyed (when exiting play mode)
    /// </summary>
    private void OnDestroy()
    {
        InstanceIsReady = false;
        IsReady = false;
        RestoreOriginalFeatureMaterials();

        if (turbidityMaterial != null && turbidityMaterial != originalTurbidityMaterial)
        {
            Destroy(turbidityMaterial);
        }

        if (bloomMaterial != null && bloomMaterial != originalBloomMaterial)
        {
            Destroy(bloomMaterial);
        }
    }    
    
    /// <summary>
    /// Editor only. Resets the turbidity and bloom materials to their original state when the script is disabled
    /// </summary>
    private void OnDisable()
    {
        RestoreOriginalFeatureMaterials();
    }

    private void RestoreOriginalFeatureMaterials()
    {
        if (turbidityFeature != null && originalTurbidityMaterial != null)
        {
            turbidityFeature.passMaterial = originalTurbidityMaterial;
        }

        if (bloomFeature != null && originalBloomMaterial != null)
        {
            bloomFeature.passMaterial = originalBloomMaterial;
        }
    }
    
    /// <summary>
    /// Updates the number of active views and adjusts UI elements accordingly
    /// </summary>
    public void UpdateViewsCount(int incViewsCount)
    {
        viewsCount = incViewsCount;
        
        // Change the sliders visibility according to the amount of views
        for (int i = 0; i < 4; i++)
        {
            if (i < incViewsCount)
            {
                if (i < turbiditySliders.Count) turbiditySliders[i].style.display = DisplayStyle.Flex;
            }
            else
            {
                if (i < turbiditySliders.Count) turbiditySliders[i].style.display = DisplayStyle.None;
            }
        }
        
        UpdateTurbidity();
    }
    


    /// <summary>
    /// Sets the turbidity value for a specific view
    /// </summary>
    /// <param name="viewIndex">Index of the view (0-3)</param>
    /// <param name="turbidityValue">Turbidity value between 0 and 1</param>
    public void SetTurbidityForView(int viewIndex, float turbidityValue)
    {
        // Clamp value between -1 and 1
        turbidityValue = Mathf.Clamp(turbidityValue, -1f, 1f);
        
        // Update the turbidity value in the SimulationModeManager
        if (mainScene == null)
        {
            mainScene = UnityEngine.Object.FindFirstObjectByType<MainScene>();
        }

        if (mainScene != null && mainScene.simulationModeManager != null)
        {
            mainScene.simulationModeManager.turbidityPerView[viewIndex] = turbidityValue;
        }
        
        // Update the GUI slider if it exists
        if (viewIndex < turbiditySliders.Count)
        {
            turbiditySliders[viewIndex].SetValueWithoutNotify(turbidityValue);
        }
        
        UpdateTurbidity();
    }
    
    /// <summary>
    /// Updates turbidity effects and per-view bloom settings for all active views
    /// </summary>
    public void UpdateTurbidity()
    {
        if (turbidityMaterial == null)
        {
            Debug.LogError("turbidityMaterial is null");
            return;
        }
        
        if (bloomMaterial == null)
        {
            Debug.LogError("bloomMaterial is null");
            return;
        }
        
        if (mainScene == null)
        {
            mainScene = UnityEngine.Object.FindFirstObjectByType<MainScene>();
        }

        if (mainScene == null || mainScene.simulationModeManager == null)
        {
            Debug.LogError("SimulationModeManager not found");
            return;
        }

        Debug.Assert(bloomMaterial.HasProperty("_DepthBloomEnabled"), "Bloom material is missing _DepthBloomEnabled");
        Debug.Assert(bloomMaterial.HasProperty("_DepthBloomNear"), "Bloom material is missing _DepthBloomNear");
        Debug.Assert(bloomMaterial.HasProperty("_DepthBloomFar"), "Bloom material is missing _DepthBloomFar");
        Debug.Assert(bloomMaterial.HasProperty("_DepthBloomWeightNear"), "Bloom material is missing _DepthBloomWeightNear");
        Debug.Assert(bloomMaterial.HasProperty("_DepthBloomWeightFar"), "Bloom material is missing _DepthBloomWeightFar");
        Debug.Assert(bloomMaterial.HasProperty("_DepthBloomExponent"), "Bloom material is missing _DepthBloomExponent");
        Debug.Assert(bloomMaterial.HasProperty("_BloomSampleCount"), "Bloom material is missing _BloomSampleCount");
		Debug.Assert(bloomMaterial.HasProperty("_BloomQuality"), "Bloom material is missing _BloomQuality");
        float clampedDepthBloomNear = Mathf.Clamp01(depthBloomNear);
        float clampedDepthBloomFar = Mathf.Clamp01(depthBloomFar);
        int clampedBloomSampleCount = Mathf.Clamp(bloomSampleCount, 1, 16);
        Debug.Assert(clampedDepthBloomFar >= clampedDepthBloomNear, "Depth bloom far must be greater than or equal to depth bloom near");
        Debug.Assert(clampedBloomSampleCount == bloomSampleCount, "Bloom sample count must be between 1 and 16");
        if (clampedDepthBloomFar < clampedDepthBloomNear)
        {
            clampedDepthBloomFar = clampedDepthBloomNear;
        }
        bloomMaterial.SetFloat("_DepthBloomEnabled", Mathf.Clamp01(depthBloomEnabled));
        bloomMaterial.SetFloat("_DepthBloomNear", clampedDepthBloomNear);
        bloomMaterial.SetFloat("_DepthBloomFar", clampedDepthBloomFar);
        bloomMaterial.SetFloat("_DepthBloomWeightNear", depthBloomWeightNear);
        bloomMaterial.SetFloat("_DepthBloomWeightFar", depthBloomWeightFar);
        bloomMaterial.SetFloat("_DepthBloomExponent", Mathf.Max(0.01f, depthBloomExponent));
        bloomMaterial.SetInt("_BloomSampleCount", clampedBloomSampleCount);
		bloomMaterial.SetInt("_BloomQuality", (int)mainScene.SelectedBloomQuality);

        // Set the turbidity and color values for each view
        for (int i = 0; i < viewsCount; i++)
        {
            float turbidityValue = mainScene.simulationModeManager.turbidityPerView[i];
            float bloomCutoff = LerpByTurbidity(
                turbidityValue,
                bloomCutoffAtTurbidityValueMinusOne,
                bloomCutoffAtTurbidityValueZero,
                bloomCutoffAtTurbidityValueOne);
            float bloomOffset = LerpByTurbidity(
                turbidityValue,
                bloomOffsetAtTurbidityValueMinusOne,
                bloomOffsetAtTurbidityValueZero,
                bloomOffsetAtTurbidityValueOne);
            turbidityMaterial.SetFloat("_Turbidity" + i, turbidityValue);

            float bloomWeight = LerpByTurbidity(
                turbidityValue,
                bloomWeightAtTurbidityValueMinusOne,
                bloomWeightAtTurbidityValueZero,
                bloomWeightAtTurbidityValueOne);
			bloomWeight *= BloomStrengthMultiplier;

            string bloomCutoffPropertyName = "_BloomCutoffView" + i;
            string bloomOffsetPropertyName = "_BloomOffsetView" + i;
            string bloomWeightPropertyName = "_BloomWeightView" + i;

            Debug.Assert(bloomMaterial.HasProperty(bloomCutoffPropertyName), "Bloom material is missing " + bloomCutoffPropertyName);
            Debug.Assert(bloomMaterial.HasProperty(bloomOffsetPropertyName), "Bloom material is missing " + bloomOffsetPropertyName);
            Debug.Assert(bloomMaterial.HasProperty(bloomWeightPropertyName), "Bloom material is missing " + bloomWeightPropertyName);

            bloomMaterial.SetFloat(bloomCutoffPropertyName, bloomCutoff);
            bloomMaterial.SetFloat(bloomOffsetPropertyName, bloomOffset);
            bloomMaterial.SetFloat(bloomWeightPropertyName, bloomWeight);
        }

        // Set the mask for each view
        switch (viewsCount)
        {
            case 1:
                turbidityMaterial.SetVector("_MaskView0", new Vector2(0.0f, 1.0f));
                turbidityMaterial.SetVector("_MaskView1", new Vector2(0.0f, 0.0f));
                turbidityMaterial.SetVector("_MaskView2", new Vector2(0.0f, 0.0f));
                turbidityMaterial.SetVector("_MaskView3", new Vector2(0.0f, 0.0f));
                bloomMaterial.SetVector("_MaskView0", new Vector2(0.0f, 1.0f));
                bloomMaterial.SetVector("_MaskView1", new Vector2(0.0f, 0.0f));
                bloomMaterial.SetVector("_MaskView2", new Vector2(0.0f, 0.0f));
                bloomMaterial.SetVector("_MaskView3", new Vector2(0.0f, 0.0f));
                break;
            case 2:
                turbidityMaterial.SetVector("_MaskView0", new Vector2(0.0f, 0.5f));
                turbidityMaterial.SetVector("_MaskView1", new Vector2(0.5f, 1.0f));
                turbidityMaterial.SetVector("_MaskView2", new Vector2(0.0f, 0.0f));
                turbidityMaterial.SetVector("_MaskView3", new Vector2(0.0f, 0.0f));
                bloomMaterial.SetVector("_MaskView0", new Vector2(0.0f, 0.5f));
                bloomMaterial.SetVector("_MaskView1", new Vector2(0.5f, 1.0f));
                bloomMaterial.SetVector("_MaskView2", new Vector2(0.0f, 0.0f));
                bloomMaterial.SetVector("_MaskView3", new Vector2(0.0f, 0.0f));
                break;
            case 3:
                turbidityMaterial.SetVector("_MaskView0", new Vector2(0.0f, 0.3333f));
                turbidityMaterial.SetVector("_MaskView1", new Vector2(0.3333f, 0.6666f));
                turbidityMaterial.SetVector("_MaskView2", new Vector2(0.6666f, 1.0f));
                turbidityMaterial.SetVector("_MaskView3", new Vector2(0.0f, 0.0f));
                bloomMaterial.SetVector("_MaskView0", new Vector2(0.0f, 0.3333f));
                bloomMaterial.SetVector("_MaskView1", new Vector2(0.3333f, 0.6666f));
                bloomMaterial.SetVector("_MaskView2", new Vector2(0.6666f, 1.0f));
                bloomMaterial.SetVector("_MaskView3", new Vector2(0.0f, 0.0f));
                break;
            case 4:
                turbidityMaterial.SetVector("_MaskView0", new Vector2(0.0f, 0.25f));
                turbidityMaterial.SetVector("_MaskView1", new Vector2(0.25f, 0.5f));
                turbidityMaterial.SetVector("_MaskView2", new Vector2(0.5f, 0.75f));
                turbidityMaterial.SetVector("_MaskView3", new Vector2(0.75f, 1.0f));
                bloomMaterial.SetVector("_MaskView0", new Vector2(0.0f, 0.25f));
                bloomMaterial.SetVector("_MaskView1", new Vector2(0.25f, 0.5f));
                bloomMaterial.SetVector("_MaskView2", new Vector2(0.5f, 0.75f));
                bloomMaterial.SetVector("_MaskView3", new Vector2(0.75f, 1.0f));
                break;
        }

        MarkBloomSettingsApplied();
        PublishVisibilityDistanceToEcs();
    }

    private void PublishVisibilityDistanceToEcs()
    {
        World world = World.DefaultGameObjectInjectionWorld;
        if (world == null || !world.IsCreated || mainScene == null || mainScene.simulationModeManager == null)
        {
            return;
        }

        int activeViews = Mathf.Clamp(viewsCount, 1, mainScene.simulationModeManager.turbidityPerView.Count);
        float clearestTurbidity = float.PositiveInfinity;
        for (int i = 0; i < activeViews; i++)
        {
            float absTurbidity = Mathf.Abs(mainScene.simulationModeManager.turbidityPerView[i]);
            if (absTurbidity < clearestTurbidity)
            {
                clearestTurbidity = absTurbidity;
            }
        }
        if (float.IsPositiveInfinity(clearestTurbidity))
        {
            clearestTurbidity = DefaultTurbidity;
        }

        float visibilityDistance = MainScene.CalculateTurbidityVisibilityDistance(clearestTurbidity);
        EntityManager entityManager = world.EntityManager;
        using EntityQuery sceneDataQuery = entityManager.CreateEntityQuery(typeof(SceneData));
        if (sceneDataQuery.CalculateEntityCount() == 1)
        {
            Entity sceneDataEntity = sceneDataQuery.GetSingletonEntity();
            SceneData sceneData = entityManager.GetComponentData<SceneData>(sceneDataEntity);
            sceneData.VisibilityMaxDistance = visibilityDistance;
            entityManager.SetComponentData(sceneDataEntity, sceneData);
        }
    }
    
    /// <summary>
    /// Retrieves boid bounds GameObjects associated with a specific habitat name
    /// </summary>
    public List<GameObject> GetBoidBoundsByBiomeName(string requestedBiomeName)
    {
        Debug.Log("Getting boidBounds for habitat name: " + requestedBiomeName);
        
        Dictionary<string, List<GameObject>> biomeNameToBoidBoundsList = new Dictionary<string, List<GameObject>>();
        
        // If the biomeName is empty, set it to "Default"
        if (requestedBiomeName == null || requestedBiomeName == "")
        {
            requestedBiomeName = "Default";
        }
        
        // Find all boidBounds in the scene and separate them by habitat name
        GameObject[] boidBoundsArray = GameObject.FindGameObjectsWithTag("BoidBounds");
        foreach (GameObject boidBounds in boidBoundsArray)
        {
            string biomeName = boidBounds.GetComponent<BoidBounds>().HabitatName;
            
            // If there is no habitat name, set it to "Default"
            if (biomeName == null || biomeName == "")
            {
                biomeName = "Default";
            }
            
            // If the habitat name is not in the dictionary, add it
            if (!biomeNameToBoidBoundsList.ContainsKey(biomeName))
            {
                biomeNameToBoidBoundsList[biomeName] = new List<GameObject>();
            }
            
            // Add the boidBounds to the list of boidBounds for the habitat
            biomeNameToBoidBoundsList[biomeName].Add(boidBounds);
        }
        
        // If the habitat name is in the dictionary, return the list of boidBounds
        if (biomeNameToBoidBoundsList.ContainsKey(requestedBiomeName))
        {
            Debug.Log("Found boidBounds amount: " + biomeNameToBoidBoundsList[requestedBiomeName].Count);
            
            return biomeNameToBoidBoundsList[requestedBiomeName];
        }
        
        // Else, throw error
        Debug.LogError("Biome not found: " + requestedBiomeName);
        return null;
    }

    /// <summary>
    /// Returns the habitat names provided by active boid boundaries in this location.
    /// Bounds with no authored habitat name provide the Default habitat.
    /// </summary>
    public HashSet<string> GetAvailableBoidHabitatNames()
    {
        HashSet<string> availableHabitats = new HashSet<string>();

        GameObject[] boidBoundsObjects = GameObject.FindGameObjectsWithTag("BoidBounds");
        foreach (GameObject boidBoundsObject in boidBoundsObjects)
        {
            BoidBounds boidBounds = boidBoundsObject.GetComponent<BoidBounds>();
            Debug.Assert(boidBounds != null, "Every GameObject tagged BoidBounds requires a BoidBounds component.");
            if (boidBounds == null)
            {
                continue;
            }

            string habitatName = boidBounds.HabitatName;
            if (string.IsNullOrEmpty(habitatName))
            {
                habitatName = "Default";
            }
            availableHabitats.Add(habitatName);
        }

        return availableHabitats;
    }

    /// <summary>
    /// Explains why this location has no boid bounds for a habitat, for greyed-out species in the UI.
    /// </summary>
    public string GetBoidHabitatUnavailableReason(string habitatName)
    {
        if (string.IsNullOrEmpty(habitatName))
        {
            habitatName = "Default";
        }
        if (proceduralBoidHabitats != null)
        {
            string reason = proceduralBoidHabitats.GetUnavailableReason(habitatName);
            if (reason != null)
            {
                return reason;
            }
        }
        return "no " + habitatName + " habitat here";
    }

    /// <summary>
    /// Returns the names of loaded mesh habitats in this location, such as WaterSurface.
    /// Terrain placement does not use names; species placement rules evaluate the seabed instead.
    /// </summary>
    public HashSet<string> GetAvailableMeshHabitatNames()
    {
        HashSet<string> availableHabitats = new HashSet<string>();

        World world = World.DefaultGameObjectInjectionWorld;
        if (world == null || !world.IsCreated)
        {
            return availableHabitats;
        }

        EntityQuery meshHabitatQuery = world.EntityManager.CreateEntityQuery(
            ComponentType.ReadOnly<MeshHabitatComponent>(),
            ComponentType.ReadOnly<MeshHabitatProcessedTag>(),
            ComponentType.ReadOnly<MeshHabitatBlobRef>());
        NativeArray<MeshHabitatComponent> meshHabitats = meshHabitatQuery.ToComponentDataArray<MeshHabitatComponent>(Allocator.Temp);
        foreach (MeshHabitatComponent meshHabitat in meshHabitats)
        {
            string habitatName = meshHabitat.HabitatName.ToString();
            if (!string.IsNullOrEmpty(habitatName))
            {
                availableHabitats.Add(habitatName);
            }
        }
        meshHabitats.Dispose();
        meshHabitatQuery.Dispose();

        return availableHabitats;
    }

    /// <summary>
    /// Returns the terrain component associated with this location
    /// </summary>
    public Terrain GetTerrain()
    {
        return terrain;
    }

    /// <summary>
    /// Terrain tiles static seabed species grow on, as a square grid indexed [x, z] with the main terrain at its centre.
    /// Handmade locations use their main terrain only. Procedural locations add the ring of detailed tiles around the
    /// playable tile, so plants continue past its edge instead of ending in a straight line.
    /// </summary>
    public Terrain[,] GetStaticPlacementTerrains()
    {
        Debug.Assert(terrain != null, "Static placement requires the location's main terrain.");
        if (proceduralStaticPlacementTerrains != null)
        {
            return proceduralStaticPlacementTerrains;
        }
        return new Terrain[,] { { terrain } };
    }

    private void SetProceduralStaticPlacementTerrains(Terrain[,] staticPlacementTerrains)
    {
        Debug.Assert(staticPlacementTerrains != null, "A procedural location requires its static placement terrains.");
        int tilesPerSide = staticPlacementTerrains.GetLength(0);
        Debug.Assert(tilesPerSide % 2 == 1 && staticPlacementTerrains.GetLength(1) == tilesPerSide &&
                     staticPlacementTerrains[tilesPerSide / 2, tilesPerSide / 2] == terrain,
            "Static placement terrains must be a square, odd-sized grid centred on the main terrain.");
        proceduralStaticPlacementTerrains = staticPlacementTerrains;
    }
}
