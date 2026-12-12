using System;
using System.Collections;
using System.Globalization;
using UnityEngine;
using UnityEngine.UIElements;
using UnityEngine.TextCore.Text;

namespace OceanViz3
{
    /// <summary>
    /// Checks a coordinate draft through the same depth/material resolver used by generation.
    /// Confirm applies only a checked patch; Cancel discards the draft and cancels its request.
    /// Successful downloads are cached for Generate, without changing the displayed terrain.
    /// A checked patch also shows the rock mapped there; a missing or unreachable geology map never blocks Confirm.
    /// </summary>
    public sealed class CoordinatePickerPopup
    {
        private static FontAsset runtimeFont;
        private readonly VisualElement overlay;
        private readonly VisualElement background;
        private readonly Label coordinates;
        private readonly Label coverage;
        private readonly Button confirm;
        private readonly Button opener;
        private readonly GeographicMapView map;
        private readonly Action<double, double> apply;
        private readonly MonoBehaviour coroutineOwner;
        private PublicTerrainDownload download;
        private readonly SeabedGeologyLookup geologyLookup = new SeabedGeologyLookup();
        private IEnumerator validation;
        private double latitude;
        private double longitude;
        private bool selectionReady;
        private bool backgroundWasEnabled;
        public bool IsOpen => overlay.style.display == DisplayStyle.Flex;

        public CoordinatePickerPopup(VisualElement root, Button openButton, MonoBehaviour owner, Action<double, double> applyCoordinates)
        {
            Debug.Assert(root != null && openButton != null && owner != null && applyCoordinates != null, "Coordinate picking requires its UI, coroutine owner and apply callback.");
            coroutineOwner = owner;
            overlay = Require<VisualElement>(root, "CoordinatePickerOverlay");
            overlay.style.unityFontDefinition = new StyleFontDefinition(FontDefinition.FromSDFFont(GetRuntimeFont()));
            background = Require<VisualElement>(root, "MainGUI");
            coordinates = Require<Label>(root, "CoordinatePickerCoordinates");
            coverage = Require<Label>(root, "CoordinatePickerCoverage");
            confirm = Require<Button>(root, "CoordinatePickerConfirm");
            opener = openButton;
            apply = applyCoordinates;
            map = new GeographicMapView();
            Require<VisualElement>(root, "CoordinatePickerMapHost").Add(map);
            map.LocationSelected += SetSelection;
            Require<Button>(root, "CoordinatePickerZoomIn").clicked += map.ZoomIn;
            Require<Button>(root, "CoordinatePickerZoomOut").clicked += map.ZoomOut;
            Require<Button>(root, "CoordinatePickerWorld").clicked += map.WorldView;
            Require<Button>(root, "CoordinatePickerSelected").clicked += map.SelectedView;
            map.OutsideCoverageClicked += () =>
                coverage.text = "No public material coverage is shown there. Choose a green area; the selected location is unchanged.";
            Require<Button>(root, "CoordinatePickerCancel").clicked += () => TryCancel();
            confirm.clicked += Confirm;
            overlay.RegisterCallback<DetachFromPanelEvent>(_ => TryCancel());
            overlay.style.display = DisplayStyle.None;
        }

        public void Open(double initialLatitude, double initialLongitude)
        {
            Debug.Assert(!IsOpen, "The coordinate picker is already open.");
            map.Open(initialLatitude, initialLongitude);
            backgroundWasEnabled = background.enabledSelf;
            background.SetEnabled(false);
            overlay.style.display = DisplayStyle.Flex;
            overlay.BringToFront();
            selectionReady = false;
            confirm.SetEnabled(false);
            if (PublicTerrainCoordinates.IsValid(initialLatitude, initialLongitude)) SetSelection(initialLatitude, initialLongitude);
            else
            {
                coordinates.text = "Click the map to choose a location.";
                coverage.text = "Choose a point in a green area. Each 640 m patch and its surrounding margin are checked.";
            }
            map.Focus();
        }

