using System;
using System.Collections;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;

namespace OceanViz3.Editor
{
    /// <summary>
    /// Analytical and actual GPU validation of marine sediment invariants, directionality,
    /// repeatability, map coordinates, and resource cleanup. Results are working data in Library.
    /// </summary>
    public static class MarineErosionValidation
    {
        private static IEnumerator running;
        public static string Status { get; private set; } = "Idle";
        public static string Result { get; private set; } = string.Empty;

        [MenuItem("Tools/OceanViz/Validate Marine Erosion")]
        public static void Run()
        {
            if (EditorApplication.isPlaying) throw new InvalidOperationException("Run marine GPU validation in Edit Mode so resource destruction is immediate and deterministic.");
            if (running != null) throw new InvalidOperationException("Marine validation is already running.");
            Status = "Running";
            Result = string.Empty;
            running = Flatten(Validate());
            EditorApplication.update += Tick;
        }

        private static void Tick()
        {
            try
            {
                if (running.MoveNext())
                {
                    EditorApplication.QueuePlayerLoopUpdate();
                    UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
                    return;
                }
                Status = "Passed";
                Result = "Passed: analytical thresholds, settling, substrate coordinates, coverage, dry bed, zero current, " +
                    "subcritical current, fixed bedrock, mass conservation, east/west transport, repeatability, " +
                    "bounded smooth current variation, varying-current repeatability, stable turning timesteps, cache dependencies, " +
                    "finite sand-over-mud exposure, material layer composition and terrain features, and cancellation cleanup.";
                Debug.Log("[MarineErosionValidation] " + Result);
                Finish();
            }
            catch (Exception exception)
            {
                Status = "Failed";
                Result = exception.ToString();
                Debug.LogException(exception);
                Finish();
            }
        }

        private static void Finish()
        {
            EditorApplication.update -= Tick;
            (running as IDisposable)?.Dispose();
            running = null;
            File.WriteAllText("Library/MarineErosionValidation.txt", Status + "\n" + Result);
        }

        private static IEnumerator Flatten(IEnumerator routine)
        {
            try
            {
                while (routine.MoveNext())
                {
                    if (routine.Current is IEnumerator child)
                    {
                        IEnumerator nested = Flatten(child);
                        try { while (nested.MoveNext()) yield return nested.Current; }
                        finally { (nested as IDisposable)?.Dispose(); }
                    }
                    else yield return routine.Current;
                }
            }
            finally { (routine as IDisposable)?.Dispose(); }
        }

