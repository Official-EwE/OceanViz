using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Produces a slope that rises in the selected compass direction. The rise matches the selected
    /// steepness through the playable tile's centre, then eases smoothly into a shelf above and a plain
    /// below instead of continuing as an endless plane; the shelf always stays below the waterline.
    /// Steepness varies a little along the slope, and broad undulations break
    /// up the surface. The playable tile's centre keeps the exact selected depth.
    /// </summary>
    public sealed class SlopeTerrainProfile : ProceduralTerrainProfile
    {
        private const float SteepnessVariationWavelength = 150.0f;
        private const float SteepnessVariation = 0.25f;
        private const float UndulationWavelength = 70.0f;
        // Distance from the centre, along the rise, over which the slope is still mostly linear.
        private const float LinearReachMetres = 96.0f;
        private const float MinimumShelfDepth = 1.0f;

        private readonly Vector2 riseDirection;
        private readonly float rise;
        private readonly float shelfRise;
        private readonly float plainDrop;
        private readonly float undulation;
        private readonly ProceduralBaseNoise steepnessVariation;
        private readonly ProceduralBaseNoise undulations;
        private readonly float centreOffset;

        public SlopeTerrainProfile(float depth, float detailAmplitude, float steepness, int directionDegrees, int seed)
            : base(depth, detailAmplitude)
        {
            Debug.Assert(steepness >= 0.0f && steepness <= ProceduralLocationRequest.MaximumSlopeSteepness,
                "Slope steepness is outside the supported range.");
            Debug.Assert(directionDegrees >= 0 && directionDegrees < 360,
                "Slope direction must be a compass angle.");
            float radians = directionDegrees * Mathf.Deg2Rad;
            riseDirection = new Vector2(Mathf.Sin(radians), Mathf.Cos(radians));
            rise = steepness / 100.0f;
            plainDrop = rise * LinearReachMetres;
            shelfRise = Mathf.Min(plainDrop, Mathf.Max(0.0f, depth - MinimumShelfDepth));
            undulation = Mathf.Clamp(depth * 0.02f, 0.4f, 1.5f);
            steepnessVariation = new ProceduralBaseNoise(seed, 12);
            undulations = new ProceduralBaseNoise(seed, 13);
            centreOffset = SampleRelief(0.0f, 0.0f);
        }

        public override float TerrainBaseY => -Depth - plainDrop * (1.0f + SteepnessVariation) - undulation - DetailAmplitude;
        public override float VerticalSize => (plainDrop + shelfRise) * (1.0f + SteepnessVariation) + undulation * 2.0f + DetailAmplitude * 2.0f;

        public override float GetBaseHeight(float worldX, float worldZ)
        {
            return SoftCeiling(-Depth + SampleRelief(worldX, worldZ) - centreOffset, -MinimumShelfDepth);
        }

        // Leaves heights well below the ceiling unchanged and flattens anything near it just under the ceiling.
        private static float SoftCeiling(float height, float ceiling)
        {
            const float softness = 1.0f;
            float distanceBelow = (ceiling - height) / softness;
            if (distanceBelow > 20.0f) return height;
            return ceiling - softness * Mathf.Log(1.0f + Mathf.Exp(distanceBelow));
        }

        private float SampleRelief(float worldX, float worldZ)
        {
            float along = worldX * riseDirection.x + worldZ * riseDirection.y;
            float across = worldX * riseDirection.y - worldZ * riseDirection.x;
            float localScale = 1.0f + steepnessVariation.Sample(across, SteepnessVariationWavelength) * SteepnessVariation;
            float relief = EasedRise(along, localScale) + undulation * undulations.Sample(worldX, worldZ, UndulationWavelength);
            return relief;
        }

        // tanh keeps the selected steepness at the centre and approaches the shelf or plain without a kink.
        private float EasedRise(float along, float localScale)
        {
            if (rise <= 0.0f) return 0.0f;
            float limit = plainDrop;
            if (along > 0.0f) limit = shelfRise;
            limit *= localScale;
            if (limit <= 0.0f) return 0.0f;
            return limit * Tanh(rise * localScale * along / limit);
        }

        private static float Tanh(float value)
        {
            float clamped = Mathf.Clamp(value, -10.0f, 10.0f);
            float exponential = Mathf.Exp(2.0f * clamped);
            return (exponential - 1.0f) / (exponential + 1.0f);
        }
    }
}
