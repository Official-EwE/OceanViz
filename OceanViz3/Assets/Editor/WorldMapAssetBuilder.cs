using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace OceanViz3.Editor
{
    /// <summary>Bakes attributed land polygons into a runtime texture, keeping coastline geometry out of UI Toolkit mesh buffers.</summary>
    public static class WorldMapAssetBuilder
    {
        private const int Width = 2048;
        private const int Height = 1024;

        [MenuItem("Tools/OceanViz/Rebuild Coordinate Picker Map")]
        public static void Rebuild()
        {
            JObject source = JObject.Parse(File.ReadAllText("Tools/MapData/WorldLand.json"));
            Debug.Assert((int)source["schemaVersion"] == 1, "Unexpected world map source schema.");
            Color32[] pixels = new Color32[Width * Height];
            Color32 land = new Color32(68, 89, 98, 255);
            List<float> intersections = new List<float>();
            foreach (JToken polygon in source["polygons"])
            {
                List<Vector2[]> rings = new List<Vector2[]>();
                float minimumY = Height;
                float maximumY = 0;
                foreach (JToken ring in polygon["rings"])
                {
                    JArray coordinates = (JArray)ring["xy"];
                    Vector2[] points = new Vector2[coordinates.Count / 2];
                    for (int i = 0; i < points.Length; i++)
                    {
                        points[i] = new Vector2(((float)coordinates[i * 2] + 180) * Width / 360,
                            ((float)coordinates[i * 2 + 1] + 90) * Height / 180);
                        minimumY = Mathf.Min(minimumY, points[i].y);
                        maximumY = Mathf.Max(maximumY, points[i].y);
                    }
                    rings.Add(points);
                }
                for (int y = Mathf.Max(0, Mathf.FloorToInt(minimumY)); y < Mathf.Min(Height, Mathf.CeilToInt(maximumY)); y++)
                {
                    float scan = y + 0.5f;
                    intersections.Clear();
                    foreach (Vector2[] ring in rings)
                        for (int i = 0; i < ring.Length; i++)
                        {
                            Vector2 a = ring[i];
                            Vector2 b = ring[(i + 1) % ring.Length];
                            if ((a.y <= scan && b.y > scan) || (b.y <= scan && a.y > scan))
                                intersections.Add(a.x + (scan - a.y) * (b.x - a.x) / (b.y - a.y));
                        }
                    intersections.Sort();
                    Debug.Assert(intersections.Count % 2 == 0, "A map polygon has unmatched scanline crossings.");
                    for (int i = 0; i < intersections.Count; i += 2)
                        for (int x = Mathf.Max(0, Mathf.CeilToInt(intersections[i] - 0.5f));
                            x < Mathf.Min(Width, Mathf.CeilToInt(intersections[i + 1] - 0.5f)); x++)
                            pixels[y * Width + x] = land;
                }
            }
            const string path = "Assets/Resources/Maps/WorldLand.png";
            Texture2D image = new Texture2D(Width, Height, TextureFormat.RGBA32, false);
            try
            {
                image.SetPixels32(pixels);
                image.Apply(false, false);
                File.WriteAllBytes(path, image.EncodeToPNG());
            }
            finally { Object.DestroyImmediate(image); }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            TextureImporter importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Default;
            importer.textureCompression = TextureImporterCompression.Uncompressed;
            importer.mipmapEnabled = false;
            importer.isReadable = false;
            importer.alphaIsTransparency = true;
            importer.wrapMode = TextureWrapMode.Clamp;
            importer.filterMode = FilterMode.Bilinear;
            importer.maxTextureSize = Width;
            importer.SaveAndReimport();
            BuildMaterialCoverage();
            const string obsoleteVector = "Assets/Resources/Maps/WorldLand.asset";
            if (AssetDatabase.LoadMainAssetAtPath(obsoleteVector) != null)
            {
                bool deleted = AssetDatabase.DeleteAsset(obsoleteVector);
                Debug.Assert(deleted, "Could not remove the replaced coordinate-picker vector asset.");
                if (!deleted) throw new IOException("Could not remove the replaced coordinate-picker vector asset.");
            }
            Debug.Log("[WorldMapAssetBuilder] Rebuilt the coordinate-picker image from its attributed source.");
        }

        private static void BuildMaterialCoverage()
        {
            Texture2D source = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            const string path = "Assets/Resources/Maps/MaterialCoverage.png";
            try
            {
                if (!source.LoadImage(File.ReadAllBytes("Tools/MapData/MaterialCoverageSource.png")))
                    throw new InvalidDataException("The material coverage source is not a readable image.");
                Color32[] pixels = source.GetPixels32();
                for (int i = 0; i < pixels.Length; i++)
                    if (pixels[i].a > 0) pixels[i] = new Color32(70, 210, 180, 170);
                source.SetPixels32(pixels);
                source.Apply(false, false);
                File.WriteAllBytes(path, source.EncodeToPNG());
            }
            finally { Object.DestroyImmediate(source); }
            File.Copy("Tools/MapData/MaterialCoverageSource.json", "Assets/Resources/Maps/MaterialCoverage.json", true);
            AssetDatabase.ImportAsset("Assets/Resources/Maps/MaterialCoverage.json", ImportAssetOptions.ForceUpdate);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            TextureImporter importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureCompression = TextureImporterCompression.Uncompressed;
            importer.mipmapEnabled = false;
            importer.isReadable = true;
            importer.alphaIsTransparency = true;
            importer.wrapMode = TextureWrapMode.Clamp;
            importer.filterMode = FilterMode.Point;
            importer.npotScale = TextureImporterNPOTScale.None;
            importer.maxTextureSize = 2048;
            importer.SaveAndReimport();
        }
    }
}