        private static IEnumerator Validate()
        {
            Check(GpuMarineErosionProcessor.IsSupported, "GPU validation requires compute support.");
            float diameter = 0.0003f;
            float dStar = MarineSedimentPhysics.DimensionlessGrainSize(diameter);
            float critical = MarineSedimentPhysics.CriticalShields(dStar);
            Check(dStar > 7.0f && dStar < 8.0f, "300 micrometre sand has incorrect dimensionless diameter.");
            Check(critical > 0.03f && critical < 0.06f, "Sand movement threshold is implausible.");
            float settling = MarineSedimentPhysics.SettlingVelocity(diameter);
            Check(settling > 0.035f && settling < 0.045f, "300 micrometre sand settling velocity is incorrect.");
            Check(MarineSedimentPhysics.BedLoad(critical, critical, diameter) == 0.0f, "Subcritical bed load must be zero.");
            Check(MarineSedimentPhysics.BedLoad(critical * 2.0f, critical, diameter) > 0.0f, "Supercritical bed load must be positive.");
            ValidateCurrentVariation();
            ValidateMaps();
            ValidateMaterialLayers();
            ProceduralLocationRequest diagonal = Request(1.0f, 45);
            foreach (HydraulicErosionQuality quality in Enum.GetValues(typeof(HydraulicErosionQuality)))
            {
                diagonal.hydraulicErosionQuality = quality;
                MarineErosionSettings settings = MarineErosionSettings.Create(diagonal, 64.0f);
                float courant = (Mathf.Abs(settings.CurrentVelocity.x) + Mathf.Abs(settings.CurrentVelocity.y)) *
                    settings.TimeStepSeconds / settings.CellSizeMetres;
                Check(courant <= 0.40001f, "Diagonal advection must satisfy the combined two-dimensional Courant bound.");
                Check(Mathf.Abs(settings.TimeStepSeconds * settings.Steps - diagonal.marineDurationSeconds) < 0.0001f,
                    "Changing quality must preserve physical exposure duration.");
            }

            ComputeShader shader = Resources.Load<ComputeShader>("Shaders/MarineTerrainErosion");
            Check(shader != null && !ShaderUtil.GetComputeShaderMessages(shader).Any(message => message.severity == ShaderCompilerMessageSeverity.Error),
                "Marine compute shader must compile.");
            foreach (float speed in new[] { 0.0f, 0.02f })
            {
                ProceduralLocationRequest request = Request(speed, 90);
                MarineErosionSettings settings = MarineErosionSettings.Create(request, 64.0f);
                ProceduralSubstrateData data = FlatPatch(settings);
                float[,] original = data.Sediments.GetThicknessGrid(2);
                yield return RunProcessor(shader, data, settings);
                Check(MaxDifference(original, data.Sediments.GetThicknessGrid(2)) < 1e-6f, "A flat bed must not move below the current threshold.");
            }
            ProceduralLocationRequest eastRequest = Request(1.0f, 90);
            MarineErosionSettings eastSettings = MarineErosionSettings.Create(eastRequest, 64.0f);
            ProceduralSubstrateData east = FlatPatch(eastSettings);
            float initialCentroid = CentroidX(east);
            float[,] fixedBed = (float[,])east.BedrockElevation.Clone();
            yield return RunProcessor(shader, east, eastSettings);
            Check(CentroidX(east) > initialCentroid + 0.001f, "An eastward current must transport sediment east.");
            Check(MaxDifference(fixedBed, east.BedrockElevation) == 0.0f, "Bedrock must remain fixed.");
            Check(Math.Abs(east.InitialSolidVolume - east.FinalSolidVolume) < east.InitialSolidVolume * 0.0001,
                "Closed-domain solid volume must be conserved.");
            ProceduralSubstrateData repeat = FlatPatch(eastSettings);
            yield return RunProcessor(shader, repeat, eastSettings);
            Check(MaxDifference(east.Sediments.GetThicknessGrid(2), repeat.Sediments.GetThicknessGrid(2)) == 0.0f, "Same-device identical requests must repeat exactly.");

            ProceduralLocationRequest varyingRequest = Request(1.0f, 90);
            varyingRequest.marineCurrentVariationDegrees = 5;
            MarineErosionSettings varyingSettings = MarineErosionSettings.Create(varyingRequest, 64);
            ProceduralSubstrateData varying = FlatPatch(varyingSettings), varyingRepeat = FlatPatch(varyingSettings);
            yield return RunProcessor(shader, varying, varyingSettings);
            yield return RunProcessor(shader, varyingRepeat, varyingSettings);
            Check(MaxDifference(varying.Sediments.GetThicknessGrid(2), east.Sediments.GetThicknessGrid(2)) > 0.000001f,
                "Direction variation did not change actual GPU sediment transport.");
            for (int material = 2; material <= 4; material++)
                Check(MaxDifference(varying.Sediments.GetThicknessGrid(material), varyingRepeat.Sediments.GetThicknessGrid(material)) == 0,
                    "Time-varying current must repeat exactly on the same device.");

            MarineErosionSettings stillSettings = MarineErosionSettings.Create(Request(0, 90), 64);
            ProceduralSubstrateData covered = FlatPatch(stillSettings);
            for (int z = 0; z < covered.Resolution; z++)
                for (int x = 0; x < covered.Resolution; x++)
                {
                    for (int layer = 0; layer < ProceduralSedimentLayers.Count; layer++)
                        covered.Sediments.Set(layer, x, z, new Color(0, 0, 0, 0));
                    covered.Sediments.Set(ProceduralSedimentLayers.MudCoating, x, z, new Color(0, 0, 0, 0.02f));
                    covered.Sediments.Set(ProceduralSedimentLayers.SandCoating, x, z, new Color(0, 0.02f, 0, 0));
                    covered.BedrockElevation[z, x] = -10.04f;
                }
            yield return RunProcessor(shader, covered, stillSettings);
            Check(covered.Sediments.SurfaceCoverage(16, 16).g > 0.99f,
                "Deposited mud hid the finite sand cover above it.");
            covered.Sediments.Set(ProceduralSedimentLayers.SandCoating, 16, 16, new Color(0, 0, 0, 0));
            Check(covered.Sediments.SurfaceCoverage(16, 16).a > 0.99f,
                "Removing the sand cover must expose mud underneath.");

            ProceduralLocationRequest westRequest = Request(1.0f, 270);
            MarineErosionSettings westSettings = MarineErosionSettings.Create(westRequest, 64.0f);
            ProceduralSubstrateData west = FlatPatch(westSettings);
            yield return RunProcessor(shader, west, westSettings);
            Check(CentroidX(west) < initialCentroid - 0.001f, "A westward current must transport sediment west.");
            Check(Math.Abs((CentroidX(east) - initialCentroid) + (CentroidX(west) - initialCentroid)) < 0.001f,
                "Symmetric east/west forcing must produce symmetric transport. East: " + CentroidX(east) +
                ", west: " + CentroidX(west) + ", initial: " + initialCentroid);

            ProceduralSubstrateData bare = new ProceduralSubstrateData(eastSettings.Resolution, 64.0f);
            ProceduralSubstrateData dry = new ProceduralSubstrateData(eastSettings.Resolution, 64.0f);
            for (int z = 0; z < bare.Resolution; z++)
                for (int x = 0; x < bare.Resolution; x++)
                {
                    bare.InitializeCell(x, z, -10.0f, 0.0f);
                    dry.InitializeCell(x, z, 2.0f, 0.2f);
                }
            yield return RunProcessor(shader, bare, eastSettings);
            Check(bare.FinalSolidVolume == 0.0, "A bare rock domain must not create sediment.");
            yield return RunProcessor(shader, dry, eastSettings);
            foreach (float thickness in dry.Sediments.GetThicknessGrid(2)) Check(Mathf.Abs(thickness - 0.2f) < 1e-6f, "Marine processing must leave dry terrain unchanged.");

            int before = Resources.FindObjectsOfTypeAll<RenderTexture>().Count(texture => texture.name.StartsWith("Layered Sediment "));
            int shadersBefore = Resources.FindObjectsOfTypeAll<ComputeShader>().Count(shaderInstance => shaderInstance.name == "Layered Sediment (Runtime)");
            IEnumerator cancelled = new GpuMarineErosionProcessor(shader).Process(FlatPatch(eastSettings), eastSettings, (p, m) => { });
            Check(cancelled.MoveNext(), "Cancellation test must enter the GPU pass.");
            (cancelled as IDisposable)?.Dispose();
            yield return null;
            int after = Resources.FindObjectsOfTypeAll<RenderTexture>().Count(texture => texture.name.StartsWith("Layered Sediment "));
            Check(before == after, "Cancellation must release all marine render textures.");
            Check(shadersBefore == Resources.FindObjectsOfTypeAll<ComputeShader>().Count(shaderInstance => shaderInstance.name == "Layered Sediment (Runtime)"),
                "Cancellation must release the privately owned compute shader.");
        }

