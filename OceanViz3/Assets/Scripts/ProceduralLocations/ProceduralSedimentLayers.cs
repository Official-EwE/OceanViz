using System;
using System.Collections.Generic;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Finite bulk sediment above the permanent rock foundation. Six strata run bottom to top:
    /// assumed gravel, assumed sand, mapped/formed substrate, active mixture, deposited mud coating, and deposited sand cover.
    /// RGBA stores 0/sand/gravel/mud thickness in metres, never normalized material weights.
    /// </summary>
    public sealed class ProceduralSedimentLayers
    {
        public const int Count = 6;
        public const int Deposits = 3;
        public const int MudCoating = 4;
        public const int SandCoating = 5;
        public const float VisibleCoatingDepth = 0.04f;
        public const float MudCoatingDepth = 0.001f;
        // About ten default sand diameters; an explicit visual/supply shielding assumption.
        public const float SandCoatingDepth = 0.003f;
        private readonly List<Color[,]> layers = new List<Color[,]>();
        public IReadOnlyList<Color[,]> Layers => layers;
        public int Resolution { get; }

        public ProceduralSedimentLayers(int resolution)
        {
            Debug.Assert(resolution >= 3, "Sediment strata require a valid grid.");
            Resolution = resolution;
            for (int i = 0; i < Count; i++) layers.Add(new Color[resolution, resolution]);
        }

        public Color TotalAt(int x, int z)
        {
            Color total = new Color(0, 0, 0, 0);
            foreach (Color[,] layer in layers) total += layer[z, x];
            return total;
        }

        public float ThicknessAt(int x, int z)
        {
            Color total = TotalAt(x, z);
            return total.g + total.b + total.a;
        }

        public void Set(int layer, int x, int z, Color thickness)
        {
            bool valid = thickness.r == 0 && ProceduralSubstrateData.IsFinite(thickness.g) &&
                ProceduralSubstrateData.IsFinite(thickness.b) && ProceduralSubstrateData.IsFinite(thickness.a) &&
                thickness.g >= 0 && thickness.b >= 0 && thickness.a >= 0;
            if (layer == MudCoating) valid = valid && thickness.g == 0 && thickness.b == 0;
            if (layer == SandCoating) valid = valid && thickness.b == 0 && thickness.a == 0;
            Debug.Assert(valid, "Sediment thickness must be finite and nonnegative; rock is a separate foundation.");
            if (!valid) throw new ArgumentOutOfRangeException(nameof(thickness));
            layers[layer][z, x] = thickness;
        }

        public void Initialize(int x, int z, Color coverage, ProceduralLocationRequest request)
        {
            float mobileArea = coverage.g + coverage.b + coverage.a;
            Color basalGravel = new Color(0, 0, request.sedimentCoarseDepth * 0.5f * mobileArea, 0);
            Color buriedSand = new Color(0, request.sedimentSandDepth * 0.5f * mobileArea, 0, 0);
            Color surface = new Color(0, request.sedimentSandDepth * coverage.g,
                request.sedimentCoarseDepth * coverage.b, request.sedimentMudDepth * coverage.a);
            Color total = basalGravel + buriedSand + surface;
            float thickness = total.g + total.b + total.a;
            float scale = 1;
            if (coverage.r > 0 && thickness > 0)
            {
                // SurfaceCoverage transmits exp(-total thickness / coating depth) of rock.
                // Invert that same rule so initial cover cannot bury the authored rock exposure.
                // Scale every stratum: buried sand must not hide rock after thinning the surface.
                float maximumCover = -VisibleCoatingDepth * Mathf.Log(coverage.r);
                scale = Mathf.Min(1, maximumCover / thickness);
            }
            Set(0, x, z, basalGravel * scale);
            Set(1, x, z, buriedSand * scale);
            Set(2, x, z, surface * scale);
            Set(3, x, z, new Color(0, 0, 0, 0));
            Set(MudCoating, x, z, new Color(0, 0, 0, 0));
            Set(SandCoating, x, z, new Color(0, 0, 0, 0));
        }

        public Color SurfaceCoverage(int x, int z)
        {
            Color surface = SurfaceSupply(x, z);
            float total = surface.g + surface.b + surface.a;
            Color result = new Color(1, 0, 0, 0);
            // Rock exposure still follows total cover. The loose-material composition comes
            // from the same finite surface zone used by marine transport, never the buried column.
            float coating = layers[MudCoating][z, x].a;
            float sand = layers[SandCoating][z, x].g;
            if (total > 0)
            {
                float cover = 0;
                for (int layer = 0; layer <= Deposits; layer++)
                {
                    Color thickness = layers[layer][z, x];
                    cover += thickness.g + thickness.b + thickness.a;
                }
                float rock = Mathf.Exp(-cover / VisibleCoatingDepth);
                surface *= (1 - rock) / total;
                surface.r = rock;
                result = surface;
            }
            float opacity = 1 - Mathf.Exp(-coating / MudCoatingDepth);
            result = Color.Lerp(result, new Color(0, 0, 0, 1), opacity);
            float sandOpacity = 1 - Mathf.Exp(-sand / SandCoatingDepth);
            return Color.Lerp(result, new Color(0, 1, 0, 0), sandOpacity);
        }

        /// <summary>Top-down inventory inside the finite granular mixing depth, below deposited mud and sand covers.</summary>
        public Color SurfaceSupply(int x, int z)
        {
            Color result = new Color(0, 0, 0, 0);
            float remaining = LayeredSedimentSettings.MarineActiveLayerDepth;
            for (int layer = Deposits; layer >= 0; layer--)
            {
                Color thickness = layers[layer][z, x];
                float total = thickness.g + thickness.b + thickness.a;
                if (total > 0 && remaining > 0)
                {
                    float take = Mathf.Min(remaining, total);
                    result += thickness * (take / total);
                    remaining = Mathf.Max(0, remaining - take);
                }
            }
            return result;
        }

        public void CopyTo(ProceduralSedimentLayers target)
        {
            Debug.Assert(target.Resolution == Resolution, "Sediment snapshot grid sizes must agree.");
            for (int i = 0; i < Count; i++) Array.Copy(layers[i], target.layers[i], layers[i].Length);
        }

        public float[,] GetThicknessGrid(int materialId)
        {
            Debug.Assert(materialId >= 2 && materialId <= 4, "Only sand, gravel and mud have mobile thickness.");
            float[,] result = new float[Resolution, Resolution];
            for (int z = 0; z < Resolution; z++)
                for (int x = 0; x < Resolution; x++) result[z, x] = MaterialThicknessAt(materialId, x, z);
            return result;
        }

        public float MaterialThicknessAt(int materialId, int x, int z)
        {
            Color total = TotalAt(x, z);
            if (materialId == 2) return total.g;
            if (materialId == 3) return total.b;
            if (materialId == 4) return total.a;
            throw new ArgumentOutOfRangeException(nameof(materialId));
        }

        public Vector3 SolidVolumes(float cellSize)
        {
            double sand = 0, coarse = 0, mud = 0;
            foreach (Color[,] layer in layers)
                foreach (Color value in layer) { sand += value.g; coarse += value.b; mud += value.a; }
            double factor = cellSize * cellSize * (1 - MarineErosionSettings.Porosity);
            return new Vector3((float)(sand * factor), (float)(coarse * factor), (float)(mud * factor));
        }
    }
}
