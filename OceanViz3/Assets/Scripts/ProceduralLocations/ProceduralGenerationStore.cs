using System;
using System.IO;
using System.IO.Compression;
using System.Threading;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Keeps the last completed generation on disk so entering the Procedural Location (in a new session or Play mode)
    /// rebuilds it from the saved substrate instead of running the simulations again. Only one generation is kept.
    /// The file holds the finished substrate grid (rock foundation, sediment strata, surface weights, layer contributions,
    /// mapped source classes and budgets) and the generation request; everything else is rebuilt by the generator.
    /// Gzip-compressed binary: about 23 MB at Balanced quality and 90 MB at High. Saving runs on a background thread
    /// and replaces the previous file only once the new one is complete.
    /// </summary>
    internal sealed class ProceduralGenerationStore
    {
        // Increase whenever the layout below or the meaning of the stored grids changes; older files are then ignored.
        private const int FormatVersion = 1;
        private const int Magic = 0x4750564F; // "OVPG"
        private Thread saveThread;

        // Unity only allows this path on the main thread and outside constructors, so it is read when used.
        public static string FilePath => Path.Combine(Application.persistentDataPath, "ProceduralGenerations", "last-generation.ovpg");

        /// <summary>Writes a completed generation in the background. The substrate must not change after this call.</summary>
        public void Save(ProceduralSubstrateData data)
        {
            Debug.Assert(data != null && data.GenerationRequest != null, "Only a completed generation with its request can be saved.");
            WaitForSave();
            // Unity JSON runs on the main thread; the background thread only writes plain arrays.
            string requestJson = JsonUtility.ToJson(data.GenerationRequest);
            string sourceJson = string.Empty;
            if (data.SourceMetadata != null) sourceJson = JsonUtility.ToJson(data.SourceMetadata);
            string path = FilePath;
            saveThread = new Thread(() => Write(path, data, requestJson, sourceJson)) { IsBackground = true, Name = "Procedural generation save" };
            saveThread.Start();
        }

        /// <summary>Blocks until a pending save has finished, so the file is never left half written.</summary>
        public void WaitForSave()
        {
            if (saveThread == null) return;
            saveThread.Join();
            saveThread = null;
        }

        /// <summary>Reads the saved generation; false, with a logged reason, when there is none or it cannot be used.</summary>
        public bool TryLoad(out ProceduralSubstrateData data)
        {
            data = null;
            WaitForSave();
            string path = FilePath;
            if (!File.Exists(path)) return false;
            try
            {
                data = Read(path);
                return true;
            }
            catch (Exception exception) when (exception is IOException || exception is InvalidDataException ||
                                              exception is UnauthorizedAccessException || exception is ArgumentException)
            {
                Debug.LogWarning("[ProceduralGenerationStore] Could not load the saved procedural location, so it will not be restored: " +
                    exception.Message);
                return false;
            }
        }

        private static void Write(string path, ProceduralSubstrateData data, string requestJson, string sourceJson)
        {
            string temporaryPath = path + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                using (FileStream file = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write))
                using (GZipStream zip = new GZipStream(file, System.IO.Compression.CompressionLevel.Fastest))
                using (BinaryWriter writer = new BinaryWriter(new BufferedStream(zip, 1 << 20)))
                {
                    writer.Write(Magic);
                    writer.Write(FormatVersion);
                    writer.Write(requestJson);
                    writer.Write(sourceJson);
                    writer.Write(data.SimulationDescription);
                    writer.Write(data.Resolution);
                    writer.Write(data.DomainSizeMetres);
                    WriteVector(writer, data.InitialMaterialSolidVolumes);
                    WriteVector(writer, data.FinalMaterialSolidVolumes);
                    WriteVector(writer, data.ExportedSedimentSolidVolumes);
                    WriteVector(writer, data.PassExportedSedimentSolidVolumes);
                    writer.Write(data.WeatheredRockSolidVolume);
                    writer.Write(data.PassWeatheredRockSolidVolume);
                    writer.Write(data.InitialSolidVolume);
                    writer.Write(data.FinalSolidVolume);
                    writer.Write(data.LimitedTransferCellSteps);
                    GridWriter grid = new GridWriter(writer, data.Resolution);
                    grid.Floats(data.BedrockElevation);
                    // Sediment red is always zero: rock is the separate foundation.
                    foreach (Color[,] layer in data.Sediments.Layers) grid.Colors(layer, false);
                    grid.Colors(data.Materials.Coverage, true);
                    writer.Write(data.Materials.Layers.Count);
                    foreach (ProceduralMaterialLayer layer in data.Materials.Layers)
                    {
                        writer.Write(layer.Name);
                        grid.Colors(layer.Deltas, true);
                    }
                    grid.Bytes(data.SourceSubstrateClasses);
                    grid.Bytes(data.SourceInterpolationFlags);
                }
                if (File.Exists(path)) File.Delete(path);
                File.Move(temporaryPath, path);
                Debug.Log("[ProceduralGenerationStore] Saved the procedural location for quick restore (" +
                    (new FileInfo(path).Length / (1024.0 * 1024.0)).ToString("0.0") + " MB).");
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                Debug.LogWarning("[ProceduralGenerationStore] Could not save the procedural location for quick restore: " + exception.Message);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }

        private static ProceduralSubstrateData Read(string path)
        {
            using (FileStream file = new FileStream(path, FileMode.Open, FileAccess.Read))
            using (GZipStream zip = new GZipStream(file, CompressionMode.Decompress))
            using (BinaryReader reader = new BinaryReader(new BufferedStream(zip, 1 << 20)))
            {
                if (reader.ReadInt32() != Magic) throw new InvalidDataException("The file is not a saved procedural location.");
                int version = reader.ReadInt32();
                if (version != FormatVersion)
                    throw new InvalidDataException("It was saved in format " + version + "; this version reads format " + FormatVersion + ".");
                ProceduralLocationRequest request = JsonUtility.FromJson<ProceduralLocationRequest>(reader.ReadString());
                string sourceJson = reader.ReadString();
                string description = reader.ReadString();
                int resolution = reader.ReadInt32();
                float domainSize = reader.ReadSingle();
                if (request == null || resolution < 3 || resolution > 8193 || !(domainSize > 0.0f))
                    throw new InvalidDataException("The saved grid description is invalid.");
                ProceduralSubstrateData data = new ProceduralSubstrateData(resolution, domainSize);
                data.GenerationRequest = request;
                if (sourceJson.Length > 0) data.SourceMetadata = JsonUtility.FromJson<PublicTerrainDataset.Metadata>(sourceJson);
                data.SimulationDescription = description;
                data.InitialMaterialSolidVolumes = ReadVector(reader);
                data.FinalMaterialSolidVolumes = ReadVector(reader);
                data.ExportedSedimentSolidVolumes = ReadVector(reader);
                data.PassExportedSedimentSolidVolumes = ReadVector(reader);
                data.WeatheredRockSolidVolume = reader.ReadDouble();
                data.PassWeatheredRockSolidVolume = reader.ReadDouble();
                data.InitialSolidVolume = reader.ReadDouble();
                data.FinalSolidVolume = reader.ReadDouble();
                data.LimitedTransferCellSteps = reader.ReadInt64();
                GridReader grid = new GridReader(reader, resolution);
                grid.Floats(data.BedrockElevation);
                Color[,] thickness = new Color[resolution, resolution];
                for (int layer = 0; layer < ProceduralSedimentLayers.Count; layer++)
                {
                    grid.Colors(thickness, false);
                    for (int z = 0; z < resolution; z++)
                        for (int x = 0; x < resolution; x++)
                            data.Sediments.Set(layer, x, z, thickness[z, x]);
                }
                Color[,] values = new Color[resolution, resolution];
                grid.Colors(values, true);
                data.Materials.RestoreCoverage(values);
                int layerCount = reader.ReadInt32();
                if (layerCount < 0 || layerCount > 64) throw new InvalidDataException("The saved material layer count is invalid.");
                for (int index = 0; index < layerCount; index++)
                {
                    ProceduralMaterialLayer layer = data.Materials.GetOrCreateLayer(reader.ReadString());
                    grid.Colors(values, true);
                    layer.RestoreDeltas(values);
                }
                data.SourceSubstrateClasses = grid.Bytes();
                data.SourceInterpolationFlags = grid.Bytes();
                return data;
            }
        }

        private static void WriteVector(BinaryWriter writer, Vector3 value)
        {
            writer.Write(value.x);
            writer.Write(value.y);
            writer.Write(value.z);
        }

        private static Vector3 ReadVector(BinaryReader reader)
        {
            return new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        }

        /// <summary>Writes grids one row at a time as raw little-endian floats, which is far faster than one call per value.</summary>
        private sealed class GridWriter
        {
            private readonly BinaryWriter writer;
            private readonly int resolution;
            private readonly float[] row;
            private readonly byte[] rowBytes;

            public GridWriter(BinaryWriter writer, int resolution)
            {
                this.writer = writer;
                this.resolution = resolution;
                row = new float[resolution * 4];
                rowBytes = new byte[row.Length * sizeof(float)];
            }

            public void Floats(float[,] values)
            {
                for (int z = 0; z < resolution; z++)
                {
                    for (int x = 0; x < resolution; x++) row[x] = values[z, x];
                    Flush(resolution);
                }
            }

            public void Colors(Color[,] values, bool includeRed)
            {
                int channels = 3;
                if (includeRed) channels = 4;
                for (int z = 0; z < resolution; z++)
                {
                    int index = 0;
                    for (int x = 0; x < resolution; x++)
                    {
                        Color value = values[z, x];
                        if (includeRed) row[index++] = value.r;
                        row[index++] = value.g;
                        row[index++] = value.b;
                        row[index++] = value.a;
                    }
                    Flush(resolution * channels);
                }
            }

            public void Bytes(byte[,] values)
            {
                writer.Write(values != null);
                if (values == null) return;
                byte[] flat = new byte[values.Length];
                Buffer.BlockCopy(values, 0, flat, 0, flat.Length);
                writer.Write(flat);
            }

            private void Flush(int count)
            {
                Buffer.BlockCopy(row, 0, rowBytes, 0, count * sizeof(float));
                writer.Write(rowBytes, 0, count * sizeof(float));
            }
        }

        private sealed class GridReader
        {
            private readonly BinaryReader reader;
            private readonly int resolution;
            private readonly float[] row;

            public GridReader(BinaryReader reader, int resolution)
            {
                this.reader = reader;
                this.resolution = resolution;
                row = new float[resolution * 4];
            }

            public void Floats(float[,] values)
            {
                for (int z = 0; z < resolution; z++)
                {
                    Fill(resolution);
                    for (int x = 0; x < resolution; x++) values[z, x] = row[x];
                }
            }

            public void Colors(Color[,] values, bool includeRed)
            {
                int channels = 3;
                if (includeRed) channels = 4;
                for (int z = 0; z < resolution; z++)
                {
                    Fill(resolution * channels);
                    int index = 0;
                    for (int x = 0; x < resolution; x++)
                    {
                        float red = 0.0f;
                        if (includeRed) red = row[index++];
                        float green = row[index++];
                        float blue = row[index++];
                        values[z, x] = new Color(red, green, blue, row[index++]);
                    }
                }
            }

            public byte[,] Bytes()
            {
                if (!reader.ReadBoolean()) return null;
                byte[] flat = ReadExactly(resolution * resolution);
                byte[,] values = new byte[resolution, resolution];
                Buffer.BlockCopy(flat, 0, values, 0, flat.Length);
                return values;
            }

            private void Fill(int count)
            {
                byte[] bytes = ReadExactly(count * sizeof(float));
                Buffer.BlockCopy(bytes, 0, row, 0, bytes.Length);
            }

            private byte[] ReadExactly(int count)
            {
                byte[] bytes = reader.ReadBytes(count);
                if (bytes.Length != count) throw new EndOfStreamException("The saved procedural location is incomplete.");
                return bytes;
            }
        }
    }
}
