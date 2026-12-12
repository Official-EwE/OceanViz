using System;
using System.Collections;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace OceanViz3.Editor
{
    /// <summary>Checks actual finite-layer GPU transport, conservation and Unity texture blending.</summary>
    public static class TerrainMaterialResponseValidation
    {
        private static IEnumerator running;
        public static string Status { get; private set; } = "Idle";
        public static string Result { get; private set; } = string.Empty;

        [MenuItem("Tools/OceanViz/Validate Layered Sediment")]
        public static void Run()
        {
            if (EditorApplication.isPlaying || running != null)
                throw new InvalidOperationException("Run material response validation once in Edit Mode.");
            running = Validate();
            Status = "Running";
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
            File.WriteAllText("Library/TerrainMaterialResponseValidation.txt", Status + "\n" + Result);
        }

        private static IEnumerator Validate()
        {
            Check(GpuLayeredSedimentProcessor.IsSupported, "GPU layered transport is unsupported.");
            IEnumerator readbacks = ValidateReadbackLifetime();
            try { while (readbacks.MoveNext()) yield return readbacks.Current; }
            finally { (readbacks as IDisposable)?.Dispose(); }
            var request = new ProceduralLocationRequest { currentSpeed = 1.8f, currentDirectionDegrees = 90,
                marineDurationSeconds = 20, hydraulicErosionQuality = HydraulicErosionQuality.Fast, hydraulicErosionStrength = 1 };
            MarineErosionSettings settings = MarineErosionSettings.Create(request, 64);
            ComputeShader marine = Resources.Load<ComputeShader>("Shaders/MarineTerrainErosion");
            ComputeShader runoffShader = AssetDatabase.LoadAssetAtPath<ComputeShader>("Assets/Shaders/ProceduralLocations/HydraulicTerrainErosion.compute");
            int texturesBefore = CountTextures();
            ProceduralSubstrateData bare = Patch(settings, false);
            float[,] rock = (float[,])bare.BedrockElevation.Clone();
            IEnumerator process = new GpuMarineErosionProcessor(marine).Process(bare, settings, (_, __) => { });
            try { while (process.MoveNext()) yield return process.Current; } finally { (process as IDisposable)?.Dispose(); }
            Check(Difference(rock, bare.BedrockElevation) == 0 && bare.Sediments.SolidVolumes(settings.CellSizeMetres) == Vector3.zero,
                "A bare rock patch generated sediment or changed the foundation.");
            Check(bare.Sediments.SurfaceCoverage(16, 16) == new Color(1, 0, 0, 0), "Zero deposits must expose complete rock coverage.");
            ProceduralSubstrateData shielded = Patch(settings, false);
            for (int z = 0; z < shielded.Resolution; z++)
                for (int x = 0; x < shielded.Resolution; x++)
                {
                    shielded.Sediments.Set(0, x, z, new Color(0, 0, 0.2f, 0));
                    shielded.Sediments.Set(1, x, z, new Color(0, 0.2f, 0, 0));
                    shielded.Sediments.Set(2, x, z, new Color(0, 0, 0, 0.15f));
                }
            float[,] buriedSand = shielded.Sediments.GetThicknessGrid(2), buriedGravel = shielded.Sediments.GetThicknessGrid(3);
            float[,] mudBefore = shielded.Sediments.GetThicknessGrid(4);
            process = new GpuMarineErosionProcessor(marine).Process(shielded, settings, (_, __) => { });
            try { while (process.MoveNext()) yield return process.Current; } finally { (process as IDisposable)?.Dispose(); }
            Check(Difference(buriedSand, shielded.Sediments.GetThicknessGrid(2)) == 0 &&
                Difference(buriedGravel, shielded.Sediments.GetThicknessGrid(3)) == 0, "Buried sand/gravel moved through intact mud.");
            Check(Difference(mudBefore, shielded.Sediments.GetThicknessGrid(4)) > 0.000001f, "Exposed mud did not transport.");
            ProceduralSubstrateData mixed = Patch(settings, true), repeat = mixed.Copy();
            var original = new System.Collections.Generic.List<float[,]> {mixed.Sediments.GetThicknessGrid(2), mixed.Sediments.GetThicknessGrid(3), mixed.Sediments.GetThicknessGrid(4)};
            rock = (float[,])mixed.BedrockElevation.Clone();
            process = new GpuMarineErosionProcessor(marine).Process(mixed, settings, (_, __) => { });
            try { while (process.MoveNext()) yield return process.Current; } finally { (process as IDisposable)?.Dispose(); }
            for (int material = 0; material < 3; material++)
                Check(Difference(original[material], mixed.Sediments.GetThicknessGrid(material + 2)) > 0.000001f,
                    "A mobile material did not move under strong flow: " + (material + 2));
            Check(Difference(rock, mixed.BedrockElevation) == 0, "Transport eroded permanent rock.");
            process = new GpuMarineErosionProcessor(marine).Process(repeat, settings, (_, __) => { });
            try { while (process.MoveNext()) yield return process.Current; } finally { (process as IDisposable)?.Dispose(); }
            float repeatDifference = 0;
            for (int layer = 0; layer < ProceduralSedimentLayers.Count; layer++)
                for (int z = 0; z < mixed.Resolution; z++)
                    for (int x = 0; x < mixed.Resolution; x++)
                        for (int channel = 0; channel < 4; channel++)
                            repeatDifference = Mathf.Max(repeatDifference, Mathf.Abs(
                                mixed.Sediments.Layers[layer][z, x][channel] - repeat.Sediments.Layers[layer][z, x][channel]));
            Debug.Log("[TerrainMaterialResponseValidation] Repeated simulation maximum thickness difference=" + repeatDifference + " m.");
            Check(repeatDifference == 0, "Repeated simulation maximum thickness difference: " + repeatDifference + " m.");
            IEnumerator sorting = ValidateMarineSorting(marine);
            try { while (sorting.MoveNext()) yield return sorting.Current; }
            finally { (sorting as IDisposable)?.Dispose(); }
            ProceduralSubstrateData runoff = Patch(settings, true);
            for (int z = 0; z < runoff.Resolution; z++)
                for (int x = 0; x < runoff.Resolution; x++)
                {
                    runoff.BedrockElevation[z, x] = 12 * Mathf.Exp(-((x - 16) * (x - 16) + (z - 16) * (z - 16)) / 20.0f);
                    runoff.Sediments.Set(2, x, z, runoff.Sediments.Layers[2][z, x] * 0.1f);
                }
            rock = (float[,])runoff.BedrockElevation.Clone();
            ProceduralSubstrateData weaker = runoff.Copy();
            ProceduralSubstrateData runoffRepeat = runoff.Copy();
            float[,] initialHeights = new float[runoff.Resolution, runoff.Resolution];
            for (int z = 0; z < runoff.Resolution; z++)
                for (int x = 0; x < runoff.Resolution; x++) initialHeights[z, x] = runoff.HeightAt(x, z);
            float[,] sandBefore = runoff.Sediments.GetThicknessGrid(2);
            process = new GpuHydraulicErosionProcessor(runoffShader).Process(runoff, request, (_, __) => { });
            try { while (process.MoveNext()) yield return process.Current; } finally { (process as IDisposable)?.Dispose(); }
            Check(Difference(sandBefore, runoff.Sediments.GetThicknessGrid(2)) > 0.000001f, "Runoff did not move finite sediment.");
            float maximumWear = Difference(rock, runoff.BedrockElevation);
            float maximumShapeChange = 0;
            for (int z = 0; z < runoff.Resolution; z++)
                for (int x = 0; x < runoff.Resolution; x++)
                {
                    Check(runoff.BedrockElevation[z, x] <= rock[z, x], "Runoff raised rock instead of depositing sediment.");
                    maximumShapeChange = Mathf.Max(maximumShapeChange, Mathf.Abs(runoff.HeightAt(x, z) - initialHeights[z, x]));
                }
            Debug.Log("[TerrainMaterialResponseValidation] Full runoff wear=" + maximumWear + " m; shape change=" + maximumShapeChange + " m.");
            Check(maximumWear > 0.25f && maximumWear <= 4.0001f, "Full runoff must visibly weather rock within its finite budget.");
            Check(maximumShapeChange > 0.25f, "Full runoff must change geometry, not just coverage.");
            Check(maximumShapeChange < 8, "Runoff concentrated sediment into excessive spikes on the small hill fixture.");
            Vector3 exported = runoff.PassExportedSedimentSolidVolumes;
            Check(exported.x + exported.y + exported.z > 0, "Runoff outlets did not carry sediment out of the patch.");
            Check(Math.Abs(runoff.FinalSolidVolume - runoff.InitialSolidVolume - runoff.PassWeatheredRockSolidVolume + exported.x + exported.y + exported.z) <
                Math.Max(0.001, (runoff.InitialSolidVolume + runoff.PassWeatheredRockSolidVolume) * 0.0001),
                "Weathered rock and outlet losses did not balance sediment.");
            var weakRequest = JsonUtility.FromJson<ProceduralLocationRequest>(JsonUtility.ToJson(request));
            weakRequest.hydraulicErosionStrength = 0.25f;
            process = new GpuHydraulicErosionProcessor(runoffShader).Process(weaker, weakRequest, (_, __) => { });
            try { while (process.MoveNext()) yield return process.Current; } finally { (process as IDisposable)?.Dispose(); }
            Check(maximumWear > Difference(rock, weaker.BedrockElevation) + 0.1f,
                "The strength range must provide a distinctly stronger full-strength result.");
            process = new GpuHydraulicErosionProcessor(runoffShader).Process(runoffRepeat, request, (_, __) => { });
            try { while (process.MoveNext()) yield return process.Current; } finally { (process as IDisposable)?.Dispose(); }
            Check(Difference(runoff.BedrockElevation, runoffRepeat.BedrockElevation) == 0,
                "Repeated runoff changed rock weathering.");
            for (int layer = 0; layer < ProceduralSedimentLayers.Count; layer++)
                for (int z = 0; z < runoff.Resolution; z++)
                    for (int x = 0; x < runoff.Resolution; x++)
                        for (int channel = 0; channel < 4; channel++)
                            Check(runoff.Sediments.Layers[layer][z, x][channel] == runoffRepeat.Sediments.Layers[layer][z, x][channel],
                                "Repeated runoff changed material thickness.");
            ValidateColumnsAndTerrain();
            Check(CountTextures() == texturesBefore, "Layered GPU textures leaked.");
            Result = "Passed: delayed/staggered GPU readback and cancellation, rock exposure, finite supply, buried-layer shielding, sand/gravel/mud transport, per-material conservation, repeatability, bounded runoff weathering and strength response, snapshot isolation, Unity terrain blending and GPU cleanup.";
            Debug.Log("[TerrainMaterialResponseValidation] " + Result);
        }

        private static IEnumerator ValidateReadbackLifetime()
        {
            const int size = 4, count = size * size;
            RenderTexture bed = new RenderTexture(size, size, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear) {
                name = "Readback Validation Bed", dimension = UnityEngine.Rendering.TextureDimension.Tex2DArray, volumeDepth = 4 };
            RenderTexture limiter = new RenderTexture(size, size, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear) {
                name = "Readback Validation Limiter" };
            try
            {
                Check(bed.Create() && limiter.Create(), "Readback fixtures failed to allocate.");
                RenderTexture previous = RenderTexture.active;
                try
                {
                    for (int layer = 0; layer < 4; layer++)
                    {
                        Graphics.SetRenderTarget(bed, 0, CubemapFace.Unknown, layer);
                        GL.Clear(false, true, new Color(0, 0.1f * (layer + 1), 0.2f, 0.3f));
                    }
                    RenderTexture.active = limiter;
                    GL.Clear(false, true, new Color(0.5f, 0, 0, 0));
                }
                finally { RenderTexture.active = previous; }

                bool borrowedCompleted = false, borrowedSucceeded = false;
                var borrowed = UnityEngine.Rendering.AsyncGPUReadback.Request(bed, 0, completed =>
                {
                    borrowedSucceeded = !completed.hasError;
                    borrowedCompleted = true;
                });
                using var ownedBed = new GpuReadbackBuffer<Color>(bed, count * 4);
                while (!ownedBed.IsCompleted || !borrowedCompleted) yield return null;
                Check(!ownedBed.HasError && borrowedSucceeded, "Initial readback fixture failed.");
                // Reproduce the lifetime gap without changing production timing or adding a test-only path.
                for (int frame = 0; frame < 5; frame++) yield return null;
                Check(borrowed.hasError, "The borrowed Unity request must have expired before testing owned storage.");
                using var ownedLimiter = new GpuReadbackBuffer<float>(limiter, count);
                while (!ownedLimiter.IsCompleted) yield return null;
                for (int frame = 0; frame < 5; frame++) yield return null;
                Check(!ownedBed.HasError && !ownedLimiter.HasError, "Owned completion status expired.");
                for (int layer = 0; layer < 4; layer++)
                    for (int pixel = 0; pixel < count; pixel++)
                    {
                        Color value = ownedBed.Data[layer * count + pixel];
                        Check(Mathf.Abs(value.g - 0.1f * (layer + 1)) < 0.000001f &&
                            Mathf.Abs(value.b - 0.2f) < 0.000001f && Mathf.Abs(value.a - 0.3f) < 0.000001f,
                            "Owned texture-array readback lost or reordered a stratum.");
                    }
                foreach (float value in ownedLimiter.Data)
                    Check(Mathf.Abs(value - 0.5f) < 0.000001f, "Owned limiter readback lost its data.");
                using var cancelled = new GpuReadbackBuffer<float>(limiter, count);
                cancelled.Dispose(); // Pending transfer must finish before storage/source release.
            }
            finally
            {
                bed.Release(); limiter.Release();
                UnityEngine.Object.DestroyImmediate(bed); UnityEngine.Object.DestroyImmediate(limiter);
            }
        }
        private static IEnumerator ValidateMarineSorting(ComputeShader shader)
        {
            var request = new ProceduralLocationRequest { currentSpeed = 0.75f,
                currentDirectionDegrees = 90, marineDurationSeconds = 60,
                hydraulicErosionQuality = HydraulicErosionQuality.Fast };
            MarineErosionSettings settings = MarineErosionSettings.Create(request, 64);
            ProceduralSubstrateData mixture = Patch(settings, false);
            for (int z = 0; z < mixture.Resolution; z++)
                for (int x = 0; x < mixture.Resolution; x++)
                {
                    float blob = Mathf.Exp(-((x - 14) * (x - 14) + (z - 16) * (z - 16)) / 12.0f);
                    mixture.Sediments.Set(2, x, z, new Color(0, 0.02f * blob, 0.02f * blob, 0.02f * blob));
                    mixture.BedrockElevation[z, x] -= mixture.Sediments.ThicknessAt(x, z);
                }
            Vector3 before = MaterialCentres(mixture);
            IEnumerator process = new GpuMarineErosionProcessor(shader).Process(mixture, settings, (_, __) => { });
            try { while (process.MoveNext()) yield return process.Current; } finally { (process as IDisposable)?.Dispose(); }
            Vector3 movement = MaterialCentres(mixture) - before;
            Debug.Log("[TerrainMaterialResponseValidation] Marine sand/gravel/mud centroid movement=" + movement.ToString("F6") + " m.");
            Check(movement.x > movement.y + 0.1f, "Sand did not separate from less mobile gravel.");
            Check(Mathf.Abs(movement.z - movement.x) > 0.05f, "Cohesive mud followed sand as an identical sheet.");
            Check(Mathf.Abs(movement.y) < 0.05f, "Subcritical flow transported gravel on a flat bed.");

            // Regression: different centroids alone can pass while the preview still contains
            // only rock and sand. Strip a sand veneer and require genuinely exposed gravel.
            request.marineDurationSeconds = 600;
            MarineErosionSettings armorSettings = MarineErosionSettings.Create(request, ProceduralLocationGenerator.TerrainSize);
            ProceduralSubstrateData armor = Patch(armorSettings, false);
            for (int z = 0; z < armor.Resolution; z++)
                for (int x = 0; x < armor.Resolution; x++)
                {
                    float blob = Mathf.Exp(-((x - 14) * (x - 14) + (z - 16) * (z - 16)) / 12.0f);
                    armor.Sediments.Set(2, x, z, new Color(0, 0, 0.05f * blob, 0.03f * blob));
                    armor.Sediments.Set(3, x, z, new Color(0, 0.01f * blob, 0, 0));
                    armor.BedrockElevation[z, x] -= armor.Sediments.ThicknessAt(x, z);
                    Check(armor.Sediments.SurfaceCoverage(x, z).b < 0.5f,
                        "The armoring fixture already exposes dominant gravel before transport.");
                }
            process = new GpuMarineErosionProcessor(shader).Process(armor, armorSettings, (_, __) => { });
            try { while (process.MoveNext()) yield return process.Current; } finally { (process as IDisposable)?.Dispose(); }
            int visibleGravel = 0, visibleMud = 0;
            for (int z = 0; z < armor.Resolution; z++)
                for (int x = 0; x < armor.Resolution; x++)
                {
                    Color exposed = armor.Sediments.SurfaceCoverage(x, z);
                    if (exposed.b > 0.5f) visibleGravel++;
                    if (exposed.a > 0.5f) visibleMud++;
                }
            Check(visibleGravel >= 10, "Selective transport moved fractions without exposing a visible gravel patch.");
            Check(visibleMud >= 10, "Transported mud remained hidden in the bulk mixture instead of forming visible deposits.");
            ValidateTerrainBlends(armor);
            Debug.Log("[TerrainMaterialResponseValidation] Newly gravel-dominant samples=" + visibleGravel);

            foreach (float veneer in new[] { 0.000001f, 0.06f })
            {
                ProceduralSubstrateData covered = Patch(settings, false);
                for (int z = 0; z < covered.Resolution; z++)
                    for (int x = 0; x < covered.Resolution; x++)
                    {
                        float blob = Mathf.Exp(-((x - 14) * (x - 14) + (z - 16) * (z - 16)) / 12.0f);
                        covered.Sediments.Set(2, x, z, new Color(0, 0.02f * blob, 0, 0));
                        covered.Sediments.Set(3, x, z, new Color(0, 0, veneer, 0));
                        covered.BedrockElevation[z, x] -= covered.Sediments.ThicknessAt(x, z);
                    }
                float[,] sand = covered.Sediments.GetThicknessGrid(2);
                process = new GpuMarineErosionProcessor(shader).Process(covered, settings, (_, __) => { });
                try { while (process.MoveNext()) yield return process.Current; } finally { (process as IDisposable)?.Dispose(); }
                float change = Difference(sand, covered.Sediments.GetThicknessGrid(2));
                if (veneer < LayeredSedimentSettings.MarineActiveLayerDepth)
                    Check(change > 0.0001f, "A trace gravel veneer sealed mobile sand underneath.");
                else
                    Check(change == 0, "Intact gravel armor did not shield buried sand.");
            }
        }

        private static Vector3 MaterialCentres(ProceduralSubstrateData data)
        {
            Vector3 moment = Vector3.zero, stock = Vector3.zero;
            for (int z = 0; z < data.Resolution; z++)
                for (int x = 0; x < data.Resolution; x++)
                {
                    Color v = data.Sediments.TotalAt(x, z);
                    Vector3 amounts = new Vector3(v.g, v.b, v.a);
                    moment += amounts * (x * data.CellSizeMetres + data.MinimumWorldCoordinate);
                    stock += amounts;
                }
            return new Vector3(moment.x / stock.x, moment.y / stock.y, moment.z / stock.z);
        }
        private static ProceduralSubstrateData Patch(MarineErosionSettings settings, bool mixed)
        {
            var data = new ProceduralSubstrateData(settings.Resolution, settings.DomainSizeMetres);
            for (int z = 0; z < data.Resolution; z++)
                for (int x = 0; x < data.Resolution; x++)
                {
                    data.InitializeCell(x, z, -2, 0);
                    if (mixed)
                    {
                        float blob = Mathf.Exp(-((x - 16) * (x - 16) + (z - 16) * (z - 16)) / 30.0f);
                        data.Sediments.Set(2, x, z, new Color(0, 0.12f * blob, 0.08f * blob, 0.04f * blob));
                        data.BedrockElevation[z, x] -= data.Sediments.ThicknessAt(x, z);
                    }
                }
            return data;
        }
        private static void ValidateColumnsAndTerrain()
        {
            ValidateInitialRockExposure();
            var data = new ProceduralSubstrateData(3, 640);
            var request = new ProceduralLocationRequest();
            var writer = data.Materials.GetOrCreateLayer("initial-sediment");
            for (int z = 0; z < 3; z++)
                for (int x = 0; x < 3; x++)
                {
                    data.InitializeCell(x, z, -10, 0);
                    data.Materials.GetOrCreateLayer("source").Paint(x, z, new Color(0.1f, 0.3f, 0.2f, 0.4f), TerrainMaterialBlend.Replace);
                    data.InitializeDeposits(x, z, request, writer);
                    Check(Mathf.Abs(data.HeightAt(x, z) + 10) < 0.00001f, "Assumed deposits changed input elevation.");
                }
            var clone = data.Copy();
            clone.Sediments.Set(3, 1, 1, new Color(0, 1, 0, 0));
            Check(data.Sediments.Layers[3][1, 1] == new Color(0, 0, 0, 0), "Snapshot shares mutable strata.");
            Color previous = data.Sediments.SurfaceCoverage(1, 1);
            clone.RefreshCoverage(1, 1, clone.Materials.GetOrCreateLayer("deposit"));
            Check(clone.Materials.CoverageAt(1, 1).g > previous.g, "New sand did not cover older mud.");
            Check(clone.Materials.CoverageAt(1, 1).r < previous.r,
                "New deposits must be able to bury initially exposed rock; the initial cover limit is not permanent.");
            ValidateTerrainBlends(data);
        }

        private static void ValidateTerrainBlends(ProceduralSubstrateData data)
        {
            var palette = Resources.Load<ProceduralTerrainMaterials>("ProceduralTerrainMaterials");
            Check(palette != null, "Four-material terrain palette is missing.");
            Check(palette.terrainMaterial != null && palette.terrainMaterial.shader.name == "OceanViz/Procedural Terrain Lit",
                "Procedural terrain must render with the anti-tiling terrain material.");
            Check(!ShaderUtil.ShaderHasError(palette.terrainMaterial.shader), "The anti-tiling terrain shader has compile errors.");
            TerrainData terrain = new TerrainData();
            try
            {
                palette.Apply(terrain, data, 0, 0);
                float[,,] blends = terrain.GetAlphamaps(0, 0, terrain.alphamapWidth, terrain.alphamapHeight);
                Check(terrain.terrainLayers.Length == 4, "Rendered terrain does not blend four materials.");
                // Every rock type swaps only the rock slot, so the blend stays at four layers and one shader pass.
                SeabedRockType original = data.RockType;
                var rockLayers = new System.Collections.Generic.HashSet<TerrainLayer>();
                foreach (SeabedRockType rockType in Enum.GetValues(typeof(SeabedRockType)))
                {
                    data.RockType = rockType;
                    palette.Apply(terrain, data, 0, 0);
                    Check(terrain.terrainLayers.Length == 4 && terrain.terrainLayers[0] == palette.Rock(rockType) &&
                        terrain.terrainLayers[1] == palette.sand && terrain.terrainLayers[2] == palette.coarse && terrain.terrainLayers[3] == palette.mud,
                        "Rock type " + rockType + " did not replace only the rock layer.");
                    Check(rockLayers.Add(terrain.terrainLayers[0]), "Two rock types share one rock layer: " + rockType);
                    Check(SeabedMaterialCatalog.Load().TryGetMaterial(terrain.terrainLayers[0], out SeabedMaterial material) && material == SeabedMaterial.Rock,
                        "Static species placement would not read the " + rockType + " rock layer as rock.");
                }
                data.RockType = original;
                for (int z = 0; z < terrain.alphamapHeight; z++)
                    for (int x = 0; x < terrain.alphamapWidth; x++)
                    {
                        // Unity stores alphamaps in 8-bit channels. Four independently quantized
                        // weights may sum within two byte steps of one after SetAlphamaps.
                        Check(Mathf.Abs(blends[z, x, 0] + blends[z, x, 1] + blends[z, x, 2] + blends[z, x, 3] - 1) <= 2.0f / 255,
                            "Unity terrain blend weights exceed their storage quantization tolerance.");
                    }
            }
            finally { UnityEngine.Object.DestroyImmediate(terrain); }
            ValidateMixingZone(palette);
        }

        /// <summary>A sharp rock/mud border must become a wider, irregular mixing zone that stays centred on the
        /// simulated border, leaves distant coverage unchanged and has seamless tile edges.</summary>
        private static void ValidateMixingZone(ProceduralTerrainMaterials palette)
        {
            // 384 m domain at 1 m spacing covers tiles -1..1; mud lies east of world x = 0, inside tile 0.
            var data = new ProceduralSubstrateData(385, 384);
            var source = data.Materials.GetOrCreateLayer("source");
            for (int z = 0; z < data.Resolution; z++)
                for (int x = 0; x < data.Resolution; x++)
                    if (data.MinimumWorldCoordinate + x * data.CellSizeMetres >= 0.0f)
                        source.Paint(x, z, new Color(0, 0, 0, 1), TerrainMaterialBlend.Replace);
            TerrainData centre = new TerrainData();
            TerrainData east = new TerrainData();
            try
            {
                palette.Apply(centre, data, 0, 0);
                // The east tile's samples reach past the domain edge, exercising edge extension.
                palette.Apply(east, data, 1, 0);
                int resolution = centre.alphamapWidth;
                float spacing = ProceduralLocationGenerator.TerrainSize / (resolution - 1);
                float[,,] blends = centre.GetAlphamaps(0, 0, resolution, resolution);
                float[,,] eastBlends = east.GetAlphamaps(0, 0, resolution, resolution);
                for (int z = 0; z < resolution; z++)
                    for (int material = 0; material < 4; material++)
                        Check(blends[z, resolution - 1, material] == eastBlends[z, 0, material],
                            "Adjacent procedural tiles disagree on their shared alphamap edge.");
                float reach = ProceduralTerrainMaterials.MaximumDisplacementMetres + spacing;
                float crossingSum = 0.0f, spanSum = 0.0f;
                for (int z = 0; z < resolution; z++)
                {
                    float firstMud = float.NaN, crossing = float.NaN, lastMixed = float.NaN;
                    for (int x = 0; x < resolution; x++)
                    {
                        float worldX = (x - (resolution - 1) * 0.5f) * spacing;
                        float mud = blends[z, x, 3];
                        if (Mathf.Abs(worldX) > reach)
                        {
                            float expected = 0.0f;
                            if (worldX > 0.0f) expected = 1.0f;
                            Check(Mathf.Abs(mud - expected) <= 1.0f / 255, "Border mixing changed coverage far from any material border.");
                        }
                        if (float.IsNaN(firstMud) && mud > 0.02f) firstMud = worldX;
                        if (float.IsNaN(crossing) && mud >= 0.5f) crossing = worldX;
                        if (mud < 0.98f) lastMixed = worldX;
                    }
                    Check(Mathf.Abs(crossing) <= reach, "Border mixing moved a border further than its maximum displacement.");
                    crossingSum += crossing;
                    spanSum += lastMixed - firstMud;
                }
                Check(Mathf.Abs(crossingSum / resolution) <= 1.0f, "Border mixing shifted the border on average (" + crossingSum / resolution + " m).");
                // Simulated borders are about 1 m wide. Each rendered edge must be softer, and the border must wander so
                // both materials take turns dominating across a band several metres wide.
                Check(spanSum / resolution >= 2.5f,
                    "Rendered material edges are too sharp for height blending to interlock (" + spanSum / resolution + " m).");
                int interlockedColumns = 0;
                for (int x = 0; x < resolution; x++)
                {
                    bool rockDominates = false, mudDominates = false;
                    for (int z = 0; z < resolution; z++)
                    {
                        if (blends[z, x, 3] > 0.5f) mudDominates = true;
                        else rockDominates = true;
                    }
                    if (rockDominates && mudDominates) interlockedColumns++;
                }
                Check(interlockedColumns * spacing >= 5.0f,
                    "Rendered material borders do not interlock over a wide zone (" + interlockedColumns * spacing + " m).");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(centre);
                UnityEngine.Object.DestroyImmediate(east);
            }
        }

        private static void ValidateInitialRockExposure()
        {
            var request = new ProceduralLocationRequest();
            foreach (float rock in new[] { 0.0f, 0.05f, 0.25f, 0.76f, 1.0f })
                foreach (Color mixture in new[] { new Color(0, 1, 0, 0), new Color(0, 0, 1, 0),
                    new Color(0, 0, 0, 1), new Color(0, 0.3f, 0.2f, 0.5f) })
                {
                    var data = new ProceduralSubstrateData(3, 64);
                    var source = data.Materials.GetOrCreateLayer("formation");
                    var initialized = data.Materials.GetOrCreateLayer("initial-sediment");
                    data.InitializeCell(1, 1, -10, 0);
                    Color authored = mixture * (1 - rock) + new Color(rock, 0, 0, 0);
                    source.Paint(1, 1, authored, TerrainMaterialBlend.Replace);
                    data.InitializeDeposits(1, 1, request, initialized);
                    Color exposed = data.Materials.CoverageAt(1, 1);
                    Check(exposed.r >= rock - 0.000001f,
                        "Initial surface/buried deposits hid authored rock exposure: " + rock + " -> " + exposed.r);
                    Check(Mathf.Abs(exposed.r + exposed.g + exposed.b + exposed.a - 1) < 0.000001f,
                        "Initial physical coverage must stay normalized.");
                    Check(Mathf.Abs(data.HeightAt(1, 1) + 10) < 0.00001f,
                        "Preserving rock exposure changed initial terrain height.");
                    if (rock == 0.76f)
                    {
                        Check(Mathf.Abs(exposed.r - rock) < 0.000001f,
                            "Rock-heavy formation must survive physical initialization.");
                        Check(data.Sediments.ThicknessAt(1, 1) < 0.015f,
                            "Rock-heavy cells must have thin physical cover, including buried deposits.");
                    }
                    if (rock == 1) Check(data.Sediments.ThicknessAt(1, 1) == 0, "Bare rock acquired buried deposits.");
                    if (rock == 0 && mixture.g == 1)
                        Check(Mathf.Abs(data.Sediments.ThicknessAt(1, 1) - 1.025f) < 0.000001f,
                            "Fully sand-covered ground lost its configured surface and buried supplies.");
                }
        }
        private static float Difference(float[,] a, float[,] b)
        {
            float maximum = 0;
            for (int z = 0; z < a.GetLength(0); z++)
                for (int x = 0; x < a.GetLength(1); x++) maximum = Mathf.Max(maximum, Mathf.Abs(a[z, x] - b[z, x]));
            return maximum;
        }

        private static int CountTextures()
        {
            int count = 0;
            foreach (RenderTexture texture in Resources.FindObjectsOfTypeAll<RenderTexture>())
                if (texture.name.StartsWith("Layered Sediment ")) count++;
            return count;
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }
    }
}
