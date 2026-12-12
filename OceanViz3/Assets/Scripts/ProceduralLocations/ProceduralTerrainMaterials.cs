using System;
using Unity.Mathematics;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Maps physical exposed coverage to Unity Terrain's normalized four-texture blend, rendered with the anti-tiling
    /// procedural terrain material. Simulated borders between rock, sand, gravel and mud are only 1-2 m wide, too narrow
    /// for the shader's height blending to interlock the textures. Before writing the alphamap, coverage is therefore
    /// sampled at positions displaced by smooth world-space noise (a domain warp) and lightly softened. Borders become
    /// irregular fingers spread over a few metres, each edge interlocking by texture height (sand ripple crests poking
    /// into rock, pebbles breaking up rock edges). Unlike a wide blur, the warp moves material instead of diluting it,
    /// so narrow sand channels and small patches keep their full weight, and the dominant material only changes within
    /// a few metres of a border. Static species placement reads these same alphamaps.
    /// </summary>
    public sealed class ProceduralTerrainMaterials : ScriptableObject
    {
        public const int AlphamapResolution = 128;
        /// <summary>Largest displacement of the broad border wobble, whose features are about BroadWarpFeatureMetres across.</summary>
        public const float BroadWarpMetres = 3.0f;
        public const float BroadWarpFeatureMetres = 8.0f;
        /// <summary>Largest displacement of the fine wobble, which adds smaller fingers along each border.</summary>
        public const float FineWarpMetres = 1.0f;
        public const float FineWarpFeatureMetres = 2.7f;
        /// <summary>Gaussian standard deviation of the light softening applied after the warp.</summary>
        public const float SofteningSigmaMetres = 0.75f;
        /// <summary>Furthest a material can move from its simulated position in the rendered blend.</summary>
        public const float MaximumDisplacementMetres = BroadWarpMetres + FineWarpMetres + 3.0f * SofteningSigmaMetres;

        /// <summary>One rock layer per SeabedRockType, indexed by its value. A location shows exactly one of them
        /// in the rock slot, so the blend stays at four layers and one shader pass whatever the rock type.</summary>
        public TerrainLayer[] rocks;
        /// <summary>Per rock type: how far, in degrees either side of upright (0-180), the anti-tiling may turn the rock
        /// texture. 180 is fully random; a small range keeps layered rock (bedding, joints) running one way while
        /// still hiding the repeat.</summary>
        public float[] rockRotationRangesDegrees;
        /// <summary>Per rock type: size of the anti-tiling patches. 1 gives patches about 0.3 texture repeats across;
        /// larger values show bigger unbroken pieces of the texture, for rock with large slabs and joints.</summary>
        public float[] rockPatchScales;
        public TerrainLayer sand, coarse, mud;
        /// <summary>Terrain material using OceanViz/Procedural Terrain Lit, which hides layer tiling.</summary>
        public Material terrainMaterial;

        public static int RockTypeCount => Enum.GetValues(typeof(SeabedRockType)).Length;

        public TerrainLayer Rock(SeabedRockType rockType)
        {
            Debug.Assert(rocks != null && rocks.Length == RockTypeCount, "The procedural material palette must define one rock layer per rock type.");
            if (rocks == null || rocks.Length != RockTypeCount)
                throw new InvalidOperationException("The procedural terrain material palette has no rock layer for every rock type. Run Tools > OceanViz > Rebuild Procedural Material Palette.");
            TerrainLayer rock = rocks[(int)rockType];
            Debug.Assert(rock != null, "The procedural material palette is missing its " + rockType + " rock layer.");
            if (rock == null) throw new InvalidOperationException("The procedural terrain material palette is missing its " + rockType + " rock layer.");
            return rock;
        }

        /// <summary>
        /// Gives one terrain tile its rock type's anti-tiling: rotation range and patch size. The shared material
        /// holds one value per layer slot; the rock slot's values are overridden per tile so the material asset
        /// itself is never changed.
        /// </summary>
        public void ApplyRockAntiTiling(Terrain terrain, SeabedRockType rockType)
        {
            Debug.Assert(terrainMaterial != null, "The procedural material palette must define the anti-tiling terrain material.");
            Debug.Assert(rockRotationRangesDegrees != null && rockRotationRangesDegrees.Length == RockTypeCount &&
                rockPatchScales != null && rockPatchScales.Length == RockTypeCount,
                "The procedural material palette must define one rotation range and patch scale per rock type.");
            if (rockRotationRangesDegrees == null || rockRotationRangesDegrees.Length != RockTypeCount ||
                rockPatchScales == null || rockPatchScales.Length != RockTypeCount)
                throw new InvalidOperationException("The procedural terrain material palette has no anti-tiling settings for every rock type. Run Tools > OceanViz > Rebuild Procedural Material Palette.");
            float range = rockRotationRangesDegrees[(int)rockType];
            float patchScale = rockPatchScales[(int)rockType];
            Debug.Assert(range >= 0.0f && range <= 180.0f, "Rock rotation ranges are 0-180 degrees.");
            Debug.Assert(patchScale > 0.0f, "Rock patch scales must be positive.");
            Vector4 strengths = terrainMaterial.GetVector(HexRotationStrength);
            strengths.x = range / 180.0f;
            Vector4 patchScales = terrainMaterial.GetVector(HexPatchScale);
            patchScales.x = patchScale;
            MaterialPropertyBlock block = new MaterialPropertyBlock();
            terrain.GetSplatMaterialPropertyBlock(block);
            block.SetVector(HexRotationStrength, strengths);
            block.SetVector(HexPatchScale, patchScales);
            terrain.SetSplatMaterialPropertyBlock(block);
        }

        private static readonly int HexRotationStrength = Shader.PropertyToID("_HexRotationStrength");
        private static readonly int HexPatchScale = Shader.PropertyToID("_HexPatchScale");

        /// <summary>Writes the substrate's coverage into the tile, with the substrate's rock type in the rock slot.</summary>
        public void Apply(TerrainData terrain, ProceduralSubstrateData substrate, int tileX, int tileZ)
        {
            Debug.Assert(sand != null && coarse != null && mud != null, "The procedural material palette must define all four textures.");
            if (sand == null || coarse == null || mud == null)
                throw new InvalidOperationException("The procedural terrain material palette is incomplete.");
            terrain.terrainLayers = new[] { Rock(substrate.RockType), sand, coarse, mud };
            terrain.alphamapResolution = AlphamapResolution;
            Debug.Assert(terrain.alphamapResolution == AlphamapResolution, "Unity changed the requested procedural alphamap resolution.");
            terrain.SetAlphamaps(0, 0, MixedCoverage(substrate, tileX, tileZ));
        }

        /// <summary>
        /// Warped and softened rock/sand/gravel/mud weights for one tile's alphamap, indexed [z, x, material]. Noise and
        /// samples are in world space and reach past the tile, so adjacent tiles produce identical shared edges; outside
        /// the simulated domain the nearest edge coverage is extended.
        /// </summary>
        public static float[,,] MixedCoverage(ProceduralSubstrateData substrate, int tileX, int tileZ)
        {
            Debug.Assert(substrate != null, "Terrain blending requires substrate coverage.");
            int resolution = AlphamapResolution;
            float spacing = ProceduralLocationGenerator.TerrainSize / (resolution - 1);
            float sigma = SofteningSigmaMetres / spacing;
            int radius = Mathf.CeilToInt(3.0f * sigma);
            float[] kernel = new float[2 * radius + 1];
            float kernelSum = 0.0f;
            for (int i = -radius; i <= radius; i++)
            {
                kernel[i + radius] = Mathf.Exp(-0.5f * i * i / (sigma * sigma));
                kernelSum += kernel[i + radius];
            }
            for (int i = 0; i < kernel.Length; i++) kernel[i] /= kernelSum;

            int padded = resolution + 2 * radius;
            float minimum = substrate.MinimumWorldCoordinate;
            float maximum = minimum + substrate.DomainSizeMetres;
            float originX = tileX * ProceduralLocationGenerator.TerrainSize - 0.5f * ProceduralLocationGenerator.TerrainSize;
            float originZ = tileZ * ProceduralLocationGenerator.TerrainSize - 0.5f * ProceduralLocationGenerator.TerrainSize;
            Color[,] warped = new Color[padded, padded];
            for (int z = 0; z < padded; z++)
                for (int x = 0; x < padded; x++)
                {
                    float worldX = originX + (x - radius) * spacing;
                    float worldZ = originZ + (z - radius) * spacing;
                    float2 offset = Warp(worldX, worldZ);
                    warped[z, x] = substrate.SampleCoverage(Mathf.Clamp(worldX + offset.x, minimum, maximum),
                        Mathf.Clamp(worldZ + offset.y, minimum, maximum));
                }

            // Separable softening: rows first (keeping the padded rows the column pass needs), then columns.
            Color[,] rows = new Color[padded, resolution];
            for (int z = 0; z < padded; z++)
                for (int x = 0; x < resolution; x++)
                {
                    Color sum = Color.clear;
                    for (int k = 0; k < kernel.Length; k++) sum += warped[z, x + k] * kernel[k];
                    rows[z, x] = sum;
                }
            float[,,] weights = new float[resolution, resolution, 4];
            for (int z = 0; z < resolution; z++)
                for (int x = 0; x < resolution; x++)
                {
                    Color sum = Color.clear;
                    for (int k = 0; k < kernel.Length; k++) sum += rows[z + k, x] * kernel[k];
                    for (int material = 0; material < 4; material++) weights[z, x, material] = sum[material];
                }
            return weights;
        }

        /// <summary>World-space border wobble: two independent simplex noise fields per scale displace x and z.</summary>
        private static float2 Warp(float worldX, float worldZ)
        {
            float2 broad = new float2(worldX, worldZ) / BroadWarpFeatureMetres;
            float2 fine = new float2(worldX, worldZ) / FineWarpFeatureMetres;
            return BroadWarpMetres * new float2(noise.snoise(broad), noise.snoise(broad + new float2(31.7f, -17.3f))) +
                   FineWarpMetres * new float2(noise.snoise(fine + new float2(5.1f, 9.4f)), noise.snoise(fine + new float2(-12.6f, 3.3f)));
        }
    }
}
