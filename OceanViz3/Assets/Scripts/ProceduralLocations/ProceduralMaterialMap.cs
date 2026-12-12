using System;
using System.Collections.Generic;
using UnityEngine;

namespace OceanViz3
{
    public enum TerrainMaterialBlend
    {
        Replace,
        Blend,
        Add,
        Subtract,
        Multiply,
        Maximum,
        Minimum
    }

    /// <summary>
    /// Shared continuous RGBA surface weights (rock, sand, gravel, mud). Every generation
    /// layer writes through the same normalized blend contract. Layer deltas retain signed
    /// contributions for export/debugging; physical sediment thickness is a separate quantity.
    /// </summary>
    public sealed class ProceduralMaterialMap
    {
        private readonly Color[,] coverage;
        private readonly List<ProceduralMaterialLayer> layers = new List<ProceduralMaterialLayer>();
        public int Resolution { get; }
        public IReadOnlyList<ProceduralMaterialLayer> Layers => layers;

        public ProceduralMaterialMap(int resolution)
        {
            Debug.Assert(resolution >= 3, "Material maps require a connected grid.");
            if (resolution < 3) throw new ArgumentOutOfRangeException(nameof(resolution));
            Resolution = resolution;
            coverage = new Color[resolution, resolution];
            for (int z = 0; z < resolution; z++)
                for (int x = 0; x < resolution; x++)
                    coverage[z, x] = new Color(1.0f, 0.0f, 0.0f, 0.0f);
        }

        public Color CoverageAt(int x, int z) => coverage[z, x];
        internal Color[,] Coverage => coverage;

        /// <summary>Restores saved, already normalized weights exactly; used only when loading a saved generation.</summary>
        internal void RestoreCoverage(Color[,] saved)
        {
            Debug.Assert(saved.GetLength(0) == Resolution && saved.GetLength(1) == Resolution, "Saved coverage must match the grid.");
            Array.Copy(saved, coverage, coverage.Length);
        }

        internal void CopyTo(ProceduralMaterialMap target)
        {
            Debug.Assert(target.Resolution == Resolution && target.layers.Count == 0, "Material snapshots require an empty matching target.");
            Array.Copy(coverage, target.coverage, coverage.Length);
            foreach (ProceduralMaterialLayer layer in layers)
                layer.CopyTo(target.GetOrCreateLayer(layer.Name));
        }

        public ProceduralMaterialLayer GetOrCreateLayer(string name)
        {
            Debug.Assert(!string.IsNullOrWhiteSpace(name), "A material layer requires a name.");
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("A material layer requires a name.", nameof(name));
            foreach (char character in name)
                if (!char.IsLetterOrDigit(character) && character != '-')
                    throw new ArgumentException("Material layer names must contain only letters, digits, and hyphens.", nameof(name));
            foreach (ProceduralMaterialLayer layer in layers)
                if (layer.Name == name) return layer;
            ProceduralMaterialLayer result = new ProceduralMaterialLayer(this, name);
            layers.Add(result);
            return result;
        }

        internal void InitializeCoverage(int x, int z, Color weights)
        {
            coverage[z, x] = Normalize(weights);
        }

