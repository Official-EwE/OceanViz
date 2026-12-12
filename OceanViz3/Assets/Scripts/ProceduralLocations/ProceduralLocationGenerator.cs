using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.IO;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;

namespace OceanViz3
{
    /// <summary>
    /// Builds a temporary procedural seabed, deterministic loose rocks, its visual surrounding
    /// terrain, water, environment, and the playable area's camera boundary. Shore, Slope, and
    /// Flat, Canyon or a georeferenced public LAT patch are independent base choices. Optional formation and connected hydraulic
    /// erosion are later layers. Runoff and a prescribed-current marine pass transport finite sand/gravel/mud over
    /// a rock foundation with bounded runoff weathering, and emit substrate maps for previews, exports, and static species placement
    /// (through the main terrain's alphamaps). All tiles share that surface, 513-sample heightmaps, and identical
    /// borders. Fish habitat boid bounds fill the playable area plus a margin (see ProceduralBoidHabitats);
    /// runtime currents remain outside this stage.
    /// </summary>
    public sealed class ProceduralLocationGenerator : MonoBehaviour
    {
        public const int HeightmapResolution = 513;
        public const int OuterSupportingRingGenerationResolution = 65;
        public const float TerrainSize = ProceduralTerrainProfile.TerrainSize;
        public const int SupportingTerrainRadius = 2;
        /// <summary>
        /// Rings of supporting tiles around the playable tile that the camera can see up close. They get the full
        /// heightmap resolution, loose rocks and static species; the rings beyond are distant backdrop only.
        /// </summary>
        public const int DetailedTerrainRadius = 1;
        public const int TerrainGridSize = SupportingTerrainRadius * 2 + 1;
        public const float VisualTerrainSize = TerrainSize * TerrainGridSize;
        // Keep runoff outlets, the current fade and the upstream shelter fetch outside
        // the displayed patch. The surrounding substrate remains part of physical budgets.
        public const float SimulationMargin = 64.0f;
        public const float SimulationTerrainSize = VisualTerrainSize + 2 * SimulationMargin;
        public const int CameraCollisionLayer = 3;
        public const float TerrainNoiseAmplitude = ProceduralTerrainProfile.NoiseAmplitude;
        public const int MaximumLooseRockCountPerTile = 200;
        // Screen-space error (pixels) allowed before Unity simplifies the terrain mesh: Unity's default, as in the handmade
        // locations. 1 was tried while the mesh coarsened close to the camera, but that came from the height range and the
        // straight-line sampling (see GeneratedRangeTerrainProfile and ProceduralTerrainHeightfield); with those fixed, 1 kept
        // the same close-range detail at over three times the triangles (about 910k instead of 280k in a typical view).
        public const float HeightmapPixelError = 5.0f;
        private const int HeightmapRowsPerFrame = 8;
        // Enough rows to occupy every core while keeping each preview frame short.
        private const int SampledRowsPerFrame = 32;
        /// <summary>Name of the generated water root; Terrain Preview hides everything under it.</summary>
        public const string WaterRootName = "Procedural Water";
        private const string ReceiveDecalsRenderingLayer = "Receive Decals";
        public static readonly Vector3 CameraStartPosition = new Vector3(0.0f, -12.0f, -6.0f);

        [Header("Mediterranean references")]
        [SerializeField] private TerrainLayer terrainLayer;
        [SerializeField] private GameObject looseRockPrefab;
        // The handmade locations' water: surface (following the camera), godrays, floating debris and caustics.
        [SerializeField] private GameObject locationWaterPrefab;
        // The handmade locations' invisible water-line mesh, offered as the WaterSurface habitat for floating species.
        [SerializeField] private Mesh waterSpawnSurfaceMesh;
        [SerializeField] private Material skyboxMaterial;
        [SerializeField] private VolumeProfile globalVolumeProfile;
        [SerializeField] private UniversalRenderPipelineAsset pipelineAsset;
        [SerializeField] private ScriptableRendererData rendererData;
        [SerializeField] private ComputeShader hydraulicErosionComputeShader;

        private readonly List<TerrainData> runtimeTerrainData = new List<TerrainData>();
        private GameObject generatedRoot;
        private Terrain generatedMainTerrain;
        private Terrain[,] generatedTerrainGrid;
        private GameObject previousRoot;
        private Terrain previousMainTerrain;
        private Terrain[,] previousTerrainGrid;
        private readonly List<TerrainData> previousTerrainData = new List<TerrainData>();
        private bool hasGeneratedTerrain;
        private bool generationPending;
        private readonly ProceduralGenerationCache stageCache = new ProceduralGenerationCache();
        private readonly List<string> reusedStages = new List<string>();
        private bool cacheableProcessing;
        private readonly ProceduralGenerationStore savedGeneration = new ProceduralGenerationStore();
        // A substrate loaded from disk, used by the next generation in place of the simulations when its settings still match.
        private ProceduralSubstrateData restoredSubstrate;
        private bool usedRestoredSubstrate;
        public IReadOnlyList<string> LastReusedStages => reusedStages;
        /// <summary>
        /// Optional watcher of the real generation stages, used only to record the process for videos. While set,
        /// generation skips every stage cache and the saved generation so each stage really runs.
        /// </summary>
        internal IProceduralProcessObserver ProcessObserver { get; set; }
        public long CachedStageBytes => stageCache.Bytes;

        public LocationScript GeneratedLocationScript { get; private set; }
        public Vector3 GeneratedCameraStartPosition { get; private set; } = CameraStartPosition;
        public bool HasGeneratedTerrain => hasGeneratedTerrain;
        /// <summary>The displayed result remains available while a replacement is built out of view.</summary>
        public GameObject CurrentContentRoot
        {
            get
            {
                if (generationPending) return previousRoot;
                return generatedRoot;
            }
        }
        public ProceduralSubstrateMaps SubstrateMaps
        {
            get
            {
                GameObject root = CurrentContentRoot;
                if (root == null) return null;
                return root.GetComponent<ProceduralSubstrateMaps>();
            }
        }

        [Serializable]
        private sealed class HeightmapExportMetadata
        {
            public int width;
            public int height;
            public float sampleSpacingMetres;
            public float minimumWorldXMetres;
            public float minimumWorldZMetres;
            public string pixelValues;
            public string orientation;
        }

        /// <summary>
        /// Writes the currently displayed 640 m terrain as one 32-bit floating-point EXR in
        /// world metres, plus matching substrate maps. JSON sidecars record source grid registration,
        /// channel units, generation inputs, and sediment budgets for authoring and scientific review.
        /// </summary>
        public string SaveCurrentHeightmap()
        {
            Debug.Assert(!generationPending, "Heightmap and substrate exports require a completed generation.");
            if (generationPending) throw new InvalidOperationException("Wait for generation to finish before exporting terrain and material maps.");
            Debug.Assert(hasGeneratedTerrain && generatedTerrainGrid != null,
                "A generated terrain grid is required before exporting its heightmap.");
            int tileStride = HeightmapResolution - 1;
            int resolution = TerrainGridSize * tileStride + 1;
            float[] samples = new float[resolution * resolution];
            for (int tileZ = 0; tileZ < TerrainGridSize; tileZ++)
            {
                for (int tileX = 0; tileX < TerrainGridSize; tileX++)
                {
                    Terrain tile = generatedTerrainGrid[tileX, tileZ];
                    Debug.Assert(tile != null, "Heightmap export requires every terrain tile.");
                    TerrainData data = tile.terrainData;
                    float[,] heights = data.GetHeights(0, 0, HeightmapResolution, HeightmapResolution);
                    for (int z = 0; z < HeightmapResolution; z++)
                    {
                        int globalRow = (tileZ * tileStride + z) * resolution;
                        for (int x = 0; x < HeightmapResolution; x++)
                        {
                            samples[globalRow + tileX * tileStride + x] =
                                tile.transform.position.y + heights[z, x] * data.size.y;
                        }
                    }
                }
            }

            string directory = Path.Combine(Application.persistentDataPath, "Heightmaps");
            Directory.CreateDirectory(directory);
            string filename = "OceanViz-heightmap-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" +
                Guid.NewGuid().ToString("N").Substring(0, 8);
            string imagePath = Path.Combine(directory, filename + ".exr");
            Texture2D texture = new Texture2D(resolution, resolution, GraphicsFormat.R32_SFloat,
                TextureCreationFlags.None);
            try
            {
                texture.SetPixelData(samples, 0);
                texture.Apply(false, false);
                File.WriteAllBytes(imagePath, texture.EncodeToEXR(Texture2D.EXRFlags.OutputAsFloat));
            }
            finally
            {
                Destroy(texture);
            }
            HeightmapExportMetadata metadata = new HeightmapExportMetadata
            {
                width = resolution,
                height = resolution,
                sampleSpacingMetres = TerrainSize / tileStride,
                minimumWorldXMetres = -VisualTerrainSize * 0.5f,
                minimumWorldZMetres = -VisualTerrainSize * 0.5f,
                pixelValues = "world elevation in metres; water surface is 0",
                orientation = "left to right is west to east; bottom to top is south to north"
            };
            File.WriteAllText(Path.Combine(directory, filename + ".json"),
                JsonUtility.ToJson(metadata, true));
            Debug.Assert(SubstrateMaps != null, "Generated heightmap exports require matching substrate maps.");
            SubstrateMaps.Export(Path.Combine(directory, filename));
            return imagePath;
        }

