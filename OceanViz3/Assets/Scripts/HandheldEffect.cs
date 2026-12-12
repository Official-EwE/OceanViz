using UnityEngine;

/// <summary>
/// Adds slow noise-based floating motion to the camera while simulation time is running: the camera
/// drifts up to about half a metre around its resting spot on the rig and tilts slightly. The float is
/// always an offset from that resting pose, never added onto the previous frame's float, so it cannot
/// build up over time and carry the camera away from the rig it rotates around. The resting pose is whatever
/// other code last placed on the camera (the rig's pitch each frame, the inspection view or the
/// automatic camera path); the effect detects this by comparing the camera with what it wrote
/// itself last frame. It runs in LateUpdate, after the rig has set the camera for the frame.
/// While the simulation is paused the camera is left unchanged.
/// </summary>
public class UnderwaterCameraEffect : MonoBehaviour
{
    public float amplitude = 1.0f; // Strength of the float: up to about amplitude * 0.12 m of movement and amplitude * 0.15 degrees of tilt.
    public float noiseSpeed = 1.0f; // How fast the float changes over time.

    // Before the drift fix, the float came from adding the noise up every frame, which moved the camera a few tenths
    // of a metre at amplitude 4 (and much further in swim mode). These scales keep that range without the build-up.
    private const float PositionMetresPerAmplitude = 0.12f;
    private const float TiltDegreesPerAmplitude = 0.15f;
    // Slower than the noise speed alone, matching the smooth, slow motion the summed noise used to give.
    private const float NoiseTimeScale = 0.1f;

    private Vector3 restLocalPosition;
    private Quaternion restLocalRotation;
    private Vector3 writtenLocalPosition;
    private Quaternion writtenLocalRotation;
    private bool hasWritten;

    void OnDisable()
    {
        if (!hasWritten)
        {
            return;
        }
        if (SameBits(transform.localPosition, writtenLocalPosition))
        {
            transform.localPosition = restLocalPosition;
        }
        if (SameBits(transform.localRotation, writtenLocalRotation))
        {
            transform.localRotation = restLocalRotation;
        }
        hasWritten = false;
    }

    void LateUpdate()
    {
        if (Time.timeScale == 0.0f)
        {
            return;
        }

        // Anything other than our own last write was placed by other code and becomes the new resting pose.
        if (!hasWritten || !SameBits(transform.localPosition, writtenLocalPosition))
        {
            restLocalPosition = transform.localPosition;
        }
        if (!hasWritten || !SameBits(transform.localRotation, writtenLocalRotation))
        {
            restLocalRotation = transform.localRotation;
        }

        float time = Time.time * noiseSpeed * NoiseTimeScale;

        float noiseX = Mathf.PerlinNoise(time, 0.0f) * 2.0f - 1.0f;
        float noiseY = Mathf.PerlinNoise(0.0f, time) * 2.0f - 1.0f;
        float noiseZ = Mathf.PerlinNoise(time, time) * 2.0f - 1.0f;
        Vector3 noisePositionOffset = new Vector3(noiseX, noiseY, noiseZ) * amplitude * PositionMetresPerAmplitude;

        float noiseRotX = Mathf.PerlinNoise(time + 1.0f, 0.0f) * 2.0f - 1.0f;
        float noiseRotY = Mathf.PerlinNoise(0.0f, time + 1.0f) * 2.0f - 1.0f;
        Vector3 noiseRotationOffset = new Vector3(noiseRotX, noiseRotY, 0.0f) * amplitude * TiltDegreesPerAmplitude;

        transform.localPosition = restLocalPosition + noisePositionOffset;
        transform.localRotation = restLocalRotation * Quaternion.Euler(noiseRotationOffset);

        // Read back rather than keep the computed values, so the comparison next frame is exact.
        writtenLocalPosition = transform.localPosition;
        writtenLocalRotation = transform.localRotation;
        hasWritten = true;
    }

    private static bool SameBits(Vector3 a, Vector3 b)
    {
        return a.x.Equals(b.x) && a.y.Equals(b.y) && a.z.Equals(b.z);
    }

    // Quaternion's == operator tolerates small differences, which would hide the rig's small per-frame mouse-look changes.
    private static bool SameBits(Quaternion a, Quaternion b)
    {
        return a.x.Equals(b.x) && a.y.Equals(b.y) && a.z.Equals(b.z) && a.w.Equals(b.w);
    }
}
