using System;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;

namespace OceanViz3
{
    /// <summary>
    /// Terrain Preview's own stage, kept apart from the simulation view: its own orbit camera, its own sun and ambient
    /// light for the Rendered view, and a dark gray backdrop. Nothing here follows the main camera or its depth, so
    /// orbiting and zooming never change the lighting (the simulation view dims its sun and ambient light with the
    /// camera's depth and switches on a camera spotlight in deep water; none of that reaches the preview).
    /// The light matches the procedural location's sun and sky at the water surface.
    /// The camera draws with its own renderer (TerrainPreview-Renderer, the second entry in the pipeline asset's renderer
    /// list): the simulation renderer minus water haze (Turbidity), Bloom and SSAO. It keeps the decal feature with the
    /// simulation renderer's settings on purpose: every renderer in the build has DBuffer decals, so the build strips the
    /// "no decals" versions of the lit shaders, and a camera without decals would fall back to a decal version reading
    /// empty decal buffers, which renders every lit surface black. The preview never switches features on the shared
    /// simulation renderer.
    /// Holding the left mouse button orbits around a fixed terrain centre when the drag starts in the preview view, and
    /// the mouse wheel zooms while the pointer is in that view.
    /// ProceduralTerrainInspectionMode creates the stage on entering Terrain Preview and destroys it on exit.
    /// </summary>
    public sealed class TerrainPreviewStage : MonoBehaviour
    {
        /// <summary>Behind the terrain: the earlier navy backdrop with its colour removed (same lightness).</summary>
        public static readonly Color Backdrop = new Color32(0x19, 0x19, 0x19, 0xFF);

        public const float FieldOfView = 60.0f;
        private const string RendererName = "TerrainPreview-Renderer";
        private const float OrbitSensitivity = 2.0f;
        private const float ZoomSensitivity = 0.12f;
        private const float MinimumPitch = 12.0f;
        private const float MaximumPitch = 85.0f;

        // The procedural location's sun and sky light at the water surface, fixed here for the preview.
        private static readonly Quaternion SunRotation = new Quaternion(-0.027637018f, 0.805759f, -0.575854f, -0.13557601f);
        private static readonly Color SunColor = new Color(0.5803922f, 0.85882354f, 0.7529412f, 1.0f);
        private const float SunIntensity = 6.0f;
        private const float SunColorTemperature = 5000.0f;
        private static readonly Color AmbientSkyColor = new Color(0.574f, 0.684f, 1.028f, 1.0f);
        private static readonly Color AmbientGroundColor = new Color(0.325f, 0.266f, 0.229f, 1.0f);

        private Camera previewCamera;
        private Light sun;
        private Func<Vector2, bool> isPointerInView;
        private bool dragStartedInView;
        private Vector3 orbitTarget;
        private float orbitDistance;
        private float orbitYaw;
        private float orbitPitch;
        private float minimumDistance;
        private float maximumDistance;

        public Camera Camera => previewCamera;
        public Light Sun => sun;

        /// <summary>
        /// Builds the stage in <paramref name="scene"/>, drawing into <paramref name="viewportRect"/> (normalized,
        /// right of the sidebar) and orbiting <paramref name="target"/> from <paramref name="distance"/> metres.
        /// <paramref name="isPointerInView"/> decides when orbit and zoom react (it excludes the sidebar, popups and
        /// the area outside the window).
        /// </summary>
        public static TerrainPreviewStage Create(Scene scene, Rect viewportRect, Vector3 target, float distance,
            float pitchDegrees, float farClip, Func<Vector2, bool> isPointerInView)
        {
            Debug.Assert(scene.IsValid() && scene.isLoaded, "The terrain preview stage needs a loaded scene.");
            Debug.Assert(isPointerInView != null, "The terrain preview stage requires a preview view hit test.");
            Debug.Assert(distance > 0.0f, "The terrain preview orbit needs a positive distance.");

            GameObject root = new GameObject("Terrain Preview Stage");
            SceneManager.MoveGameObjectToScene(root, scene);
            TerrainPreviewStage stage = root.AddComponent<TerrainPreviewStage>();
            stage.isPointerInView = isPointerInView;
            stage.CreateCamera(viewportRect, farClip);
            stage.CreateSun();
            stage.orbitTarget = target;
            stage.orbitDistance = distance;
            stage.minimumDistance = Mathf.Max(1.0f, distance * 0.15f);
            stage.maximumDistance = distance * 2.5f;
            stage.orbitYaw = 0.0f;
            stage.orbitPitch = Mathf.Clamp(pitchDegrees, MinimumPitch, MaximumPitch);
            stage.ApplyOrbitPose();
            return stage;
        }

