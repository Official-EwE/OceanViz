using System;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Last-result cache for deterministic CPU/GPU stages. Exact serialized dependency projections
    /// exclude water, rocks and downstream settings. Cached mutable substrate is copied before use.
    /// Managed storage is capped at 256 MiB; no Unity GPU objects or scene ownership are retained.
    /// </summary>
    internal sealed class ProceduralGenerationCache
    {
        internal sealed class BroadSamples
        {
            public float[,] Heights;
            public float[,] Ridges;
        }

        internal sealed class Slot<T> where T : class
        {
            public string Key;
            public T Value;
            public long Bytes;
            public bool TryGet(string key, out T value)
            {
                value = null;
                if (Key != key || Value == null) return false;
                value = Value;
                return true;
            }
            public void Clear() { Key = null; Value = null; Bytes = 0; }
        }

        public readonly Slot<BroadSamples> Broad = new Slot<BroadSamples>();
        public readonly Slot<ProceduralSubstrateData> Initial = new Slot<ProceduralSubstrateData>();
        public readonly Slot<ProceduralSubstrateData> Runoff = new Slot<ProceduralSubstrateData>();
        public readonly Slot<ProceduralSubstrateData> Final = new Slot<ProceduralSubstrateData>();
        private const long Budget = 256L * 1024 * 1024;
        public long Bytes => Broad.Bytes + Initial.Bytes + Runoff.Bytes + Final.Bytes;

        public void Store<T>(Slot<T> slot, string key, T value, long bytes) where T : class
        {
            Debug.Assert(value != null && bytes >= 0, "A stage cache requires a completed result.");
            slot.Key = key; slot.Value = value; slot.Bytes = bytes;
            if (Bytes <= Budget) return;
            Initial.Clear();
            if (Bytes > Budget) Runoff.Clear();
            if (Bytes > Budget) Broad.Clear();
            if (Bytes > Budget) Final.Clear();
            Debug.Log("[ProceduralGenerationCache] Evicted stage snapshots to keep storage below 256 MiB.");
        }

        public void Snapshot(Slot<ProceduralSubstrateData> slot, string key, ProceduralSubstrateData data)
        {
            long bytes = Size(data);
            if (bytes > Budget)
            {
                slot.Clear();
                Debug.Log("[ProceduralGenerationCache] This quality exceeds the per-snapshot budget; skipping a copy.");
                return;
            }
            Store(slot, key, data.Copy(), bytes);
        }

        public static long Size(ProceduralSubstrateData data)
        {
            return (long)data.Resolution * data.Resolution *
                (22 + 16 * ProceduralSedimentLayers.Count + 16 * data.Materials.Layers.Count);
        }

        [Serializable]
        private sealed class BaseDependencies
        {
            public ProceduralTerrainSource source;
            public string dataset;
            public double latitude, longitude;
            public ProceduralTerrainShape shape;
            public float depth, slope;
            public int direction, seed;
            public bool formation;
            public float width, variance, relief, erosion, gully;
            public SeabedRockType rockType;
            public float currentSpeed;
            public int currentDirection;
            public HydraulicErosionQuality quality;
        }

        public static string BaseKey(ProceduralLocationRequest request)
        {
            BaseDependencies key = new BaseDependencies { source = request.terrainSource, seed = request.seed,
                quality = request.hydraulicErosionQuality, formation = request.formationEnabled };
            if (request.terrainSource == ProceduralTerrainSource.PublicData)
            {
                key.dataset = request.sourceDatasetIdentifier;
                key.latitude = request.sourceLatitude; key.longitude = request.sourceLongitude;
            }
            else
            {
                key.shape = request.terrainShape; key.depth = request.depth;
                key.slope = request.slopeSteepness; key.direction = request.slopeRiseDirectionDegrees;
            }
            if (request.formationEnabled)
            {
                key.width = request.formationFeatureSizeMetres; key.variance = request.formationVariance; key.relief = request.terrainRelief;
                key.erosion = request.terrainErosionStrength; key.gully = request.terrainGullyStrength;
                key.rockType = request.rockType;
                key.currentSpeed = request.currentSpeed;
                key.currentDirection = request.currentDirectionDegrees;
            }
            return JsonUtility.ToJson(key);
        }

        public static string InitialKey(ProceduralLocationRequest request)
        {
            float influence = 0;
            if (request.formationEnabled) influence = request.formationMaterialStrength;
            return BaseKey(request) + ":initial:" + Number(influence) + ":" + Number(request.sedimentSandDepth) +
                ":" + Number(request.sedimentCoarseDepth) + ":" + Number(request.sedimentMudDepth);
        }
        public static string RunoffKey(ProceduralLocationRequest request) => InitialKey(request) + ":runoff:" + Number(request.hydraulicErosionStrength) + ":grain:" + Number(request.sedimentSandGrainSizeMillimetres);
        public static string FinalKey(ProceduralLocationRequest request)
        {
            string key = RunoffKey(request) + ":marine:" + request.marineErosionEnabled;
            if (request.marineErosionEnabled)
                key += ":" + Number(request.currentSpeed) + ":" + request.currentDirectionDegrees +
                    ":" + Number(request.marineCurrentVariationDegrees) +
                    ":" + Number(request.sedimentSandGrainSizeMillimetres) + ":" + Number(request.marineDurationSeconds);
            // Grain size also affects runoff settling even when marine processing is disabled.
            return key;
        }
        private static string Number(float value) => value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
    }
}