        public void CreateStarterLocation(TurbidityPalette palette)
        {
            Debug.Assert(GeneratedLocationScript == null, "The starter location can only be created once.");
            ValidateReferences();
            ProceduralTerrainProfile profile = new FlatTerrainProfile(30.0f, 0.5f, ProceduralLocationRequest.StageOneSeed);
            generatedRoot = new GameObject("Starter Procedural Location");
            SceneManager.MoveGameObjectToScene(generatedRoot, gameObject.scene);
            float[,] heights = new float[HeightmapResolution, HeightmapResolution];
            float normalizedHeight = (profile.GetBaseHeight(0.0f, 0.0f) - profile.TerrainBaseY) / profile.VerticalSize;
            for (int z = 0; z < HeightmapResolution; z++)
            {
                for (int x = 0; x < HeightmapResolution; x++)
                {
                    heights[z, x] = normalizedHeight;
                }
            }
            ProceduralSubstrateData starterData = new ProceduralSubstrateData(129, TerrainSize);
            for (int z = 0; z < starterData.Resolution; z++)
                for (int x = 0; x < starterData.Resolution; x++)
                    starterData.InitializeCell(x, z, profile.GetBaseHeight(0.0f, 0.0f), 0.6f);
            starterData.SimulationDescription = "Flat starter seabed with uniform sand; no simulation.";
            generatedRoot.AddComponent<ProceduralSubstrateMaps>().Initialize(starterData);
            generatedMainTerrain = CreateTerrainTile(new ProceduralLocationRequest { looseRockDensity = 0.0f },
                0, 0, heights, profile, true);
            CreateWaterSurface();
            CreateCameraBounds(profile);
            ProceduralBoidHabitats boidHabitats = CreateBoidHabitats(new[] { generatedMainTerrain });
            CreateEnvironment();
            ApplyEnvironmentSettings();
            LocationScript locationScript = gameObject.AddComponent<LocationScript>();
            locationScript.ConfigureProceduralLocation(generatedMainTerrain, new Terrain[,] { { generatedMainTerrain } },
                pipelineAsset, rendererData, palette, "ProceduralLocation:" + Guid.NewGuid().ToString("N"));
            locationScript.SetProceduralBoidHabitats(boidHabitats);
            GeneratedLocationScript = locationScript;
            hasGeneratedTerrain = false;
        }

        /// <summary>
        /// Loads the last saved generation for the next Generate call and returns its settings, so generating them rebuilds
        /// the saved seabed without running the simulations. False, with a logged reason, when no usable save exists.
        /// </summary>
        public bool TryRestoreSavedGeneration(out ProceduralLocationRequest request)
        {
            request = null;
            Debug.Assert(!generationPending, "A saved generation cannot be restored while another generation is pending.");
            if (!savedGeneration.TryLoad(out ProceduralSubstrateData data)) return false;
            restoredSubstrate = data;
            request = JsonUtility.FromJson<ProceduralLocationRequest>(JsonUtility.ToJson(data.GenerationRequest));
            return true;
        }

        public IEnumerator Generate(
            ProceduralLocationRequest request,
            TurbidityPalette palette,
            Action<float, string> reportProgress,
            Action beforeCommit)
        {
            Debug.Assert(request != null, "Procedural generation requires a request.");
            Debug.Assert(palette != null, "Procedural generation requires a turbidity palette.");
            Debug.Assert(beforeCommit != null, "Procedural generation requires a commit callback.");
            ValidateReferences();
            reusedStages.Clear();
            cacheableProcessing = true;
            usedRestoredSubstrate = false;
            if (request.terrainSource == ProceduralTerrainSource.PublicData)
            {
                IEnumerator resolve = publicTerrainDownload.Resolve(request.sourceLatitude, request.sourceLongitude, reportProgress,
                    dataset => request.sourceDatasetIdentifier = dataset.Source.identifier);
                try { while (resolve.MoveNext()) yield return resolve.Current; }
                finally { (resolve as IDisposable)?.Dispose(); }
            }
            resolvedGeology = null;
            if (request.rockTypeAutomatic)
            {
                // A synthetic seabed has no real location, so its automatic rock type is the generic rock.
                request.rockType = SeabedRockType.Generic;
                if (request.terrainSource == ProceduralTerrainSource.PublicData)
                {
                    IEnumerator lookup = seabedGeologyLookup.Resolve(request.sourceLatitude, request.sourceLongitude,
                        message => reportProgress(0.36f, message), geology => resolvedGeology = geology);
                    try { while (lookup.MoveNext()) yield return lookup.Current; }
                    finally { (lookup as IDisposable)?.Dispose(); }
                    Debug.Assert(resolvedGeology != null, "The seabed geology lookup must always return a result.");
                    request.rockType = resolvedGeology.rockType;
                }
            }
            ProceduralTerrainProfile terrainProfile = CreateTerrainProfile(request);
            IEnumerator currentResolution = ResolveWaterCurrent(request, terrainProfile, reportProgress);
            try { while (currentResolution.MoveNext()) yield return currentResolution.Current; }
            finally { (currentResolution as IDisposable)?.Dispose(); }

            Debug.Assert(!generationPending, "A procedural generation is already pending.");
            if (generationPending) throw new InvalidOperationException("A procedural generation is already pending.");
            previousRoot = generatedRoot;
            previousMainTerrain = generatedMainTerrain;
            previousTerrainGrid = generatedTerrainGrid;
            previousTerrainData.AddRange(runtimeTerrainData);
            runtimeTerrainData.Clear();
            generationPending = true;

            generatedRoot = new GameObject("Generated Procedural Location");
            SceneManager.MoveGameObjectToScene(generatedRoot, gameObject.scene);
            generatedRoot.SetActive(false);
            try
            {
                reportProgress(0.42f, "Creating terrain");
                yield return null;
                IEnumerator terrainGeneration = CreateTerrainGrid(request, terrainProfile, reportProgress);
                try
                {
                    while (terrainGeneration.MoveNext()) yield return terrainGeneration.Current;
                }
                finally
                {
                    (terrainGeneration as IDisposable)?.Dispose();
                }
                Debug.Assert(generatedMainTerrain != null, "Procedural generation requires a main terrain tile.");
                Terrain terrain = generatedMainTerrain;

                reportProgress(0.80f, "Creating water");
                yield return null;
                CreateWaterSurface();

                reportProgress(0.84f, "Creating camera bounds");
                yield return null;
                CreateCameraBounds(terrainProfile);

                reportProgress(0.86f, "Creating fish habitats");
                yield return null;
                List<Terrain> terrainTiles = new List<Terrain>();
                foreach (Terrain tile in generatedTerrainGrid) terrainTiles.Add(tile);
                ProceduralBoidHabitats boidHabitats = CreateBoidHabitats(terrainTiles);

                reportProgress(0.88f, "Initializing environment");
                yield return null;
                CreateEnvironment();

                beforeCommit();
                generatedRoot.SetActive(true);
                ApplyEnvironmentSettings();

                Terrain[,] staticPlacementTerrains = GetDetailedTerrains(generatedTerrainGrid);
                if (GeneratedLocationScript == null)
                {
                    LocationScript locationScript = gameObject.AddComponent<LocationScript>();
                    locationScript.ConfigureProceduralLocation(terrain, staticPlacementTerrains, pipelineAsset, rendererData,
                        palette, "ProceduralLocation:" + Guid.NewGuid().ToString("N"));
                    GeneratedLocationScript = locationScript;
                }
                else
                {
                    GeneratedLocationScript.ReplaceProceduralTerrain(terrain, staticPlacementTerrains, palette,
                        "ProceduralLocation:" + Guid.NewGuid().ToString("N"));
                }
                GeneratedLocationScript.SetProceduralBoidHabitats(boidHabitats);
                if (previousRoot != null)
                {
                    ReleaseSubstrateMaps(previousRoot);
                    // Destroy completes at frame end; deactivate now so tag lookups no longer find the old boid bounds.
                    previousRoot.SetActive(false);
                    Destroy(previousRoot);
                }
                foreach (TerrainData oldTerrainData in previousTerrainData)
                {
                    Destroy(oldTerrainData);
                }
                previousTerrainData.Clear();
                previousRoot = null;
                previousMainTerrain = null;
                previousTerrainGrid = null;
                generationPending = false;
                hasGeneratedTerrain = true;
                // A restored generation is already on disk; incomplete processing (no compute support) is not worth keeping.
                if (!usedRestoredSubstrate && cacheableProcessing) savedGeneration.Save(SubstrateMaps.Data);
            }
            finally
            {
                restoredSubstrate = null;
                if (generationPending) AbortGeneration();
            }
        }

