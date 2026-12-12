using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Unity.Entities;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;

namespace OceanViz3.Editor
{
    /// <summary>
    /// End-to-end Play Mode check of static species placement on a generated procedural location: generates a
    /// shallow sloped seabed, reads species availability, spawns real static groups, and verifies every spawn
    /// site lies on a cell its species rules accept, sits on the terrain, and follows its ground alignment. Seabed
    /// species must also continue onto the surrounding tiles, no farther than they stream in, at the playable tile's
    /// density, so there is no visible edge where the playable tile ends.
    /// Start Play Mode from Main.unity first. The result is written to Library/StaticEntityPlacementPlayModeValidation.txt.
    /// </summary>
    public static class StaticEntityPlacementPlayModeValidation
    {
        private const string ResultPath = "Library/StaticEntityPlacementPlayModeValidation.txt";
        private const int Population = 400;
        // Bands either side of the playable tile's edge whose site densities must match.
        private const float BorderBandMetres = 16.0f;
        private const int MinimumExpectedBandSites = 50;
        private static readonly string[] PreferredSpecies = { "Posidonia Oceanica", "Old Tire", "Kelp", "Red Coral" };
        // Floating species on the WaterSurface mesh habitat, which is a 100x scaled, rotated plane.
        private const string FloatingSpecies = "Sargassum";

        private static readonly Stack<IEnumerator> running = new Stack<IEnumerator>();
        public static string Status { get; private set; } = "Idle";
        public static string Result { get; private set; } = string.Empty;

        [MenuItem("Tools/OceanViz/Validate Static Entity Placement In Play Mode")]
        public static void Run()
        {
            if (!EditorApplication.isPlaying) throw new InvalidOperationException("Enter Play Mode from Main.unity before running this validation.");
            if (running.Count > 0) throw new InvalidOperationException("Static placement Play Mode validation is already running.");
            Status = "Running";
            Result = string.Empty;
            File.WriteAllText(ResultPath, Status);
            running.Push(Validate());
            EditorApplication.update += Tick;
        }

        private static void Tick()
        {
            try
            {
                if (!EditorApplication.isPlaying) throw new InvalidOperationException("Play Mode ended during validation.");
                // Nested steps (waits) run to completion before their parent continues.
                while (running.Count > 0)
                {
                    IEnumerator step = running.Peek();
                    if (!step.MoveNext())
                    {
                        running.Pop();
                        continue;
                    }
                    if (step.Current is IEnumerator nested)
                    {
                        running.Push(nested);
                        continue;
                    }
                    return;
                }
                Status = "Passed";
                Debug.Log("[StaticEntityPlacementPlayModeValidation] " + Result);
                Finish();
            }
            catch (Exception exception)
            {
                Status = "Failed";
                Result = exception.ToString();
                Debug.LogException(exception);
                Finish();
            }
        }

        private static void Finish()
        {
            EditorApplication.update -= Tick;
            running.Clear();
            File.WriteAllText(ResultPath, Status + "\n" + Result);
        }