        private static IEnumerator RunProcessor(ComputeShader shader, ProceduralSubstrateData data, MarineErosionSettings settings)
        {
            GpuMarineErosionProcessor processor = new GpuMarineErosionProcessor(shader);
            IEnumerator process = processor.Process(data, settings, (p, message) => { });
            try { while (process.MoveNext()) yield return process.Current; }
            finally { (process as IDisposable)?.Dispose(); }
            Check(processor.Succeeded, "GPU pass must report validated success.");
        }

        private static void ValidateMaps()
        {
            ProceduralSubstrateData data = new ProceduralSubstrateData(33, 64.0f);
            for (int z = 0; z < data.Resolution; z++)
                for (int x = 0; x < data.Resolution; x++)
                    data.InitializeCell(x, z, -100.0f + x * 0.2f + z * 0.4f, 0.02f);
            Check(Mathf.Abs(data.SampleHeight(0.0f, 0.0f) + 90.4f) < 1e-5f, "World origin must sample the grid centre.");
            Check(Mathf.Abs(data.SampleHeight(32.0f, 32.0f) + 80.8f) < 1e-5f, "The north-east endpoint must sample the last grid cell.");
            ProceduralMaterialLayer authoring = data.Materials.GetOrCreateLayer("validation");
            authoring.Paint(16, 16, ProceduralMaterialMap.RockAndSand(0.5f), TerrainMaterialBlend.Replace);
            authoring.Paint(17, 16, ProceduralMaterialMap.RockAndSand(1.0f), TerrainMaterialBlend.Replace);
            Color coverage = data.SampleCoverage(0.0f, 0.0f);
            Check(Mathf.Abs(coverage.r + coverage.g - 1.0f) < 1e-6f && coverage.b == 0.0f && coverage.a == 0.0f,
                "Material coverage must be normalized rock/sand only.");
            Color metrics = data.TerrainMetricsAt(16, 16);
            Check(Mathf.Abs(metrics.g - Mathf.Atan(Mathf.Sqrt(0.05f)) * Mathf.Rad2Deg) < 0.001f,
                "Planar slope must match the analytical gradient.");
            data.Sediments.Set(1, 17, 16, new Color(0, 0.04f, 0, 0));
            data.BedrockElevation[16, 17] -= 0.02f;
            GameObject owner = new GameObject("Marine Validation Maps");
            try
            {
                ProceduralSubstrateMaps maps = owner.AddComponent<ProceduralSubstrateMaps>();
                maps.Initialize(data);
                Color pixel = maps.SurfaceCoverage.GetPixel(16, 16);
                Check(Mathf.Abs(pixel.r - coverage.r) < 1e-6f && Mathf.Abs(pixel.g - coverage.g) < 1e-6f,
                    "Preview map and substrate queries must share coverage.");
                Check(maps.BedrockType.GetPixel(16, 16).r == ProceduralSubstrateData.RockMaterialId,
                    "Bedrock categorical IDs must be preserved.");
                Color subcell = data.SampleCoverage(1.0f, 0.0f);
                // Unity's CPU GetPixelBilinear uses texel indices / size, while GPU texture
                // sampling requires the half-texel centre offset documented in the map contract.
                Color filtered = maps.SurfaceCoverage.GetPixelBilinear(16.5f / 33.0f, 16.0f / 33.0f);
                Check(Mathf.Abs(subcell.g - filtered.g) < 1e-6f && Mathf.Abs(subcell.g - 0.75f) < 1e-6f,
                    "Subcell habitat queries must interpolate the same coverage weights as the preview map.");
                Color queriedMetrics = data.SampleTerrainMetrics(1.0f, 0.0f);
                Color filteredMetrics = maps.TerrainMetrics.GetPixelBilinear(16.5f / 33.0f, 16.0f / 33.0f);
                Check(Mathf.Abs(queriedMetrics.r - filteredMetrics.r) < 0.0001f && Mathf.Abs(queriedMetrics.g - filteredMetrics.g) < 0.0001f,
                    "Subcell terrain metrics must share texture registration.");
                maps.Export("Library/MarineValidation");
                Check(File.Exists("Library/MarineValidation-substrate.json") && File.Exists("Library/MarineValidation-surface-materials.exr"),
                    "Material export must include float maps and metadata.");
            }
            finally { UnityEngine.Object.DestroyImmediate(owner); }
            ProceduralLocationRequest invalid = Request(1.0f, 90);
            invalid.currentSpeed = float.NaN;
            Check(!invalid.TryValidate(out string error) && !string.IsNullOrEmpty(error), "Non-finite requests must be rejected explicitly.");
        }

