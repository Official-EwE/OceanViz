using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEngine.UIElements;

namespace OceanViz3
{
    /// <summary>
    /// Owns the grouped Terrain Preview settings, WGS84 fields/map picking and place presets, runtime tooltips,
    /// the Rock Type choice (Auto follows the mapped seabed geology and says which rock it uses and why),
    /// the Water Current (Real-World Current from Copernicus Marine for public data, or the speed/direction sliders,
    /// with a note on where the generated current came from and its Water Current strength),
    /// validation feedback, and progress display.
    /// The scene controller receives complete requests and coordinates location replacement.
    /// </summary>
    public sealed class ProceduralGenerationPanel
    {
        private const string PublicSourceLabel = "Public seabed data (EMODnet LAT)";
        private const string SyntheticSourceLabel = "Synthetic";
        private const string CustomPlaceLabel = "Custom coordinates";
        private readonly List<TurbidityPalette> palettes = new List<TurbidityPalette>();
        // Loose Rock Density is remembered per terrain source: real seabed data starts without decorative rocks.
        private float syntheticRockDensity = ProceduralLocationRequest.DefaultLooseRockDensity;
        private const float DefaultPublicRockDensity = 0.0f;
        private float publicRockDensity = DefaultPublicRockDensity;
        private readonly DropdownField paletteDropdown;
        private readonly Slider turbidityStrengthSlider;
        private readonly DropdownField terrainSourceDropdown;
        private readonly DropdownField sourcePlaceDropdown;
        private readonly DoubleField sourceLatitudeField;
        private readonly DoubleField sourceLongitudeField;
        private readonly Button pickCoordinatesButton;
        private readonly CoordinatePickerPopup coordinatePicker;
        private readonly Label sourceInfoLabel;
        private const string AutomaticRockLabel = "Auto (seabed geology)";
        private const string WarningNoteClass = "procedural-note--warning";
        private readonly DropdownField rockTypeDropdown;
        private readonly Label rockInfoLabel;
        private readonly VisualElement patchSettings;
        private readonly VisualElement baseShapeSettings;
        private readonly RuntimeTooltip runtimeTooltip;
        private readonly Toggle formationEnabledToggle;
        private readonly Slider formationWidthSlider;
        private readonly Slider formationVarianceSlider;
        private readonly Slider formationMaterialSlider;
        private readonly DropdownField terrainShapeDropdown;
        private readonly Slider depthSlider;
        private readonly Slider slopeSteepnessSlider;
        private readonly SliderInt slopeDirectionSlider;
        private readonly Slider erosionStrengthSlider;
        private readonly Slider gullyStrengthSlider;
        private readonly Slider reliefSlider;
        private readonly Slider hydraulicStrengthSlider;
        private readonly Toggle runoffEnabledToggle;
        private readonly DropdownField hydraulicQualityDropdown;
        private readonly Slider rockDensitySlider;
        private readonly Toggle realWorldCurrentToggle;
        private readonly Slider currentSpeedSlider;
        private readonly SliderInt currentDirectionSlider;
        private readonly Label currentInfoLabel;
        // What the last successful generation said about its current, shown until the coordinates or current settings change.
        private string generatedCurrentText;
        private bool generatedCurrentWarning;
        private double generatedCurrentLatitude = double.NaN;
        private double generatedCurrentLongitude = double.NaN;
        private readonly Toggle marineEnabledToggle;
        private readonly Slider marineVariationSlider;
        private readonly Slider sedimentGrainSlider;
        private readonly Slider sedimentSandSlider;
        private readonly Slider sedimentCoarseSlider;
        private readonly Slider sedimentMudSlider;
        private readonly Slider marineDurationSlider;
        private readonly Label errorLabel;
        private readonly Label heightmapStatusLabel;
        private readonly Button generateButton;
        private readonly Button resetButton;
        private readonly Button saveHeightmapButton;
        private readonly VisualElement progressContainer;
        private readonly Label progressText;
        private readonly ProgressBar progressBar;

        public event Action<ProceduralLocationRequest> GenerateRequested;
        public event Action SaveHeightmapRequested;

