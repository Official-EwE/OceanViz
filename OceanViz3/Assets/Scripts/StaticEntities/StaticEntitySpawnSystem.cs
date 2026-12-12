using Unity.Assertions;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;

namespace OceanViz3
{
    internal static class StaticEntityViewVisibilityUtility
    {
        public static bool IsVisible(int spawnSiteIndex, int groupId, float visibilityFraction)
        {
            if (visibilityFraction <= 0.0f)
            {
                return false;
            }

            if (visibilityFraction >= 1.0f)
            {
                return true;
            }

            uint visibilityHash = math.hash(new uint2((uint)spawnSiteIndex, (uint)groupId));
            float visibilityRank = visibilityHash * (1.0f / uint.MaxValue);
            return visibilityRank < visibilityFraction;
        }
    }

    /// <summary>
    /// Deterministic distance-based density thinning for high-population static groups.
    /// Keeps 100% density close to the camera and smoothly thins distant sites into the water haze.
    /// Low-population groups (wrecks, turbines, sparse species) are never thinned.
    /// </summary>
    internal static class StaticEntityDistanceThinningUtility
    {
        private const uint ThinningSeedSalt = 0x5448494Eu; // "THIN"
        private const int ThinningPopulationThreshold = 2000;
        private const float FullThinningPopulationSpan = 148000.0f;
        private const float MinimumNearFullDistance = 26.0f;
        private const float NearFullDistanceFraction = 0.60f;
        private const float LightThinningFloor = 0.75f;
        private const float HeavyThinningFloor = 0.25f;

        public static float CalculateMinKeepFraction(int requestedCount)
        {
            if (requestedCount <= ThinningPopulationThreshold)
            {
                return 1.0f;
            }

            float excess = math.saturate((requestedCount - ThinningPopulationThreshold) / FullThinningPopulationSpan);
            return math.lerp(LightThinningFloor, HeavyThinningFloor, math.sqrt(excess));
        }

        public static float CalculateSiteMaxDistance(
            int siteIndex,
            int groupId,
            float effectiveCullingDistance,
            float minKeepFraction)
        {
            if (minKeepFraction >= 0.9999f)
            {
                return effectiveCullingDistance;
            }

            float nearFullDistance = math.min(
                effectiveCullingDistance,
                math.max(MinimumNearFullDistance, effectiveCullingDistance * NearFullDistanceFraction));
            if (nearFullDistance >= effectiveCullingDistance - 0.01f)
            {
                return effectiveCullingDistance;
            }

            uint hash = math.hash(new uint3((uint)siteIndex, (uint)groupId, ThinningSeedSalt));
            float rank = hash * (1.0f / uint.MaxValue);
            if (rank < minKeepFraction)
            {
                return effectiveCullingDistance;
            }

            float t = (rank - minKeepFraction) / (1.0f - minKeepFraction);
            float distanceFraction = 1.0f - (t * t);
            return math.lerp(nearFullDistance, effectiveCullingDistance, distanceFraction);
        }
    }

    internal static class StaticEntitySpatialGridUtility
    {
        public const float CellSize = 16.0f;

        public static int2 PositionToCell(float3 position)
        {
            return new int2(
                (int)math.floor(position.x / CellSize),
                (int)math.floor(position.z / CellSize));
        }

        public static int HashCell(int2 cell)
        {
            return (int)math.hash(cell);
        }
    }