        public void AbortGeneration()
        {
            if (!generationPending)
            {
                return;
            }
            if (generatedRoot != null)
            {
                ReleaseSubstrateMaps(generatedRoot);
                Destroy(generatedRoot);
            }
            foreach (TerrainData terrainData in runtimeTerrainData)
            {
                Destroy(terrainData);
            }
            runtimeTerrainData.Clear();
            generatedRoot = previousRoot;
            generatedMainTerrain = previousMainTerrain;
            generatedTerrainGrid = previousTerrainGrid;
            if (previousRoot != null)
            {
                RenderSettings.sun = previousRoot.GetComponentInChildren<Light>();
            }
            runtimeTerrainData.AddRange(previousTerrainData);
            previousTerrainData.Clear();
            previousRoot = null;
            previousMainTerrain = null;
            previousTerrainGrid = null;
            generationPending = false;
        }

        public static float[,] CreateDeterministicHeights(int seed)
        {
            ProceduralLocationRequest request = new ProceduralLocationRequest
            {
                seed = seed
            };
            ProceduralTerrainProfile terrainProfile = CreateTerrainProfile(request);
            ProceduralTerrainHeightLayers layers = new ProceduralTerrainHeightLayers(request, terrainProfile);
            return CreateTileHeights(0, 0, HeightmapResolution, terrainProfile, layers, null);
        }

        private static float[,] CreateTileHeights(
            int tileX,
            int tileZ,
            int heightmapResolution,
            ProceduralTerrainProfile terrainProfile,
            ProceduralTerrainHeightLayers layers,
            ProceduralTerrainHeightfield connectedHeightfield)
        {
            float[,] heights = new float[heightmapResolution, heightmapResolution];
            FillTileHeightRows(
                heights,
                0,
                heightmapResolution,
                tileX,
                tileZ,
                heightmapResolution,
                terrainProfile,
                layers,
                connectedHeightfield);
            return heights;
        }

        private static void FillTileHeightRows(
            float[,] heights,
            int firstRow,
            int rowLimit,
            int tileX,
            int tileZ,
            int heightmapResolution,
            ProceduralTerrainProfile terrainProfile,
            ProceduralTerrainHeightLayers layers,
            ProceduralTerrainHeightfield connectedHeightfield)
        {
            float sampleSpacing = TerrainSize / (heightmapResolution - 1);

            for (int z = firstRow; z < rowLimit; z++)
            {
                for (int x = 0; x < heightmapResolution; x++)
                {
                    float worldX = (tileX * TerrainSize) - TerrainSize * 0.5f + x * sampleSpacing;
                    float worldZ = (tileZ * TerrainSize) - TerrainSize * 0.5f + z * sampleSpacing;
                    float worldHeight;
                    if (connectedHeightfield != null && connectedHeightfield.Contains(worldX, worldZ))
                    {
                        worldHeight = connectedHeightfield.SampleHeight(worldX, worldZ);
                    }
                    else
                    {
                        worldHeight = layers.Sample(worldX, worldZ);
                    }
                    heights[z, x] = Mathf.Clamp01((worldHeight - terrainProfile.TerrainBaseY) / terrainProfile.VerticalSize);
                }
            }
        }

        private IEnumerator CreateTerrainGrid(
            ProceduralLocationRequest request,
            ProceduralTerrainProfile terrainProfile,
            Action<float, string> reportProgress)
        {
            Terrain[,] terrains = new Terrain[TerrainGridSize, TerrainGridSize];
            generatedMainTerrain = null;
            ProceduralTerrainHeightLayers layers = new ProceduralTerrainHeightLayers(request, terrainProfile);

            ProceduralTerrainHeightfield connectedHeightfield = null;
            IEnumerator sedimentGeneration = CreateLayeredSubstrate(request, layers, reportProgress,
                result => connectedHeightfield = result);
            try { while (sedimentGeneration.MoveNext()) yield return sedimentGeneration.Current; }
            finally { (sedimentGeneration as IDisposable)?.Dispose(); }
            ProceduralSubstrateMaps pendingMaps = generatedRoot.GetComponent<ProceduralSubstrateMaps>();
            Debug.Assert(connectedHeightfield != null && pendingMaps != null, "Generation must produce substrate and elevation together.");
            terrainProfile = new GeneratedRangeTerrainProfile(terrainProfile, pendingMaps.Data);

            List<Vector2Int> tileCoordinates = CreateTileCoordinatesInRingOrder();
            Dictionary<Vector2Int, float[,]> finalTileHeights = new Dictionary<Vector2Int, float[,]>(tileCoordinates.Count);
            int substrateTileResolution = Mathf.RoundToInt(TerrainSize / connectedHeightfield.CellSizeMetres) + 1;
            int totalHeightSamples = 0;
            foreach (Vector2Int coordinate in tileCoordinates)
            {
                int resolution = Mathf.Max(GetGenerationHeightmapResolution(coordinate.x, coordinate.y), substrateTileResolution);
                totalHeightSamples += resolution * resolution;
            }
            int completedHeightSamples = 0;
            float startTime = Time.realtimeSinceStartup;

            for (int tileIndex = 0; tileIndex < tileCoordinates.Count; tileIndex++)
            {
                Vector2Int coordinate = tileCoordinates[tileIndex];
                int tileX = coordinate.x;
                int tileZ = coordinate.y;
                int generationResolution = Mathf.Max(GetGenerationHeightmapResolution(tileX, tileZ), substrateTileResolution);
                float[,] generatedHeights = new float[generationResolution, generationResolution];
                for (int firstRow = 0; firstRow < generationResolution; firstRow += SampledRowsPerFrame)
                {
                    int rowLimit = Mathf.Min(firstRow + SampledRowsPerFrame, generationResolution);
                    // Sampling only reads the immutable profile, layers and heightfield, so rows run on all cores.
                    Parallel.For(firstRow, rowLimit, row => FillTileHeightRows(
                        generatedHeights,
                        row,
                        row + 1,
                        tileX,
                        tileZ,
                        generationResolution,
                        terrainProfile,
                        layers,
                        connectedHeightfield));
                    completedHeightSamples += (rowLimit - firstRow) * generationResolution;
                    float terrainProgress = completedHeightSamples / (float)totalHeightSamples;
                    float elapsedSeconds = Time.realtimeSinceStartup - startTime;
                    string progressText = "Creating terrain " + (tileIndex + 1) + "/" + tileCoordinates.Count;
                    progressText += " - " + Mathf.RoundToInt(terrainProgress * 100.0f) + "%";
                    progressText += " - " + elapsedSeconds.ToString("0.0") + " s";
                    reportProgress(Mathf.Lerp(0.68f, 0.75f, terrainProgress), progressText);
                    yield return null;
                }

                // Every source grid samples the same smooth substrate field, with spacing dividing the field's
                // cells. Additional border shaping would break that contract.
                finalTileHeights.Add(coordinate, ResampleHeightmap(generatedHeights, HeightmapResolution));
            }

            MatchFinalTerrainBorders(finalTileHeights);

            for (int tileIndex = 0; tileIndex < tileCoordinates.Count; tileIndex++)
            {
                Vector2Int coordinate = tileCoordinates[tileIndex];
                int tileX = coordinate.x;
                int tileZ = coordinate.y;

                bool isMainTerrain = tileX == 0 && tileZ == 0;
                Terrain terrain = CreateTerrainTile(
                    request,
                    tileX,
                    tileZ,
                    finalTileHeights[coordinate],
                    terrainProfile,
                    isMainTerrain);
                terrains[tileX + SupportingTerrainRadius, tileZ + SupportingTerrainRadius] = terrain;
                if (isMainTerrain)
                {
                    generatedMainTerrain = terrain;
                }

                reportProgress(
                    Mathf.Lerp(0.75f, 0.79f, (tileIndex + 1) / (float)tileCoordinates.Count),
                    "Creating terrain tiles " + (tileIndex + 1) + "/" + tileCoordinates.Count);
                yield return null;
            }

            ConnectTerrainNeighbors(terrains);
            generatedTerrainGrid = terrains;
            Debug.Assert(generatedMainTerrain != null, "Procedural generation requires a main terrain tile.");

            GeneratedCameraStartPosition = FindSafeCameraStart(terrainProfile, generatedMainTerrain);
        }

