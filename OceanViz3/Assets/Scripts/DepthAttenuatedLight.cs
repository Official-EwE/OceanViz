using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// Dims a location's sunlight as the camera goes deeper, the way daylight fades underwater.
/// The Light's authored intensity is the intensity at the water surface (y = 0). Below it the intensity is multiplied
/// by the location's light transmittance (LocationScript.LightTransmittance, the Beer-Lambert law), the same factor
/// that darkens the water colour, so the sun and the water always fade together.
/// Put it on every directional light of a location (the sun and its seabed-reflection fill light); the light must be
/// in the same scene as the location's LocationScript.
/// Only the intensity is changed, so other systems can still enable or disable the light.
/// Each light registers with its location, which adds it to the daylight that lights the debris particles.
/// </summary>
[RequireComponent(typeof(Light))]
public class DepthAttenuatedLight : MonoBehaviour
{
    private Light controlledLight;
    private float surfaceIntensity;
    private Transform mainCamera;
    private LocationScript location;

    private void Awake()
    {
        controlledLight = GetComponent<Light>();
        surfaceIntensity = controlledLight.intensity;
    }

    private void Start()
    {
        // Found by tag, not Camera.main: Terrain Preview switches the main camera off while a new location builds.
        GameObject mainCameraObject = GameObject.FindWithTag("MainCamera");
        Debug.Assert(mainCameraObject != null, "DepthAttenuatedLight requires a camera tagged MainCamera.");
        mainCamera = mainCameraObject.transform;
        location = FindLocationInScene(gameObject.scene);
        location.RegisterDaylight(this);
        ApplyDepth();
    }

    private void OnDestroy()
    {
        // The location may be destroyed first when its scene unloads; then there is nothing to unregister from.
        if (location != null)
        {
            location.UnregisterDaylight(this);
        }
    }

    /// <summary>
    /// The light's colour times its surface intensity in linear RGB, or black while it is disabled.
    /// Multiply by the location's light transmittance for the light at a depth.
    /// </summary>
    public Color SurfaceRadiance
    {
        get
        {
            if (!controlledLight.isActiveAndEnabled)
            {
                return Color.black;
            }
            return UnderwaterShaderGlobals.LinearColor(controlledLight) * surfaceIntensity;
        }
    }

    private void LateUpdate()
    {
        ApplyDepth();
    }

    private void ApplyDepth()
    {
        controlledLight.intensity = surfaceIntensity * location.LightTransmittance(mainCamera.position.y);
    }

    private static LocationScript FindLocationInScene(Scene scene)
    {
        LocationScript found = null;
        foreach (GameObject root in scene.GetRootGameObjects())
        {
            foreach (LocationScript candidate in root.GetComponentsInChildren<LocationScript>(true))
            {
                Debug.Assert(found == null, "DepthAttenuatedLight found more than one LocationScript in scene " + scene.name + ".");
                found = candidate;
            }
        }
        Debug.Assert(found != null, "DepthAttenuatedLight requires a LocationScript in scene " + scene.name + ".");
        return found;
    }
}