        public ProceduralGenerationPanel(VisualElement mainGui, MonoBehaviour coroutineOwner)
        {
            Debug.Assert(mainGui != null, "Procedural generation requires the Simulation UI.");
            paletteDropdown = Require<DropdownField>(mainGui, "ProceduralTurbidityPalette");
            turbidityStrengthSlider = Require<Slider>(mainGui, "ProceduralTurbidityStrength");
            terrainSourceDropdown = Require<DropdownField>(mainGui, "ProceduralTerrainSource");
            sourcePlaceDropdown = Require<DropdownField>(mainGui, "ProceduralSourcePlace");
            sourceLatitudeField = Require<DoubleField>(mainGui, "ProceduralSourceLatitude");
            sourceLongitudeField = Require<DoubleField>(mainGui, "ProceduralSourceLongitude");
            pickCoordinatesButton = Require<Button>(mainGui, "ProceduralPickCoordinates");
            coordinatePicker = new CoordinatePickerPopup(mainGui, pickCoordinatesButton, coroutineOwner, (latitude, longitude) =>
            {
                sourceLatitudeField.SetValueWithoutNotify(latitude);
                sourceLongitudeField.SetValueWithoutNotify(longitude);
                OnCoordinatesChanged();
            });
            pickCoordinatesButton.clicked += () =>
            {
                runtimeTooltip.Hide();
                coordinatePicker.Open(sourceLatitudeField.value, sourceLongitudeField.value);
            };
            sourceInfoLabel = Require<Label>(mainGui, "ProceduralSourceInfo");
            rockTypeDropdown = Require<DropdownField>(mainGui, "ProceduralRockType");
            rockInfoLabel = Require<Label>(mainGui, "ProceduralRockInfo");
            rockTypeDropdown.choices = new List<string> { AutomaticRockLabel };
            foreach (SeabedRockType rockType in Enum.GetValues(typeof(SeabedRockType)))
                rockTypeDropdown.choices.Add(SeabedGeologyLookup.DisplayName(rockType));
            rockTypeDropdown.SetValueWithoutNotify(AutomaticRockLabel);
            rockTypeDropdown.RegisterValueChangedCallback(_ => UpdateRockInfo());
            patchSettings = Require<VisualElement>(mainGui, "ProceduralPatchSettings");
            baseShapeSettings = Require<VisualElement>(mainGui, "ProceduralBaseShapeSettings");
            formationEnabledToggle = Require<Toggle>(mainGui, "ProceduralFormationEnabled");
            formationWidthSlider = Require<Slider>(mainGui, "ProceduralFormationWidth");
            formationVarianceSlider = Require<Slider>(mainGui, "ProceduralFormationVariance");
            formationMaterialSlider = Require<Slider>(mainGui, "ProceduralFormationMaterialStrength");
            terrainShapeDropdown = Require<DropdownField>(mainGui, "ProceduralTerrainShape");
            depthSlider = Require<Slider>(mainGui, "ProceduralDepth");
            slopeSteepnessSlider = Require<Slider>(mainGui, "ProceduralSlopeSteepness");
            slopeDirectionSlider = Require<SliderInt>(mainGui, "ProceduralSlopeDirection");
            erosionStrengthSlider = Require<Slider>(mainGui, "ProceduralTerrainErosionStrength");
            gullyStrengthSlider = Require<Slider>(mainGui, "ProceduralTerrainGullyStrength");
            reliefSlider = Require<Slider>(mainGui, "ProceduralTerrainRelief");
            hydraulicStrengthSlider = Require<Slider>(mainGui, "ProceduralHydraulicErosionStrength");
            runoffEnabledToggle = Require<Toggle>(mainGui, "ProceduralRunoffEnabled");
            hydraulicQualityDropdown = Require<DropdownField>(mainGui, "ProceduralHydraulicErosionQuality");
            rockDensitySlider = Require<Slider>(mainGui, "ProceduralLooseRockDensity");
            marineEnabledToggle = Require<Toggle>(mainGui, "ProceduralMarineEnabled");
            realWorldCurrentToggle = Require<Toggle>(mainGui, "ProceduralRealWorldCurrent");
            currentSpeedSlider = Require<Slider>(mainGui, "ProceduralCurrentSpeed");
            currentDirectionSlider = Require<SliderInt>(mainGui, "ProceduralCurrentDirection");
            currentInfoLabel = Require<Label>(mainGui, "ProceduralCurrentInfo");
            marineVariationSlider = Require<Slider>(mainGui, "ProceduralMarineCurrentVariation");
            sedimentGrainSlider = Require<Slider>(mainGui, "ProceduralSedimentSandGrainSize");
            sedimentSandSlider = Require<Slider>(mainGui, "ProceduralSedimentSandDepth");
            sedimentCoarseSlider = Require<Slider>(mainGui, "ProceduralSedimentCoarseDepth");
            sedimentMudSlider = Require<Slider>(mainGui, "ProceduralSedimentMudDepth");
            marineDurationSlider = Require<Slider>(mainGui, "ProceduralMarineDuration");
            errorLabel = Require<Label>(mainGui, "ProceduralLocationError");
            heightmapStatusLabel = Require<Label>(mainGui, "ProceduralHeightmapStatus");
            generateButton = Require<Button>(mainGui, "GenerateProceduralLocationButton");
            resetButton = Require<Button>(mainGui, "ResetProceduralSettingsButton");
            saveHeightmapButton = Require<Button>(mainGui, "SaveProceduralHeightmapButton");
            progressContainer = Require<VisualElement>(mainGui, "ProceduralGenerationProgress");
            progressText = Require<Label>(mainGui, "ProceduralLoadingText");
            progressBar = Require<ProgressBar>(mainGui, "ProceduralLoadingProgress");

            palettes.AddRange(Resources.LoadAll<TurbidityPalette>("TurbidityPalettes"));
            palettes.Sort((left, right) => string.Compare(left.displayName, right.displayName, StringComparison.Ordinal));
            Debug.Assert(palettes.Count > 0, "At least one procedural turbidity palette is required.");
            foreach (TurbidityPalette palette in palettes)
            {
                Debug.Assert(!string.IsNullOrWhiteSpace(palette.identifier), "Every turbidity palette requires an identifier.");
                Debug.Assert(!string.IsNullOrWhiteSpace(palette.displayName), "Every turbidity palette requires a display name.");
                paletteDropdown.choices.Add(palette.displayName);
            }

            terrainShapeDropdown.choices = new List<string> { "Shore", "Slope", "Flat", "Canyon" };
            terrainSourceDropdown.choices = new List<string> { SyntheticSourceLabel, PublicSourceLabel };
            sourcePlaceDropdown.choices = PublicTerrainPlaces.Presets.Select(place => place.displayName).ToList();
            sourcePlaceDropdown.choices.Add(CustomPlaceLabel);
            hydraulicQualityDropdown.choices = new List<string> { "Fast", "Balanced", "High" };
            sourceLatitudeField.formatString = "F6";
            sourceLongitudeField.formatString = "F6";
            sourceLatitudeField.isDelayed = true;
            sourceLongitudeField.isDelayed = true;

            terrainShapeDropdown.RegisterValueChangedCallback(change => SetShapeSettingsVisible(change.newValue));
            terrainSourceDropdown.RegisterValueChangedCallback(change => OnTerrainSourceChanged(change.previousValue));
            sourcePlaceDropdown.RegisterValueChangedCallback(change => SelectPlace(change.newValue));
            sourceLatitudeField.RegisterValueChangedCallback(_ => OnCoordinatesChanged());
            sourceLongitudeField.RegisterValueChangedCallback(_ => OnCoordinatesChanged());
            formationEnabledToggle.RegisterValueChangedCallback(change => SetFormationSettingsEnabled(change.newValue));
            runoffEnabledToggle.RegisterValueChangedCallback(change => SetRunoffSettingsEnabled(change.newValue));
            marineEnabledToggle.RegisterValueChangedCallback(change => SetMarineSettingsEnabled(change.newValue));
            realWorldCurrentToggle.RegisterValueChangedCallback(_ => SetCurrentSettings());
            currentSpeedSlider.RegisterValueChangedCallback(_ => UpdateCurrentInfo());
            generateButton.clicked += RequestGeneration;
            resetButton.clicked += ResetToDefaults;
            saveHeightmapButton.clicked += RequestHeightmapSave;
            ResetToDefaults();
            saveHeightmapButton.SetEnabled(false);
            progressContainer.style.display = DisplayStyle.None;
            runtimeTooltip = new RuntimeTooltip(mainGui);
            VisualElement sidebar = Require<VisualElement>(mainGui, "TerrainPreviewSidebar");
            sidebar.RegisterCallback<GeometryChangedEvent>(_ =>
            {
                runtimeTooltip.Hide();
                if (sidebar.resolvedStyle.display == DisplayStyle.None) coordinatePicker.TryCancel();
            });
        }