        private static Vector3 FindSafeCameraStart(ProceduralTerrainProfile profile, Terrain terrain)
        {
            Vector3 preferred = profile.CameraStartPosition;
            float bestX = preferred.x;
            float bestZ = preferred.z;
            float bestGround = SampleMainTerrainHeight(terrain, bestX, bestZ);
            if (bestGround + 2.0f > -1.0f || bestGround + 1.0f >= preferred.y)
            {
                float[] candidates = { -48.0f, 0.0f, 48.0f };
                foreach (float z in candidates)
                {
                    foreach (float x in candidates)
                    {
                        float ground = SampleMainTerrainHeight(terrain, x, z);
                        if (ground < bestGround)
                        {
                            bestGround = ground;
                            bestX = x;
                            bestZ = z;
                        }
                    }
                }
            }
            if (bestGround + 2.0f >= -1.0f)
            {
                Debug.LogWarning("[ProceduralLocationGenerator] No sampled underwater camera start has two metres of clearance.");
            }
            float cameraY = Mathf.Max(preferred.y, bestGround + 2.0f);
            cameraY = Mathf.Min(cameraY, -1.0f);
            return new Vector3(bestX, cameraY, bestZ);
        }

        private IEnumerator CreateLayeredSubstrate(ProceduralLocationRequest request, ProceduralTerrainHeightLayers layers,
            Action<float, string> reportProgress, Action<ProceduralTerrainHeightfield> complete)
        {
            MarineErosionSettings settings = MarineErosionSettings.Create(request, SimulationTerrainSize);
            string finalKey = ProceduralGenerationCache.FinalKey(request);
            ProceduralSubstrateData data;
            bool observing = ProcessObserver != null;
            if (observing) cacheableProcessing = false;
            if (!observing && restoredSubstrate != null)
            {
                data = restoredSubstrate;
                restoredSubstrate = null;
                // The lookups run again (from their offline caches); a changed rock or current means the save is out of date.
                if (ProceduralGenerationCache.FinalKey(data.GenerationRequest) == finalKey)
                {
                    data.GenerationRequest = JsonUtility.FromJson<ProceduralLocationRequest>(JsonUtility.ToJson(request));
                    usedRestoredSubstrate = true;
                    Reused("saved generation", reportProgress);
                    stageCache.Store(stageCache.Final, finalKey, data, ProceduralGenerationCache.Size(data));
                    complete(BuildSubstrateResult(data));
                    yield break;
                }
                Debug.LogWarning("[ProceduralLocationGenerator] The saved procedural location no longer matches its settings " +
                    "(the rock or current lookup changed), so it is generated again.");
            }
            if (!observing && stageCache.Final.TryGet(finalKey, out ProceduralSubstrateData finalSnapshot))
            {
                data = finalSnapshot.Copy();
                data.GenerationRequest = JsonUtility.FromJson<ProceduralLocationRequest>(JsonUtility.ToJson(request));
                Reused("final layered substrate", reportProgress);
                complete(BuildSubstrateResult(data));
                yield break;
            }
            string runoffKey = ProceduralGenerationCache.RunoffKey(request);
            if (!observing && stageCache.Runoff.TryGet(runoffKey, out ProceduralSubstrateData runoffSnapshot))
            {
                data = runoffSnapshot.Copy();
                Reused("runoff and sediment strata", reportProgress);
            }
            else
            {
                string initialKey = ProceduralGenerationCache.InitialKey(request);
                if (!observing && stageCache.Initial.TryGet(initialKey, out ProceduralSubstrateData initial))
                {
                    data = initial.Copy();
                    Reused("initial sediment strata", reportProgress);
                }
                else
                {
                    data = new ProceduralSubstrateData(settings.Resolution, settings.DomainSizeMetres);
                    ImportedTerrainProfile imported = layers.BaseProfile as ImportedTerrainProfile;
                    if (imported != null)
                    {
                        data.SourceMetadata = imported.Dataset.Source;
                        data.SourceSubstrateClasses = new byte[data.Resolution, data.Resolution];
                        data.SourceInterpolationFlags = new byte[data.Resolution, data.Resolution];
                    }
                    string broadKey = ProceduralGenerationCache.BaseKey(request);
                    if (observing)
                    {
                        IEnumerator observation = ProcessObserver.ObserveFormation(new ProceduralFormationAssembly(layers, request));
                        try { while (observation.MoveNext()) yield return observation.Current; }
                        finally { (observation as IDisposable)?.Dispose(); }
                    }
                    ProceduralGenerationCache.BroadSamples broad = null;
                    bool reused = !observing && stageCache.Broad.TryGet(broadKey, out broad);
                    if (!reused) broad = new ProceduralGenerationCache.BroadSamples {
                        Heights = new float[data.Resolution, data.Resolution], Ridges = new float[data.Resolution, data.Resolution] };
                    else Reused("base and formation samples", reportProgress);
                    for (int firstRow = 0; firstRow < data.Resolution; firstRow += SampledRowsPerFrame)
                    {
                        int lastRow = Mathf.Min(firstRow + SampledRowsPerFrame, data.Resolution);
                        if (!reused) SampleBaseRows(data, layers, broad.Heights, broad.Ridges, firstRow, lastRow);
                        InitializeRows(data, imported, broad.Heights, firstRow, lastRow);
                        reportProgress(Mathf.Lerp(0.42f, 0.48f, lastRow / (float)data.Resolution), "Sampling base and formation");
                        yield return null;
                    }
                    if (!reused) stageCache.Store(stageCache.Broad, broadKey, broad, (long)data.Resolution * data.Resolution * 8);
                    InitialMaterialWriters writers = CreateInitialMaterialWriters(data, request, imported != null);
                    for (int firstRow = 0; firstRow < data.Resolution; firstRow += HeightmapRowsPerFrame)
                    {
                        int lastRow = Mathf.Min(firstRow + HeightmapRowsPerFrame, data.Resolution);
                        ComposeInitialMaterialRows(data, layers, request, broad.Heights, broad.Ridges, writers, firstRow, lastRow);
                        reportProgress(Mathf.Lerp(0.48f, 0.52f, lastRow / (float)data.Resolution), "Establishing finite gravel, sand and mud deposits");
                        yield return null;
                    }
                    data.SimulationDescription = "Permanent rock with assumed finite gravel/sand/mud strata. Deposits are placed below the input surface; source heights are unchanged.";
                    data.InitialMaterialSolidVolumes = data.Sediments.SolidVolumes(data.CellSizeMetres);
                    data.FinalMaterialSolidVolumes = data.InitialMaterialSolidVolumes;
                    data.InitialSolidVolume = data.InitialMaterialSolidVolumes.x + data.InitialMaterialSolidVolumes.y + data.InitialMaterialSolidVolumes.z;
                    data.FinalSolidVolume = data.InitialSolidVolume;
                    stageCache.Snapshot(stageCache.Initial, initialKey, data);
                }
                bool runoffProcessed = false;
                if (request.hydraulicErosionStrength > 0)
                {
                    if (!GpuLayeredSedimentProcessor.IsSupported)
                    {
                        cacheableProcessing = false;
                        Debug.LogWarning("[ProceduralLocationGenerator] Layered runoff compute unavailable; retaining initial deposits.");
                    }
                    else
                    {
                        GpuHydraulicErosionProcessor processor = new GpuHydraulicErosionProcessor(hydraulicErosionComputeShader);
                        if (observing) processor.StepObserver = ProcessObserver.ObserveTransport;
                        IEnumerator runoff = processor.Process(data, request,
                            (progress, message) => reportProgress(Mathf.Lerp(0.52f, 0.58f, progress), message));
                        try { while (runoff.MoveNext()) yield return runoff.Current; }
                        finally { (runoff as IDisposable)?.Dispose(); }
                        Debug.Assert(processor.Succeeded, "Runoff must validate the complete finite substrate.");
                        runoffProcessed = true;
                    }
                }
                // Without runoff the initial snapshot already holds this state; another copy would only cost time.
                if (cacheableProcessing && runoffProcessed) stageCache.Snapshot(stageCache.Runoff, runoffKey, data);
            }
            data.GenerationRequest = JsonUtility.FromJson<ProceduralLocationRequest>(JsonUtility.ToJson(request));
            if (request.marineErosionEnabled && request.marineDurationSeconds > 0)
            {
                if (!GpuMarineErosionProcessor.IsSupported)
                {
                    cacheableProcessing = false;
                    Debug.LogWarning("[ProceduralLocationGenerator] Layered marine compute unavailable; retaining pre-marine deposits.");
                }
                else
                {
                    ComputeShader shader = Resources.Load<ComputeShader>("Shaders/MarineTerrainErosion");
                    Debug.Assert(shader != null, "Layered marine processing requires its compute shader.");
                    GpuMarineErosionProcessor processor = new GpuMarineErosionProcessor(shader);
                    IEnumerator simulation = processor.Process(data, settings,
                        (progress, message) => reportProgress(Mathf.Lerp(0.58f, 0.67f, progress), message));
                    try { while (simulation.MoveNext()) yield return simulation.Current; }
                    finally { (simulation as IDisposable)?.Dispose(); }
                    Debug.Assert(processor.Succeeded, "Marine processing must validate the complete finite substrate.");
                }
            }
            if (cacheableProcessing) stageCache.Store(stageCache.Final, finalKey, data, ProceduralGenerationCache.Size(data));
            ProceduralTerrainHeightfield result = BuildSubstrateResult(data);
            reportProgress(0.68f, "Physical sediment and material maps ready");
            yield return null;
            complete(result);
        }

