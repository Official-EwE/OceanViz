using System;
using System.IO;
using Unity.Mathematics;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Thread-safe, lossless 16-bit heightmap stamp pack of real seafloor rocky reef outcrops
    /// extracted from the public-domain USGS California Seafloor Mapping Program 2-metre multibeam
    /// bathymetry (Offshore of Monterey, Data Series 781 / OFR 2016-1110).
    /// Prepared by Tools/TerrainSurfaces/prepare_rock_stamps.py into Assets/Resources/RockFormationStamps.bytes.
    /// </summary>
    internal sealed class RockFormationStampLibrary
    {
        private const string ResourceName = "RockFormationStamps";
        private const uint ExpectedMagic = 0x5352564Fu; // "OVRS" little-endian
        private const uint ExpectedVersion = 1u;

        private static readonly int[] MesaPool = { 0, 1, 2, 3, 14, 15 };
        private static readonly int[] LimestonePool = { 0, 1, 2, 3, 5, 7 };
        private static readonly int[] GranitePool = { 4, 5, 6, 7, 1, 15 };
        private static readonly int[] BasaltPool = { 8, 9, 10, 11, 4, 14 };
        private static readonly int[] MudstonePool = { 12, 13, 14, 15, 2, 8 };
        private static readonly int[] GenericPool = { 0, 2, 4, 5, 8, 10, 13, 15 };

        private static RockFormationStampLibrary shared;

        private readonly float[][] stamps;
        public int Count => stamps.Length;
        public int Resolution { get; }

        private RockFormationStampLibrary(float[][] stamps, int resolution)
        {
            this.stamps = stamps;
            Resolution = resolution;
        }

        /// <summary>Loads and caches the immutable stamp library on the main thread before parallel sampling.</summary>
        public static RockFormationStampLibrary Load()
        {
            if (shared != null) return shared;
            TextAsset asset = Resources.Load<TextAsset>(ResourceName);
            Debug.Assert(asset != null, "Missing rock formation stamp pack at Resources/" + ResourceName + ".bytes. Run Tools/TerrainSurfaces/prepare_rock_stamps.py.");
            if (asset == null)
                throw new InvalidDataException("Missing rock formation stamp pack at Resources/" + ResourceName + ".bytes.");
            shared = Parse(asset.bytes);
            return shared;
        }

        public int[] PoolFor(SeabedRockType rockType)
        {
            switch (rockType)
            {
                case SeabedRockType.Sandstone: return MesaPool;
                case SeabedRockType.Limestone: return LimestonePool;
                case SeabedRockType.Granite: return GranitePool;
                case SeabedRockType.Basalt: return BasaltPool;
                case SeabedRockType.Mudstone: return MudstonePool;
                case SeabedRockType.Generic: return GenericPool;
                default: throw new ArgumentOutOfRangeException(nameof(rockType), rockType, "Unsupported seabed rock type.");
            }
        }

        /// <summary>
        /// Bilinear height sample in [0, 1] for normalized stamp coordinates (u, v) in [0, 1].
        /// Returns 0 outside the stamp footprint. Safe to call concurrently from worker threads.
        /// </summary>
        public float Sample(int stampIndex, float u, float v)
        {
            if (u <= 0.0f || u >= 1.0f || v <= 0.0f || v >= 1.0f) return 0.0f;
            float[] data = stamps[stampIndex];
            int maxIndex = Resolution - 1;
            float sx = u * maxIndex;
            float sy = v * maxIndex;
            int x0 = (int)sx;
            int y0 = (int)sy;
            int x1 = x0 + 1;
            int y1 = y0 + 1;
            if (x1 > maxIndex) x1 = maxIndex;
            if (y1 > maxIndex) y1 = maxIndex;
            float fx = sx - x0;
            float fy = sy - y0;
            int row0 = y0 * Resolution;
            int row1 = y1 * Resolution;
            float h00 = data[row0 + x0];
            float h10 = data[row0 + x1];
            float h01 = data[row1 + x0];
            float h11 = data[row1 + x1];
            float top = h00 + (h10 - h00) * fx;
            float bottom = h01 + (h11 - h01) * fx;
            return top + (bottom - top) * fy;
        }

        private static RockFormationStampLibrary Parse(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 16)
                throw new InvalidDataException("Rock formation stamp pack is truncated.");
            uint magic = BitConverter.ToUInt32(bytes, 0);
            uint version = BitConverter.ToUInt32(bytes, 4);
            int count = (int)BitConverter.ToUInt32(bytes, 8);
            int size = (int)BitConverter.ToUInt32(bytes, 12);
            if (magic != ExpectedMagic || version != ExpectedVersion || count < 16 || size < 32)
                throw new InvalidDataException("Rock formation stamp pack header is invalid.");
            int pixelsPerStamp = checked(size * size);
            int expectedBytes = checked(16 + count * pixelsPerStamp * sizeof(ushort));
            if (bytes.Length != expectedBytes)
                throw new InvalidDataException("Rock formation stamp pack size mismatch.");

            float[][] parsed = new float[count][];
            int offset = 16;
            const float inverseMax = 1.0f / 65535.0f;
            for (int s = 0; s < count; s++)
            {
                float[] heights = new float[pixelsPerStamp];
                for (int i = 0; i < pixelsPerStamp; i++)
                {
                    ushort raw = BitConverter.ToUInt16(bytes, offset);
                    heights[i] = raw * inverseMax;
                    offset += 2;
                }
                parsed[s] = heights;
            }
            return new RockFormationStampLibrary(parsed, size);
        }
    }
}
