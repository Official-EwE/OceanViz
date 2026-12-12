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

namespace OceanViz3
{
    /// <summary>
    /// Represents a group whose per-view visibility and size can be edited through the shared Views Setup popup.
    /// </summary>
    internal interface IViewsSetupTarget
    {
        string DisplayName { get; }

        event Action ViewsSetupChanged;

        int[] GetViewVisibilityPercentagesCopy();
        float[] GetViewSizeMultipliersCopy();

        void SetViewVisibilityPercentage(int viewIndex, int value);
        void SetViewSizeMultiplier(int viewIndex, float value);
    }

    public class SimulationModeManager : AppModeManager
    {
        [Header("UI")]
        public GameObject mainGUIUIDocument;
        
        [Header("Scene Objects")]
        public GameObject cameraRig;
        
        // Fields moved from MainScene
        /// <summary>
        /// List of active views in the scene.
        /// </summary>
        public List<View> views = new List<View>();
        public List<float> turbidityPerView = new List<float> { LocationScript.DefaultTurbidity, LocationScript.DefaultTurbidity, LocationScript.DefaultTurbidity, LocationScript.DefaultTurbidity };
        
        /// <summary>
        /// List of active dynamic entity groups (e.g., fish schools) in the scene.
        /// </summary>
        [SerializeField]
        public List<DynamicEntitiesGroup> dynamicEntitiesGroups = new List<DynamicEntitiesGroup>();
        
        /// <summary>
        /// Unique identifier counter for dynamic entity groups.
        /// </summary>
        private int nextDynamicEntityGroupId = 0;
        private int nextStaticEntityGroupId = 0;
        
        /// <summary>
        /// List of active static entity groups (e.g., coral, seaweed) in the scene.
        /// </summary>
        [SerializeField]
        public List<StaticEntitiesGroup> staticEntitiesGroups = new List<StaticEntitiesGroup>();

        //// UI
        public VisualElement mainGui;
        private DropdownField addDynamicRowDropdownField;
        private DropdownField addStaticRowDropdownField;
        private DropdownField locationsDropdownField;
        private Slider waterCurrentStrengthSlider;
        private VisualElement addDynamicRowButton;
        private VisualElement addStaticRowButton;
        private EventCallback<ChangeEvent<string>> dynamicSpeciesChangeCallback;
        private EventCallback<ChangeEvent<string>> staticSpeciesChangeCallback;
        private readonly HashSet<string> availableDynamicSpeciesNames = new HashSet<string>();
        private readonly HashSet<string> availableStaticSpeciesNames = new HashSet<string>();
        private readonly Dictionary<string, string> unavailableStaticSpeciesReasons = new Dictionary<string, string>();
        private readonly Dictionary<string, string> unavailableDynamicSpeciesReasons = new Dictionary<string, string>();
        public VisualTreeAsset DynamicGroupDataRow;
        public VisualTreeAsset StaticGroupDataRow;
        public VisualTreeAsset ViewsSetupPopup;

        private VisualElement viewsSetupPopupContainer;
        private VisualElement viewsSetupPopupRoot;
        private VisualElement viewsSetupPopupCard;
        private Label viewsSetupTitleLabel;
        private Button closeViewsSetupButton;
        private readonly List<SliderInt> viewsSetupSliders = new List<SliderInt>();
        private readonly List<Label> viewsSetupSliderValueLabels = new List<Label>();
        private readonly List<Slider> viewsSetupSizeSliders = new List<Slider>();
        private readonly List<Label> viewsSetupSizeSliderValueLabels = new List<Label>();
        private IViewsSetupTarget activeViewsSetupTarget;
        private Toggle lodDebugEnabledToggle;
        private DropdownField lodForceDropdownField;
        private Slider lod1DistanceSlider;
        private Slider lod2DistanceSlider;
        private Label lod1DistanceValueLabel;
        private Label lod2DistanceValueLabel;
        private Label lodDebugStatusLabel;
        private Button lodDebugHeaderButton;
        private VisualElement lodDebugContent;
        private bool lodDebugPanelOpen;
        private Entity lodDebugSettingsEntity;
        
        private EventCallback<ChangeEvent<string>> locationChangeCallback;

        private EntityManager entityManager;
        private bool isHudless;
        private bool isAutomaticCameraModeActive;
        private Button playSimulationButton;
        private Button pauseSimulationButton;
        private Button activateAutomaticCameraModeButton;
        private Button terrainInspectionButton;
        private Button terrainInspectionCloseButton;
        private VisualElement dataFeeder;
        private VisualElement mainMenuButton;
        private VisualElement simulationPlaybackControls;
        private VisualElement cameraModeControls;
        private readonly ProceduralTerrainInspectionMode terrainInspectionMode = new ProceduralTerrainInspectionMode();
        private const float TerrainPreviewSidebarWidth = 360.0f;
        private VisualElement terrainPreviewSidebar;
        private Button previewColorGradientButton;
        private Button previewRenderedButton;
        private Button previewMaterialTypesButton;
        private Label previewMaterialLegend;
        private Label previewHeightLegend;
        private VisualElement proceduralGenerationProgress;
        private Label proceduralLoadingText;
        private ProgressBar proceduralLoadingProgress;
        public bool IsTerrainPreviewActive => terrainInspectionMode.IsActive;
        public TerrainPreviewDisplayMode SelectedTerrainPreviewDisplayMode => terrainInspectionMode.DisplayMode;
        private bool isSimulationPaused;
        private EntityHoverController entityHoverController;
        private SceneSetupFileDialogs sceneSetupFileDialogs;
        private ConfirmationDialog confirmationDialog;
        private bool useSyntheticEntityHover;
        private Vector2 syntheticEntityHoverScreenPosition;

        public override void Setup(MainScene mainScene)
        {
            base.Setup(mainScene);
            
            entityManager = World.DefaultGameObjectInjectionWorld.EntityManager;

            mainGui = mainGUIUIDocument.GetComponent<UIDocument>().rootVisualElement;
            entityHoverController = new EntityHoverController();
            entityHoverController.Setup(mainScene, this, mainGui);
            sceneSetupFileDialogs = new SceneSetupFileDialogs(mainGui);
            confirmationDialog = new ConfirmationDialog(mainGui, "SimulationConfirmationDialog");

            // Main Menu Button
            mainMenuButton = mainGui.Q<Button>("MainMenuButton");
            Debug.Assert(mainMenuButton != null, "[SimulationModeManager] MainMenuButton is required.");
            mainMenuButton.RegisterCallback<ClickEvent>((evt) => this.mainScene.ToggleMainMenu());

            SetupSimulationPlaybackControls();
            SetupTerrainInspectionButton();

            // LocationsDropdownField
            locationsDropdownField = mainGui.Q<DropdownField>("LocationsDropdownField");
            locationsDropdownField.choices.Clear();
            for (int i = 0; i < mainScene.locationNames.Count; i++)
            {
                locationsDropdownField.choices.Add(mainScene.locationNames[i]);
            }
            locationsDropdownField.choices.Add(MainScene.ProceduralDisplayName);
            if (mainScene.locationNames.Count > 0)
            {
                locationsDropdownField.value = mainScene.currentLocationName;
            }
            locationChangeCallback = (evt) => OnLocationLocationDropdownFieldChanged(evt.newValue);
            locationsDropdownField.RegisterCallback(locationChangeCallback);

            waterCurrentStrengthSlider = mainGui.Q<Slider>("WaterCurrentStrengthSlider");
            Debug.Assert(waterCurrentStrengthSlider != null, "[SimulationModeManager] WaterCurrentStrengthSlider is required.");
            waterCurrentStrengthSlider.lowValue = LocationScript.MinWaterCurrentStrength;
            waterCurrentStrengthSlider.highValue = LocationScript.MaxWaterCurrentStrength;
            waterCurrentStrengthSlider.RegisterValueChangedCallback(OnWaterCurrentStrengthSliderValueChanged);
            
            //// Presets
            if (DynamicGroupDataRow == null){Debug.LogError("[SimulationModeManager] DynamicGroupDataRow is null");}
            if (StaticGroupDataRow == null){Debug.LogError("[SimulationModeManager] StaticGroupDataRow is null");}
            if (ViewsSetupPopup == null){Debug.LogError("[SimulationModeManager] ViewsSetupPopup is null");}

            SetupViewsSetupPopup();

            // Read StreamingAssets folder to populate the presets lists
            GroupPresetsManager.Instance.UpdatePresets();
            
            addDynamicRowDropdownField = mainGui.Q<DropdownField>("AddDynamicRowDropdownField");
            addStaticRowDropdownField = mainGui.Q<DropdownField>("AddStaticRowDropdownField");

            // Clear existing choices to avoid duplicates
            addDynamicRowDropdownField.choices.Clear();
            addStaticRowDropdownField.choices.Clear();

            // Populate the dropdowns with preset names
            foreach (DynamicEntityPreset dynamicEntityPreset in GroupPresetsManager.Instance.dynamicEntitiesPresetsList)
            {
                addDynamicRowDropdownField.choices.Add(dynamicEntityPreset.name);
            }
            foreach (StaticEntityPreset staticEntityPreset in GroupPresetsManager.Instance.staticEntitiesPresetsList)
            {
                addStaticRowDropdownField.choices.Add(staticEntityPreset.name);
            }

            addDynamicRowDropdownField.formatListItemCallback = FormatDynamicSpeciesChoice;
            addDynamicRowDropdownField.formatSelectedValueCallback = FormatDynamicSpeciesChoice;
            addStaticRowDropdownField.formatListItemCallback = FormatStaticSpeciesChoice;
            addStaticRowDropdownField.formatSelectedValueCallback = FormatStaticSpeciesChoice;
            // Availability reasons make entries longer than the side panel, so the lists open at content width.
            ContentWidthDropdown.Attach(addDynamicRowDropdownField);
            ContentWidthDropdown.Attach(addStaticRowDropdownField);

            // Set the default value of the dropdown to the first element of the choices list
            addDynamicRowDropdownField.value = addDynamicRowDropdownField.choices[0];
            addStaticRowDropdownField.value = addStaticRowDropdownField.choices[0];

            // AddRowButton
            addDynamicRowButton = mainGui.Q<Button>("AddDynamicRowButton");
            addDynamicRowButton.RegisterCallback<ClickEvent>((evt) => SpawnSelectedDynamicPreset());
            addStaticRowButton = mainGui.Q<Button>("AddStaticRowButton");
            addStaticRowButton.RegisterCallback<ClickEvent>((evt) => SpawnSelectedStaticPreset());
            dynamicSpeciesChangeCallback = (evt) => RefreshSpeciesAddButtonStates();
            staticSpeciesChangeCallback = (evt) => RefreshSpeciesAddButtonStates();
            addDynamicRowDropdownField.RegisterValueChangedCallback(dynamicSpeciesChangeCallback);
            addStaticRowDropdownField.RegisterValueChangedCallback(staticSpeciesChangeCallback);
            MeshHabitatSetupSystem.AvailabilityChanged -= OnMeshHabitatAvailabilityChanged;
            MeshHabitatSetupSystem.AvailabilityChanged += OnMeshHabitatAvailabilityChanged;
            RefreshSpeciesAvailabilityUI();

            // ViewCount buttons callbacks
            mainGui.Q<Button>("SetViews1").RegisterCallback<ClickEvent>((evt) => SetViewCountAndUpdateGUIState(1));
            mainGui.Q<Button>("SetViews2").RegisterCallback<ClickEvent>((evt) => SetViewCountAndUpdateGUIState(2));
            mainGui.Q<Button>("SetViews3").RegisterCallback<ClickEvent>((evt) => SetViewCountAndUpdateGUIState(3));
            mainGui.Q<Button>("SetViews4").RegisterCallback<ClickEvent>((evt) => SetViewCountAndUpdateGUIState(4));

            SetupLODDebugPanel();
            
            // Swim mode
            mainGui.Q<Button>("ActivateSwimModeButton").RegisterCallback<ClickEvent>((evt) => ActivateSwimMode());
            
            // Automatic camera mode
            activateAutomaticCameraModeButton = mainGui.Q<Button>("ActivateAutomaticCameraModeButton");
            Debug.Assert(activateAutomaticCameraModeButton != null, "[SimulationModeManager] ActivateAutomaticCameraModeButton is required.");
            activateAutomaticCameraModeButton.RegisterCallback<ClickEvent>((evt) => ActivateAutomaticCameraMode());

            // Save/Load scene setup
            Button saveSceneButton = mainGui.Q<Button>("SaveScene");
            Debug.Assert(saveSceneButton != null, "[SimulationModeManager] SaveScene button not found in UI.");
            if (saveSceneButton != null)
            {
                saveSceneButton.RegisterCallback<ClickEvent>((evt) => SaveSceneSetup());
            }

            Button loadSceneButton = mainGui.Q<Button>("LoadScene");
            Debug.Assert(loadSceneButton != null, "[SimulationModeManager] LoadScene button not found in UI.");
            if (loadSceneButton != null)
            {
                loadSceneButton.RegisterCallback<ClickEvent>((evt) => LoadSceneSetup());
            }
        }

