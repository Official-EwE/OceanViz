using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.UIElements;
using Unity.Entities;
using Unity.VisualScripting;
using Unity.Mathematics;
using Unity.Transforms;
using Unity.Collections;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
using UnityEngine.Serialization;
using System.Linq;
using Cinemachine;
using System.Threading.Tasks;
using System.Runtime.CompilerServices;
using Unity.Rendering;

namespace OceanViz3 {

/// <summary>
/// Controls how many directions the turbidity bloom samples around each pixel.
/// </summary>
public enum BloomQuality
{
	Low = 0,
	Medium = 1,
	High = 2
}

/// <summary>
/// Main controller class for the ocean visualization scene. Handles initialization, UI management,
/// entity group management, location management, and camera controls.
/// </summary>
public class MainScene : MonoBehaviour
{
	/// <summary>
	/// Indicates whether the MainScene is fully initialized and ready for operations. Used by the SimulationAPI to check if the scene is ready to receive state updates.
	/// </summary>
	public static bool IsReady { get; private set; }

	public static void SetReadyState(bool state)
	{
		IsReady = state;
	}

	/// <summary>
	/// Minimum number of simultaneous views supported by the application.
	/// </summary>
	public const int MinViews = 1;
	/// <summary>
	/// Maximum number of simultaneous views supported by the application.
	/// </summary>
	public const int MaxViews = 4;
	private const string EntityHoverEnabledPlayerPrefsKey = "OceanViz3.EntityHoverEnabled";
	private const string FpsCounterEnabledPlayerPrefsKey = "OceanViz3.FpsCounterEnabled";
	private const string BloomQualityPlayerPrefsKey = "OceanViz3.BloomQuality";
	private const float MainMenuWidth = 255.0f;
	private const float MainMenuHeight = 279.0f;
	private const float SettingsMenuWidth = 510.0f;
	private const float SettingsMenuHeight = 558.0f;
	private const string ProceduralSceneName = "ProceduralLocation";
	public const string ProceduralDisplayName = "Procedural Location";
	public SimulationAPI simulationAPI;
	public LocationScript currentLocationScript;
	public String currentLocationName;
	public List<String> locationNames = new List<String>();
	/// <summary>
	/// List of active views in the scene.
	/// </summary>
	public List<View> views = new List<View>();
	
	/// <summary>
	/// Collection of location presets containing environment-specific settings like water turbidity colors.
	/// </summary>
	public LinkedList<KeyValuePair<string, LocationPreset>> locationPresets;

	/// <summary>
	/// List of active dynamic entity groups (e.g., fish schools) in the scene.
	/// </summary>
	[SerializeField]
	public List<DynamicEntitiesGroup> dynamicEntitiesGroups = new List<DynamicEntitiesGroup>();
	
	/// <summary>
	/// List of active static entity groups (e.g., coral, seaweed) in the scene.
	/// </summary>
	[SerializeField]
	public List<StaticEntitiesGroup> staticEntitiesGroups = new List<StaticEntitiesGroup>();

	//// UI
	public GameObject mainMenuUIDocument;
	private VisualElement mainMenuRoot;
	private ConfirmationDialog mainMenuConfirmationDialog;
	private VisualElement mainMenuWindow;
	private VisualElement mainMenuNavigationPanel;
	private VisualElement settingsPanel;
	private ProceduralGenerationPanel proceduralGenerationPanel;
	private Button assetBrowserButton;
	private Button simulationModeButton;
	private Toggle entityHoverEnabledToggle;
	private Toggle fpsCounterEnabledToggle;
	private DropdownField bloomQualityDropdownField;
	private bool isMainMenuVisible = false;
	public bool IsMainMenuVisible => isMainMenuVisible;
	public bool IsPointerOverFpsCounter(Vector2 screenPosition) => fpsCounter.ContainsScreenPosition(screenPosition);
	private bool locationTransitionInProgress;
	private string currentLocationSceneName;
	private string lastAuthoredLocationName;
	private ProceduralLocationRequest activeProceduralRequest;
	public bool EntityHoverEnabled { get; private set; }
	public bool FpsCounterEnabled { get; private set; }
	public BloomQuality SelectedBloomQuality { get; private set; }
	
	//// Game Objects
	public GameObject templateTerrain;
	public GameObject mainCamera;
	public GameObject currentLocationGameObject;
	[SerializeField] private FpsCounter fpsCounter;
	
	//// Rendering
	/// <summary>
	/// Universal Render Pipeline (URP) asset configuration. Used to enable/disable renderer features.
	/// </summary>
	public UniversalRendererData urpAsset;

	[Header("Culling (Size-Aware)")]
	[SerializeField] private float cullingStartMeshSize = 0.1f; // With this largest mesh dimension or smaller, the entity will be culled at cullingStartDistance
	[SerializeField] private float cullingStartDistance = 36.0f;
	[SerializeField] private float cullingEndMeshSize = 12.0f; // With this largest mesh dimension or larger, the entity will be culled at cullingEndDistance
	[SerializeField] private float cullingEndDistance = 180.0f; // After this distance, all entities are culled
	// Underwater size-to-distance curve uses sqrt(t): keeps small/medium seabed species well past visible pop-in without extending far past water haze.
	// Haze opacity threshold (~99.3% fogged, -ln(0.0067) = 5.0) matching UnderwaterShading.hlsl's exponential turbidity formula.
	private const float TurbidityVisibilityOpticalDepth = 5.0f;
	private const float MinimumVisibilityCullingDistance = 24.0f;

	//// Entity Component System
	private World world;
	private EntityManager entityManager;
	public StaticEntityLocationDataCache StaticEntityLocationCache { get; } = new StaticEntityLocationDataCache();
	
	private NoiseTextureManager noiseTextureManager;

