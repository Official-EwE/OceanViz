using System;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace OceanViz3
{
    /// <summary>
    /// Component containing data for a group of static entities.
    /// Includes references to terrain and mesh habitat data.
    /// </summary>
    [Serializable]
    public struct StaticEntitiesGroupComponent : IComponentData
    {
        /// <summary>
        /// Unique identifier for this static entities group
        /// </summary>
        public int StaticEntitiesGroupId;
        
        /// <summary>
        /// Prototype entity for static entities in this group
        /// </summary>
        public Entity StaticEntityPrototype;
        
        /// <summary>
        /// Flag to indicate if the group should be destroyed
        /// </summary>
        public bool DestroyRequested;
        
        /// <summary>
        /// Requested population (the population slider): the number of sites on the playable tile and mesh habitats
        /// </summary>
        public int RequestedCount;

        /// <summary>
        /// Sites per requested entity, at least 1. Seabed species continue onto the tiles around the playable tile at
        /// the same density, which needs more sites than the requested population. Set by StaticEntityDataSetupSystem.
        /// </summary>
        public float SiteCountScale;

        /// <summary>
        /// Number of deterministic habitat sites the requested population needs, including the surrounding tiles
        /// </summary>
        public int TargetSiteCount
        {
            get { return (int)math.round(RequestedCount * (double)SiteCountScale); }
        }

        /// <summary>
        /// True after the requested population is lowered and until site trimming or generation reaches that target.
        /// Distance reconciliation cannot instantiate entities while this state is active.
        /// </summary>
        public bool PopulationReductionInProgress;
        
        /// <summary>
        /// Current number of nearby instantiated static entities in this group
        /// </summary>
        public int Count;

        /// <summary>
        /// Number of deterministic habitat spawn sites generated for this group.
        /// Sites are lightweight placement records; only sites near the camera own ECS entities.
        /// </summary>
        public int GeneratedCount;

        /// <summary>
        /// Camera position used by the current streaming scan.
        /// </summary>
        public float3 StreamingScanCameraPosition;

        /// <summary>
        /// True while spawn sites are being reconciled with camera distance, until every entity change is applied.
        /// </summary>
        public bool StreamingRefreshRequested;

        /// <summary>
        /// Index used to spread per-view shader updates over multiple updates.
        /// </summary>
        public int ShaderUpdateScanIndex;
        
        /// <summary>
        /// Number of mesh variants (model1.glb, model2.glb, ...) in the prototype's RenderMeshArray.
        /// Each spawn site picks one. Zero until StaticEntitiesGroup has loaded the meshes.
        /// </summary>
        public int MeshVariantCount;

        /// <summary>
        /// Number of mesh LOD levels loaded for this group (1 when only LOD0 exists, up to 3 with LOD1/LOD2).
        /// </summary>
        public int MeshLODCount;

        /// <summary>
        /// Effective culling distance used by the last streaming scan, so turbidity changes trigger a refresh.
        /// </summary>
        public float LastEffectiveCullingDistance;
        
        /// <summary>
        /// Number of active views
        /// </summary>
        public int ViewsCount;
        
        /// <summary>
        /// View visibility percentages (0-1 for each view)
        /// </summary>
        public float4 ViewVisibilityPercentages;
        
        /// <summary>
        /// Flag to indicate if a shader update is requested
        /// </summary>
        public bool ShaderUpdateRequested;

        /// <summary>
        /// Flag to indicate if spawn data has been prepared
        /// </summary>
        public bool SpawnDataIsReady;
        
        // Terrain-related data
        
        /// <summary>
        /// Terrain size (assume square terrain)
        /// </summary>
        public float TerrainSize;
        
        /// <summary>
        /// Terrain height
        /// </summary>
        public float TerrainHeight;
        
        /// <summary>
        /// Terrain X offset in world space
        /// </summary>
        public float TerrainOffsetX;
        
        /// <summary>
        /// Terrain Y offset in world space
        /// </summary>
        public float TerrainOffsetY;
        
        /// <summary>
        /// Terrain Z offset in world space
        /// </summary>
        public float TerrainOffsetZ;
        
        /// <summary>
        /// Reference to heightmap data blob
        /// </summary>
        public BlobAssetReference<FloatBlob> HeightmapDataBlobRef;
        
        /// <summary>
        /// Heightmap width
        /// </summary>
        public int HeightmapWidth;
        
        /// <summary>
        /// Heightmap height
        /// </summary>
        public int HeightmapHeight;
        
        /// <summary>
        /// True when the species has suitable seabed on this location's terrain
        /// </summary>
        public bool UseTerrainPlacement;

        /// <summary>
        /// Cumulative suitability per placement field cell, owned by the location data cache
        /// </summary>
        public BlobAssetReference<FloatBlob> PlacementWeightsBlobRef;

        /// <summary>
        /// Sum of all cell suitability weights
        /// </summary>
        public float PlacementTotalWeight;

        /// <summary>
        /// Placement field cells per terrain side
        /// </summary>
        public int PlacementResolution;

        /// <summary>
        /// Placement field cell size in metres
        /// </summary>
        public float PlacementCellSize;

        /// <summary>
        /// 0 = grow upright, 1 = lie on the local ground slope
        /// </summary>
        public float GroundAlignment;

        /// <summary>
        /// 0 = even spread, 1 = distinct patches from the patch noise
        /// </summary>
        public float Patchiness;

        /// <summary>
        /// Noise offset for this group
        /// </summary>
        public float3 GroupNoiseOffset;

        /// <summary>
        /// Patch noise feature size in metres
        /// </summary>
        public float NoiseScale;
        
        /// <summary>
        /// Minimum scale for entities
        /// </summary>
        public float MinScale;
        
        /// <summary>
        /// Maximum scale for entities
        /// </summary>
        public float MaxScale;

        /// <summary>
        /// Largest dimension of the base mesh for this group
        /// </summary>
        public float MeshLargestDimension;
        
        /// <summary>
        /// Rigidity value for turbulence control (0 = flexible, 1 = rigid)
        /// </summary>
        public float Rigidity;

        /// <summary>
        /// Waves motion strength for shader (0 = no motion, 1 = full motion)
        /// </summary>
        public float WavesMotionStrength;
        
        // Mesh habitat-related data
        
        /// <summary>
        /// Flag to indicate if mesh habitats should be used for spawning
        /// </summary>
        public bool UseMeshHabitats;
        
        /// <summary>
        /// Target distribution ratio between terrain and mesh habitats (0-1)
        /// 0 = all on terrain, 1 = all on mesh habitats (if both are available)
        /// </summary>
        public float MeshHabitatRatio;
    }

    /// <summary>
    /// Buffer element to hold the mesh habitat names a static entity group may spawn on (for example WaterSurface).
    /// Seabed placement on terrain follows the species placement rules instead.
    /// </summary>
    public struct StaticEntityHabitat : IBufferElementData
    {
        public FixedString64Bytes Name;
    }

    /// <summary>
    /// Buffer element to store references to mesh habitat entities associated with a static entity group
    /// </summary>
    public struct MeshHabitatEntityRef : IBufferElementData
    {
        public Entity MeshEntity;
    }

    /// <summary>
    /// Lightweight deterministic placement record for one requested static entity.
    /// The entity exists only while the site is within streaming distance of the camera.
    /// </summary>
    [InternalBufferCapacity(0)]
    public struct StaticEntitySpawnSite : IBufferElementData
    {
        public float3 Position;
        public quaternion Rotation;
        public float3 Scale;
        /// <summary>Index of the mesh variant shown at this site, stable for the site's lifetime.</summary>
        public int MeshVariantIndex;
        public Entity SpawnedEntity;

        public float4x4 CreateLocalToWorld()
        {
            return float4x4.TRS(Position, Rotation, Scale);
        }
    }

    /// <summary>
    /// Stable spawn-site identity used for deterministic per-view population thinning.
    /// </summary>
    public struct StaticEntitySpawnSiteIndex : IComponentData
    {
        public int Value;
    }

    /// <summary>
    /// Tracks mesh variant and active LOD level for static entities whose species provides authored LOD meshes.
    /// </summary>
    public struct StaticEntityLODComponent : IComponentData
    {
        public int MeshVariantIndex;
        public int CurrentLOD;
    }

    /// <summary>
    /// Blob asset for storing float array data (heightmaps and cumulative placement weights)
    /// </summary>
    public struct FloatBlob
    {
        public BlobArray<float> Values;
    }
} 