        private static IEnumerator Validate()
        {
            MainScene mainScene = UnityEngine.Object.FindFirstObjectByType<MainScene>();
            Require(mainScene != null, "Main.unity must be playing.");
            // MainScene.IsReady turns on once ECS starts, before the startup location exists.
            yield return WaitUntil(() => MainScene.IsReady && mainScene.currentLocationScript != null, 120.0, "the first location to load");
            // Generating from an authored location briefly reports ready on the flat starter location, so enter the
            // procedural location first and generate from there.
            if (!mainScene.currentLocationScript.IsProcedural)
            {
                mainScene.SwitchProceduralLocation();
                yield return WaitUntil(() => !MainScene.IsReady, 30.0, "the procedural location to start loading");
                yield return WaitUntil(() => MainScene.IsReady && mainScene.currentLocationScript != null &&
                                             mainScene.currentLocationScript.IsProcedural, 300.0, "the procedural starter location");
                yield return null;
            }

            ProceduralLocationRequest request = new ProceduralLocationRequest
            {
                turbidityPaletteIdentifier = "mediterranean",
                terrainShape = ProceduralTerrainShape.Slope,
                depth = 25.0f,
                slopeSteepness = 20.0f
            };
            mainScene.GenerateProceduralLocation(request);
            yield return WaitUntil(() => !MainScene.IsReady, 30.0, "procedural generation to start");
            yield return WaitUntil(() => MainScene.IsReady, 900.0, "procedural generation to finish");
            Require(mainScene.currentLocationScript != null && mainScene.currentLocationScript.IsProcedural, "The procedural location must be active.");

            StaticEntityLocationDataCache.LocationData locationData = mainScene.StaticEntityLocationCache.GetPrepared(mainScene.currentLocationScript);
            StaticEntityPlacementField field = locationData.PlacementField;
            HashSet<string> meshHabitats = mainScene.currentLocationScript.GetAvailableMeshHabitatNames();
            Require(field.MaximumSubmergedDepth - field.MinimumSubmergedDepth > 10.0f,
                "The generated seabed must follow the requested slope (" + field.MinimumSubmergedDepth + "-" + field.MaximumSubmergedDepth + " m).");
            StringBuilder report = new StringBuilder();
            report.Append("Procedural seabed ").Append(field.MinimumSubmergedDepth.ToString("F1")).Append("-")
                .Append(field.MaximumSubmergedDepth.ToString("F1")).Append(" m. ");

            List<StaticEntityPreset> spawnable = new List<StaticEntityPreset>();
            List<string> unavailable = new List<string>();
            foreach (StaticEntityPreset preset in GroupPresetsManager.Instance.staticEntitiesPresetsList)
            {
                StaticSpeciesAvailability availability = locationData.GetSpeciesAvailability(preset, meshHabitats);
                if (!availability.IsAvailable)
                {
                    unavailable.Add(preset.name + " (" + availability.Reason + ")");
                }
                else if (preset.HasSeabedPlacement && Array.IndexOf(PreferredSpecies, preset.name) >= 0)
                {
                    spawnable.Add(preset);
                }
            }
            report.Append("Unavailable: ").Append(string.Join(", ", unavailable)).Append(". ");
            Require(spawnable.Count >= 2, "At least two preferred seabed species must be available on a 25 m sloped seabed.");
            StaticEntityPreset floatingPreset = GroupPresetsManager.Instance.GetStaticPresetByName(FloatingSpecies);
            Require(floatingPreset != null && locationData.GetSpeciesAvailability(floatingPreset, meshHabitats).IsAvailable,
                FloatingSpecies + " must be available on the procedural WaterSurface habitat.");

            List<StaticEntitiesGroup> groups = new List<StaticEntitiesGroup>();
            foreach (StaticEntityPreset preset in new List<StaticEntityPreset>(spawnable) { floatingPreset })
            {
                _ = mainScene.simulationModeManager.SpawnStaticPreset(preset.name, preset.name);
                StaticEntitiesGroup group = null;
                yield return WaitUntil(() =>
                {
                    group = mainScene.simulationModeManager.staticEntitiesGroups.Find(g => g != null && g.name == preset.name);
                    return group != null && group.IsReady;
                }, 120.0, preset.name + " to load");
                group.SetPopulationAndUpdateGUIState(Population);
                groups.Add(group);
            }

            EntityManager entityManager = World.DefaultGameObjectInjectionWorld.EntityManager;
            int continuedSpecies = 0;
            foreach (StaticEntitiesGroup group in groups)
            {
                Entity groupEntity = Entity.Null;
                yield return WaitUntil(() =>
                {
                    // Population changes can recreate the group entity, so look it up on every poll.
                    groupEntity = group.staticEntitiesGroupStructs[0].StaticEntitiesGroupEntity;
                    if (!entityManager.Exists(groupEntity)) return false;
                    StaticEntitiesGroupComponent component = entityManager.GetComponentData<StaticEntitiesGroupComponent>(groupEntity);
                    return component.SpawnDataIsReady && component.GeneratedCount >= Population &&
                           component.GeneratedCount == component.TargetSiteCount;
                }, 120.0, group.name + " sites to generate");
                if (group.staticEntityPreset == floatingPreset)
                {
                    report.Append(ValidateSurfaceSites(entityManager, groupEntity, floatingPreset));
                }
                else
                {
                    report.Append(ValidateSites(entityManager, groupEntity, group.staticEntityPreset, locationData,
                        mainScene.currentLocationScript.GetStaticPlacementTerrains(), ref continuedSpecies));
                }
            }
            Require(continuedSpecies > 0, "At least one seabed species must continue onto the tiles around the playable tile.");

            Result = "Passed: " + report;
        }