        /// <summary>
        /// Connects the top-screen Play and Pause buttons to the shared Unity simulation clock.
        /// </summary>
        private void SetupSimulationPlaybackControls()
        {
            playSimulationButton = mainGui.Q<Button>("PlaySimulationButton");
            pauseSimulationButton = mainGui.Q<Button>("PauseSimulationButton");
            Debug.Assert(playSimulationButton != null, "[SimulationModeManager] PlaySimulationButton not found in UI.");
            Debug.Assert(pauseSimulationButton != null, "[SimulationModeManager] PauseSimulationButton not found in UI.");

            playSimulationButton.generateVisualContent += DrawPlaySimulationIcon;
            pauseSimulationButton.generateVisualContent += DrawPauseSimulationIcon;
            playSimulationButton.clicked += PlaySimulation;
            pauseSimulationButton.clicked += PauseSimulation;
            SetSimulationPaused(false);
        }

        private void SetupTerrainInspectionButton()
        {
            terrainInspectionButton = mainGui.Q<Button>("TerrainInspectionButton");
            terrainInspectionCloseButton = mainGui.Q<Button>("TerrainInspectionCloseButton");
            dataFeeder = mainGui.Q<VisualElement>("DataFeeder");
            simulationPlaybackControls = mainGui.Q<VisualElement>("SimulationPlaybackControls");
            cameraModeControls = mainGui.Q<VisualElement>("CameraModeControls");
            Debug.Assert(terrainInspectionButton != null, "[SimulationModeManager] TerrainInspectionButton is required.");
            Debug.Assert(terrainInspectionCloseButton != null, "[SimulationModeManager] TerrainInspectionCloseButton is required.");
            Debug.Assert(dataFeeder != null, "[SimulationModeManager] DataFeeder is required.");
            Debug.Assert(simulationPlaybackControls != null, "[SimulationModeManager] SimulationPlaybackControls is required.");
            Debug.Assert(cameraModeControls != null, "[SimulationModeManager] CameraModeControls is required.");
            terrainPreviewSidebar = mainGui.Q<VisualElement>("TerrainPreviewSidebar");
            previewColorGradientButton = mainGui.Q<Button>("PreviewColorGradientButton");
            previewRenderedButton = mainGui.Q<Button>("PreviewRenderedButton");
            previewMaterialTypesButton = mainGui.Q<Button>("PreviewMaterialTypesButton");
            previewMaterialLegend = mainGui.Q<Label>("PreviewMaterialLegend");
            previewHeightLegend = mainGui.Q<Label>("PreviewHeightLegend");
            Debug.Assert(previewHeightLegend != null, "Terrain preview requires its fixed height legend.");

            Debug.Assert(previewMaterialTypesButton != null && previewMaterialLegend != null,
                "[SimulationModeManager] Material preview requires its button and legend.");
            proceduralGenerationProgress = mainGui.Q<VisualElement>("ProceduralGenerationProgress");
            proceduralLoadingText = mainGui.Q<Label>("ProceduralLoadingText");
            proceduralLoadingProgress = mainGui.Q<ProgressBar>("ProceduralLoadingProgress");
            Debug.Assert(terrainPreviewSidebar != null && previewColorGradientButton != null && previewRenderedButton != null,
                "[SimulationModeManager] Terrain preview controls are required.");
            Debug.Assert(proceduralGenerationProgress != null && proceduralLoadingText != null && proceduralLoadingProgress != null,
                "[SimulationModeManager] Terrain preview progress controls are required.");
            terrainPreviewSidebar.style.width = TerrainPreviewSidebarWidth;
            terrainInspectionButton.clicked += ToggleTerrainInspectionMode;
            terrainInspectionCloseButton.clicked += ExitTerrainInspectionMode;
            previewColorGradientButton.clicked += () => SetTerrainPreviewDisplayMode(TerrainPreviewDisplayMode.ColorGradient);
            previewRenderedButton.clicked += () => SetTerrainPreviewDisplayMode(TerrainPreviewDisplayMode.Rendered);
            previewMaterialTypesButton.clicked += () => SetTerrainPreviewDisplayMode(TerrainPreviewDisplayMode.MaterialTypes);
            terrainInspectionButton.style.display = DisplayStyle.None;
            terrainInspectionCloseButton.style.display = DisplayStyle.None;
        }

        private void ToggleTerrainInspectionMode()
        {
            if (terrainInspectionMode.IsActive)
            {
                ExitTerrainInspectionMode();
                return;
            }

            EnterTerrainInspectionMode(TerrainPreviewDisplayMode.ColorGradient);
        }

        public void EnterTerrainInspectionMode(TerrainPreviewDisplayMode displayMode)
        {
            if (mainScene.currentLocationScript == null || !mainScene.currentLocationScript.IsProcedural)
            {
                Debug.LogWarning("[SimulationModeManager] Terrain preview requires a procedural location.");
                return;
            }

            SimulationModeCameraRig rig = cameraRig.GetComponent<SimulationModeCameraRig>();
            Debug.Assert(rig != null, "[SimulationModeManager] Terrain inspection requires SimulationModeCameraRig.");
            if (rig.isActive)
            {
                DectivateSwimMode();
            }
            if (isAutomaticCameraModeActive)
            {
                DectivateAutomaticCameraMode();
            }

            float previewWidth = Mathf.Max(mainGui.resolvedStyle.width, Screen.width);
            terrainInspectionMode.Enter(mainScene, TerrainPreviewSidebarWidth, previewWidth, IsPointerInTerrainPreviewView);
            SetTerrainPreviewDisplayMode(displayMode);
            SetTerrainInspectionInterface(true);
        }

        public void SetTerrainPreviewHidden(bool hidden)
        {
            terrainInspectionMode.SetTerrainHidden(hidden);
        }

        private void SetTerrainPreviewDisplayMode(TerrainPreviewDisplayMode displayMode)
        {
            terrainInspectionMode.SetDisplayMode(displayMode);
            previewHeightLegend.text = "Fixed relief scale: 0 to " + ProceduralTerrainInspectionMode.ColorSpanMetres.ToString("0") +
                " m above patch minimum (" + terrainInspectionMode.ColorBaseElevation.ToString("0.0") + " m)";
            previewColorGradientButton.SetEnabled(displayMode != TerrainPreviewDisplayMode.ColorGradient);
            previewRenderedButton.SetEnabled(displayMode != TerrainPreviewDisplayMode.Rendered);
            previewMaterialTypesButton.SetEnabled(displayMode != TerrainPreviewDisplayMode.MaterialTypes);
            previewMaterialLegend.style.display = DisplayStyle.None;
            if (displayMode == TerrainPreviewDisplayMode.MaterialTypes) previewMaterialLegend.style.display = DisplayStyle.Flex;
            previewHeightLegend.style.display = DisplayStyle.None;
            if (displayMode == TerrainPreviewDisplayMode.ColorGradient) previewHeightLegend.style.display = DisplayStyle.Flex;
        }

        /// <summary>
        /// True only while the pointer is over the visible terrain preview: inside the preview camera's
        /// area of the focused window, and not over the sidebar, progress text, popups, menus or other GUI.
        /// The preview's orbit and wheel zoom react only then.
        /// </summary>
        internal bool IsPointerInTerrainPreviewView(Vector2 screenPosition)
        {
            if (!Application.isFocused)
            {
                return false;
            }
            if (!terrainInspectionMode.ViewPixelRect.Contains(screenPosition))
            {
                return false;
            }
            return !IsPointerOverTerrainPreviewGui(screenPosition);
        }

        private bool IsPointerOverTerrainPreviewGui(Vector2 screenPosition)
        {
            if (mainScene.IsMainMenuVisible)
            {
                return true;
            }
            if (mainScene.IsPointerOverFpsCounter(screenPosition))
            {
                return true;
            }
            Debug.Assert(mainGui != null && mainGui.panel != null,
                "[SimulationModeManager] Terrain preview requires an active UI panel.");
            Vector2 topDownScreenPosition = new Vector2(screenPosition.x, Screen.height - screenPosition.y);
            Vector2 panelPosition = RuntimePanelUtils.ScreenToPanel(mainGui.panel, topDownScreenPosition);
            if (terrainPreviewSidebar.worldBound.Contains(panelPosition))
            {
                return true;
            }
            if (proceduralGenerationProgress.resolvedStyle.display != DisplayStyle.None &&
                (proceduralLoadingText.worldBound.Contains(panelPosition) ||
                 proceduralLoadingProgress.worldBound.Contains(panelPosition)))
            {
                return true;
            }

            VisualElement picked = mainGui.panel.Pick(panelPosition);
            while (picked != null && picked != mainGui.panel.visualTree)
            {
                if (picked is Button || picked is Slider || picked is DropdownField || picked is Toggle ||
                    picked is TextField || picked is Label || picked is ScrollView || picked.focusable)
                {
                    return true;
                }
                picked = picked.parent;
            }
            return false;
        }

        public void ExitTerrainInspectionMode()
        {
            if (!terrainInspectionMode.IsActive)
            {
                return;
            }

            terrainInspectionMode.Exit();
            SetTerrainInspectionInterface(false);
        }

        private void SetTerrainInspectionInterface(bool inspectionActive)
        {
            Debug.Assert(terrainInspectionButton != null, "[SimulationModeManager] TerrainInspectionButton is required.");
            Debug.Assert(terrainInspectionCloseButton != null, "[SimulationModeManager] TerrainInspectionCloseButton is required.");
            if (inspectionActive)
            {
                dataFeeder.style.display = DisplayStyle.None;
                terrainPreviewSidebar.style.display = DisplayStyle.Flex;
                mainMenuButton.style.display = DisplayStyle.None;
                simulationPlaybackControls.style.display = DisplayStyle.None;
                cameraModeControls.style.display = DisplayStyle.None;
                terrainInspectionButton.style.display = DisplayStyle.None;
                terrainInspectionCloseButton.style.display = DisplayStyle.Flex;
            }
            else
            {
                dataFeeder.style.display = DisplayStyle.Flex;
                terrainPreviewSidebar.style.display = DisplayStyle.None;
                mainMenuButton.style.display = DisplayStyle.Flex;
                simulationPlaybackControls.style.display = DisplayStyle.Flex;
                cameraModeControls.style.display = DisplayStyle.Flex;
                terrainInspectionCloseButton.style.display = DisplayStyle.None;
                terrainInspectionButton.style.display = DisplayStyle.Flex;
                terrainInspectionButton.tooltip = "Open Terrain Preview";
                Color borderColor = new Color32(0x66, 0x66, 0x66, 0xFF);
                terrainInspectionButton.style.borderLeftColor = borderColor;
                terrainInspectionButton.style.borderRightColor = borderColor;
                terrainInspectionButton.style.borderTopColor = borderColor;
                terrainInspectionButton.style.borderBottomColor = borderColor;
            }
        }