        // The three initial-substrate passes below are shared by generation and process recordings,
        // so a recording shows exactly what a generation builds.

        /// <summary>Samples base and formation height and ridge for a band of rows on all cores (immutable inputs only).</summary>
        internal static void SampleBaseRows(ProceduralSubstrateData data, ProceduralTerrainHeightLayers layers,
            float[,] heights, float[,] ridges, int firstRow, int lastRow)
        {
            Parallel.For(firstRow, lastRow, z =>
            {
                float worldZ = data.MinimumWorldCoordinate + z * data.CellSizeMetres;
                for (int x = 0; x < data.Resolution; x++)
                {
                    layers.Sample(data.MinimumWorldCoordinate + x * data.CellSizeMetres, worldZ, out float height, out float ridge);
                    heights[z, x] = height; ridges[z, x] = ridge;
                }
            });
        }

        /// <summary>Starts each cell at its sampled surface; an imported source also records its mapped class and quality.</summary>
        internal static void InitializeRows(ProceduralSubstrateData data, ImportedTerrainProfile imported, float[,] heights,
            int firstRow, int lastRow)
        {
            for (int z = firstRow; z < lastRow; z++)
                for (int x = 0; x < data.Resolution; x++)
                {
                    data.InitializeCell(x, z, heights[z, x], 0);
                    if (imported == null) continue;
                    float worldX = data.MinimumWorldCoordinate + x * data.CellSizeMetres;
                    float worldZ = data.MinimumWorldCoordinate + z * data.CellSizeMetres;
                    data.SourceSubstrateClasses[z, x] = imported.GetSourceSubstrateClass(worldX, worldZ);
                    data.SourceInterpolationFlags[z, x] = imported.GetSourceInterpolationFlag(worldX, worldZ);
                }
        }

        internal readonly struct InitialMaterialWriters
        {
            public readonly ProceduralMaterialLayer Shape;
            public readonly ProceduralMaterialLayer Formation;
            public readonly ProceduralMaterialLayer Deposits;

            public InitialMaterialWriters(ProceduralMaterialLayer shape, ProceduralMaterialLayer formation, ProceduralMaterialLayer deposits)
            {
                Shape = shape; Formation = formation; Deposits = deposits;
            }
        }

        internal static InitialMaterialWriters CreateInitialMaterialWriters(ProceduralSubstrateData data,
            ProceduralLocationRequest request, bool importedSource)
        {
            string baseName = "base-shape";
            if (importedSource) baseName = "imported-substrate";
            ProceduralMaterialLayer shape = data.Materials.GetOrCreateLayer(baseName);
            // A disabled formation gets no material layer, so it costs no allocation, copies or export.
            ProceduralMaterialLayer formation = null;
            if (request.formationEnabled) formation = data.Materials.GetOrCreateLayer("formation");
            ProceduralMaterialLayer deposits = data.Materials.GetOrCreateLayer("initial-sediment");
            return new InitialMaterialWriters(shape, formation, deposits);
        }

        /// <summary>
        /// Paints base and formation materials, then places the assumed finite deposits below the surface, for a band of
        /// rows on all cores. Each cell writes only its own material and sediment state and reads immutable inputs.
        /// </summary>
        internal static void ComposeInitialMaterialRows(ProceduralSubstrateData data, ProceduralTerrainHeightLayers layers,
            ProceduralLocationRequest request, float[,] heights, float[,] ridges, InitialMaterialWriters writers, int firstRow, int lastRow)
        {
            Parallel.For(firstRow, lastRow, z =>
            {
                for (int x = 0; x < data.Resolution; x++)
                {
                    layers.WriteMaterials(data, heights, ridges, x, z, writers.Shape, writers.Formation);
                    data.InitializeDeposits(x, z, request, writers.Deposits);
                }
            });
        }

        private ProceduralTerrainHeightfield BuildSubstrateResult(ProceduralSubstrateData data)
        {
            ProceduralTerrainHeightfield result = new ProceduralTerrainHeightfield(data.Resolution, data.DomainSizeMetres);
            for (int z = 0; z < data.Resolution; z++)
                for (int x = 0; x < data.Resolution; x++)
                    result.SetBaseHeight(x, z, data.HeightAt(x, z));
            // Rock type selects the rock texture and (when formation is enabled, via BaseKey) shapes rocky formations.
            Debug.Assert(data.GenerationRequest != null, "Generated substrate must carry its request.");
            data.RockType = data.GenerationRequest.rockType;
            data.Geology = resolvedGeology;
            data.RealWorldCurrent = ResolvedCurrent;
            generatedRoot.AddComponent<ProceduralSubstrateMaps>().Initialize(data);
            return result;
        }

        private void Reused(string stage, Action<float, string> reportProgress)
        {
            reusedStages.Add(stage);
            reportProgress(0.50f, "Reusing " + stage);
        }

        private static float SampleMainTerrainHeight(Terrain terrain, float worldX, float worldZ)
        {
            Debug.Assert(terrain != null, "Camera placement requires the main terrain.");
            float u = (worldX + TerrainSize * 0.5f) / TerrainSize;
            float v = (worldZ + TerrainSize * 0.5f) / TerrainSize;
            return terrain.transform.position.y + terrain.terrainData.GetInterpolatedHeight(u, v);
        }

        private static List<Vector2Int> CreateTileCoordinatesInRingOrder()
        {
            List<Vector2Int> coordinates = new List<Vector2Int>(TerrainGridSize * TerrainGridSize);
            for (int ring = 0; ring <= SupportingTerrainRadius; ring++)
            {
                for (int tileZ = -ring; tileZ <= ring; tileZ++)
                {
                    for (int tileX = -ring; tileX <= ring; tileX++)
                    {
                        if (Mathf.Max(Mathf.Abs(tileX), Mathf.Abs(tileZ)) == ring)
                        {
                            coordinates.Add(new Vector2Int(tileX, tileZ));
                        }
                    }
                }
            }
            return coordinates;
        }

        private static int GetGenerationHeightmapResolution(int tileX, int tileZ)
        {
            int ring = Mathf.Max(Mathf.Abs(tileX), Mathf.Abs(tileZ));
            if (ring == 0)
            {
                return HeightmapResolution;
            }
            // The playable tile and the ring around it sample the smooth heightfield at full resolution, so the camera never
            // sees the simulation grid's cells. The outer ring only needs the grid itself.
            if (ring <= DetailedTerrainRadius)
            {
                return HeightmapResolution;
            }
            return OuterSupportingRingGenerationResolution;
        }