        private static string ValidateSites(
            EntityManager entityManager,
            Entity groupEntity,
            StaticEntityPreset preset,
            StaticEntityLocationDataCache.LocationData locationData,
            Terrain[,] terrains,
            ref int continuedSpecies)
        {
            StaticEntityPlacementField field = locationData.PlacementField;
            StaticEntityPlacementRuleData rules = preset.placement.ToRuleData();
            StaticEntitiesGroupComponent group = entityManager.GetComponentData<StaticEntitiesGroupComponent>(groupEntity);
            SceneData sceneData;
            using (EntityQuery sceneDataQuery = entityManager.CreateEntityQuery(typeof(SceneData)))
            {
                sceneData = sceneDataQuery.GetSingleton<SceneData>();
            }
            float reach = MainScene.CalculateCullingMaxDistance(group.MeshLargestDimension, sceneData.CullingStartMeshSize,
                sceneData.CullingStartDistance, sceneData.CullingEndMeshSize, sceneData.CullingEndDistance);
            float cellDiagonal = field.CellSize * 1.5f;
            DynamicBuffer<StaticEntitySpawnSite> sites = entityManager.GetBuffer<StaticEntitySpawnSite>(groupEntity);
            HashSet<int> cells = new HashSet<int>();
            float minimumDepth = float.PositiveInfinity;
            float maximumDepth = 0.0f;
            float farthestOutside = 0.0f;
            int outsideSites = 0;
            int innerBandSites = 0;
            int outerBandSites = 0;
            for (int i = 0; i < sites.Length; i++)
            {
                StaticEntitySpawnSite site = sites[i];
                int x = Mathf.Clamp((int)((site.Position.x - field.Origin.x) / field.CellSize), 0, field.Resolution - 1);
                int z = Mathf.Clamp((int)((site.Position.z - field.Origin.z) / field.CellSize), 0, field.Resolution - 1);
                int cell = z * field.Resolution + x;
                cells.Add(cell);
                field.GetCell(cell, out float depth, out float slope, out float4 coverage, out float mask);
                float weight = mask * StaticEntityPlacementMath.DepthWeight(rules, depth) *
                               StaticEntityPlacementMath.SlopeWeight(rules, slope) *
                               StaticEntityPlacementMath.SubstrateWeight(rules, coverage);
                Require(weight >= StaticEntityPlacementMath.MinimumCellWeight,
                    preset.name + " site " + i + " lies on an unsuitable cell (depth " + depth + " m, slope " + slope + ").");

                float outside = field.DistanceToPlayableTile(site.Position.x, site.Position.z);
                float mapReach = math.ceil(reach);
                Require(outside <= mapReach + cellDiagonal,
                    preset.name + " site " + i + " lies " + outside + " m beyond the playable tile, farther than it streams in (" + mapReach + " m).");
                farthestOutside = math.max(farthestOutside, outside);
                if (outside > 0.0f)
                {
                    outsideSites++;
                    if (outside <= BorderBandMetres) outerBandSites++;
                }
                else if (DistanceInsidePlayableTile(field, site.Position.x, site.Position.z) <= BorderBandMetres)
                {
                    innerBandSites++;
                }

                float terrainY = SampleTerrainHeight(terrains, site.Position);
                Require(math.abs(site.Position.y - terrainY) < 0.1f, preset.name + " site " + i + " is not on the terrain surface.");
                minimumDepth = math.min(minimumDepth, -site.Position.y);
                maximumDepth = math.max(maximumDepth, -site.Position.y);

                float3 up = math.rotate(site.Rotation, math.up());
                // The spawner averages the ground over one placement cell either side so entities ignore small bumps.
                float step = field.CellSize;
                float dx = SampleTerrainHeight(terrains, site.Position + new float3(step, 0.0f, 0.0f)) -
                           SampleTerrainHeight(terrains, site.Position - new float3(step, 0.0f, 0.0f));
                float dz = SampleTerrainHeight(terrains, site.Position + new float3(0.0f, 0.0f, step)) -
                           SampleTerrainHeight(terrains, site.Position - new float3(0.0f, 0.0f, step));
                float3 normal = math.normalize(new float3(-dx, 2.0f * step, -dz));
                float3 expectedUp = math.normalize(math.lerp(math.up(), normal, preset.placement.groundAlignment));
                float alignment = math.dot(up, expectedUp);
                Require(alignment > 0.97f, preset.name + " site " + i + " does not follow its ground alignment (dot " + alignment + ").");
            }
            Require(cells.Count > sites.Length / 4, preset.name + " sites collapsed onto too few cells (" + cells.Count + ").");

            // Sites must continue past the playable tile's edge at the same density per unit of suitability.
            StaticEntityPlacementMap map = locationData.GetMap(preset.placement, reach);
            float innerBandWeight = 0.0f;
            float outerBandWeight = 0.0f;
            for (int cell = 0; cell < field.Resolution * field.Resolution; cell++)
            {
                float weight = map.GetCellWeight(cell);
                if (weight <= 0.0f) continue;
                float centreX = field.Origin.x + (cell % field.Resolution + 0.5f) * field.CellSize;
                float centreZ = field.Origin.z + (cell / field.Resolution + 0.5f) * field.CellSize;
                float outside = field.DistanceToPlayableTile(centreX, centreZ);
                if (outside > 0.0f)
                {
                    if (outside <= BorderBandMetres) outerBandWeight += weight;
                }
                else if (DistanceInsidePlayableTile(field, centreX, centreZ) <= BorderBandMetres)
                {
                    innerBandWeight += weight;
                }
            }
            float sitesPerWeight = sites.Length / map.TotalWeight;
            float expectedInner = innerBandWeight * sitesPerWeight;
            float expectedOuter = outerBandWeight * sitesPerWeight;
            string border = "no border check (too few expected sites)";
            if (expectedInner >= MinimumExpectedBandSites && expectedOuter >= MinimumExpectedBandSites)
            {
                float densityRatio = (outerBandSites / outerBandWeight) / (innerBandSites / innerBandWeight);
                Require(densityRatio > 0.7f && densityRatio < 1.4f,
                    preset.name + " density changes at the playable tile's edge (outside/inside " + densityRatio.ToString("F2") + ").");
                border = "border density outside/inside " + densityRatio.ToString("F2");
                continuedSpecies++;
            }
            return preset.name + ": " + sites.Length + " sites (" + group.SiteCountScale.ToString("F2") + " per requested, " +
                   outsideSites + " beyond the playable tile, up to " + farthestOutside.ToString("F0") + " of " +
                   reach.ToString("F0") + " m) on " + cells.Count + " cells, " + minimumDepth.ToString("F1") + "-" +
                   maximumDepth.ToString("F1") + " m, " + border + ". ";
        }

