using UnityEngine;
using System.Collections.Generic;
using OceanViz3;
using System.Linq;

/// <summary>
/// Provides an API interface for controlling the simulation, including entity spawning, 
/// view management, and environmental settings.
/// </summary>
public class SimulationAPI : MonoBehaviour
{
    private MainScene mainScene;
    private Queue<System.Action> apiCallQueue = new Queue<System.Action>();
    /// <summary>
    /// Tracks which IAPICallsExecutor instances have already executed to prevent duplicate setup calls.
    /// An executor instance is expected to run once per scene load; when a location is unloaded and
    /// loaded again, new executor instances will run as they will have different references.
    /// </summary>
    private readonly HashSet<IAPICallsExecutor> executedExecutors = new HashSet<IAPICallsExecutor>();
    
    [SerializeField] private int apiCallIntervalFrames = 1; // Delay between API calls in frames
    private int framesSinceLastApiCall = 0;
    [SerializeField] private MonoBehaviour simulationSetupComponent; // Should implement IAPICallsExecutor

    public void Setup(MainScene mainScene)
    {
        this.mainScene = mainScene;

        // Run any setup executors that are already loaded (e.g., on the main scene or first location).
        // New executors discovered later (for newly loaded locations) are triggered from OnLocationReady.
        RunPendingExecutors();
        // StartCoroutine(RunTestFunctions2AfterDelay());
    }

    /// <summary>
    /// Returns the MainScene associated with this SimulationAPI.
    /// </summary>
    public MainScene GetMainScene()
    {
        Debug.Assert(mainScene != null, "SimulationAPI mainScene is null. Setup must be called before accessing it.");
        return mainScene;
    }

    private System.Collections.IEnumerator RunTestFunctions2AfterDelay()
    {
        yield return new WaitForSeconds(5f);
        RunDelayedTestCalls();
    }
    
    /// <summary>
    /// Discovers and executes any IAPICallsExecutor components that have not yet run.
    /// This is called once from Setup (for already loaded scenes) and again whenever a new
    /// location becomes ready (from SimulationModeManager.OnLocationReady), ensuring that
    /// per-location setup components execute exactly once per load.
    /// </summary>
    public void RunPendingExecutors()
    {
        Debug.Assert(mainScene != null, "[SimulationAPI] mainScene is null in RunPendingExecutors. Setup must be called before running executors.");

        List<IAPICallsExecutor> executorsToRun = new List<IAPICallsExecutor>();

        // Prefer explicit reference first
        if (simulationSetupComponent != null)
        {
            IAPICallsExecutor explicitExecutor = simulationSetupComponent as IAPICallsExecutor;
            Debug.Assert(explicitExecutor != null, "Assigned Simulation Setup Component does not implement IAPICallsExecutor.");
            if (explicitExecutor != null)
            {
                bool alreadyExecuted = executedExecutors.Contains(explicitExecutor);
                if (!alreadyExecuted)
                {
                    executorsToRun.Add(explicitExecutor);
                }
            }
        }

        // Then scan all behaviours in loaded scenes
        MonoBehaviour[] allBehaviours = FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None);
        if (allBehaviours != null)
        {
            for (int i = 0; i < allBehaviours.Length; i++)
            {
                MonoBehaviour behaviour = allBehaviours[i];
                if (behaviour == null)
                {
                    continue;
                }
                IAPICallsExecutor candidate = behaviour as IAPICallsExecutor;
                if (candidate == null)
                {
                    continue;
                }

                bool alreadyExecuted = executedExecutors.Contains(candidate);
                if (alreadyExecuted)
                {
                    continue;
                }

                bool alreadyQueued = executorsToRun.Contains(candidate);
                if (!alreadyQueued)
                {
                    executorsToRun.Add(candidate);
                }
            }
        }

        if (executorsToRun.Count == 0)
        {
            if (executedExecutors.Count == 0)
            {
                Debug.Log("[SimulationAPI] No simulation setup executors found; skipping scripted setup.");
            }
            return;
        }

        for (int i = 0; i < executorsToRun.Count; i++)
        {
            IAPICallsExecutor executor = executorsToRun[i];
            if (executor == null)
            {
                continue;
            }

            try
            {
                executor.Execute(this);
                executedExecutors.Add(executor);
            }
            catch (System.Exception e)
            {
                Debug.LogError("[SimulationAPI] Error while executing IAPICallsExecutor: " + e);
            }
        }