        private void SetSelection(double selectedLatitude, double selectedLongitude)
        {
            CancelValidation();
            latitude = selectedLatitude;
            longitude = selectedLongitude;
            selectionReady = false;
            confirm.SetEnabled(false);
            coordinates.text = "Latitude " + latitude.ToString("F6", CultureInfo.InvariantCulture) + "°    Longitude " + longitude.ToString("F6", CultureInfo.InvariantCulture) + "°";
            if (!PublicTerrainCoverage.HasMappedMaterial(latitude, longitude))
            {
                coverage.text = "No public material coverage is shown here. Choose a green area.";
                return;
            }
            coverage.text = "Checking depth and bottom materials for the 640 m patch and its surrounding margin...";
            download = new PublicTerrainDownload();
            validation = ValidateSelection();
            coroutineOwner.StartCoroutine(validation);
        }

        private IEnumerator ValidateSelection()
        {
            PublicTerrainDataset checkedDataset = null;
            Exception failure = null;
            IEnumerator resolve = download.Resolve(latitude, longitude,
                (_, message) => coverage.text = message, dataset => checkedDataset = dataset);
            try
            {
                bool more = true;
                while (more)
                {
                    try { more = resolve.MoveNext(); }
                    catch (Exception exception) { failure = exception; more = false; }
                    if (more) yield return resolve.Current;
                }
            }
            finally { (resolve as IDisposable)?.Dispose(); }
            if (failure != null)
            {
                validation = null;
                download = null;
                coverage.text = "Cannot use this patch: " + failure.Message + " Select another point, or select again to retry.";
                Debug.LogWarning("[CoordinatePicker] " + failure.Message);
                yield break;
            }
            Debug.Assert(checkedDataset != null, "Patch validation completed without a dataset.");
            if (checkedDataset == null) throw new InvalidOperationException("Patch validation returned no dataset.");

            // The mapped rock is looked up now so the user sees it before confirming; it never blocks the patch.
            SeabedGeology geology = null;
            IEnumerator lookup = geologyLookup.Resolve(latitude, longitude, message => coverage.text = message, result => geology = result);
            try { while (lookup.MoveNext()) yield return lookup.Current; }
            finally { (lookup as IDisposable)?.Dispose(); }
            Debug.Assert(geology != null, "The seabed geology lookup must always return a result.");
            validation = null;
            download = null;
            selectionReady = true;
            confirm.SetEnabled(true);
            coverage.text = "Ready: the 640 m patch and its surrounding margin have usable depth and bottom material data. Generate will reuse the saved data.\n" +
                geology.Describe();
        }

        private void Confirm()
        {
            Debug.Assert(IsOpen && selectionReady, "Confirm requires a successfully checked map location.");
            if (!IsOpen || !selectionReady) throw new InvalidOperationException("The map location has not passed its data check.");
            Close();
            apply(latitude, longitude);
        }

        public bool TryCancel()
        {
            if (!IsOpen) return false;
            Close();
            return true;
        }

        private void Close()
        {
            CancelValidation();
            overlay.style.display = DisplayStyle.None;
            background.SetEnabled(backgroundWasEnabled);
            opener.Focus();
        }

        private void CancelValidation()
        {
            if (validation == null) return; // No request is running after a completed check.
            download.Cancel();
            geologyLookup.Cancel();
            IEnumerator running = validation;
            validation = null;
            coroutineOwner.StopCoroutine(running);
            (running as IDisposable)?.Dispose();
            download = null;
        }

        private static FontAsset GetRuntimeFont()
        {
            if (runtimeFont == null)
            {
                Font source = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
                runtimeFont = FontAsset.CreateFontAsset(source);
                runtimeFont.name = "Coordinate Picker Runtime Font";
                string characters = "";
                for (int i = 32; i < 127; i++) characters += (char)i;
                characters += "é°·−";
                bool complete = runtimeFont.TryAddCharacters(characters, out string missing);
                Debug.Assert(complete, "The coordinate picker font is missing characters: " + missing);
                if (!complete) throw new InvalidOperationException("The coordinate picker font is incomplete: " + missing);
                // One app-lifetime atlas, independent of the Editor's default font cache.
                // All current popup/preset glyphs are prepared before its text is rendered.
                runtimeFont.atlasPopulationMode = AtlasPopulationMode.Static;
            }
            return runtimeFont;
        }

        private static T Require<T>(VisualElement root, string name) where T : VisualElement
        {
            T element = root.Q<T>(name);
            Debug.Assert(element != null, "The coordinate picker requires " + name + ".");
            if (element == null) throw new InvalidOperationException("Missing coordinate picker element: " + name);
            return element;
        }
    }
}
