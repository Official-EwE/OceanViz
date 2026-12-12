using Unity.Entities;
using Unity.Mathematics;
using Unity.Collections;
using UnityEngine;
using Unity.Burst;
using System.Collections.Generic;
using System.Linq;
using System;

namespace OceanViz3
{
    /// <summary>
    /// Owns immutable terrain height data and the static placement field for every location visited during
    /// this app session. Location loading prepares this cache before entity groups are allowed to spawn.
    /// Both cover the location's static placement area (its main terrain, plus the surrounding detailed tiles in
    /// procedural locations). Per-species suitability summaries and spawn maps are built on first use and kept with
    /// their location.
    /// </summary>
    public sealed class StaticEntityLocationDataCache : IDisposable
    {
        public sealed class LocationData : IDisposable
        {
            private const string AnySubmergedSeabedKey = "<any submerged seabed>";

            /// <summary>Joined normalized heights of the whole placement area.</summary>
            public readonly BlobAssetReference<FloatBlob> HeightmapBlobRef;
            public readonly int HeightmapResolution;
            /// <summary>South-west corner of the placement area; Y is the terrain base height.</summary>
            public readonly float3 AreaOrigin;
            public readonly float AreaSize;
            public readonly float AreaVerticalSize;
            public readonly StaticEntityPlacementField PlacementField;
            private readonly Dictionary<string, StaticEntityPlacementSummary> summaries =
                new Dictionary<string, StaticEntityPlacementSummary>();
            private readonly Dictionary<string, StaticEntityPlacementMap> maps =
                new Dictionary<string, StaticEntityPlacementMap>();

            public LocationData(
                BlobAssetReference<FloatBlob> heightmapBlobRef,
                StaticEntityPlacementArea area,
                StaticEntityPlacementField placementField)
            {
                Debug.Assert(area != null && placementField != null, "Location data requires its placement area and field.");
                HeightmapBlobRef = heightmapBlobRef;
                HeightmapResolution = area.HeightmapResolution;
                AreaOrigin = area.Origin;
                AreaSize = area.Size;
                AreaVerticalSize = area.VerticalSize;
                PlacementField = placementField;
            }

            public StaticEntityPlacementSummary GetSummary(StaticEntityPlacementRules rules)
            {
                Debug.Assert(rules != null && rules.IsDefined, "Placement summaries require defined seabed rules.");
                string key = rules.GetCacheKey();
                if (maps.TryGetValue(key, out StaticEntityPlacementMap map))
                {
                    return map.Summary;
                }
                if (!summaries.TryGetValue(key, out StaticEntityPlacementSummary summary))
                {
                    summary = PlacementField.Summarize(rules.ToRuleData());
                    summaries.Add(key, summary);
                }
                return summary;
            }

            /// <param name="reach">
            /// Metres beyond the playable tile that may receive sites, normally the species' streaming distance:
            /// the camera stays on the playable tile, so sites farther out could never be shown.
            /// </param>
            public StaticEntityPlacementMap GetMap(StaticEntityPlacementRules rules, float reach)
            {
                Debug.Assert(rules != null && rules.IsDefined, "Placement maps require defined seabed rules.");
                Debug.Assert(reach >= 0.0f, "Placement reach cannot be negative.");
                // Whole metres keep species with nearly equal streaming distances on one cached map.
                float roundedReach = math.ceil(reach);
                StaticEntityPlacementRuleData ruleData = rules.ToRuleData();
                ruleData.Reach = roundedReach;
                return GetMap(rules.GetCacheKey() + "|reach " + roundedReach, ruleData);
            }

            /// <summary>
            /// Map of every submerged seabed cell of the playable tile, used when an inspected species must appear
            /// regardless of its rules; the Asset Browser camera follows it there.
            /// </summary>
            public StaticEntityPlacementMap GetAnySubmergedSeabedMap()
            {
                return GetMap(AnySubmergedSeabedKey, StaticEntityPlacementRuleData.CreateAnySubmergedSeabed());
            }