        // // Switch location
        // SetLocation("Testing");
                
        // // Set view count
        // SetViewCount(2);
        
        // // Spawn dynamic preset
        // SpawnEntityGroup("Sea Bass", "Sea Bass 1");
        // SetEntityGroupPopulation("Sea Bass 1", 0.1f);
        // SetEntityGroupViewVisibility("Sea Bass 1", 0, 0.25f);
        // SetEntityGroupViewVisibility("Sea Bass 1", 1, 0.75f);
        
        // // // Spawn static preset
        // SpawnEntityGroup("Cystoseira", "Cystoseira 1");
        // SetEntityGroupPopulation("Cystoseira 1", 0.1f);
        // SetEntityGroupViewVisibility("Cystoseira 1", 0, 0.25f);
        // SetEntityGroupViewVisibility("Cystoseira 1", 1, 0.75f);

        // // Set turbidity for views
        // SetTurbidityForView(0, 0.33f);
        // SetTurbidityForView(1, 0.66f);
        
        
        
        // Western Med shot 1
        // SpawnEntityGroup("Sea Bass", "Sea Bass 1");
        // SetEntityGroupPopulation("Sea Bass 1", 0.3f);
        
        // SpawnEntityGroup("Mediterranean Parrotfish", "Mediterranean Parrotfish 1");
        // SetEntityGroupPopulation("Mediterranean Parrotfish 1", 0.2f);

        // SpawnEntityGroup("Posidonia Oceanica", "Posidonia Oceanica 1");
        // SetEntityGroupPopulation("Posidonia Oceanica 1", 0.2f);
        
        // SpawnEntityGroup("Fishing Net", "Fishing Net 1");
        // SetEntityGroupPopulation("Fishing Net 1", 0.6f);

        // SpawnEntityGroup("Rusted Wheel Rim", "Rusted Wheel Rim 1");
        // SetEntityGroupPopulation("Rusted Wheel Rim 1", 1.0f);
        
        // SpawnEntityGroup("Old Tire", "Old Tire 1");
        // SetEntityGroupPopulation("Old Tire 1", 1.0f);
        
        // SetTurbidityForView(0, -0.43f);
        
        
        // Western Med shot 3
        // SpawnEntityGroup("Sea Bass", "Sea Bass 1");
        // SetEntityGroupPopulation("Sea Bass 1", 0.1f);
        
        // SpawnEntityGroup("Mediterranean Parrotfish", "Mediterranean Parrotfish 1");
        // SetEntityGroupPopulation("Mediterranean Parrotfish 1", 0.2f);

        // SpawnEntityGroup("Posidonia Oceanica", "Posidonia Oceanica 1");
        // SetEntityGroupPopulation("Posidonia Oceanica 1", 0.1f);
        
        // SetTurbidityForView(0, 0.23f);
        
        
        
        // // Messinian Salinity Crisis shot 1
        // SpawnEntityGroup("Myctophids", "Myctophids 1");
        
        // SpawnEntityGroup("Sea Bass", "Sea Bass 1");
        
        // SpawnEntityGroup("Megalodon", "Megalodon 1");
        // SetEntityGroupPopulation("Megalodon 1", 0.1f);
        
        // SpawnEntityGroup("Posidonia Oceanica", "Posidonia Oceanica 1");
        
        // SpawnEntityGroup("Dungon", "Dungon 1");
        // SetEntityGroupPopulation("Dungon 1", 0.1f);
        // SpawnEntityGroupInHabitats("European Anchovy", "European Anchovy 1", "Dungon");
        
        // SpawnEntityGroup("Porites", "Porites 1");
        // SetEntityGroupPopulation("Porites 1", 0.5f);
        
        
        
        // // Messinian Salinity Crisis shot 3
        // SetLocation("MessinianSalinityCrisis");
        // SpawnEntityGroup("Gorgonian Coral Dead", "Gorgonian Coral Dead");
        // SetEntityGroupPopulation("Gorgonian Coral Dead", 0.01f);
        // SpawnEntityGroup("Red Coral Dead", "Red Coral Dead");
        
        
        
        // // Messinian Salinity Crisis shot 4b
        // SpawnEntityGroup("Great White Shark", "Great White Shark 1");
        // SetEntityGroupPopulation("Great White Shark 1", 0.5f);
        