        /// <summary>
        /// The preview's own ambient light: the procedural location's surface sky above and seabed bounce below.
        /// Apply it with RenderSettings.ambientIntensity at 1, so the location's Intensity Multiplier does not scale it.
        /// </summary>
        public static SphericalHarmonicsL2 AmbientProbe()
        {
            // Unity's L1 y coefficient evaluates to +1 straight up and -1 straight down, so the constant term is the
            // average of sky and ground and the y term half their difference.
            SphericalHarmonicsL2 probe = new SphericalHarmonicsL2();
            Color average = (AmbientSkyColor + AmbientGroundColor) * 0.5f;
            Color halfDifference = (AmbientSkyColor - AmbientGroundColor) * 0.5f;
            for (int channel = 0; channel < 3; channel++)
            {
                probe[channel, 0] = average[channel];
                probe[channel, 1] = halfDifference[channel];
            }
            return probe;
        }

        private void CreateCamera(Rect viewportRect, float farClip)
        {
            GameObject cameraObject = new GameObject("Terrain Preview Camera");
            cameraObject.transform.SetParent(transform, false);
            previewCamera = cameraObject.AddComponent<Camera>();
            previewCamera.rect = viewportRect;
            previewCamera.orthographic = false;
            previewCamera.fieldOfView = FieldOfView;
            previewCamera.clearFlags = CameraClearFlags.SolidColor;
            previewCamera.backgroundColor = Backdrop;
            previewCamera.cullingMask = ~(1 << LayerMask.NameToLayer("UI"));
            previewCamera.nearClipPlane = 0.1f;
            previewCamera.farClipPlane = farClip;
            UniversalAdditionalCameraData cameraData = previewCamera.GetUniversalAdditionalCameraData();
            cameraData.renderPostProcessing = false;
            cameraData.SetRenderer(FindRendererIndex());
        }

        private static int FindRendererIndex()
        {
            UniversalRenderPipelineAsset pipeline = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            Debug.Assert(pipeline != null, "The terrain preview requires the Universal Render Pipeline.");
            ReadOnlySpan<ScriptableRendererData> renderers = pipeline.rendererDataList;
            for (int index = 0; index < renderers.Length; index++)
            {
                if (renderers[index] != null && renderers[index].name == RendererName)
                {
                    return index;
                }
            }
            Debug.Assert(false, "The pipeline asset " + pipeline.name + " has no " + RendererName + " in its renderer list.");
            return pipeline.rendererDataList.Length;
        }

        private void CreateSun()
        {
            GameObject sunObject = new GameObject("Terrain Preview Sun");
            sunObject.transform.SetParent(transform, false);
            sunObject.transform.rotation = SunRotation;
            sun = sunObject.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.color = SunColor;
            sun.intensity = SunIntensity;
            sun.useColorTemperature = true;
            sun.colorTemperature = SunColorTemperature;
            sun.shadows = LightShadows.Soft;
        }

        private void Update()
        {
            bool pointerInView = isPointerInView(Input.mousePosition);
            if (Input.GetMouseButtonDown(0))
            {
                dragStartedInView = pointerInView;
            }
            if (Input.GetMouseButtonUp(0))
            {
                dragStartedInView = false;
            }
            if (dragStartedInView && Input.GetMouseButton(0) && pointerInView)
            {
                orbitYaw += Input.GetAxis("Mouse X") * OrbitSensitivity;
                orbitPitch -= Input.GetAxis("Mouse Y") * OrbitSensitivity;
                orbitPitch = Mathf.Clamp(orbitPitch, MinimumPitch, MaximumPitch);
            }

            float scrollDelta = Input.mouseScrollDelta.y;
            if (pointerInView && !Mathf.Approximately(scrollDelta, 0.0f))
            {
                float zoomScale = Mathf.Exp(-scrollDelta * ZoomSensitivity);
                orbitDistance = Mathf.Clamp(orbitDistance * zoomScale, minimumDistance, maximumDistance);
            }
            ApplyOrbitPose();
        }

        private void ApplyOrbitPose()
        {
            float pitchRadians = orbitPitch * Mathf.Deg2Rad;
            float horizontalDistance = Mathf.Cos(pitchRadians) * orbitDistance;
            float height = Mathf.Sin(pitchRadians) * orbitDistance;
            Quaternion yawRotation = Quaternion.Euler(0.0f, orbitYaw, 0.0f);
            Vector3 horizontalOffset = yawRotation * new Vector3(0.0f, 0.0f, -horizontalDistance);
            Vector3 position = orbitTarget + horizontalOffset + Vector3.up * height;
            previewCamera.transform.SetPositionAndRotation(position,
                Quaternion.LookRotation(orbitTarget - position, Vector3.up));
        }
    }
}
