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
    /// <summary>
    /// Rock families the procedural seabed can show. Each has its own rock terrain layer in
    /// ProceduralTerrainMaterials; Generic is the look used when no rock type is known.
    /// Values are stable: they index the palette and are exported as bedrock type IDs.
    /// </summary>
    public enum SeabedRockType
    {
        Generic = 0,
        Granite = 1,
        Basalt = 2,
        Limestone = 3,
        Sandstone = 4,
        Mudstone = 5
    }

    /// <summary>How the rock family was found. Values are stable: they are saved and exported.</summary>
    public enum SeabedGeologyStatus
    {
        /// <summary>No lookup was made: a synthetic seabed, or the user chose the rock type.</summary>
        NotQueried = 0,
        /// <summary>The map entry at the point names a rock of one of the rock families, as its first or second lithology.</summary>
        Mapped = 1,
        /// <summary>The map has an entry here that names no rock family, and no rock is mapped nearby.</summary>
        Unspecific = 2,
        /// <summary>The map has no entry here, and no rock is mapped nearby.</summary>
        NotMapped = 3,
        /// <summary>The service could not be reached or returned an unusable answer. Never saved.</summary>
        Unavailable = 4,
        /// <summary>Nothing usable at the point; the rock comes from the nearest map entry naming one, within the search distance.</summary>
        Estimated = 5
    }

    /// <summary>One polygon of the pre-Quaternary lithology map: a national map's description of the rock there.</summary>
    [Serializable]
    public sealed class SeabedGeologyMapEntry
    {
        /// <summary>False when the map has no polygon here; the other fields are then empty.</summary>
        public bool found;
        public string lithology1 = "";
        public string lithology2 = "";
        public string nation = "";
        public string copyright = "";
        public string reference = "";
        /// <summary>Scale number of the source map (250000 for 1:250,000); 0 when the map does not say.</summary>
        public double mapScale;

        /// <summary>The rock family the entry names: the first lithology, or the second when the first names none
        /// (for example "rock" followed by "sandstone").</summary>
        public bool TryRock(out SeabedRockType rockType, out string term)
        {
            Debug.Assert(found, "Only a found map entry can name a rock.");
            term = lithology1;
            if (SeabedGeologyLookup.TryClassify(lithology1, out rockType)) return true;
            term = lithology2;
            if (SeabedGeologyLookup.TryClassify(lithology2, out rockType)) return true;
            term = "";
            return false;
        }

        /// <summary>The map's own words for this entry, used in explanations.</summary>
        public string Named()
        {
            if (SeabedGeologyLookup.HasText(lithology1)) return lithology1;
            return "no rock named";
        }

        /// <summary>" (France, 1:1,000,000 map)", or empty when the map gives neither.</summary>
        public string Origin()
        {
            string origin = "";
            if (SeabedGeologyLookup.HasText(nation) && nation != "-") origin = nation;
            if (mapScale > 0)
            {
                if (origin.Length > 0) origin += ", ";
                origin += "1:" + mapScale.ToString("N0", CultureInfo.InvariantCulture) + " map";
            }
            if (origin.Length > 0) origin = " (" + origin + ")";
            return origin;
        }
    }

    /// <summary>
    /// What the EMODnet Geology pre-Quaternary lithology map says about one seabed point, and the rock
    /// family chosen from it. Mapped is a real map answer, Estimated borrows the nearest mapped rock, and
    /// everything else falls back to Generic rock. Describe says which, and why.
    /// </summary>
    [Serializable]
    public sealed class SeabedGeology
    {
        public const int CurrentSchemaVersion = 2;
        public int schemaVersion = CurrentSchemaVersion;
        public SeabedGeologyStatus status;
        public SeabedRockType rockType;
        /// <summary>The map term that decided the rock family; empty when none did.</summary>
        public string rockLithology = "";
        public SeabedGeologyMapEntry atPoint = new SeabedGeologyMapEntry();
        /// <summary>The nearest entry naming a rock, searched only when the point names none.</summary>
        public SeabedGeologyMapEntry nearby = new SeabedGeologyMapEntry();
        /// <summary>The search distance within which <see cref="nearby"/> was found, in kilometres.</summary>
        public double nearbyWithinKm;
        public double queryLatitude;
        public double queryLongitude;
        public string sourceUrl;
        public string nearbySourceUrl;
        public string sourceResponseSha256;
        public string retrievedUtc;
        public string failure;
        public string attribution = "EMODnet Geology seabed geology, pre-Quaternary lithology (compiled by BGR from national geological surveys).";

        /// <summary>True when the rock look follows the map, at the point or nearby, rather than a fallback.</summary>
        public bool UsesMappedRock => status == SeabedGeologyStatus.Mapped || status == SeabedGeologyStatus.Estimated;

        /// <summary>One plain sentence for the sidebar and the map popup. Its opening words say whether the rock is a
        /// real map answer, an estimate from nearby, or a fallback.</summary>
        public string Describe()
        {
            string rock = SeabedGeologyLookup.DisplayName(rockType);
            if (status == SeabedGeologyStatus.Mapped)
            {
                string listed = "";
                if (rockLithology != atPoint.lithology1) listed = ", listed after '" + atPoint.Named() + "'";
                return "Mapped seabed rock: " + rockLithology + listed + atPoint.Origin() + " - using " + rock + " rock.";
            }
            if (status == SeabedGeologyStatus.Estimated)
            {
                return "Estimate: " + AtPointSentence() + " The nearest mapped rock, within about " + Kilometres(nearbyWithinKm) + ", is " +
                    rockLithology + nearby.Origin() + " - using " + rock + " rock.";
            }
            if (status == SeabedGeologyStatus.Unspecific || status == SeabedGeologyStatus.NotMapped)
            {
                return "No mapped rock: " + AtPointSentence() + " No rock is mapped within " + Kilometres(SeabedGeologyLookup.NearbySearchKm) +
                    " either - using Generic rock.";
            }
            if (status == SeabedGeologyStatus.Unavailable)
                return "Warning: the real seabed rock here is unknown, because the EMODnet Geology map service (" + SeabedGeologyLookup.ServiceHost +
                    ") did not answer. Generic rock is used instead; the rest of the location is not affected. " +
                    "The service may be down, or this computer may be offline or blocked from reaching it. " +
                    "Generate again later to retry, or choose a Rock Type yourself. Details: " + failure;
            return "No seabed geology lookup was made.";
        }

        private string AtPointSentence()
        {
            if (!atPoint.found) return "the seabed geology map has no entry here.";
            if (SeabedGeologyLookup.IsLooseSediment(atPoint.lithology1))
                return "the seabed geology map shows loose sediment ('" + atPoint.lithology1 + "') here, not hard rock.";
            return "the seabed geology map names no specific rock here ('" + atPoint.Named() + "').";
        }

        private static string Kilometres(double kilometres)
        {
            return kilometres.ToString("0.#", CultureInfo.InvariantCulture) + " km";
        }
    }

    /// <summary>
    /// Looks up the mapped rock at a WGS84 point: bundled preset answers and saved answers first, then small
    /// requests to EMODnet Geology's own WFS service, which also serves the seabed substrate. Points are rounded
    /// to 0.01 degrees (about 1 km), far finer than the 1:200,000 to 1:5,000,000 source maps, so nearby patches
    /// share one saved answer. When the map entry at the point names no rock, the nearest entry naming one within
    /// <see cref="NearbySearchKm"/> is used as an estimate. Rock type only changes the seabed's look, so a missing
    /// map entry or an unreachable service never stops generation: the result carries the reason, a warning is
    /// logged, and Generic rock is used.
    /// </summary>
    public sealed class SeabedGeologyLookup
    {
        /// <summary>Named in the warning shown when the service does not answer, so users know what to check.</summary>
        public const string ServiceHost = "drive.emodnet-geology.eu";
        private const string Service = "https://" + ServiceHost + "/geoserver/bgr/wfs?";
        private const string LithologyLayer = "bgr:pre_quaternary_lithology";
        private const string Properties = "lithology1,lithology2,nation,scale,copyright,reference";
        private const int TimeoutSeconds = 15;
        private const int MaximumResponseBytes = 256 * 1024;
        private const string BundledFileName = "geology.json";
        private const double WebMercatorRadius = 6378137.0;
        /// <summary>Growing search distances for the nearest mapped rock, in kilometres. Further than 10 km the
        /// estimate says more about the region than about the patch.</summary>
        private static readonly double[] NearbyRadiiKm = { 2, 5, 10 };
        public static double NearbySearchKm => NearbyRadiiKm[NearbyRadiiKm.Length - 1];
        private static readonly Dictionary<string, SeabedGeology> known = new Dictionary<string, SeabedGeology>();
        private static readonly Dictionary<string, SeabedRockType> rockTypes = CreateRockTypes();
        /// <summary>Terms for loose, unconsolidated material: there may be no hard rock at such a point at all.</summary>
        private static readonly HashSet<string> looseSedimentTerms = new HashSet<string>
        {
            "sedimentary material", "clastic sedimentary material", "clastic sediment", "sand", "silt", "mud", "clay", "gravel", "ooze",
            "calcareous carbonate sedimentary material", "calcareous carbonate sediment", "impure calcareous carbonate sediment",
            "carbonate sediment", "dolomitic sediment", "impure carbonate sediment", "gravel size sediment", "mud size sediment",
            "biogenic sediment", "iron rich sedimentary material", "pyroclastic material"
        };
        /// <summary>Terms that name a material too broadly to choose a rock family.</summary>
        private static readonly HashSet<string> vagueTerms = new HashSet<string>
        {
            "compound material", "rock", "sedimentary rock", "metamorphic rock", "igneous material", "igneous rock", "carbonate",
            "non-clastic siliceous sedimentary rock", "biogenic silica sedimentary rock", "n/a"
        };
        private readonly PublicDataRequest request = new PublicDataRequest();

        public static string CacheDirectory => Path.Combine(Application.persistentDataPath, "PublicGeologyCache", "v" + SeabedGeology.CurrentSchemaVersion);

        /// <summary>The answer shipped with a bundled place, so presets show their mapped rock offline.
        /// Tools > OceanViz > Refresh Bundled Seabed Geology writes these files.</summary>
        public static string BundledPath(PublicTerrainPlace place)
        {
            return Path.Combine(Application.streamingAssetsPath, "PublicLocations", place.directory, BundledFileName);
        }

        public static string DisplayName(SeabedRockType rockType)
        {
            if (rockType == SeabedRockType.Limestone) return "Limestone & Chalk";
            if (rockType == SeabedRockType.Mudstone) return "Mudstone & Shale";
            return rockType.ToString();
        }

        public static bool HasText(string value)
        {
            return !string.IsNullOrWhiteSpace(value) && !string.Equals(value.Trim(), "null", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The rock family for one map term. False for empty terms, loose sediment, vague materials and unknown terms.</summary>
        public static bool TryClassify(string lithology, out SeabedRockType rockType)
        {
            rockType = SeabedRockType.Generic;
            if (!HasText(lithology)) return false;
            string term = lithology.Trim().ToLowerInvariant();
            if (rockTypes.TryGetValue(term, out rockType)) return true;
            if (!looseSedimentTerms.Contains(term) && !vagueTerms.Contains(term))
                Debug.LogWarning("[SeabedGeologyLookup] Unknown lithology term '" + lithology + "'; it names no rock family. Add it to the term tables.");
            return false;
        }

        public static bool IsLooseSediment(string lithology)
        {
            return HasText(lithology) && looseSedimentTerms.Contains(lithology.Trim().ToLowerInvariant());
        }

        /// <summary>The answer for this point if it is bundled, saved or already looked up this session. No network.</summary>
        public static bool TryGetKnown(double latitude, double longitude, out SeabedGeology geology)
        {
            Debug.Assert(PublicTerrainCoordinates.IsValid(latitude, longitude), "Seabed geology needs valid coordinates.");
            string key = Key(latitude, longitude);
            if (known.TryGetValue(key, out geology)) return true;
            foreach (PublicTerrainPlace place in PublicTerrainPlaces.All)
            {
                if (Key(place.latitude, place.longitude) != key) continue;
                if (TryRead(BundledPath(place), out geology))
                {
                    known[key] = geology;
                    return true;
                }
            }
            if (TryRead(Path.Combine(CacheDirectory, key + ".json"), out geology))
            {
                known[key] = geology;
                return true;
            }
            return false;
        }

        public void Cancel()
        {
            request.Cancel();
        }

        /// <summary>Always completes with a result; a failed lookup has status Unavailable and is retried next time.
        /// With <paramref name="refresh"/> the service is asked even when an answer is already bundled or saved.</summary>
        public IEnumerator Resolve(double latitude, double longitude, Action<string> progress, Action<SeabedGeology> completed, bool refresh = false)
        {
            Debug.Assert(progress != null && completed != null, "A seabed geology lookup requires progress and completion callbacks.");
            if (!refresh && TryGetKnown(latitude, longitude, out SeabedGeology saved) && saved.status != SeabedGeologyStatus.Unavailable)
            {
                completed(saved);
                yield break;
            }
            double queryLatitude = Rounded(latitude);
            double queryLongitude = Rounded(longitude);
            string pointUrl = Url(PointFilter(queryLatitude, queryLongitude));
            string nearbyUrl = null;
            List<SeabedGeologyMapEntry> pointEntries = null;
            List<SeabedGeologyMapEntry> nearbyEntries = new List<SeabedGeologyMapEntry>();
            double nearbyWithinKm = 0;
            List<byte> responses = new List<byte>();
            Query query = new Query();

            IEnumerator point = Run(pointUrl, "Checking seabed geology", progress, query);
            while (point.MoveNext()) yield return point.Current;
            if (query.failure == null)
            {
                responses.AddRange(query.response);
                pointEntries = query.entries;
                if (!MostDetailed(pointEntries, true).found)
                {
                    foreach (double radius in NearbyRadiiKm)
                    {
                        string url = Url(NearbyFilter(queryLatitude, queryLongitude, radius));
                        IEnumerator search = Run(url, "Looking for mapped seabed rock within " + radius + " km", progress, query);
                        while (search.MoveNext()) yield return search.Current;
                        if (query.failure != null) break;
                        responses.AddRange(query.response);
                        if (!MostDetailed(query.entries, true).found) continue; // Nothing naming a rock yet; search further out.
                        nearbyEntries = query.entries;
                        nearbyWithinKm = radius;
                        nearbyUrl = url;
                        break;
                    }
                }
            }

            SeabedGeology geology;
            if (query.failure != null)
            {
                // A partial answer is not kept: the next lookup asks again from the start.
                geology = new SeabedGeology { status = SeabedGeologyStatus.Unavailable, failure = query.failure };
            }
            else
            {
                geology = Interpret(pointEntries, nearbyEntries, nearbyWithinKm);
                geology.nearbySourceUrl = nearbyUrl;
                geology.sourceResponseSha256 = PublicTerrainCache.Hash(responses.ToArray());
                geology.retrievedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            }
            geology.queryLatitude = queryLatitude;
            geology.queryLongitude = queryLongitude;
            geology.sourceUrl = pointUrl;
            string key = Key(latitude, longitude);
            known[key] = geology;
            if (geology.status == SeabedGeologyStatus.Unavailable)
                Debug.LogWarning("[SeabedGeologyLookup] " + geology.Describe());
            else
            {
                if (!geology.UsesMappedRock) Debug.LogWarning("[SeabedGeologyLookup] " + geology.Describe());
                Save(key, geology);
            }
            completed(geology);
        }

        /// <summary>The outcome of one service request: parsed entries, or the reason it failed.</summary>
        private sealed class Query
        {
            public byte[] response;
            public List<SeabedGeologyMapEntry> entries;
            public string failure;
        }

        private IEnumerator Run(string url, string label, Action<string> progress, Query query)
        {
            query.response = null;
            query.entries = null;
            query.failure = null;
            IEnumerator fetch = request.Fetch(url, label, TimeoutSeconds, MaximumResponseBytes,
                (_, message) => progress(message), bytes => query.response = bytes);
            try
            {
                bool more = true;
                while (more)
                {
                    try { more = fetch.MoveNext(); }
                    catch (Exception exception) when (exception is IOException || exception is InvalidDataException)
                    {
                        query.failure = exception.Message;
                        more = false;
                    }
                    if (more) yield return fetch.Current;
                }
            }
            finally { (fetch as IDisposable)?.Dispose(); }
            if (query.failure != null) yield break;
            try { query.entries = ParseEntries(Encoding.UTF8.GetString(query.response)); }
            catch (Exception exception) when (exception is JsonException || exception is InvalidDataException)
            {
                query.failure = exception.Message;
            }
        }

        /// <summary>
        /// Reads a WFS GeoJSON answer: one entry per map polygon. The service reports a rejected request as an XML
        /// exception report, not as JSON.
        /// </summary>
        public static List<SeabedGeologyMapEntry> ParseEntries(string json)
        {
            if (!json.TrimStart().StartsWith("{", StringComparison.Ordinal))
                throw new InvalidDataException("the service reported an error instead of geology: " + Shortened(json));
            JObject root = JObject.Parse(json);
            JArray features = root["features"] as JArray;
            if (features == null) throw new InvalidDataException("the service answer has no feature list");
            List<SeabedGeologyMapEntry> entries = new List<SeabedGeologyMapEntry>();
            foreach (JToken feature in features)
            {
                JObject properties = feature["properties"] as JObject;
                if (properties == null) throw new InvalidDataException("a service feature has no properties");
                entries.Add(new SeabedGeologyMapEntry
                {
                    found = true,
                    lithology1 = Text(properties, "lithology1"),
                    lithology2 = Text(properties, "lithology2"),
                    nation = Text(properties, "nation"),
                    copyright = Text(properties, "copyright"),
                    reference = Text(properties, "reference"),
                    mapScale = Scale(properties)
                });
            }
            return entries;
        }

        /// <summary>
        /// Builds the answer from the map entries at the point and, when the point names no rock, the entries found
        /// within <paramref name="nearbyWithinKm"/> (empty with 0 when the search found none or was not needed).
        /// </summary>
        public static SeabedGeology Interpret(List<SeabedGeologyMapEntry> pointEntries, List<SeabedGeologyMapEntry> nearbyEntries, double nearbyWithinKm)
        {
            Debug.Assert(pointEntries != null && nearbyEntries != null, "Interpreting seabed geology requires both entry lists.");
            Debug.Assert((nearbyEntries.Count == 0) == (nearbyWithinKm == 0), "Nearby entries and their search distance go together.");
            SeabedGeology geology = new SeabedGeology
            {
                atPoint = MostDetailed(pointEntries, false),
                nearby = MostDetailed(nearbyEntries, true),
                nearbyWithinKm = nearbyWithinKm
            };
            Classify(geology);
            return geology;
        }

        /// <summary>
        /// Where national maps overlap, the most detailed one (smallest scale number) wins; a map without a scale
        /// counts as the least detailed, and ties keep the service's order. With <paramref name="namingRock"/> only
        /// entries naming a rock family compete. Returns an entry with found false when none qualifies.
        /// </summary>
        public static SeabedGeologyMapEntry MostDetailed(List<SeabedGeologyMapEntry> entries, bool namingRock)
        {
            Debug.Assert(entries != null, "Map entries are required.");
            SeabedGeologyMapEntry best = new SeabedGeologyMapEntry();
            double bestScale = double.MaxValue;
            foreach (SeabedGeologyMapEntry entry in entries)
            {
                if (namingRock && !entry.TryRock(out _, out _)) continue;
                double scale = double.MaxValue;
                if (entry.mapScale > 0) scale = entry.mapScale;
                if (!best.found || scale < bestScale)
                {
                    best = entry;
                    bestScale = scale;
                }
            }
            return best;
        }

        /// <summary>Sets status, rock family and deciding term from the map entries. Also re-run on saved answers, so
        /// they follow the current term tables.</summary>
        public static void Classify(SeabedGeology geology)
        {
            geology.rockType = SeabedRockType.Generic;
            geology.rockLithology = "";
            if (geology.atPoint.found && geology.atPoint.TryRock(out SeabedRockType rockType, out string term))
            {
                geology.status = SeabedGeologyStatus.Mapped;
                geology.rockType = rockType;
                geology.rockLithology = term;
            }
            else if (geology.nearby.found && geology.nearby.TryRock(out rockType, out term))
            {
                Debug.Assert(geology.nearbyWithinKm > 0, "A nearby rock needs its search distance.");
                geology.status = SeabedGeologyStatus.Estimated;
                geology.rockType = rockType;
                geology.rockLithology = term;
            }
            else if (geology.atPoint.found) geology.status = SeabedGeologyStatus.Unspecific;
            else geology.status = SeabedGeologyStatus.NotMapped;
        }

        private static string Text(JObject properties, string name)
        {
            JToken value = properties[name];
            if (value == null || value.Type == JTokenType.Null) return "";
            string text = value.ToString().Trim();
            if (!HasText(text)) return "";
            return text;
        }

        private static string Shortened(string text)
        {
            string line = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (line.Length > 200) line = line.Substring(0, 200) + "...";
            return line;
        }

        /// <summary>The map scale number of one feature; 0 when it has none.</summary>
        private static double Scale(JObject properties)
        {
            JToken value = properties["scale"];
            if (value == null || (value.Type != JTokenType.Integer && value.Type != JTokenType.Float)) return 0;
            double scale = value.Value<double>();
            if (scale > 0) return scale;
            return 0;
        }

        private static bool TryRead(string path, out SeabedGeology geology)
        {
            geology = null;
            if (!File.Exists(path)) return false; // Most points have no bundled or saved answer yet.
            try
            {
                geology = JsonUtility.FromJson<SeabedGeology>(File.ReadAllText(path));
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is ArgumentException)
            {
                Debug.LogWarning("[SeabedGeologyLookup] Cannot read saved geology '" + path + "': " + exception.Message + " It will be looked up again.");
                return false;
            }
            bool usable = geology != null && geology.schemaVersion == SeabedGeology.CurrentSchemaVersion && geology.atPoint != null &&
                geology.nearby != null && geology.status != SeabedGeologyStatus.NotQueried && geology.status != SeabedGeologyStatus.Unavailable;
            if (!usable)
            {
                Debug.LogWarning("[SeabedGeologyLookup] Saved geology '" + path + "' is not usable. It will be looked up again.");
                geology = null;
                return false;
            }
            // The saved terms are the record; the rock family follows the current term tables.
            Classify(geology);
            return true;
        }

        private static void Save(string key, SeabedGeology geology)
        {
            try
            {
                Directory.CreateDirectory(CacheDirectory);
                File.WriteAllText(Path.Combine(CacheDirectory, key + ".json"), JsonUtility.ToJson(geology, true));
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                // The in-memory answer still serves this session.
                Debug.LogWarning("[SeabedGeologyLookup] Lookup succeeded, but saving it for offline reuse failed: " + exception.Message);
            }
        }

        private static double Rounded(double degrees) => Math.Round(degrees, 2, MidpointRounding.AwayFromZero);

        private static string Key(double latitude, double longitude)
        {
            return Rounded(latitude).ToString("F2", CultureInfo.InvariantCulture) + "_" + Rounded(longitude).ToString("F2", CultureInfo.InvariantCulture);
        }

        private static string PointFilter(double latitude, double longitude)
        {
            // The SRID prefix lets the service convert the WGS84 point to the layer's own coordinates.
            return "INTERSECTS(geom,SRID=4326;POINT(" + Number(longitude) + " " + Number(latitude) + "))";
        }

        /// <summary>
        /// Map polygons within a real distance of the point. The layer is stored in Web Mercator, where the service
        /// measures distance; Mercator stretches distances by 1/cos(latitude), so the radius is stretched to match.
        /// </summary>
        private static string NearbyFilter(double latitude, double longitude, double radiusKm)
        {
            double x = longitude * Math.PI / 180.0 * WebMercatorRadius;
            double y = Math.Log(Math.Tan((90.0 + latitude) * Math.PI / 360.0)) * WebMercatorRadius;
            double distance = radiusKm * 1000.0 / Math.Cos(latitude * Math.PI / 180.0);
            return "DWITHIN(geom,POINT(" + Number(x) + " " + Number(y) + ")," + Number(distance) + ",meters)";
        }

        private static string Url(string filter)
        {
            // Asking for named properties only leaves the large polygon outlines out of the answer.
            return Service + "service=WFS&version=2.0.0&request=GetFeature&typeNames=" + LithologyLayer +
                "&outputFormat=application/json&propertyName=" + Properties + "&cql_filter=" + Uri.EscapeDataString(filter);
        }

        private static string Number(double value) => value.ToString("F2", CultureInfo.InvariantCulture);

        private static Dictionary<string, SeabedRockType> CreateRockTypes()
        {
            Dictionary<string, SeabedRockType> table = new Dictionary<string, SeabedRockType>();
            Add(table, SeabedRockType.Granite, "granite", "granitoid", "monzogranite", "tonalite", "granodiorite", "granodiorite-diorite group",
                "diorite", "quartz diorite", "monzodiorite", "syenite", "monzonite", "aplite", "pegmatite", "anorthosite", "meta-granite group",
                "acidic igneous material", "acidic igneous rock", "intermediate composition igneous rock", "phaneritic igneous rock",
                "gneiss", "orthogneiss", "paragneiss", "migmatite", "granulite", "quartzite");
            Add(table, SeabedRockType.Basalt, "basalt", "tholeiitic basalt", "basanite", "basic igneous rock", "gabbroic rock", "gabbro",
                "doleritic rock", "fine grained igneous rock", "andesite", "rhyolite", "dacite", "phonolite", "trachytic rock", "trachyte",
                "porphyry", "pyroclastic rock", "ash tuff, lapillistone, and lapilli tuff", "tuff-breccia, agglomerate, or pyroclastic breccia",
                "peridotite", "pyroxenite", "ultrabasic igneous rock", "ultramafic igneous rock", "serpentinite", "amphibolite");
            Add(table, SeabedRockType.Limestone, "limestone", "impure limestone", "chalk", "dolomite", "impure dolomite", "marble",
                "calcareous carbonate sedimentary rock", "carbonate sedimentary rock", "impure carbonate sedimentary rock",
                "carbonate mudstone", "carbonate wackestone", "grainstone", "boundstone", "evaporite", "rock salt", "gypsum or anhydrite");
            Add(table, SeabedRockType.Sandstone, "sandstone", "arenit", "wacke", "conglomerate", "breccia", "diamictite", "clastic sedimentary rock");
            Add(table, SeabedRockType.Mudstone, "mudstone", "carbonate rich mudstone", "silicate mudstone", "organic bearing mudstone", "siltstone",
                "claystone", "shale", "coal", "tuffite", "slate", "phyllite", "schist", "mica schist");
            return table;
        }

        private static void Add(Dictionary<string, SeabedRockType> table, SeabedRockType rockType, params string[] terms)
        {
            foreach (string term in terms) table.Add(term, rockType);
        }
    }
}
