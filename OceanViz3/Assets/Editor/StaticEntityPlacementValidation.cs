using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Unity.Mathematics;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace OceanViz3.Editor
{
    /// <summary>
    /// Validates static species placement: the shipped preset rules, suitability and missing-habitat reasons on
    /// synthetic seabeds, spawn maps that only weight suitable cells, and availability on every authored location.
    /// The authored-location report is logged so rule changes can be reviewed per location.
    /// </summary>
    public static class StaticEntityPlacementValidation
    {
        private const float TerrainSize = 64.0f;
        private const float TerrainHeight = 60.0f;
        private const int HeightmapResolution = 129;

        private static readonly string[] AuthoredLocations =
        {
            "Mediterranean", "NorthSea", "Pelagic", "MessinianSalinityCrisis", "Testing"
        };

        [MenuItem("Tools/OceanViz/Validate Static Entity Placement")]
        public static void Run()
        {
            if (EditorApplication.isPlaying) throw new InvalidOperationException("Run static placement validation in Edit Mode.");
            Dictionary<string, StaticEntityPreset> presets = LoadPresets();
            SeabedMaterialCatalog catalog = SeabedMaterialCatalog.Load();
            ValidateSyntheticReef(presets, catalog);
            ValidateSyntheticReasons(presets, catalog);
            string report = ValidateAuthoredLocations(presets);
            Debug.Log("[StaticEntityPlacementValidation] Passed: preset rules, synthetic suitability, reasons, spawn maps, and authored locations.\n" + report);
        }

        private static Dictionary<string, StaticEntityPreset> LoadPresets()
        {
            string path = Path.Combine(Application.streamingAssetsPath, "StaticEntities", "entity_properties.json");
            StaticPresetFile file = JsonUtility.FromJson<StaticPresetFile>("{ \"presets\": " + File.ReadAllText(path) + " }");
            Dictionary<string, StaticEntityPreset> presets = new Dictionary<string, StaticEntityPreset>();
            foreach (StaticEntityPreset preset in file.presets)
            {
                bool hasMeshHabitats = preset.habitats != null && preset.habitats.Length > 0;
                Require(preset.HasSeabedPlacement || hasMeshHabitats, preset.name + " needs seabed placement or mesh habitats.");
                if (preset.HasSeabedPlacement)
                {
                    Require(preset.placement.TryValidate(out string error), preset.name + " placement is invalid: " + error);
                }
                if (preset.habitats == null) preset.habitats = new string[0];
                presets.Add(preset.name, preset);
            }
            return presets;
        }

        // West: flat sand at 12 m. Middle: a rock wall rising to 3 m. East: a rock plateau at 3 m.
        private static void ValidateSyntheticReef(Dictionary<string, StaticEntityPreset> presets, SeabedMaterialCatalog catalog)
        {
            using (SyntheticSeabed seabed = new SyntheticSeabed(catalog, 0.0f, x =>
                   {
                       if (x < 24.0f) return -12.0f;
                       if (x < 30.0f) return -12.0f + (x - 24.0f) * 1.5f;
                       return -3.0f;
                   }, x => x >= 24.0f))
            {
                RequireAvailable(seabed, presets, "Posidonia Oceanica");
                RequireAvailable(seabed, presets, "Old Tire");
                RequireAvailable(seabed, presets, "Kelp");
                RequireAvailable(seabed, presets, "Bladderwrack");
                RequireAvailable(seabed, presets, "Red Coral");
                RequireAvailable(seabed, presets, "Sargassum");

                ValidateMapCells(seabed.Field, presets["Old Tire"].placement, "Old Tire");
                ValidateMapCells(seabed.Field, presets["Red Coral"].placement, "Red Coral");
                ValidateMapCells(seabed.Field, presets["Posidonia Oceanica"].placement, "Posidonia Oceanica");
            }
        }

        private static void ValidateSyntheticReasons(Dictionary<string, StaticEntityPreset> presets, SeabedMaterialCatalog catalog)
        {
            using (SyntheticSeabed deep = new SyntheticSeabed(catalog, 0.0f, x => -300.0f - x * 0.1f, x => x >= 32.0f))
            {
                RequireReason(deep, presets, "Kelp", "too deep here");
                RequireReason(deep, presets, "Red Coral", "too deep here");
                RequireAvailable(deep, presets, "Old Tire");
            }
            using (SyntheticSeabed shallowSand = new SyntheticSeabed(catalog, 0.0f, x => -2.0f, x => false))
            {
                RequireReason(shallowSand, presets, "Red Coral", "too shallow here");
                RequireReason(shallowSand, presets, "Kelp", "no rock or gravel at a suitable depth");
                RequireAvailable(shallowSand, presets, "CardiumBivalve");
            }
            using (SyntheticSeabed flatRock = new SyntheticSeabed(catalog, 0.0f, x => -30.0f, x => true))
            {
                RequireReason(flatRock, presets, "Red Coral", "no steep enough ground");
                RequireAvailable(flatRock, presets, "Coralline Algae");
            }
            using (SyntheticSeabed steepSand = new SyntheticSeabed(catalog, 0.0f, x => -10.0f - x * 0.8f, x => false))
            {
                RequireReason(steepSand, presets, "Old Tire", "no flat enough ground");
                RequireReason(steepSand, presets, "Wrecked Boat", "no flat enough ground");
            }
        }

        // Every weighted map cell must satisfy the hard limits of its rules.
        private static void ValidateMapCells(StaticEntityPlacementField field, StaticEntityPlacementRules rules, string species)
        {
            StaticEntityPlacementMap map = field.BuildMap(rules.ToRuleData());
            try
            {
                Require(map.TotalWeight > 0.0f, species + " map must contain suitable cells.");
                Require(math.abs(map.TotalWeight - map.PlayableWeight) <= map.TotalWeight * 0.0001f,
                    species + " map without reach must only weight the playable tile.");
                int weightedCells = 0;
                for (int i = 0; i < field.Resolution * field.Resolution; i++)
                {
                    float weight = map.GetCellWeight(i);
                    if (weight <= 0.0f) continue;
                    weightedCells++;
                    field.GetCell(i, out float depth, out float slope, out float4 coverage, out float mask);
                    Require(depth >= rules.minDepth && depth <= rules.maxDepth,
                        species + " weighted a cell at " + depth + " m outside " + rules.minDepth + "-" + rules.maxDepth + " m.");
                    Require(slope >= rules.minSlope && slope <= rules.maxSlope,
                        species + " weighted a cell at " + slope + " degrees outside " + rules.minSlope + "-" + rules.maxSlope + ".");
                    Require(math.dot(coverage, rules.substrate.ToFloat4()) > 0.0f, species + " weighted a cell without accepted material.");
                    Require(mask > 0.0f, species + " weighted a masked-out cell.");
                }
                Require(weightedCells > 0, species + " map must weight at least one cell.");
            }
            finally
            {
                map.CumulativeWeights.Dispose();
            }
        }

        private static string ValidateAuthoredLocations(Dictionary<string, StaticEntityPreset> presets)
        {
            StringBuilder report = new StringBuilder();
            HashSet<string> waterSurface = new HashSet<string> { "WaterSurface" };
            foreach (string location in AuthoredLocations)
            {
                string path = "Assets/Scenes/Locations/" + location + "Location/" + location + ".unity";
                Scene scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
                StaticEntityLocationDataCache cache = new StaticEntityLocationDataCache();
                try
                {
                    LocationScript locationScript = FindLocationScript(scene);
                    cache.Prepare(locationScript);
                    StaticEntityLocationDataCache.LocationData data = cache.GetPrepared(locationScript);
                    StaticEntityPlacementField field = data.PlacementField;
                    report.Append(location).Append(" (seabed ").Append(field.MinimumSubmergedDepth.ToString("F0")).Append("-")
                        .Append(field.MaximumSubmergedDepth.ToString("F0")).Append(" m): ");
                    List<string> unavailable = new List<string>();
                    int availableCount = 0;
                    foreach (StaticEntityPreset preset in presets.Values)
                    {
                        StaticSpeciesAvailability availability = data.GetSpeciesAvailability(preset, waterSurface);
                        if (availability.IsAvailable)
                        {
                            availableCount++;
                        }
                        else
                        {
                            unavailable.Add(preset.name + " (" + availability.Reason + ")");
                        }
                    }
                    report.Append(availableCount).Append(" available; unavailable: ");
                    if (unavailable.Count == 0) report.Append("none");
                    report.Append(string.Join(", ", unavailable)).Append('\n');

                    if (location == "Mediterranean")
                    {
                        Require(data.GetSpeciesAvailability(presets["Posidonia Oceanica"], waterSurface).IsAvailable, "Mediterranean must host Posidonia.");
                        Require(data.GetSpeciesAvailability(presets["Old Tire"], waterSurface).IsAvailable, "Mediterranean must host Old Tire.");
                    }
                    if (location == "Pelagic")
                    {
                        StaticSpeciesAvailability kelp = data.GetSpeciesAvailability(presets["Kelp"], waterSurface);
                        Require(!kelp.IsAvailable && kelp.Reason == "too deep here", "Pelagic seabed at 200 m must be too deep for kelp.");
                    }
                }
                finally
                {
                    cache.Dispose();
                    EditorSceneManager.CloseScene(scene, true);
                }
            }
            return report.ToString();
        }

        private static LocationScript FindLocationScript(Scene scene)
        {
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                LocationScript locationScript = root.GetComponentInChildren<LocationScript>(true);
                if (locationScript != null) return locationScript;
            }
            throw new InvalidOperationException("No LocationScript in " + scene.path);
        }

        private static void RequireAvailable(SyntheticSeabed seabed, Dictionary<string, StaticEntityPreset> presets, string species)
        {
            StaticSpeciesAvailability availability = seabed.Availability(presets[species]);
            Require(availability.IsAvailable, species + " should be available on synthetic seabed '" + seabed.Name + "' but reported: " + availability.Reason);
        }

        private static void RequireReason(SyntheticSeabed seabed, Dictionary<string, StaticEntityPreset> presets, string species, string reason)
        {
            StaticSpeciesAvailability availability = seabed.Availability(presets[species]);
            string actual = "available";
            if (!availability.IsAvailable) actual = "'" + availability.Reason + "'";
            Require(!availability.IsAvailable && availability.Reason == reason,
                species + " on synthetic seabed '" + seabed.Name + "' should report '" + reason + "' but was " + actual + ".");
        }

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("[StaticEntityPlacementValidation] " + message);
        }

        [Serializable]
        private class StaticPresetFile
        {
            public StaticEntityPreset[] presets;
        }

        /// <summary>In-memory terrain whose height and rock/sand split vary along X only; water surface at Y = 0.</summary>
        private sealed class SyntheticSeabed : IDisposable
        {
            private static int count;
            private readonly StaticEntityLocationDataCache.LocationData data;
            private readonly TerrainData terrainData;
            public string Name { get; }
            public StaticEntityPlacementField Field => data.PlacementField;

            public SyntheticSeabed(SeabedMaterialCatalog catalog, float baseY, Func<float, float> worldHeightAtX, Func<float, bool> isRockAtX)
            {
                Name = "synthetic " + (++count);
                ProceduralTerrainMaterials palette = Resources.Load<ProceduralTerrainMaterials>("ProceduralTerrainMaterials");
                Require(palette != null, "The procedural palette provides the rock and sand terrain layers.");
                terrainData = new TerrainData { heightmapResolution = HeightmapResolution };
                terrainData.size = new Vector3(TerrainSize, TerrainHeight, TerrainSize);
                terrainData.terrainLayers = new[] { palette.Rock(SeabedRockType.Generic), palette.sand };
                terrainData.alphamapResolution = 64;

                float minimumY = float.PositiveInfinity;
                for (int x = 0; x < HeightmapResolution; x++)
                    minimumY = Mathf.Min(minimumY, worldHeightAtX(x / (float)(HeightmapResolution - 1) * TerrainSize));
                Vector3 position = new Vector3(0.0f, minimumY - 1.0f + baseY, 0.0f);
                float[,] heights = new float[HeightmapResolution, HeightmapResolution];
                for (int z = 0; z < HeightmapResolution; z++)
                    for (int x = 0; x < HeightmapResolution; x++)
                    {
                        float worldX = x / (float)(HeightmapResolution - 1) * TerrainSize;
                        heights[z, x] = Mathf.Clamp01((worldHeightAtX(worldX) - position.y) / TerrainHeight);
                    }
                terrainData.SetHeights(0, 0, heights);

                int alphaResolution = terrainData.alphamapResolution;
                float[,,] alphamaps = new float[alphaResolution, alphaResolution, 2];
                for (int z = 0; z < alphaResolution; z++)
                    for (int x = 0; x < alphaResolution; x++)
                    {
                        int layer = 1;
                        if (isRockAtX(x / (float)(alphaResolution - 1) * TerrainSize)) layer = 0;
                        alphamaps[z, x, layer] = 1.0f;
                    }
                terrainData.SetAlphamaps(0, 0, alphamaps);

                StaticEntityPlacementArea area = StaticEntityPlacementArea.FromTerrainData(terrainData, position);
                StaticEntityPlacementField field = StaticEntityPlacementField.Build(area, new List<Texture2D>(), catalog, Name);
                data = new StaticEntityLocationDataCache.LocationData(default, area, field);
            }

            public StaticSpeciesAvailability Availability(StaticEntityPreset preset)
            {
                return data.GetSpeciesAvailability(preset, new HashSet<string> { "WaterSurface" });
            }

            public void Dispose()
            {
                data.Dispose();
                UnityEngine.Object.DestroyImmediate(terrainData);
            }
        }
    }
}