	// App Mode Management
	public AppMode currentMode { get; private set; }
	public SimulationModeManager simulationModeManager;
	public AssetBrowserModeManager assetBrowserModeManager;
	private AppModeManager currentModeManager;
	private bool isHudless;

	private void Awake()
	{
		EntityHoverEnabled = PlayerPrefs.GetInt(EntityHoverEnabledPlayerPrefsKey, 1) != 0;
		FpsCounterEnabled = PlayerPrefs.GetInt(FpsCounterEnabledPlayerPrefsKey, 0) != 0;
		int savedBloomQuality = PlayerPrefs.GetInt(BloomQualityPlayerPrefsKey, (int)BloomQuality.Medium);
		if (!Enum.IsDefined(typeof(BloomQuality), savedBloomQuality))
		{
			Debug.LogWarning("[MainScene] Saved bloom quality is invalid. Resetting it to Medium.");
			savedBloomQuality = (int)BloomQuality.Medium;
			PlayerPrefs.SetInt(BloomQualityPlayerPrefsKey, savedBloomQuality);
			PlayerPrefs.Save();
		}
		SelectedBloomQuality = (BloomQuality)savedBloomQuality;
		Debug.Assert(fpsCounter != null, "[MainScene] FPS counter is required.");
		fpsCounter.SetVisible(FpsCounterEnabled);

		world = World.DefaultGameObjectInjectionWorld;
		entityManager = world.EntityManager;
		var sceneDataQuery = entityManager.CreateEntityQuery(typeof(SceneData));

		// --- Ensure SceneData singleton entity exists ---
		float defaultVisibilityDistance = CalculateTurbidityVisibilityDistance(LocationScript.DefaultTurbidity);
		if (sceneDataQuery.CalculateEntityCount() == 0)
		{
			// Use mainCamera position if available, otherwise default to zero
			float3 cameraPos = float3.zero;
			if (mainCamera != null)
			{
				cameraPos = mainCamera.transform.position;
			}
			Entity sceneDataEntity = entityManager.CreateEntity(typeof(SceneData));
			entityManager.SetComponentData(sceneDataEntity, new SceneData
			{
				CameraPosition = cameraPos,
				CullingStartMeshSize = cullingStartMeshSize,
				CullingStartDistance = cullingStartDistance,
				CullingEndMeshSize = cullingEndMeshSize,
				CullingEndDistance = cullingEndDistance,
				VisibilityMaxDistance = defaultVisibilityDistance
			});
		}
		else
		{
			Entity sceneDataEntity = sceneDataQuery.GetSingletonEntity();
			entityManager.SetComponentData(sceneDataEntity, new SceneData
			{
				CameraPosition = entityManager.GetComponentData<SceneData>(sceneDataEntity).CameraPosition,
				CullingStartMeshSize = cullingStartMeshSize,
				CullingStartDistance = cullingStartDistance,
				CullingEndMeshSize = cullingEndMeshSize,
				CullingEndDistance = cullingEndDistance,
				VisibilityMaxDistance = defaultVisibilityDistance
			});
		}
	}

	private void OnDestroy()
	{
		if (world != null && world.IsCreated)
		{
			world.EntityManager.CompleteAllTrackedJobs();
		}
		StaticEntityLocationCache.Dispose();
	}
	
	private void Start()
	{
		Debug.Log("[MainScene] Start");
		
		IsReady = false;

		//// Rendering
		// Enable each Renderer Feature
		foreach (var feature in urpAsset.rendererFeatures)
		{
			feature.SetActive(true);
		}

		// Initialize NoiseTextureManager
		noiseTextureManager = NoiseTextureManager.Instance;
		if (noiseTextureManager == null)
		{
			Debug.LogError("[MainScene] Failed to initialize NoiseTextureManager");
			return;
		}
		
		//// Locations
		// Read StreamingAssets/Locations folder to populate the locationNames list
		UpdateLocationPresets();
		
		//// Presets
		// Read StreamingAssets/Locations folder to populate the presets lists
		GroupPresetsManager.Instance.UpdatePresets();

		// Set current location name before setting up mode managers
		var firstLocation = locationPresets.First.Value.Key;
		currentLocationName = firstLocation;
		currentLocationSceneName = firstLocation;
		lastAuthoredLocationName = firstLocation;

		// Setup mode managers
		simulationModeManager.Setup(this);
		assetBrowserModeManager.Setup(this);

		//// UI
		SetupMainMenu();
		// Hide main menu initially
		mainMenuRoot.style.display = DisplayStyle.None;
		
		// Load the first location scene
		SceneManager.LoadScene(firstLocation, LoadSceneMode.Additive);
		
		StartCoroutine(WaitForECSInitialization());
    }

    /// <summary>
    /// Initializes ECS components and waits for the world to be ready.
    /// </summary>
    private IEnumerator WaitForECSInitialization()
    {
        // Wait for the DefaultWorld to be created
        while (World.DefaultGameObjectInjectionWorld == null)
        {
            yield return null;
        }

        world = World.DefaultGameObjectInjectionWorld;

        // Wait for the EntityManager to be available
        while (world.EntityManager == null)
        {
            yield return null;
        }

        entityManager = world.EntityManager;

        // Wait for any systems to complete their initialization
        yield return null;

        // ECS world is now initialized
        IsReady = true;
        Debug.Log("[MainScene] ECS World initialized. MainScene is now ready.");

        simulationAPI.Setup(this);
		
		// Start in Simulation mode
		SwitchMode(AppMode.Simulation);
    }
	
    private struct TempLocationPreset
    {
        public string name;
    }
	