        private static float[,] ResampleHeightmap(float[,] sourceHeights, int targetResolution)
        {
            int sourceHeight = sourceHeights.GetLength(0);
            int sourceWidth = sourceHeights.GetLength(1);
            Debug.Assert(sourceHeight == sourceWidth, "Procedural terrain heightmaps must be square.");
            Debug.Assert(sourceHeight > 1, "Procedural terrain heightmaps require at least two samples per side.");
            Debug.Assert(targetResolution >= sourceHeight,
                "The final TerrainData resolution must not be lower than its generation resolution.");

            if (sourceHeight == targetResolution)
            {
                return sourceHeights;
            }

            float[,] resampledHeights = new float[targetResolution, targetResolution];
            float sourceCoordinateScale = (sourceHeight - 1) / (float)(targetResolution - 1);
            for (int targetZ = 0; targetZ < targetResolution; targetZ++)
            {
                float sourceZ = targetZ * sourceCoordinateScale;
                int lowerZ = Mathf.FloorToInt(sourceZ);
                int upperZ = Mathf.Min(lowerZ + 1, sourceHeight - 1);
                float zProgress = sourceZ - lowerZ;

                for (int targetX = 0; targetX < targetResolution; targetX++)
                {
                    float sourceX = targetX * sourceCoordinateScale;
                    int lowerX = Mathf.FloorToInt(sourceX);
                    int upperX = Mathf.Min(lowerX + 1, sourceWidth - 1);
                    float xProgress = sourceX - lowerX;
                    float lowerHeight = Mathf.Lerp(
                        sourceHeights[lowerZ, lowerX],
                        sourceHeights[lowerZ, upperX],
                        xProgress);
                    float upperHeight = Mathf.Lerp(
                        sourceHeights[upperZ, lowerX],
                        sourceHeights[upperZ, upperX],
                        xProgress);
                    resampledHeights[targetZ, targetX] = Mathf.Lerp(lowerHeight, upperHeight, zProgress);
                }
            }
            return resampledHeights;
        }

        private static void MatchFinalTerrainBorders(Dictionary<Vector2Int, float[,]> tileHeights)
        {
            int lastSample = HeightmapResolution - 1;
            for (int tileZ = -SupportingTerrainRadius; tileZ <= SupportingTerrainRadius; tileZ++)
            {
                for (int tileX = -SupportingTerrainRadius; tileX < SupportingTerrainRadius; tileX++)
                {
                    Vector2Int leftCoordinate = new Vector2Int(tileX, tileZ);
                    Vector2Int rightCoordinate = new Vector2Int(tileX + 1, tileZ);
                    float[,] leftHeights = tileHeights[leftCoordinate];
                    float[,] rightHeights = tileHeights[rightCoordinate];
                    bool useLeftEdge = GetGenerationHeightmapResolution(tileX, tileZ) >=
                        GetGenerationHeightmapResolution(tileX + 1, tileZ);
                    for (int sample = 0; sample <= lastSample; sample++)
                    {
                        float sharedHeight = rightHeights[sample, 0];
                        if (useLeftEdge)
                        {
                            sharedHeight = leftHeights[sample, lastSample];
                        }
                        leftHeights[sample, lastSample] = sharedHeight;
                        rightHeights[sample, 0] = sharedHeight;
                    }
                }
            }

            for (int tileZ = -SupportingTerrainRadius; tileZ < SupportingTerrainRadius; tileZ++)
            {
                for (int tileX = -SupportingTerrainRadius; tileX <= SupportingTerrainRadius; tileX++)
                {
                    Vector2Int bottomCoordinate = new Vector2Int(tileX, tileZ);
                    Vector2Int topCoordinate = new Vector2Int(tileX, tileZ + 1);
                    float[,] bottomHeights = tileHeights[bottomCoordinate];
                    float[,] topHeights = tileHeights[topCoordinate];
                    bool useBottomEdge = GetGenerationHeightmapResolution(tileX, tileZ) >=
                        GetGenerationHeightmapResolution(tileX, tileZ + 1);
                    for (int sample = 0; sample <= lastSample; sample++)
                    {
                        float sharedHeight = topHeights[0, sample];
                        if (useBottomEdge)
                        {
                            sharedHeight = bottomHeights[lastSample, sample];
                        }
                        bottomHeights[lastSample, sample] = sharedHeight;
                        topHeights[0, sample] = sharedHeight;
                    }
                }
            }

            for (int tileZ = -SupportingTerrainRadius; tileZ < SupportingTerrainRadius; tileZ++)
            {
                for (int tileX = -SupportingTerrainRadius; tileX < SupportingTerrainRadius; tileX++)
                {
                    float[,] bottomLeft = tileHeights[new Vector2Int(tileX, tileZ)];
                    float[,] bottomRight = tileHeights[new Vector2Int(tileX + 1, tileZ)];
                    float[,] topLeft = tileHeights[new Vector2Int(tileX, tileZ + 1)];
                    float[,] topRight = tileHeights[new Vector2Int(tileX + 1, tileZ + 1)];
                    float sharedHeight = bottomLeft[lastSample, lastSample];
                    int highestGenerationResolution = GetGenerationHeightmapResolution(tileX, tileZ);
                    int candidateResolution = GetGenerationHeightmapResolution(tileX + 1, tileZ);
                    if (candidateResolution > highestGenerationResolution)
                    {
                        sharedHeight = bottomRight[lastSample, 0];
                        highestGenerationResolution = candidateResolution;
                    }
                    candidateResolution = GetGenerationHeightmapResolution(tileX, tileZ + 1);
                    if (candidateResolution > highestGenerationResolution)
                    {
                        sharedHeight = topLeft[0, lastSample];
                        highestGenerationResolution = candidateResolution;
                    }
                    candidateResolution = GetGenerationHeightmapResolution(tileX + 1, tileZ + 1);
                    if (candidateResolution > highestGenerationResolution)
                    {
                        sharedHeight = topRight[0, 0];
                    }
                    bottomLeft[lastSample, lastSample] = sharedHeight;
                    bottomRight[lastSample, 0] = sharedHeight;
                    topLeft[0, lastSample] = sharedHeight;
                    topRight[0, 0] = sharedHeight;
                }
            }
        }

        private Terrain CreateTerrainTile(
            ProceduralLocationRequest request,
            int tileX,
            int tileZ,
            float[,] heights,
            ProceduralTerrainProfile terrainProfile,
            bool isMainTerrain)
        {
            Debug.Assert(heights.GetLength(0) == HeightmapResolution && heights.GetLength(1) == HeightmapResolution,
                "Every generated TerrainData tile requires the shared final heightmap resolution.");
            TerrainData terrainData = new TerrainData();
            runtimeTerrainData.Add(terrainData);
            terrainData.name = "Procedural Terrain Data " + tileX + "," + tileZ;
            terrainData.heightmapResolution = HeightmapResolution;
            terrainData.size = new Vector3(TerrainSize, terrainProfile.VerticalSize, TerrainSize);
            ProceduralTerrainMaterials materials = Resources.Load<ProceduralTerrainMaterials>("ProceduralTerrainMaterials");
            Debug.Assert(materials != null, "Generated terrain requires the shared four-material palette.");
            if (materials == null) throw new InvalidOperationException("The procedural terrain material palette is missing.");
            ProceduralSubstrateMaps maps = generatedRoot.GetComponent<ProceduralSubstrateMaps>();
            Debug.Assert(maps != null && maps.Data != null, "Build substrate maps before creating terrain tiles.");
            materials.Apply(terrainData, maps.Data, tileX, tileZ);
            terrainData.SetHeights(0, 0, heights);

            GameObject terrainObject = Terrain.CreateTerrainGameObject(terrainData);
            terrainObject.transform.SetParent(generatedRoot.transform, false);
            terrainObject.transform.position = new Vector3(
                (tileX * TerrainSize) - TerrainSize * 0.5f,
                terrainProfile.TerrainBaseY,
                (tileZ * TerrainSize) - TerrainSize * 0.5f);

            Terrain terrain = terrainObject.GetComponent<Terrain>();
            TerrainCollider terrainCollider = terrainObject.GetComponent<TerrainCollider>();
            Debug.Assert(terrain != null, "Generated terrain tiles require a Terrain component.");
            Debug.Assert(terrainCollider != null, "Generated terrain tiles require a TerrainCollider component.");
            Debug.Assert(materials.terrainMaterial != null, "The procedural material palette must define the anti-tiling terrain material.");
            if (materials.terrainMaterial == null) throw new InvalidOperationException("The procedural terrain material is missing.");
            terrain.materialTemplate = materials.terrainMaterial;
            materials.ApplyRockAntiTiling(terrain, maps.Data.RockType);
            // Instancing provides per-pixel terrain normals and the terrain size the parallax offset needs.
            terrain.drawInstanced = true;
            terrain.heightmapPixelError = HeightmapPixelError;
            terrain.allowAutoConnect = false;
            // The water caustics are decals that only draw on the "Receive Decals" rendering layer, like on handmade terrains.
            uint receiveDecalsMask = RenderingLayerMask.GetMask(ReceiveDecalsRenderingLayer);
            Debug.Assert(receiveDecalsMask != 0, "The project's rendering layers must define " + ReceiveDecalsRenderingLayer + ".");
            terrain.renderingLayerMask = RenderingLayerMask.defaultRenderingLayerMask | receiveDecalsMask;

            if (isMainTerrain)
            {
                terrainObject.name = "Procedural Main Terrain";
                terrainObject.layer = CameraCollisionLayer;
            }
            else
            {
                terrainObject.name = "Procedural Supporting Terrain " + tileX + "," + tileZ;
                terrainCollider.enabled = false;
                Destroy(terrainCollider);
            }

            int terrainRing = Mathf.Max(Mathf.Abs(tileX), Mathf.Abs(tileZ));
            if (terrainRing <= DetailedTerrainRadius)
            {
                CreateLooseRocks(terrainData, request, tileX, tileZ);
            }

            return terrain;
        }