        private void RefreshTerrainInspectionAvailability()
        {
            bool proceduralLocationActive = mainScene != null &&
                mainScene.currentLocationScript != null &&
                mainScene.currentLocationScript.IsProcedural;
            if (!proceduralLocationActive)
            {
                ExitTerrainInspectionMode();
            }
            if (proceduralLocationActive)
            {
                if (terrainInspectionMode.IsActive)
                {
                    terrainInspectionButton.style.display = DisplayStyle.None;
                    terrainInspectionCloseButton.style.display = DisplayStyle.Flex;
                }
                else
                {
                    terrainInspectionButton.style.display = DisplayStyle.Flex;
                    terrainInspectionCloseButton.style.display = DisplayStyle.None;
                }
            }
            else
            {
                terrainInspectionButton.style.display = DisplayStyle.None;
                terrainInspectionCloseButton.style.display = DisplayStyle.None;
            }
        }

        private void DrawPlaySimulationIcon(MeshGenerationContext context)
        {
            Rect contentRect = playSimulationButton.contentRect;
            Vector2 center = contentRect.center;
            Painter2D painter = context.painter2D;
            painter.fillColor = Color.white;
            painter.BeginPath();
            painter.MoveTo(new Vector2(center.x - 3.5f, center.y - 5.0f));
            painter.LineTo(new Vector2(center.x + 4.5f, center.y));
            painter.LineTo(new Vector2(center.x - 3.5f, center.y + 5.0f));
            painter.ClosePath();
            painter.Fill();
        }

        private void DrawPauseSimulationIcon(MeshGenerationContext context)
        {
            Rect contentRect = pauseSimulationButton.contentRect;
            Vector2 center = contentRect.center;
            Painter2D painter = context.painter2D;
            painter.fillColor = Color.white;
            DrawFilledRectangle(painter, center.x - 4.5f, center.y - 5.0f, 3.0f, 10.0f);
            DrawFilledRectangle(painter, center.x + 1.5f, center.y - 5.0f, 3.0f, 10.0f);
        }

        private static void DrawFilledRectangle(Painter2D painter, float x, float y, float width, float height)
        {
            painter.BeginPath();
            painter.MoveTo(new Vector2(x, y));
            painter.LineTo(new Vector2(x + width, y));
            painter.LineTo(new Vector2(x + width, y + height));
            painter.LineTo(new Vector2(x, y + height));
            painter.ClosePath();
            painter.Fill();
        }

        private void PlaySimulation()
        {
            SetSimulationPaused(false);
        }

        private void PauseSimulation()
        {
            SetSimulationPaused(true);
        }

        private void SetSimulationPaused(bool paused)
        {
            isSimulationPaused = paused;
            if (isSimulationPaused)
            {
                Time.timeScale = 0.0f;
            }
            else
            {
                Time.timeScale = 1.0f;
            }

            playSimulationButton.SetEnabled(isSimulationPaused);
            pauseSimulationButton.SetEnabled(!isSimulationPaused);
        }

        private void SetupLODDebugPanel()
        {
            if (!ShouldShowLODDebugPanel())
            {
                return;
            }

            EnsureLODDebugSettingsEntity();

            VisualElement dataFeeder = mainGui.Q<VisualElement>("DataFeeder");
            Debug.Assert(dataFeeder != null, "[SimulationModeManager] DataFeeder not found in Simulation UI.");
            if (dataFeeder == null)
            {
                return;
            }

            LODDebugSettings settings = GetLODDebugSettings();

            VisualElement panel = new VisualElement();
            panel.name = "LODDebugPanel";
            panel.style.flexGrow = 0;
            panel.style.flexShrink = 0;
            panel.style.paddingTop = 4;
            panel.style.paddingRight = 4;
            panel.style.paddingBottom = 4;
            panel.style.paddingLeft = 4;
            panel.style.borderTopWidth = 1;
            panel.style.borderTopColor = new Color(0.12f, 0.12f, 0.12f, 1.0f);

            lodDebugHeaderButton = new Button(ToggleLODDebugPanel);
            lodDebugHeaderButton.style.unityFontStyleAndWeight = FontStyle.Bold;
            lodDebugHeaderButton.style.unityTextAlign = TextAnchor.MiddleCenter;
            panel.Add(lodDebugHeaderButton);

            lodDebugContent = new VisualElement();
            panel.Add(lodDebugContent);

            lodDebugEnabledToggle = new Toggle("Override LOD distances");
            lodDebugEnabledToggle.SetValueWithoutNotify(settings.DebugOverridesEnabled);
            lodDebugEnabledToggle.RegisterValueChangedCallback(OnLODDebugEnabledChanged);
            lodDebugContent.Add(lodDebugEnabledToggle);

            lodForceDropdownField = new DropdownField("Force");
            lodForceDropdownField.choices = new List<string> { "Auto", "LOD 0", "LOD 1", "LOD 2" };
            lodForceDropdownField.SetValueWithoutNotify(GetLODForceDropdownValue(settings.ForcedLOD));
            lodForceDropdownField.RegisterValueChangedCallback(OnLODForceDropdownChanged);
            lodDebugContent.Add(lodForceDropdownField);

            lod1DistanceSlider = new Slider("LOD1", 0.0f, 200.0f);
            lod1DistanceSlider.SetValueWithoutNotify(settings.LOD1Distance);
            lod1DistanceSlider.RegisterValueChangedCallback(OnLOD1DistanceChanged);
            lodDebugContent.Add(lod1DistanceSlider);

            lod1DistanceValueLabel = new Label();
            lodDebugContent.Add(lod1DistanceValueLabel);

            lod2DistanceSlider = new Slider("LOD2", 0.0f, 300.0f);
            lod2DistanceSlider.SetValueWithoutNotify(settings.LOD2Distance);
            lod2DistanceSlider.RegisterValueChangedCallback(OnLOD2DistanceChanged);
            lodDebugContent.Add(lod2DistanceSlider);

            lod2DistanceValueLabel = new Label();
            lodDebugContent.Add(lod2DistanceValueLabel);

            lodDebugStatusLabel = new Label();
            lodDebugStatusLabel.style.whiteSpace = WhiteSpace.Normal;
            lodDebugStatusLabel.style.fontSize = 10;
            lodDebugContent.Add(lodDebugStatusLabel);

            Button resetButton = new Button(ResetLODDebugSettings);
            resetButton.text = "Reset LOD Debug";
            lodDebugContent.Add(resetButton);

            Label note = new Label("Dynamic ECS boids only. Static LOD switching is not implemented.");
            note.style.whiteSpace = WhiteSpace.Normal;
            note.style.fontSize = 10;
            lodDebugContent.Add(note);

            RefreshLODDebugValueLabels(settings);
            SetLODDebugPanelOpen(false);
            dataFeeder.Add(panel);
        }

        private bool ShouldShowLODDebugPanel()
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            return true;
#else
            return false;
#endif
        }

        private void ToggleLODDebugPanel()
        {
            SetLODDebugPanelOpen(!lodDebugPanelOpen);
        }

        private void SetLODDebugPanelOpen(bool open)
        {
            lodDebugPanelOpen = open;

            if (lodDebugContent != null)
            {
                if (lodDebugPanelOpen)
                {
                    lodDebugContent.style.display = DisplayStyle.Flex;
                }
                else
                {
                    lodDebugContent.style.display = DisplayStyle.None;
                }
            }

            if (lodDebugHeaderButton != null)
            {
                if (lodDebugPanelOpen)
                {
                    lodDebugHeaderButton.text = "LOD Debug v";
                }
                else
                {
                    lodDebugHeaderButton.text = "LOD Debug >";
                }
            }
        }

        private void EnsureLODDebugSettingsEntity()
        {
            Debug.Assert(entityManager != null, "[SimulationModeManager] EntityManager is null; cannot setup LOD debug settings.");
            if (entityManager == null)
            {
                return;
            }

            if (lodDebugSettingsEntity != Entity.Null && entityManager.Exists(lodDebugSettingsEntity))
            {
                return;
            }

            EntityQuery query = entityManager.CreateEntityQuery(typeof(LODDebugSettings));
            int settingsCount = query.CalculateEntityCount();
            if (settingsCount == 0)
            {
                lodDebugSettingsEntity = entityManager.CreateEntity(typeof(LODDebugSettings));
                entityManager.SetName(lodDebugSettingsEntity, "LOD Debug Settings");
                entityManager.SetComponentData(lodDebugSettingsEntity, LODDebugSettings.CreateDefault());
                query.Dispose();
                return;
            }

            if (settingsCount == 1)
            {
                lodDebugSettingsEntity = query.GetSingletonEntity();
                query.Dispose();
                return;
            }

            Debug.LogError("[SimulationModeManager] Multiple LODDebugSettings singletons found.");
            Debug.Assert(false, "[SimulationModeManager] Multiple LODDebugSettings singletons found.");
            NativeArray<Entity> settingsEntities = query.ToEntityArray(Allocator.Temp);
            lodDebugSettingsEntity = settingsEntities[0];
            settingsEntities.Dispose();
            query.Dispose();
        }

        private LODDebugSettings GetLODDebugSettings()
        {
            EnsureLODDebugSettingsEntity();
            Debug.Assert(lodDebugSettingsEntity != Entity.Null, "[SimulationModeManager] LOD debug settings entity is missing.");
            if (lodDebugSettingsEntity == Entity.Null)
            {
                return LODDebugSettings.CreateDefault();
            }

            return entityManager.GetComponentData<LODDebugSettings>(lodDebugSettingsEntity);
        }

        private void SetLODDebugSettings(LODDebugSettings settings)
        {
            EnsureLODDebugSettingsEntity();
            Debug.Assert(lodDebugSettingsEntity != Entity.Null, "[SimulationModeManager] LOD debug settings entity is missing.");
            if (lodDebugSettingsEntity == Entity.Null)
            {
                return;
            }

            entityManager.SetComponentData(lodDebugSettingsEntity, settings);
        }

        private void OnLODDebugEnabledChanged(ChangeEvent<bool> evt)
        {
            LODDebugSettings settings = GetLODDebugSettings();
            settings.DebugOverridesEnabled = evt.newValue;
            SetLODDebugSettings(settings);
            RefreshLODDebugValueLabels(settings);
            Debug.Log("[SimulationModeManager] LOD distance overrides " + GetEnabledText(settings.DebugOverridesEnabled) + ".");
        }

        private void OnLODForceDropdownChanged(ChangeEvent<string> evt)
        {
            LODDebugSettings settings = GetLODDebugSettings();
            settings.ForcedLOD = GetForcedLODFromDropdownValue(evt.newValue);
            SetLODDebugSettings(settings);
            RefreshLODDebugValueLabels(settings);
            Debug.Log("[SimulationModeManager] LOD force mode set to " + GetLODForceDropdownValue(settings.ForcedLOD) + ". Dynamic entities without that LOD asset will clamp to their highest available LOD.");
        }