	/// <summary>
	/// Updates the collection of available location presets from the StreamingAssets folder.
	/// </summary>
	private void UpdateLocationPresets()
	{
		IsReady = false;
		
		locationPresets = new LinkedList<KeyValuePair<string, LocationPreset>>();
		locationNames.Clear();
        string[] locationFolders = Directory.GetDirectories(Path.Combine(Application.streamingAssetsPath, "Locations"));
		foreach (string folder in locationFolders)
		{
            var jsonPath = Path.Combine(Application.streamingAssetsPath, "Locations", folder, "location_properties.json");
			if (!File.Exists(jsonPath))
			{
				Debug.LogError($"[MainScene] location_properties.json not found in {jsonPath}");
				continue;
			}
			string json = File.ReadAllText(jsonPath);
			try
			{
				TempLocationPreset tempPreset = JsonUtility.FromJson<TempLocationPreset>(json);

				LocationPreset locationPreset = new LocationPreset
				{
                    name = tempPreset.name
				};

				locationPresets.AddLast(new KeyValuePair<string, LocationPreset>(tempPreset.name, locationPreset));
				locationNames.Add(tempPreset.name);
			}
			catch (Exception e)
			{
				Debug.LogError($"[MainScene] Invalid JSON in {jsonPath}: {e.Message}");
			}
		}
		
		IsReady = true;
	}

	/// <summary>
	/// Converts a hexadecimal color string to a Unity Color object.
	/// </summary>
	/// <param name="hex">Hexadecimal color string (format: "0xRRGGBB" or "#RRGGBB")</param>
	/// <returns>Unity Color object</returns>
    // Removed color parsing; turbidity color settings are no longer used

	public void LoadLocationAndUpdateGUIState(string locationName)
	{
		simulationModeManager.LoadLocationAndUpdateGUIState(locationName);
	}

	/// <summary>
	/// Loads a new location and updates all entity groups to work with the new environment.
	/// </summary>
	/// <param name="locationName">Name of the location to load</param>
	private void LoadLocation(string locationName)
	{
		IsReady = false;
		currentLocationScript = null;
		
		Debug.Log("[MainScene] Location changing to: " + locationName);
		currentLocationName = locationName;
		currentLocationSceneName = locationName;
		lastAuthoredLocationName = locationName;
		activeProceduralRequest = null;

		// Delete all the entities belonging to the previous location
		// - Obstacle entities
		EntityQuery obstacleQuery = entityManager.CreateEntityQuery(typeof(BoidObstacle));
		NativeArray<Entity> obstacleEntities = obstacleQuery.ToEntityArray(Allocator.Temp);
		foreach (Entity obstacleEntity in obstacleEntities)
		{
			entityManager.DestroyEntity(obstacleEntity);
		}
		obstacleEntities.Dispose();

		// Load the new location scene
		var loadOperation = SceneManager.LoadSceneAsync(locationName, LoadSceneMode.Additive);
		if (loadOperation == null)
		{
			Debug.LogError("[MainScene] Unity could not start loading location scene " + locationName + ".");
			return;
		}
		loadOperation.completed += (asyncOperation) => {
			// Wait for OnLocationLoaded to complete
			StartCoroutine(WaitForLocationSetup(locationName));
		};
	}

	private IEnumerator WaitForLocationSetup(string locationName)
	{
		// Wait until currentLocationScript is set and initialized
		while (currentLocationScript == null ||
		       currentLocationScript.gameObject.scene.name != currentLocationSceneName ||
		       !currentLocationScript.isActiveAndEnabled ||
		       !currentLocationScript.InstanceIsReady)
		{
			yield return null;
		}

		Debug.Log($"[MainScene] Location {locationName} is ready, notifying current mode manager.");
		
		currentModeManager?.OnLocationReady();
		
		IsReady = true;
	}

	public void OnLocationLoaded(LocationScript loadedLocationScript)
	{
		Debug.Log("[MainScene] Location loaded: " + loadedLocationScript.gameObject.scene.name);
		
		currentLocationScript = loadedLocationScript;
		currentLocationGameObject = loadedLocationScript.gameObject;
		StaticEntityLocationCache.Prepare(loadedLocationScript);
		
		if (loadedLocationScript.IsProcedural)
		{
			Debug.Assert(activeProceduralRequest != null, "A generated LocationScript requires its active request.");
			LocationPreset proceduralPreset = new LocationPreset { name = ProceduralDisplayName };
			for (int i = 0; i < simulationModeManager.turbidityPerView.Count; i++)
			{
				simulationModeManager.turbidityPerView[i] = activeProceduralRequest.turbidityStrength;
			}
			currentLocationScript.Setup(simulationModeManager.mainGui.Q<VisualElement>("TurbidityRow"), proceduralPreset, simulationModeManager.turbidityPerView, simulationModeManager.views.Count, this);
			return;
		}

		// Find the LocationPreset for the current authored location
		var presetPair = locationPresets.FirstOrDefault(kvp => kvp.Key == currentLocationName);
		if (presetPair.Equals(default(KeyValuePair<string, LocationPreset>)))
		{
			Debug.LogError($"[MainScene] LocationPreset not found for {currentLocationName}. Setup aborted.");
			return;
		}
		
		LocationPreset currentPreset = presetPair.Value;
		
		currentLocationScript.Setup(simulationModeManager.mainGui.Q<VisualElement>("TurbidityRow"), currentPreset, simulationModeManager.turbidityPerView, simulationModeManager.views.Count, this);
		
		//IsReady = true; // This will be set in WaitForLocationSetup
	}
	
	public void SpawnDynamicPreset(string name)
	{
		simulationModeManager.SpawnDynamicPreset(name);
	}

	/// <summary>
	/// Spawns a dynamic preset with a custom group display name for this session.
	/// </summary>
	/// <param name="presetName">Name of the dynamic preset</param>
	/// <param name="groupName">Display name for the group</param>
	public void SpawnDynamicPreset(string presetName, string groupName)
	{
		simulationModeManager.SpawnDynamicPreset(presetName, groupName);
	}
	
