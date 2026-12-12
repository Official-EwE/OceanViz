using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace OceanViz3
{
    public enum RealWorldCurrentStatus
    {
        /// <summary>No lookup was made: a synthetic seabed, or the user set the current by hand.</summary>
        NotQueried = 0,
        /// <summary>Mean flow and tides were found for the nearest ocean model cell.</summary>
        Available = 1,
        /// <summary>The service answered, but its ocean model has no water cell or tide near this point.</summary>
        NoData = 2,
        /// <summary>The service could not be reached or returned an unusable answer. Never saved.</summary>
        Unavailable = 3
    }

    /// <summary>One current as the generator uses it: speed in m/s and the compass bearing it flows towards.</summary>
    public struct CurrentEstimate
    {
        public float speed;
        public float bearingDegrees;

        /// <summary>The bearing as the sliders store it: whole degrees 0-359.</summary>
        public int WholeBearing => ((Mathf.RoundToInt(bearingDegrees) % 360) + 360) % 360;
    }

    /// <summary>
    /// The real-world current at one place, from the Copernicus Marine global ocean model (about 9 km cells):
    /// the 1993-2016 yearly mean flow at two depths (near the seabed and at the camera's start depth) plus
    /// tidal flow sampled hourly over a 13-hour spring-tide window and a 13-hour neap-tide window.
    /// The current for each depth is the yearly mean plus the strongest tidal flow, averaged over the spring and
    /// neap windows (a typical peak), pointing where the spring-tide peak flows. Vectors are (east, north) in m/s.
    /// </summary>
    [Serializable]
    public sealed class RealWorldCurrent
    {
        public int schemaVersion = 1;
        public RealWorldCurrentStatus status;
        public double queryLatitude;
        public double queryLongitude;
        public float seabedDepth;
        public float viewDepth;
        public double cellLatitude;
        public double cellLongitude;
        /// <summary>Distance from the point to the centre of the model cell used.</summary>
        public float cellDistanceKilometres;
        /// <summary>True when the point itself is land in the model, so a neighbouring water cell was used.</summary>
        public bool neighbourCell;
        public float bottomLevelDepth;
        public float viewLevelDepth;
        public Vector2 bottomMean;
        public Vector2 viewMean;
        public string springWindowStartUtc;
        public string neapWindowStartUtc;
        public Vector2[] springTide;
        public Vector2[] neapTide;
        public string meanLayer;
        public string tideLayer;
        public int requestCount;
        public string sourceResponseSha256;
        public string retrievedUtc;
        public string failure;
        public string attribution = "Generated using E.U. Copernicus Marine Service Information: Global Ocean Physics Reanalysis " +
            "(doi:10.48670/moi-00021) and Global Ocean Physics Analysis and Forecast (doi:10.48670/moi-00016).";

        public bool IsAvailable => status == RealWorldCurrentStatus.Available;
        public CurrentEstimate Bottom => Estimate(bottomMean);
        public CurrentEstimate View => Estimate(viewMean);

        /// <summary>The strongest tidal flow, averaged over the spring and neap windows, without the mean flow.</summary>
        public float TypicalTidalPeak => Estimate(Vector2.zero).speed;

        public CurrentEstimate Estimate(Vector2 mean)
        {
            Debug.Assert(IsAvailable, "Only an available real-world current has an estimate.");
            Vector2 springPeak = Peak(mean, springTide);
            Vector2 neapPeak = Peak(mean, neapTide);
            return new CurrentEstimate
            {
                speed = (springPeak.magnitude + neapPeak.magnitude) * 0.5f,
                bearingDegrees = Bearing(springPeak)
            };
        }

        /// <summary>One plain sentence for the sidebar.</summary>
        public string Describe()
        {
            if (status == RealWorldCurrentStatus.Available)
            {
                CurrentEstimate bottom = Bottom;
                CurrentEstimate view = View;
                string place = "";
                if (neighbourCell)
                    place = " This point is land in the model, so the nearest water cell, " + cellDistanceKilometres.ToString("0", CultureInfo.InvariantCulture) + " km away, is used.";
                return "Real-world current near the seabed (" + bottomLevelDepth.ToString("0", CultureInfo.InvariantCulture) + " m): " +
                    Speed(bottom.speed) + " towards " + bottom.WholeBearing + " deg; at camera depth (" +
                    viewLevelDepth.ToString("0", CultureInfo.InvariantCulture) + " m): " + Speed(view.speed) + " towards " + view.WholeBearing +
                    " deg. Yearly mean flow " + Speed(bottomMean.magnitude) + " plus a typical tidal peak of " + Speed(TypicalTidalPeak) +
                    ", averaged over ~9 km." + place;
            }
            if (status == RealWorldCurrentStatus.NoData)
                return "Warning: no real-world current here (" + failure + "). The Current Speed and Direction below are used instead.";
            if (status == RealWorldCurrentStatus.Unavailable)
                return "Warning: the real-world current is unknown, because the Copernicus Marine map service (" + RealWorldCurrentLookup.ServiceHost +
                    ") did not answer. The Current Speed and Direction below are used instead; the rest of the location is not affected. " +
                    "The service may be down, or this computer may be offline or blocked from reaching it. Generate again later to retry. Details: " + failure;
            return "No real-world current lookup was made.";
        }

        public static float Bearing(Vector2 eastNorth)
        {
            float degrees = Mathf.Atan2(eastNorth.x, eastNorth.y) * Mathf.Rad2Deg;
            if (degrees < 0.0f) degrees += 360.0f;
            return degrees;
        }

        private static Vector2 Peak(Vector2 mean, Vector2[] tide)
        {
            Debug.Assert(tide != null && tide.Length > 0, "An available real-world current requires tide samples.");
            Vector2 peak = mean + tide[0];
            foreach (Vector2 sample in tide)
                if ((mean + sample).sqrMagnitude > peak.sqrMagnitude) peak = mean + sample;
            return peak;
        }

        private static string Speed(float metresPerSecond) => metresPerSecond.ToString("0.00", CultureInfo.InvariantCulture) + " m/s";
    }

    /// <summary>
    /// Looks up the real-world current at a WGS84 point: bundled preset answers and saved answers first, then about
    /// 100 small point queries to the Copernicus Marine map service (WMTS GetFeatureInfo), which needs no account.
    /// Points are rounded to 0.01 degrees (about 1 km), far finer than the ~9 km model cells, so nearby patches share one
    /// saved answer. When the point itself is land in the model, the nearest of the 8 neighbouring cells with water is used.
    /// A missing current never stops generation: the result carries the reason, a warning is logged, and the
    /// manual Current Speed and Direction are used.
    /// </summary>
    public sealed class RealWorldCurrentLookup
    {
        /// <summary>Named in the warning shown when the service does not answer, so users know what to check.</summary>
        public const string ServiceHost = "wmts.marine.copernicus.eu";
        private const string Service = "https://" + ServiceHost + "/teroWmts/?service=WMTS&request=GetFeatureInfo&INFOFORMAT=application/json&tilematrixset=EPSG:4326";
        // Layer names carry the product version; Copernicus retires old versions after updates.
        public const string MeanLayer = "GLOBAL_MULTIYEAR_PHY_001_030/cmems_mod_glo_phy_my_0.083deg-climatology_P1M-m_202311";
        public const string TideLayer = "GLOBAL_ANALYSISFORECAST_PHY_001_024/cmems_mod_glo_phy_anfc_merged-uv_PT1H-i_202211";
        private const double CellDegrees = 1.0 / 12.0;
        // Spring tides follow the new moon of 2024-01-11 by about a day; neap tides follow the first quarter of 2024-01-18.
        private static readonly DateTime SpringWindowStart = new DateTime(2024, 1, 12, 18, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime NeapWindowStart = new DateTime(2024, 1, 19, 18, 0, 0, DateTimeKind.Utc);
        private const int TideHours = 13;
        private const int TileZoom = 10;
        private const int ParallelRequests = 4;
        private const int TimeoutSeconds = 20;
        private const int MaximumResponseBytes = 64 * 1024;
        private const string BundledFileName = "current.json";
        /// <summary>The model's depth levels in metres (the service rounds a requested level to the nearest one).</summary>
        public static readonly float[] LevelDepths =
        {
            0.494025f, 1.541375f, 2.645669f, 3.819495f, 5.078224f, 6.440614f, 7.929560f, 9.572997f, 11.405000f, 13.467140f,
            15.810070f, 18.495560f, 21.598820f, 25.211410f, 29.444730f, 34.434150f, 40.344050f, 47.373690f, 55.764290f, 65.807270f,
            77.853850f, 92.326070f, 109.729300f, 130.666000f, 155.850700f, 186.125600f, 222.475200f, 266.040300f, 318.127400f, 380.213000f,
            453.937700f, 541.088900f, 643.566800f, 763.333100f, 902.339300f, 1062.440000f, 1245.291000f, 1452.251000f, 1684.284000f, 1941.893000f,
            2225.078000f, 2533.336000f, 2865.703000f, 3220.820000f, 3597.032000f, 3992.484000f, 4405.224000f, 4833.291000f, 5274.784000f, 5727.917000f
        };
        private static readonly Dictionary<string, RealWorldCurrent> known = new Dictionary<string, RealWorldCurrent>();
        private readonly PublicDataRequest[] requests = { new PublicDataRequest(), new PublicDataRequest(), new PublicDataRequest(), new PublicDataRequest() };
        private int requestCount;
        private readonly StringBuilder responseHashes = new StringBuilder();

        private struct Sample
        {
            public bool hasValue;
            public double value;
            public double latitude;
            public double longitude;
        }

        public static string CacheDirectory => Path.Combine(Application.persistentDataPath, "PublicCurrentCache", "v1");

        /// <summary>The answer shipped with a bundled place, so presets have their current offline.
        /// Tools > OceanViz > Refresh Bundled Real-World Currents writes these files.</summary>
        public static string BundledPath(PublicTerrainPlace place)
        {
            return Path.Combine(Application.streamingAssetsPath, "PublicLocations", place.directory, BundledFileName);
        }

        /// <summary>The deepest model level at or above the seabed, where a near-bottom current is looked for first.</summary>
        public static int SeabedLevel(float seabedDepth)
        {
            int level = 0;
            for (int index = 0; index < LevelDepths.Length; index++)
                if (LevelDepths[index] <= seabedDepth) level = index;
            return level;
        }

        /// <summary>The model level nearest a depth, never below the seabed level.</summary>
        public static int ViewLevel(float viewDepth, float seabedDepth)
        {
            int nearest = 0;
            for (int index = 1; index < LevelDepths.Length; index++)
                if (Mathf.Abs(LevelDepths[index] - viewDepth) < Mathf.Abs(LevelDepths[nearest] - viewDepth)) nearest = index;
            return Mathf.Min(nearest, SeabedLevel(seabedDepth));
        }

        /// <summary>The answer for this point and these depths if it is bundled, saved or already looked up this session. No network.</summary>
        public static bool TryGetKnown(double latitude, double longitude, float seabedDepth, float viewDepth, out RealWorldCurrent current)
        {
            Debug.Assert(PublicTerrainCoordinates.IsValid(latitude, longitude), "A real-world current needs valid coordinates.");
            string key = CacheKey(latitude, longitude, seabedDepth, viewDepth);
            if (known.TryGetValue(key, out current)) return true;
            foreach (PublicTerrainPlace place in PublicTerrainPlaces.All)
            {
                if (CacheKey(place.latitude, place.longitude, seabedDepth, viewDepth) != key) continue;
                if (TryRead(BundledPath(place), out current) &&
                    CacheKey(current.queryLatitude, current.queryLongitude, current.seabedDepth, current.viewDepth) == key)
                {
                    known[key] = current;
                    return true;
                }
            }
            if (TryRead(Path.Combine(CacheDirectory, key + ".json"), out current))
            {
                known[key] = current;
                return true;
            }
            current = null;
            return false;
        }

        public void Cancel()
        {
            foreach (PublicDataRequest request in requests) request.Cancel();
        }

        /// <summary>Always completes with a result; a failed lookup has status Unavailable and is retried next time.
        /// With <paramref name="refresh"/> the service is asked even when an answer is already bundled or saved.</summary>
        public IEnumerator Resolve(double latitude, double longitude, float seabedDepth, float viewDepth,
            Action<string> progress, Action<RealWorldCurrent> completed, bool refresh = false)
        {
            Debug.Assert(progress != null && completed != null, "A real-world current lookup requires progress and completion callbacks.");
            Debug.Assert(seabedDepth > 0.0f && viewDepth > 0.0f, "A real-world current lookup requires positive depths.");
            if (!refresh && TryGetKnown(latitude, longitude, seabedDepth, viewDepth, out RealWorldCurrent saved) &&
                saved.status != RealWorldCurrentStatus.Unavailable)
            {
                completed(saved);
                yield break;
            }
            RealWorldCurrent current = new RealWorldCurrent
            {
                queryLatitude = Rounded(latitude),
                queryLongitude = Rounded(longitude),
                seabedDepth = seabedDepth,
                viewDepth = viewDepth,
                meanLayer = MeanLayer,
                tideLayer = TideLayer,
                springWindowStartUtc = IsoTime(SpringWindowStart),
                neapWindowStartUtc = IsoTime(NeapWindowStart)
            };
            requestCount = 0;
            responseHashes.Clear();
            IEnumerator download = Download(current, progress);
            try
            {
                bool more = true;
                while (more)
                {
                    try { more = download.MoveNext(); }
                    catch (Exception exception) when (exception is IOException || exception is InvalidDataException || exception is JsonException)
                    {
                        current.status = RealWorldCurrentStatus.Unavailable;
                        current.failure = exception.Message;
                        more = false;
                    }
                    if (more) yield return download.Current;
                }
            }
            finally { (download as IDisposable)?.Dispose(); }

            current.requestCount = requestCount;
            if (current.status != RealWorldCurrentStatus.Unavailable)
            {
                current.sourceResponseSha256 = PublicTerrainCache.Hash(Encoding.UTF8.GetBytes(responseHashes.ToString()));
                current.retrievedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            }
            string key = CacheKey(latitude, longitude, seabedDepth, viewDepth);
            known[key] = current;
            if (current.status == RealWorldCurrentStatus.Available)
            {
                Debug.Log("[RealWorldCurrentLookup] " + current.Describe() + " (" + requestCount + " requests)");
                Save(key, current);
            }
            else
            {
                Debug.LogWarning("[RealWorldCurrentLookup] " + current.Describe());
                if (current.status == RealWorldCurrentStatus.NoData) Save(key, current);
            }
            completed(current);
        }

        /// <summary>Fills the current, or sets NoData; a failed request throws.</summary>
        private IEnumerator Download(RealWorldCurrent current, Action<string> progress)
        {
            // 1. Find the model cell: the point itself, or the nearest neighbouring cell with water.
            Sample[] probe = new Sample[1];
            IEnumerator step = FetchAll(new[] { MeanUrl("uo", current.queryLatitude, current.queryLongitude, 1, 0) },
                "Finding the ocean model cell", progress, probe);
            while (step.MoveNext()) yield return step.Current;
            Sample cell = probe[0];
            if (!cell.hasValue)
            {
                string[] neighbourUrls = new string[8];
                int slot = 0;
                for (int row = -1; row <= 1; row++)
                    for (int column = -1; column <= 1; column++)
                    {
                        if (row == 0 && column == 0) continue;
                        neighbourUrls[slot++] = MeanUrl("uo", cell.latitude + row * CellDegrees, cell.longitude + column * CellDegrees, 1, 0);
                    }
                Sample[] neighbours = new Sample[8];
                step = FetchAll(neighbourUrls, "Looking for nearby ocean model water", progress, neighbours);
                while (step.MoveNext()) yield return step.Current;
                float best = float.PositiveInfinity;
                foreach (Sample neighbour in neighbours)
                {
                    if (!neighbour.hasValue) continue;
                    float distance = Distance(current.queryLatitude, current.queryLongitude, neighbour.latitude, neighbour.longitude);
                    if (distance < best)
                    {
                        best = distance;
                        cell = neighbour;
                    }
                }
                current.neighbourCell = true;
                if (!cell.hasValue)
                {
                    current.status = RealWorldCurrentStatus.NoData;
                    current.failure = "the ocean model has no water within about 10 km, which is common right at the coast";
                    yield break;
                }
            }
            current.cellLatitude = cell.latitude;
            current.cellLongitude = cell.longitude;
            current.cellDistanceKilometres = Distance(current.queryLatitude, current.queryLongitude, cell.latitude, cell.longitude) / 1000.0f;

            // 2. The model's seabed is smoother than the real one, so walk up from the real seabed depth until a level has water.
            int bottomLevel = SeabedLevel(current.seabedDepth);
            while (true)
            {
                Sample[] level = new Sample[1];
                step = FetchAll(new[] { MeanUrl("uo", cell.latitude, cell.longitude, 1, bottomLevel) }, "Finding the model's seabed", progress, level);
                while (step.MoveNext()) yield return step.Current;
                if (level[0].hasValue || bottomLevel == 0) break;
                bottomLevel--;
            }
            int viewLevel = Mathf.Min(ViewLevel(current.viewDepth, current.seabedDepth), bottomLevel);
            current.bottomLevelDepth = LevelDepths[bottomLevel];
            current.viewLevelDepth = LevelDepths[viewLevel];

            // 3. Yearly mean flow: the average of the 12 monthly climatology values at each level.
            List<int> levels = new List<int> { bottomLevel };
            if (viewLevel != bottomLevel) levels.Add(viewLevel);
            List<string> meanUrls = new List<string>();
            foreach (int level in levels)
                for (int month = 1; month <= 12; month++)
                {
                    meanUrls.Add(MeanUrl("uo", cell.latitude, cell.longitude, month, level));
                    meanUrls.Add(MeanUrl("vo", cell.latitude, cell.longitude, month, level));
                }
            Sample[] means = new Sample[meanUrls.Count];
            step = FetchAll(meanUrls, "Downloading the yearly mean current", progress, means);
            while (step.MoveNext()) yield return step.Current;
            Vector2[] levelMeans = new Vector2[levels.Count];
            for (int index = 0; index < means.Length; index++)
            {
                if (!means[index].hasValue)
                    throw new InvalidDataException("the yearly mean current is incomplete at " + LevelDepths[levels[index / 24]].ToString("0", CultureInfo.InvariantCulture) + " m");
                if (index % 2 == 0) levelMeans[index / 24].x += (float)means[index].value / 12.0f;
                else levelMeans[index / 24].y += (float)means[index].value / 12.0f;
            }
            current.bottomMean = levelMeans[0];
            current.viewMean = levelMeans[levels.Count - 1];

            // 4. Tidal flow over a spring and a neap window. The tide layer is one surface value for the whole water column.
            List<string> tideUrls = new List<string>();
            foreach (DateTime start in new[] { SpringWindowStart, NeapWindowStart })
                for (int hour = 0; hour < TideHours; hour++)
                {
                    tideUrls.Add(TideUrl("utide", cell.latitude, cell.longitude, start.AddHours(hour)));
                    tideUrls.Add(TideUrl("vtide", cell.latitude, cell.longitude, start.AddHours(hour)));
                }
            Sample[] tides = new Sample[tideUrls.Count];
            step = FetchAll(tideUrls, "Downloading tidal currents", progress, tides);
            while (step.MoveNext()) yield return step.Current;
            current.springTide = new Vector2[TideHours];
            current.neapTide = new Vector2[TideHours];
            for (int index = 0; index < tides.Length; index += 2)
            {
                if (!tides[index].hasValue || !tides[index + 1].hasValue)
                {
                    current.status = RealWorldCurrentStatus.NoData;
                    current.failure = "the tide model has no value at this ocean model cell";
                    yield break;
                }
                Vector2 tide = new Vector2((float)tides[index].value, (float)tides[index + 1].value);
                int hour = (index / 2) % TideHours;
                if (index / 2 < TideHours) current.springTide[hour] = tide;
                else current.neapTide[hour] = tide;
            }
            current.status = RealWorldCurrentStatus.Available;
        }

        /// <summary>Runs up to four requests at once; a failed request throws and stops the rest.</summary>
        private IEnumerator FetchAll(IList<string> urls, string label, Action<string> progress, Sample[] results)
        {
            Debug.Assert(results.Length == urls.Count, "Every request needs a result slot.");
            IEnumerator[] active = new IEnumerator[ParallelRequests];
            int next = 0;
            int done = 0;
            try
            {
                while (done < urls.Count)
                {
                    for (int slot = 0; slot < ParallelRequests; slot++)
                    {
                        if (active[slot] == null && next < urls.Count)
                        {
                            int index = next++;
                            requestCount++;
                            active[slot] = requests[slot].Fetch(urls[index], label, TimeoutSeconds, MaximumResponseBytes, (_, __) => { },
                                bytes =>
                                {
                                    responseHashes.Append(PublicTerrainCache.Hash(bytes));
                                    results[index] = Parse(Encoding.UTF8.GetString(bytes));
                                });
                        }
                        if (active[slot] == null) continue;
                        if (active[slot].MoveNext()) continue;
                        (active[slot] as IDisposable)?.Dispose();
                        active[slot] = null;
                        done++;
                    }
                    progress(label + " (" + done + "/" + urls.Count + ")");
                    if (done < urls.Count) yield return null;
                }
            }
            finally
            {
                foreach (IEnumerator request in active) (request as IDisposable)?.Dispose();
            }
        }

        /// <summary>Reads one GetFeatureInfo answer: the model cell's centre and its value, or no value over land.</summary>
        private static Sample Parse(string json)
        {
            // The service reports a rejected request (for example a retired layer) as an XML exception report.
            if (!json.TrimStart().StartsWith("{", StringComparison.Ordinal))
                throw new InvalidDataException("the service reported an error instead of a current value: " + Shortened(json));
            JObject root = JObject.Parse(json);
            JArray features = root["features"] as JArray;
            if (features == null || features.Count == 0) throw new InvalidDataException("the service answer has no feature");
            JObject properties = features[0]["properties"] as JObject;
            if (properties == null || properties["lat"] == null || properties["lon"] == null)
                throw new InvalidDataException("the service answer has no model cell position");
            Sample sample = new Sample
            {
                latitude = properties["lat"].Value<double>(),
                longitude = properties["lon"].Value<double>()
            };
            JToken value = properties["value"];
            if (value != null && (value.Type == JTokenType.Float || value.Type == JTokenType.Integer))
            {
                sample.value = value.Value<double>();
                sample.hasValue = !double.IsNaN(sample.value);
            }
            return sample;
        }

        private static string MeanUrl(string variable, double latitude, double longitude, int month, int level)
        {
            return Url(MeanLayer + "/" + variable, latitude, longitude) +
                "&elevation=-" + LevelDepths[level].ToString("0.######", CultureInfo.InvariantCulture) +
                "&time=2004-" + month.ToString("00", CultureInfo.InvariantCulture) + "-01T00:00:00Z";
        }

        private static string TideUrl(string variable, double latitude, double longitude, DateTime time)
        {
            return Url(TideLayer + "/" + variable, latitude, longitude) + "&time=" + IsoTime(time);
        }

        /// <summary>A point query names the map tile and the pixel inside it; EPSG:4326 tiles are equal-angle squares.</summary>
        private static string Url(string layer, double latitude, double longitude)
        {
            double tileDegrees = 180.0 / (1 << TileZoom);
            double column = (longitude + 180.0) / tileDegrees;
            double row = (90.0 - latitude) / tileDegrees;
            int tileColumn = (int)Math.Floor(column);
            int tileRow = (int)Math.Floor(row);
            int pixelX = Mathf.Clamp((int)Math.Floor((column - tileColumn) * 256.0), 0, 255);
            int pixelY = Mathf.Clamp((int)Math.Floor((row - tileRow) * 256.0), 0, 255);
            return Service + "&layer=" + Uri.EscapeDataString(layer) + "&tilematrix=" + TileZoom + "&tilerow=" + tileRow + "&tilecol=" + tileColumn +
                "&i=" + pixelX + "&j=" + pixelY;
        }

        private static float Distance(double latitudeA, double longitudeA, double latitudeB, double longitudeB)
        {
            Vector2 metres = PublicTerrainCoordinates.ToLocalMetres(latitudeB, longitudeB, latitudeA, longitudeA);
            return metres.magnitude;
        }

        private static bool TryRead(string path, out RealWorldCurrent current)
        {
            current = null;
            if (!File.Exists(path)) return false; // Most points have no bundled or saved answer yet.
            try
            {
                current = JsonUtility.FromJson<RealWorldCurrent>(File.ReadAllText(path));
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is ArgumentException)
            {
                Debug.LogWarning("[RealWorldCurrentLookup] Cannot read saved current '" + path + "': " + exception.Message + " It will be looked up again.");
                return false;
            }
            bool usable = current != null && current.schemaVersion == 1 && (current.status == RealWorldCurrentStatus.NoData ||
                (current.status == RealWorldCurrentStatus.Available && current.springTide != null && current.springTide.Length == TideHours &&
                 current.neapTide != null && current.neapTide.Length == TideHours));
            if (!usable)
            {
                Debug.LogWarning("[RealWorldCurrentLookup] Saved current '" + path + "' is not usable. It will be looked up again.");
                current = null;
                return false;
            }
            return true;
        }

        private static void Save(string key, RealWorldCurrent current)
        {
            try
            {
                Directory.CreateDirectory(CacheDirectory);
                File.WriteAllText(Path.Combine(CacheDirectory, key + ".json"), JsonUtility.ToJson(current, true));
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                // The in-memory answer still serves this session.
                Debug.LogWarning("[RealWorldCurrentLookup] Lookup succeeded, but saving it for offline reuse failed: " + exception.Message);
            }
        }

        private static string Shortened(string text)
        {
            string line = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (line.Length > 200) line = line.Substring(0, 200) + "...";
            return line;
        }

        private static double Rounded(double degrees) => Math.Round(degrees, 2, MidpointRounding.AwayFromZero);

        private static string IsoTime(DateTime time) => time.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        /// <summary>Saved answers are per rounded point and per pair of depth levels, so a different seabed or camera depth asks again.</summary>
        public static string CacheKey(double latitude, double longitude, float seabedDepth, float viewDepth)
        {
            return Rounded(latitude).ToString("F2", CultureInfo.InvariantCulture) + "_" + Rounded(longitude).ToString("F2", CultureInfo.InvariantCulture) +
                "_b" + SeabedLevel(seabedDepth) + "_v" + ViewLevel(viewDepth, seabedDepth);
        }
    }
}
