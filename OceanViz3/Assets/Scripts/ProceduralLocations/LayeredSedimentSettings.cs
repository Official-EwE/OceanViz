using UnityEngine;

namespace OceanViz3
{
    /// <summary>Shared finite-bed transport settings. Mud thresholds/settling are declared modelling priors.</summary>
    public sealed class LayeredSedimentSettings
    {
        public bool Runoff;
        public int Resolution, Steps;
        public float CellSize, DomainSize, TimeStep, Duration, RunoffRate, MaximumRockErosion;
        public Vector2 Current;
        public float CurrentVariationDegrees;
        public Vector3 GrainSizes, CriticalShields, Settling;
        public const float MudErosionStress = 0.3f;
        public const float MudDepositionStress = 0.15f;
        public const float MudErosionRate = 0.00002f;
        // Two representative gravel diameters. This is a modelling prior, not a measured bedform depth.
        public const float MarineActiveLayerDepth = 0.01f;
        public const float MarineShelterDistance = 24.0f;
        public const float MarineShelterRelief = 2.0f;
        public const float MarineMaximumSpeedFactor = 2.0f;
        public static readonly Vector3 MarineReposeSlopes = new Vector3(0.6f, 0.85f, 1.0f);
        public static readonly Vector3 WeatheredRockFractions = new Vector3(0.65f, 0.25f, 0.10f);

        public static LayeredSedimentSettings Create(ProceduralSubstrateData data, MarineErosionSettings marine)
        {
            LayeredSedimentSettings result = new LayeredSedimentSettings {
                Resolution = data.Resolution, CellSize = data.CellSizeMetres, DomainSize = data.DomainSizeMetres,
                Current = marine.CurrentVelocity, CurrentVariationDegrees = marine.CurrentVariationDegrees, Duration = marine.DurationSeconds,
                GrainSizes = new Vector3(marine.GrainSizeMetres, 0.005f, 0.00002f) };
            result.CriticalShields = new Vector3(marine.CriticalShields,
                MarineSedimentPhysics.CriticalShields(MarineSedimentPhysics.DimensionlessGrainSize(0.005f)), 0);
            result.Settling = new Vector3(marine.SettlingVelocity, MarineSedimentPhysics.SettlingVelocity(0.005f), 0.001f);
            float stableStep = Mathf.Min(marine.TimeStepSeconds / MarineMaximumSpeedFactor,
                0.4f / Mathf.Max(0.001f, result.Settling.y));
            result.Steps = Mathf.Max(1, Mathf.CeilToInt(result.Duration / Mathf.Max(stableStep, 0.001f)));
            result.TimeStep = result.Duration / result.Steps;
            return result;
        }

        public static LayeredSedimentSettings CreateRunoff(ProceduralSubstrateData data, ProceduralLocationRequest request)
        {
            LayeredSedimentSettings result = Create(data, MarineErosionSettings.Create(request, data.DomainSizeMetres));
            result.Runoff = true;
            result.Current = Vector2.zero;
            result.CurrentVariationDegrees = 0;
            float strength = request.hydraulicErosionStrength;
            result.Duration = 8.0f + 52.0f * strength;
            result.MaximumRockErosion = 4.0f * strength * strength;
            result.Steps = Mathf.CeilToInt(result.Duration / (0.075f * data.CellSizeMetres));
            result.TimeStep = result.Duration / result.Steps;
            result.RunoffRate = 0.08f * Mathf.Pow(strength, 1.35f);
            return result;
        }
    }
}