        private void OnLOD1DistanceChanged(ChangeEvent<float> evt)
        {
            LODDebugSettings settings = GetLODDebugSettings();
            settings.LOD1Distance = Mathf.Max(0.0f, evt.newValue);
            if (settings.LOD2Distance < settings.LOD1Distance)
            {
                settings.LOD2Distance = settings.LOD1Distance;
                if (lod2DistanceSlider != null)
                {
                    lod2DistanceSlider.SetValueWithoutNotify(settings.LOD2Distance);
                }
            }

            SetLODDebugSettings(settings);
            RefreshLODDebugValueLabels(settings);
            Debug.Log("[SimulationModeManager] LOD1 debug distance set to " + settings.LOD1Distance.ToString("F1") + "m.");
        }

        private void OnLOD2DistanceChanged(ChangeEvent<float> evt)
        {
            LODDebugSettings settings = GetLODDebugSettings();
            settings.LOD2Distance = Mathf.Max(0.0f, evt.newValue);
            if (settings.LOD2Distance < settings.LOD1Distance)
            {
                settings.LOD2Distance = settings.LOD1Distance;
                if (lod2DistanceSlider != null)
                {
                    lod2DistanceSlider.SetValueWithoutNotify(settings.LOD2Distance);
                }
            }

            SetLODDebugSettings(settings);
            RefreshLODDebugValueLabels(settings);
            Debug.Log("[SimulationModeManager] LOD2 debug distance set to " + settings.LOD2Distance.ToString("F1") + "m.");
        }

        private void ResetLODDebugSettings()
        {
            LODDebugSettings settings = LODDebugSettings.CreateDefault();
            SetLODDebugSettings(settings);

            if (lodDebugEnabledToggle != null)
            {
                lodDebugEnabledToggle.SetValueWithoutNotify(settings.DebugOverridesEnabled);
            }

            if (lodForceDropdownField != null)
            {
                lodForceDropdownField.SetValueWithoutNotify(GetLODForceDropdownValue(settings.ForcedLOD));
            }

            if (lod1DistanceSlider != null)
            {
                lod1DistanceSlider.SetValueWithoutNotify(settings.LOD1Distance);
            }

            if (lod2DistanceSlider != null)
            {
                lod2DistanceSlider.SetValueWithoutNotify(settings.LOD2Distance);
            }

            RefreshLODDebugValueLabels(settings);
            Debug.Log("[SimulationModeManager] LOD debug settings reset.");
        }

        private string GetLODForceDropdownValue(int forcedLOD)
        {
            if (forcedLOD == 0)
            {
                return "LOD 0";
            }

            if (forcedLOD == 1)
            {
                return "LOD 1";
            }

            if (forcedLOD == 2)
            {
                return "LOD 2";
            }

            return "Auto";
        }

        private int GetForcedLODFromDropdownValue(string value)
        {
            if (value == "LOD 0")
            {
                return 0;
            }

            if (value == "LOD 1")
            {
                return 1;
            }

            if (value == "LOD 2")
            {
                return 2;
            }

            return LODDebugSettings.AutoLOD;
        }

        private void RefreshLODDebugValueLabels(LODDebugSettings settings)
        {
            if (lod1DistanceValueLabel != null)
            {
                lod1DistanceValueLabel.text = "LOD1 starts after " + settings.LOD1Distance.ToString("F1") + "m";
            }

            if (lod2DistanceValueLabel != null)
            {
                lod2DistanceValueLabel.text = "LOD2 starts after " + settings.LOD2Distance.ToString("F1") + "m";
            }

            if (lodDebugStatusLabel != null)
            {
                string distanceMode = "Default distances";
                if (settings.DebugOverridesEnabled)
                {
                    distanceMode = "Debug distances";
                }

                lodDebugStatusLabel.text = "Force: " + GetLODForceDropdownValue(settings.ForcedLOD) + ". " + distanceMode + ". Force works without enabling distance overrides.";
            }
        }

        private string GetEnabledText(bool enabled)
        {
            if (enabled)
            {
                return "enabled";
            }

            return "disabled";
        }

        private void SetupViewsSetupPopup()
        {
            Debug.Assert(mainGui != null, "[SimulationModeManager] mainGui must exist before setting up the Views Setup popup.");
            Debug.Assert(ViewsSetupPopup != null, "[SimulationModeManager] ViewsSetupPopup asset is not assigned.");
            if (mainGui == null || ViewsSetupPopup == null)
            {
                return;
            }

            viewsSetupPopupContainer = ViewsSetupPopup.CloneTree();
            viewsSetupPopupContainer.style.position = Position.Absolute;
            viewsSetupPopupContainer.style.left = 0;
            viewsSetupPopupContainer.style.top = 0;
            viewsSetupPopupContainer.style.right = 0;
            viewsSetupPopupContainer.style.bottom = 0;
            viewsSetupPopupContainer.pickingMode = PickingMode.Ignore;
            mainGui.Add(viewsSetupPopupContainer);

            viewsSetupPopupRoot = viewsSetupPopupContainer.Q<VisualElement>("ViewsSetupPopupRoot");
            Debug.Assert(viewsSetupPopupRoot != null, "[SimulationModeManager] ViewsSetupPopupRoot not found.");
            if (viewsSetupPopupRoot == null)
            {
                return;
            }
            viewsSetupPopupRoot.pickingMode = PickingMode.Ignore;

            viewsSetupPopupCard = viewsSetupPopupRoot.Q<VisualElement>("ViewsSetupPopupCard");
            Debug.Assert(viewsSetupPopupCard != null, "[SimulationModeManager] ViewsSetupPopupCard not found.");
            if (viewsSetupPopupCard != null)
            {
                viewsSetupPopupCard.pickingMode = PickingMode.Position;
            }

            viewsSetupTitleLabel = viewsSetupPopupRoot.Q<Label>("ViewsSetupTitleLabel");
            Debug.Assert(viewsSetupTitleLabel != null, "[SimulationModeManager] ViewsSetupTitleLabel not found.");

            closeViewsSetupButton = viewsSetupPopupRoot.Q<Button>("CloseViewsSetupButton");
            Debug.Assert(closeViewsSetupButton != null, "[SimulationModeManager] CloseViewsSetupButton not found.");
            if (closeViewsSetupButton != null)
            {
                closeViewsSetupButton.RegisterCallback<ClickEvent>((evt) => CloseViewsSetupPopup());
            }

            viewsSetupSliders.Clear();
            viewsSetupSliderValueLabels.Clear();
            viewsSetupSizeSliders.Clear();
            viewsSetupSizeSliderValueLabels.Clear();
            for (int i = 0; i < 4; i++)
            {
                SliderInt slider = viewsSetupPopupRoot.Q<SliderInt>("PopulationPercentageSliderInt" + i);
                Debug.Assert(slider != null, "[SimulationModeManager] Views Setup slider not found for index " + i);
                if (slider == null)
                {
                    continue;
                }

                int sliderIndex = i;
                slider.RegisterValueChangedCallback((evt) => OnViewsSetupSliderChanged(sliderIndex, evt));
                viewsSetupSliders.Add(slider);

                Label sliderValueLabel = viewsSetupPopupRoot.Q<Label>("PopulationPercentageValueLabel" + i);
                Debug.Assert(sliderValueLabel != null, "[SimulationModeManager] Views Setup slider value label not found for index " + i);
                viewsSetupSliderValueLabels.Add(sliderValueLabel);

                Slider sizeSlider = viewsSetupPopupRoot.Q<Slider>("ViewSizeSlider" + i);
                Debug.Assert(sizeSlider != null, "[SimulationModeManager] Views Setup size slider not found for index " + i);
                if (sizeSlider == null)
                {
                    continue;
                }

                sizeSlider.RegisterValueChangedCallback((evt) => OnViewsSetupSizeSliderChanged(sliderIndex, evt));
                viewsSetupSizeSliders.Add(sizeSlider);

                Label sizeSliderValueLabel = viewsSetupPopupRoot.Q<Label>("ViewSizeValueLabel" + i);
                Debug.Assert(sizeSliderValueLabel != null, "[SimulationModeManager] Views Setup size slider value label not found for index " + i);
                viewsSetupSizeSliderValueLabels.Add(sizeSliderValueLabel);
            }

            viewsSetupPopupRoot.style.display = DisplayStyle.None;
        }

        private void RegisterViewsSetupButton(VisualElement dataRow, IViewsSetupTarget target)
        {
            Debug.Assert(dataRow != null, "[SimulationModeManager] Cannot register Views Setup button for a null row.");
            Debug.Assert(target != null, "[SimulationModeManager] Cannot register Views Setup button for a null target.");
            if (dataRow == null || target == null)
            {
                return;
            }

            Button viewsSetupButton = dataRow.Q<Button>("ViewsSetupButton");
            Debug.Assert(viewsSetupButton != null, "[SimulationModeManager] ViewsSetupButton not found in row.");
            if (viewsSetupButton == null)
            {
                return;
            }

            viewsSetupButton.RegisterCallback<ClickEvent>((evt) => OpenViewsSetupPopup(target));
        }

        private void OnViewsSetupSliderChanged(int viewIndex, ChangeEvent<int> evt)
        {
            Debug.Assert(activeViewsSetupTarget != null, "[SimulationModeManager] Cannot update popup slider without an active target.");
            if (activeViewsSetupTarget == null)
            {
                return;
            }

            SetViewsSetupSliderValueLabel(viewIndex, evt.newValue);
            activeViewsSetupTarget.SetViewVisibilityPercentage(viewIndex, evt.newValue);
        }

        private void OnViewsSetupSizeSliderChanged(int viewIndex, ChangeEvent<float> evt)
        {
            Debug.Assert(activeViewsSetupTarget != null, "[SimulationModeManager] Cannot update popup size slider without an active target.");
            if (activeViewsSetupTarget == null)
            {
                return;
            }

            SetViewsSetupSizeSliderValueLabel(viewIndex, evt.newValue);
            activeViewsSetupTarget.SetViewSizeMultiplier(viewIndex, evt.newValue);
        }

        private void SetViewsSetupSliderValueLabel(int viewIndex, int value)
        {
            if (viewIndex < 0 || viewIndex >= viewsSetupSliderValueLabels.Count)
            {
                return;
            }

            Label valueLabel = viewsSetupSliderValueLabels[viewIndex];
            if (valueLabel != null)
            {
                valueLabel.text = value + "%";
            }
        }

        private void SetViewsSetupSizeSliderValueLabel(int viewIndex, float value)
        {
            if (viewIndex < 0 || viewIndex >= viewsSetupSizeSliderValueLabels.Count)
            {
                return;
            }

            Label valueLabel = viewsSetupSizeSliderValueLabels[viewIndex];
            if (valueLabel != null)
            {
                valueLabel.text = value.ToString("0.00") + "x";
            }
        }

        private void OpenViewsSetupPopup(IViewsSetupTarget target)
        {
            Debug.Assert(target != null, "[SimulationModeManager] Cannot open Views Setup popup for a null target.");
            Debug.Assert(viewsSetupPopupRoot != null, "[SimulationModeManager] Views Setup popup has not been created.");
            if (target == null || viewsSetupPopupRoot == null)
            {
                return;
            }

            if (activeViewsSetupTarget != null)
            {
                activeViewsSetupTarget.ViewsSetupChanged -= RefreshViewsSetupPopup;
            }

            activeViewsSetupTarget = target;
            activeViewsSetupTarget.ViewsSetupChanged += RefreshViewsSetupPopup;
            viewsSetupPopupRoot.style.display = DisplayStyle.Flex;
            RefreshViewsSetupPopup();
        }

        private void CloseViewsSetupPopup()
        {
            if (activeViewsSetupTarget != null)
            {
                activeViewsSetupTarget.ViewsSetupChanged -= RefreshViewsSetupPopup;
                activeViewsSetupTarget = null;
            }

            if (viewsSetupPopupRoot != null)
            {
                viewsSetupPopupRoot.style.display = DisplayStyle.None;
            }
        }

