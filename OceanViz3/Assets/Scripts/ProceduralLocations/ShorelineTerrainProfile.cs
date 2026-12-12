using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Produces a coast that drops from the waterline around the playable area's northern edge to
    /// an offshore plain at the selected depth, and continues into low land on the supporting terrain.
    /// The shoreface follows a smooth S-curve: level and shallow at the waterline, steepest around
    /// the middle of its width and level again where it meets the plain, with no kinks at either end.
    /// Its width varies along the coast, and broad undulations grow with distance from the waterline.
    /// </summary>
    public sealed class ShorelineTerrainProfile : ProceduralTerrainProfile
    {
        private const float MaximumLandHeight = 4.0f;
        private const float LandRiseDistance = 40.0f;
        private const float ShorelineNoiseBlendDistance = 16.0f;
        // The shoreface reaches past the playable tile, so the tile shows the steep nearshore and its flattening.
        private const float ShorefaceWidth = TerrainSize + 48.0f;
        private const float ShorefaceWidthVariation = 0.15f;
        private const float ShorefaceVariationWavelength = 140.0f;
        private const float UndulationWavelength = 60.0f;
        private const float OffshoreUndulation = 2.0f;
        private const float LandUndulation = 0.8f;

        private readonly ProceduralBaseNoise shorefaceVariation;
        private readonly ProceduralBaseNoise undulations;

        private const float ShorelineZ = TerrainSize * 0.5f;

        public ShorelineTerrainProfile(float depth, float detailAmplitude, int seed) : base(depth, detailAmplitude)
        {
            shorefaceVariation = new ProceduralBaseNoise(seed, 22);
            undulations = new ProceduralBaseNoise(seed, 23);
        }

        public override float TerrainBaseY => -Depth - OffshoreUndulation - DetailAmplitude;
        public override float VerticalSize => Depth + OffshoreUndulation + MaximumLandHeight + LandUndulation + DetailAmplitude * 2.0f;

        public override float GetBaseHeight(float worldX, float worldZ)
        {
            float distanceInland = worldZ - ShorelineZ;
            float undulation = undulations.Sample(worldX, worldZ, UndulationWavelength);
            if (distanceInland >= 0.0f)
            {
                float landProgress = Mathf.SmoothStep(0.0f, 1.0f, distanceInland / LandRiseDistance);
                return landProgress * (MaximumLandHeight + undulation * LandUndulation);
            }

            float width = ShorefaceWidth * (1.0f + shorefaceVariation.Sample(worldX, ShorefaceVariationWavelength) * ShorefaceWidthVariation);
            float offshoreProgress = Mathf.Clamp01(-distanceInland / width);
            // S-curve drop (3p^2 - 2p^3): level at the waterline and at the plain, so the nearshore stays shallow.
            float drop = Mathf.SmoothStep(0.0f, 1.0f, offshoreProgress);
            return -Depth * drop + undulation * OffshoreUndulation * drop;
        }

        public override float GetNoiseWeight(float worldX, float worldZ)
        {
            return Mathf.Clamp01(Mathf.Abs(worldZ - ShorelineZ) / ShorelineNoiseBlendDistance);
        }
    }
}