        private void CreateLooseRocks(
            TerrainData terrainData,
            ProceduralLocationRequest request,
            int tileX,
            int tileZ)
        {
            terrainData.treePrototypes = new[]
            {
                new TreePrototype
                {
                    prefab = looseRockPrefab,
                    bendFactor = 0.0f
                }
            };

            int rockCount = Mathf.RoundToInt(request.looseRockDensity * MaximumLooseRockCountPerTile);
            TreeInstance[] rocks = new TreeInstance[rockCount];
            int randomSeed;
            unchecked
            {
                randomSeed = request.seed * 486187739;
                randomSeed += tileX * 73856093;
                randomSeed += tileZ * 19349663;
                randomSeed += 31;
            }
            System.Random random = new System.Random(randomSeed);
            for (int index = 0; index < rockCount; index++)
            {
                float normalizedX = Mathf.Lerp(0.05f, 0.95f, (float)random.NextDouble());
                float normalizedZ = Mathf.Lerp(0.05f, 0.95f, (float)random.NextDouble());
                float scale = Mathf.Lerp(0.57f, 1.4f, (float)random.NextDouble());
                rocks[index] = new TreeInstance
                {
                    position = new Vector3(normalizedX, 0.0f, normalizedZ),
                    rotation = (float)random.NextDouble() * Mathf.PI * 2.0f,
                    widthScale = scale,
                    heightScale = scale,
                    color = Color.white,
                    lightmapColor = Color.white,
                    prototypeIndex = 0
                };
            }

            terrainData.SetTreeInstances(rocks, true);
        }

        /// <summary>The playable tile and its detailed rings, indexed [x, z] like the full grid.</summary>
        private static Terrain[,] GetDetailedTerrains(Terrain[,] terrainGrid)
        {
            Debug.Assert(terrainGrid != null && terrainGrid.GetLength(0) == TerrainGridSize,
                "Detailed terrains are taken from the complete generated grid.");
            int size = DetailedTerrainRadius * 2 + 1;
            int first = SupportingTerrainRadius - DetailedTerrainRadius;
            Terrain[,] detailed = new Terrain[size, size];
            for (int z = 0; z < size; z++)
            {
                for (int x = 0; x < size; x++)
                {
                    detailed[x, z] = terrainGrid[first + x, first + z];
                }
            }
            return detailed;
        }

        private static void ConnectTerrainNeighbors(Terrain[,] terrains)
        {
            int gridSize = terrains.GetLength(0);
            for (int z = 0; z < gridSize; z++)
            {
                for (int x = 0; x < gridSize; x++)
                {
                    Debug.Assert(terrains[x, z] != null, "The generated terrain grid must contain every tile.");
                    Debug.Assert(terrains[x, z].terrainData.heightmapResolution == HeightmapResolution,
                        "Every generated terrain tile must use the shared final heightmap resolution.");
                    Terrain left = null;
                    Terrain top = null;
                    Terrain right = null;
                    Terrain bottom = null;
                    if (x > 0)
                    {
                        left = terrains[x - 1, z];
                    }
                    if (z < gridSize - 1)
                    {
                        top = terrains[x, z + 1];
                    }
                    if (x < gridSize - 1)
                    {
                        right = terrains[x + 1, z];
                    }
                    if (z > 0)
                    {
                        bottom = terrains[x, z - 1];
                    }
                    terrains[x, z].SetNeighbors(left, top, right, bottom);
                }
            }
        }

        private static ProceduralTerrainProfile CreateTerrainProfile(ProceduralLocationRequest request)
        {
            float detailAmplitude = 0.0f;
            if (request.formationEnabled) detailAmplitude = request.terrainRelief;
            detailAmplitude = Mathf.Max(1.0f, detailAmplitude);
            if (request.terrainSource == ProceduralTerrainSource.PublicData)
            {
                PublicTerrainDataset dataset = PublicTerrainDataset.Load(request.sourceDatasetIdentifier);
                dataset.ValidateGeographicPatch(request.sourceLatitude, request.sourceLongitude);
                return new ImportedTerrainProfile(request, dataset, detailAmplitude);
            }
            Debug.Assert(request.terrainSource == ProceduralTerrainSource.Synthetic, "Unknown terrain source.");
            // Synthetic shapes are clean formulas; the warp roughens their large outlines.
            return new WarpedTerrainProfile(CreateSyntheticShape(request, detailAmplitude), request.seed);
        }

        private static ProceduralTerrainProfile CreateSyntheticShape(ProceduralLocationRequest request, float detailAmplitude)
        {
            if (request.terrainShape == ProceduralTerrainShape.Shore)
            {
                return new ShorelineTerrainProfile(request.depth, detailAmplitude, request.seed);
            }
            if (request.terrainShape == ProceduralTerrainShape.Slope)
            {
                return new SlopeTerrainProfile(request.depth, detailAmplitude,
                    request.slopeSteepness, request.slopeRiseDirectionDegrees, request.seed);
            }
            if (request.terrainShape == ProceduralTerrainShape.Canyon)
            {
                return new CanyonTerrainProfile(request.depth, detailAmplitude, request.seed);
            }
            Debug.Assert(request.terrainShape == ProceduralTerrainShape.Flat, "Unknown terrain shape.");
            return new FlatTerrainProfile(request.depth, detailAmplitude, request.seed);
        }

        private void CreateWaterSurface()
        {
            GameObject water = Instantiate(locationWaterPrefab, generatedRoot.transform);
            water.name = WaterRootName;
            water.transform.position = Vector3.zero;
            water.transform.rotation = Quaternion.identity;

            // The surface, godrays and debris keep the handmade locations' scale and follow the camera. The caustics
            // are fixed projectors, so they keep their depth band and are stretched to cover the whole visual grid.
            DecalProjector[] caustics = water.GetComponentsInChildren<DecalProjector>(true);
            Debug.Assert(caustics.Length == 2, "The location water prefab requires the small and large caustics projectors.");
            foreach (DecalProjector projector in caustics)
            {
                Vector3 position = projector.transform.position;
                projector.transform.position = new Vector3(0.0f, position.y, 0.0f);
                projector.size = new Vector3(VisualTerrainSize, VisualTerrainSize, projector.size.z);
                projector.pivot = new Vector3(0.0f, 0.0f, projector.pivot.z);
            }

            // Same placement as the model in the handmade locations: at the water line, rotated from its Z-up axes
            // and scaled from its 2 m plane to cover the 200 m around the camera area.
            RuntimeMeshHabitat.Create(generatedRoot.transform, "WaterSurface", waterSpawnSurfaceMesh, Vector3.zero,
                Quaternion.Euler(-90.0f, 0.0f, 0.0f), Vector3.one * 100.0f);
        }

        private void CreateCameraBounds(ProceduralTerrainProfile terrainProfile)
        {
            GameObject boundsRoot = new GameObject("CameraBounds");
            boundsRoot.transform.SetParent(generatedRoot.transform, false);

            const float wallThickness = 1.0f;
            float wallBottom = Mathf.Min(terrainProfile.TerrainBaseY, generatedMainTerrain.transform.position.y) - 1.0f;
            const float wallTop = 1.25f;
            float wallHeight = wallTop - wallBottom;
            float wallCenterY = (wallTop + wallBottom) * 0.5f;
            const int cameraRigLayer = 8;

            CreateBoundaryCollider(boundsRoot.transform, "North", new Vector3(0.0f, wallCenterY, 64.5f), new Vector3(130.0f, wallHeight, wallThickness), cameraRigLayer);
            CreateBoundaryCollider(boundsRoot.transform, "South", new Vector3(0.0f, wallCenterY, -64.5f), new Vector3(130.0f, wallHeight, wallThickness), cameraRigLayer);
            CreateBoundaryCollider(boundsRoot.transform, "East", new Vector3(64.5f, wallCenterY, 0.0f), new Vector3(wallThickness, wallHeight, 128.0f), cameraRigLayer);
            CreateBoundaryCollider(boundsRoot.transform, "West", new Vector3(-64.5f, wallCenterY, 0.0f), new Vector3(wallThickness, wallHeight, 128.0f), cameraRigLayer);
            CreateBoundaryCollider(boundsRoot.transform, "Ceiling", new Vector3(0.0f, 0.75f, 0.0f), new Vector3(130.0f, wallThickness, 130.0f), cameraRigLayer);
        }