        private void RefreshViewsSetupPopup()
        {
            Debug.Assert(viewsSetupPopupRoot != null, "[SimulationModeManager] Cannot refresh a missing Views Setup popup.");
            if (viewsSetupPopupRoot == null)
            {
                return;
            }

            if (activeViewsSetupTarget == null)
            {
                viewsSetupPopupRoot.style.display = DisplayStyle.None;
                return;
            }

            if (viewsSetupTitleLabel != null)
            {
                viewsSetupTitleLabel.text = activeViewsSetupTarget.DisplayName;
            }

            int[] visibilityPercentages = activeViewsSetupTarget.GetViewVisibilityPercentagesCopy();
            float[] sizeMultipliers = activeViewsSetupTarget.GetViewSizeMultipliersCopy();
            for (int i = 0; i < viewsSetupSliders.Count; i++)
            {
                SliderInt slider = viewsSetupSliders[i];
                if (slider == null)
                {
                    continue;
                }

                if (i < views.Count)
                {
                    if (slider.parent != null)
                    {
                        slider.parent.style.display = DisplayStyle.Flex;
                    }
                }
                else
                {
                    if (slider.parent != null)
                    {
                        slider.parent.style.display = DisplayStyle.None;
                    }
                }

                if (i < visibilityPercentages.Length)
                {
                    slider.SetValueWithoutNotify(visibilityPercentages[i]);
                    SetViewsSetupSliderValueLabel(i, visibilityPercentages[i]);
                }
            }

            for (int i = 0; i < viewsSetupSizeSliders.Count; i++)
            {
                Slider slider = viewsSetupSizeSliders[i];
                if (slider == null)
                {
                    continue;
                }

                if (i < views.Count)
                {
                    if (slider.parent != null)
                    {
                        slider.parent.style.display = DisplayStyle.Flex;
                    }
                }
                else
                {
                    if (slider.parent != null)
                    {
                        slider.parent.style.display = DisplayStyle.None;
                    }
                }

                if (i < sizeMultipliers.Length)
                {
                    slider.SetValueWithoutNotify(sizeMultipliers[i]);
                    SetViewsSetupSizeSliderValueLabel(i, sizeMultipliers[i]);
                }
            }
        }

        private string GetDefaultSceneSetupDirectory()
        {
            string assetsPath = Application.dataPath;
            string projectRoot = Path.GetFullPath(Path.Combine(assetsPath, ".."));
            return Path.Combine(projectRoot, "SavedScenes");
        }

        private void SaveSceneSetup()
        {
            Debug.Assert(mainScene != null, "[SimulationModeManager] SaveSceneSetup requires mainScene.");
            if (mainScene == null)
            {
                Debug.Assert(false, "[SimulationModeManager] mainScene is null in SaveSceneSetup.");
                return;
            }

            if (mainScene.currentLocationScript != null && mainScene.currentLocationScript.IsProcedural)
            {
                Debug.LogWarning("[SimulationModeManager] Temporary procedural locations cannot be saved as scene setups.");
                return;
            }

            if (!MainScene.IsReady || !LocationScript.IsReady)
            {
                Debug.LogWarning("[SimulationModeManager] Cannot save scene setup; simulation is not ready.");
                return;
            }

            string initialDir = GetDefaultSceneSetupDirectory();
            if (!Directory.Exists(initialDir))
            {
                Directory.CreateDirectory(initialDir);
            }

            sceneSetupFileDialogs.ShowSavePath(initialDir, SaveSceneSetupToPath);
        }

        private void SaveSceneSetupToPath(string path)
        {
            Debug.Assert(!string.IsNullOrEmpty(path), "[SimulationModeManager] Save path is empty.");
            if (string.IsNullOrEmpty(path))
            {
                Debug.Assert(false, "[SimulationModeManager] Save path is empty.");
                return;
            }

            string requiredExt = "." + SceneSetupFileDialogs.SceneSetupExtension;
            if (!path.EndsWith(requiredExt, System.StringComparison.OrdinalIgnoreCase))
            {
                path = path + requiredExt;
            }

            SceneSetupFileV1 dto = SceneSetupCapture.Capture(mainScene);
            string json = JsonUtility.ToJson(dto, true);
            File.WriteAllText(path, json);
            Debug.Log("[SimulationModeManager] Scene setup saved: " + path);
        }

        private void LoadSceneSetup()
        {
            Debug.Assert(mainScene != null, "[SimulationModeManager] LoadSceneSetup requires mainScene.");
            if (mainScene == null)
            {
                Debug.Assert(false, "[SimulationModeManager] mainScene is null in LoadSceneSetup.");
                return;
            }

            if (!MainScene.IsReady)
            {
                Debug.LogWarning("[SimulationModeManager] Cannot load scene setup; MainScene is not ready.");
                return;
            }

            string initialDir = GetDefaultSceneSetupDirectory();
            if (!Directory.Exists(initialDir))
            {
                Directory.CreateDirectory(initialDir);
            }

            sceneSetupFileDialogs.ShowOpenPath(initialDir, LoadSceneSetupFromPath);
        }

        private void LoadSceneSetupFromPath(string path)
        {
            Debug.Assert(!string.IsNullOrEmpty(path), "[SimulationModeManager] Open path is empty.");
            if (string.IsNullOrEmpty(path))
            {
                Debug.Assert(false, "[SimulationModeManager] Open path is empty.");
                return;
            }

            if (!File.Exists(path))
            {
                Debug.LogError("[SimulationModeManager] Scene setup file does not exist: " + path);
                Debug.Assert(false, "[SimulationModeManager] Selected scene setup file does not exist.");
                return;
            }

            string json = File.ReadAllText(path);
            SceneSetupFileV1 setup = JsonUtility.FromJson<SceneSetupFileV1>(json);
            if (setup == null)
            {
                Debug.LogError("[SimulationModeManager] Failed to parse scene setup JSON.");
                Debug.Assert(false, "[SimulationModeManager] Failed to parse scene setup JSON.");
                return;
            }
            if (setup.locationName == MainScene.ProceduralDisplayName)
            {
                Debug.LogError("[SimulationModeManager] Temporary procedural locations cannot be loaded from scene setups.");
                return;
            }

            Debug.Assert(mainScene.simulationAPI != null, "[SimulationModeManager] SimulationAPI is null; cannot apply setup.");
            if (mainScene.simulationAPI == null)
            {
                Debug.Assert(false, "[SimulationModeManager] SimulationAPI is null; cannot apply setup.");
                return;
            }

            // Loading clears current scene setup first.
            SceneSetupApplier.ClearCurrentSetup(mainScene.simulationAPI, this);
            SceneSetupApplier.Apply(mainScene.simulationAPI, setup);

            Debug.Log("[SimulationModeManager] Scene setup loaded: " + path);
        }

        public override void EnterMode()
        {
            mainGui.style.display = DisplayStyle.Flex;
            
            // Re-enable camera controls if they were disabled
            if (cameraRig != null) cameraRig.SetActive(true);

            // Add first view if none exist
            if (views.Count == 0)
            {
                SetViewCountAndUpdateGUIState(1);
            }

            // The initial location is loaded before Simulation mode becomes active,
            // so its location-ready callback cannot refresh the species pickers.
            RefreshSpeciesAvailabilityUI();
            RefreshTerrainInspectionAvailability();
            UpdateHudVisibility();
        }

        public override void ExitMode()
        {
            confirmationDialog.TryCancel();
            ExitTerrainInspectionMode();
            sceneSetupFileDialogs.Close();
            SetSimulationPaused(false);
            entityHoverController.Deactivate();
            mainGui.style.display = DisplayStyle.None;
            if (cameraRig != null)
            {
                if(cameraRig.GetComponent<SimulationModeCameraRig>().isActive)
                {
                    DectivateSwimMode();
                }

                if (isAutomaticCameraModeActive)
                {
                    DectivateAutomaticCameraMode();
                }

                cameraRig.SetActive(false);
            }
        }

        public override void EnterMenu()
        {
            sceneSetupFileDialogs.Close();
            entityHoverController.Deactivate();
            mainGui.style.display = DisplayStyle.None;
        }

        public override void ExitMenu()
        {
            mainGui.style.display = DisplayStyle.Flex;
            UpdateHudVisibility();
        }

        public override void OnUpdate()
        {
            // RMB exits swim mode and automatic camera mode
            if (Input.GetMouseButtonDown(1)) // Right mouse button
            {
                if (cameraRig.GetComponent<SimulationModeCameraRig>().isActive)
                {
                    DectivateSwimMode();
                }
                else if (mainScene.mainCamera.transform.parent == mainScene.currentLocationScript.dollyCart.transform)
                {
                    DectivateAutomaticCameraMode();
                }
            }

            entityHoverController.Update(
                IsEntityHoverInteractionAllowed(),
                views.Count,
                useSyntheticEntityHover,
                syntheticEntityHoverScreenPosition);
        }

        private bool IsEntityHoverInteractionAllowed()
        {
            if (mainGui == null)
            {
                return false;
            }

            if (useSyntheticEntityHover)
            {
                return true;
            }

            if (!mainScene.EntityHoverEnabled)
            {
                return false;
            }

            if (Application.isBatchMode || isHudless || isAutomaticCameraModeActive)
            {
                return false;
            }

            if (terrainInspectionMode.IsActive)
            {
                return false;
            }

            if (mainGui.resolvedStyle.display == DisplayStyle.None ||
                mainGui.resolvedStyle.opacity < 0.5f)
            {
                return false;
            }

            if (cameraRig == null)
            {
                return false;
            }

            SimulationModeCameraRig rig = cameraRig.GetComponent<SimulationModeCameraRig>();
            Debug.Assert(rig != null, "[SimulationModeManager] Simulation camera rig controller is required for entity hover.");
            return rig != null && !rig.isActive;
        }

        public void SetSyntheticEntityHoverForBenchmark(bool enabled, Vector2 screenPosition)
        {
            Debug.Assert(
                Application.isEditor || Debug.isDebugBuild || Application.isBatchMode,
                "[SimulationModeManager] Synthetic entity hover is only intended for benchmark-capable builds.");
            useSyntheticEntityHover = enabled;
            syntheticEntityHoverScreenPosition = screenPosition;
            if (!enabled)
            {
                entityHoverController.Deactivate();
            }
        }
        
