using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityEngine;
using System.Linq;
using Unity.Entities;
using Unity.Mathematics;
using GLTFast;

namespace OceanViz3
{
/// <summary>
/// Manages presets for both dynamic and static entities in the simulation.
/// This singleton class is responsible for loading and providing access to entity presets from JSON files.
/// </summary>
public class GroupPresetsManager : MonoBehaviour
{
    private static GroupPresetsManager instance;
    
    /// <summary>
    /// Singleton instance that ensures only one GroupPresetsManager exists in the scene.
    /// Creates a new GameObject with this component if none exists.
    /// </summary>
    public static GroupPresetsManager Instance
    {
        get
        {
            if (instance == null)
            {
                instance = UnityEngine.Object.FindFirstObjectByType<GroupPresetsManager>();
                if (instance == null)
                {
                    GameObject go = new GameObject("GroupPresetsManager");
                    instance = go.AddComponent<GroupPresetsManager>();
                }
            }
            return instance;
        }
    }
    
    /// <summary>
    /// Collection of presets for dynamic entities (e.g., boid groups, moving objects)
    /// Loaded from JSON files in the StreamingAssets/DynamicEntities folder
    /// </summary>
    public List<DynamicEntityPreset> dynamicEntitiesPresetsList = new List<DynamicEntityPreset>();

    /// <summary>
    /// Collection of presets for static entities using ECS
    /// Loaded from JSON files in the StreamingAssets/StaticEntities folder
    /// </summary>
    public List<StaticEntityPreset> staticEntitiesPresetsList = new List<StaticEntityPreset>();
    
    /// <summary>
    /// Indicates whether the manager has finished loading presets and is ready for use
    /// </summary>
    public bool IsReady { get; private set; } = true;

    private World world;
    private EntityManager entityManager;

    private void Awake()
    {
        if (instance == null)
        {
            instance = this;
            DontDestroyOnLoad(gameObject);
            
            // Initialize lists
            dynamicEntitiesPresetsList = new List<DynamicEntityPreset>();
            staticEntitiesPresetsList = new List<StaticEntityPreset>();
            
            // Initialize ECS components
            world = World.DefaultGameObjectInjectionWorld;
            entityManager = world.EntityManager;
            
            UpdatePresets();
        }
        else
        {
            Destroy(gameObject);
        }
    }
    
    /// <summary>
    /// Reloads all presets from the StreamingAssets directory.
    /// Called during initialization and when preset files are modified.
    /// Sets IsReady to false while loading and true when complete.
    /// </summary>
    public void UpdatePresets()
    {
        IsReady = false;
        
        dynamicEntitiesPresetsList = new List<DynamicEntityPreset>();
        staticEntitiesPresetsList = new List<StaticEntityPreset>();

        // Read dynamic entity presets
        string dynamicPresetsPath = Path.Combine(Application.streamingAssetsPath, "DynamicEntities");
        ReadDynamicPresets(dynamicPresetsPath, dynamicEntitiesPresetsList);

        // Read static entity presets
        string staticPresetsPath = Path.Combine(Application.streamingAssetsPath, "StaticEntities");
        ReadStaticPresets(staticPresetsPath, staticEntitiesPresetsList);

        IsReady = true;
    }

