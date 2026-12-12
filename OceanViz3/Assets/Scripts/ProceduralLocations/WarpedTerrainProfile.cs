using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Roughens the large outlines of a synthetic base shape by sampling it through smooth domain-warp
    /// noise: shorelines, slope contours and canyon edges meander instead of following clean formulas.
    /// Heights are unchanged, only where they occur moves, so the shape keeps its depths and profile.
    /// The warp is zero at the playable tile's centre, so the centre keeps the shape's selected depth.
    /// </summary>
    public sealed class WarpedTerrainProfile : ProceduralTerrainProfile
    {
        private const float WarpWavelength = 320.0f;
        private const float WarpMetres = 70.0f;

        private readonly ProceduralTerrainProfile source;
        private readonly ProceduralBaseNoise warpX;
        private readonly ProceduralBaseNoise warpZ;
        private readonly Vector2 centreWarp;

        public WarpedTerrainProfile(ProceduralTerrainProfile original, int seed)
            : base(original.Depth, original.DetailAmplitude)
        {
            Debug.Assert(original != null, "Warping requires a base shape.");
            source = original;
            warpX = new ProceduralBaseNoise(seed, 41);
            warpZ = new ProceduralBaseNoise(seed, 42);
            centreWarp = SampleWarp(0.0f, 0.0f);
        }

        public override float TerrainBaseY => source.TerrainBaseY;
        public override float VerticalSize => source.VerticalSize;
        public override Vector3 CameraStartPosition => source.CameraStartPosition;

        public override float GetBaseHeight(float worldX, float worldZ)
        {
            Vector2 warped = Warp(worldX, worldZ);
            return source.GetBaseHeight(warped.x, warped.y);
        }

        public override Color GetMaterialWeights(float worldX, float worldZ)
        {
            Vector2 warped = Warp(worldX, worldZ);
            return source.GetMaterialWeights(warped.x, warped.y);
        }

        public override Color GetFormationMaterialWeights(float worldX, float worldZ)
        {
            Vector2 warped = Warp(worldX, worldZ);
            return source.GetFormationMaterialWeights(warped.x, warped.y);
        }

        public override float GetNoiseWeight(float worldX, float worldZ)
        {
            Vector2 warped = Warp(worldX, worldZ);
            return source.GetNoiseWeight(warped.x, warped.y);
        }

        private Vector2 Warp(float worldX, float worldZ)
        {
            return new Vector2(worldX, worldZ) + SampleWarp(worldX, worldZ) - centreWarp;
        }

        private Vector2 SampleWarp(float worldX, float worldZ)
        {
            return new Vector2(warpX.Sample(worldX, worldZ, WarpWavelength),
                               warpZ.Sample(worldX, worldZ, WarpWavelength)) * WarpMetres;
        }
    }
}