        // SpawnEntityGroup("Sea Bass", "Sea Bass 1");
        
        // SpawnEntityGroup("Posidonia Oceanica", "Posidonia Oceanica 1");
        // SetEntityGroupPopulation("Posidonia Oceanica 1", 0.1f);
        
        // SpawnEntityGroup("Red Coral", "Red Coral 1");
        // SetEntityGroupPopulation("Red Coral 1", 0.12f);
        
        // SetTurbidityForView(0, 0.5f);
    }

    private void RunDelayedTestCalls()
    {
        // Switch location
        SetLocation("Testing");
        
        // Remove dynamic preset
        RemoveDynamicEntityGroup("Sea Bass 1");
        RemoveStaticEntitiesGroup("Cystoseira 1");
    }

    private bool AreAllStaticGroupsReady()
    {
        if (mainScene == null || mainScene.simulationModeManager == null || mainScene.simulationModeManager.staticEntitiesGroups == null)
            return false;  // Changed from true to false since system isn't ready
        
        return mainScene.simulationModeManager.staticEntitiesGroups.All(group => group != null && group.IsReady);
    }

    private bool AreAllDynamicGroupsReady()
    {
        if (mainScene == null || mainScene.simulationModeManager == null || mainScene.simulationModeManager.dynamicEntitiesGroups == null)
            return false;  // Changed from true to false since system isn't ready
        
        return mainScene.simulationModeManager.dynamicEntitiesGroups.All(group => group != null && group.IsReady);
    }

    private void Update()
    {
        if (MainScene.IsReady && 
            LocationScript.IsReady && 
            GroupPresetsManager.Instance.IsReady && 
            AreAllStaticGroupsReady() &&
            AreAllDynamicGroupsReady())
        {
            framesSinceLastApiCall++;

            // Check if enough frames have passed since the last API call
            if (framesSinceLastApiCall >= apiCallIntervalFrames && apiCallQueue.Count > 0)
            {
                // Dequeue before invoking so a call that throws is dropped instead of retried forever.
                System.Action apiCall = apiCallQueue.Dequeue();
                framesSinceLastApiCall = 0; // Reset the frame counter
                try
                {
                    apiCall.Invoke();
                }
                catch (System.Exception e)
                {
                    Debug.LogError("[SimulationAPI] API call failed and was skipped.");
                    Debug.LogException(e);
                }
            }
        }
    }

    private void EnqueueApiCall(System.Action apiCall)
    {
        apiCallQueue.Enqueue(apiCall);
    }

    // Input validation
    //
    // Script and scene-file input is recoverable: an invalid call is logged and skipped, and the
    // rest of the queue keeps running. Argument shapes (ranges, empty names) are checked when the
    // call is queued; names that depend on loaded content (locations, presets) are checked when
    // the call runs.

    private static void LogSkippedCall(string callName, string reason)
    {
        Debug.LogError("[SimulationAPI] " + callName + " skipped: " + reason);
    }

    /// <summary>
    /// Per-view settings exist for all MainScene.MaxViews views, including hidden ones, so a value
    /// set for a hidden view is kept and used when that view is shown.
    /// </summary>
    private static bool IsValidViewIndex(int viewIndex, string callName)
    {
        if (viewIndex >= 0 && viewIndex < MainScene.MaxViews)
        {
            return true;
        }
        LogSkippedCall(callName, "view index must be 0-" + (MainScene.MaxViews - 1) + ", got " + viewIndex + ".");
        return false;
    }

    // Scene Management API

    /// <summary>
    /// Switches the current location. Accepts an authored location name from
    /// StreamingAssets/Locations, or MainScene.ProceduralDisplayName ("Procedural Location")
    /// to enter the procedural starter location (a flat seabed, as when picked from the location list).
    /// Unknown names are logged and skipped; the current location stays loaded.
    /// </summary>
    /// <param name="locationName">Name of the location to load</param>
    public void SetLocation(string locationName)
    {
        if (string.IsNullOrEmpty(locationName))
        {
            LogSkippedCall("SetLocation", "location name is empty.");
            return;
        }
        Debug.Log($"[SimulationAPI] API call queued: Switch location to: {locationName}");
        EnqueueApiCall(() => {
            if (locationName != MainScene.ProceduralDisplayName)
            {
                string error;
                if (!mainScene.CanLoadAuthoredLocation(locationName, out error))
                {
                    LogSkippedCall("SetLocation", error);
                    return;
                }
            }
            mainScene.LoadLocationAndUpdateGUIState(locationName);
        });
    }

    /// <summary>
    /// Sets the number of simultaneous views in the simulation.
    /// Values outside 1-4 are logged and skipped.
    /// </summary>
    /// <param name="viewsCount">Number of views to display, from MainScene.MinViews (1) to MainScene.MaxViews (4)</param>
    public void SetViewCount(int viewsCount)
    {
        if (viewsCount < MainScene.MinViews || viewsCount > MainScene.MaxViews)
        {
            LogSkippedCall("SetViewCount", "view count must be " + MainScene.MinViews + "-" + MainScene.MaxViews + ", got " + viewsCount + ".");
            return;
        }
        Debug.Log($"[SimulationAPI] API call queued: Set view count to: {viewsCount}");
        EnqueueApiCall(() => mainScene.SetViewCountAndUpdateGUIState(viewsCount));
    }

    /// <summary>
    /// Sets the turbidity level for a specific view.
    /// Values for hidden views are kept for when the view is shown; an index outside 0-3 is logged and skipped.
    /// </summary>
    /// <param name="viewIndex">Index of the view to modify (0-3)</param>
    /// <param name="turbidity">Turbidity value between -1 and 1</param>
    public void SetTurbidityForView(int viewIndex, float turbidity)
    {
        if (!IsValidViewIndex(viewIndex, "SetTurbidityForView"))
        {
            return;
        }
        Debug.Log($"[SimulationAPI] API call queued: Set turbidity for view {viewIndex} to: {turbidity}");
        float clamped = Mathf.Clamp(turbidity, -1f, 1f);
        EnqueueApiCall(() => {
            if (mainScene.currentLocationScript != null)
            {
                mainScene.currentLocationScript.SetTurbidityForView(viewIndex, clamped);
            }
            else
            {
                Debug.LogError("[SimulationAPI] Cannot set turbidity - no location is currently loaded");
            }
        });
    }
    
    /// <summary>
    /// Sets the water current strength of the current location (small fish drift and plant sway).
    /// Loading a location resets it to that location's own value.
    /// </summary>
    /// <param name="strength">Strength between 0 (off) and 2; 1 is the full calibrated strength</param>
    public void SetWaterCurrentStrength(float strength)
    {
        Debug.Log($"[SimulationAPI] API call queued: Set water current strength to: {strength}");
        float clamped = Mathf.Clamp(strength, LocationScript.MinWaterCurrentStrength, LocationScript.MaxWaterCurrentStrength);
        EnqueueApiCall(() => {
            if (mainScene.currentLocationScript != null)
            {
                mainScene.currentLocationScript.SetWaterCurrentStrength(clamped);
            }
            else
            {
                Debug.LogError("[SimulationAPI] Cannot set water current strength - no location is currently loaded");
            }
        });
    }

    // Dynamic Entities API

    /// <summary>
    /// Spawns a dynamic entity group using a preset configuration.
    /// </summary>
    /// <param name="name">Name of the preset to spawn</param>
    public void SpawnDynamicPreset(string name)
    {
        Debug.Log($"[SimulationAPI] API call queued: Spawn dynamic preset: {name}");
        EnqueueApiCall(() => {
            if (GroupPresetsManager.Instance.GetDynamicPresetByName(name) == null)
            {
                LogSkippedCall("SpawnDynamicPreset", "dynamic preset '" + name + "' not found.");
                return;
            }
            mainScene.SpawnDynamicPreset(name);
        });
    }

    /// <summary>
    /// Sets the population size for a dynamic entity group.
    /// </summary>
    /// <param name="groupName">Name of the group to modify</param>
    /// <param name="population">New population size</param>
    public void SetDynamicEntityGroupPopulation(string groupName, int population)
    {
        Debug.LogWarning($"[SimulationAPI] SetDynamicEntityGroupPopulation is deprecated. Use SetEntityGroupPopulation with percentage instead.");
        // Forwarder: estimate percentage by dividing by max if available
        EnqueueApiCall(() => {
            var group = mainScene.simulationModeManager.dynamicEntitiesGroups.Find(g => g.name == groupName);
            if (group != null)
            {
                float denom;
                if (group.dynamicEntityPreset != null && group.dynamicEntityPreset.maxPopulation > 0)
                {
                    denom = group.dynamicEntityPreset.maxPopulation;
                }
                else
                {
                    denom = 1f;
                }
                float percent = Mathf.Clamp01(population / denom);
                int maxForGroup = population;
                if (group.dynamicEntityPreset != null)
                {
                    maxForGroup = group.dynamicEntityPreset.maxPopulation;
                }
                int target = Mathf.RoundToInt(percent * maxForGroup);
                group.SetPopulationAndUpdateGUIState(target);
            }
            else
            {
                Debug.LogError($"[SimulationAPI] Dynamic entity group '{groupName}' not found.");
            }
        });
    }

    /// <summary>
    /// Sets the visibility percentage for a dynamic entity group in a specific view.
    /// Deprecated: use SetEntityGroupViewVisibility.
    /// </summary>
    public void SetDynamicEntityViewVisibility(string groupName, int viewIndex, float percentage)
    {
        Debug.LogWarning("[SimulationAPI] SetDynamicEntityViewVisibility is deprecated. Use SetEntityGroupViewVisibility.");
        SetEntityGroupViewVisibility(groupName, viewIndex, percentage);
    }

    /// <summary>
    /// Removes a dynamic entity group from the simulation.
    /// </summary>
    /// <param name="name">Name of the group to remove</param>
    public void RemoveDynamicEntityGroup(string name)
    {
        Debug.Log($"[SimulationAPI] API call queued: Remove dynamic entity group: {name}");
        EnqueueApiCall(() => {
            var group = mainScene.simulationModeManager.dynamicEntitiesGroups.Find(g => g.name == name);
            if (group != null)
            {
                group.DeleteGroup();
            }
            else
            {
                Debug.LogWarning($"[SimulationAPI] Dynamic entity group '{name}' not found for removal.");
            }
        });
    }
    
    // Static Entities API

    /// <summary>
    /// Spawns a static entity group using a preset configuration.
    /// </summary>
    /// <param name="presetName">Name of the preset to use</param>
    /// <param name="groupName">Name to assign to the new group</param>
    public void SpawnStaticPreset(string presetName, string groupName)
    {
        Debug.Log($"[SimulationAPI] API call queued: Spawn static preset '{presetName}' with group name: {groupName}");
        EnqueueApiCall(() => {
            if (GroupPresetsManager.Instance.GetStaticPresetByName(presetName) == null)
            {
                LogSkippedCall("SpawnStaticPreset", "static preset '" + presetName + "' not found.");
                return;
            }
            _ = mainScene.SpawnStaticPreset(presetName, groupName);
        });
    }

    /// <summary>
    /// Spawns an entity group. Checks both dynamic and static presets by name and spawns accordingly.
    /// - For dynamic presets: spawns from preset name; if groupName is provided, it becomes the session display name
    /// - For static presets: spawns from preset name; groupName is used as the session display name (falls back to preset name)
    /// </summary>
    /// <param name="presetName">Preset to spawn</param>
    /// <param name="groupName">Optional group name (session display name)</param>
    public void SpawnEntityGroup(string presetName, string groupName = null)
    {
        string logSuffix = string.Empty;
        if (!string.IsNullOrEmpty(groupName))
        {
            logSuffix = " as '" + groupName + "'";
        }
        Debug.Log("[SimulationAPI] API call queued: Spawn entity group preset: " + presetName + logSuffix);
        EnqueueApiCall(() => {
            var dyn = GroupPresetsManager.Instance.GetDynamicPresetByName(presetName);
            if (dyn != null)
            {
                if (!string.IsNullOrEmpty(groupName))
                {
                    mainScene.SpawnDynamicPreset(presetName, groupName);
                }
                else
                {
                    mainScene.SpawnDynamicPreset(presetName);
                }
                return;
            }

            var stat = GroupPresetsManager.Instance.GetStaticPresetByName(presetName);
            if (stat != null)
            {
                string finalName = groupName;
                if (string.IsNullOrEmpty(finalName))
                {
                    finalName = presetName;
                }
                _ = mainScene.SpawnStaticPreset(presetName, finalName);
                return;
            }

            LogSkippedCall("SpawnEntityGroup", "preset '" + presetName + "' not found in dynamic or static presets.");
        });
    }

    /// <summary>
    /// Spawns an entity group into the specified habitat names, overriding the preset habitats.
    /// Works for both dynamic and static presets.
    /// </summary>
    /// <param name="presetName">Name of the preset to spawn</param>
    /// <param name="groupName">Session display name for the new group</param>
    /// <param name="habitatNames">One or more habitat/biome names to constrain spawning</param>
    public void SpawnEntityGroupInHabitats(string presetName, string groupName, params string[] habitatNames)
    {
        bool hasValidHabitats = habitatNames != null && habitatNames.Length > 0;
        if (!hasValidHabitats)
        {
            LogSkippedCall("SpawnEntityGroupInHabitats", "at least one habitat name is required.");
            return;
        }
        Debug.Log("[SimulationAPI] API call queued: Spawn entity group preset '" + presetName + "' in habitats: " + string.Join(", ", habitatNames));
        EnqueueApiCall(() => {
            // Check preset type and dispatch
            var dynamicPreset = GroupPresetsManager.Instance.GetDynamicPresetByName(presetName);
            if (dynamicPreset != null)
            {
                if (string.IsNullOrEmpty(groupName))
                {
                    groupName = presetName;
                }
                mainScene.simulationModeManager.SpawnDynamicPresetInHabitats(presetName, groupName, habitatNames);
                return;
            }

            var staticPreset = GroupPresetsManager.Instance.GetStaticPresetByName(presetName);
            if (staticPreset != null)
            {
                if (string.IsNullOrEmpty(groupName))
                {
                    groupName = presetName;
                }
                _ = mainScene.simulationModeManager.SpawnStaticPresetInHabitats(presetName, groupName, habitatNames);
                return;
            }

            LogSkippedCall("SpawnEntityGroupInHabitats", "preset '" + presetName + "' not found in dynamic or static presets.");
        });
    }

    /// <summary>
    /// Sets the population of entities in a static entity group.
    /// </summary>
    /// <param name="name">Name of the group to modify</param>
    /// <param name="population">New population value</param>
    public void SetStaticEntitiesGroupPopulation(string name, int population)
    {
        Debug.LogWarning($"[SimulationAPI] SetStaticEntitiesGroupPopulation is deprecated. Use SetEntityGroupPopulation with percentage instead.");
        // Forwarder: estimate percentage by dividing by max if available
        EnqueueApiCall(() => {
            var group = mainScene.simulationModeManager.staticEntitiesGroups.Find(g => g.name == name);
            if (group != null)
            {
                float denom;
                if (group.staticEntityPreset != null && group.staticEntityPreset.maxPopulation > 0)
                {
                    denom = group.staticEntityPreset.maxPopulation;
                }
                else
                {
                    denom = 1f;
                }
                float percent = Mathf.Clamp01(population / denom);
                int maxForGroup = population;
                if (group.staticEntityPreset != null)
                {
                    maxForGroup = group.staticEntityPreset.maxPopulation;
                }
                int target = Mathf.RoundToInt(percent * maxForGroup);
                group.SetPopulationAndUpdateGUIState(target);
            }
            else
            {
                Debug.LogWarning($"[SimulationAPI] Static entity group '{name}' not found.");
            }
        });
    }

    /// <summary>
    /// Sets the population for a group (dynamic or static) by percentage of its maxPopulation.
    /// </summary>
    /// <param name="groupName">Name of the group (display name)</param>
    /// <param name="percentage">0.0 – 1.0 inclusive</param>
    public void SetEntityGroupPopulation(string groupName, float percentage)
    {
        Debug.Log($"[SimulationAPI] API call queued: Set population percentage for group '{groupName}' to: {percentage}");
        float clamped = Mathf.Clamp01(percentage);
        EnqueueApiCall(() => {
            // Try dynamic first
            var dGroup = mainScene.simulationModeManager.dynamicEntitiesGroups.Find(g => g.name == groupName);
            if (dGroup != null)
            {
                int maxPop = 0;
                if (dGroup.dynamicEntityPreset != null)
                {
                    maxPop = dGroup.dynamicEntityPreset.maxPopulation;
                }
                int target = Mathf.RoundToInt(maxPop * clamped);
                dGroup.SetPopulationAndUpdateGUIState(target);
                return;
            }

            // Try static
            var sGroup = mainScene.simulationModeManager.staticEntitiesGroups.Find(g => g.name == groupName);
            if (sGroup != null)
            {
                int maxPop = 0;
                if (sGroup.staticEntityPreset != null)
                {
                    maxPop = sGroup.staticEntityPreset.maxPopulation;
                }
                int target = Mathf.RoundToInt(maxPop * clamped);
                sGroup.SetPopulationAndUpdateGUIState(target);
                return;
            }

            Debug.LogWarning($"[SimulationAPI] Entity group '{groupName}' not found in dynamic or static groups.");
        });
    }
    
    /// <summary>
    /// Sets the visibility of a static entity group in a specific view.
    /// Deprecated: use SetEntityGroupViewVisibility.
    /// </summary>
    public void SetStaticEntitiesGroupViewVisibility(string name, int viewIndex, bool isVisible)
    {
        Debug.LogWarning("[SimulationAPI] SetStaticEntitiesGroupViewVisibility is deprecated. Use SetEntityGroupViewVisibility.");
        SetEntityGroupViewVisibility(name, viewIndex, isVisible ? 1.0f : 0.0f);
    }

    /// <summary>
    /// Sets the visibility for a group (dynamic or static) in a specific view using a fraction (0.0 - 1.0).
    /// </summary>
    public void SetEntityGroupViewVisibility(string groupName, int viewIndex, float percentage)
    {
        if (!IsValidViewIndex(viewIndex, "SetEntityGroupViewVisibility"))
        {
            return;
        }
        Debug.Log("[SimulationAPI] API call queued: Set group '" + groupName + "' view " + viewIndex + " visibility to: " + percentage);
        float clamped = Mathf.Clamp01(percentage);
        int percentInt = Mathf.RoundToInt(clamped * 100f);
        EnqueueApiCall(() => {
            var dGroup = mainScene.simulationModeManager.dynamicEntitiesGroups.Find(g => g.name == groupName);
            if (dGroup != null)
            {
                dGroup.SetViewVisibilityPercentageAndUpdateGUI(viewIndex, percentInt);
                return;
            }
            var sGroup = mainScene.simulationModeManager.staticEntitiesGroups.Find(g => g.name == groupName);
            if (sGroup != null)
            {
                sGroup.SetViewVisibilityPercentageAndUpdateGUI(viewIndex, percentInt);
                return;
            }
            Debug.LogWarning("[SimulationAPI] Entity group '" + groupName + "' not found for view visibility update.");
        });
    }

    /// <summary>
    /// Sets the per-view size multiplier for a group (dynamic or static).
    /// </summary>
    public void SetEntityGroupViewSize(string groupName, int viewIndex, float sizeMultiplier)
    {
        if (!IsValidViewIndex(viewIndex, "SetEntityGroupViewSize"))
        {
            return;
        }
        Debug.Log("[SimulationAPI] API call queued: Set group '" + groupName + "' view " + viewIndex + " size to: " + sizeMultiplier);
        float clamped = Mathf.Clamp(sizeMultiplier, 0.5f, 2.0f);
        EnqueueApiCall(() => {
            var dGroup = mainScene.simulationModeManager.dynamicEntitiesGroups.Find(g => g.name == groupName);
            if (dGroup != null)
            {
                dGroup.SetViewSizeMultiplier(viewIndex, clamped);
                return;
            }

            var sGroup = mainScene.simulationModeManager.staticEntitiesGroups.Find(g => g.name == groupName);
            if (sGroup != null)
            {
                sGroup.SetViewSizeMultiplier(viewIndex, clamped);
                return;
            }

            Debug.LogWarning("[SimulationAPI] Entity group '" + groupName + "' not found for view size update.");
        });
    }

    /// <summary>
    /// Removes a static entity group from the simulation.
    /// </summary>
    /// <param name="name">Name of the group to remove</param>
    public void RemoveStaticEntitiesGroup(string name)
    {
        Debug.Log($"[SimulationAPI] API call queued: Remove static entity group: {name}");
        EnqueueApiCall(() => {
            var group = mainScene.simulationModeManager.staticEntitiesGroups.Find(g => g.name == name);
            if (group != null)
            {
                group.DeleteGroup();
            }
            else
            {
                Debug.LogWarning($"[SimulationAPI] Static entity group '{name}' not found for removal.");
            }
        });
    }
}