        internal Color Paint(int x, int z, Color target, TerrainMaterialBlend mode, float opacity)
        {
            Debug.Assert(ProceduralSubstrateData.IsFinite(opacity) && opacity >= 0.0f && opacity <= 1.0f,
                "Material layer opacity must be finite and between zero and one.");
            if (!ProceduralSubstrateData.IsFinite(opacity) || opacity < 0.0f || opacity > 1.0f)
                throw new ArgumentOutOfRangeException(nameof(opacity));
            Color before = coverage[z, x];
            target = Normalize(target);
            Color result;
            switch (mode)
            {
                case TerrainMaterialBlend.Replace:
                case TerrainMaterialBlend.Blend: result = target; break;
                case TerrainMaterialBlend.Add: result = before + target; break;
                case TerrainMaterialBlend.Subtract:
                    result = new Color(Mathf.Max(0.0f, before.r - target.r), Mathf.Max(0.0f, before.g - target.g),
                        Mathf.Max(0.0f, before.b - target.b), Mathf.Max(0.0f, before.a - target.a));
                    break;
                case TerrainMaterialBlend.Multiply: result = before * target; break;
                case TerrainMaterialBlend.Maximum:
                    result = new Color(Mathf.Max(before.r, target.r), Mathf.Max(before.g, target.g),
                        Mathf.Max(before.b, target.b), Mathf.Max(before.a, target.a));
                    break;
                case TerrainMaterialBlend.Minimum:
                    result = new Color(Mathf.Min(before.r, target.r), Mathf.Min(before.g, target.g),
                        Mathf.Min(before.b, target.b), Mathf.Min(before.a, target.a));
                    break;
                default: throw new ArgumentOutOfRangeException(nameof(mode));
            }
            coverage[z, x] = Normalize(Color.LerpUnclamped(before, result, opacity));
            return coverage[z, x] - before;
        }

        public static Color RockAndSand(float sandCoverage)
        {
            Debug.Assert(ProceduralSubstrateData.IsFinite(sandCoverage), "Sand coverage must be finite.");
            if (!ProceduralSubstrateData.IsFinite(sandCoverage)) throw new ArgumentOutOfRangeException(nameof(sandCoverage));
            float sand = Mathf.Clamp01(sandCoverage);
            return new Color(1.0f - sand, sand, 0.0f, 0.0f);
        }

        public static Color WithSandCoverage(Color previous, float sandCoverage)
        {
            float sand = Mathf.Clamp01(sandCoverage);
            float other = previous.r + previous.b + previous.a;
            if (other <= 0.000001f) return RockAndSand(sand);
            float scale = (1.0f - sand) / other;
            return new Color(previous.r * scale, sand, previous.b * scale, previous.a * scale);
        }

        private static Color Normalize(Color weights)
        {
            bool valid = ProceduralSubstrateData.IsFinite(weights.r) && ProceduralSubstrateData.IsFinite(weights.g) &&
                ProceduralSubstrateData.IsFinite(weights.b) && ProceduralSubstrateData.IsFinite(weights.a) &&
                weights.r >= 0.0f && weights.g >= 0.0f && weights.b >= 0.0f && weights.a >= 0.0f;
            float total = weights.r + weights.g + weights.b + weights.a;
            Debug.Assert(valid && ProceduralSubstrateData.IsFinite(total) && total > 0.0f,
                "Material weights must be finite, nonnegative, and have positive total coverage.");
            if (!valid || !ProceduralSubstrateData.IsFinite(total) || total <= 0.0f)
                throw new ArgumentException("Invalid surface material weights.", nameof(weights));
            return weights / total;
        }
    }

    /// <summary>One named generation layer's writer and signed change to the shared material map.</summary>
    public sealed class ProceduralMaterialLayer
    {
        private readonly ProceduralMaterialMap map;
        private readonly Color[,] delta;
        public string Name { get; }
        internal ProceduralMaterialMap Owner => map;

        internal ProceduralMaterialLayer(ProceduralMaterialMap owner, string name)
        {
            map = owner;
            Name = name;
            delta = new Color[map.Resolution, map.Resolution];
        }

        public Color DeltaAt(int x, int z) => delta[z, x];
        internal Color[,] Deltas => delta;

        /// <summary>Restores a saved signed contribution; used only when loading a saved generation.</summary>
        internal void RestoreDeltas(Color[,] saved)
        {
            Debug.Assert(saved.GetLength(0) == map.Resolution && saved.GetLength(1) == map.Resolution, "Saved deltas must match the grid.");
            Array.Copy(saved, delta, delta.Length);
        }

        internal void CopyTo(ProceduralMaterialLayer target) => Array.Copy(delta, target.delta, delta.Length);

        public void Paint(int x, int z, Color weights, TerrainMaterialBlend mode = TerrainMaterialBlend.Blend, float opacity = 1.0f)
        {
            delta[z, x] += map.Paint(x, z, weights, mode, opacity);
        }
    }
}
