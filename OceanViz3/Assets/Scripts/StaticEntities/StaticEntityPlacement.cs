using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Exposed seabed material classes. The order matches procedural surface coverage RGBA
    /// (rock, sand, gravel, mud) so authored terrain layers and generated substrate share one meaning.
    /// </summary>
    public enum SeabedMaterial
    {
        Rock = 0,
        Sand = 1,
        Gravel = 2,
        Mud = 3
    }

    /// <summary>
    /// How strongly a static species accepts each exposed seabed material, from 0 (never) to 1 (preferred).
    /// </summary>
    [Serializable]
    public class SeabedSubstratePreference
    {
        public float rock;
        public float sand;
        public float gravel;
        public float mud;

        public float4 ToFloat4()
        {
            return new float4(rock, sand, gravel, mud);
        }
    }

    /// <summary>
    /// Physical seabed requirements of a static species, loaded from the preset "placement" block.
    /// Depth is metres below the water surface at world Y = 0, slope is degrees from horizontal, and
    /// substrate weights describe accepted exposed materials. Suitability is full inside each range and
    /// fades to zero at the stated limits. Ground alignment chooses between growing upright (0) and lying
    /// on the local ground (1). Patch size and patchiness control how clustered the population is.
    /// A preset without a defined depth range has no seabed placement and relies on named mesh habitats.
    /// </summary>
    [Serializable]
    public class StaticEntityPlacementRules
    {
        public float minDepth;
        public float maxDepth;
        public float minSlope;
        public float maxSlope;
        public SeabedSubstratePreference substrate = new SeabedSubstratePreference();
        public float groundAlignment;
        public float patchSize;
        public float patchiness;

        public bool IsDefined
        {
            get { return maxDepth > minDepth; }
        }

        public bool TryValidate(out string error)
        {
            error = string.Empty;
            if (!IsDefined)
            {
                error = "maxDepth must be greater than minDepth";
                return false;
            }
            if (minDepth < 0.0f)
            {
                error = "minDepth cannot be negative";
                return false;
            }
            if (minSlope < 0.0f || maxSlope > 90.0f || maxSlope <= minSlope)
            {
                error = "slopes must satisfy 0 <= minSlope < maxSlope <= 90";
                return false;
            }
            if (substrate == null)
            {
                error = "substrate preferences are required";
                return false;
            }
            float4 preference = substrate.ToFloat4();
            if (math.any(preference < 0.0f) || math.any(preference > 1.0f) || math.csum(preference) <= 0.0f)
            {
                error = "substrate preferences must be between 0 and 1 and accept at least one material";
                return false;
            }
            if (groundAlignment < 0.0f || groundAlignment > 1.0f)
            {
                error = "groundAlignment must be between 0 and 1";
                return false;
            }
            if (patchSize <= 0.0f)
            {
                error = "patchSize must be positive";
                return false;
            }
            if (patchiness < 0.0f || patchiness > 1.0f)
            {
                error = "patchiness must be between 0 and 1";
                return false;
            }
            return true;
        }

        public StaticEntityPlacementRuleData ToRuleData()
        {
            Debug.Assert(IsDefined, "Only defined seabed placement rules can be evaluated.");
            return new StaticEntityPlacementRuleData
            {
                AnySubmergedSeabed = false,
                MinDepth = minDepth,
                MaxDepth = maxDepth,
                MinSlope = minSlope,
                MaxSlope = maxSlope,
                Substrate = substrate.ToFloat4()
            };
        }

        /// <summary>Stable cache identity for these rule values.</summary>
        public string GetCacheKey()
        {
            return JsonUtility.ToJson(this);
        }

        /// <summary>Describes the preferred materials for availability messages, for example "rock" or "sand or mud".</summary>
        public string DescribePreferredMaterials()
        {
            List<string> names = new List<string>();
            float4 preference = substrate.ToFloat4();
            float strongest = math.cmax(preference);
            for (int material = 0; material < 4; material++)
            {
                if (preference[material] >= strongest * 0.5f)
                {
                    names.Add(((SeabedMaterial)material).ToString().ToLowerInvariant());
                }
            }
            return string.Join(" or ", names);
        }
    }

    /// <summary>Blittable rule values evaluated by placement jobs.</summary>
    public struct StaticEntityPlacementRuleData
    {
        /// <summary>Accept any submerged seabed regardless of depth range, slope, and material (Asset Browser inspection).</summary>
        public bool AnySubmergedSeabed;
        public float MinDepth;
        public float MaxDepth;
        public float MinSlope;
        public float MaxSlope;
        public float4 Substrate;
        /// <summary>
        /// Metres beyond the playable tile that may receive sites. Zero keeps sites on the playable tile; a species'
        /// streaming distance continues it onto the surrounding tiles as far as the camera can ever see it.
        /// </summary>
        public float Reach;

        public static StaticEntityPlacementRuleData CreateAnySubmergedSeabed()
        {
            return new StaticEntityPlacementRuleData { AnySubmergedSeabed = true };
        }
    }

    /// <summary>Shared suitability math, used by availability checks and spawn maps alike.</summary>
    public static class StaticEntityPlacementMath
    {
        public const float SlopeFadeDegrees = 5.0f;
        public const float MinimumCellWeight = 0.01f;

        public static float DepthWeight(in StaticEntityPlacementRuleData rules, float depth)
        {
            if (depth <= 0.0f)
            {
                return 0.0f;
            }
            if (rules.AnySubmergedSeabed)
            {
                return 1.0f;
            }

            // Each limit fades over a band proportional to its own depth, so tolerance grows with depth.
            float halfRange = (rules.MaxDepth - rules.MinDepth) * 0.5f;
            float lower = 1.0f;
            if (rules.MinDepth > 0.0f)
            {
                float lowerFade = math.min(math.clamp(rules.MinDepth * 0.2f, 0.5f, 10.0f), halfRange);
                lower = math.smoothstep(rules.MinDepth, rules.MinDepth + lowerFade, depth);
            }
            float upperFade = math.min(math.clamp(rules.MaxDepth * 0.1f, 0.5f, 10.0f), halfRange);
            float upper = 1.0f - math.smoothstep(rules.MaxDepth - upperFade, rules.MaxDepth, depth);
            return lower * upper;
        }

        public static float SlopeWeight(in StaticEntityPlacementRuleData rules, float slopeDegrees)
        {
            if (rules.AnySubmergedSeabed)
            {
                return 1.0f;
            }

            float fade = math.min(SlopeFadeDegrees, (rules.MaxSlope - rules.MinSlope) * 0.5f);
            float lower = 1.0f;
            if (rules.MinSlope > 0.0f)
            {
                lower = math.smoothstep(rules.MinSlope, rules.MinSlope + fade, slopeDegrees);
            }
            float upper = 1.0f;
            if (rules.MaxSlope < 90.0f)
            {
                upper = 1.0f - math.smoothstep(rules.MaxSlope - fade, rules.MaxSlope, slopeDegrees);
            }
            return lower * upper;
        }

        public static float SubstrateWeight(in StaticEntityPlacementRuleData rules, float4 coverage)
        {
            if (rules.AnySubmergedSeabed)
            {
                return 1.0f;
            }
            return math.saturate(math.dot(coverage, rules.Substrate));
        }

        /// <summary>Horizontal distance from a point to a square [min, max] on both axes, zero inside it.</summary>
        public static float DistanceOutside(float x, float z, float min, float max)
        {
            float outsideX = math.max(0.0f, math.max(min - x, x - max));
            float outsideZ = math.max(0.0f, math.max(min - z, z - max));
            return math.sqrt(outsideX * outsideX + outsideZ * outsideZ);
        }

        /// <summary>Patch-noise acceptance weight; patchiness 0 gives an even spread, 1 gives distinct patches.</summary>
        public static float PatchWeight(float3 noiseOffset, float patchSize, float patchiness, float worldX, float worldZ)
        {
            float noiseValue = noise.snoise(new float3(
                worldX / patchSize + noiseOffset.x,
                worldZ / patchSize + noiseOffset.z,
                noiseOffset.y));
            return math.lerp(1.0f, math.saturate(noiseValue + 0.5f), patchiness);
        }
    }

    /// <summary>Totals of one rule evaluation over the playable tile of a location's placement field.</summary>
    public readonly struct StaticEntityPlacementSummary
    {
        public readonly float SuitableArea;
        public readonly bool DepthMatches;
        public readonly bool DepthAndSubstrateMatch;

        public StaticEntityPlacementSummary(float suitableArea, bool depthMatches, bool depthAndSubstrateMatch)
        {
            SuitableArea = suitableArea;
            DepthMatches = depthMatches;
            DepthAndSubstrateMatch = depthAndSubstrateMatch;
        }
    }

    /// <summary>
    /// Cumulative suitability over the field cells of one rule set. Spawning samples it directly, so every
    /// site lands on a suitable cell without rejection loops or fallback piles.
    /// The blob holds Resolution * Resolution row-local running sums (each row restarts at zero) followed by
    /// Resolution running totals of whole rows. Two short sums keep float precision for small weights on large
    /// fields, where one running total over every cell would round them away.
    /// </summary>
    public readonly struct StaticEntityPlacementMap
    {
        public readonly BlobAssetReference<FloatBlob> CumulativeWeights;
        /// <summary>Field cells per side.</summary>
        public readonly int Resolution;
        /// <summary>Weight of every cell the rules reach, including the surrounding tiles.</summary>
        public readonly float TotalWeight;
        /// <summary>Weight of the playable tile's cells only; the requested population lives here.</summary>
        public readonly float PlayableWeight;
        public readonly StaticEntityPlacementSummary Summary;

        public StaticEntityPlacementMap(
            BlobAssetReference<FloatBlob> cumulativeWeights,
            int resolution,
            float totalWeight,
            float playableWeight,
            StaticEntityPlacementSummary summary)
        {
            CumulativeWeights = cumulativeWeights;
            Resolution = resolution;
            TotalWeight = totalWeight;
            PlayableWeight = playableWeight;
            Summary = summary;
        }

        /// <summary>
        /// Sites per requested population so the surrounding tiles get the playable tile's density, at least 1.
        /// </summary>
        public float SiteCountScale
        {
            get
            {
                Debug.Assert(PlayableWeight > 0.0f, "Only a map with playable seabed has a site density to continue.");
                return math.max(1.0f, TotalWeight / PlayableWeight);
            }
        }

        /// <summary>Weight of one cell, indexed z * Resolution + x.</summary>
        public float GetCellWeight(int index)
        {
            ref BlobArray<float> values = ref CumulativeWeights.Value.Values;
            Debug.Assert(values.Length == Resolution * Resolution + Resolution, "The placement map layout does not match its resolution.");
            if (index % Resolution == 0)
            {
                return values[index];
            }
            return values[index] - values[index - 1];
        }

        /// <summary>
        /// Cell whose weight range holds target, a value in [0, total weight). Shared by spawning jobs and validation.
        /// </summary>
        public static int SampleCell(ref BlobArray<float> values, int resolution, float target)
        {
            int cellCount = resolution * resolution;
            int low = 0;
            int high = resolution - 1;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (values[cellCount + middle] > target)
                {
                    high = middle;
                }
                else
                {
                    low = middle + 1;
                }
            }
            int row = low;
            float rowStart = 0.0f;
            if (row > 0)
            {
                rowStart = values[cellCount + row - 1];
            }
            int rowFirst = row * resolution;
            int rowLast = rowFirst + resolution - 1;
            // Row totals and row-local sums are added in different orders, so keep the remainder inside this row.
            float local = math.clamp(target - rowStart, 0.0f, values[rowLast] * 0.99999f);
            low = rowFirst;
            high = rowLast;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (values[middle] > local)
                {
                    high = middle;
                }
                else
                {
                    low = middle + 1;
                }
            }
            return low;
        }
    }

    /// <summary>Result shown in the species list: available, or the main reason nothing can spawn here.</summary>
    public readonly struct StaticSpeciesAvailability
    {
        public readonly bool IsAvailable;
        public readonly string Reason;

        private StaticSpeciesAvailability(bool isAvailable, string reason)
        {
            IsAvailable = isAvailable;
            Reason = reason;
        }

        public static StaticSpeciesAvailability Available()
        {
            return new StaticSpeciesAvailability(true, string.Empty);
        }

        public static StaticSpeciesAvailability Unavailable(string reason)
        {
            Debug.Assert(!string.IsNullOrEmpty(reason), "Unavailable species require a reason for the species list.");
            return new StaticSpeciesAvailability(false, reason);
        }
    }


    /// <summary>
    /// The terrain static species may grow on: a square, odd-sized grid of equally sized tiles with the playable
    /// tile (the location's main terrain, where the camera stays) at its centre. Handmade locations use their main
    /// terrain alone. Procedural locations add the ring of detailed tiles around it, so seabed species continue past
    /// the playable tile's edge instead of stopping in a straight line. Heights of all tiles are joined into one
    /// heightmap, so slopes and spawn heights have no seams at tile borders.
    /// </summary>
    public sealed class StaticEntityPlacementArea
    {
        /// <summary>Tiles indexed [x, z], x growing east and z north.</summary>
        public readonly TerrainData[,] Tiles;
        public readonly int TilesPerSide;
        public readonly float TileSize;
        public readonly float VerticalSize;
        /// <summary>South-west corner of the whole area; Y is the shared terrain base height.</summary>
        public readonly Vector3 Origin;
        /// <summary>Samples per side of the joined heightmap.</summary>
        public readonly int HeightmapResolution;
        /// <summary>Joined normalized heights, indexed z * HeightmapResolution + x.</summary>
        public readonly float[] NormalizedHeights;

        public float Size
        {
            get { return TileSize * TilesPerSide; }
        }

        private StaticEntityPlacementArea(TerrainData[,] tiles, Vector3 origin)
        {
            TilesPerSide = tiles.GetLength(0);
            Debug.Assert(TilesPerSide == tiles.GetLength(1) && TilesPerSide % 2 == 1,
                "Static placement needs a square, odd-sized tile grid with the playable tile at its centre.");
            TerrainData playable = tiles[TilesPerSide / 2, TilesPerSide / 2];
            Debug.Assert(playable != null, "Static placement requires the playable terrain.");
            Debug.Assert(Mathf.Approximately(playable.size.x, playable.size.z), "Static placement assumes square terrain.");
            Tiles = tiles;
            TileSize = playable.size.x;
            VerticalSize = playable.size.y;
            Origin = origin;
            int tileResolution = playable.heightmapResolution;
            int tileStride = tileResolution - 1;
            HeightmapResolution = tileStride * TilesPerSide + 1;
            NormalizedHeights = new float[HeightmapResolution * HeightmapResolution];
            for (int tileZ = 0; tileZ < TilesPerSide; tileZ++)
            {
                for (int tileX = 0; tileX < TilesPerSide; tileX++)
                {
                    TerrainData tile = tiles[tileX, tileZ];
                    Debug.Assert(tile != null, "Static placement requires every tile of its grid.");
                    Debug.Assert(tile.heightmapResolution == tileResolution && tile.size == playable.size,
                        "Static placement tiles must share the playable tile's size and heightmap resolution.");
                    // Neighbouring tiles share their border samples, so later tiles may overwrite them unchanged.
                    float[,] heights = tile.GetHeights(0, 0, tileResolution, tileResolution);
                    for (int z = 0; z < tileResolution; z++)
                    {
                        int row = (tileZ * tileStride + z) * HeightmapResolution + tileX * tileStride;
                        for (int x = 0; x < tileResolution; x++)
                        {
                            NormalizedHeights[row + x] = heights[z, x];
                        }
                    }
                }
            }
        }

        /// <summary>Area of one terrain without neighbours, such as a handmade location or an editor test seabed.</summary>
        public static StaticEntityPlacementArea FromTerrainData(TerrainData terrainData, Vector3 position)
        {
            Debug.Assert(terrainData != null, "A placement area requires TerrainData.");
            return new StaticEntityPlacementArea(new TerrainData[,] { { terrainData } }, position);
        }

        /// <summary>Area of a terrain grid indexed [x, z] whose tiles touch edge to edge on one base height.</summary>
        public static StaticEntityPlacementArea FromTerrains(Terrain[,] terrains)
        {
            Debug.Assert(terrains != null && terrains.Length > 0, "A placement area requires terrains.");
            int tilesPerSide = terrains.GetLength(0);
            TerrainData[,] tiles = new TerrainData[tilesPerSide, terrains.GetLength(1)];
            Vector3 origin = terrains[0, 0].transform.position;
            for (int tileZ = 0; tileZ < terrains.GetLength(1); tileZ++)
            {
                for (int tileX = 0; tileX < tilesPerSide; tileX++)
                {
                    Terrain terrain = terrains[tileX, tileZ];
                    Debug.Assert(terrain != null && terrain.terrainData != null, "Static placement requires every terrain tile.");
                    float tileSize = terrain.terrainData.size.x;
                    Vector3 expected = origin + new Vector3(tileX * tileSize, 0.0f, tileZ * tileSize);
                    Debug.Assert((terrain.transform.position - expected).sqrMagnitude < 0.0001f,
                        "Static placement tiles must touch edge to edge on one base height.");
                    tiles[tileX, tileZ] = terrain.terrainData;
                }
            }
            return new StaticEntityPlacementArea(tiles, origin);
        }
    }

    /// <summary>
    /// Location-wide seabed description over a placement area: depth below the water surface, slope, exposed
    /// material coverage from terrain layers, and an optional authored placement mask. Static species rules are
    /// evaluated against it for availability (playable tile only) and spawning (playable tile plus as much of the
    /// surrounding tiles as the species' streaming distance reaches).
    /// </summary>
    public sealed class StaticEntityPlacementField : IDisposable
    {
        public const float TargetCellSizeMetres = 0.5f;
        public const int MinimumResolution = 64;
        public const int MaximumResolution = 512;
        /// <summary>Weighted area below which a species is reported as having no habitat here.</summary>
        public const float MinimumSuitableAreaSquareMetres = 1.0f;

        /// <summary>Cells per side of the whole area.</summary>
        public int Resolution { get; }
        public float CellSize { get; }
        /// <summary>South-west corner of the whole area.</summary>
        public float3 Origin { get; }
        public float Size { get; }
        /// <summary>First cell (in x and z) of the playable tile.</summary>
        public int PlayableCellStart { get; }
        /// <summary>Cells per side of the playable tile.</summary>
        public int PlayableResolution { get; }
        /// <summary>Shallowest and deepest submerged seabed of the playable tile.</summary>
        public float MinimumSubmergedDepth { get; private set; }
        public float MaximumSubmergedDepth { get; private set; }

        private NativeArray<float> depth;
        private NativeArray<float> slope;
        private NativeArray<float> mask;
        private NativeArray<float4> coverage;

        private StaticEntityPlacementField(int cellsPerTile, int tilesPerSide, float3 origin, float tileSize)
        {
            Resolution = cellsPerTile * tilesPerSide;
            PlayableResolution = cellsPerTile;
            PlayableCellStart = cellsPerTile * (tilesPerSide / 2);
            Origin = origin;
            Size = tileSize * tilesPerSide;
            CellSize = tileSize / cellsPerTile;
            int count = Resolution * Resolution;
            depth = new NativeArray<float>(count, Allocator.Persistent);
            slope = new NativeArray<float>(count, Allocator.Persistent);
            mask = new NativeArray<float>(count, Allocator.Persistent);
            coverage = new NativeArray<float4>(count, Allocator.Persistent);
            MinimumSubmergedDepth = float.PositiveInfinity;
            MaximumSubmergedDepth = 0.0f;
        }

        /// <param name="placementMasks">Readable authored masks over the playable tile; their green channels are combined by maximum.</param>
        public static StaticEntityPlacementField Build(
            StaticEntityPlacementArea area,
            IReadOnlyList<Texture2D> placementMasks,
            SeabedMaterialCatalog materialCatalog,
            string locationName)
        {
            Debug.Assert(area != null, "A placement field requires a placement area.");
            Debug.Assert(materialCatalog != null, "A placement field requires the seabed material catalog.");
            Debug.Assert(placementMasks == null || placementMasks.Count == 0 || area.TilesPerSide == 1,
                "Authored placement masks cover the main terrain only, so they cannot be combined with surrounding tiles.");

            int cellsPerTile = Mathf.Clamp(Mathf.RoundToInt(area.TileSize / TargetCellSizeMetres), MinimumResolution, MaximumResolution);
            StaticEntityPlacementField field = new StaticEntityPlacementField(cellsPerTile, area.TilesPerSide, area.Origin, area.TileSize);
            field.FillGeometry(area);
            for (int tileZ = 0; tileZ < area.TilesPerSide; tileZ++)
            {
                for (int tileX = 0; tileX < area.TilesPerSide; tileX++)
                {
                    field.FillCoverage(area.Tiles[tileX, tileZ], tileX * cellsPerTile, tileZ * cellsPerTile, cellsPerTile,
                        materialCatalog, locationName);
                }
            }
            field.FillMask(placementMasks, locationName);

            int playableEnd = field.PlayableCellStart + field.PlayableResolution;
            for (int z = field.PlayableCellStart; z < playableEnd; z++)
            {
                for (int x = field.PlayableCellStart; x < playableEnd; x++)
                {
                    int i = z * field.Resolution + x;
                    if (field.mask[i] > 0.0f && field.depth[i] > 0.0f)
                    {
                        field.MinimumSubmergedDepth = math.min(field.MinimumSubmergedDepth, field.depth[i]);
                        field.MaximumSubmergedDepth = math.max(field.MaximumSubmergedDepth, field.depth[i]);
                    }
                }
            }
            return field;
        }

        private void FillGeometry(StaticEntityPlacementArea area)
        {
            NativeArray<float> heights = new NativeArray<float>(area.NormalizedHeights, Allocator.TempJob);
            new FillStaticPlacementGeometryJob
            {
                Heights = heights,
                HeightmapResolution = area.HeightmapResolution,
                AreaSize = Size,
                OriginY = Origin.y,
                VerticalSize = area.VerticalSize,
                Resolution = Resolution,
                CellSize = CellSize,
                Depth = depth,
                Slope = slope
            }.Schedule(depth.Length, 1024).Complete();
            heights.Dispose();
        }

        private void FillCoverage(
            TerrainData terrainData,
            int firstCellX,
            int firstCellZ,
            int cellsPerTile,
            SeabedMaterialCatalog materialCatalog,
            string locationName)
        {
            TerrainLayer[] layers = terrainData.terrainLayers;
            if (layers == null || layers.Length == 0)
            {
                Debug.LogError("[StaticEntityPlacementField] " + locationName + " terrain '" + terrainData.name +
                               "' has no terrain layers, so no seabed material is known. Species with material needs cannot spawn there.");
                return;
            }

            int[] layerMaterials = new int[layers.Length];
            for (int layer = 0; layer < layers.Length; layer++)
            {
                if (materialCatalog.TryGetMaterial(layers[layer], out SeabedMaterial material))
                {
                    layerMaterials[layer] = (int)material;
                }
                else
                {
                    layerMaterials[layer] = -1;
                    string layerName = "<missing>";
                    if (layers[layer] != null)
                    {
                        layerName = layers[layer].name;
                    }
                    Debug.LogError("[StaticEntityPlacementField] Terrain layer '" + layerName + "' in " + locationName +
                                   " has no seabed material in SeabedMaterialCatalog; its painted area counts as no material. " +
                                   "Run Tools > OceanViz > Rebuild Seabed Material Catalog after adding it there.");
                }
            }

            int alphamapResolution = terrainData.alphamapResolution;
            float[,,] alphamaps = terrainData.GetAlphamaps(0, 0, alphamapResolution, alphamapResolution);
            NativeArray<float4> texels = new NativeArray<float4>(alphamapResolution * alphamapResolution, Allocator.TempJob);
            for (int z = 0; z < alphamapResolution; z++)
            {
                for (int x = 0; x < alphamapResolution; x++)
                {
                    float4 materials = float4.zero;
                    for (int layer = 0; layer < layers.Length; layer++)
                    {
                        if (layerMaterials[layer] >= 0)
                        {
                            materials[layerMaterials[layer]] += alphamaps[z, x, layer];
                        }
                    }
                    texels[z * alphamapResolution + x] = materials;
                }
            }

            new FillStaticPlacementCoverageJob
            {
                Texels = texels,
                AlphamapResolution = alphamapResolution,
                CellsPerTile = cellsPerTile,
                FirstCellX = firstCellX,
                FirstCellZ = firstCellZ,
                Resolution = Resolution,
                Coverage = coverage
            }.Schedule(cellsPerTile * cellsPerTile, 1024).Complete();
            texels.Dispose();
        }

        private void FillMask(IReadOnlyList<Texture2D> placementMasks, string locationName)
        {
            if (placementMasks == null || placementMasks.Count == 0)
            {
                for (int i = 0; i < mask.Length; i++)
                {
                    mask[i] = 1.0f;
                }
                return;
            }

            // Build asserts that masked locations have only the playable tile, so mask pixels map onto every cell.
            foreach (Texture2D placementMask in placementMasks)
            {
                Debug.Assert(placementMask != null, "Placement masks passed to the field must exist.");
                if (!placementMask.isReadable)
                {
                    Debug.LogError("[StaticEntityPlacementField] Placement mask '" + placementMask.name + "' in " + locationName +
                                   " is not readable and is ignored.");
                    continue;
                }

                Color32[] pixels = placementMask.GetPixels32();
                int width = placementMask.width;
                int height = placementMask.height;
                for (int z = 0; z < Resolution; z++)
                {
                    int pixelZ = Mathf.Min((int)((z + 0.5f) / Resolution * height), height - 1);
                    for (int x = 0; x < Resolution; x++)
                    {
                        int pixelX = Mathf.Min((int)((x + 0.5f) / Resolution * width), width - 1);
                        int index = z * Resolution + x;
                        mask[index] = math.max(mask[index], pixels[pixelZ * width + pixelX].g / 255.0f);
                    }
                }
            }
        }

        /// <summary>Seabed values of one field cell, indexed z * Resolution + x.</summary>
        public void GetCell(int index, out float cellDepth, out float cellSlope, out float4 cellCoverage, out float cellMask)
        {
            cellDepth = depth[index];
            cellSlope = slope[index];
            cellCoverage = coverage[index];
            cellMask = mask[index];
        }

        /// <summary>Horizontal distance from a world position to the playable tile, zero inside it.</summary>
        public float DistanceToPlayableTile(float worldX, float worldZ)
        {
            float playableMin = PlayableCellStart * CellSize;
            float playableMax = (PlayableCellStart + PlayableResolution) * CellSize;
            return StaticEntityPlacementMath.DistanceOutside(worldX - Origin.x, worldZ - Origin.z, playableMin, playableMax);
        }

        /// <summary>Availability totals over the playable tile.</summary>
        public StaticEntityPlacementSummary Summarize(in StaticEntityPlacementRuleData rules)
        {
            StaticEntityPlacementRuleData playableRules = rules;
            playableRules.Reach = 0.0f;
            NativeArray<float> cumulative = new NativeArray<float>(0, Allocator.TempJob);
            StaticEntityPlacementSummary summary = Evaluate(playableRules, cumulative, out float _, out float _);
            cumulative.Dispose();
            return summary;
        }

        /// <summary>Builds a persistent cumulative-weight blob. The caller owns and disposes the blob.</summary>
        public StaticEntityPlacementMap BuildMap(in StaticEntityPlacementRuleData rules)
        {
            NativeArray<float> cumulative = new NativeArray<float>(depth.Length + Resolution, Allocator.TempJob);
            StaticEntityPlacementSummary summary = Evaluate(rules, cumulative, out float totalWeight, out float playableWeight);
            BlobAssetReference<FloatBlob> blob;
            using (BlobBuilder builder = new BlobBuilder(Allocator.Temp))
            {
                ref FloatBlob root = ref builder.ConstructRoot<FloatBlob>();
                BlobBuilderArray<float> values = builder.Allocate(ref root.Values, cumulative.Length);
                for (int i = 0; i < cumulative.Length; i++)
                {
                    values[i] = cumulative[i];
                }
                blob = builder.CreateBlobAssetReference<FloatBlob>(Allocator.Persistent);
            }
            cumulative.Dispose();
            return new StaticEntityPlacementMap(blob, Resolution, totalWeight, playableWeight, summary);
        }

        private StaticEntityPlacementSummary Evaluate(
            in StaticEntityPlacementRuleData rules,
            NativeArray<float> cumulative,
            out float totalWeight,
            out float playableWeight)
        {
            Debug.Assert(depth.IsCreated, "A disposed placement field cannot be evaluated.");
            Debug.Assert(rules.Reach >= 0.0f, "Placement reach cannot be negative.");
            int count = depth.Length;
            NativeArray<float> weights = new NativeArray<float>(count, Allocator.TempJob);
            NativeArray<byte> matches = new NativeArray<byte>(count, Allocator.TempJob);
            NativeArray<float> totals = new NativeArray<float>(4, Allocator.TempJob);
            JobHandle evaluate = new EvaluateStaticPlacementJob
            {
                Rules = rules,
                Resolution = Resolution,
                CellSize = CellSize,
                PlayableMin = PlayableCellStart * CellSize,
                PlayableMax = (PlayableCellStart + PlayableResolution) * CellSize,
                Depth = depth,
                Slope = slope,
                Mask = mask,
                Coverage = coverage,
                Weights = weights,
                Matches = matches
            }.Schedule(count, 1024);
            new SummarizeStaticPlacementJob
            {
                Resolution = Resolution,
                Weights = weights,
                Matches = matches,
                Cumulative = cumulative,
                Totals = totals
            }.Schedule(evaluate).Complete();

            playableWeight = totals[0];
            totalWeight = totals[3];
            StaticEntityPlacementSummary summary = new StaticEntityPlacementSummary(
                totals[0] * CellSize * CellSize,
                totals[1] > 0.0f,
                totals[2] > 0.0f);
            weights.Dispose();
            matches.Dispose();
            totals.Dispose();
            return summary;
        }

        /// <summary>Main reason a defined rule set has too little suitable seabed on the playable tile.</summary>
        public string DescribeMissingHabitat(StaticEntityPlacementRules rules, StaticEntityPlacementSummary summary)
        {
            Debug.Assert(summary.SuitableArea < MinimumSuitableAreaSquareMetres, "Only unavailable species need a missing-habitat reason.");
            if (!summary.DepthMatches)
            {
                if (MaximumSubmergedDepth <= 0.0f)
                {
                    return "no submerged seabed";
                }
                if (MinimumSubmergedDepth >= rules.maxDepth)
                {
                    return "too deep here";
                }
                if (MaximumSubmergedDepth <= rules.minDepth)
                {
                    return "too shallow here";
                }
                return "no suitable depth here";
            }
            if (!summary.DepthAndSubstrateMatch)
            {
                return "no " + rules.DescribePreferredMaterials() + " at a suitable depth";
            }
            if (rules.minSlope > 0.0f)
            {
                return "no steep enough ground";
            }
            return "no flat enough ground";
        }

        public void Dispose()
        {
            if (depth.IsCreated) depth.Dispose();
            if (slope.IsCreated) slope.Dispose();
            if (mask.IsCreated) mask.Dispose();
            if (coverage.IsCreated) coverage.Dispose();
        }
    }

    /// <summary>Depth and slope of every field cell from the area's joined heightmap.</summary>
    [BurstCompile]
    internal struct FillStaticPlacementGeometryJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<float> Heights;
        public int HeightmapResolution;
        public float AreaSize;
        public float OriginY;
        public float VerticalSize;
        public int Resolution;
        public float CellSize;
        [WriteOnly] public NativeArray<float> Depth;
        [WriteOnly] public NativeArray<float> Slope;

        public void Execute(int index)
        {
            int x = index % Resolution;
            int z = index / Resolution;
            float localX = (x + 0.5f) * CellSize;
            float localZ = (z + 0.5f) * CellSize;
            // Central differences one cell either side, one-sided at the area edge, divided by the actual span.
            float west = math.max(0.0f, localX - CellSize);
            float east = math.min(AreaSize, localX + CellSize);
            float south = math.max(0.0f, localZ - CellSize);
            float north = math.min(AreaSize, localZ + CellSize);
            float dx = (SampleHeight(east, localZ) - SampleHeight(west, localZ)) / (east - west);
            float dz = (SampleHeight(localX, north) - SampleHeight(localX, south)) / (north - south);
            Depth[index] = -(OriginY + SampleHeight(localX, localZ));
            Slope[index] = math.degrees(math.atan(math.sqrt(dx * dx + dz * dz)));
        }

        /// <summary>Bilinear terrain height in metres above the area origin.</summary>
        private float SampleHeight(float localX, float localZ)
        {
            float sampleX = localX / AreaSize * (HeightmapResolution - 1);
            float sampleZ = localZ / AreaSize * (HeightmapResolution - 1);
            int x0 = math.min((int)sampleX, HeightmapResolution - 1);
            int z0 = math.min((int)sampleZ, HeightmapResolution - 1);
            int x1 = math.min(x0 + 1, HeightmapResolution - 1);
            int z1 = math.min(z0 + 1, HeightmapResolution - 1);
            float tx = sampleX - x0;
            float tz = sampleZ - z0;
            float h0 = math.lerp(Heights[z0 * HeightmapResolution + x0], Heights[z0 * HeightmapResolution + x1], tx);
            float h1 = math.lerp(Heights[z1 * HeightmapResolution + x0], Heights[z1 * HeightmapResolution + x1], tx);
            return math.lerp(h0, h1, tz) * VerticalSize;
        }
    }

    /// <summary>Normalized material coverage of one tile's cells, bilinear between its alphamap texels.</summary>
    [BurstCompile]
    internal struct FillStaticPlacementCoverageJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<float4> Texels;
        public int AlphamapResolution;
        public int CellsPerTile;
        public int FirstCellX;
        public int FirstCellZ;
        public int Resolution;
        [NativeDisableParallelForRestriction] [WriteOnly] public NativeArray<float4> Coverage;

        public void Execute(int index)
        {
            int localX = index % CellsPerTile;
            int localZ = index / CellsPerTile;
            float u = (localX + 0.5f) / CellsPerTile * (AlphamapResolution - 1);
            float v = (localZ + 0.5f) / CellsPerTile * (AlphamapResolution - 1);
            int x0 = math.min((int)u, AlphamapResolution - 1);
            int z0 = math.min((int)v, AlphamapResolution - 1);
            int x1 = math.min(x0 + 1, AlphamapResolution - 1);
            int z1 = math.min(z0 + 1, AlphamapResolution - 1);
            float tx = u - x0;
            float tz = v - z0;
            float4 materials = math.lerp(
                math.lerp(Texels[z0 * AlphamapResolution + x0], Texels[z0 * AlphamapResolution + x1], tx),
                math.lerp(Texels[z1 * AlphamapResolution + x0], Texels[z1 * AlphamapResolution + x1], tx),
                tz);
            float total = math.csum(materials);
            if (total > 0.0f)
            {
                materials /= total;
            }
            Coverage[(FirstCellZ + localZ) * Resolution + FirstCellX + localX] = materials;
        }
    }

    [BurstCompile]
    internal struct EvaluateStaticPlacementJob : IJobParallelFor
    {
        public const byte DepthMatch = 1;
        public const byte MaterialMatch = 2;
        public const byte Playable = 4;

        public StaticEntityPlacementRuleData Rules;
        public int Resolution;
        public float CellSize;
        /// <summary>Playable tile bounds in metres from the area origin, equal on both axes.</summary>
        public float PlayableMin;
        public float PlayableMax;
        [ReadOnly] public NativeArray<float> Depth;
        [ReadOnly] public NativeArray<float> Slope;
        [ReadOnly] public NativeArray<float> Mask;
        [ReadOnly] public NativeArray<float4> Coverage;
        [WriteOnly] public NativeArray<float> Weights;
        [WriteOnly] public NativeArray<byte> Matches;

        public void Execute(int index)
        {
            float centreX = (index % Resolution + 0.5f) * CellSize;
            float centreZ = (index / Resolution + 0.5f) * CellSize;
            float distance = StaticEntityPlacementMath.DistanceOutside(centreX, centreZ, PlayableMin, PlayableMax);
            if (distance > Rules.Reach)
            {
                Matches[index] = 0;
                Weights[index] = 0.0f;
                return;
            }

            float depthWeight = Mask[index] * StaticEntityPlacementMath.DepthWeight(Rules, Depth[index]);
            float materialWeight = depthWeight * StaticEntityPlacementMath.SubstrateWeight(Rules, Coverage[index]);
            float weight = materialWeight * StaticEntityPlacementMath.SlopeWeight(Rules, Slope[index]);
            byte match = 0;
            if (distance <= 0.0f)
            {
                match |= Playable;
            }
            if (depthWeight >= StaticEntityPlacementMath.MinimumCellWeight)
            {
                match |= DepthMatch;
            }
            if (materialWeight >= StaticEntityPlacementMath.MinimumCellWeight)
            {
                match |= MaterialMatch;
            }
            Matches[index] = match;
            if (weight < StaticEntityPlacementMath.MinimumCellWeight)
            {
                weight = 0.0f;
            }
            Weights[index] = weight;
        }
    }

    /// <summary>
    /// Sums the evaluated weights. The cumulative map is stored per row (see StaticEntityPlacementMap) so float
    /// precision holds for small weights even on large fields.
    /// </summary>
    [BurstCompile]
    internal struct SummarizeStaticPlacementJob : IJob
    {
        public int Resolution;
        [ReadOnly] public NativeArray<float> Weights;
        [ReadOnly] public NativeArray<byte> Matches;
        /// <summary>Optional map values (Resolution * Resolution + Resolution); pass an empty array to only summarize.</summary>
        public NativeArray<float> Cumulative;
        /// <summary>
        /// [0] playable tile weight, [1] playable cells with a depth match, [2] playable cells with a depth and
        /// material match, [3] total weight over every reached cell.
        /// </summary>
        public NativeArray<float> Totals;

        public void Execute()
        {
            int cellCount = Resolution * Resolution;
            bool writeCumulative = Cumulative.Length == cellCount + Resolution;
            double total = 0.0;
            double playable = 0.0;
            float depthMatches = 0.0f;
            float materialMatches = 0.0f;
            for (int row = 0; row < Resolution; row++)
            {
                float rowSum = 0.0f;
                for (int column = 0; column < Resolution; column++)
                {
                    int i = row * Resolution + column;
                    rowSum += Weights[i];
                    if (writeCumulative)
                    {
                        Cumulative[i] = rowSum;
                    }
                    byte match = Matches[i];
                    if ((match & EvaluateStaticPlacementJob.Playable) == 0)
                    {
                        continue;
                    }
                    playable += Weights[i];
                    if ((match & EvaluateStaticPlacementJob.DepthMatch) != 0)
                    {
                        depthMatches += 1.0f;
                    }
                    if ((match & EvaluateStaticPlacementJob.MaterialMatch) != 0)
                    {
                        materialMatches += 1.0f;
                    }
                }
                total += rowSum;
                if (writeCumulative)
                {
                    Cumulative[cellCount + row] = (float)total;
                }
            }
            Totals[0] = (float)playable;
            Totals[1] = depthMatches;
            Totals[2] = materialMatches;
            Totals[3] = (float)total;
        }
    }
}