        private ProceduralBoidHabitats CreateBoidHabitats(IReadOnlyList<Terrain> terrains)
        {
            ProceduralBoidHabitats boidHabitats = generatedRoot.AddComponent<ProceduralBoidHabitats>();
            boidHabitats.Build(terrains);
            return boidHabitats;
        }

        private static void CreateBoundaryCollider(Transform parent, string name, Vector3 position, Vector3 size, int layer)
        {
            GameObject boundary = new GameObject(name);
            boundary.layer = layer;
            boundary.transform.SetParent(parent, false);
            boundary.transform.position = position;
            BoxCollider collider = boundary.AddComponent<BoxCollider>();
            collider.size = size;
        }

        private void CreateEnvironment()
        {
            GameObject lightObject = new GameObject("Procedural Directional Light");
            lightObject.transform.SetParent(generatedRoot.transform, false);
            lightObject.transform.position = new Vector3(43.1f, 17.78f, -12.687f);
            lightObject.transform.rotation = new Quaternion(-0.027637018f, 0.805759f, -0.575854f, -0.13557601f);
            Light sunlight = lightObject.AddComponent<Light>();
            sunlight.type = LightType.Directional;
            sunlight.color = new Color(0.5803922f, 0.85882354f, 0.7529412f, 1.0f);
            sunlight.intensity = 6.0f;
            sunlight.useColorTemperature = true;
            sunlight.colorTemperature = 5000.0f;
            sunlight.shadows = LightShadows.Soft;
            // Added after the intensity is set, because it reads it as the surface intensity.
            lightObject.AddComponent<DepthAttenuatedLight>();

            GameObject volumeObject = new GameObject("Procedural Global Volume");
            volumeObject.transform.SetParent(generatedRoot.transform, false);
            Volume volume = volumeObject.AddComponent<Volume>();
            volume.isGlobal = true;
            volume.sharedProfile = globalVolumeProfile;
        }

        private void ApplyEnvironmentSettings()
        {
            RenderSettings.skybox = skyboxMaterial;
            RenderSettings.fog = true;
            RenderSettings.fogColor = new Color(0.0f, 0.48235297f, 0.45882356f, 1.0f);
            RenderSettings.fogMode = FogMode.Exponential;
            RenderSettings.fogDensity = 0.01f;
            RenderSettings.ambientIntensity = 0.91f;
            Light sunlight = generatedRoot.GetComponentInChildren<Light>(true);
            Debug.Assert(sunlight != null, "The procedural location requires a directional light.");
            RenderSettings.sun = sunlight;
        }

        private void ValidateReferences()
        {
            Debug.Assert(terrainLayer != null, "Procedural location requires the Mediterranean terrain layer.");
            Debug.Assert(looseRockPrefab != null, "Procedural location requires the Mediterranean loose rock prefab.");
            Debug.Assert(locationWaterPrefab != null, "Procedural location requires the location water prefab.");
            Debug.Assert(waterSpawnSurfaceMesh != null, "Procedural location requires the water spawn surface mesh.");
            Debug.Assert(skyboxMaterial != null, "Procedural location requires the Mediterranean skybox material.");
            Debug.Assert(globalVolumeProfile != null, "Procedural location requires the Mediterranean global volume profile.");
            Debug.Assert(pipelineAsset != null, "Procedural location requires the Mediterranean URP asset.");
            Debug.Assert(rendererData != null, "Procedural location requires the Mediterranean renderer data.");
            Debug.Assert(hydraulicErosionComputeShader != null, "Procedural location requires the project-owned hydraulic erosion compute shader.");
        }

        private static void ReleaseSubstrateMaps(GameObject root)
        {
            if (root == null) return;
            ProceduralSubstrateMaps maps = root.GetComponent<ProceduralSubstrateMaps>();
            if (maps != null) maps.ReleaseResources();
        }

        private readonly PublicTerrainDownload publicTerrainDownload = new PublicTerrainDownload();
        private readonly SeabedGeologyLookup seabedGeologyLookup = new SeabedGeologyLookup();
        // The lookup behind the current generation's automatic rock type; null for synthetic seabeds and manual choices.
        private SeabedGeology resolvedGeology;
        private readonly RealWorldCurrentLookup realWorldCurrentLookup = new RealWorldCurrentLookup();

        /// <summary>The real-world current lookup of the last generation; null when its current was set by hand.</summary>
        public RealWorldCurrent ResolvedCurrent { get; private set; }

        /// <summary>The visible water current (fish drift, plant sway) of the last generation, applied to the location by the scene controller.</summary>
        public CurrentEstimate GeneratedVisibleCurrent { get; private set; } = new CurrentEstimate
        {
            speed = LocationScript.DefaultWaterCurrentStrength * LocationScript.FullStrengthCurrentSpeed,
            bearingDegrees = 90.0f
        };

        /// <summary>
        /// Settles the location's current before any terrain work: with the real-world current enabled, the near-seabed value replaces
        /// the requested speed and direction (so the stage cache keys follow it) and the camera-depth value drives the visible current.
        /// Otherwise, or when no real-world value is available, the requested values drive both.
        /// </summary>
        private IEnumerator ResolveWaterCurrent(ProceduralLocationRequest request, ProceduralTerrainProfile terrainProfile, Action<float, string> reportProgress)
        {
            ResolvedCurrent = null;
            if (request.realWorldCurrentEnabled)
            {
                Debug.Assert(request.terrainSource == ProceduralTerrainSource.PublicData, "The real-world current needs public seabed data.");
                RealWorldCurrent resolved = null;
                IEnumerator lookup = realWorldCurrentLookup.Resolve(request.sourceLatitude, request.sourceLongitude, terrainProfile.Depth,
                    -terrainProfile.CameraStartPosition.y, message => reportProgress(0.38f, message), current => resolved = current);
                try { while (lookup.MoveNext()) yield return lookup.Current; }
                finally { (lookup as IDisposable)?.Dispose(); }
                Debug.Assert(resolved != null, "The real-world current lookup must always return a result.");
                ResolvedCurrent = resolved;
            }
            if (ResolvedCurrent != null && ResolvedCurrent.IsAvailable)
            {
                CurrentEstimate bottom = ResolvedCurrent.Bottom;
                if (bottom.speed > ProceduralLocationRequest.MaximumCurrentSpeed)
                    Debug.LogWarning("[ProceduralLocationGenerator] The real-world current of " + bottom.speed.ToString("0.00") +
                        " m/s is above the sediment model's " + ProceduralLocationRequest.MaximumCurrentSpeed + " m/s limit and is capped.");
                // Rounded to the slider's 0.01 m/s, well below the model's own accuracy.
                request.currentSpeed = Mathf.Min(Mathf.Round(bottom.speed * 100.0f) / 100.0f, ProceduralLocationRequest.MaximumCurrentSpeed);
                request.currentDirectionDegrees = bottom.WholeBearing;
                GeneratedVisibleCurrent = ResolvedCurrent.View;
            }
            else
            {
                GeneratedVisibleCurrent = new CurrentEstimate { speed = request.currentSpeed, bearingDegrees = request.currentDirectionDegrees };
            }
        }

        private void OnDestroy()
        {
            publicTerrainDownload.Cancel();
            seabedGeologyLookup.Cancel();
            realWorldCurrentLookup.Cancel();
            // Let a pending save finish so no background thread outlives the scene.
            savedGeneration.WaitForSave();
            ReleaseSubstrateMaps(generatedRoot);
            ReleaseSubstrateMaps(previousRoot);
            foreach (TerrainData terrainData in runtimeTerrainData)
            {
                if (terrainData != null)
                {
                    Destroy(terrainData);
                }
            }
            runtimeTerrainData.Clear();
            foreach (TerrainData terrainData in previousTerrainData)
            {
                if (terrainData != null)
                {
                    Destroy(terrainData);
                }
            }
            previousTerrainData.Clear();
        }
    }
}