        /// <summary>
        /// Sets every generation setting to its default (Reset to Defaults, and the initial panel state).
        /// Only the sidebar changes; the displayed terrain stays until the next Generate.
        /// </summary>
        public void ResetToDefaults()
        {
            errorLabel.style.display = DisplayStyle.None;
            TurbidityPalette mediterranean = FindPalette("mediterranean");
            Debug.Assert(mediterranean != null, "The Mediterranean turbidity palette is required.");
            paletteDropdown.SetValueWithoutNotify(mediterranean.displayName);
            turbidityStrengthSlider.SetValueWithoutNotify(ProceduralLocationRequest.DefaultTurbidityStrength);
            terrainShapeDropdown.SetValueWithoutNotify("Slope");
            terrainSourceDropdown.SetValueWithoutNotify(PublicSourceLabel);
            sourcePlaceDropdown.SetValueWithoutNotify(PublicTerrainPlaces.Get(PublicTerrainPlaces.DefaultIdentifier).displayName);
            sourceLatitudeField.SetValueWithoutNotify(PublicTerrainPlaces.DefaultLatitude);
            sourceLongitudeField.SetValueWithoutNotify(PublicTerrainPlaces.DefaultLongitude);
            rockTypeDropdown.SetValueWithoutNotify(AutomaticRockLabel);
            syntheticRockDensity = ProceduralLocationRequest.DefaultLooseRockDensity;
            publicRockDensity = DefaultPublicRockDensity;
            formationEnabledToggle.SetValueWithoutNotify(true);
            formationWidthSlider.SetValueWithoutNotify(ProceduralLocationRequest.DefaultFormationFeatureSizeMetres);
            formationVarianceSlider.SetValueWithoutNotify(ProceduralLocationRequest.DefaultFormationVariance);
            formationMaterialSlider.SetValueWithoutNotify(ProceduralLocationRequest.DefaultFormationMaterialStrength);
            depthSlider.SetValueWithoutNotify(ProceduralLocationRequest.DefaultDepth);
            slopeSteepnessSlider.SetValueWithoutNotify(ProceduralLocationRequest.DefaultSlopeSteepness);
            slopeDirectionSlider.SetValueWithoutNotify(0);
            erosionStrengthSlider.SetValueWithoutNotify(ProceduralLocationRequest.DefaultTerrainErosionStrength);
            gullyStrengthSlider.SetValueWithoutNotify(ProceduralLocationRequest.DefaultTerrainGullyStrength);
            reliefSlider.SetValueWithoutNotify(ProceduralLocationRequest.DefaultTerrainRelief);
            hydraulicStrengthSlider.SetValueWithoutNotify(ProceduralLocationRequest.DefaultHydraulicErosionStrength);
            runoffEnabledToggle.SetValueWithoutNotify(true);
            hydraulicQualityDropdown.SetValueWithoutNotify(HydraulicErosionQuality.Balanced.ToString());
            ProceduralLocationRequest marineDefaults = new ProceduralLocationRequest();
            marineEnabledToggle.SetValueWithoutNotify(marineDefaults.marineErosionEnabled);
            realWorldCurrentToggle.SetValueWithoutNotify(true);
            currentSpeedSlider.SetValueWithoutNotify(marineDefaults.currentSpeed);
            currentDirectionSlider.SetValueWithoutNotify(marineDefaults.currentDirectionDegrees);
            marineVariationSlider.SetValueWithoutNotify(marineDefaults.marineCurrentVariationDegrees);
            sedimentGrainSlider.SetValueWithoutNotify(marineDefaults.sedimentSandGrainSizeMillimetres);
            sedimentSandSlider.SetValueWithoutNotify(marineDefaults.sedimentSandDepth);
            sedimentCoarseSlider.SetValueWithoutNotify(marineDefaults.sedimentCoarseDepth);
            sedimentMudSlider.SetValueWithoutNotify(marineDefaults.sedimentMudDepth);
            marineDurationSlider.SetValueWithoutNotify(marineDefaults.marineDurationSeconds);
            ApplySourceStageDefaults();
            SetSourceSettings();
            SetRunoffSettingsEnabled(runoffEnabledToggle.value);
            SetMarineSettingsEnabled(marineEnabledToggle.value);
            OnCoordinatesChanged();
        }