        public override void OnLocationReady()
        {
            ExitTerrainInspectionMode();
            Button saveSceneButton = mainGui.Q<Button>("SaveScene");
            Debug.Assert(saveSceneButton != null, "[SimulationModeManager] Save Scene button is required.");
            Debug.Assert(mainScene.currentLocationScript != null, "[SimulationModeManager] A ready location is required.");
            saveSceneButton.SetEnabled(!mainScene.currentLocationScript.IsProcedural);
            entityHoverController.Clear();
            EntityHoverSpatialIndexSystem hoverIndexSystem =
                World.DefaultGameObjectInjectionWorld.GetExistingSystemManaged<EntityHoverSpatialIndexSystem>();
            if (hoverIndexSystem != null)
            {
                hoverIndexSystem.RequestStaticRebuild();
            }
            RefreshSpeciesAvailabilityUI();
            RefreshTerrainInspectionAvailability();
            bool hasAutomaticCameraPath = mainScene.currentLocationScript != null && mainScene.currentLocationScript.dollyCart != null;
            activateAutomaticCameraModeButton.SetEnabled(hasAutomaticCameraPath);

            // After the new location is loaded, update all dynamic entities groups
            foreach (DynamicEntitiesGroup group in dynamicEntitiesGroups)
            {
                // Get new boid bounds for all of the group's active habitats (override or preset)
                List<GameObject> newBoidBounds = new List<GameObject>();
                foreach (string habitat in group.GetActiveHabitats())
                {
                    var habitatBounds = mainScene.currentLocationScript.GetBoidBoundsByBiomeName(habitat);
                    if (habitatBounds != null && habitatBounds.Count > 0)
                    {
                        newBoidBounds.AddRange(habitatBounds);
                    }
                    else
                    {
                        Debug.LogWarning($"[MainScene] No boid bounds found for habitat: {habitat} in new location");
                    }
                }

                if (newBoidBounds.Count > 0)
                {
                    // Update the group with new bounds
                    group.UpdateBoidBounds(newBoidBounds);
                }
                else
                {
                    Debug.LogError($"[MainScene] No valid boid bounds found for group {group.name} in any of its habitats");
                }
            }

            // Update all static entities groups
            UpdateStaticEntitiesGroups();

            // Run any pending simulation setup executors for components in the newly loaded location.
            Debug.Assert(mainScene != null, "[SimulationModeManager] mainScene is null in OnLocationReady.");
            if (mainScene != null)
            {
                Debug.Assert(mainScene.simulationAPI != null, "[SimulationModeManager] SimulationAPI is null in OnLocationReady.");
                if (mainScene.simulationAPI != null)
                {
                    mainScene.simulationAPI.RunPendingExecutors();
                }
            }

            // Restore turbidity slider state based on current swim mode status
            if (cameraRig != null)
            {
                var cameraRigController = cameraRig.GetComponent<SimulationModeCameraRig>();
                if (cameraRigController != null && cameraRigController.isActive)
                {
                    SetTurbiditySliderInteractivity(false);
                }
            }
        }

        private void OnLocationLocationDropdownFieldChanged(string locationName)
        {
            if (locationName == MainScene.ProceduralDisplayName)
            {
                bool alreadyProcedural = mainScene.currentLocationScript != null && mainScene.currentLocationScript.IsProcedural;
                if (alreadyProcedural || EntityGroupCount == 0)
                {
                    mainScene.SwitchProceduralLocation();
                    return;
                }

                string previousLocationName = mainScene.currentLocationName;
                confirmationDialog.Show(
                    "Enter Procedural Location?",
                    DescribeGroupRemoval("Entering the Procedural Location"),
                    "Enter",
                    mainScene.SwitchProceduralLocation,
                    () => SetLocationDisplayValue(previousLocationName));
                return;
            }
            if (cameraRig != null)
            {
                var cameraRigController = cameraRig.GetComponent<SimulationModeCameraRig>();
                if (cameraRigController != null)
                {
                    cameraRigController.ResetPositionAndRotation();
                }
            }
            mainScene.SwitchLocation(locationName);
            locationsDropdownField.value = locationName;
        }

        private void UpdateStaticEntitiesGroups()
        {
            foreach (var group in staticEntitiesGroups)
            {
                // Force reload of the group to update entities
                if (group != null)
                {
                    _ = group.ReloadGroup(new ClickEvent());
                }
            }
        }
        
        public void SpawnSelectedDynamicPreset()
        {
            if (!IsDynamicSpeciesAvailable(addDynamicRowDropdownField.value))
            {
                Debug.LogWarning("[SimulationModeManager] Cannot add dynamic species without matching boid bounds in the current location: " + addDynamicRowDropdownField.value);
                return;
            }

            SpawnDynamicPreset(addDynamicRowDropdownField.value);
        }
        
        public void SpawnDynamicPreset(string name)
        {
            if (GroupPresetsManager.Instance == null)
            {
                Debug.LogError("[MainScene] GroupPresetsManager.Instance is null. Make sure it's properly initialized.");
                return;
            }
            
            Debug.Log($"[MainScene] Attempting to spawn dynamic preset: {name}");
            DynamicEntityPreset selectedPreset = GroupPresetsManager.Instance.GetDynamicPresetByName(name);
            
            if (selectedPreset == null)
            {
                Debug.LogError($"[MainScene] Error: Dynamic preset '{name}' not found in the presets list.");
                return;
            }

            SpawnDynamicPresetWithPreset(selectedPreset, selectedPreset.name, null, "SpawnDynamicPreset");
        }

        /// <summary>
        /// Spawns a dynamic preset into explicitly provided habitats, overriding the preset habitats.
        /// </summary>
        /// <param name="presetName">Dynamic preset name</param>
        /// <param name="groupName">Display name for this session's group</param>
        /// <param name="habitats">Habitats to use to collect boid bounds</param>
        public void SpawnDynamicPresetInHabitats(string presetName, string groupName, string[] habitats)
        {
            if (GroupPresetsManager.Instance == null)
            {
                Debug.LogError("[MainScene] GroupPresetsManager.Instance is null. Make sure it's properly initialized.");
                return;
            }

            if (habitats == null || habitats.Length == 0)
            {
                Debug.LogError("[MainScene] SpawnDynamicPresetInHabitats requires at least one habitat.");
                Debug.Assert(false, "SpawnDynamicPresetInHabitats called with empty habitats.");
                return;
            }

            Debug.Log("[MainScene] Attempting to spawn dynamic preset in habitats: " + presetName + " as '" + groupName + "'");
            DynamicEntityPreset selectedPreset = GroupPresetsManager.Instance.GetDynamicPresetByName(presetName);

            if (selectedPreset == null)
            {
                Debug.LogError("[MainScene] Error: Dynamic preset '" + presetName + "' not found in the presets list.");
                return;
            }

            SpawnDynamicPresetWithPreset(selectedPreset, groupName, habitats, "SpawnDynamicPresetInHabitats");
        }

        /// <summary>
        /// Spawns a dynamic preset with a custom group display name for this session.
        /// </summary>
        /// <param name="presetName">Name of the dynamic preset to spawn</param>
        /// <param name="groupName">Display name for this session's group</param>
        public void SpawnDynamicPreset(string presetName, string groupName)
        {
            if (GroupPresetsManager.Instance == null)
            {
                Debug.LogError("[MainScene] GroupPresetsManager.Instance is null. Make sure it's properly initialized.");
                return;
            }

            Debug.Log("[MainScene] Attempting to spawn dynamic preset: " + presetName + " as '" + groupName + "'");
            DynamicEntityPreset selectedPreset = GroupPresetsManager.Instance.GetDynamicPresetByName(presetName);

            if (selectedPreset == null)
            {
                Debug.LogError("[MainScene] Error: Dynamic preset '" + presetName + "' not found in the presets list.");
                return;
            }

            SpawnDynamicPresetWithPreset(selectedPreset, groupName, null, "SpawnDynamicPreset (custom name)");
        }

        /// <summary>
        /// Spawns a dynamic group from a provided preset object.
        /// Used by the CPU benchmark so boid behavior values stay fixed even when StreamingAssets presets change.
        /// </summary>
        public void SpawnDynamicBenchmarkPreset(DynamicEntityPreset preset, string groupName, string[] habitats)
        {
            Debug.Assert(preset != null, "SpawnDynamicBenchmarkPreset requires a preset.");
            if (preset == null)
            {
                return;
            }

            Debug.Log("[MainScene] Attempting to spawn fixed benchmark dynamic preset: " + preset.name + " as '" + groupName + "'");
            SpawnDynamicPresetWithPreset(preset, groupName, habitats, "SpawnDynamicBenchmarkPreset");
        }

        private async void SpawnDynamicPresetWithPreset(DynamicEntityPreset selectedPreset, string groupName, string[] overrideHabitats, string completionLabel)
        {
            MainScene.SetReadyState(false);
            if (selectedPreset == null)
            {
                Debug.LogError("[MainScene] Dynamic preset is required.");
                MainScene.SetReadyState(true);
                return;
            }

            string[] habitats = selectedPreset.habitats;
            bool hasOverrideHabitats = overrideHabitats != null && overrideHabitats.Length > 0;
            if (hasOverrideHabitats)
            {
                habitats = overrideHabitats;
            }

            if (habitats == null || habitats.Length == 0)
            {
                Debug.LogError("[MainScene] Error: Dynamic preset '" + selectedPreset.name + "' has no habitats defined.");
                MainScene.SetReadyState(true);
                return;
            }

            VisualElement dataRow = DynamicGroupDataRow.CloneTree();
            mainGui.Q<VisualElement>("DataRows").Add(dataRow);

            List<GameObject> filteredBoidBounds = new List<GameObject>();
            foreach (string habitat in habitats)
            {
                if (string.IsNullOrEmpty(habitat))
                {
                    Debug.LogError("[MainScene] Empty habitat found for dynamic preset '" + selectedPreset.name + "'");
                    continue;
                }

                var habitatBounds = mainScene.currentLocationScript.GetBoidBoundsByBiomeName(habitat);
                if (habitatBounds != null && habitatBounds.Count > 0)
                {
                    filteredBoidBounds.AddRange(habitatBounds);
                    Debug.Log("[MainScene] Found " + habitatBounds.Count + " boid bounds for habitat: " + habitat);
                }
                else
                {
                    Debug.LogWarning("[MainScene] No boid bounds found for habitat: " + habitat);
                }
            }

            if (filteredBoidBounds.Count == 0)
            {
                Debug.LogError("[MainScene] No valid boid bounds found for any of the specified habitats");
                mainGui.Q<VisualElement>("DataRows").Remove(dataRow);
                MainScene.SetReadyState(true);
                return;
            }

            // Taken before loading starts, so groups whose loads overlap never share an ID (their schools would clash).
            int dynamicEntityId = nextDynamicEntityGroupId;
            nextDynamicEntityGroupId++;
            DynamicEntitiesGroup dynamicEntitiesGroup = new DynamicEntitiesGroup();
            dynamicEntitiesGroup.Setup(
                name: groupName,
                dynamicEntityId: dynamicEntityId,
                dynamicEntityPreset: selectedPreset,
                dataRow: dataRow,
                viewsCount: views.Count,
                boidBounds: filteredBoidBounds
            );

            if (hasOverrideHabitats)
            {
                dynamicEntitiesGroup.SetOverrideHabitats(overrideHabitats);
            }

            RegisterViewsSetupButton(dataRow, dynamicEntitiesGroup);

            try
            {
                await dynamicEntitiesGroup.LoadAndSpawnGroup();
                dynamicEntitiesGroups.Add(dynamicEntitiesGroup);
                dynamicEntitiesGroup.OnDeleteRequest += HandleGroupDeleteRequest;
            }
            catch (Exception e)
            {
                Debug.LogError("[MainScene] Failed to load and spawn dynamic entities group: " + e.Message);
                mainGui.Q<VisualElement>("DataRows").Remove(dataRow);
                return;
            }
            finally
            {
                MainScene.SetReadyState(true);
                Debug.Log("[MainScene] " + completionLabel + " completed, IsReady set to true");
            }
        }
        
        public async void SpawnSelectedStaticPreset()
        {
            if (!IsStaticSpeciesAvailable(addStaticRowDropdownField.value))
            {
                Debug.LogWarning("[SimulationModeManager] Cannot add static species without suitable seabed or a mesh habitat in the current location: " + addStaticRowDropdownField.value);
                return;
            }

            await SpawnStaticPreset(addStaticRowDropdownField.value, addStaticRowDropdownField.value);
        }

