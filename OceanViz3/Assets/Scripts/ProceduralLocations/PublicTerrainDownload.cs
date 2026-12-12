using System;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace OceanViz3
{
    /// <summary>
    /// Resolves a 640 m WGS84 patch from packaged/saved grids, or fetches a 2 km area from
    /// EMODnet DTM 2024 and the EMODnet Geology seabed substrate WFS (1:250,000). Depth comes from
    /// EMODnet's ERDDAP server; when that fails, the same DTM 2024 grid is fetched from the EMODnet
    /// Bathymetry WCS instead (logged, without interpolation flags). No inferred substrate, alternate
    /// location, Python process or background task is substituted when a service fails.
    /// </summary>
    public sealed class PublicTerrainDownload
    {
        private const string DepthService = "https://erddap.emodnet.eu/erddap/griddap/bathymetry_dtm_2024.csv?";
        private const string BackupDepthService = "https://ows.emodnet-bathymetry.eu/wcs?";
        // "emodnet__mean" is the latest DTM release (2024); its values match the ERDDAP grid exactly.
        private const string BackupDepthCoverage = "emodnet__mean";
        private const double DepthCellDegrees = 1.0 / 960.0; // DTM 2024 cells are 1/16 arc minute.
        private const string SubstrateService = "https://drive.emodnet-geology.eu/geoserver/gtk/wfs?";
        // Larger results are treated as incomplete by PublicTerrainGrid.ReadSubstrate.
        public const int MaximumSubstrateFeatures = 5000;
        private readonly PublicDataRequest request = new PublicDataRequest();
        public const double MinimumLatitude = 15.02;
        public const double MaximumLatitude = 89.9;
        public const double MinimumLongitude = -35.9;
        public const double MaximumLongitude = 42.9;

        public static bool IsWithinSearchRegion(double latitude, double longitude)
        {
            // DTM 2024 bounds, leaving room for the complete download and its source neighbours.
            return PublicTerrainCoordinates.IsValid(latitude, longitude) && latitude >= MinimumLatitude && latitude <= MaximumLatitude &&
                longitude >= MinimumLongitude && longitude <= MaximumLongitude;
        }

        public void Cancel()
        {
            request.Cancel();
        }

        public IEnumerator Resolve(double latitude, double longitude, Action<float, string> progress, Action<PublicTerrainDataset> completed)
        {
            Debug.Assert(progress != null && completed != null, "Public terrain downloading requires progress and completion callbacks.");
            if (PublicTerrainDataset.TryFindForPatch(latitude, longitude, out PublicTerrainDataset saved))
            {
                saved.ValidateGeographicPatch(latitude, longitude);
                progress(0.08f, "Using saved seabed data");
                completed(saved);
                yield break;
            }
            if (!IsWithinSearchRegion(latitude, longitude))
                throw new ArgumentOutOfRangeException("latitude/longitude", "Downloads currently cover European waters (EMODnet), not the whole world.");

            Vector2 scales = PublicTerrainCoordinates.ToLocalMetres(latitude + 0.001, longitude + 0.001, latitude, longitude);
            double halfLatitude = 1.05 / scales.y;
            double halfLongitude = 1.05 / scales.x;
            double south = latitude - halfLatitude;
            double north = latitude + halfLatitude;
            double west = longitude - halfLongitude;
            double east = longitude + halfLongitude;
            if (south < 15 || north > 90 || west < -36 || east > 43)
                throw new ArgumentOutOfRangeException("latitude/longitude", "This patch reaches beyond EMODnet's download coverage. Choose a location farther inside European waters.");
            string section = "[(" + Number(south) + "):1:(" + Number(north) + ")][(" + Number(west) + "):1:(" + Number(east) + ")]";
            string depthUrl = DepthService + UnityWebRequest.EscapeURL("elevation" + section + ",interpolation_flag" + section);
            // WFS 2.0 with the EPSG URN takes the box as latitude/longitude; GeoJSON returns longitude/latitude.
            string substrateUrl = SubstrateService + "service=WFS&version=2.0.0&request=GetFeature&typeNames=gtk:seabed_substrate_250k" +
                "&outputFormat=application/json&srsName=EPSG:4326&count=" + MaximumSubstrateFeatures + "&bbox=" +
                Number(south) + "," + Number(west) + "," + Number(north) + "," + Number(east) + ",urn:ogc:def:crs:EPSG::4326";

            // The WCS returns cells whose centres fall inside the box, ERDDAP the nearest cells to its ends,
            // so the backup box is one cell larger on every side to cover at least the same area.
            string backupDepthUrl = BackupDepthService + "service=WCS&version=2.0.1&request=GetCoverage&coverageId=" + BackupDepthCoverage +
                "&format=application/gml%2Bxml&subset=Lat(" + Number(south - DepthCellDegrees) + "," + Number(north + DepthCellDegrees) +
                ")&subset=Long(" + Number(west - DepthCellDegrees) + "," + Number(east + DepthCellDegrees) + ")";

            // Explicitly advance nested iterators so errors reach the generation rollback.
            byte[] depthBytes = null;
            PublicTerrainGrid grid = null;
            string usedDepthUrl = depthUrl;
            Exception mainDepthFailure = null;
            // The main server's failure is not final yet, so it is fetched without the retry advice added by Fetch.
            IEnumerator depthFetch = request.Fetch(depthUrl, "Downloading depth", 40, 32 * 1024 * 1024,
                (fraction, message) => progress(0.06f + 0.13f * fraction, message), bytes => depthBytes = bytes);
            try
            {
                bool more = true;
                while (more)
                {
                    try { more = depthFetch.MoveNext(); }
                    catch (IOException exception) { mainDepthFailure = exception; more = false; }
                    if (more) yield return depthFetch.Current;
                }
            }
            finally { (depthFetch as IDisposable)?.Dispose(); }
            if (mainDepthFailure == null)
            {
                // A server in maintenance can answer with a web page instead of the grid; treat that as a failed server too.
                try { grid = PublicTerrainGrid.ParseDepth(Encoding.UTF8.GetString(depthBytes), latitude, longitude); }
                catch (InvalidDataException exception) { mainDepthFailure = exception; }
            }
            if (mainDepthFailure != null)
            {
                Debug.LogWarning("[PublicTerrainDownload] Main EMODnet depth server: " + mainDepthFailure.Message +
                    " Downloading the same DTM 2024 depths from the EMODnet Bathymetry backup server instead.");
                depthBytes = null;
                usedDepthUrl = backupDepthUrl;
                IEnumerator backupFetch = Fetch(backupDepthUrl, "Downloading depth (backup server)", 0.06f, 0.13f, progress, bytes => depthBytes = bytes);
                try
                {
                    bool more = true;
                    while (more)
                    {
                        try { more = backupFetch.MoveNext(); }
                        catch (IOException exception)
                        {
                            throw new IOException("Both EMODnet depth servers failed. Main server: " + mainDepthFailure.Message +
                                " Backup server: " + exception.Message, exception);
                        }
                        if (more) yield return backupFetch.Current;
                    }
                }
                finally { (backupFetch as IDisposable)?.Dispose(); }
                grid = PublicTerrainGrid.ParseDepthCoverage(Encoding.UTF8.GetString(depthBytes), latitude, longitude);
            }
            Debug.Assert(grid != null, "A depth grid must be read from the main or the backup depth server.");

            byte[] substrateBytes = null;
            IEnumerator substrateFetch = Fetch(substrateUrl, "Downloading mapped substrate", 0.19f, 0.13f, progress, bytes => substrateBytes = bytes);
            try { while (substrateFetch.MoveNext()) yield return substrateFetch.Current; }
            finally { (substrateFetch as IDisposable)?.Dispose(); }

            progress(0.33f, "Checking source coverage and materials");
            yield return null;
            IEnumerator classification = grid.ReadSubstrate(Encoding.UTF8.GetString(substrateBytes));
            try { while (classification.MoveNext()) yield return classification.Current; }
            finally { (classification as IDisposable)?.Dispose(); }
            grid.Metadata.identifier = "emodnet-download-" + PublicTerrainCache.Hash(Encoding.UTF8.GetBytes(usedDepthUrl + substrateUrl));
            grid.Metadata.displayName = "EMODnet " + Number(latitude) + ", " + Number(longitude);
            if (usedDepthUrl == depthUrl) grid.Metadata.attribution = "EMODnet DTM 2024; EMODnet Geology seabed substrate 1:250,000.";
            else grid.Metadata.attribution = "EMODnet DTM 2024 (from the EMODnet Bathymetry backup server); EMODnet Geology seabed substrate 1:250,000.";
            grid.Metadata.substrateDataset = "EMODnet Geology seabed substrate 1:250,000 (gtk:seabed_substrate_250k WFS)";
            grid.Metadata.sourceUrls = new[] { usedDepthUrl, substrateUrl };
            grid.Metadata.sourceResponseSha256 = new[] { PublicTerrainCache.Hash(depthBytes), PublicTerrainCache.Hash(substrateBytes) };
            grid.Metadata.retrievedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            PublicTerrainDataset dataset = PublicTerrainDataset.Create(grid.Metadata, grid.Heights, grid.Classes, grid.Flags);
            dataset.ValidateGeographicPatch(latitude, longitude);
            PublicTerrainCache.Save(dataset, grid.Heights, grid.Classes, grid.Flags);
            PublicTerrainDataset.Register(dataset);
            completed(dataset);
        }

        private IEnumerator Fetch(string url, string label, float start, float span, Action<float, string> progress, Action<byte[]> completed)
        {
            IEnumerator fetch = request.Fetch(url, label, 40, 32 * 1024 * 1024,
                (fraction, message) => progress(start + span * fraction, message), completed);
            try
            {
                bool more = true;
                while (more)
                {
                    try { more = fetch.MoveNext(); }
                    catch (IOException exception)
                    {
                        throw new IOException(exception.Message + " Check your connection or try again later; the previous terrain is kept.", exception);
                    }
                    if (more) yield return fetch.Current;
                }
            }
            finally { (fetch as IDisposable)?.Dispose(); }
        }

        private static string Number(double value) => value.ToString("F8", CultureInfo.InvariantCulture);
    }
}
