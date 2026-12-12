using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace OceanViz3
{
    public enum TerrainPreviewDisplayMode
    {
        ColorGradient,
        Rendered,
        MaterialTypes
    }

    /// <summary>
    /// Presents the starter or generated procedural terrain in an orbit view. Color Gradient
    /// shows elevation on a shared fixed metre scale; Material Types shows combined rock/sand/coarse/mud coverage; Rendered shows terrain
    /// and rocks. The preview is a separate stage (TerrainPreviewStage) with its own camera and light: the simulation's
    /// main camera, its spotlight and every scene light are switched off, and the location's depth lighting is paused,
    /// so nothing in the preview follows the simulation camera or its depth. All views hide the water (surface, debris
    /// and caustics decals); the stage camera draws with its own renderer without the water haze, Bloom and SSAO, so the
    /// shared simulation renderer is never changed. All views temporarily request a denser Terrain LOD, and the
    /// original state is restored on exit. The two diagnostic views draw terrain without instancing,
    /// because their preview shaders are plain mesh shaders: instanced terrain patches only get their
    /// height and placement from shaders written for instanced terrain, so they would be drawn broken.
    /// </summary>
    public sealed class ProceduralTerrainInspectionMode
    {
        private const string BathymetryShaderResourcePath = "Shaders/ProceduralBathymetry";
        private const float OverviewFieldOfView = TerrainPreviewStage.FieldOfView;
        private const float OverviewMargin = 0.08f;
        public const float ColorSpanMetres = 200.0f;
        public float ColorBaseElevation { get; private set; }
        private const float PreviewHeightmapPixelError = 1.0f;

        private readonly List<TerrainState> terrainStates = new List<TerrainState>();
        private readonly List<RendererState> rendererStates = new List<RendererState>();
        private readonly List<EffectState> effectStates = new List<EffectState>();
        private readonly List<LightState> lightStates = new List<LightState>();
        private readonly List<VolumeState> volumeStates = new List<VolumeState>();

        private Material bathymetryMaterial;
        private Material materialTypesMaterial;
        private TerrainPreviewStage stage;
        private Camera mainCamera;
        private LocationScript location;
        private bool terrainHidden;
        private bool savedMainCameraEnabled;
        private bool savedFog;
        private Material savedSkybox;
        private Light savedSun;
        private float savedAmbientIntensity;
        private float savedReflectionIntensity;

        public bool IsActive { get; private set; }
        public TerrainPreviewDisplayMode DisplayMode { get; private set; } = TerrainPreviewDisplayMode.ColorGradient;

        /// <summary>Screen area the preview camera draws into, in pixels.</summary>
        public Rect ViewPixelRect
        {
            get
            {
                Debug.Assert(IsActive, "Terrain preview must be active to have a view.");
                return stage.Camera.pixelRect;
            }
        }

        public void Enter(MainScene mainScene, float sidebarWidth, float viewWidth, System.Func<Vector2, bool> isPointerInView)
        {
            Debug.Assert(!IsActive, "Terrain inspection mode cannot be entered twice.");
            Debug.Assert(mainScene != null, "Terrain inspection mode requires MainScene.");
            Debug.Assert(mainScene.currentLocationScript != null && mainScene.currentLocationScript.IsProcedural,
                "Terrain inspection mode requires an active procedural location.");
            Debug.Assert(mainScene.mainCamera != null, "Terrain inspection mode requires the main camera.");

            mainCamera = mainScene.mainCamera.GetComponent<Camera>();
            Debug.Assert(mainCamera != null, "Terrain inspection mode requires a Camera component.");
            location = mainScene.currentLocationScript;

            ProceduralLocationGenerator generator = mainScene.currentLocationScript.GetComponent<ProceduralLocationGenerator>();
            Debug.Assert(generator != null && generator.CurrentContentRoot != null && generator.SubstrateMaps != null,
                "Terrain preview requires the currently displayed terrain and substrate maps.");
            GameObject contentRoot = generator.CurrentContentRoot;
            Terrain[] terrains = contentRoot.GetComponentsInChildren<Terrain>(true);
            Debug.Assert(terrains.Length == 1 ||
                terrains.Length == ProceduralLocationGenerator.TerrainGridSize * ProceduralLocationGenerator.TerrainGridSize,
                "Terrain preview requires the starter tile or complete generated terrain grid.");

            GetTerrainElevationRange(
                terrains,
                out float minimumHeight,
                out float maximumHeight);
            Bounds terrainBounds = GetTerrainBounds(terrains);
            terrainBounds.SetMinMax(
                new Vector3(terrainBounds.min.x, minimumHeight, terrainBounds.min.z),
                new Vector3(terrainBounds.max.x, maximumHeight, terrainBounds.max.z));
            Shader shader = Resources.Load<Shader>(BathymetryShaderResourcePath);
            Debug.Assert(shader != null, "Terrain inspection mode requires the procedural bathymetry shader resource.");
            bathymetryMaterial = new Material(shader);
            bathymetryMaterial.name = "Procedural Bathymetry (Runtime)";
            ColorBaseElevation = minimumHeight;
            bathymetryMaterial.SetFloat("_MinimumHeight", minimumHeight);
            bathymetryMaterial.SetFloat("_MaximumHeight", minimumHeight + ColorSpanMetres);
            ProceduralSubstrateMaps maps = generator.SubstrateMaps;
            ConfigureHeightfieldShading(bathymetryMaterial, maps);
            Shader materialShader = Resources.Load<Shader>("Shaders/ProceduralMaterialTypes");
            Debug.Assert(materialShader != null, "Material preview requires its shader resource.");
            materialTypesMaterial = new Material(materialShader);
            materialTypesMaterial.name = "Procedural Material Types (Runtime)";
            materialTypesMaterial.SetTexture("_MaterialMap", maps.SurfaceCoverage);
            ConfigureHeightfieldShading(materialTypesMaterial, maps);

            SaveAndOverrideTerrains(terrains);
            SaveAndHideRenderers(contentRoot);
            SaveAndDisableEffects(contentRoot);
            SaveAndDisableSceneLights();
            SaveAndDisableVolumes(contentRoot);
            SaveAndOverrideEnvironment();
            CreateStage(mainScene.gameObject.scene, terrainBounds, sidebarWidth, viewWidth, isPointerInView);
            IsActive = true;
            SetDisplayMode(TerrainPreviewDisplayMode.ColorGradient);
        }

        private static void ConfigureHeightfieldShading(Material material, ProceduralSubstrateMaps maps)
        {
            material.SetTexture("_TerrainMetrics", maps.TerrainMetrics);
            material.SetVector("_MapParameters", new Vector4(maps.Data.MinimumWorldCoordinate,
                maps.Data.MinimumWorldCoordinate, maps.Data.DomainSizeMetres, maps.Data.Resolution));
        }

        public void SetDisplayMode(TerrainPreviewDisplayMode mode)
        {
            Debug.Assert(IsActive, "Terrain preview must be active before changing display mode.");
            DisplayMode = mode;
            bool rendered = mode == TerrainPreviewDisplayMode.Rendered;
            foreach (TerrainState state in terrainStates)
            {
                if (state.Terrain == null) continue;
                if (rendered) state.Terrain.materialTemplate = state.Material;
                else if (mode == TerrainPreviewDisplayMode.MaterialTypes) state.Terrain.materialTemplate = materialTypesMaterial;
                else state.Terrain.materialTemplate = bathymetryMaterial;
                state.Terrain.drawInstanced = rendered && state.DrawInstanced;
                state.Terrain.drawTreesAndFoliage = !terrainHidden && rendered && state.DrawTreesAndFoliage;
                if (rendered) state.Terrain.shadowCastingMode = state.ShadowCastingMode;
                else state.Terrain.shadowCastingMode = ShadowCastingMode.Off;
                state.Terrain.enabled = !terrainHidden && state.Enabled;
            }
            foreach (RendererState state in rendererStates)
            {
                if (state.Renderer == null) continue;
                state.Renderer.enabled = !terrainHidden && rendered && state.Enabled && !IsWaterRenderer(state.Renderer);
            }
            // The diagnostic views are unlit, so only Rendered needs the stage's sun (and its shadows).
            stage.Sun.enabled = rendered;
            if (rendered) RenderSettings.sun = stage.Sun;
            else RenderSettings.sun = null;
        }

        /// <summary>
        /// Hides or shows the previewed terrain while keeping the inspection camera, backdrop and UI active.
        /// Used during regeneration so mid-build terrain artifacts never appear in the preview viewport.
        /// </summary>
        public void SetTerrainHidden(bool hidden)
        {
            if (!IsActive || terrainHidden == hidden)
            {
                return;
            }
            terrainHidden = hidden;
            SetDisplayMode(DisplayMode);
        }

        private static bool IsWaterRenderer(Renderer renderer)
        {
            Transform current = renderer.transform;
            while (current != null)
            {
                if (current.name == ProceduralLocationGenerator.WaterRootName) return true;
                current = current.parent;
            }
            return false;
        }

        public void Exit()
        {
            if (!IsActive)
            {
                return;
            }

            Object.Destroy(stage.gameObject);
            stage = null;
            mainCamera.enabled = savedMainCameraEnabled;
            mainCamera = null;
            RestoreEnvironment();
            location.ResumeDepthLighting();
            location = null;
            RestoreVolumes();
            RestoreLights();
            RestoreEffects();
            RestoreRenderers();
            RestoreTerrains();

            if (bathymetryMaterial != null)
            {
                Object.Destroy(bathymetryMaterial);
            }
            bathymetryMaterial = null;
            if (materialTypesMaterial != null) Object.Destroy(materialTypesMaterial);
            materialTypesMaterial = null;
            terrainHidden = false;
            IsActive = false;
        }

        private void SaveAndOverrideTerrains(Terrain[] terrains)
        {
            terrainStates.Clear();
            // Save every tile before changing any: switching instanced drawing off on one generated tile makes
            // Unity report it off for the other tiles too, so saving and overriding in one pass would record
            // the wrong value and leave the terrain without instancing (and parallax) after the preview closes.
            foreach (Terrain terrain in terrains)
            {
                terrainStates.Add(new TerrainState
                {
                    Terrain = terrain,
                    Enabled = terrain.enabled,
                    Material = terrain.materialTemplate,
                    DrawTreesAndFoliage = terrain.drawTreesAndFoliage,
                    ShadowCastingMode = terrain.shadowCastingMode,
                    HeightmapPixelError = terrain.heightmapPixelError,
                    HeightmapMaximumLOD = terrain.heightmapMaximumLOD,
                    IgnoreQualitySettings = terrain.ignoreQualitySettings,
                    DrawInstanced = terrain.drawInstanced
                });
            }
            foreach (Terrain terrain in terrains)
            {
                terrain.materialTemplate = bathymetryMaterial;
                terrain.drawInstanced = false;
                terrain.drawTreesAndFoliage = false;
                terrain.shadowCastingMode = ShadowCastingMode.Off;
                terrain.ignoreQualitySettings = true;
                terrain.heightmapMaximumLOD = 0;
                terrain.heightmapPixelError = PreviewHeightmapPixelError;
            }
        }

        private void SaveAndHideRenderers(GameObject contentRoot)
        {
            rendererStates.Clear();
            Renderer[] renderers = contentRoot.GetComponentsInChildren<Renderer>(true);
            foreach (Renderer renderer in renderers)
            {
                rendererStates.Add(new RendererState { Renderer = renderer, Enabled = renderer.enabled });
                renderer.enabled = false;
            }
        }

        /// <summary>
        /// Stops the location's water effects in every preview mode: the particle effects (water debris), which follow
        /// the main camera that is switched off while the preview is open, and the caustics decal projectors, which the
        /// stage renderer would otherwise draw onto the terrain.
        /// </summary>
        private void SaveAndDisableEffects(GameObject contentRoot)
        {
            effectStates.Clear();
            foreach (UnityEngine.VFX.VisualEffect effect in contentRoot.GetComponentsInChildren<UnityEngine.VFX.VisualEffect>(true))
            {
                SaveAndDisableEffect(effect);
            }
            foreach (DecalProjector projector in contentRoot.GetComponentsInChildren<DecalProjector>(true))
            {
                SaveAndDisableEffect(projector);
            }
        }

        private void SaveAndDisableEffect(Behaviour effect)
        {
            effectStates.Add(new EffectState { Effect = effect, Enabled = effect.enabled });
            effect.enabled = false;
        }

        private void RestoreEffects()
        {
            foreach (EffectState state in effectStates)
            {
                if (state.Effect != null)
                {
                    state.Effect.enabled = state.Enabled;
                }
            }
            effectStates.Clear();
        }

        /// <summary>
        /// Switches off every light in the loaded scenes: the location's depth-dimmed sun and the main camera's
        /// spotlight, which brightens as the camera descends. The stage brings its own light.
        /// </summary>
        private void SaveAndDisableSceneLights()
        {
            lightStates.Clear();
            Light[] lights = Object.FindObjectsByType<Light>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            foreach (Light light in lights)
            {
                lightStates.Add(new LightState { Light = light, Enabled = light.enabled });
                light.enabled = false;
            }
        }

        private void SaveAndDisableVolumes(GameObject contentRoot)
        {
            volumeStates.Clear();
            Volume[] volumes = contentRoot.GetComponentsInChildren<Volume>(true);
            foreach (Volume volume in volumes)
            {
                volumeStates.Add(new VolumeState { Volume = volume, Enabled = volume.enabled });
                volume.enabled = false;
            }
        }

        /// <summary>
        /// Replaces the location's depth-dependent environment with the stage's fixed one: no fog or sky, the
        /// stage's ambient light at an intensity multiplier of 1, and full reflections.
        /// </summary>
        private void SaveAndOverrideEnvironment()
        {
            location.PauseDepthLighting();
            savedFog = RenderSettings.fog;
            savedSkybox = RenderSettings.skybox;
            savedSun = RenderSettings.sun;
            savedAmbientIntensity = RenderSettings.ambientIntensity;
            savedReflectionIntensity = RenderSettings.reflectionIntensity;
            RenderSettings.fog = false;
            RenderSettings.skybox = null;
            RenderSettings.sun = null;
            RenderSettings.ambientIntensity = 1.0f;
            RenderSettings.ambientProbe = TerrainPreviewStage.AmbientProbe();
            RenderSettings.reflectionIntensity = 1.0f;
        }

        /// <summary>
        /// Switches the simulation's main camera off (it stays where it is) and builds the preview's own stage, framing
        /// the whole terrain right of the sidebar.
        /// </summary>
        private void CreateStage(UnityEngine.SceneManagement.Scene scene, Bounds terrainBounds, float sidebarWidth,
            float viewWidth, System.Func<Vector2, bool> isPointerInView)
        {
            savedMainCameraEnabled = mainCamera.enabled;
            mainCamera.enabled = false;

            float sidebarFraction = Mathf.Clamp(sidebarWidth / Mathf.Max(1.0f, viewWidth), 0.0f, 0.45f);
            Rect viewportRect = new Rect(sidebarFraction, 0.0f, 1.0f - sidebarFraction, 1.0f);
            float overviewPitch = Mathf.Atan(0.95f) * Mathf.Rad2Deg;
            float previewAspect = Screen.width * viewportRect.width / Mathf.Max(1.0f, Screen.height);
            float overviewDistance = GetOverviewDistance(terrainBounds, previewAspect, overviewPitch);
            float farClip = Mathf.Max(3000.0f, overviewDistance + terrainBounds.size.magnitude);
            stage = TerrainPreviewStage.Create(scene, viewportRect, terrainBounds.center, overviewDistance,
                overviewPitch, farClip, isPointerInView);
        }

        private static float GetOverviewDistance(Bounds terrainBounds, float aspect, float pitchDegrees)
        {
            float pitchRadians = pitchDegrees * Mathf.Deg2Rad;
            float sine = Mathf.Sin(pitchRadians);
            float cosine = Mathf.Cos(pitchRadians);
            float verticalTangent = Mathf.Tan(OverviewFieldOfView * 0.5f * Mathf.Deg2Rad);
            float horizontalTangent = verticalTangent * aspect;
            float usableHalfView = 1.0f - 2.0f * OverviewMargin;
            Vector3 extents = terrainBounds.extents;
            float[] xCoordinates = { -extents.x, extents.x };
            float[] yCoordinates = { -extents.y, extents.y };
            float[] zCoordinates = { -extents.z, extents.z };
            float distance = 0.0f;

            foreach (float x in xCoordinates)
            {
                foreach (float y in yCoordinates)
                {
                    foreach (float z in zCoordinates)
                    {
                        float depthOffset = y * sine - z * cosine;
                        float verticalOffset = y * cosine + z * sine;
                        distance = Mathf.Max(distance,
                            Mathf.Abs(x) / (horizontalTangent * usableHalfView) + depthOffset);
                        distance = Mathf.Max(distance,
                            Mathf.Abs(verticalOffset) / (verticalTangent * usableHalfView) + depthOffset);
                    }
                }
            }

            return distance;
        }

        /// <summary>Restores the location's environment; call before the location resumes its depth lighting.</summary>
        private void RestoreEnvironment()
        {
            RenderSettings.fog = savedFog;
            RenderSettings.skybox = savedSkybox;
            RenderSettings.sun = savedSun;
            RenderSettings.ambientIntensity = savedAmbientIntensity;
            RenderSettings.reflectionIntensity = savedReflectionIntensity;
        }

        private void RestoreVolumes()
        {
            foreach (VolumeState state in volumeStates)
            {
                if (state.Volume != null)
                {
                    state.Volume.enabled = state.Enabled;
                }
            }
            volumeStates.Clear();
        }

        private void RestoreLights()
        {
            foreach (LightState state in lightStates)
            {
                if (state.Light != null)
                {
                    state.Light.enabled = state.Enabled;
                }
            }
            lightStates.Clear();
        }

        private void RestoreRenderers()
        {
            foreach (RendererState state in rendererStates)
            {
                if (state.Renderer != null)
                {
                    state.Renderer.enabled = state.Enabled;
                }
            }
            rendererStates.Clear();
        }

        private void RestoreTerrains()
        {
            foreach (TerrainState state in terrainStates)
            {
                if (state.Terrain != null)
                {
                    state.Terrain.enabled = state.Enabled;
                    state.Terrain.materialTemplate = state.Material;
                    state.Terrain.drawTreesAndFoliage = state.DrawTreesAndFoliage;
                    state.Terrain.shadowCastingMode = state.ShadowCastingMode;
                    state.Terrain.heightmapPixelError = state.HeightmapPixelError;
                    state.Terrain.heightmapMaximumLOD = state.HeightmapMaximumLOD;
                    state.Terrain.ignoreQualitySettings = state.IgnoreQualitySettings;
                    state.Terrain.drawInstanced = state.DrawInstanced;
                }
            }
            terrainStates.Clear();
        }

        private static Bounds GetTerrainBounds(Terrain[] terrains)
        {
            Debug.Assert(terrains.Length > 0, "Terrain inspection mode requires terrain bounds.");
            Bounds bounds = GetWorldBounds(terrains[0]);
            for (int index = 1; index < terrains.Length; index++)
            {
                bounds.Encapsulate(GetWorldBounds(terrains[index]));
            }
            return bounds;
        }

        private static Bounds GetWorldBounds(Terrain terrain)
        {
            Bounds localBounds = terrain.terrainData.bounds;
            Vector3 worldCenter = terrain.transform.TransformPoint(localBounds.center);
            Vector3 worldSize = Vector3.Scale(localBounds.size, terrain.transform.lossyScale);
            return new Bounds(worldCenter, worldSize);
        }

        private static void GetTerrainElevationRange(
            Terrain[] terrains,
            out float minimumHeight,
            out float maximumHeight)
        {
            minimumHeight = float.PositiveInfinity;
            maximumHeight = float.NegativeInfinity;

            foreach (Terrain terrain in terrains)
            {
                TerrainData terrainData = terrain.terrainData;
                int resolution = terrainData.heightmapResolution;
                float[,] heights = terrainData.GetHeights(0, 0, resolution, resolution);
                float worldBaseHeight = terrain.transform.position.y;
                float worldHeightScale = terrainData.size.y * terrain.transform.lossyScale.y;

                for (int z = 0; z < resolution; z++)
                {
                    for (int x = 0; x < resolution; x++)
                    {
                        float worldHeight = worldBaseHeight + heights[z, x] * worldHeightScale;
                        minimumHeight = Mathf.Min(minimumHeight, worldHeight);
                        maximumHeight = Mathf.Max(maximumHeight, worldHeight);
                    }
                }
            }

            Debug.Assert(ProceduralSubstrateData.IsFinite(minimumHeight) &&
                ProceduralSubstrateData.IsFinite(maximumHeight) && maximumHeight >= minimumHeight,
                "Terrain inspection requires finite terrain bounds; a flat surface is valid.");
        }

        private struct TerrainState
        {
            public Terrain Terrain;
            public bool Enabled;
            public Material Material;
            public bool DrawTreesAndFoliage;
            public ShadowCastingMode ShadowCastingMode;
            public float HeightmapPixelError;
            public int HeightmapMaximumLOD;
            public bool IgnoreQualitySettings;
            public bool DrawInstanced;
        }

        private struct RendererState
        {
            public Renderer Renderer;
            public bool Enabled;
        }

        private struct EffectState
        {
            public Behaviour Effect;
            public bool Enabled;
        }

        private struct LightState
        {
            public Light Light;
            public bool Enabled;
        }

        private struct VolumeState
        {
            public Volume Volume;
            public bool Enabled;
        }

    }
}
