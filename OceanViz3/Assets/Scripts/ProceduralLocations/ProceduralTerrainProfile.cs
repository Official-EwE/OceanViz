using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Defines one procedural terrain shape independently from terrain tile construction.
    /// A profile owns the seabed formula, base material classification, noise influence,
    /// vertical range, and safe camera start. Its material contribution uses the shared layer writer.
    /// </summary>
    public abstract class ProceduralTerrainProfile
    {
        public const float TerrainSize = 128.0f;
        public const float NoiseAmplitude = 0.5f;

        protected ProceduralTerrainProfile(float depth, float detailAmplitude)
        {
            Debug.Assert(depth > 0.0f, "A procedural terrain profile requires a positive depth.");
            Debug.Assert(detailAmplitude > 0.0f, "A procedural terrain profile requires positive terrain detail amplitude.");
            Depth = depth;
            DetailAmplitude = detailAmplitude;
        }

        public float Depth { get; }
        public float DetailAmplitude { get; }
        public virtual float TerrainBaseY => -Depth - DetailAmplitude;
        public abstract float VerticalSize { get; }

        public virtual Vector3 CameraStartPosition
        {
            get
            {
                return new Vector3(0.0f, -CameraStartDepth(Depth), -6.0f);
            }
        }

        /// <summary>How far below the water surface the camera starts above a seabed of this depth.</summary>
        public static float CameraStartDepth(float seabedDepth) => Mathf.Clamp(seabedDepth * 0.4f, 2.0f, 12.0f);

        public abstract float GetBaseHeight(float worldX, float worldZ);

        public virtual Color GetMaterialWeights(float worldX, float worldZ)
        {
            const float sampleDistance = 1.0f;
            float dx = (GetBaseHeight(worldX + sampleDistance, worldZ) - GetBaseHeight(worldX - sampleDistance, worldZ)) * 0.5f;
            float dz = (GetBaseHeight(worldX, worldZ + sampleDistance) - GetBaseHeight(worldX, worldZ - sampleDistance)) * 0.5f;
            float slope = Mathf.Atan(Mathf.Sqrt(dx * dx + dz * dz)) * Mathf.Rad2Deg;
            float steep = Mathf.SmoothStep(0.0f, 1.0f, Mathf.InverseLerp(5.0f, 35.0f, slope));
            float coastal = Mathf.Exp(-Mathf.Abs(GetBaseHeight(worldX, worldZ)) / 8.0f);
            return ProceduralMaterialMap.RockAndSand(Mathf.Clamp01(0.7f - steep * 0.55f + coastal * 0.2f));
        }

        /// <summary>
        /// Material weights sampled by Procedural Formation, which may query slightly displaced
        /// coordinates along borders so transitions between rock and sediment follow organic shapes.
        /// Profiles backed by finite grids override this to clamp displaced queries to the grid.
        /// </summary>
        public virtual Color GetFormationMaterialWeights(float worldX, float worldZ)
        {
            return GetMaterialWeights(worldX, worldZ);
        }

        /// <summary>How strongly formation detail applies here, from 0 (base shape only) to 1.</summary>
        public virtual float GetNoiseWeight(float worldX, float worldZ)
        {
            return 1.0f;
        }
    }

    /// <summary>Fits the terrain encoding to actual generated elevations without clipping substrate state.</summary>
    internal sealed class GeneratedRangeTerrainProfile : ProceduralTerrainProfile
    {
        private readonly ProceduralTerrainProfile source;
        private readonly float minimum;
        private readonly float range;

        public GeneratedRangeTerrainProfile(ProceduralTerrainProfile original, ProceduralSubstrateData data)
            : base(original.Depth, original.DetailAmplitude)
        {
            source = original;
            minimum = original.TerrainBaseY;
            float maximum = minimum + original.VerticalSize;
            for (int z = 0; z < data.Resolution; z++)
                for (int x = 0; x < data.Resolution; x++)
                {
                    minimum = Mathf.Min(minimum, data.HeightAt(x, z) - 1.0f);
                    maximum = Mathf.Max(maximum, data.HeightAt(x, z) + 1.0f);
                }
            // Unity's terrain detail choice does not scale height and ground distances alike: with a height range much smaller
            // than the tile width, looking down counts as further away and the mesh coarsens close to the camera.
            // A range of at least the tile width keeps it consistent; the extra headroom costs only height precision (about 4 mm).
            range = Mathf.Max(maximum - minimum, MinimumVerticalSize);
        }

        public const float MinimumVerticalSize = TerrainSize;

        public override float TerrainBaseY => minimum;
        public override float VerticalSize => range;
        public override Vector3 CameraStartPosition => source.CameraStartPosition;
        public override float GetBaseHeight(float worldX, float worldZ) => source.GetBaseHeight(worldX, worldZ);
        public override float GetNoiseWeight(float worldX, float worldZ) => source.GetNoiseWeight(worldX, worldZ);
        public override Color GetMaterialWeights(float worldX, float worldZ) => source.GetMaterialWeights(worldX, worldZ);
        public override Color GetFormationMaterialWeights(float worldX, float worldZ) => source.GetFormationMaterialWeights(worldX, worldZ);
    }
}