            private StaticEntityPlacementMap GetMap(string key, StaticEntityPlacementRuleData ruleData)
            {
                if (!maps.TryGetValue(key, out StaticEntityPlacementMap map))
                {
                    map = PlacementField.BuildMap(ruleData);
                    maps.Add(key, map);
                }
                return map;
            }

            /// <summary>
            /// Whether a species can spawn here: enough suitable seabed for its placement rules, or a loaded mesh
            /// habitat named by the preset. Otherwise reports the main missing need for the species list.
            /// </summary>
            public StaticSpeciesAvailability GetSpeciesAvailability(StaticEntityPreset preset, HashSet<string> availableMeshHabitatNames)
            {
                Debug.Assert(preset != null, "Species availability requires a preset.");
                Debug.Assert(availableMeshHabitatNames != null, "Species availability requires the loaded mesh habitat names.");
                bool hasMeshHabitat = false;
                if (preset.habitats != null)
                {
                    foreach (string habitatName in preset.habitats)
                    {
                        if (!string.IsNullOrEmpty(habitatName) && availableMeshHabitatNames.Contains(habitatName))
                        {
                            hasMeshHabitat = true;
                        }
                    }
                }

                if (preset.HasSeabedPlacement)
                {
                    StaticEntityPlacementSummary summary = GetSummary(preset.placement);
                    if (summary.SuitableArea >= StaticEntityPlacementField.MinimumSuitableAreaSquareMetres || hasMeshHabitat)
                    {
                        return StaticSpeciesAvailability.Available();
                    }
                    return StaticSpeciesAvailability.Unavailable(PlacementField.DescribeMissingHabitat(preset.placement, summary));
                }

                if (hasMeshHabitat)
                {
                    return StaticSpeciesAvailability.Available();
                }
                return StaticSpeciesAvailability.Unavailable("no " + string.Join(" or ", preset.habitats) + " habitat here");
            }

            public void Dispose()
            {
                if (HeightmapBlobRef.IsCreated)
                {
                    HeightmapBlobRef.Dispose();
                }
                foreach (StaticEntityPlacementMap map in maps.Values)
                {
                    if (map.CumulativeWeights.IsCreated)
                    {
                        map.CumulativeWeights.Dispose();
                    }
                }
                maps.Clear();
                summaries.Clear();
                PlacementField.Dispose();
            }
        }

        private readonly Dictionary<string, LocationData> locations = new Dictionary<string, LocationData>();
        private SeabedMaterialCatalog materialCatalog;
        private bool isDisposed;

        public void Prepare(LocationScript locationScript)
        {
            Debug.Assert(!isDisposed, "Static entity location data cannot be prepared after its cache is disposed.");
            Debug.Assert(locationScript != null, "Static entity location data preparation requires a LocationScript.");

            string locationKey = GetLocationKey(locationScript);
            if (locations.ContainsKey(locationKey))
            {
                Debug.Log("[StaticEntityLocationDataCache] Reusing prepared data for " + locationKey + ".");
                return;
            }

            System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
            StaticEntityPlacementArea area = StaticEntityPlacementArea.FromTerrains(locationScript.GetStaticPlacementTerrains());
            BlobAssetReference<FloatBlob> heightmapBlobRef;
            using (var blobBuilder = new BlobBuilder(Allocator.Temp))
            {
                ref FloatBlob heightmapBlobAsset = ref blobBuilder.ConstructRoot<FloatBlob>();
                BlobBuilderArray<float> heightmapArrayBuilder =
                    blobBuilder.Allocate(ref heightmapBlobAsset.Values, area.NormalizedHeights.Length);
                for (int i = 0; i < area.NormalizedHeights.Length; i++)
                {
                    heightmapArrayBuilder[i] = area.NormalizedHeights[i];
                }
                heightmapBlobRef = blobBuilder.CreateBlobAssetReference<FloatBlob>(Allocator.Persistent);
            }

            List<Texture2D> placementMasks = new List<Texture2D>();
            foreach (TerrainPlacementMask placementMask in locationScript.placementMasks)
            {
                if (placementMask.splatmap == null)
                {
                    Debug.LogError("[StaticEntityLocationDataCache] Placement mask '" + placementMask.name + "' in " +
                                   locationKey + " has no texture and is ignored.");
                    continue;
                }
                placementMasks.Add(placementMask.splatmap);
            }

            if (materialCatalog == null)
            {
                materialCatalog = SeabedMaterialCatalog.Load();
            }
            StaticEntityPlacementField placementField = StaticEntityPlacementField.Build(
                area, placementMasks, materialCatalog, locationKey);

            locations.Add(locationKey, new LocationData(heightmapBlobRef, area, placementField));
            Debug.Log("[StaticEntityLocationDataCache] Prepared " + locationKey + " in " + stopwatch.ElapsedMilliseconds +
                      " ms: " + area.TilesPerSide + "x" + area.TilesPerSide + " terrain tile(s), a " + placementField.Resolution +
                      " cell placement field, " + placementMasks.Count + " placement mask(s), playable seabed depth " +
                      placementField.MinimumSubmergedDepth.ToString("F1") + "-" +
                      placementField.MaximumSubmergedDepth.ToString("F1") + " m.");
        }