        private void RefreshSpeciesAvailabilityUI()
        {
            availableDynamicSpeciesNames.Clear();
            availableStaticSpeciesNames.Clear();
            unavailableStaticSpeciesReasons.Clear();
            unavailableDynamicSpeciesReasons.Clear();

            if (mainScene != null && mainScene.currentLocationScript != null && GroupPresetsManager.Instance != null)
            {
                HashSet<string> availableBoidHabitats = mainScene.currentLocationScript.GetAvailableBoidHabitatNames();
                foreach (DynamicEntityPreset preset in GroupPresetsManager.Instance.dynamicEntitiesPresetsList)
                {
                    if (HasAnyAvailableHabitat(preset.habitats, availableBoidHabitats))
                    {
                        availableDynamicSpeciesNames.Add(preset.name);
                    }
                    else if (preset.habitats != null && preset.habitats.Length > 0)
                    {
                        unavailableDynamicSpeciesReasons[preset.name] =
                            mainScene.currentLocationScript.GetBoidHabitatUnavailableReason(preset.habitats[0]);
                    }
                }

                HashSet<string> availableMeshHabitats = mainScene.currentLocationScript.GetAvailableMeshHabitatNames();
                // Between unloading one location and preparing the next, no static species is available yet.
                bool locationPrepared = mainScene.StaticEntityLocationCache.TryGetPrepared(
                    mainScene.currentLocationScript, out StaticEntityLocationDataCache.LocationData locationData);
                if (locationPrepared)
                {
                    foreach (StaticEntityPreset preset in GroupPresetsManager.Instance.staticEntitiesPresetsList)
                    {
                        StaticSpeciesAvailability availability = locationData.GetSpeciesAvailability(preset, availableMeshHabitats);
                        if (availability.IsAvailable)
                        {
                            availableStaticSpeciesNames.Add(preset.name);
                        }
                        else
                        {
                            unavailableStaticSpeciesReasons[preset.name] = availability.Reason;
                        }
                    }
                }
            }

            Debug.Log(
                "[SimulationModeManager] Species availability refreshed. Dynamic: "
                + availableDynamicSpeciesNames.Count
                + "/"
                + GroupPresetsManager.Instance.dynamicEntitiesPresetsList.Count
                + ", Static: "
                + availableStaticSpeciesNames.Count
                + "/"
                + GroupPresetsManager.Instance.staticEntitiesPresetsList.Count);

            if (addDynamicRowDropdownField != null)
            {
                addDynamicRowDropdownField.SetValueWithoutNotify(addDynamicRowDropdownField.value);
                addDynamicRowDropdownField.MarkDirtyRepaint();
            }
            if (addStaticRowDropdownField != null)
            {
                addStaticRowDropdownField.SetValueWithoutNotify(addStaticRowDropdownField.value);
                addStaticRowDropdownField.MarkDirtyRepaint();
            }

            RefreshSpeciesAddButtonStates();
        }

        private void OnMeshHabitatAvailabilityChanged()
        {
            RefreshSpeciesAvailabilityUI();
        }

        private void RefreshSpeciesAddButtonStates()
        {
            if (addDynamicRowButton != null && addDynamicRowDropdownField != null)
            {
                addDynamicRowButton.SetEnabled(IsDynamicSpeciesAvailable(addDynamicRowDropdownField.value));
            }
            if (addStaticRowButton != null && addStaticRowDropdownField != null)
            {
                addStaticRowButton.SetEnabled(IsStaticSpeciesAvailable(addStaticRowDropdownField.value));
            }
        }

        private string FormatDynamicSpeciesChoice(string speciesName)
        {
            if (IsDynamicSpeciesAvailable(speciesName))
            {
                return speciesName;
            }

            string reason = "no matching habitat";
            if (!string.IsNullOrEmpty(speciesName) && unavailableDynamicSpeciesReasons.TryGetValue(speciesName, out string locationReason))
            {
                reason = locationReason;
            }
            return "<color=#777777>" + speciesName + " (" + reason + ")</color>";
        }

        private string FormatStaticSpeciesChoice(string speciesName)
        {
            if (IsStaticSpeciesAvailable(speciesName))
            {
                return speciesName;
            }

            string reason = "no habitat here";
            if (!string.IsNullOrEmpty(speciesName) && unavailableStaticSpeciesReasons.TryGetValue(speciesName, out string locationReason))
            {
                reason = locationReason;
            }
            return "<color=#777777>" + speciesName + " (" + reason + ")</color>";
        }

        private bool IsDynamicSpeciesAvailable(string speciesName)
        {
            return !string.IsNullOrEmpty(speciesName) && availableDynamicSpeciesNames.Contains(speciesName);
        }

        private bool IsStaticSpeciesAvailable(string speciesName)
        {
            return !string.IsNullOrEmpty(speciesName) && availableStaticSpeciesNames.Contains(speciesName);
        }

        private static bool HasAnyAvailableHabitat(string[] habitatNames, HashSet<string> availableHabitatNames)
        {
            if (habitatNames == null || availableHabitatNames == null)
            {
                return false;
            }

            foreach (string habitatName in habitatNames)
            {
                string resolvedHabitatName = habitatName;
                if (string.IsNullOrEmpty(resolvedHabitatName))
                {
                    resolvedHabitatName = "Default";
                }

                if (availableHabitatNames.Contains(resolvedHabitatName))
                {
                    return true;
                }
            }

            return false;
        }

        public Task SpawnStaticPreset(string presetName, string groupName)
        {
            return SpawnStaticGroup(presetName, groupName, null);
        }

        /// <summary>
        /// Spawns a static preset and writes the provided habitats to the group's ECS buffer instead of the preset habitats.
        /// </summary>
        /// <param name="presetName">Static preset name</param>
        /// <param name="groupName">Display name for the group</param>
        /// <param name="habitats">Habitats to use when creating the group's ECS habitat buffer</param>
        public Task SpawnStaticPresetInHabitats(string presetName, string groupName, string[] habitats)
        {
            bool hasHabitats = habitats != null && habitats.Length > 0;
            Debug.Assert(hasHabitats, "[SimulationModeManager] SpawnStaticPresetInHabitats requires at least one habitat.");
            if (!hasHabitats)
            {
                return Task.CompletedTask;
            }

            return SpawnStaticGroup(presetName, groupName, habitats);
        }

        /// <summary>
        /// Shared static spawn path. An unknown preset is logged and skipped before MainScene.IsReady
        /// is cleared; once cleared, IsReady is always restored, whether loading succeeds or throws.
        /// </summary>
        private async Task SpawnStaticGroup(string presetName, string groupName, string[] overrideHabitats)
        {
            Debug.Assert(GroupPresetsManager.Instance != null, "[SimulationModeManager] GroupPresetsManager must be initialized before spawning static presets.");

            StaticEntityPreset selectedPreset = GroupPresetsManager.Instance.GetStaticPresetByName(presetName);
            if (selectedPreset == null)
            {
                Debug.LogError("[SimulationModeManager] Static preset '" + presetName + "' not found in the presets list.");
                return;
            }

            Debug.Log("[SimulationModeManager] Spawning static preset '" + presetName + "' as '" + groupName + "'");
            MainScene.SetReadyState(false);
            VisualElement dataRow = null;
            try
            {
                dataRow = StaticGroupDataRow.CloneTree();
                VisualElement staticDataRows = mainGui.Q<VisualElement>("StaticDataRows");
                Debug.Assert(staticDataRows != null, "[SimulationModeManager] StaticDataRows is required.");
                staticDataRows.Add(dataRow);

                StaticEntitiesGroup staticEntitiesGroup = new StaticEntitiesGroup();
                staticEntitiesGroup.Setup(
                    name: groupName,
                    dataRow: dataRow,
                    viewsCount: views.Count,
                    staticEntitiesGroupId: nextStaticEntityGroupId,
                    staticEntityPreset: selectedPreset
                );
                if (overrideHabitats != null)
                {
                    staticEntitiesGroup.SetOverrideHabitats(overrideHabitats);
                }
                RegisterViewsSetupButton(dataRow, staticEntitiesGroup);

                await staticEntitiesGroup.LoadAndSpawnGroup();
                staticEntitiesGroups.Add(staticEntitiesGroup);
                staticEntitiesGroup.OnDeleteRequest += HandleStaticGroupDeleteRequest;
                nextStaticEntityGroupId++;
            }
            catch (Exception e)
            {
                Debug.LogError("[SimulationModeManager] Failed to load and spawn static entities group '" + groupName + "': " + e);
                if (dataRow != null)
                {
                    dataRow.RemoveFromHierarchy();
                }
            }
            finally
            {
                MainScene.SetReadyState(true);
            }
        }

        private void HandleGroupDeleteRequest(DynamicEntitiesGroup dynamicEntitiesGroup)
        {
            if (ReferenceEquals(activeViewsSetupTarget, dynamicEntitiesGroup))
            {
                CloseViewsSetupPopup();
            }

            dynamicEntitiesGroups.Remove(dynamicEntitiesGroup);
        }

        private void HandleStaticGroupDeleteRequest(StaticEntitiesGroup staticEntitiesGroup)
        {
            if (ReferenceEquals(activeViewsSetupTarget, staticEntitiesGroup))
            {
                CloseViewsSetupPopup();
            }

            staticEntitiesGroups.Remove(staticEntitiesGroup);
        }

        /// <summary>
        /// Number of species groups currently in the scene, dynamic and static.
        /// </summary>
        public int EntityGroupCount => dynamicEntitiesGroups.Count + staticEntitiesGroups.Count;

        /// <summary>
        /// Message for the confirmation shown before an action removes every species group.
        /// </summary>
        public string DescribeGroupRemoval(string action)
        {
            Debug.Assert(EntityGroupCount > 0, "[SimulationModeManager] Group removal needs at least one group to describe.");
            string groupWord = "groups";
            if (EntityGroupCount == 1)
            {
                groupWord = "group";
            }
            return action + " removes the " + EntityGroupCount + " species " + groupWord + " in the current scene. This cannot be undone.";
        }

        /// <summary>
        /// Removes every entity group. Used when entering the Procedural Location, whose starter shell
        /// contains no habitats, and when entering the Asset Browser. Callers driven by the UI confirm first.
        /// </summary>
        public void ClearAllEntityGroups()
        {
            DynamicEntitiesGroup[] dynamicGroups = dynamicEntitiesGroups.ToArray();
            foreach (DynamicEntitiesGroup group in dynamicGroups)
            {
                if (group != null)
                {
                    group.DeleteGroup();
                }
            }
            dynamicEntitiesGroups.Clear();

            StaticEntitiesGroup[] staticGroups = staticEntitiesGroups.ToArray();
            foreach (StaticEntitiesGroup group in staticGroups)
            {
                if (group != null)
                {
                    group.DeleteGroup();
                }
            }
            staticEntitiesGroups.Clear();
        }

        public void ResetCameraForLocation()
        {
            Debug.Assert(cameraRig != null, "[SimulationModeManager] A camera rig is required to reset the location camera.");
            SimulationModeCameraRig controller = cameraRig.GetComponent<SimulationModeCameraRig>();
            Debug.Assert(controller != null, "[SimulationModeManager] The camera rig requires SimulationModeCameraRig.");
            controller.ResetPositionAndRotation();
        }

        public void ResetCameraForLocation(Vector3 position)
        {
            Debug.Assert(cameraRig != null, "[SimulationModeManager] A camera rig is required to reset the location camera.");
            SimulationModeCameraRig controller = cameraRig.GetComponent<SimulationModeCameraRig>();
            Debug.Assert(controller != null, "[SimulationModeManager] The camera rig requires SimulationModeCameraRig.");
            controller.ResetPositionAndRotation(position);
        }

        public void SetLocationDisplayValue(string displayValue)
        {
            Debug.Assert(locationsDropdownField != null, "[SimulationModeManager] The location dropdown is required.");
            locationsDropdownField.UnregisterCallback(locationChangeCallback);
            locationsDropdownField.SetValueWithoutNotify(displayValue);
            locationsDropdownField.RegisterCallback(locationChangeCallback);
        }

