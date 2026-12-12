using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Checks the real-world current: the current maths, depth levels, the speed-to-strength link, request rules,
    /// bundled preset answers and the saved-answer cache (offline), and the live Copernicus Marine service (online).
    /// </summary>
    public static class RealWorldCurrentValidation
    {
        [MenuItem("Tools/OceanViz/Validate Real-World Current")]
        public static void Run()
        {
            ValidateStrength();
            ValidateLevels();
            ValidateEstimate();
            ValidateRequest();
            ValidateBundled();
            ValidateCorruptCache();
            Debug.Log("[RealWorldCurrentValidation] Offline checks passed.");
        }

        /// <summary>Asks the live service: a busy tidal sea must give a current, an inland point must report no data.</summary>
        [MenuItem("Tools/OceanViz/Check Real-World Current Service")]
        public static void CheckService()
        {
            RealWorldCurrent doggerBank = Lookup(54.75, 2.0, 30.0f, ProceduralTerrainProfile.CameraStartDepth(30.0f));
            Check(doggerBank.IsAvailable, "Dogger Bank must have a real-world current: " + doggerBank.Describe());
            Check(doggerBank.Bottom.speed > 0.15f && doggerBank.Bottom.speed < 1.5f,
                "Dogger Bank's tidal current should be a few tenths of a metre per second, not " + doggerBank.Bottom.speed);
            RealWorldCurrent inland = Lookup(50.0, 10.0, 30.0f, 12.0f);
            Check(inland.status == RealWorldCurrentStatus.NoData, "An inland point must report no ocean model water: " + inland.Describe());
            Debug.Log("[RealWorldCurrentValidation] Service checks passed. Dogger Bank: " + doggerBank.Describe());
        }

        /// <summary>
        /// Asks the service for every bundled place and writes the answers next to their grids, so the presets have their
        /// current offline. Fails without writing a file when the service is unreachable.
        /// </summary>
        [MenuItem("Tools/OceanViz/Refresh Bundled Real-World Currents")]
        public static void RefreshBundled()
        {
            List<RealWorldCurrent> answers = new List<RealWorldCurrent>();
            foreach (PublicTerrainPlace place in PublicTerrainPlaces.All)
            {
                PlaceDepths(place, out float seabedDepth, out float viewDepth);
                RealWorldCurrent current = Lookup(place.latitude, place.longitude, seabedDepth, viewDepth);
                if (current.status == RealWorldCurrentStatus.Unavailable)
                    throw new IOException("Cannot refresh the bundled current for " + place.displayName + ": " + current.failure + " No file was changed.");
                answers.Add(current);
            }
            for (int index = 0; index < answers.Count; index++)
            {
                PublicTerrainPlace place = PublicTerrainPlaces.All[index];
                File.WriteAllText(RealWorldCurrentLookup.BundledPath(place), JsonUtility.ToJson(answers[index], true));
                Debug.Log("[RealWorldCurrentValidation] " + place.displayName + ": " + answers[index].Describe());
            }
            AssetDatabase.Refresh();
        }

        private static void ValidateStrength()
        {
            Check(Mathf.Approximately(LocationScript.StrengthFromCurrentSpeed(LocationScript.FullStrengthCurrentSpeed), 1.0f),
                "The full-strength speed must give Water Current strength 1.");
            Check(Mathf.Approximately(LocationScript.StrengthFromCurrentSpeed(0.0f), 0.0f), "No current must give strength 0.");
            Check(Mathf.Approximately(LocationScript.StrengthFromCurrentSpeed(5.0f), LocationScript.MaxWaterCurrentStrength),
                "Very fast currents must be clamped to the maximum strength.");
        }

        private static void ValidateLevels()
        {
            float[] levels = RealWorldCurrentLookup.LevelDepths;
            for (int index = 1; index < levels.Length; index++) Check(levels[index] > levels[index - 1], "Model levels must deepen in order.");
            Check(RealWorldCurrentLookup.SeabedLevel(100.0f) == Array.IndexOf(levels, 92.326070f), "A 100 m seabed must start at the 92 m level.");
            Check(RealWorldCurrentLookup.SeabedLevel(0.2f) == 0, "A seabed above the first level must use the first level.");
            Check(RealWorldCurrentLookup.ViewLevel(5.0f, 100.0f) == Array.IndexOf(levels, 5.078224f), "The camera level must be the nearest one.");
            Check(RealWorldCurrentLookup.ViewLevel(12.0f, 3.0f) == RealWorldCurrentLookup.SeabedLevel(3.0f), "The camera level must never be below the seabed level.");
        }

        private static void ValidateEstimate()
        {
            RealWorldCurrent current = Synthetic(new Vector2(0.1f, 0.0f), 0.5f, 0.2f);
            CurrentEstimate bottom = current.Bottom;
            // Spring peak 0.1+0.5 east, neap peak 0.1+0.2 east: a typical peak of 0.45 m/s flowing east.
            Check(Mathf.Abs(bottom.speed - 0.45f) < 0.001f, "The typical peak must average the spring and neap peaks, not " + bottom.speed);
            Check(bottom.WholeBearing == 90, "An eastward peak must have bearing 90, not " + bottom.WholeBearing);
            Check(Mathf.Abs(current.TypicalTidalPeak - 0.35f) < 0.001f, "The tidal peak alone must ignore the mean flow.");
            Check(RealWorldCurrent.Bearing(new Vector2(0.0f, -1.0f)) == 180.0f && RealWorldCurrent.Bearing(new Vector2(-1.0f, 0.0f)) == 270.0f,
                "Bearings must point where the water flows: south 180, west 270.");
        }

        private static void ValidateRequest()
        {
            ProceduralLocationRequest request = new ProceduralLocationRequest { turbidityPaletteIdentifier = "mediterranean" };
            Check(!request.realWorldCurrentEnabled && request.TryValidate(out _), "Requests must default to the manual current.");
            request.realWorldCurrentEnabled = true;
            Check(!request.TryValidate(out _), "A synthetic seabed has no coordinates, so it cannot use the real-world current.");
            request.terrainSource = ProceduralTerrainSource.PublicData;
            Check(request.TryValidate(out string error), "Public data must accept the real-world current: " + error);
        }

        private static void ValidateBundled()
        {
            foreach (PublicTerrainPlace place in PublicTerrainPlaces.All)
            {
                PlaceDepths(place, out float seabedDepth, out float viewDepth);
                Check(RealWorldCurrentLookup.TryGetKnown(place.latitude, place.longitude, seabedDepth, viewDepth, out RealWorldCurrent current),
                    place.displayName + " has no bundled current. Run Tools > OceanViz > Refresh Bundled Real-World Currents.");
                Check(current.status != RealWorldCurrentStatus.Unavailable, place.displayName + "'s bundled current is a failed lookup.");
                if (current.IsAvailable)
                {
                    CurrentEstimate bottom = current.Bottom;
                    Check(bottom.speed >= 0.0f && bottom.speed < ProceduralLocationRequest.MaximumCurrentSpeed && !float.IsNaN(bottom.bearingDegrees),
                        place.displayName + "'s bundled current is out of range.");
                    Check(current.bottomLevelDepth <= seabedDepth + 0.01f && current.viewLevelDepth <= current.bottomLevelDepth,
                        place.displayName + "'s bundled levels must lie between the surface and the seabed.");
                }
            }
        }

        private static void ValidateCorruptCache()
        {
            // A point in the open Atlantic that no bundled place shares, so only the saved file can answer.
            const double latitude = 30.0;
            const double longitude = -40.0;
            string path = Path.Combine(RealWorldCurrentLookup.CacheDirectory, RealWorldCurrentLookup.CacheKey(latitude, longitude, 3000.0f, 12.0f) + ".json");
            Check(!File.Exists(path), "The corrupt-cache check needs a point without a saved answer: " + path);
            Directory.CreateDirectory(RealWorldCurrentLookup.CacheDirectory);
            File.WriteAllText(path, "{ not json");
            bool warned = false;
            Application.LogCallback watch = (_, __, type) => { if (type == LogType.Warning) warned = true; };
            Application.logMessageReceived += watch;
            try
            {
                Check(!RealWorldCurrentLookup.TryGetKnown(latitude, longitude, 3000.0f, 12.0f, out _), "A corrupt saved answer must not be used.");
                Check(warned, "A corrupt saved answer must log a warning.");
            }
            finally
            {
                Application.logMessageReceived -= watch;
                File.Delete(path);
            }
        }

        private static RealWorldCurrent Synthetic(Vector2 mean, float springAmplitude, float neapAmplitude)
        {
            RealWorldCurrent current = new RealWorldCurrent
            {
                status = RealWorldCurrentStatus.Available,
                bottomMean = mean,
                viewMean = mean,
                springTide = new Vector2[13],
                neapTide = new Vector2[13]
            };
            for (int hour = 0; hour < 13; hour++)
            {
                // A semi-diurnal tide reversing along the east-west axis.
                float phase = Mathf.Cos(hour * 2.0f * Mathf.PI / 12.42f);
                current.springTide[hour] = new Vector2(springAmplitude * phase, 0.0f);
                current.neapTide[hour] = new Vector2(neapAmplitude * phase, 0.0f);
            }
            return current;
        }

        private static void PlaceDepths(PublicTerrainPlace place, out float seabedDepth, out float viewDepth)
        {
            Check(PublicTerrainDataset.TryFindForPatch(place.latitude, place.longitude, out PublicTerrainDataset dataset),
                place.displayName + " has no bundled depth grid.");
            seabedDepth = dataset.PatchCentreDepth(place.latitude, place.longitude);
            viewDepth = ProceduralTerrainProfile.CameraStartDepth(seabedDepth);
        }

        private static RealWorldCurrent Lookup(double latitude, double longitude, float seabedDepth, float viewDepth)
        {
            RealWorldCurrent current = null;
            IEnumerator lookup = new RealWorldCurrentLookup().Resolve(latitude, longitude, seabedDepth, viewDepth, _ => { }, result => current = result, true);
            try { while (lookup.MoveNext()) System.Threading.Thread.Sleep(10); }
            finally { (lookup as IDisposable)?.Dispose(); }
            Check(current != null, "The real-world current lookup must always complete.");
            return current;
        }

        private static void Check(bool valid, string message)
        {
            if (!valid) throw new InvalidOperationException(message);
        }
    }
}
