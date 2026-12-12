using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace OceanViz3.Editor
{
    /// <summary>
    /// End-to-end Play Mode check of the location's current through the Terrain Preview sidebar: generates Dogger Bank
    /// with Real-World Current on and checks that the bundled real-world current set the sediment sliders, the location's
    /// Water Current strength and direction, the Simulation Mode slider and the sidebar note; then generates a synthetic
    /// seabed with hand-set sliders and checks the same link. Start Play Mode from Main.unity first. The result is written
    /// to Library/RealWorldCurrentPlayModeValidation.txt.
    /// </summary>
    public static class RealWorldCurrentPlayModeValidation
    {
        private const string ResultPath = "Library/RealWorldCurrentPlayModeValidation.txt";
        private static readonly Stack<IEnumerator> running = new Stack<IEnumerator>();
        private static readonly List<string> report = new List<string>();

        [MenuItem("Tools/OceanViz/Validate Real-World Current In Play Mode")]
        public static void Run()
        {
            if (!EditorApplication.isPlaying) throw new InvalidOperationException("Enter Play Mode from Main.unity before running this validation.");
            if (running.Count > 0) throw new InvalidOperationException("Real-world current validation is already running.");
            report.Clear();
            File.WriteAllText(ResultPath, "Running");
            running.Push(Validate());
            EditorApplication.update += Tick;
        }

        private static void Tick()
        {
            try
            {
                if (!EditorApplication.isPlaying) throw new InvalidOperationException("Play Mode ended during validation.");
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
                string result = "Passed: " + string.Join(" ", report);
                Debug.Log("[RealWorldCurrentPlayModeValidation] " + result);
                Finish(result);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                Finish("Failed\n" + exception);
            }
        }

        private static void Finish(string result)
        {
            EditorApplication.update -= Tick;
            running.Clear();
            File.WriteAllText(ResultPath, result);
        }

        private static IEnumerator Validate()
        {
            MainScene mainScene = UnityEngine.Object.FindFirstObjectByType<MainScene>();
            Require(mainScene != null, "Main.unity must be playing.");
            yield return WaitUntil(() => MainScene.IsReady && mainScene.currentLocationScript != null, 120.0, "the first location to load");
            if (!mainScene.currentLocationScript.IsProcedural)
            {
                // Entering the empty starter seabed reports ready before a Generate, so do it first.
                mainScene.SwitchProceduralLocation();
                yield return WaitUntil(() => !MainScene.IsReady, 30.0, "the procedural location to start loading");
                yield return WaitUntil(() => MainScene.IsReady && mainScene.currentLocationScript != null &&
                                             mainScene.currentLocationScript.IsProcedural, 300.0, "the procedural starter location");
                yield return null;
            }
            VisualElement gui = mainScene.simulationModeManager.mainGui;

            // Real-world current through the sidebar, from Dogger Bank's bundled answer.
            PublicTerrainPlace doggerBank = PublicTerrainPlaces.All.First(place => place.directory == "DoggerBank");
            Element<DropdownField>(gui, "ProceduralTerrainSource").value = "Public seabed data (EMODnet LAT)";
            Element<DoubleField>(gui, "ProceduralSourceLatitude").value = doggerBank.latitude;
            Element<DoubleField>(gui, "ProceduralSourceLongitude").value = doggerBank.longitude;
            Element<Toggle>(gui, "ProceduralRealWorldCurrent").value = true;
            Require(!Element<Slider>(gui, "ProceduralCurrentSpeed").enabledSelf, "Real-World Current must grey out the speed slider.");
            yield return Generate(mainScene, gui, "Dogger Bank");
            Require(PublicTerrainDataset.TryFindForPatch(doggerBank.latitude, doggerBank.longitude, out PublicTerrainDataset dataset), "Dogger Bank needs its grid.");
            float seabedDepth = dataset.PatchCentreDepth(doggerBank.latitude, doggerBank.longitude);
            Require(RealWorldCurrentLookup.TryGetKnown(doggerBank.latitude, doggerBank.longitude, seabedDepth,
                ProceduralTerrainProfile.CameraStartDepth(seabedDepth), out RealWorldCurrent current) && current.IsAvailable,
                "Dogger Bank must have an available real-world current.");
            CheckLocation(mainScene, gui, current.View, "Dogger Bank");
            Require(Mathf.Abs(Element<Slider>(gui, "ProceduralCurrentSpeed").value - Mathf.Round(current.Bottom.speed * 100.0f) / 100.0f) < 0.0001f &&
                    Element<SliderInt>(gui, "ProceduralCurrentDirection").value == current.Bottom.WholeBearing,
                "The sliders must show the near-seabed real-world current used for sediment.");
            string note = Element<Label>(gui, "ProceduralCurrentInfo").text;
            Require(note.StartsWith("Real-world current near the seabed", StringComparison.Ordinal) && note.Contains("Copernicus Marine"),
                "The sidebar note must describe the real-world current and credit Copernicus Marine: " + note);
            report.Add("Dogger Bank: " + Describe(current.View) + ".");

            // Hand-set current on a synthetic seabed: 1.5 m/s gives strength 2.
            Element<DropdownField>(gui, "ProceduralTerrainSource").value = "Synthetic";
            Require(Element<Toggle>(gui, "ProceduralRealWorldCurrent").style.display == DisplayStyle.None,
                "Real-World Current must be hidden for a synthetic seabed.");
            Element<Slider>(gui, "ProceduralCurrentSpeed").value = 1.5f;
            Element<SliderInt>(gui, "ProceduralCurrentDirection").value = 200;
            Require(Element<Slider>(gui, "ProceduralCurrentSpeed").enabledSelf, "Synthetic seabeds must use the speed slider.");
            yield return Generate(mainScene, gui, "Synthetic");
            CheckLocation(mainScene, gui, new CurrentEstimate { speed = 1.5f, bearingDegrees = 200.0f }, "Synthetic");
            Require(Mathf.Approximately(mainScene.currentLocationScript.waterCurrentStrength, 2.0f), "1.5 m/s must give strength 2.");
            report.Add("Synthetic: 1.5 m/s towards 200 deg gave strength 2.");
        }

        private static IEnumerator Generate(MainScene mainScene, VisualElement gui, string label)
        {
            Button generate = Element<Button>(gui, "GenerateProceduralLocationButton");
            // A submit (Enter) press runs the button's click handler without needing a pointer over the sidebar.
            using (NavigationSubmitEvent submit = NavigationSubmitEvent.GetPooled())
            {
                submit.target = generate;
                generate.SendEvent(submit);
            }
            Label error = Element<Label>(gui, "ProceduralLocationError");
            yield return WaitUntil(() =>
            {
                Require(error.style.display != DisplayStyle.Flex, label + " generation was rejected: " + error.text);
                return !MainScene.IsReady;
            }, 30.0, label + " generation to start");
            yield return WaitUntil(() => MainScene.IsReady, 900.0, label + " generation to finish");
            Require(error.style.display != DisplayStyle.Flex, label + " generation failed: " + error.text);
            Require(mainScene.currentLocationScript != null && mainScene.currentLocationScript.IsProcedural, "The procedural location must be active.");
            yield return null;
        }

        private static void CheckLocation(MainScene mainScene, VisualElement gui, CurrentEstimate expected, string label)
        {
            LocationScript location = mainScene.currentLocationScript;
            float strength = LocationScript.StrengthFromCurrentSpeed(expected.speed);
            Require(Mathf.Abs(location.waterCurrentStrength - strength) < 0.0001f,
                label + ": Water Current strength must be " + strength + ", not " + location.waterCurrentStrength + ".");
            float radians = expected.bearingDegrees * Mathf.Deg2Rad;
            Vector2 direction = new Vector2(Mathf.Sin(radians), Mathf.Cos(radians));
            Require((location.waterCurrentHorizontalDirection.normalized - direction).magnitude < 0.001f,
                label + ": the visible current must flow towards " + expected.bearingDegrees + " deg.");
            Require(Mathf.Abs(Element<Slider>(gui, "WaterCurrentStrengthSlider").value - strength) < 0.0001f,
                label + ": the Simulation Mode Water Current slider must show the new strength.");
        }

        private static string Describe(CurrentEstimate current)
        {
            return current.speed.ToString("0.00") + " m/s towards " + current.WholeBearing + " deg, strength " +
                LocationScript.StrengthFromCurrentSpeed(current.speed).ToString("0.00");
        }

        private static T Element<T>(VisualElement root, string name) where T : VisualElement
        {
            T element = root.Q<T>(name);
            Require(element != null, "The UI has no " + name + ".");
            return element;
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
            if (!condition) throw new InvalidOperationException("[RealWorldCurrentPlayModeValidation] " + message);
        }
    }
}
