using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace OceanViz3.Editor
{
    /// <summary>
    /// Writes the project's terrain layer to seabed material assignments into Resources/SeabedMaterialCatalog.
    /// Each terrain layer asset carries its seabed material as one asset label (SeabedRock, SeabedSand,
    /// SeabedGravel or SeabedMud), so adding a location needs no code change: label its layers and rebuild.
    /// The rebuild fails with logged errors, without writing the catalog, when a layer used by an authored
    /// location (a folder in StreamingAssets/Locations) has no seabed label or more than one, or when the
    /// procedural palette layers disagree with their channels.
    /// </summary>
    public static class SeabedMaterialCatalogBuilder
    {
        private const string AssetPath = "Assets/Resources/" + SeabedMaterialCatalog.ResourcePath + ".asset";
        private const string LabelPrefix = "Seabed";
        private const string TerrainLayerExtension = ".terrainlayer";

        /// <summary>The asset label that assigns <paramref name="material"/> to a terrain layer, e.g. SeabedRock.</summary>
        public static string LabelFor(SeabedMaterial material)
        {
            return LabelPrefix + material;
        }

        [MenuItem("Tools/OceanViz/Rebuild Seabed Material Catalog")]
        public static void Rebuild()
        {
            List<string> errors = new List<string>();
            List<SeabedMaterialCatalog.Entry> entries = CollectLabelledLayers(errors);
            RequireLocationLayersLabelled(errors);

            ProceduralTerrainMaterials palette = Resources.Load<ProceduralTerrainMaterials>("ProceduralTerrainMaterials");
            if (palette == null)
            {
                errors.Add("- Resources/ProceduralTerrainMaterials is missing; run Tools > OceanViz > Rebuild Procedural Material Palette.");
            }
            else
            {
                if (palette.rocks == null || palette.rocks.Length != ProceduralTerrainMaterials.RockTypeCount)
                {
                    errors.Add("- The procedural palette needs one rock layer per rock type; run Tools > OceanViz > Rebuild Procedural Material Palette.");
                }
                else
                {
                    foreach (TerrainLayer rock in palette.rocks) RequireMaterial(entries, rock, SeabedMaterial.Rock, errors);
                }
                RequireMaterial(entries, palette.sand, SeabedMaterial.Sand, errors);
                RequireMaterial(entries, palette.coarse, SeabedMaterial.Gravel, errors);
                RequireMaterial(entries, palette.mud, SeabedMaterial.Mud, errors);
            }

            if (errors.Count > 0)
            {
                string message = "[SeabedMaterialCatalogBuilder] The seabed material catalog was not written:\n" + string.Join("\n", errors) +
                                 "\nGive each terrain layer exactly one of the labels " + string.Join(", ", AllLabels()) +
                                 " (asset labels at the bottom of the layer's Inspector), then rebuild.";
                Debug.LogError(message);
                throw new InvalidOperationException(message);
            }

            SeabedMaterialCatalog catalog = AssetDatabase.LoadAssetAtPath<SeabedMaterialCatalog>(AssetPath);
            if (catalog == null)
            {
                catalog = ScriptableObject.CreateInstance<SeabedMaterialCatalog>();
                AssetDatabase.CreateAsset(catalog, AssetPath);
            }
            catalog.entries.Clear();
            catalog.entries.AddRange(entries);
            EditorUtility.SetDirty(catalog);
            AssetDatabase.SaveAssetIfDirty(catalog);
            Debug.Log("[SeabedMaterialCatalogBuilder] Wrote " + catalog.entries.Count + " terrain layer assignments to " + AssetPath + ".");
        }

        // Every terrain layer in the project with a seabed label, in asset path order so the catalog is stable.
        private static List<SeabedMaterialCatalog.Entry> CollectLabelledLayers(List<string> errors)
        {
            List<string> paths = new List<string>();
            foreach (string guid in AssetDatabase.FindAssets("t:TerrainLayer"))
            {
                paths.Add(AssetDatabase.GUIDToAssetPath(guid));
            }
            paths.Sort(StringComparer.Ordinal);

            List<SeabedMaterialCatalog.Entry> entries = new List<SeabedMaterialCatalog.Entry>();
            foreach (string path in paths)
            {
                TerrainLayer layer = AssetDatabase.LoadAssetAtPath<TerrainLayer>(path);
                Debug.Assert(layer != null, "FindAssets returned a path without a TerrainLayer: " + path);
                List<SeabedMaterial> materials = ReadMaterials(layer);
                if (materials.Count > 1)
                {
                    errors.Add("- " + path + " has more than one seabed label.");
                }
                else if (materials.Count == 1)
                {
                    entries.Add(new SeabedMaterialCatalog.Entry { layer = layer, material = materials[0] });
                }
            }
            return entries;
        }

        private static List<SeabedMaterial> ReadMaterials(TerrainLayer layer)
        {
            List<SeabedMaterial> materials = new List<SeabedMaterial>();
            string[] labels = AssetDatabase.GetLabels(layer);
            foreach (SeabedMaterial material in Enum.GetValues(typeof(SeabedMaterial)))
            {
                if (Array.IndexOf(labels, LabelFor(material)) >= 0)
                {
                    materials.Add(material);
                }
            }
            return materials;
        }

        // Authored terrains read their alphamaps through the catalog, so every layer they use needs a material.
        private static void RequireLocationLayersLabelled(List<string> errors)
        {
            foreach (string location in OceanVizBuildContentCatalog.GetLocationFolderNames())
            {
                string scenePath = OceanVizBuildContentCatalog.GetLocationScenePath(location, false);
                if (scenePath.Length == 0)
                {
                    errors.Add("- Location " + location + " has no scene named " + location + ".unity under Assets/Scenes/Locations.");
                    continue;
                }
                foreach (string dependency in AssetDatabase.GetDependencies(scenePath, true))
                {
                    if (!dependency.EndsWith(TerrainLayerExtension, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    TerrainLayer layer = AssetDatabase.LoadAssetAtPath<TerrainLayer>(dependency);
                    Debug.Assert(layer != null, "Missing TerrainLayer at dependency path " + dependency);
                    if (ReadMaterials(layer).Count == 0)
                    {
                        errors.Add("- " + dependency + " (used by location " + location + ") has no seabed label.");
                    }
                }
            }
        }

        // Procedural coverage channels are written straight into the palette layers, so their catalog meaning must match.
        private static void RequireMaterial(List<SeabedMaterialCatalog.Entry> entries, TerrainLayer layer, SeabedMaterial expected, List<string> errors)
        {
            if (layer == null)
            {
                errors.Add("- The procedural palette is missing its " + expected + " layer.");
                return;
            }
            foreach (SeabedMaterialCatalog.Entry entry in entries)
            {
                if (entry.layer == layer && entry.material == expected)
                {
                    return;
                }
            }
            errors.Add("- Procedural palette layer " + AssetDatabase.GetAssetPath(layer) + " must be labelled " + LabelFor(expected) + ".");
        }

        private static List<string> AllLabels()
        {
            List<string> labels = new List<string>();
            foreach (SeabedMaterial material in Enum.GetValues(typeof(SeabedMaterial)))
            {
                labels.Add(LabelFor(material));
            }
            return labels;
        }
    }
}
