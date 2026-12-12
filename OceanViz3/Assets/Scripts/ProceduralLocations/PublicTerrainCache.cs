using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>Stores validated numerical grids outside the installation, with checksummed buffers and atomic publication.</summary>
    internal static class PublicTerrainCache
    {
        private static readonly HashSet<string> inspected = new HashSet<string>();
        public static string DirectoryPath => Path.Combine(Application.persistentDataPath, "PublicTerrainCache", "v1");

        public static string Hash(byte[] bytes)
        {
            using (SHA256 algorithm = SHA256.Create())
                return BitConverter.ToString(algorithm.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        public static void LoadSaved()
        {
            if (!Directory.Exists(DirectoryPath)) return; // A fresh installation has no saved downloads.
            string[] directories;
            try { directories = Directory.GetDirectories(DirectoryPath, "map-*"); }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                Debug.LogWarning("[PublicTerrainCache] Cannot read saved downloads: " + exception.Message);
                return;
            }
            foreach (string directory in directories)
            {
                if (!inspected.Add(directory)) continue;
                try
                {
                    PublicTerrainDataset dataset = PublicTerrainDataset.ReadDirectory(directory, true);
                    PublicTerrainDataset.Register(dataset);
                }
                catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException ||
                    exception is ArgumentException || exception is OverflowException)
                {
                    Debug.LogWarning("[PublicTerrainCache] Cannot use saved map '" + directory + "': " + exception.Message +
                        " Generate will download missing data again.");
                }
            }
        }

        public static void Save(PublicTerrainDataset dataset, byte[] heights, byte[] classes, byte[] flags)
        {
            string token = Guid.NewGuid().ToString("N");
            string staging = Path.Combine(DirectoryPath, "pending-" + token);
            string destination = Path.Combine(DirectoryPath, "map-" + token);
            try
            {
                Directory.CreateDirectory(staging);
                dataset.Source.bufferSha256 = new[] { Hash(heights), Hash(classes), Hash(flags) };
                File.WriteAllBytes(Path.Combine(staging, "elevation.bytes"), heights);
                File.WriteAllBytes(Path.Combine(staging, "substrate.bytes"), classes);
                File.WriteAllBytes(Path.Combine(staging, "interpolation.bytes"), flags);
                File.WriteAllText(Path.Combine(staging, "manifest.json"), JsonUtility.ToJson(dataset.Source, true));
                Directory.Move(staging, destination);
                inspected.Add(destination);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                // The validated in-memory result remains usable when disk storage is unavailable.
                Debug.LogWarning("[PublicTerrainCache] Download succeeded, but saving it for offline reuse failed: " + exception.Message);
            }
        }
    }
}
