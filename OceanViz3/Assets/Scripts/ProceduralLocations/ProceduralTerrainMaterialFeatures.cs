using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Metre-based terrain feature masks. Multi-scale convexity/concavity and local slope
    /// complement the formation sampler's native ridge map without unrelated texture noise.
    /// The rules are synthetic surface classification, not inferred measured geology.
    /// </summary>
    public static class ProceduralTerrainMaterialFeatures
    {
        public static float SlopeDegrees(float[,] heights, int x, int z, float spacing)
        {
            int resolution = heights.GetLength(0);
            int left = Mathf.Max(0, x - 1);
            int right = Mathf.Min(resolution - 1, x + 1);
            int bottom = Mathf.Max(0, z - 1);
            int top = Mathf.Min(resolution - 1, z + 1);
            float dx = (heights[z, right] - heights[z, left]) / ((right - left) * spacing);
            float dz = (heights[top, x] - heights[bottom, x]) / ((top - bottom) * spacing);
            return Mathf.Atan(Mathf.Sqrt(dx * dx + dz * dz)) * Mathf.Rad2Deg;
        }

        public static float Relief(float[,] heights, int x, int z, float spacing, float radiusMetres)
        {
            int resolution = heights.GetLength(0);
            int radius = Mathf.Max(1, Mathf.RoundToInt(radiusMetres / spacing));
            // Linear extension preserves a planar slope at domain edges instead of creating false ridges.
            float surrounding = (SampleX(heights, x - radius, z, resolution) + SampleX(heights, x + radius, z, resolution) +
                SampleZ(heights, x, z - radius, resolution) + SampleZ(heights, x, z + radius, resolution)) * 0.25f;
            return heights[z, x] - surrounding;
        }

        /// <summary>
        /// Sand share for the formation's material contribution. Bump radii and their contrast scale
        /// with the formation's gully width and depth, so wide or shallow formations still classify.
        /// </summary>
        public static float FormationSand(float[,] heights, int x, int z, float spacing, float nativeRidge,
            float gullyWidthMetres, float gullyReliefMetres)
        {
            Debug.Assert(gullyWidthMetres > 0.0f && gullyReliefMetres >= 0.0f, "Formation materials require a gully scale.");
            float slope = SlopeDegrees(heights, x, z, spacing);
            float steep = Mathf.SmoothStep(0.0f, 1.0f, Mathf.InverseLerp(6.0f, 42.0f, slope));
            float fineRelief = Relief(heights, x, z, spacing, Mathf.Max(spacing, gullyWidthMetres * 0.125f));
            float broadRelief = Relief(heights, x, z, spacing, gullyWidthMetres * 0.5f);
            float fineContrast = Mathf.Max(0.15f, gullyReliefMetres * 0.1f);
            float broadContrast = Mathf.Max(0.6f, gullyReliefMetres * 0.4f);
            float signedRelief = fineRelief / (fineContrast + Mathf.Abs(fineRelief)) * 0.65f +
                broadRelief / (broadContrast + Mathf.Abs(broadRelief)) * 0.35f;
            float rock = 0.5f + Mathf.Clamp(nativeRidge, -1.0f, 1.0f) * 0.36f + steep * 0.35f + signedRelief * 0.3f;
            // A broad continuous response preserves middle values along flanks and channel margins.
            return Mathf.Clamp01(1.0f - rock);
        }

        /// <summary>
        /// Material-aware four-channel surface coverage for Procedural Formation.
        /// Keeps flat sand and mud as sediment instead of painting rock stripes across plains,
        /// sharpens rocky outcrops and sediment-filled hollows across rock/sediment transitions,
        /// and collects thin sediment pockets inside deep rock crevices while keeping ledges bare rock.
        /// </summary>
        public static Color FormationCoverage(Color unwarpedBase, Color warpedBase, float[,] heights, int x, int z,
            float spacing, float nativeRidge, float gullyWidthMetres, float gullyReliefMetres, out float opacity)
        {
            Debug.Assert(gullyWidthMetres > 0.0f && gullyReliefMetres >= 0.0f, "Formation materials require a gully scale.");
            float slope = SlopeDegrees(heights, x, z, spacing);
            float steep = Mathf.SmoothStep(0.0f, 1.0f, Mathf.InverseLerp(10.0f, 40.0f, slope));
            float fineRelief = Relief(heights, x, z, spacing, Mathf.Max(spacing, gullyWidthMetres * 0.125f));
            float broadRelief = Relief(heights, x, z, spacing, gullyWidthMetres * 0.5f);
            float fineContrast = Mathf.Max(0.15f, gullyReliefMetres * 0.12f);
            float broadContrast = Mathf.Max(0.55f, gullyReliefMetres * 0.42f);
            float signedRelief = fineRelief / (fineContrast + Mathf.Abs(fineRelief)) * 0.65f +
                broadRelief / (broadContrast + Mathf.Abs(broadRelief)) * 0.35f;
            float feature = Mathf.Clamp(Mathf.Clamp(nativeRidge, -1.0f, 1.0f) * 0.55f + signedRelief * 0.45f, -1.0f, 1.0f);

            // Preserve the local sediment mix (sand/coarse/mud) for hollows and rock crevices.
            float sedimentSum = warpedBase.g + warpedBase.b + warpedBase.a;
            Color infillSediment;
            if (sedimentSum > 0.02f)
            {
                infillSediment = new Color(0.0f, warpedBase.g / sedimentSum, warpedBase.b / sedimentSum, warpedBase.a / sedimentSum);
            }
            else
            {
                infillSediment = new Color(0.0f, 0.78f, 0.22f, 0.0f);
            }

            float targetRock = warpedBase.r;
            if (warpedBase.r > 0.04f)
            {
                // Transition zones sharpen: protruding outcrops become bare rock, lows fill with local sediment.
                float borderBand = 1.0f - Mathf.Abs(warpedBase.r * 2.0f - 1.0f);
                float rockShift = (feature * 0.78f + steep * 0.42f) * (0.28f + 0.72f * borderBand);
                // Deep channels and hollows between chunky rocky outcrops collect realistic pockets of infill sediment.
                float crevice = Mathf.SmoothStep(0.0f, 1.0f, Mathf.InverseLerp(-0.14f, -0.68f, feature)) * (1.0f - steep * 0.78f);
                float creviceFill = crevice * 0.44f * Mathf.SmoothStep(0.35f, 0.95f, warpedBase.r);
                targetRock = Mathf.Clamp01(warpedBase.r + rockShift - creviceFill);
            }
            else
            {
                // Pure sediment stays sediment on gentle ground; only genuinely steep walls expose underlying rock.
                float steepExposure = Mathf.SmoothStep(0.0f, 1.0f, Mathf.InverseLerp(0.28f, 0.85f, steep));
                float ridgeExposure = Mathf.Clamp01(0.35f + feature * 0.65f);
                targetRock = Mathf.Clamp01(warpedBase.r + steepExposure * ridgeExposure * 0.52f);
            }

            Color targetSediment = infillSediment;
            // In coarse-sediment areas, hollows between gravel hummocks collect a subtle dusting of sand.
            if (warpedBase.b > 0.25f && feature < -0.10f)
            {
                float hollow = Mathf.SmoothStep(0.0f, 1.0f, Mathf.InverseLerp(-0.10f, -0.70f, feature));
                targetSediment = Color.Lerp(infillSediment, new Color(0.0f, 1.0f, 0.0f, 0.0f), hollow * 0.24f * warpedBase.b);
            }

            float nonRock = 1.0f - targetRock;
            Color target = new Color(targetRock, targetSediment.g * nonRock, targetSediment.b * nonRock, targetSediment.a * nonRock);
            float maxDelta = Mathf.Max(
                Mathf.Max(Mathf.Abs(target.r - unwarpedBase.r), Mathf.Abs(target.g - unwarpedBase.g)),
                Mathf.Max(Mathf.Abs(target.b - unwarpedBase.b), Mathf.Abs(target.a - unwarpedBase.a)));
            opacity = Mathf.Clamp01(maxDelta * 2.5f);
            return target;
        }

        private static float SampleX(float[,] heights, int x, int z, int resolution)
        {
            if (x < 0) return heights[z, 0] + x * (heights[z, 1] - heights[z, 0]);
            if (x >= resolution) return heights[z, resolution - 1] + (x - resolution + 1) *
                (heights[z, resolution - 1] - heights[z, resolution - 2]);
            return heights[z, x];
        }

        private static float SampleZ(float[,] heights, int x, int z, int resolution)
        {
            if (z < 0) return heights[0, x] + z * (heights[1, x] - heights[0, x]);
            if (z >= resolution) return heights[resolution - 1, x] + (z - resolution + 1) *
                (heights[resolution - 1, x] - heights[resolution - 2, x]);
            return heights[z, x];
        }
    }
}