    /// <summary>
    /// Reads preset files from the specified folder and deserializes them into the provided list.
    /// Handles both dynamic and static entity preset types through generic implementation.
    /// </summary>
    /// <typeparam name="T">The type of preset to deserialize (DynamicEntityPreset or StaticEntityPreset)</typeparam>
    /// <param name="folderPath">Path to the folder containing JSON preset files</param>
    /// <param name="presetList">List to populate with the deserialized presets</param>
    private void ReadDynamicPresets<T>(string folderPath, List<T> presetList) where T : class
    {
        string filePath = Path.Combine(folderPath, "entity_properties.json");

        if (!File.Exists(filePath))
        {
            Debug.LogError($"[GroupPresetsManager] entity_properties.json not found in {folderPath}");
            return;
        }
        
        Debug.Log($"[GroupPresetsManager] Reading dynamic presets from {filePath}");
        
        try
        {
            string jsonContent = File.ReadAllText(filePath);
            LogUnknownPresetKeys<T>(jsonContent, Path.GetFileName(filePath));
            // Wrap the JSON content in a container object
            string wrappedJson = $"{{ \"presets\": {jsonContent} }}";

            // Deserialize the wrapped JSON into a temporary wrapper class
            var wrapper = JsonUtility.FromJson<PresetWrapper<T>>(wrappedJson);

            if (wrapper != null && wrapper.presets != null)
            {
                HashSet<string> presetNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var preset in wrapper.presets)
                {
                    if (preset is DynamicEntityPreset dynamicPreset)
                    {
                        if (!presetNames.Add(dynamicPreset.name))
                        {
                            string duplicateMessage = $"[GroupPresetsManager] Duplicate dynamic preset name '{dynamicPreset.name}' in {Path.GetFileName(filePath)}.";
                            Debug.Assert(false, duplicateMessage);
                            Debug.LogError(duplicateMessage);
                            continue;
                        }

                        // Validate dynamic preset
                        if (dynamicPreset.habitats == null || dynamicPreset.habitats.Length == 0)
                        {
                            Debug.LogError($"[GroupPresetsManager] Invalid preset in {Path.GetFileName(filePath)}: {dynamicPreset.name} has no habitats defined");
                            continue;
                        }
                        Debug.Assert(dynamicPreset.water_current_influence >= -1.0f, $"[GroupPresetsManager] Invalid preset in {Path.GetFileName(filePath)}: {dynamicPreset.name} water_current_influence must be -1 or non-negative");
                        if (dynamicPreset.water_current_influence < -1.0f)
                        {
                            Debug.LogError($"[GroupPresetsManager] Invalid preset in {Path.GetFileName(filePath)}: {dynamicPreset.name} water_current_influence must be -1 or non-negative");
                            continue;
                        }
                        Debug.Log($"[GroupPresetsManager] Loaded dynamic preset: {dynamicPreset.name} with {dynamicPreset.habitats.Length} habitats: {string.Join(", ", dynamicPreset.habitats)}");
                    }
                    presetList.Add(preset);
                }
            }
            else
            {
                Debug.LogError($"[GroupPresetsManager] Failed to parse presets from JSON file: {filePath}");
            }
        }
        catch (Exception e)
        {
            Debug.LogError($"[GroupPresetsManager] Error reading preset file {filePath}: {e.Message}\n{e.StackTrace}");
        }

        Debug.Log($"[GroupPresetsManager] Successfully loaded {presetList.Count} presets from {filePath}");
    }

    /// <summary>
    /// Reads and validates static entity presets, ensuring they have required ECS components
    /// </summary>
    private void ReadStaticPresets<T>(string folderPath, List<T> presetList) where T : class
    {
        string filePath = Path.Combine(folderPath, "entity_properties.json");

        if (!File.Exists(filePath))
        {
            Debug.LogError($"[GroupPresetsManager] entity_properties.json not found in {folderPath}");
            return;
        }
        
        Debug.Log($"[GroupPresetsManager] Reading static presets from {filePath}");
        
        try
        {
            string jsonContent = File.ReadAllText(filePath);
            LogUnknownPresetKeys<T>(jsonContent, Path.GetFileName(filePath));
            // Wrap the JSON content in a container object
            string wrappedJson = $"{{ \"presets\": {jsonContent} }}";

            // Deserialize the wrapped JSON into a temporary wrapper class
            var wrapper = JsonUtility.FromJson<PresetWrapper<T>>(wrappedJson);

            if (wrapper != null && wrapper.presets != null)
            {
                HashSet<string> presetNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var preset in wrapper.presets)
                {
                    if (preset is StaticEntityPreset staticPreset)
                    {
                        if (!presetNames.Add(staticPreset.name))
                        {
                            string duplicateMessage = $"[GroupPresetsManager] Duplicate static preset name '{staticPreset.name}' in {Path.GetFileName(filePath)}.";
                            Debug.Assert(false, duplicateMessage);
                            Debug.LogError(duplicateMessage);
                            continue;
                        }

                        // Validate static preset: seabed species need valid placement rules, mesh-only species need habitat names.
                        bool hasMeshHabitats = staticPreset.habitats != null && staticPreset.habitats.Length > 0;
                        if (!staticPreset.HasSeabedPlacement && !hasMeshHabitats)
                        {
                            Debug.LogError($"[GroupPresetsManager] Invalid preset in {Path.GetFileName(filePath)}: {staticPreset.name} defines neither seabed placement nor mesh habitats");
                            continue;
                        }
                        if (staticPreset.HasSeabedPlacement && !staticPreset.placement.TryValidate(out string placementError))
                        {
                            Debug.LogError($"[GroupPresetsManager] Invalid placement in {Path.GetFileName(filePath)} for {staticPreset.name}: {placementError}");
                            continue;
                        }
                        if (staticPreset.habitats == null)
                        {
                            staticPreset.habitats = new string[0];
                        }
                        if (!ValidateRequiredAssets(staticPreset))
                        {
                            continue;
                        }
                    }
                    presetList.Add(preset);
                }
            }
            else
            {
                Debug.LogError($"[GroupPresetsManager] Failed to parse presets from JSON file: {filePath}");
            }
        }
        catch (Exception e)
        {
            Debug.LogError($"[GroupPresetsManager] Error reading preset file {filePath}: {e.Message}\n{e.StackTrace}");
        }

