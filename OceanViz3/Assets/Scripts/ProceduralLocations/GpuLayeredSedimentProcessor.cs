using System;
using System.Collections;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace OceanViz3
{
    /// <summary>
    /// Shared conservative sand/gravel/mud transport for runoff and marine generation.
    /// Marine exchange uses a finite surface mixing depth; runoff uses its exposed stratum.
    /// Marine transport maintains a finite mixed surface, recruiting substrate or burying excess.
    /// Selective removal can leave coarse armor, shared by transport and visible material coverage.
    /// Per-material budgets include runoff rock wear and outlet losses before CPU state is committed.
    /// </summary>
    public sealed class GpuLayeredSedimentProcessor
    {
        private readonly ComputeShader template;
        private readonly List<UnityEngine.Object> resources = new List<UnityEngine.Object>();
        public bool Succeeded { get; private set; }
        /// <summary>Optional, for process recordings: called after every transport and settling step with the live GPU state.</summary>
        public Action<LayeredSedimentStep> StepObserver { get; set; }
        public static bool IsSupported => SystemInfo.supportsComputeShaders && SystemInfo.supports2DArrayTextures &&
            SystemInfo.supportsAsyncGPUReadback && SystemInfo.SupportsTextureFormat(TextureFormat.RGBAFloat) &&
            SystemInfo.SupportsTextureFormat(TextureFormat.RFloat) &&
            SystemInfo.SupportsRandomWriteOnRenderTextureFormat(RenderTextureFormat.ARGBFloat) &&
            SystemInfo.SupportsRandomWriteOnRenderTextureFormat(RenderTextureFormat.RFloat);

        public GpuLayeredSedimentProcessor(ComputeShader shader)
        {
            Debug.Assert(shader != null, "Layered sediment transport requires its compute shader.");
            template = shader;
        }

        public IEnumerator Process(ProceduralSubstrateData data, LayeredSedimentSettings settings, Action<float, string> progress)
        {
            Debug.Assert(data != null && settings != null && progress != null && settings.Resolution == data.Resolution,
                "Finite-bed transport requires matching substrate and settings.");
            if (!IsSupported) throw new NotSupportedException("Layered transport needs floating-point compute, texture arrays and GPU readback.");
            if (resources.Count != 0) throw new InvalidOperationException("A transport processor cannot run overlapping jobs.");
            Succeeded = false;
            try
            {
                ComputeShader shader = UnityEngine.Object.Instantiate(template);
                shader.name = "Layered Sediment (Runtime)";
                resources.Add(shader);
                int resolution = data.Resolution, count = resolution * resolution;
                Texture2DArray initial = new Texture2DArray(resolution, resolution, ProceduralSedimentLayers.Count, TextureFormat.RGBAFloat, false, true);
                resources.Add(initial);
                Color[] pixels = new Color[count];
                for (int layer = 0; layer < ProceduralSedimentLayers.Count; layer++)
                {
                    for (int z = 0; z < resolution; z++)
                        for (int x = 0; x < resolution; x++) pixels[z * resolution + x] = data.Sediments.Layers[layer][z, x];
                    initial.SetPixels(pixels, layer);
                }
                initial.Apply(false, true);
                Texture2D rock = new Texture2D(resolution, resolution, TextureFormat.RFloat, false, true);
                resources.Add(rock);
                float[] rockPixels = new float[count];
                for (int z = 0; z < resolution; z++)
                    for (int x = 0; x < resolution; x++) rockPixels[z * resolution + x] = data.BedrockElevation[z, x];
                rock.SetPixelData(rockPixels, 0); rock.Apply(false, true);
                RenderTexture rockA = MakeTexture(resolution, "Rock A", 1, RenderTextureFormat.RFloat);
                RenderTexture rockB = MakeTexture(resolution, "Rock B", 1, RenderTextureFormat.RFloat);
                Graphics.CopyTexture(rock, rockA);
                RenderTexture bedA = MakeTexture(resolution, "Bed A", ProceduralSedimentLayers.Count);
                RenderTexture bedB = MakeTexture(resolution, "Bed B", ProceduralSedimentLayers.Count);
                for (int layer = 0; layer < ProceduralSedimentLayers.Count; layer++) Graphics.CopyTexture(initial, layer, 0, bedA, layer, 0);
                RenderTexture suspendedA = MakeTexture(resolution, "Suspended A");
                RenderTexture suspendedB = MakeTexture(resolution, "Suspended B");
                RenderTexture waterA = MakeTexture(resolution, "Water A");
                RenderTexture waterB = MakeTexture(resolution, "Water B");
                RenderTexture waterFlux = MakeTexture(resolution, "Water Flux A");
                RenderTexture nextWaterFlux = MakeTexture(resolution, "Water Flux B");
                RenderTexture exportedA = MakeTexture(resolution, "Exported A");
                RenderTexture exportedB = MakeTexture(resolution, "Exported B");
                RenderTexture bedFlux = MakeTexture(resolution, "Bed Flux", 3);
                RenderTexture suspensionFlux = MakeTexture(resolution, "Suspension Flux", 3);
                RenderTexture limits = MakeTexture(resolution, "Limit Count", 1, RenderTextureFormat.RFloat);
                shader.SetInt("_Resolution", resolution);
                int runoffMode = 0;
                if (settings.Runoff) runoffMode = 1;
                shader.SetInt("_Runoff", runoffMode);
                shader.SetFloat("_CellSize", settings.CellSize);
                shader.SetFloat("_DomainSize", settings.DomainSize);
                shader.SetFloat("_DeltaTime", settings.TimeStep);
                shader.SetFloat("_RunoffRate", settings.RunoffRate);
                shader.SetFloat("_MaximumRockErosion", settings.MaximumRockErosion);
                shader.SetFloat("_CoatingDepth", ProceduralSedimentLayers.VisibleCoatingDepth);
                shader.SetFloat("_MudCoatingDepth", ProceduralSedimentLayers.MudCoatingDepth);
                shader.SetFloat("_SandCoatingDepth", ProceduralSedimentLayers.SandCoatingDepth);
                shader.SetFloat("_ActiveLayerDepth", LayeredSedimentSettings.MarineActiveLayerDepth);
                shader.SetFloat("_MarineShelterDistance", LayeredSedimentSettings.MarineShelterDistance);
                shader.SetFloat("_MarineShelterRelief", LayeredSedimentSettings.MarineShelterRelief);
                shader.SetFloat("_MarineMaximumSpeedFactor", LayeredSedimentSettings.MarineMaximumSpeedFactor);
                shader.SetVector("_MarineReposeSlopes", LayeredSedimentSettings.MarineReposeSlopes);
                shader.SetVector("_WeatheredRockFractions", LayeredSedimentSettings.WeatheredRockFractions);
                shader.SetFloat("_MudErosionStress", LayeredSedimentSettings.MudErosionStress);
                shader.SetFloat("_MudDepositionStress", LayeredSedimentSettings.MudDepositionStress);
                shader.SetFloat("_MudErosionRate", LayeredSedimentSettings.MudErosionRate);
                shader.SetVector("_Current", new Vector4(settings.Current.x, settings.Current.y, 0, 0));
                shader.SetVector("_GrainSizes", settings.GrainSizes);
                shader.SetVector("_CriticalShields", settings.CriticalShields);
                shader.SetVector("_Settling", settings.Settling);
                int runoff = shader.FindKernel("AddRunoff"), runoffFlux = shader.FindKernel("RunoffFlux"), runoffWater = shader.FindKernel("RunoffWater");
                int exchange = shader.FindKernel("Exchange"), transfers = shader.FindKernel("Transfers");
                int apply = shader.FindKernel("ApplyTransfers"), settle = shader.FindKernel("Settle");
                int relax = shader.FindKernel("Relax");
                foreach (int kernel in new[] { runoff, runoffFlux, runoffWater, exchange, transfers, apply, settle, relax })
                    if (!shader.IsSupported(kernel)) throw new InvalidOperationException("A layered sediment compute kernel failed to compile or is unsupported: " + kernel);
                Vector3 initialVolumes = data.Sediments.SolidVolumes(settings.CellSize);
                void Dispatch(int kernel)
                {
                    shader.SetTexture(kernel, "BedIn", bedA); shader.SetTexture(kernel, "BedOut", bedB);
                    shader.SetTexture(kernel, "SuspendedIn", suspendedA); shader.SetTexture(kernel, "SuspendedOut", suspendedB);
                    shader.SetTexture(kernel, "Bedrock", rockA); shader.SetTexture(kernel, "OriginalBedrock", rock);
                    shader.SetTexture(kernel, "BedrockOut", rockB); shader.SetTexture(kernel, "BedFlux", bedFlux);
                    shader.SetTexture(kernel, "SuspensionFlux", suspensionFlux); shader.SetTexture(kernel, "LimitCount", limits);
                    shader.SetTexture(kernel, "BedFluxOut", bedFlux); shader.SetTexture(kernel, "SuspensionFluxOut", suspensionFlux);
                    shader.SetTexture(kernel, "WaterIn", waterA); shader.SetTexture(kernel, "WaterOut", waterB);
                    shader.SetTexture(kernel, "WaterFlux", waterFlux);
                    shader.SetTexture(kernel, "WaterFluxOut", nextWaterFlux);
                    shader.SetTexture(kernel, "ExportedIn", exportedA); shader.SetTexture(kernel, "ExportedOut", exportedB);
                    shader.Dispatch(kernel, (resolution + 7) / 8, (resolution + 7) / 8, 1);
                }
                for (int step = 0; step < settings.Steps; step++)
                {
                    if (!settings.Runoff)
                    {
                        Vector2 current = MarineErosionSettings.VaryCurrent(settings.Current, settings.CurrentVariationDegrees,
                            (step + 0.5f) * settings.TimeStep);
                        shader.SetVector("_Current", new Vector4(current.x, current.y, 0, 0));
                    }
                    if (settings.Runoff)
                    {
                        Dispatch(runoff); Swap(ref waterA, ref waterB);
                        Dispatch(runoffFlux); Swap(ref waterFlux, ref nextWaterFlux);
                        Dispatch(runoffWater); Swap(ref waterA, ref waterB);
                    }
                    Dispatch(exchange); Swap(ref bedA, ref bedB); Swap(ref suspendedA, ref suspendedB);
                    if (settings.Runoff) Swap(ref rockA, ref rockB);
                    Dispatch(transfers);
                    Dispatch(apply); Swap(ref bedA, ref bedB); Swap(ref suspendedA, ref suspendedB);
                    Swap(ref exportedA, ref exportedB);
                    StepObserver?.Invoke(new LayeredSedimentStep(settings, false, step, settings.Steps, bedA, rockA));
                    if ((step + 1) % MarineErosionSettings.StepsPerFrame == 0 || step + 1 == settings.Steps)
                    {
                        string stage = "Marine";
                        if (settings.Runoff) stage = "Runoff";
                        float fraction = (step + 1) / (float)settings.Steps;
                        if (settings.Runoff) fraction *= 0.9f;
                        progress(fraction, stage + " layered sediment " + (step + 1) + "/" + settings.Steps);
                        yield return null;
                    }
                }
                Dispatch(settle); Swap(ref bedA, ref bedB);
                Swap(ref suspendedA, ref suspendedB);
                if (settings.Runoff)
                {
                    int settlingSteps = Mathf.Max(1, Mathf.CeilToInt(256 / (settings.CellSize * settings.CellSize)));
                    for (int step = 0; step < settlingSteps; step++)
                    {
                        Dispatch(relax);
                        Dispatch(apply); Swap(ref bedA, ref bedB); Swap(ref suspendedA, ref suspendedB);
                        Swap(ref exportedA, ref exportedB);
                        StepObserver?.Invoke(new LayeredSedimentStep(settings, true, step, settlingSteps, bedA, rockA));
                        if ((step + 1) % MarineErosionSettings.StepsPerFrame == 0 || step + 1 == settlingSteps)
                        {
                            progress(0.9f + 0.1f * (step + 1) / settlingSteps,
                                "Runoff deposit settling " + (step + 1) + "/" + settlingSteps);
                            yield return null;
                        }
                    }
                }
                using GpuReadbackBuffer<Color> readback = new GpuReadbackBuffer<Color>(bedA, count * ProceduralSedimentLayers.Count);
                using GpuReadbackBuffer<float> limitReadback = new GpuReadbackBuffer<float>(limits, count);
                using GpuReadbackBuffer<float> rockReadback = new GpuReadbackBuffer<float>(rockA, count);
                using GpuReadbackBuffer<Color> exportReadback = new GpuReadbackBuffer<Color>(exportedA, count);
                while (!readback.IsCompleted || !limitReadback.IsCompleted || !rockReadback.IsCompleted || !exportReadback.IsCompleted) yield return null;
                if (readback.HasError) throw new InvalidOperationException("Layered sediment bed-array GPU readback failed.");
                if (limitReadback.HasError) throw new InvalidOperationException("Layered sediment limiter GPU readback failed.");
                if (rockReadback.HasError) throw new InvalidOperationException("Layered sediment rock GPU readback failed.");
                if (exportReadback.HasError) throw new InvalidOperationException("Layered sediment outlet GPU readback failed.");
                double[] escaped = new double[3];
                foreach (Color value in exportReadback.Data)
                {
                    if (value.r != 0 || !ProceduralSubstrateData.IsFinite(value.g) || !ProceduralSubstrateData.IsFinite(value.b) ||
                        !ProceduralSubstrateData.IsFinite(value.a) || value.g < 0 || value.b < 0 || value.a < 0)
                        throw new InvalidOperationException("Runoff outlet produced invalid material volumes.");
                    escaped[0] += value.g; escaped[1] += value.b; escaped[2] += value.a;
                }
                Vector3 exportedVolumes = Vector3.zero;
                for (int material = 0; material < 3; material++)
                {
                    exportedVolumes[material] = (float)(escaped[material] * settings.CellSize * settings.CellSize);
                    if (!settings.Runoff && exportedVolumes[material] != 0)
                        throw new InvalidOperationException("Marine sediment escaped its closed boundary.");
                }
                double weatheredRock = 0;
                for (int z = 0; z < resolution; z++)
                    for (int x = 0; x < resolution; x++)
                    {
                        float elevation = rockReadback.Data[z * resolution + x];
                        double loss = (double)data.BedrockElevation[z, x] - elevation;
                        float minimumElevation = data.BedrockElevation[z, x] - settings.MaximumRockErosion;
                        if (!ProceduralSubstrateData.IsFinite(elevation) || loss < 0 || elevation < minimumElevation)
                            throw new InvalidOperationException("Rock weathering exceeded its finite nonnegative bound.");
                        weatheredRock += loss * settings.CellSize * settings.CellSize;
                    }
                double[] volumes = new double[3];
                for (int layer = 0; layer < ProceduralSedimentLayers.Count; layer++)
                {
                    NativeArray<Color> output = readback.Data.GetSubArray(layer * count, count);
                    if (output.Length != count) throw new InvalidOperationException("Layered sediment readback has an unexpected slice size.");
                    foreach (Color value in output)
                    {
                        if (value.r != 0 || !ProceduralSubstrateData.IsFinite(value.g) || !ProceduralSubstrateData.IsFinite(value.b) ||
                            !ProceduralSubstrateData.IsFinite(value.a) || value.g < 0 || value.b < 0 || value.a < 0 ||
                            (layer == ProceduralSedimentLayers.MudCoating && (value.g != 0 || value.b != 0)) ||
                            (layer == ProceduralSedimentLayers.SandCoating && (value.b != 0 || value.a != 0)))
                            throw new InvalidOperationException("Layered simulation produced invalid material thickness in stratum " +
                                layer + ": " + value.ToString("G9"));
                        volumes[0] += value.g; volumes[1] += value.b; volumes[2] += value.a;
                    }
                }
                Vector3 finalVolumes = Vector3.zero;
                for (int material = 0; material < 3; material++)
                {
                    finalVolumes[material] = (float)(volumes[material] * settings.CellSize * settings.CellSize * (1 - MarineErosionSettings.Porosity));
                    double supplied = initialVolumes[material] + weatheredRock * LayeredSedimentSettings.WeatheredRockFractions[material];
                    double expected = supplied - exportedVolumes[material];
                    double tolerance = Math.Max(0.001, supplied * 0.0001);
                    if (Math.Abs(finalVolumes[material] - expected) > tolerance)
                        throw new InvalidOperationException("Sediment conservation failed for material " + (material + 2) + ": " +
                            expected + " expected, " + finalVolumes[material] + " actual cubic metres, including weathered rock and outlet losses.");
                }
                long limited = 0;
                foreach (float value in limitReadback.Data)
                {
                    if (!ProceduralSubstrateData.IsFinite(value) || value < 0) throw new InvalidOperationException("Invalid sediment limiter count.");
                    limited += (long)value;
                }
                // All strata and individual material budgets have passed. Publish the complete result together.
                for (int z = 0; z < resolution; z++)
                    for (int x = 0; x < resolution; x++) data.BedrockElevation[z, x] = rockReadback.Data[z * resolution + x];
                for (int layer = 0; layer < ProceduralSedimentLayers.Count; layer++)
                {
                    NativeArray<Color> output = readback.Data.GetSubArray(layer * count, count);
                    for (int z = 0; z < resolution; z++)
                        for (int x = 0; x < resolution; x++) data.Sediments.Set(layer, x, z, output[z * resolution + x]);
                }
                string layerName = "marine-sediment";
                if (settings.Runoff) layerName = "runoff-erosion";
                ProceduralMaterialLayer writer = data.Materials.GetOrCreateLayer(layerName);
                for (int z = 0; z < resolution; z++)
                    for (int x = 0; x < resolution; x++) data.RefreshCoverage(x, z, writer);
                data.InitialMaterialSolidVolumes = initialVolumes; data.FinalMaterialSolidVolumes = finalVolumes;
                data.InitialSolidVolume = initialVolumes.x + initialVolumes.y + initialVolumes.z;
                data.FinalSolidVolume = finalVolumes.x + finalVolumes.y + finalVolumes.z;
                data.WeatheredRockSolidVolume += weatheredRock;
                data.PassWeatheredRockSolidVolume = weatheredRock;
                data.ExportedSedimentSolidVolumes += exportedVolumes;
                data.PassExportedSedimentSolidVolumes = exportedVolumes;
                data.LimitedTransferCellSteps += limited;
                string rockRule = "fixed rock";
                string boundaryRule = "closed material boundaries";
                string supplyRule = "1 cm persistent active marine surface; finite sand cover above deposited mud; current variation +/-" + settings.CurrentVariationDegrees.ToString("0.##") + " degrees; selective entrainment; terrain-sheltered near-bed current; material-specific repose slopes";
                if (settings.Runoff) rockRule = "bounded exposed-rock weathering, maximum " + settings.MaximumRockErosion.ToString("0.00") + " m";
                if (settings.Runoff) boundaryRule = "open runoff outlets with accounted sediment export";
                if (settings.Runoff) supplyRule = "exposed-stratum supply; final deposits slump down steep faces";
                data.SimulationDescription = layerName + ": finite sand/gravel/mud strata; " + rockRule + "; " + settings.Duration.ToString("0.00") +
                    " s; " + boundaryRule + "; " + supplyRule + "; final suspension settles locally. Runoff is accelerated terrain authoring. Initial strata and weathering debris are assumptions.";
                Debug.Log("[GpuLayeredSedimentProcessor] " + layerName + " solid volumes sand/gravel/mud " + initialVolumes.ToString("F5") +
                    " -> " + finalVolumes.ToString("F5") + "; weathered rock=" + weatheredRock.ToString("F5") + " solid m3; exported=" + exportedVolumes.ToString("F5") + "; limited transfers=" + limited);
                Succeeded = true;
            }
            finally
            {
                foreach (UnityEngine.Object resource in resources)
                {
                    if (resource is RenderTexture texture) texture.Release();
                    if (Application.isPlaying) UnityEngine.Object.Destroy(resource);
                    else UnityEngine.Object.DestroyImmediate(resource);
                }
                resources.Clear();
            }
        }

        private RenderTexture MakeTexture(int resolution, string name, int slices = 1, RenderTextureFormat format = RenderTextureFormat.ARGBFloat)
        {
            RenderTexture texture = new RenderTexture(resolution, resolution, 0, format, RenderTextureReadWrite.Linear) {
                name = "Layered Sediment " + name, enableRandomWrite = true, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
            if (slices > 1) { texture.dimension = TextureDimension.Tex2DArray; texture.volumeDepth = slices; }
            resources.Add(texture);
            if (!texture.Create()) throw new InvalidOperationException("Could not allocate " + texture.name);
            RenderTexture previous = RenderTexture.active;
            try
            {
                for (int slice = 0; slice < slices; slice++)
                {
                    Graphics.SetRenderTarget(texture, 0, CubemapFace.Unknown, slice);
                    GL.Clear(false, true, new Color(0, 0, 0, 0));
                }
            }
            finally { RenderTexture.active = previous; }
            return texture;
        }

        private static void Swap(ref RenderTexture a, ref RenderTexture b) { RenderTexture previous = a; a = b; b = previous; }
    }

    /// <summary>
    /// Live state after one layered sediment step: the six-stratum bed array (RGBA = unused, sand, gravel, mud
    /// thickness in metres, as in ProceduralSedimentLayers) and the rock elevation. Valid only during the callback.
    /// </summary>
    public readonly struct LayeredSedimentStep
    {
        public readonly LayeredSedimentSettings Settings;
        public readonly bool Settling;
        public readonly int Step;
        public readonly int Steps;
        public readonly RenderTexture Bed;
        public readonly RenderTexture Rock;

        public LayeredSedimentStep(LayeredSedimentSettings settings, bool settling, int step, int steps, RenderTexture bed, RenderTexture rock)
        {
            Settings = settings; Settling = settling; Step = step; Steps = steps; Bed = bed; Rock = rock;
        }
    }
}