        private static void ValidateMaterialLayers()
        {
            ProceduralMaterialMap blendMap = new ProceduralMaterialMap(3);
            ProceduralMaterialLayer blendWriter = blendMap.GetOrCreateLayer("authoring");
            Color incoming = new Color(0.4f, 0.3f, 0.2f, 0.1f);
            Color target = new Color(0.1f, 0.2f, 0.3f, 0.4f);
            Color[] expected = { target, target, new Color(0.25f, 0.25f, 0.25f, 0.25f),
                new Color(0.75f, 0.25f, 0.0f, 0.0f), new Color(0.2f, 0.3f, 0.3f, 0.2f),
                new Color(2.0f / 7.0f, 3.0f / 14.0f, 3.0f / 14.0f, 2.0f / 7.0f),
                new Color(1.0f / 6.0f, 1.0f / 3.0f, 1.0f / 3.0f, 1.0f / 6.0f) };
            foreach (TerrainMaterialBlend mode in Enum.GetValues(typeof(TerrainMaterialBlend)))
            {
                blendWriter.Paint(1, 1, incoming, TerrainMaterialBlend.Replace);
                blendWriter.Paint(1, 1, target, mode);
                Color actual = blendMap.CoverageAt(1, 1);
                Color wanted = expected[(int)mode];
                for (int channel = 0; channel < 4; channel++)
                    Check(Mathf.Abs(actual[channel] - wanted[channel]) < 0.000001f,
                        "Material blend " + mode + " must compose all four channels correctly.");
            }
            Check(blendMap.GetOrCreateLayer("authoring") == blendWriter, "A named writer must retain its contribution history.");
            ProceduralSubstrateData data = new ProceduralSubstrateData(33, 64.0f);
            float[,] plane = new float[33, 33];
            for (int z = 0; z < 33; z++)
                for (int x = 0; x < 33; x++)
                {
                    plane[z, x] = -100.0f + x * 0.2f + z * 0.4f;
                    data.InitializeCell(x, z, plane[z, x], 0.0f);
                }
            Check(Mathf.Abs(ProceduralTerrainMaterialFeatures.Relief(plane, 0, 0, 2.0f, 8.0f)) < 0.0001f,
                "Plane boundaries must not acquire false terrain curvature.");
            float ridgeSand = ProceduralTerrainMaterialFeatures.FormationSand(plane, 16, 16, 2.0f, 0.8f, 36.0f, 5.0f);
            float valleySand = ProceduralTerrainMaterialFeatures.FormationSand(plane, 16, 16, 2.0f, -0.8f, 36.0f, 5.0f);
            Check(valleySand > ridgeSand + 0.5f, "Native creases must favour sand and ridges exposed substrate.");
            ProceduralMaterialLayer shape = data.Materials.GetOrCreateLayer("base-shape");
            ProceduralMaterialLayer formation = data.Materials.GetOrCreateLayer("formation");
            ProceduralMaterialLayer runoff = data.Materials.GetOrCreateLayer("runoff-erosion");
            ProceduralMaterialLayer marine = data.Materials.GetOrCreateLayer("marine-sediment");
            shape.Paint(16, 16, ProceduralMaterialMap.RockAndSand(0.7f), TerrainMaterialBlend.Replace);
            formation.Paint(16, 16, ProceduralMaterialMap.RockAndSand(0.3f), TerrainMaterialBlend.Blend, 0.5f);
            float combined = data.Materials.CoverageAt(16, 16).g;
            Check(Mathf.Abs(combined - 0.5f) < 0.000001f, "Layer blending must retain intermediate coverage values.");
            data.Sediments.Set(1, 16, 16, new Color(0, 0.04f, 0, 0));
            data.RefreshCoverage(16, 16, runoff);
            float coated = data.Materials.CoverageAt(16, 16).g;
            data.Sediments.Set(1, 16, 16, new Color(0, 0.02f, 0, 0));
            data.RefreshCoverage(16, 16, runoff);
            Check(data.Materials.CoverageAt(16, 16).g < coated, "Finite removal must reveal more underlying rock.");
            data.Sediments.Set(3, 16, 16, new Color(0, 0.1f, 0, 0));
            data.RefreshCoverage(16, 16, marine);
            Check(data.Materials.CoverageAt(16, 16).g > coated, "Deposits must coat the incoming exposed surface.");
            Color reconstructed = new Color(1.0f, 0.0f, 0.0f, 0.0f);
            foreach (ProceduralMaterialLayer layer in data.Materials.Layers) reconstructed += layer.DeltaAt(16, 16);
            Color final = data.Materials.CoverageAt(16, 16);
            Check(Mathf.Abs(reconstructed.g - final.g) < 0.000001f && Mathf.Abs(final.r + final.g - 1.0f) < 0.000001f,
                "Layer contributions must reconstruct normalized final coverage.");
        }