        public bool TryCancelCoordinatePicker() => coordinatePicker.TryCancel();

        public TurbidityPalette FindPalette(string identifier)
        {
            return palettes.FirstOrDefault(palette => palette.identifier == identifier);
        }

        public void SetGenerating(bool generating)
        {
            runtimeTooltip.Hide();
            if (generating) coordinatePicker.TryCancel();
            pickCoordinatesButton.SetEnabled(!generating);
            generateButton.SetEnabled(!generating);
            saveHeightmapButton.SetEnabled(!generating && canSaveHeightmap);
            if (!generating)
            {
                progressContainer.style.display = DisplayStyle.None;
                if (SelectedTerrainSource() == ProceduralTerrainSource.PublicData) UpdateSourceInfo();
                // Generation may have just looked up the seabed geology.
                UpdateRockInfo();
            }
        }

        private bool canSaveHeightmap;

        public void SetHeightmapAvailable(bool available)
        {
            canSaveHeightmap = available;
            saveHeightmapButton.SetEnabled(available && generateButton.enabledSelf);
        }

        public void ShowInfo(string message)
        {
            heightmapStatusLabel.text = message;
            heightmapStatusLabel.style.display = DisplayStyle.Flex;
        }

        public void ShowProgress(float progress, string message)
        {
            progressContainer.style.display = DisplayStyle.Flex;
            progressBar.value = progress;
            progressText.text = message;
        }

        public void ShowError(string message)
        {
            errorLabel.text = message;
            errorLabel.style.display = DisplayStyle.Flex;
        }

