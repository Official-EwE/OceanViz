using System;
using System.IO;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Bundled overview of public material polygons from the same GTK archive used by downloads.
    /// It restricts map picking; its coarse pixels do not guarantee a complete depth/material patch.
    /// </summary>
    public static class PublicTerrainCoverage
    {
        [Serializable]
        private sealed class Metadata
        {
            public int schemaVersion;
            public int width;
            public int height;
            public Extent extent;
        }

        [Serializable]
        private sealed class Extent
        {
            public double xmin;
            public double ymin;
            public double xmax;
            public double ymax;
        }

        private static Metadata metadata;
        private static Texture2D image;
        private static Color32[] pixels;
        public static Texture2D Image { get { Load(); return image; } }
        public static double West { get { Load(); return metadata.extent.xmin; } }
        public static double East { get { Load(); return metadata.extent.xmax; } }
        public static double South { get { Load(); return metadata.extent.ymin; } }
        public static double North { get { Load(); return metadata.extent.ymax; } }

        public static bool HasMappedMaterial(double latitude, double longitude)
        {
            if (!PublicTerrainDownload.IsWithinSearchRegion(latitude, longitude)) return false;
            Load();
            double u = (longitude - West) / (East - West);
            double v = (latitude - South) / (North - South);
            if (u < 0 || u >= 1 || v < 0 || v >= 1) return false;
            int x = (int)(u * image.width);
            int y = (int)(v * image.height);
            return pixels[y * image.width + x].a > 0;
        }

        private static void Load()
        {
            if (image != null) return; // The immutable overview is shared by all popup instances.
            TextAsset source = Resources.Load<TextAsset>("Maps/MaterialCoverage");
            Texture2D loadedImage = Resources.Load<Texture2D>("Maps/MaterialCoverage");
            Debug.Assert(source != null && loadedImage != null, "The map picker requires its attributed material coverage overview.");
            if (source == null || loadedImage == null) throw new InvalidDataException("The bundled material coverage overview is missing.");
            Metadata loadedMetadata = JsonUtility.FromJson<Metadata>(source.text);
            bool valid = loadedMetadata != null && loadedMetadata.schemaVersion == 1 && loadedMetadata.extent != null &&
                loadedMetadata.width == loadedImage.width && loadedMetadata.height == loadedImage.height &&
                loadedMetadata.extent.xmin < loadedMetadata.extent.xmax && loadedMetadata.extent.ymin < loadedMetadata.extent.ymax;
            Debug.Assert(valid, "The material coverage metadata does not match its image.");
            if (!valid) throw new InvalidDataException("Invalid material coverage overview metadata.");
            Color32[] loadedPixels = loadedImage.GetPixels32();
            metadata = loadedMetadata;
            pixels = loadedPixels;
            image = loadedImage;
        }
    }
}