        public LocationData GetPrepared(LocationScript locationScript)
        {
            Debug.Assert(!isDisposed, "Static entity location data cannot be read after its cache is disposed.");
            string locationKey = GetLocationKey(locationScript);
            if (!locations.TryGetValue(locationKey, out LocationData locationData))
            {
                throw new InvalidOperationException("Static entity location data was not prepared for " + locationKey + ".");
            }
            return locationData;
        }

        public bool TryGetPrepared(LocationScript locationScript, out LocationData locationData)
        {
            Debug.Assert(!isDisposed, "Static entity location data cannot be read after its cache is disposed.");
            return locations.TryGetValue(GetLocationKey(locationScript), out locationData);
        }

        public void Remove(LocationScript locationScript)
        {
            Debug.Assert(!isDisposed, "Static entity location data cannot be removed after its cache is disposed.");
            Debug.Assert(locationScript != null, "A LocationScript is required to remove cached static entity data.");
            string locationKey = GetLocationKey(locationScript);
            if (!locations.TryGetValue(locationKey, out LocationData locationData))
            {
                return;
            }

            locationData.Dispose();
            locations.Remove(locationKey);
        }

        public void Dispose()
        {
            if (isDisposed)
            {
                return;
            }

            foreach (LocationData locationData in locations.Values)
            {
                locationData.Dispose();
            }
            locations.Clear();
            isDisposed = true;
        }

        private static string GetLocationKey(LocationScript locationScript)
        {
            Debug.Assert(locationScript != null, "A LocationScript is required to identify cached static entity data.");
            if (!string.IsNullOrEmpty(locationScript.RuntimeLocationId))
            {
                return locationScript.RuntimeLocationId;
            }

            string scenePath = locationScript.gameObject.scene.path;
            Debug.Assert(!string.IsNullOrEmpty(scenePath), "Static entity location data requires a saved scene path.");
            return scenePath;
        }
    }

    /// <summary>
    /// Component to store references to mesh habitats for a static entity group
    /// </summary>
    public struct StaticEntityMeshHabitatRefs : IComponentData
    {
        // Store up to 16 mesh habitat entity references, which should be enough for most cases
        // For more, we'd need a DynamicBuffer or a different approach
        public FixedList128Bytes<Entity> MeshHabitatEntities;
    }