        private void RequestGeneration()
        {
            errorLabel.style.display = DisplayStyle.None;
            heightmapStatusLabel.style.display = DisplayStyle.None;
            TurbidityPalette palette = palettes.FirstOrDefault(item => item.displayName == paletteDropdown.value);
            string paletteIdentifier = string.Empty;
            if (palette != null) paletteIdentifier = palette.identifier;

            bool qualityParsed = Enum.TryParse(hydraulicQualityDropdown.value, out HydraulicErosionQuality quality);
            Debug.Assert(qualityParsed, "The selected hydraulic erosion quality must be valid.");
            ProceduralTerrainShape shape;
            if (terrainShapeDropdown.value == "Shore")
            {
                shape = ProceduralTerrainShape.Shore;
            }
            else if (terrainShapeDropdown.value == "Slope")
            {
                shape = ProceduralTerrainShape.Slope;
            }
            else if (terrainShapeDropdown.value == "Canyon")
            {
                shape = ProceduralTerrainShape.Canyon;
            }
            else
            {
                Debug.Assert(terrainShapeDropdown.value == "Flat", "Unknown terrain shape label.");
                shape = ProceduralTerrainShape.Flat;
            }
            float runoffStrength = 0.0f;
            if (runoffEnabledToggle.value) runoffStrength = hydraulicStrengthSlider.value;
            string datasetIdentifier = PublicTerrainPlaces.DefaultIdentifier;
            if (SelectedTerrainSource() == ProceduralTerrainSource.PublicData)
            {
                if (!TryResolveDataset(out PublicTerrainDataset dataset, out string sourceError))
                {
                    ShowError(sourceError);
                    Debug.LogWarning("[ProceduralGenerationPanel] " + sourceError);
                    return;
                }
                if (dataset != null) datasetIdentifier = dataset.Source.identifier;
            }
            ProceduralLocationRequest request = new ProceduralLocationRequest
            {
                turbidityPaletteIdentifier = paletteIdentifier,
                turbidityStrength = turbidityStrengthSlider.value,
                terrainShape = shape,
                terrainSource = SelectedTerrainSource(),
                sourceDatasetIdentifier = datasetIdentifier,
                sourceLatitude = sourceLatitudeField.value,
                sourceLongitude = sourceLongitudeField.value,
                rockTypeAutomatic = !TrySelectedRockType(out SeabedRockType selectedRockType),
                rockType = selectedRockType,
                formationEnabled = formationEnabledToggle.value,
                formationFeatureSizeMetres = formationWidthSlider.value,
                formationVariance = formationVarianceSlider.value,
                formationMaterialStrength = formationMaterialSlider.value,
                depth = depthSlider.value,
                slopeSteepness = slopeSteepnessSlider.value,
                slopeRiseDirectionDegrees = slopeDirectionSlider.value,
                terrainErosionStrength = erosionStrengthSlider.value,
                terrainGullyStrength = gullyStrengthSlider.value,
                terrainRelief = reliefSlider.value,
                hydraulicErosionStrength = runoffStrength,
                hydraulicErosionQuality = quality,
                looseRockDensity = rockDensitySlider.value,
                realWorldCurrentEnabled = UsesRealWorldCurrent(),
                currentSpeed = currentSpeedSlider.value,
                currentDirectionDegrees = currentDirectionSlider.value,
                marineErosionEnabled = marineEnabledToggle.value,
                marineCurrentVariationDegrees = marineVariationSlider.value,
                sedimentSandGrainSizeMillimetres = sedimentGrainSlider.value,
                sedimentSandDepth = sedimentSandSlider.value,
                sedimentCoarseDepth = sedimentCoarseSlider.value,
                sedimentMudDepth = sedimentMudSlider.value,
                marineDurationSeconds = marineDurationSlider.value,
                seed = ProceduralLocationRequest.StageOneSeed
            };
            Debug.Assert(GenerateRequested != null, "Procedural generation requires a scene controller.");
            GenerateRequested(request);
        }