	/// <summary>
	/// Creates and spawns a new static entity group based on the specified preset.
	/// </summary>
	/// <param name="presetName">Name of the preset to use</param>
	/// <param name="groupName">Name for the new group instance</param>
	public Task SpawnStaticPreset(string presetName, string groupName)
	{
		return simulationModeManager.SpawnStaticPreset(presetName, groupName);
	}

    private void Update()
	{
		if (locationTransitionInProgress)
		{
			return;
		}

		// Add main menu toggle to existing Update method
		if (Input.GetKeyDown(KeyCode.Escape))
		{
			bool closedDialog = mainMenuConfirmationDialog.TryCancel();
			if (!closedDialog)
			{
				closedDialog = proceduralGenerationPanel != null && proceduralGenerationPanel.TryCancelCoordinatePicker();
			}
			if (!closedDialog && (currentModeManager == null || !currentModeManager.OnEscapePressed()))
			{
				ToggleMainMenu();
			}
		}

		if (Input.GetKeyDown(KeyCode.F11))
		{
			isHudless = !isHudless;
			if (currentModeManager != null)
			{
				currentModeManager.SetHudless(isHudless);
			}
		}

		currentModeManager?.OnUpdate();
	}

	public static float CalculateCullingMaxDistance(float meshLargestDimension, float startMeshSize, float startDistance, float endMeshSize, float endDistance)
	{
		if (endMeshSize == startMeshSize)
		{
			return endDistance;
		}

		if (meshLargestDimension <= startMeshSize)
		{
			return startDistance;
		}

		if (meshLargestDimension >= endMeshSize)
		{
			return endDistance;
		}

		float t = (meshLargestDimension - startMeshSize) / (endMeshSize - startMeshSize);
		float curvedT = math.sqrt(math.saturate(t));
		return math.lerp(startDistance, endDistance, curvedT);
	}

	/// <summary>
	/// Computes the distance at which underwater haze becomes effectively opaque (~98.8% fogged)
	/// for the given turbidity magnitude, mirroring UnderwaterShading.hlsl.
	/// </summary>
	public static float CalculateTurbidityVisibilityDistance(float clearestTurbidity)
	{
		float absTurbidity = math.clamp(math.abs(clearestTurbidity), 0.0f, 1.0f);
		float t2 = absTurbidity * absTurbidity;
		float density = math.lerp(0.04f, 0.5f, t2 * t2);
		float visibilityDistance = TurbidityVisibilityOpticalDepth / density;
		return math.max(MinimumVisibilityCullingDistance, visibilityDistance);
	}

	/// <summary>
	/// Computes the active culling/streaming distance for a species, capping its size-based range
	/// by the current underwater visibility distance plus half the mesh size so large silhouettes stay visible.
	/// </summary>
	public static float CalculateEffectiveCullingMaxDistance(float meshLargestDimension, in SceneData sceneData)
	{
		float sizeDistance = CalculateCullingMaxDistance(
			meshLargestDimension,
			sceneData.CullingStartMeshSize,
			sceneData.CullingStartDistance,
			sceneData.CullingEndMeshSize,
			sceneData.CullingEndDistance);
		if (sceneData.VisibilityMaxDistance <= 0.0f)
		{
			return sizeDistance;
		}

		float visibilityCap = sceneData.VisibilityMaxDistance + math.max(0.0f, meshLargestDimension) * 0.5f;
		return math.min(sizeDistance, visibilityCap);
	}

	/// <summary>
	/// Updates the number of active views and adjusts the UI accordingly.
	/// </summary>
	/// <param name="viewCount">Desired number of views (1-4)</param>
	public void SetViewCountAndUpdateGUIState(int viewCount)
	{
		simulationModeManager.SetViewCountAndUpdateGUIState(viewCount);
	}

