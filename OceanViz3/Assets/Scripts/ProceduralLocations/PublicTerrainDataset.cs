using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// A packaged or downloaded public seabed grid at its original sample spacing and LAT datum.
    /// Coordinates are metres east/north from the dataset's WGS84 centre. Missing elevation,
    /// unmapped substrate and conflicting classes reject a selected patch; no extrapolation is used.
    /// Original substrate classes and interpolation flags remain available beside display weights.
    /// </summary>
    public sealed class PublicTerrainDataset
    {
        [Serializable]
        public sealed class Metadata
        {
            public int schemaVersion;
            public string identifier;
            public string displayName;
            public int rows;
            public int columns;
            public float minimumEastMetres;
            public float minimumNorthMetres;
            public float eastSpacingMetres;
            public float northSpacingMetres;
            public double centerLongitude;
            public double centerLatitude;
            public string verticalDatum;
            public string attribution;
            public string[] substrateReferences;
            public string substrateDataset;
            public string[] substrateAccessComments;
            public string[] sourceUrls;
            public string[] sourceResponseSha256;
            public string retrievedUtc;
            public string layout;
            public string[] bufferSha256;
        }

        private static readonly Dictionary<string, PublicTerrainDataset> datasets = new Dictionary<string, PublicTerrainDataset>();
        private readonly float[] elevation;
        private readonly byte[] substrate;
        private readonly byte[] interpolation;
        public Metadata Source { get; }

        private PublicTerrainDataset(Metadata metadata, byte[] bytes, byte[] substrateBytes, byte[] interpolationBytes)
        {
            Source = metadata;
            bool valid = Source != null && Source.schemaVersion == 1 && Source.rows >= 3 && Source.columns >= 3 &&
                Source.rows <= 2048 && Source.columns <= 2048 && !string.IsNullOrWhiteSpace(Source.identifier) &&
                ProceduralSubstrateData.IsFinite(Source.minimumEastMetres) && ProceduralSubstrateData.IsFinite(Source.minimumNorthMetres) &&
                ProceduralSubstrateData.IsFinite(Source.eastSpacingMetres) && Source.eastSpacingMetres > 0.0f &&
                ProceduralSubstrateData.IsFinite(Source.northSpacingMetres) && Source.northSpacingMetres > 0.0f &&
                PublicTerrainCoordinates.IsValid(Source.centerLatitude, Source.centerLongitude) && Math.Abs(Source.centerLatitude) < 90 &&
                Source.verticalDatum == "Lowest Astronomical Tide (LAT)";
            if (!valid) throw new InvalidDataException("Invalid public-terrain metadata or unexpected vertical datum.");
            substrate = substrateBytes;
            interpolation = interpolationBytes;
            int count = checked(Source.rows * Source.columns);
            bool lengthsValid = bytes.Length == count * sizeof(float) && substrate.Length == count && interpolation.Length == count;
            if (!lengthsValid || !BitConverter.IsLittleEndian) throw new InvalidDataException("Public terrain buffer format mismatch.");
            elevation = new float[count];
            Buffer.BlockCopy(bytes, 0, elevation, 0, bytes.Length);
        }

        internal static PublicTerrainDataset ReadDirectory(string directory, bool verifyHashes)
        {
            Metadata metadata = JsonUtility.FromJson<Metadata>(File.ReadAllText(Path.Combine(directory, "manifest.json")));
            string[] names = { "elevation.bytes", "substrate.bytes", "interpolation.bytes" };
            byte[][] buffers = new byte[3][];
            for (int i = 0; i < names.Length; i++)
            {
                string path = Path.Combine(directory, names[i]);
                if (new FileInfo(path).Length > 16 * 1024 * 1024) throw new InvalidDataException("Seabed cache buffer is too large.");
                buffers[i] = File.ReadAllBytes(path);
                if (verifyHashes && (metadata == null || metadata.bufferSha256 == null || metadata.bufferSha256.Length != 3 ||
                    PublicTerrainCache.Hash(buffers[i]) != metadata.bufferSha256[i]))
                    throw new InvalidDataException("Seabed cache checksum mismatch.");
            }
            return new PublicTerrainDataset(metadata, buffers[0], buffers[1], buffers[2]);
        }

        internal static PublicTerrainDataset Create(Metadata metadata, byte[] heights, byte[] classes, byte[] flags)
        {
            return new PublicTerrainDataset(metadata, heights, classes, flags);
        }

        internal static void Register(PublicTerrainDataset dataset)
        {
            datasets[dataset.Source.identifier] = dataset;
        }

        public static PublicTerrainDataset Load(string identifier)
        {
            if (!datasets.TryGetValue(identifier, out PublicTerrainDataset dataset))
            {
                PublicTerrainPlace place = PublicTerrainPlaces.Get(identifier);
                dataset = ReadDirectory(Path.Combine(Application.streamingAssetsPath, "PublicLocations", place.directory), false);
                if (dataset.Source.identifier != identifier) throw new InvalidDataException("Packaged seabed identifier mismatch.");
                datasets.Add(identifier, dataset);
            }
            return dataset;
        }

        public Vector2 LocalPosition(double latitude, double longitude)
        {
            return PublicTerrainCoordinates.ToLocalMetres(latitude, longitude, Source.centerLatitude, Source.centerLongitude);
        }

        /// <summary>The water depth at a patch centre, at least 1 m: an imported location's nominal depth.</summary>
        public float PatchCentreDepth(double latitude, double longitude)
        {
            return Mathf.Max(1.0f, -SampleGeographicElevation(latitude, longitude));
        }

        public float SampleGeographicElevation(double latitude, double longitude)
        {
            Vector2 local = LocalPosition(latitude, longitude);
            return SampleElevation(local.x, local.y);
        }

        public bool ContainsPatch(double latitude, double longitude, float sizeMetres)
        {
            Vector2 position = LocalPosition(latitude, longitude);
            float half = sizeMetres * 0.5f;
            return position.x - half >= Source.minimumEastMetres && position.y - half >= Source.minimumNorthMetres &&
                position.x + half <= Source.minimumEastMetres + (Source.columns - 1) * Source.eastSpacingMetres &&
                position.y + half <= Source.minimumNorthMetres + (Source.rows - 1) * Source.northSpacingMetres;
        }

        public void ValidateGeographicPatch(double latitude, double longitude)
        {
            if (!ContainsPatch(latitude, longitude, ProceduralLocationGenerator.SimulationTerrainSize))
                throw new ArgumentOutOfRangeException("latitude/longitude", "The 640 m patch and its simulation margin must fit inside the selected downloaded seabed map.");
            Vector2 local = LocalPosition(latitude, longitude);
            ValidatePatch(local.x, local.y, ProceduralLocationGenerator.SimulationTerrainSize);
        }

        public static PublicTerrainDataset FindForPatch(double latitude, double longitude)
        {
            if (TryFindForPatch(latitude, longitude, out PublicTerrainDataset found)) return found;
            throw new ArgumentOutOfRangeException("latitude/longitude", "No saved seabed map covers this 640 m patch and its simulation margin. Generate downloads missing areas in European waters.");
        }

        public static bool TryFindForPatch(double latitude, double longitude, out PublicTerrainDataset found)
        {
            if (!PublicTerrainCoordinates.IsValid(latitude, longitude)) throw new ArgumentOutOfRangeException("latitude/longitude");
            foreach (PublicTerrainPlace place in PublicTerrainPlaces.All)
            {
                PublicTerrainDataset dataset = Load(place.identifier);
                if (dataset.ContainsPatch(latitude, longitude, ProceduralLocationGenerator.SimulationTerrainSize))
                {
                    found = dataset;
                    return true;
                }
            }
            PublicTerrainCache.LoadSaved();
            foreach (PublicTerrainDataset dataset in datasets.Values)
                if (dataset.ContainsPatch(latitude, longitude, ProceduralLocationGenerator.SimulationTerrainSize))
                {
                    found = dataset;
                    return true;
                }
            found = null;
            return false;
        }

        public void ValidatePatch(float centerEast, float centerNorth, float sizeMetres)
        {
            GetPatchElevationRange(centerEast, centerNorth, sizeMetres, out _, out _);
        }

        /// <summary>Bounds the central source cells; monotone interpolation cannot overshoot their range.</summary>
        public void GetPatchElevationRange(float centerEast, float centerNorth, float sizeMetres, out float minimum, out float maximum)
        {
            Debug.Assert(ProceduralSubstrateData.IsFinite(sizeMetres) && sizeMetres > 0, "Public terrain patch size must be positive and finite.");
            if (!ProceduralSubstrateData.IsFinite(sizeMetres) || sizeMetres <= 0)
                throw new ArgumentOutOfRangeException(nameof(sizeMetres));
            minimum = float.PositiveInfinity;
            maximum = float.NegativeInfinity;
            float half = sizeMetres * 0.5f;
            Coordinates(centerEast - half, centerNorth - half, out int left, out int bottom, out _, out _);
            Coordinates(centerEast + half, centerNorth + half, out int right, out int top, out _, out _);
            for (int z = bottom; z <= top + 1; z++)
                for (int x = left; x <= right + 1; x++)
                {
                    int index = z * Source.columns + x;
                    if (!ProceduralSubstrateData.IsFinite(elevation[index]))
                        throw new InvalidDataException("Depth data is missing in part of this 640 m patch and its simulation margin. Choose another patch.");
                    if (substrate[index] == 0)
                        throw new InvalidDataException("Bottom material data is missing in part of this 640 m patch and its simulation margin. Choose another patch.");
                    if (substrate[index] == 6)
                        throw new InvalidDataException("Source maps disagree about the bottom material in this 640 m patch and its simulation margin. Choose another patch.");
                    if (substrate[index] == 9)
                        throw new InvalidDataException("Bottom material data is restricted in part of this 640 m patch and its simulation margin. Choose another patch.");
                    if (substrate[index] < 1 || substrate[index] > 5)
                        throw new InvalidDataException("This patch has an unsupported bottom material code. Choose another patch.");
                    minimum = Mathf.Min(minimum, elevation[index]);
                    maximum = Mathf.Max(maximum, elevation[index]);
                }
        }

        public float SampleElevation(float east, float north)
        {
            Coordinates(east, north, out int x, out int z, out float fx, out float fz);
            float start = SampleRow(x, z, fx, float.NaN);
            float end = SampleRow(x, z + 1, fx, float.NaN);
            float previous = SampleRow(x, Mathf.Max(0, z - 1), fx, start);
            float next = SampleRow(x, Mathf.Min(Source.rows - 1, z + 2), fx, end);
            return ProceduralInterpolation.Cubic(previous, start, end, next, fz);
        }

        private float SampleRow(int x, int z, float t, float edgeContinuation)
        {
            int index = z * Source.columns + x;
            float start = elevation[index];
            float end = elevation[index + 1];
            if (!ProceduralSubstrateData.IsFinite(start) || !ProceduralSubstrateData.IsFinite(end))
            {
                // An absent outer stencil imposes a zero normal derivative, not an invented depth.
                if (ProceduralSubstrateData.IsFinite(edgeContinuation)) return edgeContinuation;
                throw new InvalidDataException("Cannot interpolate across missing depth data.");
            }
            float previous = elevation[z * Source.columns + Mathf.Max(0, x - 1)];
            float next = elevation[z * Source.columns + Mathf.Min(Source.columns - 1, x + 2)];
            if (!ProceduralSubstrateData.IsFinite(previous)) previous = start;
            if (!ProceduralSubstrateData.IsFinite(next)) next = end;
            return ProceduralInterpolation.Cubic(previous, start, end, next, t);
        }

        public byte SampleSubstrateClass(float east, float north) => substrate[NearestIndex(east, north)];
        public byte SampleInterpolationFlag(float east, float north) => interpolation[NearestIndex(east, north)];

        public Color SampleMaterialWeights(float east, float north)
        {
            Coordinates(east, north, out int x, out int z, out float fx, out float fz);
            return InterpolateMaterialWeights(x, z, fx, fz);
        }

        /// <summary>
        /// Smoothly interpolated source material weights clamped to the grid extent, used by
        /// Procedural Formation when organically displacing material borders near grid edges.
        /// </summary>
        public Color SampleMaterialWeightsClamped(float east, float north)
        {
            float maxEast = Source.minimumEastMetres + (Source.columns - 1) * Source.eastSpacingMetres;
            float maxNorth = Source.minimumNorthMetres + (Source.rows - 1) * Source.northSpacingMetres;
            float clampedEast = Mathf.Clamp(east, Source.minimumEastMetres, maxEast);
            float clampedNorth = Mathf.Clamp(north, Source.minimumNorthMetres, maxNorth);
            Coordinates(clampedEast, clampedNorth, out int x, out int z, out float fx, out float fz);
            return InterpolateMaterialWeights(x, z, fx, fz);
        }

        private Color InterpolateMaterialWeights(int x, int z, float fx, float fz)
        {
            int i = z * Source.columns + x;
            fx = Mathf.SmoothStep(0, 1, fx);
            fz = Mathf.SmoothStep(0, 1, fz);
            return Color.Lerp(Color.Lerp(MaterialWeights(substrate[i]), MaterialWeights(substrate[i + 1]), fx),
                Color.Lerp(MaterialWeights(substrate[i + Source.columns]), MaterialWeights(substrate[i + Source.columns + 1]), fx), fz);
        }

        private static Color MaterialWeights(byte material)
        {
            switch (material)
            {
                case 1: return new Color(0, 0, 0, 1);
                case 2: return new Color(0, 1, 0, 0);
                case 3: return new Color(0, 0, 1, 0);
                // Only a visual mixture: the class supplies no measured component fractions.
                case 4: return new Color(0, 1.0f / 3.0f, 1.0f / 3.0f, 1.0f / 3.0f);
                case 5: return new Color(1, 0, 0, 0);
                default: throw new InvalidDataException("Unmapped or conflicting substrate class.");
            }
        }

        private int NearestIndex(float east, float north)
        {
            Coordinates(east, north, out int x, out int z, out float fx, out float fz);
            if (fx >= 0.5f) x++;
            if (fz >= 0.5f) z++;
            return z * Source.columns + x;
        }

        private void Coordinates(float east, float north, out int x, out int z, out float fx, out float fz)
        {
            float sx = (east - Source.minimumEastMetres) / Source.eastSpacingMetres;
            float sz = (north - Source.minimumNorthMetres) / Source.northSpacingMetres;
            bool inside = ProceduralSubstrateData.IsFinite(sx) && ProceduralSubstrateData.IsFinite(sz) &&
                sx >= 0 && sz >= 0 && sx <= Source.columns - 1 && sz <= Source.rows - 1;
            Debug.Assert(inside, "Public-terrain queries must stay inside the source grid.");
            if (!inside) throw new ArgumentOutOfRangeException("east/north", "Selected patch lies outside the downloaded source grid.");
            x = Mathf.Clamp(Mathf.FloorToInt(sx), 0, Source.columns - 2);
            z = Mathf.Clamp(Mathf.FloorToInt(sz), 0, Source.rows - 2);
            fx = sx - x;
            fz = sz - z;
        }
    }

    /// <summary>Uses an unscaled 640 m public-data patch as the base height and coarse substrate layer.</summary>
    internal sealed class ImportedTerrainProfile : ProceduralTerrainProfile
    {
        public PublicTerrainDataset Dataset { get; }
        private readonly float eastOffset;
        private readonly float northOffset;
        private readonly float minimum;
        private readonly float range;

        public ImportedTerrainProfile(ProceduralLocationRequest request, PublicTerrainDataset dataset, float detailAmplitude)
            : base(dataset.PatchCentreDepth(request.sourceLatitude, request.sourceLongitude), detailAmplitude)
        {
            Dataset = dataset;
            Vector2 centre = dataset.LocalPosition(request.sourceLatitude, request.sourceLongitude);
            eastOffset = centre.x;
            northOffset = centre.y;
            dataset.GetPatchElevationRange(eastOffset, northOffset, ProceduralLocationGenerator.SimulationTerrainSize,
                out float sourceMinimum, out float maximum);
            minimum = sourceMinimum - detailAmplitude - 1;
            range = maximum + detailAmplitude + 1 - minimum;
        }

        public override float TerrainBaseY => minimum;
        public override float VerticalSize => range;
        public override float GetBaseHeight(float worldX, float worldZ) => Dataset.SampleElevation(worldX + eastOffset, worldZ + northOffset);
        public override Color GetMaterialWeights(float worldX, float worldZ) => Dataset.SampleMaterialWeights(worldX + eastOffset, worldZ + northOffset);
        public override Color GetFormationMaterialWeights(float worldX, float worldZ) => Dataset.SampleMaterialWeightsClamped(worldX + eastOffset, worldZ + northOffset);
        public byte GetSourceSubstrateClass(float worldX, float worldZ) => Dataset.SampleSubstrateClass(worldX + eastOffset, worldZ + northOffset);
        public byte GetSourceInterpolationFlag(float worldX, float worldZ) => Dataset.SampleInterpolationFlag(worldX + eastOffset, worldZ + northOffset);
    }
}