        /// <summary>
        /// Fills every setting from a request, so the panel matches a restored generation and Generate reproduces it.
        /// Values the request does not use (for example the hidden synthetic shape for public data) are still applied.
        /// </summary>
        public void ShowRequest(ProceduralLocationRequest request)
        {
            Debug.Assert(request != null, "The panel can only show an existing request.");
            TurbidityPalette palette = FindPalette(request.turbidityPaletteIdentifier);
            Debug.Assert(palette != null, "A restored request must name an available turbidity palette.");
            paletteDropdown.SetValueWithoutNotify(palette.displayName);
            turbidityStrengthSlider.SetValueWithoutNotify(request.turbidityStrength);
            string sourceLabel = SyntheticSourceLabel;
            if (request.terrainSource == ProceduralTerrainSource.PublicData) sourceLabel = PublicSourceLabel;
            terrainSourceDropdown.SetValueWithoutNotify(sourceLabel);
            sourceLatitudeField.SetValueWithoutNotify(request.sourceLatitude);
            sourceLongitudeField.SetValueWithoutNotify(request.sourceLongitude);
            string rockLabel = AutomaticRockLabel;
            if (!request.rockTypeAutomatic) rockLabel = SeabedGeologyLookup.DisplayName(request.rockType);
            rockTypeDropdown.SetValueWithoutNotify(rockLabel);
            formationEnabledToggle.SetValueWithoutNotify(request.formationEnabled);
            formationWidthSlider.SetValueWithoutNotify(request.formationFeatureSizeMetres);
            formationVarianceSlider.SetValueWithoutNotify(request.formationVariance);
            formationMaterialSlider.SetValueWithoutNotify(request.formationMaterialStrength);
            terrainShapeDropdown.SetValueWithoutNotify(request.terrainShape.ToString());
            depthSlider.SetValueWithoutNotify(request.depth);
            slopeSteepnessSlider.SetValueWithoutNotify(request.slopeSteepness);
            slopeDirectionSlider.SetValueWithoutNotify(request.slopeRiseDirectionDegrees);
            erosionStrengthSlider.SetValueWithoutNotify(request.terrainErosionStrength);
            gullyStrengthSlider.SetValueWithoutNotify(request.terrainGullyStrength);
            reliefSlider.SetValueWithoutNotify(request.terrainRelief);
            runoffEnabledToggle.SetValueWithoutNotify(request.hydraulicErosionStrength > 0.0f);
            // A disabled runoff keeps the slider's last strength for when it is turned back on.
            if (request.hydraulicErosionStrength > 0.0f) hydraulicStrengthSlider.SetValueWithoutNotify(request.hydraulicErosionStrength);
            hydraulicQualityDropdown.SetValueWithoutNotify(request.hydraulicErosionQuality.ToString());
            rockDensitySlider.SetValueWithoutNotify(request.looseRockDensity);
            // Synthetic requests never use the real-world current, so the hidden toggle keeps its last value.
            if (request.terrainSource == ProceduralTerrainSource.PublicData)
                realWorldCurrentToggle.SetValueWithoutNotify(request.realWorldCurrentEnabled);
            currentSpeedSlider.SetValueWithoutNotify(request.currentSpeed);
            currentDirectionSlider.SetValueWithoutNotify(request.currentDirectionDegrees);
            marineEnabledToggle.SetValueWithoutNotify(request.marineErosionEnabled);
            marineVariationSlider.SetValueWithoutNotify(request.marineCurrentVariationDegrees);
            sedimentGrainSlider.SetValueWithoutNotify(request.sedimentSandGrainSizeMillimetres);
            sedimentSandSlider.SetValueWithoutNotify(request.sedimentSandDepth);
            sedimentCoarseSlider.SetValueWithoutNotify(request.sedimentCoarseDepth);
            sedimentMudSlider.SetValueWithoutNotify(request.sedimentMudDepth);
            marineDurationSlider.SetValueWithoutNotify(request.marineDurationSeconds);
            SetRunoffSettingsEnabled(runoffEnabledToggle.value);
            SetMarineSettingsEnabled(marineEnabledToggle.value);
            SetSourceSettings();
            OnCoordinatesChanged();
        }

        private void RequestHeightmapSave()
        {
            Debug.Assert(SaveHeightmapRequested != null, "Heightmap save requires a scene controller.");
            SaveHeightmapRequested();
        }

        private void SetShapeSettingsVisible(string shape)
        {
            bool synthetic = SelectedTerrainSource() == ProceduralTerrainSource.Synthetic;
            baseShapeSettings.style.display = DisplayStyle.None;
            if (synthetic) baseShapeSettings.style.display = DisplayStyle.Flex;
            if (!synthetic)
            {
                depthSlider.style.display = DisplayStyle.None;
                slopeSteepnessSlider.style.display = DisplayStyle.None;
                slopeDirectionSlider.style.display = DisplayStyle.None;
                return;
            }
            depthSlider.style.display = DisplayStyle.Flex;
            if (shape == "Slope")
            {
                slopeSteepnessSlider.style.display = DisplayStyle.Flex;
                slopeDirectionSlider.style.display = DisplayStyle.Flex;
            }
            else
            {
                slopeSteepnessSlider.style.display = DisplayStyle.None;
                slopeDirectionSlider.style.display = DisplayStyle.None;
            }
        }

        private ProceduralTerrainSource SelectedTerrainSource()
        {
            if (terrainSourceDropdown.value == PublicSourceLabel) return ProceduralTerrainSource.PublicData;
            Debug.Assert(terrainSourceDropdown.value == SyntheticSourceLabel, "Unknown terrain source label.");
            return ProceduralTerrainSource.Synthetic;
        }

        private void OnTerrainSourceChanged(string previousLabel)
        {
            if (previousLabel == PublicSourceLabel)
            {
                publicRockDensity = rockDensitySlider.value;
            }
            else
            {
                Debug.Assert(previousLabel == SyntheticSourceLabel, "Unknown previous terrain source label.");
                syntheticRockDensity = rockDensitySlider.value;
            }
            ApplySourceStageDefaults();
            SetSourceSettings();
        }

        /// <summary>
        /// Applies the stage toggles and Loose Rock Density that suit the selected source.
        /// Values behind the section toggles are kept, so switching sources back and forth loses no edits.
        /// </summary>
        private void ApplySourceStageDefaults()
        {
            if (SelectedTerrainSource() == ProceduralTerrainSource.PublicData)
            {
                SetImportedStageDefaults();
                rockDensitySlider.SetValueWithoutNotify(publicRockDensity);
            }
            else
            {
                rockDensitySlider.SetValueWithoutNotify(syntheticRockDensity);
            }
        }

        private void SetSourceSettings()
        {
            bool imported = SelectedTerrainSource() == ProceduralTerrainSource.PublicData;
            DisplayStyle display = DisplayStyle.None;
            if (imported) display = DisplayStyle.Flex;
            patchSettings.style.display = display;
            if (imported) UpdateSourceInfo();
            SetShapeSettingsVisible(terrainShapeDropdown.value);
            SetFormationSettingsEnabled(formationEnabledToggle.value);
            SetCurrentSettings();
            UpdateRockInfo();
        }