	/// <summary>
	/// Sets up the main menu, Settings panel, and their callbacks once.
	/// </summary>
	private void SetupMainMenu()
	{
		Debug.Assert(mainMenuUIDocument != null, "[MainScene] Main menu UI document GameObject is required.");
		UIDocument document = mainMenuUIDocument.GetComponent<UIDocument>();
		Debug.Assert(document != null, "[MainScene] Main menu requires a UIDocument component.");
		mainMenuRoot = document.rootVisualElement;
		Debug.Assert(mainMenuRoot != null, "[MainScene] Main menu root is required.");
		mainMenuConfirmationDialog = new ConfirmationDialog(mainMenuRoot, "MainMenuConfirmationDialog");

		Button closeButton = mainMenuRoot.Q<Button>("CloseMenuButton");
		Button settingsButton = mainMenuRoot.Q<Button>("SettingsButton");
		Button closeSettingsButton = mainMenuRoot.Q<Button>("CloseSettingsButton");
		Button closeAppButton = mainMenuRoot.Q<Button>("CloseAppButton");
		assetBrowserButton = mainMenuRoot.Q<Button>("AssetBrowserButton");
		simulationModeButton = mainMenuRoot.Q<Button>("SimulationModeButton");
		mainMenuWindow = mainMenuRoot.Q<VisualElement>("MainMenuWindow");
		mainMenuNavigationPanel = mainMenuRoot.Q<VisualElement>("MainMenuNavigationPanel");
		settingsPanel = mainMenuRoot.Q<VisualElement>("SettingsPanel");
		entityHoverEnabledToggle = mainMenuRoot.Q<Toggle>("EntityHoverEnabledToggle");
		fpsCounterEnabledToggle = mainMenuRoot.Q<Toggle>("FpsCounterEnabledToggle");
		bloomQualityDropdownField = mainMenuRoot.Q<DropdownField>("BloomQualityDropdownField");

		Debug.Assert(closeButton != null, "[MainScene] CloseMenuButton is required.");
		Debug.Assert(settingsButton != null, "[MainScene] SettingsButton is required.");
		Debug.Assert(closeSettingsButton != null, "[MainScene] CloseSettingsButton is required.");
		Debug.Assert(closeAppButton != null, "[MainScene] CloseAppButton is required.");
		Debug.Assert(assetBrowserButton != null, "[MainScene] AssetBrowserButton is required.");
		Debug.Assert(simulationModeButton != null, "[MainScene] SimulationModeButton is required.");
		Debug.Assert(mainMenuWindow != null, "[MainScene] MainMenuWindow is required.");
		Debug.Assert(mainMenuNavigationPanel != null, "[MainScene] MainMenuNavigationPanel is required.");
		Debug.Assert(settingsPanel != null, "[MainScene] SettingsPanel is required.");
		Debug.Assert(entityHoverEnabledToggle != null, "[MainScene] EntityHoverEnabledToggle is required.");
		Debug.Assert(fpsCounterEnabledToggle != null, "[MainScene] FpsCounterEnabledToggle is required.");
		Debug.Assert(bloomQualityDropdownField != null, "[MainScene] BloomQualityDropdownField is required.");

		closeButton.clicked += CloseMainMenu;
		settingsButton.clicked += OpenSettingsPanel;
		closeSettingsButton.clicked += ShowMainMenuNavigation;
		closeAppButton.clicked += Application.Quit;
		assetBrowserButton.clicked += OpenAssetBrowserMode;
		simulationModeButton.clicked += OpenSimulationMode;
		entityHoverEnabledToggle.RegisterValueChangedCallback(OnEntityHoverEnabledChanged);
		fpsCounterEnabledToggle.RegisterValueChangedCallback(OnFpsCounterEnabledChanged);
		bloomQualityDropdownField.choices = new List<string> { "Low", "Medium", "High" };
		bloomQualityDropdownField.RegisterValueChangedCallback(OnBloomQualityChanged);
		entityHoverEnabledToggle.SetValueWithoutNotify(EntityHoverEnabled);
		fpsCounterEnabledToggle.SetValueWithoutNotify(FpsCounterEnabled);
		bloomQualityDropdownField.SetValueWithoutNotify(SelectedBloomQuality.ToString());
		proceduralGenerationPanel = new ProceduralGenerationPanel(simulationModeManager.mainGui, this);
		proceduralGenerationPanel.GenerateRequested += GenerateProceduralLocation;
		proceduralGenerationPanel.SaveHeightmapRequested += SaveProceduralHeightmap;
		ShowMainMenuNavigation();
	}

	/// <summary>
	/// Toggles the visibility of the main menu and main GUI.
	/// </summary>
	public void ToggleMainMenu()
	{
		if (isMainMenuVisible)
		{
			CloseMainMenu();
			return;
		}

		isMainMenuVisible = true;
		if (currentModeManager != null)
		{
			currentModeManager.EnterMenu();
		}

		mainMenuRoot.style.display = DisplayStyle.Flex;
		ShowMainMenuNavigation();
		RefreshModeButtonVisibility();
	}

	private void OpenSettingsPanel()
	{
		mainMenuWindow.style.width = SettingsMenuWidth;
		mainMenuWindow.style.height = SettingsMenuHeight;
		mainMenuNavigationPanel.style.display = DisplayStyle.None;
		settingsPanel.style.display = DisplayStyle.Flex;
		entityHoverEnabledToggle.SetValueWithoutNotify(EntityHoverEnabled);
		fpsCounterEnabledToggle.SetValueWithoutNotify(FpsCounterEnabled);
		bloomQualityDropdownField.SetValueWithoutNotify(SelectedBloomQuality.ToString());
	}

	private void ShowMainMenuNavigation()
	{
		mainMenuWindow.style.width = MainMenuWidth;
		mainMenuWindow.style.height = MainMenuHeight;
		settingsPanel.style.display = DisplayStyle.None;
		mainMenuNavigationPanel.style.display = DisplayStyle.Flex;
	}

	public void GenerateProceduralLocation(ProceduralLocationRequest request)
	{
		if (locationTransitionInProgress)
		{
			ShowProceduralLocationError("A location is already loading.");
			return;
		}

		if (request == null)
		{
			ShowProceduralLocationError("Procedural location settings are missing.");
			return;
		}

		if (!request.TryValidate(out string validationError))
		{
			ShowProceduralLocationError(validationError);
			return;
		}

		TurbidityPalette palette = proceduralGenerationPanel.FindPalette(request.turbidityPaletteIdentifier);
		if (palette == null)
		{
			ShowProceduralLocationError("The selected turbidity palette is unavailable.");
			return;
		}

		StartCoroutine(GenerateProceduralLocationCoroutine(request, palette));
	}

	public void SwitchProceduralLocation()
	{
		if (locationTransitionInProgress)
		{
			Debug.LogWarning("[MainScene] A location is already loading.");
			return;
		}
		if (currentLocationScript != null && currentLocationScript.IsProcedural)
		{
			simulationModeManager.SetLocationDisplayValue(ProceduralDisplayName);
			return;
		}
		TurbidityPalette palette = proceduralGenerationPanel.FindPalette("mediterranean");
		Debug.Assert(palette != null, "The starter location requires the Mediterranean palette.");
		StartCoroutine(EnterAndRestoreProceduralLocationCoroutine(palette));
	}