        private static void ValidateCurrentVariation()
        {
            var request = Request(1, 359);
            request.marineCurrentVariationDegrees = 5;
            var cacheType = typeof(ProceduralLocationRequest).Assembly.GetType("OceanViz3.ProceduralGenerationCache", true);
            string CacheKey(string method, ProceduralLocationRequest value) => (string)cacheType.GetMethod(method).Invoke(null, new object[] { value });
            string fixedKey = CacheKey("FinalKey", Request(1, 359));
            Check(fixedKey != CacheKey("FinalKey", request), "Variation must invalidate the marine cache.");
            Check(CacheKey("RunoffKey", request) == CacheKey("RunoffKey", Request(1, 359)),
                "Variation must preserve reusable upstream layers.");
            float low = 0, high = 0;
            Vector2 main = new Vector2(0, 1);
            foreach (HydraulicErosionQuality quality in Enum.GetValues(typeof(HydraulicErosionQuality)))
            {
                request.hydraulicErosionQuality = quality;
                MarineErosionSettings marine = MarineErosionSettings.Create(request, 64);
                LayeredSedimentSettings settings = LayeredSedimentSettings.Create(FlatPatch(marine), marine);
                for (int step = 0; step < settings.Steps; step++)
                {
                    Vector2 velocity = MarineErosionSettings.VaryCurrent(settings.Current, settings.CurrentVariationDegrees,
                        (step + 0.5f) * settings.TimeStep);
                    Check((Mathf.Abs(velocity.x) + Mathf.Abs(velocity.y)) * settings.TimeStep *
                        LayeredSedimentSettings.MarineMaximumSpeedFactor / settings.CellSize <= 0.40001f,
                        "Turning amplified current exceeded the two-axis transport bound.");
                }
            }
            for (int i = 0; i <= 1200; i++)
            {
                float seconds = i * 0.1f;
                Vector2 velocity = MarineErosionSettings.VaryCurrent(main, 5, seconds);
                float angle = Vector2.SignedAngle(main, velocity);
                low = Mathf.Min(low, angle); high = Mathf.Max(high, angle);
                Check(Mathf.Abs(angle) <= 5.0001f && Mathf.Abs(velocity.magnitude - 1) < 0.000001f,
                    "Current variation changed speed or escaped its angular bounds.");
                Check(MarineErosionSettings.VaryCurrent(main, 0, seconds) == main, "Zero variation changed a fixed current.");
            }
            Check(low < -4 && high > 4, "Current must wander to both sides of its main bearing.");
            request.marineCurrentVariationDegrees = float.NaN;
            Check(!request.TryValidate(out _), "Non-finite variation was accepted.");
            request.marineCurrentVariationDegrees = 91;
            Check(!request.TryValidate(out _), "Out-of-range variation was accepted.");
        }