        private static float DistanceInsidePlayableTile(StaticEntityPlacementField field, float worldX, float worldZ)
        {
            float min = field.PlayableCellStart * field.CellSize;
            float max = (field.PlayableCellStart + field.PlayableResolution) * field.CellSize;
            float x = worldX - field.Origin.x;
            float z = worldZ - field.Origin.z;
            return math.min(math.min(x - min, max - x), math.min(z - min, max - z));
        }

        /// <summary>
        /// World height of whichever placement tile lies under the position, clamped into the placement area like the
        /// spawner's ground sampling.
        /// </summary>
        private static float SampleTerrainHeight(Terrain[,] terrains, float3 position)
        {
            Vector3 areaMin = terrains[0, 0].transform.position;
            Terrain last = terrains[terrains.GetLength(0) - 1, terrains.GetLength(1) - 1];
            Vector3 areaMax = last.transform.position + last.terrainData.size;
            position.x = math.clamp(position.x, areaMin.x, areaMax.x);
            position.z = math.clamp(position.z, areaMin.z, areaMax.z);
            for (int z = 0; z < terrains.GetLength(1); z++)
            {
                for (int x = 0; x < terrains.GetLength(0); x++)
                {
                    Terrain terrain = terrains[x, z];
                    Vector3 corner = terrain.transform.position;
                    Vector3 size = terrain.terrainData.size;
                    if (position.x >= corner.x && position.x <= corner.x + size.x &&
                        position.z >= corner.z && position.z <= corner.z + size.z)
                    {
                        return terrain.SampleHeight(position) + corner.y;
                    }
                }
            }
            throw new InvalidOperationException("[StaticEntityPlacementPlayModeValidation] " + position + " lies outside every placement terrain.");
        }

        /// <summary>
        /// Floating species must lie flat on the water line. A scaled habitat transform used to tilt them about 36 degrees.
        /// </summary>
        private static string ValidateSurfaceSites(EntityManager entityManager, Entity groupEntity, StaticEntityPreset preset)
        {
            DynamicBuffer<StaticEntitySpawnSite> sites = entityManager.GetBuffer<StaticEntitySpawnSite>(groupEntity);
            float minimumAlignment = 1.0f;
            for (int i = 0; i < sites.Length; i++)
            {
                StaticEntitySpawnSite site = sites[i];
                Require(math.abs(site.Position.y) < 0.05f, preset.name + " site " + i + " is not on the water line (y " + site.Position.y + ").");
                float alignment = math.dot(math.rotate(site.Rotation, math.up()), math.up());
                minimumAlignment = math.min(minimumAlignment, alignment);
                Require(alignment > 0.999f, preset.name + " site " + i + " is tilted on the water surface (dot " + alignment + ").");
            }
            return preset.name + ": " + sites.Length + " surface sites, all upright (min dot " + minimumAlignment.ToString("F4") + "). ";
        }

        private static IEnumerator WaitUntil(Func<bool> condition, double timeoutSeconds, string description)
        {
            double deadline = EditorApplication.timeSinceStartup + timeoutSeconds;
            while (!condition())
            {
                if (EditorApplication.timeSinceStartup > deadline) throw new TimeoutException("Timed out waiting for " + description + ".");
                yield return null;
            }
        }

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("[StaticEntityPlacementPlayModeValidation] " + message);
        }
    }
}