    /// <summary>
    /// Prepares each new StaticEntitiesGroup for spawning: terrain dimensions, the species' seabed placement map
    /// from the location cache, patch noise, and mesh habitats matched by the preset's habitat names.
    /// Runs before StaticEntitySpawnSystem.
    /// </summary>
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateBefore(typeof(StaticEntitySpawnSystem))]
    [UpdateAfter(typeof(MeshHabitatSetupSystem))]
    [RequireMatchingQueriesForUpdate]
    public partial struct StaticEntityDataSetupSystem : ISystem
    {
        private const float AnySeabedPatchSize = 6.0f;

        private EntityQuery groupsNeedingSetupQuery;
        private EntityQuery meshHabitatsQuery;
        private BufferLookup<MeshHabitatEntityRef> meshHabitatBufferLookup;

        [BurstCompile]
        public void OnCreate(ref SystemState state)
        {
            groupsNeedingSetupQuery = SystemAPI.QueryBuilder()
                .WithAllRW<StaticEntitiesGroupComponent>()
                .WithNone<SpawnDataReadyTag>() // Use a tag to mark completion
                .Build();

            // Query for *processed* mesh habitats
            meshHabitatsQuery = SystemAPI.QueryBuilder()
                .WithAll<MeshHabitatComponent, MeshHabitatProcessedTag, MeshHabitatBlobRef>()
                .Build();
            meshHabitatBufferLookup = state.GetBufferLookup<MeshHabitatEntityRef>(false);

            state.RequireForUpdate(groupsNeedingSetupQuery);
            state.RequireForUpdate<SceneData>();
        }

        public void OnUpdate(ref SystemState state)
        {
            var ecb = SystemAPI.GetSingleton<EndSimulationEntityCommandBufferSystem.Singleton>().CreateCommandBuffer(state.WorldUnmanaged);
            meshHabitatBufferLookup.Update(ref state);

            GameObject mainSceneObj = GameObject.Find("MainSceneScript");
            if (mainSceneObj == null)
            {
                Debug.LogError("[StaticEntityDataSetupSystem] MainSceneScript GameObject not found. Exiting OnUpdate.");
                return;
            }
            MainScene mainScene = mainSceneObj.GetComponent<MainScene>();
            if (mainScene == null)
            {
                Debug.LogError("[StaticEntityDataSetupSystem] MainScene component not found. Exiting OnUpdate.");
                return;
            }
            if (mainScene.currentLocationScript == null)
            {
                Debug.LogWarning("[StaticEntityDataSetupSystem] MainScene.currentLocationScript is null. Waiting for location to load? Exiting OnUpdate.");
                return; // Might be between location loads
            }
            LocationScript locationScript = mainScene.currentLocationScript;
            StaticEntityLocationDataCache.LocationData cachedLocationData =
                mainScene.StaticEntityLocationCache.GetPrepared(locationScript);
            StaticEntityPlacementField placementField = cachedLocationData.PlacementField;
            SceneData sceneData = SystemAPI.GetSingleton<SceneData>();

            var allMeshHabitatEntities = meshHabitatsQuery.ToEntityArray(Allocator.Temp);
            var allMeshHabitatComponents = meshHabitatsQuery.ToComponentDataArray<MeshHabitatComponent>(Allocator.Temp);

            float3 baseNoiseOffset = new float3(123.45f, 678.90f, 111.22f);

            foreach (var (groupComponentRW, entity) in SystemAPI.Query<RefRW<StaticEntitiesGroupComponent>>()
                         .WithNone<SpawnDataReadyTag>()
                         .WithEntityAccess())
            {
                ref var groupComponent = ref groupComponentRW.ValueRW;
                int currentGroupId = groupComponent.StaticEntitiesGroupId;

                // The group entity exists before its async load registers the managed group; set it up once registered.
                StaticEntitiesGroup staticGroupMono = FindGroup(mainScene, currentGroupId);
                if (staticGroupMono == null)
                {
                    continue;
                }
                Debug.Assert(staticGroupMono.staticEntityPreset != null,
                    "[StaticEntityDataSetupSystem] Static group " + currentGroupId + " requires its preset.");
                StaticEntityPreset preset = staticGroupMono.staticEntityPreset;

                groupComponent.TerrainSize = cachedLocationData.AreaSize;
                groupComponent.TerrainHeight = cachedLocationData.AreaVerticalSize;
                groupComponent.TerrainOffsetX = cachedLocationData.AreaOrigin.x;
                groupComponent.TerrainOffsetY = cachedLocationData.AreaOrigin.y;
                groupComponent.TerrainOffsetZ = cachedLocationData.AreaOrigin.z;
                groupComponent.HeightmapWidth = cachedLocationData.HeightmapResolution;
                groupComponent.HeightmapHeight = cachedLocationData.HeightmapResolution;
                groupComponent.HeightmapDataBlobRef = cachedLocationData.HeightmapBlobRef;

                groupComponent.MinScale = preset.minScale;
                groupComponent.MaxScale = preset.maxScale;
                groupComponent.Rigidity = preset.rigidity;

                // --- Mesh habitats named by the preset (or its override) ---
                var groupHabitatsBuffer = SystemAPI.GetBuffer<StaticEntityHabitat>(entity);
                var groupHabitats = new NativeHashSet<FixedString64Bytes>(groupHabitatsBuffer.Length, Allocator.Temp);
                foreach (var h in groupHabitatsBuffer)
                {
                    groupHabitats.Add(h.Name);
                }

                bool useMeshHabitats = false;
                if (groupHabitats.Count > 0 && allMeshHabitatEntities.Length > 0)
                {
                    Debug.Assert(meshHabitatBufferLookup.HasBuffer(entity),
                        "[StaticEntityDataSetupSystem] Static groups require the MeshHabitatEntityRef buffer from their authoring baker.");
                    var meshHabitatBuffer = meshHabitatBufferLookup[entity];
                    meshHabitatBuffer.Clear();
                    for (int i = 0; i < allMeshHabitatEntities.Length; ++i)
                    {
                        if (groupHabitats.Contains(allMeshHabitatComponents[i].HabitatName))
                        {
                            meshHabitatBuffer.Add(new MeshHabitatEntityRef { MeshEntity = allMeshHabitatEntities[i] });
                            useMeshHabitats = true;
                        }
                    }
                }
                groupHabitats.Dispose();
                groupComponent.UseMeshHabitats = useMeshHabitats;

                // --- Seabed placement map ---
                bool usePlacementMap = false;
                StaticEntityPlacementMap placementMap = default;
                float groundAlignment = 0.0f;
                float patchSize = AnySeabedPatchSize;
                float patchiness = 0.0f;
                if (preset.HasSeabedPlacement)
                {
                    groundAlignment = preset.placement.groundAlignment;
                    patchSize = preset.placement.patchSize;
                    patchiness = preset.placement.patchiness;
                }
                if (staticGroupMono.UsesAnySubmergedSeabed && (preset.HasSeabedPlacement || !useMeshHabitats))
                {
                    placementMap = cachedLocationData.GetAnySubmergedSeabedMap();
                    patchiness = 0.0f;
                    usePlacementMap = true;
                }
                else if (preset.HasSeabedPlacement)
                {
                    // Sites reach beyond the playable tile as far as this species streams in, so seabed beyond the
                    // tile's edge looks the same as inside it.
                    float streamingDistance = MainScene.CalculateCullingMaxDistance(
                        groupComponent.MeshLargestDimension,
                        sceneData.CullingStartMeshSize,
                        sceneData.CullingStartDistance,
                        sceneData.CullingEndMeshSize,
                        sceneData.CullingEndDistance);
                    placementMap = cachedLocationData.GetMap(preset.placement, streamingDistance);
                    usePlacementMap = true;
                }

                // The requested population describes the playable tile; the surrounding tiles only continue it.
                groupComponent.UseTerrainPlacement = usePlacementMap && placementMap.PlayableWeight > 0.0f;
                if (usePlacementMap && !groupComponent.UseTerrainPlacement)
                {
                    Debug.LogWarning("[StaticEntityDataSetupSystem] Group " + currentGroupId + " (" + preset.name +
                                     ") has no suitable seabed in this location.");
                }
                groupComponent.PlacementWeightsBlobRef = placementMap.CumulativeWeights;
                Debug.Assert(!usePlacementMap || placementMap.Resolution == placementField.Resolution,
                    "[StaticEntityDataSetupSystem] Placement maps must match their location's placement field.");
                groupComponent.PlacementTotalWeight = placementMap.TotalWeight;
                groupComponent.PlacementResolution = placementField.Resolution;
                groupComponent.PlacementCellSize = placementField.CellSize;
                groupComponent.GroundAlignment = groundAlignment;
                groupComponent.Patchiness = patchiness;
                groupComponent.NoiseScale = patchSize;
                groupComponent.GroupNoiseOffset = baseNoiseOffset + new float3(currentGroupId * 13.7f, currentGroupId * 29.1f, currentGroupId * 43.3f);

                float meshHabitatRatio = 0.5f;
                if (SystemAPI.HasComponent<StaticEntityMeshSpawnSettings>(entity))
                {
                    meshHabitatRatio = SystemAPI.GetComponent<StaticEntityMeshSpawnSettings>(entity).MeshHabitatRatio;
                }
                ApplySiteCount(ref groupComponent, placementMap, meshHabitatRatio);

                groupComponent.SpawnDataIsReady = true;
                ecb.AddComponent<SpawnDataReadyTag>(entity);
                Debug.Log("[StaticEntityDataSetupSystem] Group " + currentGroupId + " (" + preset.name + ") ready: terrain placement " +
                          groupComponent.UseTerrainPlacement + " (" + placementMap.Summary.SuitableArea.ToString("F0") +
                          " m² suitable), mesh habitats " + useMeshHabitats + ", " +
                          groupComponent.SiteCountScale.ToString("F2") + " sites per requested entity.");
            }

            allMeshHabitatEntities.Dispose();
            allMeshHabitatComponents.Dispose();
        }

        /// <summary>
        /// Sets how many sites the requested population needs and how they split between seabed and mesh habitats.
        /// The requested population covers the playable tile. Seabed sites also continue onto the surrounding tiles at
        /// the same density, so there are SiteCountScale times as many sites; mesh habitat sites keep their count.
        /// </summary>
        private static void ApplySiteCount(ref StaticEntitiesGroupComponent group, StaticEntityPlacementMap placementMap, float meshHabitatRatio)
        {
            float terrainScale = 1.0f;
            if (group.UseTerrainPlacement)
            {
                terrainScale = placementMap.SiteCountScale;
            }
            if (group.UseTerrainPlacement && group.UseMeshHabitats)
            {
                float meshShare = math.saturate(meshHabitatRatio);
                group.SiteCountScale = meshShare + (1.0f - meshShare) * terrainScale;
                group.MeshHabitatRatio = meshShare / group.SiteCountScale;
                return;
            }
            group.SiteCountScale = terrainScale;
            group.MeshHabitatRatio = meshHabitatRatio;
        }

        private static StaticEntitiesGroup FindGroup(MainScene mainScene, int groupId)
        {
            if (mainScene.simulationModeManager != null)
            {
                StaticEntitiesGroup group = mainScene.simulationModeManager.staticEntitiesGroups
                    .FirstOrDefault(g => g != null && g.StaticEntitiesGroupId == groupId);
                if (group != null)
                {
                    return group;
                }
            }

            if (mainScene.assetBrowserModeManager != null)
            {
                StaticEntitiesGroup assetBrowserGroup = mainScene.assetBrowserModeManager.GetCurrentStaticGroup();
                if (assetBrowserGroup != null && assetBrowserGroup.StaticEntitiesGroupId == groupId)
                {
                    return assetBrowserGroup;
                }
            }
            return null;
        }
    }

    /// <summary>
    /// Tag component added to StaticEntitiesGroup entities once their
    /// terrain placement data has been processed by StaticEntityDataSetupSystem.
    /// </summary>
    public struct SpawnDataReadyTag : IComponentData { }
}