	/// <summary>
	/// Opens the starter location, then rebuilds the last saved generation (if any) without running its simulations,
	/// and shows its settings in the panel. Both are one location transition: IsReady stays false until the restored
	/// location is ready, so API calls and other waiters never act on the starter that is about to be replaced.
	/// </summary>
	private IEnumerator EnterAndRestoreProceduralLocationCoroutine(TurbidityPalette starterPalette)
	{
		yield return EnterProceduralLocationCoroutine(starterPalette);
		if (currentLocationScript == null || !currentLocationScript.IsProcedural) yield break;
		ShowProceduralLoading(0.05f, "Loading the saved procedural location");
		yield return null;
		ProceduralLocationGenerator generator = FindProceduralGenerator(SceneManager.GetSceneByName(ProceduralSceneName));
		Debug.Assert(generator != null, "The procedural shell requires a generator.");
		if (!generator.TryRestoreSavedGeneration(out ProceduralLocationRequest request))
		{
			yield return FinishProceduralEntryCoroutine();
			yield break;
		}
		TurbidityPalette palette = proceduralGenerationPanel.FindPalette(request.turbidityPaletteIdentifier);
		string validationError = "its turbidity palette is unavailable";
		if (palette == null || !request.TryValidate(out validationError))
		{
			Debug.LogWarning("[MainScene] The saved procedural location is not restored: " + validationError);
			yield return FinishProceduralEntryCoroutine();
			yield break;
		}
		proceduralGenerationPanel.ShowRequest(request);
		yield return GenerateProceduralLocationCoroutine(request, palette);
	}

	// Loads the starter location but leaves the transition open (IsReady false); the caller either generates or
	// restores a location next, which finishes it, or calls FinishProceduralEntryCoroutine.
	private IEnumerator EnterProceduralLocationCoroutine(TurbidityPalette palette)
	{
		locationTransitionInProgress = true;
		IsReady = false;
		proceduralGenerationPanel.SetHeightmapAvailable(false);
		proceduralGenerationPanel.SetGenerating(true);
		ShowProceduralLoading(0.05f, "Entering procedural location");
		simulationModeManager.ClearAllEntityGroups();
		DestroyObstacleEntities();
		yield return UnloadCurrentLocationAndWait();
		AsyncOperation loadOperation = SceneManager.LoadSceneAsync(ProceduralSceneName, LoadSceneMode.Additive);
		if (loadOperation == null)
		{
			yield return RestoreAuthoredAfterStarterFailure("Unity could not load the procedural location shell.");
			yield break;
		}
		yield return loadOperation;
		currentLocationName = ProceduralDisplayName;
		currentLocationSceneName = ProceduralSceneName;
		activeProceduralRequest = new ProceduralLocationRequest { turbidityPaletteIdentifier = palette.identifier };
		Scene proceduralScene = SceneManager.GetSceneByName(ProceduralSceneName);
		ProceduralLocationGenerator generator = FindProceduralGenerator(proceduralScene);
		Debug.Assert(generator != null, "The procedural shell requires a generator.");
		Exception starterException = null;
		try
		{
			generator.CreateStarterLocation(palette);
		}
		catch (Exception exception)
		{
			starterException = exception;
		}
		if (starterException != null)
		{
			yield return RestoreAuthoredAfterStarterFailure("Could not create the starter location: " + starterException.Message);
			yield break;
		}
		while (currentLocationScript != generator.GeneratedLocationScript ||
		       !generator.GeneratedLocationScript.InstanceIsReady)
		{
			yield return null;
		}
		if (currentMode != AppMode.Simulation) SwitchMode(AppMode.Simulation);
		simulationModeManager.ResetCameraForLocation(generator.GeneratedCameraStartPosition);
		simulationModeManager.SetLocationDisplayValue(ProceduralDisplayName);
		currentModeManager?.OnLocationReady();
	}

	// Ends the transition into the starter location when no generation follows it.
	private IEnumerator FinishProceduralEntryCoroutine()
	{
		IsReady = true;
		yield return null;
		locationTransitionInProgress = false;
		proceduralGenerationPanel.SetGenerating(false);
		CloseMainMenu();
	}

	private IEnumerator RestoreAuthoredAfterStarterFailure(string error)
	{
		Debug.LogError("[MainScene] " + error);
		Scene proceduralScene = SceneManager.GetSceneByName(ProceduralSceneName);
		if (proceduralScene.isLoaded) yield return SceneManager.UnloadSceneAsync(proceduralScene);
		LoadLocation(lastAuthoredLocationName);
		while (!IsReady) yield return null;
		locationTransitionInProgress = false;
		proceduralGenerationPanel.SetGenerating(false);
		simulationModeManager.SetLocationDisplayValue(lastAuthoredLocationName);
		CloseMainMenu();
		Debug.LogError("[MainScene] Procedural Location could not be opened: " + error);
	}

