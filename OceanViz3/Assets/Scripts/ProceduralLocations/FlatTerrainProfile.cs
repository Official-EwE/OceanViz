using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Produces an offshore seabed at the selected depth with broad, gentle undulations (low swells and
    /// shallow hollows) so the base is not a perfect plane. The playable tile's centre keeps the exact depth.
    /// </summary>
    public sealed class FlatTerrainProfile : ProceduralTerrainProfile
    {
        private const float SwellWavelength = 110.0f;
        private const float HollowWavelength = 35.0f;
        private readonly ProceduralBaseNoise swells;
        private readonly ProceduralBaseNoise hollows;
        private readonly float undulation;
        private readonly float centreOffset;

        public FlatTerrainProfile(float depth, float detailAmplitude, int seed) : base(depth, detailAmplitude)
        {
            swells = new ProceduralBaseNoise(seed, 1);
            hollows = new ProceduralBaseNoise(seed, 2);
            undulation = Mathf.Clamp(depth * 0.04f, 0.75f, 3.0f);
            centreOffset = SampleUndulation(0.0f, 0.0f);
        }

        public override float TerrainBaseY => -Depth - undulation * 2.0f - DetailAmplitude;
        public override float VerticalSize => undulation * 4.0f + DetailAmplitude * 2.0f;

        public override float GetBaseHeight(float worldX, float worldZ)
        {
            return -Depth + SampleUndulation(worldX, worldZ) - centreOffset;
        }

        private float SampleUndulation(float worldX, float worldZ)
        {
            return undulation * (swells.Sample(worldX, worldZ, SwellWavelength) +
                                 hollows.Sample(worldX, worldZ, HollowWavelength) * 0.35f);
        }
    }
}
