using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Stores one connected terrain heightfield in world metres before it is resampled into Unity Terrain tiles.
    /// Samples between grid points use Catmull-Rom curves: they pass through every simulated height but, unlike straight-line
    /// blending, keep the slope continuous across cells, so the simulation grid (1 m at Balanced) shows no creases or flat panels.
    /// </summary>
    public sealed class ProceduralTerrainHeightfield
    {
        private readonly float[,] baseHeights;
        private readonly float[,] finalHeights;
        private readonly float minimumWorldCoordinate;
        private readonly float cellSizeMetres;

        public ProceduralTerrainHeightfield(int resolution, float domainSizeMetres)
        {
            Debug.Assert(resolution > 1, "A procedural heightfield requires at least two samples per side.");
            Debug.Assert(domainSizeMetres > 0.0f, "A procedural heightfield requires a positive domain size.");
            Resolution = resolution;
            DomainSizeMetres = domainSizeMetres;
            minimumWorldCoordinate = -domainSizeMetres * 0.5f;
            cellSizeMetres = domainSizeMetres / (resolution - 1);
            baseHeights = new float[resolution, resolution];
            finalHeights = new float[resolution, resolution];
        }

        public int Resolution { get; }
        public float DomainSizeMetres { get; }
        public float CellSizeMetres => cellSizeMetres;
        public float MinimumWorldCoordinate => minimumWorldCoordinate;
        public float[,] BaseHeights => baseHeights;

        internal ProceduralTerrainHeightfield Copy()
        {
            ProceduralTerrainHeightfield copy = new ProceduralTerrainHeightfield(Resolution, DomainSizeMetres);
            System.Array.Copy(baseHeights, copy.baseHeights, baseHeights.Length);
            System.Array.Copy(finalHeights, copy.finalHeights, finalHeights.Length);
            return copy;
        }

        public void SetBaseHeight(int x, int z, float heightMetres)
        {
            baseHeights[z, x] = heightMetres;
            finalHeights[z, x] = heightMetres;
        }

        public void ApplyErodedHeights(float[,] erodedHeights, float coreSizeMetres, float paddingMetres)
        {
            Debug.Assert(erodedHeights != null, "Eroded heights are required.");
            Debug.Assert(erodedHeights.GetLength(0) == Resolution && erodedHeights.GetLength(1) == Resolution,
                "Eroded heightfield resolution must match its base heightfield.");
            float coreHalfSize = coreSizeMetres * 0.5f;
            for (int z = 0; z < Resolution; z++)
            {
                float worldZ = minimumWorldCoordinate + z * cellSizeMetres;
                for (int x = 0; x < Resolution; x++)
                {
                    float worldX = minimumWorldCoordinate + x * cellSizeMetres;
                    float paddingDistance = Mathf.Max(Mathf.Abs(worldX), Mathf.Abs(worldZ)) - coreHalfSize;
                    float erosionWeight = 1.0f;
                    if (paddingDistance > 0.0f)
                    {
                        float normalizedPadding = Mathf.Clamp01(paddingDistance / paddingMetres);
                        erosionWeight = 1.0f - Mathf.SmoothStep(0.0f, 1.0f, normalizedPadding);
                    }
                    float erosionDelta = erodedHeights[z, x] - baseHeights[z, x];
                    finalHeights[z, x] = baseHeights[z, x] + erosionDelta * erosionWeight;
                }
            }
        }

        public bool Contains(float worldX, float worldZ)
        {
            float maximumWorldCoordinate = -minimumWorldCoordinate;
            return worldX >= minimumWorldCoordinate && worldX <= maximumWorldCoordinate &&
                   worldZ >= minimumWorldCoordinate && worldZ <= maximumWorldCoordinate;
        }

        public float SampleHeight(float worldX, float worldZ)
        {
            Debug.Assert(Contains(worldX, worldZ), "Heightfield samples must lie inside the connected domain.");
            float sampleX = (worldX - minimumWorldCoordinate) / cellSizeMetres;
            float sampleZ = (worldZ - minimumWorldCoordinate) / cellSizeMetres;
            int x = Mathf.Clamp(Mathf.FloorToInt(sampleX), 0, Resolution - 2);
            int z = Mathf.Clamp(Mathf.FloorToInt(sampleZ), 0, Resolution - 2);
            float xProgress = sampleX - x;
            float zProgress = sampleZ - z;
            return CatmullRom(SampleRow(z - 1, x, xProgress), SampleRow(z, x, xProgress),
                SampleRow(z + 1, x, xProgress), SampleRow(z + 2, x, xProgress), zProgress);
        }

        private float SampleRow(int z, int x, float progress)
        {
            int row = Mathf.Clamp(z, 0, Resolution - 1);
            return CatmullRom(finalHeights[row, Mathf.Max(x - 1, 0)], finalHeights[row, x],
                finalHeights[row, x + 1], finalHeights[row, Mathf.Min(x + 2, Resolution - 1)], progress);
        }

        private static float CatmullRom(float before, float start, float end, float after, float progress)
        {
            return start + 0.5f * progress * (end - before + progress * (2.0f * before - 5.0f * start + 4.0f * end - after +
                progress * (3.0f * (start - end) + after - before)));
        }
    }
}