        Debug.Log($"[GroupPresetsManager] Successfully loaded {presetList.Count} presets from {filePath}");
    }

    public DynamicEntityPreset GetDynamicPresetByName(string name)
    {
        return dynamicEntitiesPresetsList.FirstOrDefault(p => p.name == name);
    }

    /// <summary>
    /// Retrieves a static entity preset by its name.
    /// </summary>
    /// <param name="name">Name of the preset to find</param>
    /// <returns>The found preset, or null if not found</returns>
    public StaticEntityPreset GetStaticPresetByName(string name)
    {
        return staticEntitiesPresetsList.FirstOrDefault(p => p.name == name);
    }
    
    /// <summary>
    /// Wrapper class used for deserializing JSON arrays of presets
    /// </summary>
    [Serializable]
    private class PresetWrapper<T>
    {
        public T[] presets;
    }

    /// <summary>
    /// Logs an error for every top-level preset key that has no matching serialized field on T.
    /// JsonUtility silently ignores such keys, so a misspelled or renamed key would otherwise load as the field default.
    /// </summary>
    private static void LogUnknownPresetKeys<T>(string jsonContent, string fileName)
    {
        HashSet<string> knownFields = new HashSet<string>(StringComparer.Ordinal);
        foreach (FieldInfo field in typeof(T).GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        {
            if (field.IsPublic || field.IsDefined(typeof(SerializeField), false))
            {
                knownFields.Add(field.Name);
            }
        }

        JArray presets = JArray.Parse(jsonContent);
        foreach (JToken presetToken in presets)
        {
            JObject presetObject = (JObject)presetToken;
            string presetName = (string)presetObject["name"];
            foreach (JProperty property in presetObject.Properties())
            {
                if (!knownFields.Contains(property.Name))
                {
                    Debug.LogError($"[GroupPresetsManager] Unknown key '{property.Name}' in preset '{presetName}' in {fileName}; it is ignored. Check the spelling against {typeof(T).Name}.");
                }
            }
        }
    }

    /// <summary>
    /// Checks that a static preset's asset folder can be loaded: model variants numbered model1.glb, model2.glb, ...
    /// without gaps, plus base_color.png and normal.png. Logs an error and returns false otherwise, so the preset is
    /// left out of the species list instead of failing when a user adds it. Files the loader ignores are logged as
    /// warnings so misnamed textures are noticed.
    /// </summary>
    private static bool ValidateRequiredAssets(StaticEntityPreset preset)
    {
        if (!StaticEntityAssetFiles.TryResolve(preset.name, out StaticEntityAssetFiles files, out string error))
        {
            Debug.LogError($"[GroupPresetsManager] Static preset '{preset.name}' is skipped: {error}");
            return false;
        }

        if (files.UnrecognizedFileNames.Length > 0)
        {
            Debug.LogWarning($"[GroupPresetsManager] Static preset '{preset.name}' has files the loader ignores: {string.Join(", ", files.UnrecognizedFileNames)}. " +
                             $"Supported names: model1.glb, model2.glb, ..., {StaticEntityAssetFiles.BaseColorFileName}, {StaticEntityAssetFiles.NormalFileName}, " +
                             $"{StaticEntityAssetFiles.MetallicFileName}, {StaticEntityAssetFiles.RoughnessFileName}, {StaticEntityAssetFiles.EmissionFileName}.");
        }

        return true;
    }
}
}