        private static ProceduralLocationRequest Request(float speed, int direction)
        {
            return new ProceduralLocationRequest { turbidityPaletteIdentifier = "mediterranean", currentSpeed = speed,
                currentDirectionDegrees = direction, marineCurrentVariationDegrees = 0, marineDurationSeconds = 20.0f };
        }

        private static ProceduralSubstrateData FlatPatch(MarineErosionSettings settings)
        {
            ProceduralSubstrateData data = new ProceduralSubstrateData(settings.Resolution, settings.DomainSizeMetres);
            for (int z = 0; z < data.Resolution; z++)
                for (int x = 0; x < data.Resolution; x++)
                {
                    float wx = data.MinimumWorldCoordinate + x * data.CellSizeMetres;
                    float wz = data.MinimumWorldCoordinate + z * data.CellSizeMetres;
                    data.InitializeCell(x, z, -10.0f, 0.04f * Mathf.Exp(-(wx * wx + wz * wz) / 64.0f));
                }
            return data;
        }

        private static float CentroidX(ProceduralSubstrateData data)
        {
            double moment = 0.0; double mass = 0.0;
            for (int z = 0; z < data.Resolution; z++)
                for (int x = 0; x < data.Resolution; x++)
                {
                    moment += data.Sediments.MaterialThicknessAt(2, x, z) * (data.MinimumWorldCoordinate + x * data.CellSizeMetres);
                    mass += data.Sediments.MaterialThicknessAt(2, x, z);
                }
            return (float)(moment / mass);
        }

        private static float MaxDifference(float[,] a, float[,] b)
        {
            float maximum = 0.0f;
            for (int z = 0; z < a.GetLength(0); z++)
                for (int x = 0; x < a.GetLength(1); x++) maximum = Mathf.Max(maximum, Mathf.Abs(a[z, x] - b[z, x]));
            return maximum;
        }

        private static void Check(bool condition, string message)
        {
            Debug.Assert(condition, message);
            if (!condition) throw new InvalidOperationException(message);
        }
    }
}