    /// <summary>
    /// Generates deterministic static habitat sites and streams their ECS entities around the camera.
    /// Uses a 2D spatial cell grid and persistent pending change queues so camera moves only classify
    /// nearby cells and active sites once per refresh instead of rescanning all sites every frame.
    /// </summary>
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(StaticEntityDataSetupSystem))]
    [RequireMatchingQueriesForUpdate]
    public partial struct StaticEntitySpawnSystem : ISystem
    {
        private const int MaxSitesGeneratedPerUpdate = 8192;
        private const int MaxSitesRemovedPerUpdate = 8192;
        private const int MaxShaderSitesPerUpdate = 4096;
        private const int MaxEntityChangesPerUpdate = 3072;
        private const float StreamingRefreshDistance = 3.0f;
        private const float VisibilityRefreshDelta = 2.0f;
        private const float EnableDistanceMultiplier = 0.95f;

        private struct GroupStreamingCache
        {
            public NativeParallelMultiHashMap<int, int> CellToSites;
            public NativeList<int> ActiveSiteIndices;
            public NativeList<int> PendingSpawnSiteIndices;
            public NativeList<int> PendingDespawnSiteIndices;
            public int GridSiteCount;
            public bool HasPendingQueue;

            public static GroupStreamingCache Create(int initialCapacity)
            {
                int capacity = math.max(64, initialCapacity);
                return new GroupStreamingCache
                {
                    CellToSites = new NativeParallelMultiHashMap<int, int>(capacity, Allocator.Persistent),
                    ActiveSiteIndices = new NativeList<int>(256, Allocator.Persistent),
                    PendingSpawnSiteIndices = new NativeList<int>(256, Allocator.Persistent),
                    PendingDespawnSiteIndices = new NativeList<int>(256, Allocator.Persistent),
                    GridSiteCount = -1,
                    HasPendingQueue = false
                };
            }

            public void ClearPendingQueues()
            {
                PendingSpawnSiteIndices.Clear();
                PendingDespawnSiteIndices.Clear();
                HasPendingQueue = false;
            }

            public void Dispose()
            {
                if (CellToSites.IsCreated) CellToSites.Dispose();
                if (ActiveSiteIndices.IsCreated) ActiveSiteIndices.Dispose();
                if (PendingSpawnSiteIndices.IsCreated) PendingSpawnSiteIndices.Dispose();
                if (PendingDespawnSiteIndices.IsCreated) PendingDespawnSiteIndices.Dispose();
            }
        }

        private int nextGroupStartIndex;
        private EntityQuery groupQuery;
        private ComponentLookup<MeshHabitatBlobRef> meshHabitatLookup;
        private EntityStorageInfoLookup entityStorageInfoLookup;
        private NativeList<StaticEntitySpawnRequest> batchSpawnRequests;
        private NativeList<Entity> batchDespawnEntities;
        private NativeHashMap<Entity, GroupStreamingCache> groupCaches;

        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<StaticEntitiesGroupComponent>();
            state.RequireForUpdate<SceneData>();
            nextGroupStartIndex = 0;
            groupQuery = state.EntityManager.CreateEntityQuery(typeof(StaticEntitiesGroupComponent));
            meshHabitatLookup = state.GetComponentLookup<MeshHabitatBlobRef>(true);
            entityStorageInfoLookup = state.GetEntityStorageInfoLookup();
            batchSpawnRequests = new NativeList<StaticEntitySpawnRequest>(MaxEntityChangesPerUpdate, Allocator.Persistent);
            batchDespawnEntities = new NativeList<Entity>(MaxEntityChangesPerUpdate, Allocator.Persistent);
            groupCaches = new NativeHashMap<Entity, GroupStreamingCache>(16, Allocator.Persistent);
        }

        public void OnDestroy(ref SystemState state)
        {
            groupQuery.Dispose();
            batchSpawnRequests.Dispose();
            batchDespawnEntities.Dispose();
            if (groupCaches.IsCreated)
            {
                using NativeArray<Entity> keys = groupCaches.GetKeyArray(Allocator.Temp);
                for (int i = 0; i < keys.Length; i++)
                {
                    if (groupCaches.TryGetValue(keys[i], out GroupStreamingCache cache))
                    {
                        cache.Dispose();
                    }
                }
                groupCaches.Dispose();
            }
        }

        public void OnUpdate(ref SystemState state)
        {
            EntityManager entityManager = state.EntityManager;
            SceneData sceneData = SystemAPI.GetSingleton<SceneData>();

            // Fast idle check: avoid stalling the ECS job pipeline when no static group needs updates.
            NativeArray<Entity> groupEntities = groupQuery.ToEntityArray(Allocator.Temp);
            NativeArray<StaticEntitiesGroupComponent> groupSnapshot =
                groupQuery.ToComponentDataArray<StaticEntitiesGroupComponent>(Allocator.Temp);
            if (!AnyGroupNeedsWork(groupSnapshot, in sceneData))
            {
                groupEntities.Dispose();
                groupSnapshot.Dispose();
                return;
            }
            groupSnapshot.Dispose();

            state.Dependency.Complete();

            var ecbSingleton = SystemAPI.GetSingleton<EndSimulationEntityCommandBufferSystem.Singleton>();
            EntityCommandBuffer destroyCommandBuffer = ecbSingleton.CreateCommandBuffer(state.WorldUnmanaged);
            int entityChanges = 0;
            int generatedSites = 0;
            int removedSites = 0;
            int shaderSites = 0;
            int startIndex = 0;
            if (groupEntities.Length > 0)
            {
                startIndex = nextGroupStartIndex % groupEntities.Length;
            }

            for (int groupOffset = 0; groupOffset < groupEntities.Length; groupOffset++)
            {
                int groupIndex = (startIndex + groupOffset) % groupEntities.Length;
                Entity groupEntity = groupEntities[groupIndex];
                StaticEntitiesGroupComponent group = entityManager.GetComponentData<StaticEntitiesGroupComponent>(groupEntity);

                if (group.DestroyRequested)
                {
                    DisposeGroupCache(groupEntity);
                    DestroyGroup(entityManager, destroyCommandBuffer, groupEntity);
                    continue;
                }

                if (!group.SpawnDataIsReady)
                {
                    continue;
                }
                Assert.IsTrue(group.SiteCountScale >= 1.0f,
                    "StaticEntitySpawnSystem requires the site count scale set by StaticEntityDataSetupSystem.");

                GroupStreamingCache cache = GetOrCreateGroupCache(groupEntity, group.TargetSiteCount);
                batchSpawnRequests.Clear();
                batchDespawnEntities.Clear();

                Assert.IsTrue(entityManager.HasBuffer<StaticEntitySpawnSite>(groupEntity),
                    "StaticEntitySpawnSystem requires a StaticEntitySpawnSite buffer on every static group.");
                DynamicBuffer<StaticEntitySpawnSite> sites = entityManager.GetBuffer<StaticEntitySpawnSite>(groupEntity);
                Assert.AreEqual(group.GeneratedCount, sites.Length,
                    "Static entity generated count must match its spawn-site buffer length.");

                float cullingMaxDistance = MainScene.CalculateEffectiveCullingMaxDistance(
                    group.MeshLargestDimension,
                    in sceneData);
                float minKeepFraction = StaticEntityDistanceThinningUtility.CalculateMinKeepFraction(group.RequestedCount);

                bool populationReductionInProgress = group.PopulationReductionInProgress;
                bool generatedSitesThisUpdate = false;
                if (group.GeneratedCount > group.TargetSiteCount)
                {
                    TrimSpawnSites(
                        entityManager,
                        ref sites,
                        ref group,
                        ref cache,
                        sceneData.CameraPosition,
                        ref entityChanges,
                        ref removedSites,
                        ref batchDespawnEntities);
                }
                else if (group.GeneratedCount < group.TargetSiteCount)
                {
                    meshHabitatLookup.Update(ref state);
                    generatedSitesThisUpdate = true;
                    GenerateSpawnSites(
                        ref state,
                        entityManager,
                        meshHabitatLookup,
                        groupEntity,
                        ref sites,
                        ref group,
                        ref cache,
                        sceneData.CameraPosition,
                        cullingMaxDistance,
                        minKeepFraction,
                        !populationReductionInProgress,
                        ref entityChanges,
                        ref generatedSites,
                        ref batchSpawnRequests);
                }

                if (group.GeneratedCount == group.TargetSiteCount && populationReductionInProgress)
                {
                    FinishPopulationReduction(ref group, ref cache, sceneData.CameraPosition, cullingMaxDistance);
                }
                else if (group.GeneratedCount == group.TargetSiteCount && !generatedSitesThisUpdate)
                {
                    bool triggeredFreshScan = RequestStreamingRefreshIfNeeded(
                        ref group,
                        ref cache,
                        sceneData.CameraPosition,
                        cullingMaxDistance);
                    if (group.StreamingRefreshRequested)
                    {
                        EnsureSpatialGridReady(ref sites, ref cache);
                        if (!cache.HasPendingQueue || triggeredFreshScan)
                        {
                            entityStorageInfoLookup.Update(ref state);
                            BuildPendingStreamingQueues(
                                entityStorageInfoLookup,
                                ref sites,
                                ref group,
                                ref cache,
                                cullingMaxDistance,
                                minKeepFraction);
                        }

                        DrainPendingStreamingQueues(
                            entityManager,
                            ref sites,
                            ref group,
                            ref cache,
                            ref entityChanges,
                            ref batchSpawnRequests,
                            ref batchDespawnEntities);
                    }
                }

                Assert.IsFalse(
                    populationReductionInProgress && batchSpawnRequests.Length > 0,
                    "Lowering a static entity population must not enqueue entity spawns.");

                UpdateShaderVisibility(entityManager, ref sites, ref group, ref shaderSites);
                ApplyPendingEntityChanges(
                    ref state,
                    entityManager,
                    groupEntity,
                    ref group,
                    ref cache,
                    ref batchSpawnRequests,
                    ref batchDespawnEntities);
                groupCaches[groupEntity] = cache;
                entityManager.SetComponentData(groupEntity, group);
            }

            if (groupEntities.Length > 0)
            {
                nextGroupStartIndex = (startIndex + 1) % groupEntities.Length;
            }

            groupEntities.Dispose();
        }

        private static bool AnyGroupNeedsWork(
            NativeArray<StaticEntitiesGroupComponent> groups,
            in SceneData sceneData)
        {
            float refreshDistanceSq = StreamingRefreshDistance * StreamingRefreshDistance;
            for (int i = 0; i < groups.Length; i++)
            {
                StaticEntitiesGroupComponent group = groups[i];
                if (group.DestroyRequested)
                {
                    return true;
                }
                if (!group.SpawnDataIsReady)
                {
                    continue;
                }
                if (group.GeneratedCount != group.TargetSiteCount ||
                    group.PopulationReductionInProgress ||
                    group.StreamingRefreshRequested ||
                    group.ShaderUpdateRequested)
                {
                    return true;
                }
                if (math.distancesq(group.StreamingScanCameraPosition, sceneData.CameraPosition) >= refreshDistanceSq)
                {
                    return true;
                }
                float effectiveCullingDistance = MainScene.CalculateEffectiveCullingMaxDistance(
                    group.MeshLargestDimension,
                    in sceneData);
                if (math.abs(group.LastEffectiveCullingDistance - effectiveCullingDistance) >= VisibilityRefreshDelta)
                {
                    return true;
                }
            }
            return false;
        }

        private GroupStreamingCache GetOrCreateGroupCache(Entity groupEntity, int targetSiteCount)
        {
            if (groupCaches.TryGetValue(groupEntity, out GroupStreamingCache existing))
            {
                return existing;
            }

            GroupStreamingCache created = GroupStreamingCache.Create(targetSiteCount);
            groupCaches.Add(groupEntity, created);
            return created;
        }

        private void DisposeGroupCache(Entity groupEntity)
        {
            if (groupCaches.TryGetValue(groupEntity, out GroupStreamingCache cache))
            {
                cache.Dispose();
                groupCaches.Remove(groupEntity);
            }
        }

        private static void EnsureSpatialGridReady(
            ref DynamicBuffer<StaticEntitySpawnSite> sites,
            ref GroupStreamingCache cache)
        {
            if (cache.GridSiteCount == sites.Length)
            {
                return;
            }

            cache.CellToSites.Clear();
            if (cache.CellToSites.Capacity < sites.Length)
            {
                cache.CellToSites.Capacity = math.max(64, sites.Length);
            }

            cache.ActiveSiteIndices.Clear();
            new RebuildStaticSpatialGridJob
            {
                Sites = sites.AsNativeArray(),
                CellToSites = cache.CellToSites.AsParallelWriter()
            }.Schedule(sites.Length, 1024).Complete();

            new CollectActiveStaticSitesJob
            {
                Sites = sites.AsNativeArray(),
                ActiveSiteIndices = cache.ActiveSiteIndices
            }.Schedule().Complete();

            cache.GridSiteCount = sites.Length;
        }

        private static void DestroyGroup(
            EntityManager entityManager,
            EntityCommandBuffer commandBuffer,
            Entity groupEntity)
        {
            if (entityManager.HasBuffer<StaticEntitySpawnSite>(groupEntity))
            {
                DynamicBuffer<StaticEntitySpawnSite> sites = entityManager.GetBuffer<StaticEntitySpawnSite>(groupEntity);
                for (int i = 0; i < sites.Length; i++)
                {
                    Entity spawnedEntity = sites[i].SpawnedEntity;
                    if (spawnedEntity != Entity.Null && entityManager.Exists(spawnedEntity))
                    {
                        commandBuffer.DestroyEntity(spawnedEntity);
                    }
                }
            }

            commandBuffer.DestroyEntity(groupEntity);
        }

        private static void TrimSpawnSites(
            EntityManager entityManager,
            ref DynamicBuffer<StaticEntitySpawnSite> sites,
            ref StaticEntitiesGroupComponent group,
            ref GroupStreamingCache cache,
            float3 cameraPosition,
            ref int entityChanges,
            ref int removedSites,
            ref NativeList<Entity> pendingDespawns)
        {
            while (group.GeneratedCount > group.TargetSiteCount && removedSites < MaxSitesRemovedPerUpdate)
            {
                int lastIndex = sites.Length - 1;
                StaticEntitySpawnSite site = sites[lastIndex];
                if (site.SpawnedEntity != Entity.Null)
                {
                    if (entityManager.Exists(site.SpawnedEntity))
                    {
                        if (entityChanges >= MaxEntityChangesPerUpdate)
                        {
                            break;
                        }

                        pendingDespawns.Add(site.SpawnedEntity);
                        entityChanges++;
                    }

                    group.Count--;
                }

                sites.RemoveAt(lastIndex);
                group.GeneratedCount--;
                removedSites++;
            }

            // Grid and active-site list will rebuild once trimming completes.
            cache.GridSiteCount = -1;
            cache.ClearPendingQueues();
            group.StreamingRefreshRequested = false;
            group.StreamingScanCameraPosition = cameraPosition;
            group.ShaderUpdateScanIndex = math.min(group.ShaderUpdateScanIndex, sites.Length);
        }

        private static void GenerateSpawnSites(
            ref SystemState state,
            EntityManager entityManager,
            ComponentLookup<MeshHabitatBlobRef> meshHabitatLookup,
            Entity groupEntity,
            ref DynamicBuffer<StaticEntitySpawnSite> sites,
            ref StaticEntitiesGroupComponent group,
            ref GroupStreamingCache cache,
            float3 cameraPosition,
            float cullingMaxDistance,
            float minKeepFraction,
            bool instantiateGeneratedSites,
            ref int entityChanges,
            ref int generatedSites,
            ref NativeList<StaticEntitySpawnRequest> pendingSpawns)
        {
            int remainingGenerationBudget = MaxSitesGeneratedPerUpdate - generatedSites;
            if (remainingGenerationBudget <= 0)
            {
                return;
            }

            int amountToGenerate = math.min(group.TargetSiteCount - group.GeneratedCount, remainingGenerationBudget);
            NativeList<Entity> meshHabitats = new NativeList<Entity>(Allocator.TempJob);
            if (group.UseMeshHabitats && entityManager.HasBuffer<MeshHabitatEntityRef>(groupEntity))
            {
                DynamicBuffer<MeshHabitatEntityRef> meshBuffer = entityManager.GetBuffer<MeshHabitatEntityRef>(groupEntity);
                for (int i = 0; i < meshBuffer.Length; i++)
                {
                    Entity meshEntity = meshBuffer[i].MeshEntity;
                    if (entityManager.Exists(meshEntity) && meshHabitatLookup.HasComponent(meshEntity))
                    {
                        MeshHabitatBlobRef habitat = meshHabitatLookup[meshEntity];
                        if (habitat.BlobRef.IsCreated && habitat.BlobRef.Value.SurfaceArea > 0.0f &&
                            habitat.BlobRef.Value.Triangles.Length >= 3 &&
                            habitat.BlobRef.Value.Colors.Length == habitat.BlobRef.Value.Vertices.Length)
                        {
                            meshHabitats.Add(meshEntity);
                        }
                    }
                }
            }

            bool canUseTerrain = group.UseTerrainPlacement && group.PlacementWeightsBlobRef.IsCreated &&
                                 group.HeightmapDataBlobRef.IsCreated && group.PlacementTotalWeight > 0.0f;
            bool canUseMesh = meshHabitats.Length > 0;
            if (!canUseTerrain && !canUseMesh)
            {
                Debug.LogError("[StaticEntitySpawnSystem] Static group " + group.StaticEntitiesGroupId +
                               " has no suitable seabed or mesh habitat in this location. Streaming cannot continue.");
                group.SpawnDataIsReady = false;
                meshHabitats.Dispose();
                return;
            }

            Assert.IsTrue(group.MeshVariantCount >= 1,
                "StaticEntitySpawnSystem requires at least one loaded mesh variant before generating spawn sites.");
            NativeArray<StaticEntityPlacement> generatedPlacements =
                new NativeArray<StaticEntityPlacement>(amountToGenerate, Allocator.TempJob);
            var generateJob = new GenerateStaticSpawnSitesJob
            {
                StartSiteIndex = group.GeneratedCount,
                GroupId = group.StaticEntitiesGroupId,
                CanUseTerrain = canUseTerrain,
                CanUseMesh = canUseMesh,
                MeshHabitatRatio = math.saturate(group.MeshHabitatRatio),
                PlacementWeights = group.PlacementWeightsBlobRef,
                PlacementTotalWeight = group.PlacementTotalWeight,
                PlacementResolution = group.PlacementResolution,
                PlacementCellSize = group.PlacementCellSize,
                GroundAlignment = group.GroundAlignment,
                Patchiness = group.Patchiness,
                HeightmapData = group.HeightmapDataBlobRef,
                HeightmapWidth = group.HeightmapWidth,
                HeightmapHeight = group.HeightmapHeight,
                TerrainSize = group.TerrainSize,
                TerrainHeight = group.TerrainHeight,
                TerrainOffset = new float3(group.TerrainOffsetX, group.TerrainOffsetY, group.TerrainOffsetZ),
                GroupNoiseOffset = group.GroupNoiseOffset,
                NoiseScale = group.NoiseScale,
                MinScale = group.MinScale,
                MaxScale = group.MaxScale,
                MeshVariantCount = group.MeshVariantCount,
                MeshHabitats = meshHabitats.AsArray(),
                MeshHabitatLookup = meshHabitatLookup,
                GeneratedPlacements = generatedPlacements
            };

            JobHandle generateHandle = generateJob.Schedule(amountToGenerate, 64, state.Dependency);
            generateHandle.Complete();
            state.Dependency = default;

            bool maintainGridIncrementally = cache.GridSiteCount == sites.Length;
            if (maintainGridIncrementally && cache.CellToSites.Capacity < sites.Length + generatedPlacements.Length)
            {
                cache.CellToSites.Capacity = math.max(group.TargetSiteCount, sites.Length + generatedPlacements.Length);
            }

            for (int i = 0; i < generatedPlacements.Length; i++)
            {
                int siteIndex = group.GeneratedCount;
                StaticEntityPlacement placement = generatedPlacements[i];
                var site = new StaticEntitySpawnSite
                {
                    Position = placement.Position,
                    Rotation = placement.Rotation,
                    Scale = placement.Scale,
                    MeshVariantIndex = placement.MeshVariantIndex,
                    SpawnedEntity = Entity.Null
                };

                if (instantiateGeneratedSites && entityChanges < MaxEntityChangesPerUpdate)
                {
                    float siteMaxDistance = StaticEntityDistanceThinningUtility.CalculateSiteMaxDistance(
                        siteIndex,
                        group.StaticEntitiesGroupId,
                        cullingMaxDistance,
                        minKeepFraction);
                    float enableDistance = siteMaxDistance * EnableDistanceMultiplier;
                    if (math.distancesq(placement.Position, cameraPosition) <= enableDistance * enableDistance)
                    {
                        pendingSpawns.Add(new StaticEntitySpawnRequest
                        {
                            SiteIndex = siteIndex,
                            MeshVariantIndex = site.MeshVariantIndex,
                            LocalToWorld = site.CreateLocalToWorld()
                        });
                        group.Count++;
                        entityChanges++;
                    }
                }

                sites.Add(site);
                if (maintainGridIncrementally)
                {
                    int cellHash = StaticEntitySpatialGridUtility.HashCell(
                        StaticEntitySpatialGridUtility.PositionToCell(placement.Position));
                    cache.CellToSites.Add(cellHash, siteIndex);
                }
                group.GeneratedCount++;
                generatedSites++;
            }

            if (maintainGridIncrementally)
            {
                cache.GridSiteCount = sites.Length;
            }

            generatedPlacements.Dispose();
            meshHabitats.Dispose();

            if (group.GeneratedCount == group.TargetSiteCount && instantiateGeneratedSites)
            {
                cache.ClearPendingQueues();
                group.StreamingRefreshRequested = true;
                group.StreamingScanCameraPosition = cameraPosition;
                group.LastEffectiveCullingDistance = cullingMaxDistance;
            }
        }

        private static void FinishPopulationReduction(
            ref StaticEntitiesGroupComponent group,
            ref GroupStreamingCache cache,
            float3 cameraPosition,
            float effectiveCullingDistance)
        {
            group.PopulationReductionInProgress = false;
            group.StreamingRefreshRequested = false;
            group.StreamingScanCameraPosition = cameraPosition;
            group.LastEffectiveCullingDistance = effectiveCullingDistance;
            cache.ClearPendingQueues();
        }

        private static bool RequestStreamingRefreshIfNeeded(
            ref StaticEntitiesGroupComponent group,
            ref GroupStreamingCache cache,
            float3 cameraPosition,
            float effectiveCullingDistance)
        {
            float refreshDistanceSq = StreamingRefreshDistance * StreamingRefreshDistance;
            bool cameraMoved = math.distancesq(group.StreamingScanCameraPosition, cameraPosition) >= refreshDistanceSq;
            bool distanceChanged = math.abs(group.LastEffectiveCullingDistance - effectiveCullingDistance) >= VisibilityRefreshDelta;
            if (cameraMoved || distanceChanged)
            {
                group.StreamingRefreshRequested = true;
                group.StreamingScanCameraPosition = cameraPosition;
                group.LastEffectiveCullingDistance = effectiveCullingDistance;
                cache.ClearPendingQueues();
                return true;
            }

            return false;
        }

        /// <summary>
        /// Scans only currently active sites (for despawns) and 2D spatial grid cells inside the camera radius
        /// (for spawns) in Burst, populating persistent pending queues drained across frames without rescanning.
        /// </summary>
        private static void BuildPendingStreamingQueues(
            EntityStorageInfoLookup entityStorageInfoLookup,
            ref DynamicBuffer<StaticEntitySpawnSite> sites,
            ref StaticEntitiesGroupComponent group,
            ref GroupStreamingCache cache,
            float cullingMaxDistance,
            float minKeepFraction)
        {
            cache.ClearPendingQueues();

            NativeList<int> staleSites = new NativeList<int>(Allocator.TempJob);
            NativeList<int> remainingActiveSites = new NativeList<int>(math.max(64, cache.ActiveSiteIndices.Length), Allocator.TempJob);
            new ClassifyActiveStaticSitesJob
            {
                Sites = sites.AsNativeArray(),
                ActiveSiteIndices = cache.ActiveSiteIndices.AsArray(),
                EntityStorageInfoLookup = entityStorageInfoLookup,
                GroupId = group.StaticEntitiesGroupId,
                CameraPosition = group.StreamingScanCameraPosition,
                EffectiveCullingDistance = cullingMaxDistance,
                MinKeepFraction = minKeepFraction,
                StaleSites = staleSites,
                PendingDespawnSiteIndices = cache.PendingDespawnSiteIndices,
                RemainingActiveSites = remainingActiveSites
            }.Schedule().Complete();

            for (int i = 0; i < staleSites.Length; i++)
            {
                int siteIndex = staleSites[i];
                StaticEntitySpawnSite site = sites[siteIndex];
                site.SpawnedEntity = Entity.Null;
                sites[siteIndex] = site;
                group.Count--;
            }

            cache.ActiveSiteIndices.Clear();
            if (remainingActiveSites.Length > 0)
            {
                cache.ActiveSiteIndices.AddRange(remainingActiveSites.AsArray());
            }

            staleSites.Dispose();
            remainingActiveSites.Dispose();

            new CollectNearbyStaticSpawnsJob
            {
                Sites = sites.AsNativeArray(),
                CellToSites = cache.CellToSites,
                GroupId = group.StaticEntitiesGroupId,
                CameraPosition = group.StreamingScanCameraPosition,
                EffectiveCullingDistance = cullingMaxDistance,
                EnableDistanceMultiplier = EnableDistanceMultiplier,
                MinKeepFraction = minKeepFraction,
                PendingSpawnSiteIndices = cache.PendingSpawnSiteIndices
            }.Schedule().Complete();

            cache.HasPendingQueue = true;
        }

        private static void DrainPendingStreamingQueues(
            EntityManager entityManager,
            ref DynamicBuffer<StaticEntitySpawnSite> sites,
            ref StaticEntitiesGroupComponent group,
            ref GroupStreamingCache cache,
            ref int entityChanges,
            ref NativeList<StaticEntitySpawnRequest> batchSpawns,
            ref NativeList<Entity> batchDespawns)
        {
            // Despawn first so freed capacity reduces peak live entity counts while moving.
            while (cache.PendingDespawnSiteIndices.Length > 0 && entityChanges < MaxEntityChangesPerUpdate)
            {
                int last = cache.PendingDespawnSiteIndices.Length - 1;
                int siteIndex = cache.PendingDespawnSiteIndices[last];
                cache.PendingDespawnSiteIndices.RemoveAt(last);

                if (siteIndex < 0 || siteIndex >= sites.Length)
                {
                    continue;
                }

                StaticEntitySpawnSite site = sites[siteIndex];
                if (site.SpawnedEntity == Entity.Null)
                {
                    continue;
                }

                if (entityManager.Exists(site.SpawnedEntity))
                {
                    batchDespawns.Add(site.SpawnedEntity);
                    entityChanges++;
                }

                site.SpawnedEntity = Entity.Null;
                sites[siteIndex] = site;
                group.Count--;
            }

            while (cache.PendingSpawnSiteIndices.Length > 0 && entityChanges < MaxEntityChangesPerUpdate)
            {
                int last = cache.PendingSpawnSiteIndices.Length - 1;
                int siteIndex = cache.PendingSpawnSiteIndices[last];
                cache.PendingSpawnSiteIndices.RemoveAt(last);

                if (siteIndex < 0 || siteIndex >= sites.Length)
                {
                    continue;
                }

                StaticEntitySpawnSite site = sites[siteIndex];
                if (site.SpawnedEntity != Entity.Null)
                {
                    continue;
                }

                batchSpawns.Add(new StaticEntitySpawnRequest
                {
                    SiteIndex = siteIndex,
                    MeshVariantIndex = site.MeshVariantIndex,
                    LocalToWorld = site.CreateLocalToWorld()
                });
                group.Count++;
                entityChanges++;
            }

            if (cache.PendingDespawnSiteIndices.Length == 0 && cache.PendingSpawnSiteIndices.Length == 0)
            {
                group.StreamingRefreshRequested = false;
                cache.HasPendingQueue = false;
            }
        }

        private static void ApplyPendingEntityChanges(
            ref SystemState state,
            EntityManager entityManager,
            Entity groupEntity,
            ref StaticEntitiesGroupComponent group,
            ref GroupStreamingCache cache,
            ref NativeList<StaticEntitySpawnRequest> pendingSpawns,
            ref NativeList<Entity> pendingDespawns)
        {
            if (pendingDespawns.Length > 0)
            {
                entityManager.DestroyEntity(pendingDespawns.AsArray());
            }

            if (pendingSpawns.Length == 0)
            {
                return;
            }

            Assert.IsTrue(group.StaticEntityPrototype != Entity.Null && entityManager.Exists(group.StaticEntityPrototype),
                "StaticEntitySpawnSystem requires a valid static entity prototype.");
            Assert.IsTrue(entityManager.HasComponent<RenderMeshArray>(group.StaticEntityPrototype),
                "StaticEntitySpawnSystem requires a RenderMeshArray on the static entity prototype.");

            NativeArray<Entity> spawnedEntities = new NativeArray<Entity>(pendingSpawns.Length, Allocator.TempJob);
            entityManager.Instantiate(group.StaticEntityPrototype, spawnedEntities);

            bool hasHoverMember = entityManager.HasComponent<StaticEntityHoverMember>(group.StaticEntityPrototype);
            bool hasLodComponent = entityManager.HasComponent<StaticEntityLODComponent>(group.StaticEntityPrototype);
            new ConfigureSpawnedStaticEntitiesJob
            {
                SpawnedEntities = spawnedEntities,
                Requests = pendingSpawns.AsArray(),
                GroupEntity = groupEntity,
                GroupId = group.StaticEntitiesGroupId,
                ViewsCount = group.ViewsCount,
                ViewVisibilityPercentages = group.ViewVisibilityPercentages,
                HasHoverMember = hasHoverMember,
                HasLodComponent = hasLodComponent,
                LocalToWorldLookup = state.GetComponentLookup<LocalToWorld>(false),
                MaterialMeshInfoLookup = state.GetComponentLookup<MaterialMeshInfo>(false),
                SiteIndexLookup = state.GetComponentLookup<StaticEntitySpawnSiteIndex>(false),
                HoverMemberLookup = state.GetComponentLookup<StaticEntityHoverMember>(false),
                LodComponentLookup = state.GetComponentLookup<StaticEntityLODComponent>(false),
                ScreenStartLookup = state.GetComponentLookup<ScreenDisplayStartOverride>(false),
                ScreenEndLookup = state.GetComponentLookup<ScreenDisplayEndOverride>(false)
            }.Schedule(spawnedEntities.Length, 64).Complete();

            DynamicBuffer<StaticEntitySpawnSite> refreshedSites =
                entityManager.GetBuffer<StaticEntitySpawnSite>(groupEntity);

            for (int i = 0; i < spawnedEntities.Length; i++)
            {
                StaticEntitySpawnRequest request = pendingSpawns[i];
                Assert.IsTrue(request.SiteIndex >= 0 && request.SiteIndex < refreshedSites.Length,
                    "Static entity spawn request must reference a valid spawn site.");
                StaticEntitySpawnSite site = refreshedSites[request.SiteIndex];
                Assert.AreEqual(Entity.Null, site.SpawnedEntity,
                    "Static entity spawn request requires an unoccupied spawn site.");
                site.SpawnedEntity = spawnedEntities[i];
                refreshedSites[request.SiteIndex] = site;
                cache.ActiveSiteIndices.Add(request.SiteIndex);
            }

            spawnedEntities.Dispose();
        }

        private static void UpdateShaderVisibility(
            EntityManager entityManager,
            ref DynamicBuffer<StaticEntitySpawnSite> sites,
            ref StaticEntitiesGroupComponent group,
            ref int shaderSites)
        {
            if (!group.ShaderUpdateRequested)
            {
                return;
            }

            int remainingShaderBudget = MaxShaderSitesPerUpdate - shaderSites;
            if (remainingShaderBudget <= 0)
            {
                return;
            }

            int scanEnd = math.min(sites.Length, group.ShaderUpdateScanIndex + remainingShaderBudget);
            while (group.ShaderUpdateScanIndex < scanEnd)
            {
                int siteIndex = group.ShaderUpdateScanIndex;
                Entity spawnedEntity = sites[siteIndex].SpawnedEntity;
                if (spawnedEntity != Entity.Null && entityManager.Exists(spawnedEntity))
                {
                    BuildScreenDisplayRanges(
                        siteIndex,
                        group.StaticEntitiesGroupId,
                        group.ViewsCount,
                        group.ViewVisibilityPercentages,
                        out float4 displayStart,
                        out float4 displayEnd);
                    entityManager.SetComponentData(spawnedEntity, new ScreenDisplayStartOverride { Value = displayStart });
                    entityManager.SetComponentData(spawnedEntity, new ScreenDisplayEndOverride { Value = displayEnd });
                }
                group.ShaderUpdateScanIndex++;
                shaderSites++;
            }

            if (group.ShaderUpdateScanIndex >= sites.Length && group.GeneratedCount == group.TargetSiteCount)
            {
                group.ShaderUpdateRequested = false;
                group.ShaderUpdateScanIndex = 0;
            }
        }

        internal static void BuildScreenDisplayRanges(
            int siteIndex,
            int groupId,
            int viewsCount,
            float4 viewVisibilityPercentages,
            out float4 displayStart,
            out float4 displayEnd)
        {
            displayStart = float4.zero;
            displayEnd = float4.zero;
            for (int viewIndex = 0; viewIndex < viewsCount; viewIndex++)
            {
                float visibility = GetViewValue(viewVisibilityPercentages, viewIndex);
                if (!StaticEntityViewVisibilityUtility.IsVisible(siteIndex, groupId, visibility))
                {
                    continue;
                }

                float start = (float)viewIndex / viewsCount;
                float end = (float)(viewIndex + 1) / viewsCount;
                SetViewValue(ref displayStart, viewIndex, start);
                SetViewValue(ref displayEnd, viewIndex, end);
            }
        }

        private static float GetViewValue(float4 values, int viewIndex)
        {
            switch (viewIndex)
            {
                case 0: return values.x;
                case 1: return values.y;
                case 2: return values.z;
                case 3: return values.w;
                default:
                    Assert.IsTrue(false, "Static entity view index must be between 0 and 3.");
                    return 0.0f;
            }
        }

        private static void SetViewValue(ref float4 values, int viewIndex, float value)
        {
            switch (viewIndex)
            {
                case 0: values.x = value; break;
                case 1: values.y = value; break;
                case 2: values.z = value; break;
                case 3: values.w = value; break;
                default: Assert.IsTrue(false, "Static entity view index must be between 0 and 3."); break;
            }
        }
    }

    /// <summary>
    /// Distance-based LOD switcher for static entities whose species provides authored LOD1/LOD2 meshes.
    /// Does zero work when no static entities carry StaticEntityLODComponent.
    /// </summary>
    [BurstCompile]
    [RequireMatchingQueriesForUpdate]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    public partial struct StaticEntityLODSystem : ISystem
    {
        private const float BaseLod1Distance = 12.0f;
        private const float BaseLod2Distance = 26.0f;

        private EntityQuery sceneDataQuery;
        private EntityQuery staticLodQuery;

        [BurstCompile]
        private partial struct UpdateStaticLodJob : IJobEntity
        {
            [ReadOnly] public float3 CameraPosition;
            [ReadOnly] public ComponentLookup<StaticEntitiesGroupComponent> GroupLookup;

            void Execute(
                in StaticEntityHoverMember hoverMember,
                in LocalToWorld localToWorld,
                ref StaticEntityLODComponent lodComponent,
                ref MaterialMeshInfo materialMeshInfo)
            {
                if (!GroupLookup.HasComponent(hoverMember.GroupEntity))
                {
                    return;
                }

                StaticEntitiesGroupComponent group = GroupLookup[hoverMember.GroupEntity];
                if (group.MeshLODCount <= 1)
                {
                    return;
                }

                float sizeScale = math.max(1.0f, group.MeshLargestDimension);
                float lod1Dist = BaseLod1Distance * math.sqrt(sizeScale);
                float lod2Dist = BaseLod2Distance * math.sqrt(sizeScale);
                float distSq = math.distancesq(localToWorld.Position, CameraPosition);

                int desiredLod = 0;
                if (group.MeshLODCount > 2 && distSq > lod2Dist * lod2Dist)
                {
                    desiredLod = 2;
                }
                else if (distSq > lod1Dist * lod1Dist)
                {
                    desiredLod = 1;
                }

                if (lodComponent.CurrentLOD == desiredLod)
                {
                    return;
                }

                lodComponent.CurrentLOD = desiredLod;
                int meshIndex = desiredLod * group.MeshVariantCount + lodComponent.MeshVariantIndex;
                materialMeshInfo = MaterialMeshInfo.FromRenderMeshArrayIndices(0, meshIndex);
            }
        }

        public void OnCreate(ref SystemState state)
        {
            sceneDataQuery = state.EntityManager.CreateEntityQuery(typeof(SceneData));
            staticLodQuery = SystemAPI.QueryBuilder()
                .WithAll<StaticEntityHoverMember, LocalToWorld, StaticEntityLODComponent, MaterialMeshInfo>()
                .Build();
            state.RequireForUpdate(sceneDataQuery);
            state.RequireForUpdate(staticLodQuery);
        }

        [BurstCompile]
        public void OnUpdate(ref SystemState state)
        {
            SceneData sceneData = sceneDataQuery.GetSingleton<SceneData>();
            var job = new UpdateStaticLodJob
            {
                CameraPosition = sceneData.CameraPosition,
                GroupLookup = SystemAPI.GetComponentLookup<StaticEntitiesGroupComponent>(true)
            };
            state.Dependency = job.ScheduleParallel(staticLodQuery, state.Dependency);
        }
    }

    [BurstCompile]
    internal struct RebuildStaticSpatialGridJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<StaticEntitySpawnSite> Sites;
        public NativeParallelMultiHashMap<int, int>.ParallelWriter CellToSites;

        public void Execute(int index)
        {
            int2 cell = StaticEntitySpatialGridUtility.PositionToCell(Sites[index].Position);
            CellToSites.Add(StaticEntitySpatialGridUtility.HashCell(cell), index);
        }
    }

    [BurstCompile]
    internal struct CollectActiveStaticSitesJob : IJob
    {
        [ReadOnly] public NativeArray<StaticEntitySpawnSite> Sites;
        public NativeList<int> ActiveSiteIndices;

        public void Execute()
        {
            for (int i = 0; i < Sites.Length; i++)
            {
                if (Sites[i].SpawnedEntity != Entity.Null)
                {
                    ActiveSiteIndices.Add(i);
                }
            }
        }
    }

    [BurstCompile]
    internal struct ClassifyActiveStaticSitesJob : IJob
    {
        [ReadOnly] public NativeArray<StaticEntitySpawnSite> Sites;
        [ReadOnly] public NativeArray<int> ActiveSiteIndices;
        [ReadOnly] public EntityStorageInfoLookup EntityStorageInfoLookup;
        [ReadOnly] public int GroupId;
        [ReadOnly] public float3 CameraPosition;
        [ReadOnly] public float EffectiveCullingDistance;
        [ReadOnly] public float MinKeepFraction;

        public NativeList<int> StaleSites;
        public NativeList<int> PendingDespawnSiteIndices;
        public NativeList<int> RemainingActiveSites;

        public void Execute()
        {
            for (int i = 0; i < ActiveSiteIndices.Length; i++)
            {
                int siteIndex = ActiveSiteIndices[i];
                if (siteIndex < 0 || siteIndex >= Sites.Length)
                {
                    continue;
                }

                StaticEntitySpawnSite site = Sites[siteIndex];
                if (site.SpawnedEntity == Entity.Null)
                {
                    continue;
                }

                if (!EntityStorageInfoLookup.Exists(site.SpawnedEntity))
                {
                    StaleSites.Add(siteIndex);
                    continue;
                }

                float siteMaxDistance = StaticEntityDistanceThinningUtility.CalculateSiteMaxDistance(
                    siteIndex,
                    GroupId,
                    EffectiveCullingDistance,
                    MinKeepFraction);
                float distSq = math.distancesq(site.Position, CameraPosition);
                if (distSq > siteMaxDistance * siteMaxDistance)
                {
                    PendingDespawnSiteIndices.Add(siteIndex);
                }
                else
                {
                    RemainingActiveSites.Add(siteIndex);
                }
            }
        }
    }

    [BurstCompile]
    internal struct CollectNearbyStaticSpawnsJob : IJob
    {
        [ReadOnly] public NativeArray<StaticEntitySpawnSite> Sites;
        [ReadOnly] public NativeParallelMultiHashMap<int, int> CellToSites;
        [ReadOnly] public int GroupId;
        [ReadOnly] public float3 CameraPosition;
        [ReadOnly] public float EffectiveCullingDistance;
        [ReadOnly] public float EnableDistanceMultiplier;
        [ReadOnly] public float MinKeepFraction;

        public NativeList<int> PendingSpawnSiteIndices;

        public void Execute()
        {
            float maxEnableDistance = EffectiveCullingDistance * EnableDistanceMultiplier;
            float cellSize = StaticEntitySpatialGridUtility.CellSize;
            int minCellX = (int)math.floor((CameraPosition.x - maxEnableDistance) / cellSize);
            int maxCellX = (int)math.floor((CameraPosition.x + maxEnableDistance) / cellSize);
            int minCellZ = (int)math.floor((CameraPosition.z - maxEnableDistance) / cellSize);
            int maxCellZ = (int)math.floor((CameraPosition.z + maxEnableDistance) / cellSize);

            for (int cellZ = minCellZ; cellZ <= maxCellZ; cellZ++)
            {
                for (int cellX = minCellX; cellX <= maxCellX; cellX++)
                {
                    int hash = StaticEntitySpatialGridUtility.HashCell(new int2(cellX, cellZ));
                    if (!CellToSites.TryGetFirstValue(hash, out int siteIndex, out NativeParallelMultiHashMapIterator<int> it))
                    {
                        continue;
                    }

                    do
                    {
                        StaticEntitySpawnSite site = Sites[siteIndex];
                        if (site.SpawnedEntity != Entity.Null)
                        {
                            continue;
                        }

                        float siteMaxDistance = StaticEntityDistanceThinningUtility.CalculateSiteMaxDistance(
                            siteIndex,
                            GroupId,
                            EffectiveCullingDistance,
                            MinKeepFraction);
                        float enableDistance = siteMaxDistance * EnableDistanceMultiplier;
                        if (math.distancesq(site.Position, CameraPosition) <= enableDistance * enableDistance)
                        {
                            PendingSpawnSiteIndices.Add(siteIndex);
                        }
                    }
                    while (CellToSites.TryGetNextValue(out siteIndex, ref it));
                }
            }
        }
    }

    [BurstCompile]
    internal struct ConfigureSpawnedStaticEntitiesJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<Entity> SpawnedEntities;
        [ReadOnly] public NativeArray<StaticEntitySpawnRequest> Requests;
        [ReadOnly] public Entity GroupEntity;
        [ReadOnly] public int GroupId;
        [ReadOnly] public int ViewsCount;
        [ReadOnly] public float4 ViewVisibilityPercentages;
        [ReadOnly] public bool HasHoverMember;
        [ReadOnly] public bool HasLodComponent;

        [NativeDisableParallelForRestriction] public ComponentLookup<LocalToWorld> LocalToWorldLookup;
        [NativeDisableParallelForRestriction] public ComponentLookup<MaterialMeshInfo> MaterialMeshInfoLookup;
        [NativeDisableParallelForRestriction] public ComponentLookup<StaticEntitySpawnSiteIndex> SiteIndexLookup;
        [NativeDisableParallelForRestriction] public ComponentLookup<StaticEntityHoverMember> HoverMemberLookup;
        [NativeDisableParallelForRestriction] public ComponentLookup<StaticEntityLODComponent> LodComponentLookup;
        [NativeDisableParallelForRestriction] public ComponentLookup<ScreenDisplayStartOverride> ScreenStartLookup;
        [NativeDisableParallelForRestriction] public ComponentLookup<ScreenDisplayEndOverride> ScreenEndLookup;

        public void Execute(int index)
        {
            Entity entity = SpawnedEntities[index];
            StaticEntitySpawnRequest request = Requests[index];
            LocalToWorldLookup[entity] = new LocalToWorld { Value = request.LocalToWorld };
            MaterialMeshInfoLookup[entity] = MaterialMeshInfo.FromRenderMeshArrayIndices(0, request.MeshVariantIndex);
            SiteIndexLookup[entity] = new StaticEntitySpawnSiteIndex { Value = request.SiteIndex };
            if (HasHoverMember)
            {
                HoverMemberLookup[entity] = new StaticEntityHoverMember { GroupEntity = GroupEntity };
            }
            if (HasLodComponent)
            {
                LodComponentLookup[entity] = new StaticEntityLODComponent
                {
                    MeshVariantIndex = request.MeshVariantIndex,
                    CurrentLOD = 0
                };
            }

            StaticEntitySpawnSystem.BuildScreenDisplayRanges(
                request.SiteIndex,
                GroupId,
                ViewsCount,
                ViewVisibilityPercentages,
                out float4 displayStart,
                out float4 displayEnd);
            ScreenStartLookup[entity] = new ScreenDisplayStartOverride { Value = displayStart };
            ScreenEndLookup[entity] = new ScreenDisplayEndOverride { Value = displayEnd };
        }
    }

    /// <summary>
    /// Generates lightweight terrain or mesh placement transforms without creating ECS entities.
    /// </summary>
    [BurstCompile]
    internal struct GenerateStaticSpawnSitesJob : IJobParallelFor
    {
        private const int MaxPlacementAttempts = 100;
        private const int MaxPatchAttempts = 16;
        private const float MaxUprightTiltRadians = 0.0872665f;
        // Separate seed stream for variant choice, so adding variants never moves existing placements.
        private const uint MeshVariantSeedSalt = 0x6D657368u;

        [ReadOnly] public int StartSiteIndex;
        [ReadOnly] public int GroupId;
        [ReadOnly] public bool CanUseTerrain;
        [ReadOnly] public bool CanUseMesh;
        [ReadOnly] public float MeshHabitatRatio;
        [ReadOnly] public BlobAssetReference<FloatBlob> PlacementWeights;
        [ReadOnly] public float PlacementTotalWeight;
        [ReadOnly] public int PlacementResolution;
        [ReadOnly] public float PlacementCellSize;
        [ReadOnly] public float GroundAlignment;
        [ReadOnly] public float Patchiness;
        [ReadOnly] public BlobAssetReference<FloatBlob> HeightmapData;
        [ReadOnly] public int HeightmapWidth;
        [ReadOnly] public int HeightmapHeight;
        [ReadOnly] public float TerrainSize;
        [ReadOnly] public float TerrainHeight;
        [ReadOnly] public float3 TerrainOffset;
        [ReadOnly] public float3 GroupNoiseOffset;
        [ReadOnly] public float NoiseScale;
        [ReadOnly] public float MinScale;
        [ReadOnly] public float MaxScale;
        [ReadOnly] public int MeshVariantCount;
        [ReadOnly] public NativeArray<Entity> MeshHabitats;
        [ReadOnly] public ComponentLookup<MeshHabitatBlobRef> MeshHabitatLookup;

        [WriteOnly] public NativeArray<StaticEntityPlacement> GeneratedPlacements;

        public void Execute(int index)
        {
            int siteIndex = StartSiteIndex + index;
            uint seed = math.hash(new uint2((uint)GroupId, (uint)siteIndex));
            Unity.Mathematics.Random random = Unity.Mathematics.Random.CreateFromIndex(seed);

            bool useMesh = CanUseMesh && (!CanUseTerrain || random.NextFloat() < MeshHabitatRatio);
            StaticEntityPlacement placement;
            if (useMesh)
            {
                placement = GenerateMeshPlacement(ref random);
            }
            else
            {
                placement = GenerateTerrainPlacement(ref random);
            }

            uint variantSeed = math.hash(new uint3((uint)GroupId, (uint)siteIndex, MeshVariantSeedSalt));
            Unity.Mathematics.Random variantRandom = Unity.Mathematics.Random.CreateFromIndex(variantSeed);
            placement.MeshVariantIndex = variantRandom.NextInt(0, MeshVariantCount);
            GeneratedPlacements[index] = placement;
        }

        private StaticEntityPlacement GenerateTerrainPlacement(ref Unity.Mathematics.Random random)
        {
            // Suitability is sampled through the cumulative cell weights, so every candidate is a suitable cell.
            // Patch noise then thins candidates; the last candidate is kept if all are thinned.
            float2 local = float2.zero;
            for (int attempt = 0; attempt < MaxPatchAttempts; attempt++)
            {
                int cell = SampleCell(random.NextFloat(0.0f, PlacementTotalWeight));
                local = new float2(
                    (cell % PlacementResolution + random.NextFloat()) * PlacementCellSize,
                    (cell / PlacementResolution + random.NextFloat()) * PlacementCellSize);
                float patchWeight = StaticEntityPlacementMath.PatchWeight(
                    GroupNoiseOffset, NoiseScale, Patchiness, TerrainOffset.x + local.x, TerrainOffset.z + local.y);
                if (random.NextFloat() <= patchWeight)
                {
                    break;
                }
            }

            float terrainNormalizedX = math.saturate(local.x / TerrainSize);
            float terrainNormalizedZ = math.saturate(local.y / TerrainSize);
            float height = SampleHeight(terrainNormalizedX, terrainNormalizedZ);
            float3 position = new float3(
                TerrainOffset.x + local.x,
                TerrainOffset.y + height * TerrainHeight,
                TerrainOffset.z + local.y);

            float3 groundNormal = SampleNormal(terrainNormalizedX, terrainNormalizedZ);
            float3 up = math.normalizesafe(math.lerp(math.up(), groundNormal, GroundAlignment), math.up());
            float3 tangent = math.normalizesafe(math.cross(up, new float3(0.37f, 0.81f, 0.21f)), math.forward());
            quaternion alignToUp = quaternion.LookRotationSafe(tangent, up);
            quaternion randomYaw = quaternion.AxisAngle(up, random.NextFloat(0.0f, math.PI * 2.0f));
            quaternion tilt = quaternion.Euler(
                random.NextFloat(-MaxUprightTiltRadians, MaxUprightTiltRadians),
                0.0f,
                random.NextFloat(-MaxUprightTiltRadians, MaxUprightTiltRadians));
            return new StaticEntityPlacement
            {
                Position = position,
                Rotation = math.mul(math.mul(randomYaw, alignToUp), tilt),
                Scale = GenerateScale(ref random)
            };
        }

        private int SampleCell(float target)
        {
            return StaticEntityPlacementMap.SampleCell(ref PlacementWeights.Value.Values, PlacementResolution, target);
        }

        private float3 SampleNormal(float normalizedX, float normalizedZ)
        {
            float step = PlacementCellSize / TerrainSize;
            float dx = (SampleHeight(math.min(1.0f, normalizedX + step), normalizedZ) -
                        SampleHeight(math.max(0.0f, normalizedX - step), normalizedZ)) * TerrainHeight;
            float dz = (SampleHeight(normalizedX, math.min(1.0f, normalizedZ + step)) -
                        SampleHeight(normalizedX, math.max(0.0f, normalizedZ - step))) * TerrainHeight;
            return math.normalizesafe(new float3(-dx, 2.0f * PlacementCellSize, -dz), math.up());
        }

        private StaticEntityPlacement GenerateMeshPlacement(ref Unity.Mathematics.Random random)
        {
            float totalArea = 0.0f;
            for (int i = 0; i < MeshHabitats.Length; i++)
            {
                totalArea += MeshHabitatLookup[MeshHabitats[i]].BlobRef.Value.SurfaceArea;
            }

            float areaSelection = random.NextFloat(0.0f, totalArea);
            Entity selectedHabitat = MeshHabitats[MeshHabitats.Length - 1];
            for (int i = 0; i < MeshHabitats.Length; i++)
            {
                Entity candidate = MeshHabitats[i];
                areaSelection -= MeshHabitatLookup[candidate].BlobRef.Value.SurfaceArea;
                if (areaSelection <= 0.0f)
                {
                    selectedHabitat = candidate;
                    break;
                }
            }

            MeshHabitatBlobRef habitat = MeshHabitatLookup[selectedHabitat];
            ref MeshHabitatBlobData mesh = ref habitat.BlobRef.Value;
            int triangleCount = mesh.Triangles.Length / 3;
            int selectedTriangle = random.NextInt(0, triangleCount);
            float3 localPosition = float3.zero;
            float3 localNormal = math.up();

            for (int attempt = 0; attempt < MaxPlacementAttempts; attempt++)
            {
                int triangleIndex = random.NextInt(0, triangleCount);
                SampleTriangle(ref mesh, triangleIndex, ref random, out float3 candidatePosition, out float3 candidateNormal, out float density);
                selectedTriangle = triangleIndex;
                localPosition = candidatePosition;
                localNormal = candidateNormal;
                if (random.NextFloat() <= density)
                {
                    break;
                }
            }

            if (math.lengthsq(localNormal) < 0.0001f)
            {
                SampleTriangle(ref mesh, selectedTriangle, ref random, out localPosition, out localNormal, out float _);
            }

            float3 worldPosition = math.transform(habitat.LocalToWorld, localPosition);
            float3x3 normalToWorld = math.transpose(math.inverse(new float3x3(habitat.LocalToWorld)));
            float3 worldNormal = math.normalizesafe(math.mul(normalToWorld, localNormal), math.up());
            float3 tangent = math.normalizesafe(math.cross(worldNormal, new float3(0.37f, 0.81f, 0.21f)), math.forward());
            quaternion alignToSurface = quaternion.LookRotationSafe(tangent, worldNormal);
            quaternion randomYaw = quaternion.AxisAngle(worldNormal, random.NextFloat(0.0f, math.PI * 2.0f));
            return new StaticEntityPlacement
            {
                Position = worldPosition,
                Rotation = math.mul(randomYaw, alignToSurface),
                Scale = GenerateScale(ref random)
            };
        }

        private void SampleTriangle(
            ref MeshHabitatBlobData mesh,
            int triangleIndex,
            ref Unity.Mathematics.Random random,
            out float3 position,
            out float3 normal,
            out float density)
        {
            int firstIndex = mesh.Triangles[triangleIndex * 3];
            int secondIndex = mesh.Triangles[triangleIndex * 3 + 1];
            int thirdIndex = mesh.Triangles[triangleIndex * 3 + 2];
            float3 first = mesh.Vertices[firstIndex];
            float3 second = mesh.Vertices[secondIndex];
            float3 third = mesh.Vertices[thirdIndex];

            float u = random.NextFloat();
            float v = random.NextFloat();
            if (u + v > 1.0f)
            {
                u = 1.0f - u;
                v = 1.0f - v;
            }
            float w = 1.0f - u - v;
            position = first * u + second * v + third * w;
            normal = math.normalizesafe(math.cross(second - first, third - first), math.up());
            float colorWeight = mesh.Colors[firstIndex] * u + mesh.Colors[secondIndex] * v + mesh.Colors[thirdIndex] * w;
            float noiseWeight = noise.snoise((position + GroupNoiseOffset) / NoiseScale) * 0.5f + 0.5f;
            density = math.saturate(colorWeight * noiseWeight);
        }

        private float3 GenerateScale(ref Unity.Mathematics.Random random)
        {
            float minimumScale = MinScale;
            if (minimumScale <= 0.0f)
            {
                minimumScale = 0.8f;
            }

            float maximumScale = MaxScale;
            if (maximumScale < minimumScale)
            {
                maximumScale = minimumScale;
            }
            float baseScale = random.NextFloat(minimumScale, maximumScale);
            return new float3(
                baseScale * random.NextFloat(0.9f, 1.1f),
                baseScale,
                baseScale * random.NextFloat(0.9f, 1.1f));
        }

        private float SampleHeight(float normalizedX, float normalizedZ)
        {
            ref BlobArray<float> values = ref HeightmapData.Value.Values;
            float heightmapX = normalizedX * (HeightmapWidth - 1);
            float heightmapZ = normalizedZ * (HeightmapHeight - 1);
            int x0 = (int)heightmapX;
            int z0 = (int)heightmapZ;
            int x1 = math.min(x0 + 1, HeightmapWidth - 1);
            int z1 = math.min(z0 + 1, HeightmapHeight - 1);
            float tx = heightmapX - x0;
            float tz = heightmapZ - z0;
            float h0 = math.lerp(values[z0 * HeightmapWidth + x0], values[z0 * HeightmapWidth + x1], tx);
            float h1 = math.lerp(values[z1 * HeightmapWidth + x0], values[z1 * HeightmapWidth + x1], tx);
            return math.lerp(h0, h1, tz);
        }
    }

    internal struct StaticEntityPlacement
    {
        public float3 Position;
        public quaternion Rotation;
        public float3 Scale;
        public int MeshVariantIndex;
    }

    internal struct StaticEntitySpawnRequest
    {
        public int SiteIndex;
        public int MeshVariantIndex;
        public float4x4 LocalToWorld;
    }
}