        private bool UsesRealWorldCurrent()
        {
            return SelectedTerrainSource() == ProceduralTerrainSource.PublicData && realWorldCurrentToggle.value;
        }

        /// <summary>Real-World Current only exists for public data; while it is on, the sliders show what generation used.</summary>
        private void SetCurrentSettings()
        {
            DisplayStyle toggleDisplay = DisplayStyle.None;
            if (SelectedTerrainSource() == ProceduralTerrainSource.PublicData) toggleDisplay = DisplayStyle.Flex;
            realWorldCurrentToggle.style.display = toggleDisplay;
            currentSpeedSlider.SetEnabled(!UsesRealWorldCurrent());
            currentDirectionSlider.SetEnabled(!UsesRealWorldCurrent());
            UpdateCurrentInfo();
        }

        /// <summary>
        /// Shows where the generated location's current came from and fills the sliders with the values used, so turning
        /// Real-World Current off starts from them. Called by the scene controller after a successful generation.
        /// </summary>
        public void ShowGeneratedCurrent(ProceduralLocationRequest request, RealWorldCurrent resolved, CurrentEstimate visible)
        {
            Debug.Assert(request != null, "The generated current needs its request.");
            generatedCurrentText = null;
            generatedCurrentWarning = false;
            if (request.realWorldCurrentEnabled)
            {
                Debug.Assert(resolved != null, "A real-world current request must carry its lookup.");
                currentSpeedSlider.SetValueWithoutNotify(request.currentSpeed);
                currentDirectionSlider.SetValueWithoutNotify(request.currentDirectionDegrees);
                generatedCurrentText = resolved.Describe() + " " + StrengthText(visible.speed);
                if (resolved.IsAvailable) generatedCurrentText += " " + resolved.attribution;
                generatedCurrentWarning = !resolved.IsAvailable;
                generatedCurrentLatitude = request.sourceLatitude;
                generatedCurrentLongitude = request.sourceLongitude;
            }
            UpdateCurrentInfo();
        }

        private void UpdateCurrentInfo()
        {
            currentInfoLabel.EnableInClassList(WarningNoteClass, false);
            if (!UsesRealWorldCurrent())
            {
                currentInfoLabel.text = StrengthText(currentSpeedSlider.value);
                return;
            }
            bool generatedHere = generatedCurrentText != null &&
                Math.Abs(generatedCurrentLatitude - sourceLatitudeField.value) < 0.00000001 &&
                Math.Abs(generatedCurrentLongitude - sourceLongitudeField.value) < 0.00000001;
            if (generatedHere)
            {
                currentInfoLabel.text = generatedCurrentText;
                currentInfoLabel.EnableInClassList(WarningNoteClass, generatedCurrentWarning);
                return;
            }
            currentInfoLabel.text = "Generate looks up the real current at these coordinates (Copernicus Marine ocean model) and saves it for offline reuse. " +
                "Where no value is available, the sliders below are used.";
        }

        private static string StrengthText(float speed)
        {
            return "Water Current strength in the location: " +
                LocationScript.StrengthFromCurrentSpeed(speed).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + ".";
        }

        /// <summary>False when Rock Type is Auto; otherwise the rock the user picked.</summary>
        private bool TrySelectedRockType(out SeabedRockType rockType)
        {
            rockType = SeabedRockType.Generic;
            if (rockTypeDropdown.value == AutomaticRockLabel) return false;
            foreach (SeabedRockType candidate in Enum.GetValues(typeof(SeabedRockType)))
            {
                if (SeabedGeologyLookup.DisplayName(candidate) == rockTypeDropdown.value)
                {
                    rockType = candidate;
                    return true;
                }
            }
            throw new InvalidOperationException("Unknown rock type label: " + rockTypeDropdown.value);
        }

        /// <summary>Says which rock Auto uses and why. A manual choice needs no explanation.</summary>
        private void UpdateRockInfo()
        {
            if (TrySelectedRockType(out _))
            {
                rockInfoLabel.style.display = DisplayStyle.None;
                return;
            }
            rockInfoLabel.style.display = DisplayStyle.Flex;
            // A failed lookup is shown as a warning so it is not mistaken for the usual explanatory note.
            rockInfoLabel.EnableInClassList(WarningNoteClass, false);
            if (SelectedTerrainSource() == ProceduralTerrainSource.Synthetic)
            {
                rockInfoLabel.text = "A synthetic seabed has no real location, so Auto uses Generic rock.";
            }
            else if (!PublicTerrainCoordinates.IsValid(sourceLatitudeField.value, sourceLongitudeField.value))
            {
                rockInfoLabel.text = "Enter valid coordinates to look up the mapped seabed rock.";
            }
            else if (SeabedGeologyLookup.TryGetKnown(sourceLatitudeField.value, sourceLongitudeField.value, out SeabedGeology geology))
            {
                rockInfoLabel.text = geology.Describe();
                // A failed lookup has no source to credit.
                if (geology.status == SeabedGeologyStatus.Unavailable) rockInfoLabel.EnableInClassList(WarningNoteClass, true);
                else rockInfoLabel.text += " " + geology.attribution;
            }
            else
            {
                rockInfoLabel.text = "Generate looks up the rock mapped at these coordinates (EMODnet Geology) and saves it for offline reuse. Where the map names no rock there, the nearest mapped rock within 10 km is used as an estimate; otherwise Generic rock.";
            }
        }

