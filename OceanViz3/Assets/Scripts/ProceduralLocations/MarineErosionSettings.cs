using System;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// One bounded, prescribed-current marine sediment simulation. Sand/gravel are non-cohesive,
    /// mud is cohesive and bedrock is fixed. Quality preserves the requested physical duration.
    /// </summary>
    public sealed class MarineErosionSettings
    {
        public const float Porosity = 0.4f;
        public const float WaterDensity = 1025.0f;
        public const float GrainDensity = 2650.0f;
        public const float Gravity = 9.81f;
        public const float KinematicViscosity = 1.05e-6f;
        public const float MinimumWetDepth = 0.05f;
        public const float BoundaryBufferMetres = 32.0f;
        public const int StepsPerFrame = 8;

        public int Resolution { get; private set; }
        public float DomainSizeMetres { get; private set; }
        public float CellSizeMetres { get; private set; }
        public float DurationSeconds { get; private set; }
        public float TimeStepSeconds { get; private set; }
        public int Steps { get; private set; }
        public Vector2 CurrentVelocity { get; private set; }
        public float CurrentVariationDegrees { get; private set; }
        public const float CurrentPrimaryPeriodSeconds = 30.0f;
        public const float CurrentSecondaryPeriodSeconds = 11.0f;

        public float GrainSizeMetres { get; private set; }
        public float CriticalShields { get; private set; }
        public float SettlingVelocity { get; private set; }
        public float DimensionlessGrainSize { get; private set; }

        /// <summary>Bounded smooth direction changes in simulated seconds, independent of frames and quality.</summary>
        public static Vector2 VaryCurrent(Vector2 mainVelocity, float variationDegrees, float seconds)
        {
            if (variationDegrees == 0 || mainVelocity == Vector2.zero) return mainVelocity;
            double phase = 2.0 * Math.PI * seconds;
            double offset = variationDegrees * (0.75 * Math.Sin(phase / CurrentPrimaryPeriodSeconds) +
                0.25 * Math.Sin(phase / CurrentSecondaryPeriodSeconds)) * Math.PI / 180.0;
            float sine = (float)Math.Sin(offset), cosine = (float)Math.Cos(offset);
            return new Vector2(mainVelocity.x * cosine + mainVelocity.y * sine,
                mainVelocity.y * cosine - mainVelocity.x * sine);
        }

        public static MarineErosionSettings Create(ProceduralLocationRequest request, float domainSizeMetres)
        {
            Debug.Assert(request != null && domainSizeMetres > 0.0f, "Marine erosion requires a request and domain.");
            MarineErosionSettings result = new MarineErosionSettings();
            result.DomainSizeMetres = domainSizeMetres;
            result.CellSizeMetres = 1.0f;
            if (request.hydraulicErosionQuality == HydraulicErosionQuality.Fast) result.CellSizeMetres = 2.0f;
            else if (request.hydraulicErosionQuality == HydraulicErosionQuality.High) result.CellSizeMetres = 0.5f;
            result.Resolution = Mathf.RoundToInt(domainSizeMetres / result.CellSizeMetres) + 1;
            result.CellSizeMetres = domainSizeMetres / (result.Resolution - 1);
            double angle = request.currentDirectionDegrees * Math.PI / 180.0;
            Vector2 direction = new Vector2((float)Math.Sin(angle), (float)Math.Cos(angle));
            // Cardinal currents must not send trace deposits along an unintended axis.
            // Even tiny deposits affect which finite stratum is exposed next.
            if (Mathf.Abs(direction.x) < 0.000001f) direction.x = 0;
            if (Mathf.Abs(direction.y) < 0.000001f) direction.y = 0;
            result.CurrentVelocity = direction * request.currentSpeed;
            result.CurrentVariationDegrees = request.marineCurrentVariationDegrees;
            result.GrainSizeMetres = request.sedimentSandGrainSizeMillimetres * 0.001f;
            result.DimensionlessGrainSize = MarineSedimentPhysics.DimensionlessGrainSize(result.GrainSizeMetres);
            result.CriticalShields = MarineSedimentPhysics.CriticalShields(result.DimensionlessGrainSize);
            result.SettlingVelocity = MarineSedimentPhysics.SettlingVelocity(result.GrainSizeMetres);
            result.DurationSeconds = request.marineDurationSeconds;
            float courantSpeed = Mathf.Abs(result.CurrentVelocity.x) + Mathf.Abs(result.CurrentVelocity.y);
            // The current can turn towards a grid diagonal. Bound both axes over its full sweep.
            if (result.CurrentVariationDegrees > 0) courantSpeed = Mathf.Sqrt(2.0f) * request.currentSpeed;
            float stableStep = 0.4f * result.CellSizeMetres / Mathf.Max(0.1f, courantSpeed);
            stableStep = Mathf.Min(stableStep, 0.4f / Mathf.Max(result.SettlingVelocity, 0.001f));
            result.Steps = Mathf.Max(1, Mathf.CeilToInt(result.DurationSeconds / stableStep));
            result.TimeStepSeconds = result.DurationSeconds / result.Steps;
            return result;
        }
    }

    /// <summary>
    /// Scalar reference relations used by the GPU model and its analytical validation:
    /// Soulsby dimensionless grain size/settling, Soulsby-Whitehouse motion threshold,
    /// and Meyer-Peter-Mueller bed-load transport (solid volume per width per second).
    /// </summary>
    public static class MarineSedimentPhysics
    {
        public static float DimensionlessGrainSize(float diameterMetres)
        {
            Debug.Assert(diameterMetres > 0.0f, "Sand diameter must be positive.");
            double relativeDensity = MarineErosionSettings.GrainDensity / MarineErosionSettings.WaterDensity - 1.0;
            return (float)(diameterMetres * Math.Pow(relativeDensity * MarineErosionSettings.Gravity /
                Math.Pow(MarineErosionSettings.KinematicViscosity, 2), 1.0 / 3.0));
        }

        public static float CriticalShields(float dimensionlessDiameter)
        {
            return 0.30f / (1.0f + 1.2f * dimensionlessDiameter) +
                0.055f * (1.0f - Mathf.Exp(-0.02f * dimensionlessDiameter));
        }

        public static float SettlingVelocity(float diameterMetres)
        {
            float d = DimensionlessGrainSize(diameterMetres);
            return MarineErosionSettings.KinematicViscosity / diameterMetres *
                (Mathf.Sqrt(10.36f * 10.36f + 1.049f * d * d * d) - 10.36f);
        }

        public static float BedLoad(float shields, float criticalShields, float diameterMetres)
        {
            float relativeDensity = MarineErosionSettings.GrainDensity / MarineErosionSettings.WaterDensity - 1.0f;
            return 8.0f * Mathf.Sqrt(relativeDensity * MarineErosionSettings.Gravity *
                diameterMetres * diameterMetres * diameterMetres) *
                Mathf.Pow(Mathf.Max(0.0f, shields - criticalShields), 1.5f);
        }
    }
}
