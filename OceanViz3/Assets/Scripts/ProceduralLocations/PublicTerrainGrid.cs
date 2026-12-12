using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>Parses numerical source responses without rescaling heights or inventing missing material classes.</summary>
    internal sealed class PublicTerrainGrid
    {
        public PublicTerrainDataset.Metadata Metadata { get; private set; }
        public byte[] Heights { get; private set; }
        public byte[] Flags { get; private set; }
        public byte[] Classes { get; private set; }
        private double[] latitudes;
        private double[] longitudes;

        private struct Sample
        {
            public double Latitude;
            public double Longitude;
            public float Elevation;
            public byte Flag;
        }

        // Source interpolation flag for cells whose flag is missing or was not delivered; never a measured flag.
        public const byte UnknownInterpolationFlag = 127;

        /// <summary>Reads the ERDDAP CSV answer: one row per cell with depth and interpolation flag.</summary>
        public static PublicTerrainGrid ParseDepth(string csv, double latitude, double longitude)
        {
            List<Sample> samples = new List<Sample>();
            using (StringReader reader = new StringReader(csv))
            {
                string header = reader.ReadLine();
                if (header == null) throw new InvalidDataException("The depth service returned an empty response.");
                string[] headers = header.TrimStart('\uFEFF').Split(',');
                int lat = Array.IndexOf(headers, "latitude");
                int lon = Array.IndexOf(headers, "longitude");
                int depth = Array.IndexOf(headers, "elevation");
                int flag = Array.IndexOf(headers, "interpolation_flag");
                string unitsLine = reader.ReadLine();
                if (lat < 0 || lon < 0 || depth < 0 || flag < 0 || unitsLine == null)
                    throw new InvalidDataException("The depth service did not return the expected numerical grid.");
                string[] units = unitsLine.Split(',');
                if (units.Length != headers.Length || units[lat] != "degrees_north" || units[lon] != "degrees_east" || units[depth] != "m")
                    throw new InvalidDataException("Unexpected depth coordinate or elevation units.");
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    string[] cells = line.Split(',');
                    if (cells.Length != headers.Length || !double.TryParse(cells[lat], NumberStyles.Float, CultureInfo.InvariantCulture, out double y) ||
                        !double.TryParse(cells[lon], NumberStyles.Float, CultureInfo.InvariantCulture, out double x) || !PublicTerrainCoordinates.IsValid(y, x))
                        throw new InvalidDataException("Invalid depth grid coordinates.");
                    float value = float.NaN;
                    if (!string.IsNullOrWhiteSpace(cells[depth]) && cells[depth] != "NaN" &&
                        !float.TryParse(cells[depth], NumberStyles.Float, CultureInfo.InvariantCulture, out value))
                        throw new InvalidDataException("Invalid depth sample.");
                    byte interpolation = UnknownInterpolationFlag;
                    if (cells[flag] != "NaN" && !string.IsNullOrWhiteSpace(cells[flag]) &&
                        !byte.TryParse(cells[flag], NumberStyles.Integer, CultureInfo.InvariantCulture, out interpolation))
                        throw new InvalidDataException("Invalid depth interpolation flag.");
                    samples.Add(new Sample { Latitude = y, Longitude = x, Elevation = value, Flag = interpolation });
                    if (samples.Count > MaximumSamples) throw new InvalidDataException("The depth service returned too many samples for this area.");
                }
            }
            return FromSamples(samples, latitude, longitude);
        }

        private const int MaximumSamples = 100000;

        /// <summary>
        /// Reads the EMODnet Bathymetry WCS answer (GeoServer GML coverage, same DTM grid as ERDDAP). Cell centres are
        /// origin + i * first offset vector + j * second, for the grid limits given; values run along i, then j.
        /// Positions are written longitude first. The WCS has no interpolation flags, so every cell gets
        /// <see cref="UnknownInterpolationFlag"/>.
        /// </summary>
        public static PublicTerrainGrid ParseDepthCoverage(string gml, double latitude, double longitude)
        {
            XmlDocument document = new XmlDocument { XmlResolver = null };
            try { document.LoadXml(gml); }
            catch (XmlException exception) { throw new InvalidDataException("The backup depth service returned invalid data.", exception); }
            XmlElement root = document.DocumentElement;
            if (root == null || root.LocalName == "ExceptionReport")
            {
                string reason = "no answer";
                if (root != null) reason = root.InnerText.Trim();
                throw new InvalidDataException("The backup depth service returned an error: " + reason);
            }
            double[] origin = Numbers(Single(document, "gml:origin"), 2);
            XmlNodeList offsets = document.GetElementsByTagName("gml:offsetVector");
            if (offsets.Count != 2) throw new InvalidDataException("The backup depth service did not return the expected grid.");
            double[] first = Numbers(offsets[0].InnerText, 2);
            double[] second = Numbers(offsets[1].InnerText, 2);
            double[] low = Numbers(Single(document, "gml:low"), 2);
            double[] high = Numbers(Single(document, "gml:high"), 2);
            // GeoServer's grid: i steps east along longitude, j steps south along latitude.
            if (!(first[0] > 0 && first[1] == 0 && second[0] == 0 && second[1] < 0))
                throw new InvalidDataException("The backup depth service returned an unexpected grid orientation.");
            int columns = (int)(high[0] - low[0]) + 1;
            int rows = (int)(high[1] - low[1]) + 1;
            if (columns < 1 || rows < 1 || (long)columns * rows > MaximumSamples)
                throw new InvalidDataException("The backup depth service returned too few or too many samples for this area.");
            double[] values = Numbers(Single(document, "tupleList"), columns * rows);
            List<Sample> samples = new List<Sample>(columns * rows);
            for (int j = 0; j < rows; j++)
                for (int i = 0; i < columns; i++)
                {
                    double y = origin[1] + (low[1] + j) * second[1];
                    double x = origin[0] + (low[0] + i) * first[0];
                    if (!PublicTerrainCoordinates.IsValid(y, x)) throw new InvalidDataException("Invalid depth grid coordinates.");
                    samples.Add(new Sample { Latitude = y, Longitude = x, Elevation = (float)values[j * columns + i], Flag = UnknownInterpolationFlag });
                }
            return FromSamples(samples, latitude, longitude);
        }

        private static string Single(XmlDocument document, string name)
        {
            XmlNodeList nodes = document.GetElementsByTagName(name);
            if (nodes.Count != 1) throw new InvalidDataException("The backup depth service did not return the expected grid (" + name + ").");
            return nodes[0].InnerText;
        }

        private static double[] Numbers(string text, int count)
        {
            string[] parts = text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != count) throw new InvalidDataException("The backup depth service returned " + parts.Length + " numbers where " + count + " were expected.");
            double[] numbers = new double[count];
            for (int i = 0; i < count; i++)
                if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out numbers[i]))
                    throw new InvalidDataException("Invalid number in the backup depth answer: " + parts[i]);
            return numbers;
        }

        private static PublicTerrainGrid FromSamples(List<Sample> samples, double latitude, double longitude)
        {
            SortedSet<double> latitudes = new SortedSet<double>();
            SortedSet<double> longitudes = new SortedSet<double>();
            foreach (Sample sample in samples)
            {
                latitudes.Add(sample.Latitude);
                longitudes.Add(sample.Longitude);
            }
            double[] ys = latitudes.ToArray();
            double[] xs = longitudes.ToArray();
            ValidateAxis(ys);
            ValidateAxis(xs);
            int count = checked(ys.Length * xs.Length);
            if (count != samples.Count) throw new InvalidDataException("The depth grid is incomplete.");
            float[] elevations = new float[count];
            byte[] flags = new byte[count];
            bool[] assigned = new bool[count];
            foreach (Sample sample in samples)
            {
                int index = Array.BinarySearch(ys, sample.Latitude) * xs.Length + Array.BinarySearch(xs, sample.Longitude);
                if (assigned[index]) throw new InvalidDataException("The depth grid contains duplicate cells.");
                assigned[index] = true;
                elevations[index] = sample.Elevation;
                flags[index] = sample.Flag;
            }
            Vector2 minimum = PublicTerrainCoordinates.ToLocalMetres(ys[0], xs[0], latitude, longitude);
            Vector2 spacing = PublicTerrainCoordinates.ToLocalMetres(latitude + ys[1] - ys[0], longitude + xs[1] - xs[0], latitude, longitude);
            byte[] bytes = new byte[count * sizeof(float)];
            Buffer.BlockCopy(elevations, 0, bytes, 0, bytes.Length);
            return new PublicTerrainGrid
            {
                latitudes = ys, longitudes = xs, Heights = bytes, Flags = flags, Classes = new byte[count],
                Metadata = new PublicTerrainDataset.Metadata
                {
                    schemaVersion = 1, rows = ys.Length, columns = xs.Length,
                    centerLatitude = latitude, centerLongitude = longitude,
                    minimumEastMetres = minimum.x, minimumNorthMetres = minimum.y,
                    eastSpacingMetres = spacing.x, northSpacingMetres = spacing.y,
                    verticalDatum = "Lowest Astronomical Tide (LAT)", layout = "row-major south-to-north, west-to-east; little-endian float32 elevation, uint8 substrate/interpolation"
                }
            };
        }

        private static void ValidateAxis(double[] axis)
        {
            if (axis.Length < 3 || axis.Length > 2048) throw new InvalidDataException("The depth service returned too few or too many rows/columns.");
            double step = axis[1] - axis[0];
            for (int i = 2; i < axis.Length; i++)
                if (Math.Abs(axis[i] - axis[i - 1] - step) > 0.00000001)
                    throw new InvalidDataException("The depth service returned an irregular grid.");
        }

        // EMODnet Geology Folk 5-class labels for areas without a class at this level, and for restricted data.
        public const string NoDataLabel = "6. No data at this level";
        public const string RestrictedLabel = "9. Restricted data";

        public IEnumerator ReadSubstrate(string geoJson)
        {
            JObject root;
            try { root = JObject.Parse(geoJson); }
            catch (Newtonsoft.Json.JsonException exception) { throw new InvalidDataException("The substrate service returned invalid data.", exception); }
            JArray features = root["features"] as JArray;
            int? matched = (int?)root["numberMatched"];
            if ((string)root["type"] != "FeatureCollection" || features == null ||
                features.Count >= PublicTerrainDownload.MaximumSubstrateFeatures || (matched.HasValue && matched.Value > features.Count))
                throw new InvalidDataException("The substrate service returned an error or an incomplete set of mapped areas.");
            List<Polygon> polygons = new List<Polygon>();
            HashSet<string> references = new HashSet<string>();
            HashSet<string> comments = new HashSet<string>();
            foreach (JToken feature in features)
            {
                JToken properties = feature["properties"];
                string label = (string)properties?["folk_5cl_txt"];
                if (string.IsNullOrEmpty(label) || ((label[0] < '1' || label[0] > '5') &&
                    label != NoDataLabel && label != RestrictedLabel))
                    throw new InvalidDataException("The substrate service returned an unknown material class: " + label);
                byte material = (byte)(label[0] - '0');
                if (label == NoDataLabel) material = 0;
                AddText(references, (string)properties?["references"]);
                AddText(comments, (string)properties?["comments"]);
                JToken geometry = feature["geometry"];
                string type = (string)geometry?["type"];
                JArray coordinates = geometry?["coordinates"] as JArray;
                if (coordinates == null) throw new InvalidDataException("Missing mapped substrate geometry.");
                if (type == "Polygon") polygons.Add(new Polygon(coordinates, material));
                else if (type == "MultiPolygon")
                    foreach (JToken polygon in coordinates) polygons.Add(new Polygon((JArray)polygon, material));
                else throw new InvalidDataException("Unsupported mapped substrate geometry: " + type);
            }
            Metadata.substrateReferences = references.OrderBy(value => value, StringComparer.Ordinal).ToArray();
            Metadata.substrateAccessComments = comments.OrderBy(value => value, StringComparer.Ordinal).ToArray();
            for (int y = 0; y < latitudes.Length; y++)
            {
                for (int x = 0; x < longitudes.Length; x++)
                {
                    byte material = 0;
                    foreach (Polygon polygon in polygons)
                    {
                        if (polygon.Material == 0) continue; // A no-data polygon supplies no class and cannot contradict a public class.
                        if (!polygon.Contains(longitudes[x], latitudes[y])) continue;
                        if (polygon.Material == 9) { material = 9; break; }
                        if (material == 0) material = polygon.Material;
                        else if (material != polygon.Material) material = 6; // Conflicting maps are retained, then rejected in the selected patch.
                    }
                    Classes[y * longitudes.Length + x] = material;
                }
                if (y % 4 == 0) yield return null;
            }
        }

        private static void AddText(HashSet<string> values, string value)
        {
            if (!string.IsNullOrWhiteSpace(value)) values.Add(value);
        }

        private sealed class Polygon
        {
            public readonly byte Material;
            private readonly List<double[,]> rings = new List<double[,]>();
            private double west = double.PositiveInfinity, east = double.NegativeInfinity;
            private double south = double.PositiveInfinity, north = double.NegativeInfinity;

            public Polygon(JArray coordinates, byte material)
            {
                Material = material;
                if (coordinates.Count == 0) throw new InvalidDataException("An empty substrate polygon was returned.");
                foreach (JToken ring in coordinates)
                {
                    if (!(ring is JArray points) || points.Count < 4) throw new InvalidDataException("Invalid substrate polygon ring.");
                    double[,] vertices = new double[points.Count, 2];
                    for (int i = 0; i < points.Count; i++)
                    {
                        if (!(points[i] is JArray point) || point.Count < 2) throw new InvalidDataException("Invalid substrate polygon vertex.");
                        double x = (double)point[0], y = (double)point[1];
                        if (!PublicTerrainCoordinates.IsValid(y, x)) throw new InvalidDataException("Invalid substrate polygon coordinates.");
                        vertices[i, 0] = x; vertices[i, 1] = y;
                        west = Math.Min(west, x); east = Math.Max(east, x);
                        south = Math.Min(south, y); north = Math.Max(north, y);
                    }
                    if (vertices[0, 0] != vertices[points.Count - 1, 0] || vertices[0, 1] != vertices[points.Count - 1, 1])
                        throw new InvalidDataException("An unclosed substrate polygon ring was returned.");
                    rings.Add(vertices);
                }
            }

            public bool Contains(double x, double y)
            {
                if (x < west || x > east || y < south || y > north || !Inside(rings[0], x, y)) return false;
                for (int i = 1; i < rings.Count; i++) if (Inside(rings[i], x, y)) return false;
                return true;
            }

            private static bool Inside(double[,] ring, double x, double y)
            {
                bool inside = false;
                int previous = ring.GetLength(0) - 1;
                for (int i = 0; i < ring.GetLength(0); i++)
                {
                    double xi = ring[i, 0], yi = ring[i, 1], xj = ring[previous, 0], yj = ring[previous, 1];
                    if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) inside = !inside;
                    previous = i;
                }
                return inside;
            }
        }
    }
}