        private void SelectPlace(string displayName)
        {
            if (displayName != CustomPlaceLabel)
            {
                PublicTerrainPlace place = PublicTerrainPlaces.Presets.First(item => item.displayName == displayName);
                sourceLatitudeField.SetValueWithoutNotify(place.latitude);
                sourceLongitudeField.SetValueWithoutNotify(place.longitude);
            }
            UpdateSourceInfo();
            UpdateRockInfo();
            UpdateCurrentInfo();
        }

        private void OnCoordinatesChanged()
        {
            PublicTerrainPlace matching = PublicTerrainPlaces.Presets.FirstOrDefault(place =>
                Math.Abs(place.latitude - sourceLatitudeField.value) < 0.00000001 &&
                Math.Abs(place.longitude - sourceLongitudeField.value) < 0.00000001);
            string label = CustomPlaceLabel;
            if (matching != null) label = matching.displayName;
            sourcePlaceDropdown.SetValueWithoutNotify(label);
            UpdateSourceInfo();
            UpdateRockInfo();
            UpdateCurrentInfo();
        }

        private void UpdateSourceInfo()
        {
            errorLabel.style.display = DisplayStyle.None;
            if (!TryResolveDataset(out PublicTerrainDataset dataset, out string sourceError))
            {
                sourceInfoLabel.text = sourceError;
                return;
            }
            if (dataset == null)
            {
                sourceInfoLabel.text = "640 x 640 m patch at real scale. Generate downloads depth and mapped substrate for this area, then saves them for offline reuse. European waters only (EMODnet).";
                return;
            }
            sourceInfoLabel.text = "Local map available (works offline).\n640 x 640 m patch at real scale. Depth sample spacing: " +
                dataset.Source.eastSpacingMetres.ToString("0") + " x " + dataset.Source.northSpacingMetres.ToString("0") +
                " m. Heights and water zero use LAT (low-tide reference). " + dataset.Source.attribution;
        }

        private bool TryResolveDataset(out PublicTerrainDataset dataset, out string error)
        {
            dataset = null;
            if (!PublicTerrainCoordinates.IsValid(sourceLatitudeField.value, sourceLongitudeField.value))
            {
                error = "Latitude must be between -90 and 90, and longitude between -180 and 180 degrees.";
                return false;
            }
            try
            {
                if (PublicTerrainDataset.TryFindForPatch(sourceLatitudeField.value, sourceLongitudeField.value, out dataset))
                    dataset.ValidateGeographicPatch(sourceLatitudeField.value, sourceLongitudeField.value);
                else if (!PublicTerrainDownload.IsWithinSearchRegion(sourceLatitudeField.value, sourceLongitudeField.value))
                {
                    error = "Downloads currently cover European waters (EMODnet), not the whole world.";
                    return false;
                }
                error = null;
                return true;
            }
            catch (Exception exception) when (exception is ArgumentException || exception is IOException || exception is InvalidDataException)
            {
                error = exception.Message;
                return false;
            }
        }

        private void SetImportedStageDefaults()
        {
            formationEnabledToggle.SetValueWithoutNotify(true);
            runoffEnabledToggle.SetValueWithoutNotify(true);
            marineEnabledToggle.SetValueWithoutNotify(false);
            SetFormationSettingsEnabled(true);
            SetRunoffSettingsEnabled(true);
            SetMarineSettingsEnabled(false);
        }

        private void SetRunoffSettingsEnabled(bool enabled)
        {
            hydraulicStrengthSlider.SetEnabled(enabled);
        }

        private void SetMarineSettingsEnabled(bool enabled)
        {
            marineVariationSlider.SetEnabled(enabled);
            marineDurationSlider.SetEnabled(enabled);
        }

        private void SetFormationSettingsEnabled(bool enabled)
        {
            erosionStrengthSlider.SetEnabled(enabled);
            gullyStrengthSlider.SetEnabled(enabled);
            reliefSlider.SetEnabled(enabled);
            formationWidthSlider.SetEnabled(enabled);
            formationVarianceSlider.SetEnabled(enabled);
            formationMaterialSlider.SetEnabled(enabled);
        }

        private static T Require<T>(VisualElement root, string name) where T : VisualElement
        {
            T element = root.Q<T>(name);
            Debug.Assert(element != null, "Procedural generation UI requires " + name + ".");
            return element;
        }
    }
}
