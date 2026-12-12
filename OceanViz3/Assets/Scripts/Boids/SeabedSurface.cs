using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// A location's seabed heightfield in the form boids sample it: seabed-bound species walk on it and
    /// open-water species keep above it. Each location owns one. Applying it replaces the world's single
    /// SeabedSurfaceData with freshly built blobs, so locations never share or leave behind blob memory.
    /// </summary>
    public sealed class SeabedSurface
    {
        private readonly float[,] normalizedHeights;
        private readonly Vector3 offset;
        private readonly Vector3 size;

        /// <param name="normalizedHeights">Heights indexed [z, x], 0 at offset.y and 1 at offset.y + size.y.</param>
        /// <param name="offset">World position of the heightfield's minimum corner.</param>
        /// <param name="size">World extent covered by the heightfield.</param>
        public SeabedSurface(float[,] normalizedHeights, Vector3 offset, Vector3 size)
        {
            Debug.Assert(normalizedHeights != null, "A seabed surface requires heights.");
            Debug.Assert(normalizedHeights.GetLength(0) >= 2 && normalizedHeights.GetLength(1) >= 2,
                "A seabed surface requires at least two samples per side.");
            Debug.Assert(size.x > 0.0f && size.y > 0.0f && size.z > 0.0f, "A seabed surface requires a positive size.");
            this.normalizedHeights = normalizedHeights;
            this.offset = offset;
            this.size = size;
        }

        public static SeabedSurface FromTerrain(Terrain terrain)
        {
            Debug.Assert(terrain != null, "A seabed surface requires a terrain.");
            TerrainData terrainData = terrain.terrainData;
            int resolution = terrainData.heightmapResolution;
            return new SeabedSurface(terrainData.GetHeights(0, 0, resolution, resolution),
                terrain.transform.position, terrainData.size);
        }

        /// <summary>Makes this surface the one boids use. Waits for running boid jobs that read the previous one.</summary>
        public void Apply(EntityManager entityManager)
        {
            SeabedSurfaceData data = BuildData();
            entityManager.CompleteAllTrackedJobs();
            EntityQuery query = entityManager.CreateEntityQuery(typeof(SeabedSurfaceData));
            int count = query.CalculateEntityCount();
            Debug.Assert(count <= 1, "The world must hold at most one SeabedSurfaceData.");
            if (count == 1)
            {
                Entity entity = query.GetSingletonEntity();
                SeabedSurfaceData previous = entityManager.GetComponentData<SeabedSurfaceData>(entity);
                if (previous.HeightmapDataBlobRef.IsCreated) previous.HeightmapDataBlobRef.Dispose();
                if (previous.NormalDataBlobRef.IsCreated) previous.NormalDataBlobRef.Dispose();
                entityManager.SetComponentData(entity, data);
            }
            else
            {
                Entity entity = entityManager.CreateEntity();
                entityManager.SetName(entity, "SeabedSurface");
                entityManager.AddComponentData(entity, data);
            }
            query.Dispose();
        }

        private SeabedSurfaceData BuildData()
        {
            int height = normalizedHeights.GetLength(0);
            int width = normalizedHeights.GetLength(1);
            BlobAssetReference<FloatBlob> heightmapBlobRef;
            BlobAssetReference<Float3Blob> normalBlobRef;

            using (BlobBuilder blobBuilder = new BlobBuilder(Allocator.Temp))
            {
                ref FloatBlob heightmapBlobAsset = ref blobBuilder.ConstructRoot<FloatBlob>();
                BlobBuilderArray<float> heights = blobBuilder.Allocate(ref heightmapBlobAsset.Values, width * height);
                for (int z = 0; z < height; z++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        heights[z * width + x] = normalizedHeights[z, x];
                    }
                }
                heightmapBlobRef = blobBuilder.CreateBlobAssetReference<FloatBlob>(Allocator.Persistent);
            }

            using (BlobBuilder blobBuilder = new BlobBuilder(Allocator.Temp))
            {
                ref Float3Blob normalBlobAsset = ref blobBuilder.ConstructRoot<Float3Blob>();
                BlobBuilderArray<float3> normals = blobBuilder.Allocate(ref normalBlobAsset.Values, width * height);
                float cellSizeX = size.x / (width - 1);
                float cellSizeZ = size.z / (height - 1);
                for (int z = 0; z < height; z++)
                {
                    int backZ = math.max(z - 1, 0);
                    int forwardZ = math.min(z + 1, height - 1);
                    for (int x = 0; x < width; x++)
                    {
                        int leftX = math.max(x - 1, 0);
                        int rightX = math.min(x + 1, width - 1);
                        float slopeX = (normalizedHeights[z, rightX] - normalizedHeights[z, leftX]) * size.y / (cellSizeX * (rightX - leftX));
                        float slopeZ = (normalizedHeights[forwardZ, x] - normalizedHeights[backZ, x]) * size.y / (cellSizeZ * (forwardZ - backZ));
                        normals[z * width + x] = math.normalizesafe(new float3(-slopeX, 1.0f, -slopeZ), math.up());
                    }
                }
                normalBlobRef = blobBuilder.CreateBlobAssetReference<Float3Blob>(Allocator.Persistent);
            }

            return new SeabedSurfaceData
            {
                TerrainSizeX = size.x,
                TerrainSizeY = size.y,
                TerrainSizeZ = size.z,
                TerrainOffsetX = offset.x,
                TerrainOffsetY = offset.y,
                TerrainOffsetZ = offset.z,
                HeightmapDataBlobRef = heightmapBlobRef,
                NormalDataBlobRef = normalBlobRef,
                HeightmapWidth = width,
                HeightmapHeight = height
            };
        }
    }
}