	private IEnumerator GenerateProceduralLocationCoroutine(ProceduralLocationRequest request, TurbidityPalette palette)
	{
		if (currentLocationScript == null || !currentLocationScript.IsProcedural)
		{
			yield return EnterProceduralLocationCoroutine(palette);
			if (currentLocationScript == null || !currentLocationScript.IsProcedural) yield break;
		}
		locationTransitionInProgress = true;
		IsReady = false;
		TerrainPreviewDisplayMode previousDisplayMode = simulationModeManager.SelectedTerrainPreviewDisplayMode;
		bool previewExitedForCommit = false;
		proceduralGenerationPanel.SetGenerating(true);
		if (simulationModeManager.IsTerrainPreviewActive)
		{
			simulationModeManager.SetTerrainPreviewHidden(true);
		}
		ShowProceduralLoading(0.05f, "Preparing");
		yield return null;
		Scene proceduralScene = SceneManager.GetSceneByName(ProceduralSceneName);
		ProceduralLocationGenerator generator = FindProceduralGenerator(proceduralScene);
		Debug.Assert(generator != null, "The procedural shell requires a generator.");

		IEnumerator generation = generator.Generate(request, palette, ShowProceduralLoading,
			() =>
			{
			if (simulationModeManager.IsTerrainPreviewActive)
			{
				previousDisplayMode = simulationModeManager.SelectedTerrainPreviewDisplayMode;
				previewExitedForCommit = true;
			}
				simulationModeManager.ExitTerrainInspectionMode();
				StaticEntityLocationCache.Remove(currentLocationScript);
			});
		Exception generationException = null;
		try
		{
			while (true)
			{
				bool hasNext = false;
				object yieldedValue = null;
				try
				{
					hasNext = generation.MoveNext();
					if (hasNext)
					{
						yieldedValue = generation.Current;
					}
				}
				catch (Exception exception)
				{
					generationException = exception;
				}

				if (generationException != null || !hasNext)
				{
					break;
				}

				yield return yieldedValue;
			}
		}
		finally
		{
			(generation as IDisposable)?.Dispose();
		}

		if (generationException != null)
		{
			Debug.LogException(generationException);
			generator.AbortGeneration();
			StaticEntityLocationCache.Prepare(currentLocationScript);
			locationTransitionInProgress = false;
			IsReady = true;
			proceduralGenerationPanel.SetGenerating(false);
			CloseMainMenu();
			if (previewExitedForCommit)
			{
				simulationModeManager.EnterTerrainInspectionMode(previousDisplayMode);
			}
			else if (simulationModeManager.IsTerrainPreviewActive)
			{
				simulationModeManager.SetTerrainPreviewHidden(false);
			}
			ShowProceduralLocationError("Procedural generation failed: " + generationException.Message);
			yield break;
		}

		StaticEntityLocationCache.Prepare(currentLocationScript);
		activeProceduralRequest = request;
		for (int i = 0; i < simulationModeManager.turbidityPerView.Count; i++)
		{
			simulationModeManager.turbidityPerView[i] = request.turbidityStrength;
			currentLocationScript.SetTurbidityForView(i, request.turbidityStrength);
		}
		// Each generation sets the location's own current, replacing any Water Current slider change.
		CurrentEstimate visibleCurrent = generator.GeneratedVisibleCurrent;
		currentLocationScript.SetWaterCurrentBearing(visibleCurrent.bearingDegrees);
		currentLocationScript.SetWaterCurrentStrength(LocationScript.StrengthFromCurrentSpeed(visibleCurrent.speed));
		simulationModeManager.ResetCameraForLocation(generator.GeneratedCameraStartPosition);
		simulationModeManager.SetLocationDisplayValue(ProceduralDisplayName);
		currentModeManager?.OnLocationReady();
		IsReady = true;
		locationTransitionInProgress = false;
		proceduralGenerationPanel.SetGenerating(false);
		proceduralGenerationPanel.ShowGeneratedCurrent(request, generator.ResolvedCurrent, visibleCurrent);
		CloseMainMenu();
		if (previewExitedForCommit) simulationModeManager.EnterTerrainInspectionMode(previousDisplayMode);
		proceduralGenerationPanel.SetHeightmapAvailable(true);
	}

	private void SaveProceduralHeightmap()
	{
		if (locationTransitionInProgress || currentLocationScript == null || !currentLocationScript.IsProcedural)
		{
			proceduralGenerationPanel.ShowError("A procedural terrain must finish generating before it can be saved.");
			return;
		}
		Scene proceduralScene = SceneManager.GetSceneByName(ProceduralSceneName);
		ProceduralLocationGenerator generator = FindProceduralGenerator(proceduralScene);
		Debug.Assert(generator != null, "The procedural shell requires a generator for heightmap export.");
		if (!generator.HasGeneratedTerrain)
		{
			proceduralGenerationPanel.ShowError("Generate terrain before saving its heightmap.");
			return;
		}
		try
		{
			string path = generator.SaveCurrentHeightmap();
			proceduralGenerationPanel.ShowInfo("Saved heightmap, material maps, and metadata: " + path);
			Debug.Log("[MainScene] Saved procedural heightmap to " + path);
		}
		catch (Exception exception)
		{
			Debug.LogError("[MainScene] Could not save procedural heightmap: " + exception);
			proceduralGenerationPanel.ShowError("Could not save heightmap: " + exception.Message);
		}
	}

	private IEnumerator UnloadCurrentLocationAndWait()
	{
		simulationModeManager.ExitTerrainInspectionMode();

		if (currentLocationScript != null && currentLocationScript.IsProcedural)
		{
			StaticEntityLocationCache.Remove(currentLocationScript);
		}

		if (!string.IsNullOrEmpty(currentLocationSceneName))
		{
			Scene currentScene = SceneManager.GetSceneByName(currentLocationSceneName);
			if (currentScene.isLoaded)
			{
				AsyncOperation unloadOperation = SceneManager.UnloadSceneAsync(currentScene);
				if (unloadOperation != null)
				{
					yield return unloadOperation;
				}
			}
		}

		currentLocationScript = null;
		currentLocationGameObject = null;
	}

	private static ProceduralLocationGenerator FindProceduralGenerator(Scene scene)
	{
		if (!scene.isLoaded)
		{
			return null;
		}

		foreach (GameObject root in scene.GetRootGameObjects())
		{
			ProceduralLocationGenerator generator = root.GetComponentInChildren<ProceduralLocationGenerator>();
			if (generator != null)
			{
				return generator;
			}
		}

		return null;
	}

	private void ShowProceduralLoading(float progress, string text)
	{
		proceduralGenerationPanel.ShowProgress(progress, text);
	}

	private void ShowProceduralLocationError(string error)
	{
		proceduralGenerationPanel.ShowError(error);
	}

