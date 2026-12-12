using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>A named WGS84 patch centre backed by an offline packaged seabed grid.</summary>
    [Serializable]
    public sealed class PublicTerrainPlace
    {
        public string identifier;
        public string directory;
        public string displayName;
        public double latitude;
        public double longitude;
        public bool showAsPreset = true;
    }

    /// <summary>The shared place catalogue for UI presets and public-data selection.</summary>
    public static class PublicTerrainPlaces
    {
        public const string DefaultIdentifier = "capbreton-emodnet-2024";
        public const double DefaultLatitude = 43.65;
        public const double DefaultLongitude = -1.62;
        private static IReadOnlyList<PublicTerrainPlace> places;

        [Serializable]
        private sealed class Catalogue
        {
            public int schemaVersion;
            public PublicTerrainPlace[] places;
        }

        public static IReadOnlyList<PublicTerrainPlace> All
        {
            get
            {
                if (places == null)
                {
                    string path = Path.Combine(Application.streamingAssetsPath, "PublicLocations", "places.json");
                    Catalogue catalogue = JsonUtility.FromJson<Catalogue>(File.ReadAllText(path));
                    if (catalogue == null || catalogue.schemaVersion != 1 || catalogue.places == null || catalogue.places.Length == 0)
                        throw new InvalidDataException("The packaged seabed place catalogue is invalid.");
                    HashSet<string> identifiers = new HashSet<string>();
                    foreach (PublicTerrainPlace place in catalogue.places)
                    {
                        bool valid = place != null && !string.IsNullOrWhiteSpace(place.identifier) &&
                            !string.IsNullOrWhiteSpace(place.displayName) && !string.IsNullOrWhiteSpace(place.directory) &&
                            place.directory != "." && place.directory != ".." &&
                            place.directory == Path.GetFileName(place.directory) && identifiers.Add(place.identifier) &&
                            PublicTerrainCoordinates.IsValid(place.latitude, place.longitude);
                        Debug.Assert(valid, "Every seabed preset needs a unique ID, safe directory and valid coordinates.");
                        if (!valid) throw new InvalidDataException("Invalid packaged seabed preset.");
                    }
                    places = Array.AsReadOnly(catalogue.places);
                }
                return places;
            }
        }

        public static PublicTerrainPlace Get(string identifier)
        {
            foreach (PublicTerrainPlace place in All)
                if (place.identifier == identifier) return place;
            throw new ArgumentException("Unknown packaged seabed place: " + identifier, nameof(identifier));
        }

        /// <summary>Curated patch centres with visible relief; other bundled grids remain available for custom coordinates.</summary>
        public static IEnumerable<PublicTerrainPlace> Presets
        {
            get
            {
                foreach (PublicTerrainPlace place in All)
                    if (place.showAsPreset) yield return place;
            }
        }
    }

    /// <summary>
    /// Converts WGS84 degrees to the same local metre axes used by fetch_location.py.
    /// This local tangent approximation is intended for the packaged areas, up to 50 km wide.
    /// </summary>
    public static class PublicTerrainCoordinates
    {
        public static bool IsValid(double latitude, double longitude)
        {
            return !double.IsNaN(latitude) && !double.IsInfinity(latitude) && latitude >= -90 && latitude <= 90 &&
                !double.IsNaN(longitude) && !double.IsInfinity(longitude) && longitude >= -180 && longitude <= 180;
        }

        public static Vector2 ToLocalMetres(double latitude, double longitude, double centerLatitude, double centerLongitude)
        {
            if (!IsValid(latitude, longitude) || !IsValid(centerLatitude, centerLongitude) || Math.Abs(centerLatitude) >= 90)
                throw new ArgumentOutOfRangeException("latitude/longitude", "Enter valid latitude and longitude in decimal degrees.");
            const double semiMajorAxis = 6378137.0;
            const double eccentricitySquared = 6.69437999014e-3;
            double radians = Math.PI / 180.0;
            double phi = centerLatitude * radians;
            double q = 1.0 - eccentricitySquared * Math.Sin(phi) * Math.Sin(phi);
            double latitudeScale = radians * semiMajorAxis * (1.0 - eccentricitySquared) / Math.Pow(q, 1.5);
            double longitudeScale = radians * semiMajorAxis * Math.Cos(phi) / Math.Sqrt(q);
            return new Vector2((float)((longitude - centerLongitude) * longitudeScale),
                (float)((latitude - centerLatitude) * latitudeScale));
        }
    }
}