        /// <summary>
        /// Enables or disables all turbidity sliders with visual feedback
        /// </summary>
        /// <param name="enabled">True to enable sliders, false to disable them</param>
        private void SetTurbiditySliderInteractivity(bool enabled)
        {
            if (mainScene == null || mainScene.currentLocationScript == null)
            {
                return;
            }

            foreach (var slider in mainScene.currentLocationScript.turbiditySliders)
            {
                if (slider != null)
                {
                    slider.SetEnabled(enabled);

                    // Visual feedback for disabled state
                    slider.style.opacity = enabled ? 1.0f : 0.3f;
                }
            }
        }

        /// <summary>Shows the loaded location's water current strength without changing it again.</summary>
        public void ShowWaterCurrentStrength(float strength)
        {
            Debug.Assert(waterCurrentStrengthSlider != null, "[SimulationModeManager] Setup must run before showing water current strength.");
            waterCurrentStrengthSlider.SetValueWithoutNotify(strength);
        }

        private void OnWaterCurrentStrengthSliderValueChanged(ChangeEvent<float> evt)
        {
            Debug.Assert(mainScene.currentLocationScript != null, "[SimulationModeManager] Water current strength needs a loaded location.");
            float strength = Mathf.Clamp(evt.newValue, LocationScript.MinWaterCurrentStrength, LocationScript.MaxWaterCurrentStrength);
            mainScene.currentLocationScript.SetWaterCurrentStrength(strength);
        }

        public void OnTurbiditySliderValueChanged(ChangeEvent<float> evt)
        {
            var slider = evt.target as Slider;

            // Reject slider changes when swim mode is active
            if (cameraRig != null)
            {
                var cameraRigController = cameraRig.GetComponent<SimulationModeCameraRig>();
                if (cameraRigController != null && cameraRigController.isActive)
                {
                    // Revert the slider to its previous value without triggering callback
                    slider.SetValueWithoutNotify(evt.previousValue);
                    return;
                }
            }

            int viewIndex = int.Parse(slider.name.Substring(slider.name.Length - 1));
            float turbidityStrength = Mathf.Clamp(evt.newValue, -1f, 1f);
            turbidityPerView[viewIndex] = turbidityStrength;
            mainScene.currentLocationScript.SetTurbidityForView(viewIndex, turbidityStrength);
        }
        
        public void SetViewCountAndUpdateGUIState(int viewCount)
        {
            bool isValidViewCount = viewCount >= MainScene.MinViews && viewCount <= MainScene.MaxViews;
            Debug.Assert(isValidViewCount, "[SimulationModeManager] View count must be " + MainScene.MinViews + "-" + MainScene.MaxViews + ", got " + viewCount + ".");
            if (!isValidViewCount)
            {
                return;
            }

            MainScene.SetReadyState(false);
            try
            {
                // Dark gray color
                StyleColor defaultColor = new StyleColor(new Color(0.3f, 0.3f, 0.3f));

                // Selected cyan color
                StyleColor selectedColor = new StyleColor(new Color(0.0f, 0.8f, 1.0f));

                // Reset the background color of the view count buttons to default
                mainGui.Q<Button>("SetViews1").style.backgroundColor = defaultColor;
                mainGui.Q<Button>("SetViews2").style.backgroundColor = defaultColor;
                mainGui.Q<Button>("SetViews3").style.backgroundColor = defaultColor;
                mainGui.Q<Button>("SetViews4").style.backgroundColor = defaultColor;

                // Change the background color of the correct view count button to blue to indicate the current view count
                if (viewCount == 1)
                {
                    mainGui.Q<Button>("SetViews1").style.backgroundColor = selectedColor;
                }
                else if (viewCount == 2)
                {
                    mainGui.Q<Button>("SetViews2").style.backgroundColor = selectedColor;
                }
                else if (viewCount == 3)
                {
                    mainGui.Q<Button>("SetViews3").style.backgroundColor = selectedColor;
                }
                else if (viewCount == 4)
                {
                    mainGui.Q<Button>("SetViews4").style.backgroundColor = selectedColor;
                }

                // If the view count is less than the current view count
                if (viewCount < views.Count)
                {
                    // Remove views until the view count is equal to the desired view count
                    while (views.Count > viewCount)
                    {
                        RemoveView();
                    }
                }
                // If the view count is greater than the current view count
                else if (viewCount > views.Count)
                {
                    // Add views until the view count is equal to the desired view count
                    while (views.Count < viewCount)
                    {
                        AddView();
                    }
                }
            }
            finally
            {
                MainScene.SetReadyState(true);
            }
        }

        private void AddView()
        {
            MainScene.SetReadyState(false);
            try
            {
                // Debug
                Debug.Log("[MainScene] AddView");

                // Instantiate a View object and add it to the views list
                View view = new View();
                views.Add(view);

                // Get index of viewPrefab in views list
                int index = views.IndexOf(view);
                
                // Inform each group about viewcount change
                foreach (DynamicEntitiesGroup group in dynamicEntitiesGroups)
                {
                    group.UpdateViewsCount(views.Count);
                }
                
                foreach (StaticEntitiesGroup group in staticEntitiesGroups)
                {
                    group.UpdateViewsCount(views.Count);
                }
                
                // If it's not null, inform the location script about the view count change
                if (mainScene.currentLocationScript != null)
                {
                    mainScene.currentLocationScript.UpdateViewsCount(views.Count);
                }

                RefreshViewsSetupPopup();
                UpdateViewsLabel();
            }
            finally
            {
                MainScene.SetReadyState(true);
            }
        }

        private void RemoveView()
        {
            MainScene.SetReadyState(false);
            try
            {
                // Debug
                Debug.Log("[MainScene] RemoveView");

                // If min views reached, return
                if (views.Count <= 1)
                {
                    return;
                }

                // Erase the last view from views list
                views.RemoveAt(views.Count - 1);

                // Inform each group about viewcount change
                foreach (DynamicEntitiesGroup group in dynamicEntitiesGroups)
                {
                    group.UpdateViewsCount(views.Count);
                }
                
                foreach (StaticEntitiesGroup group in staticEntitiesGroups)
                {
                    group.UpdateViewsCount(views.Count);
                }
                
                // If it's not null, inform the location script about the view count change
                if (mainScene.currentLocationScript != null)
                {
                    mainScene.currentLocationScript.UpdateViewsCount(views.Count);
                }

                RefreshViewsSetupPopup();
                UpdateViewsLabel();
            }
            finally
            {
                MainScene.SetReadyState(true);
            }
        }

        void UpdateViewsLabel()
        {
            // Debug
            Debug.Log("[MainScene] Views: " + views.Count);
        }

        public void ActivateSwimMode()
        {
            cameraRig.GetComponent<SimulationModeCameraRig>().Activate();
            SetTurbiditySliderInteractivity(false); // Disable sliders when entering swim mode
            UpdateHudVisibility();
        }

        public void DectivateSwimMode()
        {
            cameraRig.GetComponent<SimulationModeCameraRig>().Deactivate();
            SetTurbiditySliderInteractivity(true); // Re-enable sliders when exiting swim mode
            UpdateHudVisibility();
        }
        
        public void ActivateAutomaticCameraMode()
        {
            if (mainScene.currentLocationScript == null || mainScene.currentLocationScript.dollyCart == null)
            {
                Debug.LogError("[SimulationModeManager] The current location has no automatic camera path.");
                return;
            }

            isAutomaticCameraModeActive = true;
            mainScene.mainCamera.transform.parent = mainScene.currentLocationScript.dollyCart.transform;
            mainScene.mainCamera.transform.localPosition = Vector3.zero;
            mainScene.mainCamera.transform.localRotation = Quaternion.identity;
            UpdateHudVisibility();
            UnityEngine.Cursor.visible = false;
            UnityEngine.Cursor.lockState = CursorLockMode.Locked;
        }
        
        public void DectivateAutomaticCameraMode()
        {
            isAutomaticCameraModeActive = false;
            mainScene.mainCamera.transform.parent = cameraRig.transform;
            mainScene.mainCamera.transform.localPosition = Vector3.zero;
            mainScene.mainCamera.transform.localRotation = Quaternion.identity;
            UpdateHudVisibility();
            UnityEngine.Cursor.visible = true;
            UnityEngine.Cursor.lockState = CursorLockMode.None;
        }

        /// <summary>
        /// Switches location the same way the location dropdown does: the procedural display name
        /// enters the procedural starter location, any other name must be a loadable authored location
        /// (callers such as SimulationAPI validate it first).
        /// </summary>
        public void LoadLocationAndUpdateGUIState(string locationName)
        {
            if (locationName == MainScene.ProceduralDisplayName)
            {
                mainScene.SwitchProceduralLocation();
                return;
            }

            string locationError;
            bool canLoad = mainScene.CanLoadAuthoredLocation(locationName, out locationError);
            Debug.Assert(canLoad, "[SimulationModeManager] LoadLocationAndUpdateGUIState needs a validated location: " + locationError);
            if (!canLoad)
            {
                return;
            }

            if (cameraRig != null)
            {
                var cameraRigController = cameraRig.GetComponent<SimulationModeCameraRig>();
                if (cameraRigController != null)
                {
                    cameraRigController.ResetPositionAndRotation();
                }
            }
            // Temporarily unregister the callback using the stored reference
            locationsDropdownField.UnregisterCallback(locationChangeCallback);
            
            // Update the dropdown value
            locationsDropdownField.value = locationName;
            
            // Re-register the callback using the stored reference
            locationsDropdownField.RegisterCallback(locationChangeCallback);
            
            mainScene.SwitchLocation(locationName);
        }

        public override bool OnEscapePressed()
        {
            if (confirmationDialog.TryCancel())
            {
                return true;
            }

            if (sceneSetupFileDialogs.Close())
            {
                return true;
            }

            if (terrainInspectionMode.IsActive)
            {
                ExitTerrainInspectionMode();
                return true;
            }

            if (cameraRig != null && cameraRig.GetComponent<SimulationModeCameraRig>().isActive)
            {
                DectivateSwimMode();
                return true;
            }

            if (isAutomaticCameraModeActive)
            {
                DectivateAutomaticCameraMode();
                return true;
            }
            return false;
        }
        
        public override void SetHudless(bool hudless)
        {
            if (hudless)
            {
                sceneSetupFileDialogs.Close();
            }

            isHudless = hudless;
            UpdateHudVisibility();
        }

        private void UpdateHudVisibility()
        {
            bool hideHud = false;
            
            if (isHudless)
            {
                hideHud = true;
            }

            if (cameraRig != null)
            {
                var rig = cameraRig.GetComponent<SimulationModeCameraRig>();
                if (rig != null)
                {
                    if (rig.isActive)
                    {
                        hideHud = true;
                    }
                }
            }

            if (isAutomaticCameraModeActive)
            {
                hideHud = true;
            }

            if (mainGui != null)
            {
                if (hideHud)
                {
                    mainGui.style.opacity = 0;
                }
                else
                {
                    mainGui.style.opacity = 1;
                }
            }
        }

        private void OnDestroy()
        {
            ExitTerrainInspectionMode();
            Time.timeScale = 1.0f;
            MeshHabitatSetupSystem.AvailabilityChanged -= OnMeshHabitatAvailabilityChanged;
        }

        public StaticEntitiesGroupComponent GetStaticEntitiesGroupComponent(string groupName)
        {
            var group = staticEntitiesGroups.Find(g => g.name == groupName);
            if (group != null && group.staticEntitiesGroupStructs.Count > 0)
            {
                var entity = group.staticEntitiesGroupStructs[0].StaticEntitiesGroupEntity;
                if (entityManager.Exists(entity) && entityManager.HasComponent<StaticEntitiesGroupComponent>(entity))
                {
                    return entityManager.GetComponentData<StaticEntitiesGroupComponent>(entity);
                }
            }
            // Return a default or throw an exception if not found
            Debug.LogWarning($"[SimulationModeManager] Static entity group component for '{groupName}' not found.");
            return default;
        }
    }
} 