	private void DestroyObstacleEntities()
	{
		EntityQuery obstacleQuery = entityManager.CreateEntityQuery(typeof(BoidObstacle));
		NativeArray<Entity> obstacleEntities = obstacleQuery.ToEntityArray(Allocator.Temp);
		foreach (Entity obstacleEntity in obstacleEntities)
		{
			entityManager.DestroyEntity(obstacleEntity);
		}
		obstacleEntities.Dispose();
	}

	private void RefreshModeButtonVisibility()
	{
		assetBrowserButton.style.display = DisplayStyle.Flex;
		simulationModeButton.style.display = DisplayStyle.Flex;
		if (currentMode == AppMode.Simulation)
		{
			simulationModeButton.style.display = DisplayStyle.None;
		}
		else if (currentMode == AppMode.AssetBrowser)
		{
			assetBrowserButton.style.display = DisplayStyle.None;
		}
	}

	private void OnEntityHoverEnabledChanged(ChangeEvent<bool> evt)
	{
		EntityHoverEnabled = evt.newValue;
		SaveBooleanSetting(EntityHoverEnabledPlayerPrefsKey, EntityHoverEnabled);
	}

	private void OnFpsCounterEnabledChanged(ChangeEvent<bool> evt)
	{
		FpsCounterEnabled = evt.newValue;
		fpsCounter.SetVisible(FpsCounterEnabled);
		SaveBooleanSetting(FpsCounterEnabledPlayerPrefsKey, FpsCounterEnabled);
	}

	private void OnBloomQualityChanged(ChangeEvent<string> evt)
	{
		bool parsed = Enum.TryParse(evt.newValue, out BloomQuality selectedBloomQuality);
		Debug.Assert(parsed, "[MainScene] Bloom quality dropdown contains an unsupported value: " + evt.newValue);
		SelectedBloomQuality = selectedBloomQuality;
		PlayerPrefs.SetInt(BloomQualityPlayerPrefsKey, (int)SelectedBloomQuality);
		PlayerPrefs.Save();

		if (currentLocationScript != null)
		{
			currentLocationScript.UpdateTurbidity();
		}
	}

	private static void SaveBooleanSetting(string playerPrefsKey, bool value)
	{
		int savedValue = 0;
		if (value)
		{
			savedValue = 1;
		}
		PlayerPrefs.SetInt(playerPrefsKey, savedValue);
		PlayerPrefs.Save();
	}

	private void OpenAssetBrowserMode()
	{
		if (currentMode == AppMode.Simulation && simulationModeManager.EntityGroupCount > 0)
		{
			mainMenuConfirmationDialog.Show(
				"Open Asset Browser?",
				simulationModeManager.DescribeGroupRemoval("Opening the Asset Browser"),
				"Open",
				EnterAssetBrowserMode,
				() => { });
			return;
		}

		EnterAssetBrowserMode();
	}

	private void EnterAssetBrowserMode()
	{
		SwitchMode(AppMode.AssetBrowser);
		CloseMainMenu();
	}

	private void OpenSimulationMode()
	{
		SwitchMode(AppMode.Simulation);
		CloseMainMenu();
	}

	/// <summary>
	/// Closes the main menu and returns to the main GUI
	/// </summary>
	private void CloseMainMenu()
	{
		isMainMenuVisible = false;
		mainMenuRoot.style.display = DisplayStyle.None;
		
		// Re-enter the current mode to show its GUI
		if (currentModeManager != null)
		{
			currentModeManager.ExitMenu();
		}
	}

	public void SwitchMode(AppMode newMode)
	{
		if (currentModeManager != null)
		{
			currentModeManager.ExitMode();
		}

		switch (newMode)
		{
			case AppMode.Simulation:
				currentModeManager = simulationModeManager;
				break;
			case AppMode.AssetBrowser:
				currentModeManager = assetBrowserModeManager;
				break;
		}

		currentMode = newMode;
		currentModeManager.EnterMode();
		currentModeManager.SetHudless(isHudless);
	}

	/// <summary>
	/// Checks that an authored location can be switched to before anything is unloaded.
	/// Location names come from scripts, scene files and benchmark configs, so a bad name is
	/// treated as recoverable input: the caller logs the error and keeps the current location.
	/// </summary>
	/// <param name="locationName">Authored location name from StreamingAssets/Locations</param>
	/// <param name="error">Why the location cannot be loaded, or null when it can</param>
	public bool CanLoadAuthoredLocation(string locationName, out string error)
	{
		if (string.IsNullOrEmpty(locationName))
		{
			error = "Location name is empty.";
			return false;
		}
		if (!locationNames.Contains(locationName))
		{
			error = "Unknown location '" + locationName + "'. Available locations: " + string.Join(", ", locationNames) + ", " + ProceduralDisplayName + ".";
			return false;
		}
		if (!Application.CanStreamedLevelBeLoaded(locationName))
		{
			error = "Location '" + locationName + "' has a preset but its scene is not included in the build.";
			return false;
		}
		error = null;
		return true;
	}

	public void SwitchLocation(string locationName)
	{
		if (locationTransitionInProgress)
		{
			Debug.LogWarning("[MainScene] Ignoring location switch while another location is loading.");
			return;
		}

		string error;
		if (!CanLoadAuthoredLocation(locationName, out error))
		{
			Debug.LogError("[MainScene] Cannot switch location: " + error);
			return;
		}

		StartCoroutine(SwitchAuthoredLocationCoroutine(locationName));
	}

	private IEnumerator SwitchAuthoredLocationCoroutine(string locationName)
	{
		Debug.Assert(locationNames.Contains(locationName), "[MainScene] Unknown authored location: " + locationName);
		locationTransitionInProgress = true;
		IsReady = false;
		DestroyObstacleEntities();
		yield return UnloadCurrentLocationAndWait();
		LoadLocation(locationName);
		while (!IsReady)
		{
			yield return null;
		}
		locationTransitionInProgress = false;
	}
}
}
