using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Owns the runtime maps for one generated root. All maps share world extent and texel-centre
    /// registration. Destruction or replacement releases their textures with the terrain root.
    /// </summary>
    public sealed class ProceduralSubstrateMaps : MonoBehaviour
    {
        public ProceduralSubstrateData Data { get; private set; }
        public Texture2D SurfaceCoverage { get; private set; }
        public Texture2D SedimentThickness { get; private set; }
        public Texture2D SedimentFractions { get; private set; }
        private readonly List<Texture2D> sedimentStrata = new List<Texture2D>();
        public IReadOnlyList<Texture2D> SedimentStrata => sedimentStrata;
        public Texture2D BedrockElevation { get; private set; }
        public Texture2D BedrockType { get; private set; }
        public Texture2D TerrainMetrics { get; private set; }
        public Texture2D SourceSubstrateClasses { get; private set; }
        public Texture2D SourceInterpolationFlags { get; private set; }
        private readonly Dictionary<string, Texture2D> layerContributions = new Dictionary<string, Texture2D>();
        public IReadOnlyDictionary<string, Texture2D> LayerContributions => layerContributions;

        public void Initialize(ProceduralSubstrateData data)
        {
            Debug.Assert(Data == null && data != null, "Substrate maps must be initialized exactly once.");
            Data = data;
            int count = data.Resolution * data.Resolution;
            Color[] coverage = new Color[count];
            Color[] metrics = new Color[count];
            Color[] fractions = new Color[count];
            float[] thickness = new float[count];
            float[] bedrock = new float[count];
            float[] types = new float[count];
            for (int z = 0; z < data.Resolution; z++)
                for (int x = 0; x < data.Resolution; x++)
                {
                    int index = z * data.Resolution + x;
                    coverage[index] = data.Materials.CoverageAt(x, z);
                    metrics[index] = data.TerrainMetricsAt(x, z);
                    thickness[index] = data.Sediments.ThicknessAt(x, z);
                    fractions[index] = data.Sediments.TotalAt(x, z);
                    bedrock[index] = data.BedrockElevation[z, x];
                    types[index] = data.BedrockTypeId;
                }
            SurfaceCoverage = MakeTexture(data.Resolution, TextureFormat.RGBAFloat, "Surface Coverage");
            SurfaceCoverage.SetPixels(coverage);
            SurfaceCoverage.Apply(false, false);
            TerrainMetrics = MakeTexture(data.Resolution, TextureFormat.RGBAFloat, "Terrain Metrics");
            TerrainMetrics.SetPixels(metrics);
            TerrainMetrics.Apply(false, false);
            SedimentThickness = MakeScalar(data.Resolution, thickness, "Sediment Thickness");
            SedimentFractions = MakeTexture(data.Resolution, TextureFormat.RGBAFloat, "Sediment Material Thicknesses");
            SedimentFractions.SetPixels(fractions); SedimentFractions.Apply(false, false);
            for (int layer = 0; layer < ProceduralSedimentLayers.Count; layer++)
            {
                for (int z = 0; z < data.Resolution; z++)
                    for (int x = 0; x < data.Resolution; x++) fractions[z * data.Resolution + x] = data.Sediments.Layers[layer][z, x];
                Texture2D stratum = MakeTexture(data.Resolution, TextureFormat.RGBAFloat, "Sediment Stratum " + layer);
                stratum.SetPixels(fractions); stratum.Apply(false, false); sedimentStrata.Add(stratum);
            }
            BedrockElevation = MakeScalar(data.Resolution, bedrock, "Bedrock Elevation");
            BedrockType = MakeScalar(data.Resolution, types, "Bedrock Material IDs");
            BedrockType.filterMode = FilterMode.Point;
            if (data.SourceMetadata != null)
            {
                Debug.Assert(data.SourceSubstrateClasses != null && data.SourceInterpolationFlags != null,
                    "Imported source metadata requires preserved source classes and quality flags.");
                for (int z = 0; z < data.Resolution; z++)
                    for (int x = 0; x < data.Resolution; x++)
                        types[z * data.Resolution + x] = data.SourceSubstrateClasses[z, x];
                SourceSubstrateClasses = MakeScalar(data.Resolution, types, "Source Substrate Classes");
                for (int z = 0; z < data.Resolution; z++)
                    for (int x = 0; x < data.Resolution; x++)
                        types[z * data.Resolution + x] = data.SourceInterpolationFlags[z, x];
                SourceInterpolationFlags = MakeScalar(data.Resolution, types, "Source Interpolation Flags");
                SourceSubstrateClasses.filterMode = FilterMode.Point;
                SourceInterpolationFlags.filterMode = FilterMode.Point;
            }
            foreach (ProceduralMaterialLayer layer in data.Materials.Layers)
            {
                for (int z = 0; z < data.Resolution; z++)
                    for (int x = 0; x < data.Resolution; x++)
                        coverage[z * data.Resolution + x] = layer.DeltaAt(x, z);
                Texture2D texture = MakeTexture(data.Resolution, TextureFormat.RGBAFloat, "Layer " + layer.Name);
                texture.SetPixels(coverage);
                texture.Apply(false, false);
                layerContributions.Add(layer.Name, texture);
            }
        }

        public void Export(string basePath)
        {
            Debug.Assert(Data != null, "Only initialized substrate maps can be exported.");
            WriteExr(basePath + "-surface-materials.exr", SurfaceCoverage);
            WriteExr(basePath + "-sediment-thickness.exr", SedimentThickness);
            WriteExr(basePath + "-sediment-material-thicknesses.exr", SedimentFractions);
            for (int layer = 0; layer < sedimentStrata.Count; layer++) WriteExr(basePath + "-sediment-stratum-" + layer + ".exr", sedimentStrata[layer]);
            WriteExr(basePath + "-bedrock-elevation.exr", BedrockElevation);
            WriteExr(basePath + "-bedrock-types.exr", BedrockType);
            WriteExr(basePath + "-terrain-metrics.exr", TerrainMetrics);
            if (SourceSubstrateClasses != null)
            {
                WriteExr(basePath + "-source-substrate-classes.exr", SourceSubstrateClasses);
                WriteExr(basePath + "-source-interpolation-flags.exr", SourceInterpolationFlags);
            }
            string[] layerNames = new string[layerContributions.Count];
            int layerIndex = 0;
            foreach (KeyValuePair<string, Texture2D> layer in layerContributions)
            {
                WriteExr(basePath + "-layer-" + layer.Key + ".exr", layer.Value);
                layerNames[layerIndex++] = layer.Key;
            }
            ExportMetadata metadata = new ExportMetadata
            {
                displayedTerrainExtentMetres = Mathf.Min(Data.DomainSizeMetres, ProceduralLocationGenerator.VisualTerrainSize),
                simulationMarginMetres = Mathf.Max(0, (Data.DomainSizeMetres - ProceduralLocationGenerator.VisualTerrainSize) * 0.5f),
                resolution = Data.Resolution,
                extentMetres = Data.DomainSizeMetres,
                sampleSpacingMetres = Data.CellSizeMetres,
                minimumWorldXMetres = Data.MinimumWorldCoordinate,
                minimumWorldZMetres = Data.MinimumWorldCoordinate,
                simulation = Data.SimulationDescription,
                initialSolidVolumeCubicMetres = Data.InitialSolidVolume,
                finalSolidVolumeCubicMetres = Data.FinalSolidVolume,
                limitedTransferCellSteps = Data.LimitedTransferCellSteps,
                initialMaterialSolidVolumes = Data.InitialMaterialSolidVolumes,
                finalMaterialSolidVolumes = Data.FinalMaterialSolidVolumes,
                weatheredRockSolidVolumeCubicMetres = Data.WeatheredRockSolidVolume,
                passWeatheredRockSolidVolumeCubicMetres = Data.PassWeatheredRockSolidVolume,
                exportedSedimentSolidVolumes = Data.ExportedSedimentSolidVolumes,
                passExportedSedimentSolidVolumes = Data.PassExportedSedimentSolidVolumes,
                request = Data.GenerationRequest,
                materialLayers = layerNames,
                source = Data.SourceMetadata,
                rockType = Data.RockType.ToString(),
                geology = Data.Geology,
                realWorldCurrent = Data.RealWorldCurrent
            };
            File.WriteAllText(basePath + "-substrate.json", JsonUtility.ToJson(metadata, true));
        }

        private static Texture2D MakeTexture(int resolution, TextureFormat format, string name)
        {
            Texture2D texture = new Texture2D(resolution, resolution, format, false, true);
            texture.name = "Procedural " + name;
            texture.wrapMode = TextureWrapMode.Clamp;
            texture.filterMode = FilterMode.Bilinear;
            return texture;
        }

        private static Texture2D MakeScalar(int resolution, float[] values, string name)
        {
            Texture2D texture = MakeTexture(resolution, TextureFormat.RFloat, name);
            texture.SetPixelData(values, 0);
            texture.Apply(false, false);
            return texture;
        }

        private static void WriteExr(string path, Texture2D texture)
        {
            File.WriteAllBytes(path, texture.EncodeToEXR(Texture2D.EXRFlags.OutputAsFloat));
        }

        private void OnDestroy()
        {
            ReleaseResources();
        }

        /// <summary>
        /// Explicitly releases maps when discarding an inactive replacement. Unity does not
        /// invoke OnDestroy for a component whose GameObject has never been active.
        /// </summary>
        public void ReleaseResources()
        {
            Release(SurfaceCoverage);
            Release(SedimentThickness);
            Release(SedimentFractions);
            foreach (Texture2D stratum in sedimentStrata) Release(stratum);
            sedimentStrata.Clear();
            Release(BedrockElevation);
            Release(BedrockType);
            Release(TerrainMetrics);
            Release(SourceSubstrateClasses);
            Release(SourceInterpolationFlags);
            foreach (Texture2D texture in layerContributions.Values) Release(texture);
            layerContributions.Clear();
            SurfaceCoverage = null;
            SedimentThickness = null;
            SedimentFractions = null;
            BedrockElevation = null;
            BedrockType = null;
            TerrainMetrics = null;
            SourceSubstrateClasses = null;
            SourceInterpolationFlags = null;
            Data = null;
        }

        private static void Release(UnityEngine.Object resource)
        {
            if (resource == null) return;
            if (Application.isPlaying) Destroy(resource);
            else DestroyImmediate(resource);
        }

        [Serializable]
        private sealed class ExportMetadata
        {
            public int schemaVersion = 8;
            public int resolution;
            public float extentMetres;
            public float displayedTerrainExtentMetres;
            public float simulationMarginMetres;
            public float sampleSpacingMetres;
            public float minimumWorldXMetres;
            public float minimumWorldZMetres;
            public string orientation = "x: west to east; image rows: south to north; samples include domain endpoints";
            public string textureRegistration = "world endpoints map to first/last texel centres; UV=(gridCoordinate+0.5)/resolution";
            public string heightEncoding = "float substrate elevation; joined Unity Terrain heightmap is quantized to TerrainData precision";
            public string surfaceMaterialsRGBA = "R=rock; G=sand; B=gravel; A=mud exposed coverage; sum=1. Derived from finite strata with smooth coating opacity. Initial mixed-source proportions and depth priors are assumptions.";
            public string sedimentFractionsRGBA = "R=0; G=sand, B=gravel, A=mud bulk thickness metres; not normalized";
            public string strata = "0=assumed basal gravel; 1=assumed buried sand; 2=mapped/formed substrate plus buried excess surface mixture; 3=active surface mixture/new granular deposits; 4=newly deposited mud coating; 5=newly deposited sand cover; bottom to top. Stratum 4 is mud only (A); stratum 5 is sand only (G). Deposited sand stays above deposited mud regardless of arrival order, an authoring rule.";
            public string formationRule = "Material-aware formation blended across organically warped material borders. Rock: overlapping lossless 16-bit heightmap stamps of real seafloor rocky reef outcrops (USGS California Seafloor Mapping Program 2m multibeam bathymetry, Data Series 781) grouped by rockType (mesas/slabs, granite blocks, craggy reefs, ribbed outcrops) and merged by smooth maximum. Sand: smooth low-contrast banks with transverse Phacelle sand waves across the water current and soft chutes on steep slopes. Coarse sediment: smooth open current-elongated gravel shoals. Mud: calm draped plains with faint flow streaks and branching submarine gullies on steep slopes. Detail variance v shifts scale and strength across ~320m regions. Material painting sharpens rocky outcrops and fills inter-reef channels without painting rock stripes on flat sediment. Double-precision Phacelle noise. Runoff/marine material responses remain separate.";
            public string sedimentAssumptions = "Default surface maxima: sand 0.6m, gravel 0.25m, mud 0.35m, weighted by initial coverage. Buried gravel and sand use half their maxima times non-rock coverage. Where initial rock coverage is positive, total cover is capped at -0.04m*ln(rock coverage), scaling all initial strata together to preserve rock exposure. Later deposits can bury rock. Subtract deposits from input surface to locate bedrock. Not measured geology.";
            public Vector3 initialMaterialSolidVolumes;
            public Vector3 finalMaterialSolidVolumes;
            public double weatheredRockSolidVolumeCubicMetres;
            public double passWeatheredRockSolidVolumeCubicMetres;
            public Vector3 exportedSedimentSolidVolumes;
            public Vector3 passExportedSedimentSolidVolumes;
            public string materialBudgetXYZ = "sand/gravel/mud solid cubic metres before/after the last pass. Expected final=initial+passWeatheredRockSolidVolume*{0.65,0.25,0.10}-passExportedSedimentSolidVolumes; deposit porosity 0.4, foundation treated as solid rock. Unprefixed weathered/exported volumes are cumulative across passes.";
            public string rockWeathering = "Accelerated GPU hydraulic and thermal/talus runoff: duration 8+52*strength seconds; maximum local rock wear 4*strength^2 metres; exposed rock wears hydraulically and along steep cliffs (>0.72 slope) into assumed 65% sand, 25% gravel, 10% mud solid volume. Existing cover shields rock. Marine leaves the incoming foundation fixed.";
            public string sedimentThicknessR = "total bulk sand+gravel+mud thickness, metres";
            public string bedrockElevationR = "rock foundation elevation after optional bounded runoff weathering, metres; sea level=0";
            public string bedrockTypesR = "categorical integer IDs, one rock family for the whole location: 1=generic rock; 2=granite and crystalline; 3=basalt and volcanic; 4=limestone and chalk; 5=sandstone; 6=mudstone and shale; nearest-neighbour resampling only";
            public string rockType;
            public string rockTypeRule = "The rock family selects the rock texture and shapes rocky Procedural Formation (strata ledges, domes, crags, fractures). With an automatic rock type it follows the EMODnet Geology pre-Quaternary map at the patch centre rounded to 0.01 degrees (see geology): the first lithology naming a rock family, else the second; where the point names none, the most detailed map entry naming one within 2, 5 or 10 km (geology.nearby, nearbyWithinKm). Otherwise the user chose it. geology.status: 0=no lookup (synthetic seabed or manual choice); 1=mapped rock at the point; 2=map names loose sediment or an unspecific material and no rock within 10 km; 3=nothing mapped and no rock within 10 km; 4=service unavailable; 5=estimate from the nearest mapped rock. Statuses 2-4 use generic rock. Source maps are 1:200,000 to 1:5,000,000, so this is a regional indication, not a site survey.";
            public SeabedGeology geology;
            public string materialIds = "1=rock; 2=sand; 3=coarse sediment/gravel; 4=mud. Deposits are finite and transportable. A permanent rock foundation can weather during runoff and remains fixed during marine transport.";
            public string sourceClassesR = "Source classification retained unchanged: 1=mud/sandy mud; 2=sand; 3=coarse sediment; 4=mixed sediment; 5=rock/boulders";
            public string sourceInterpolationR = "Source depth flag retained unchanged: 0=not interpolated; 1=interpolated; 127=missing/other";
            public PublicTerrainDataset.Metadata source;
            public string terrainMetricsRGBA = "R=water depth metres (0 above water); G=slope degrees; B=3x3 local height range metres; A=surface elevation metres";
            public string coverageRule = "Below deposited mud: rock exposure=exp(-cover/0.04m); remaining weights use the upper finite 0.01m composition. Newly deposited mud coats that result with opacity 1-exp(-coating/0.001m); deposited sand covers the mud with opacity 1-exp(-sandCover/0.003m). Marine supply, cohesion and roughness share this exposed composition; finite mud coating shields the underlying mixture and is erodible. These depths and fine changes are modelling assumptions, not observations.";
            public string materialLayerRGBA = "signed change in R=rock, G=sand, B=gravel, A=mud coverage; layer files use suffix -layer-{name}.exr; baseline is rock=1 before base-shape or imported-substrate";
            public string[] materialLayers;
            public float sedimentCoatingDepthMetres = ProceduralSubstrateData.SedimentCoatingDepthMetres;
            public float depositedSandCoatingDepthMetres = ProceduralSedimentLayers.SandCoatingDepth;
            public float currentPrimaryPeriodSeconds = MarineErosionSettings.CurrentPrimaryPeriodSeconds;
            public float currentSecondaryPeriodSeconds = MarineErosionSettings.CurrentSecondaryPeriodSeconds;
            public string currentVariationRule = "Main bearing plus variationDegrees*(0.75*sin(2*pi*t/30s)+0.25*sin(2*pi*t/11s)), evaluated at each simulation step midpoint. Bounded either side, fixed speed, deterministic simulated time, zero preserves fixed direction. Not a measured tidal record.";
            public float depositedMudCoatingDepthMetres = ProceduralSedimentLayers.MudCoatingDepth;
            public float marineActiveLayerDepthMetres = LayeredSedimentSettings.MarineActiveLayerDepth;
            public float marineShelterDistanceMetres = LayeredSedimentSettings.MarineShelterDistance;
            public float marineShelterReliefMetres = LayeredSedimentSettings.MarineShelterRelief;
            public float marineMaximumSpeedFactor = LayeredSedimentSettings.MarineMaximumSpeedFactor;
            public string currentRule = "request.currentSpeed/currentDirectionDegrees drive marine sediment and the visible water current. With request.realWorldCurrentEnabled and realWorldCurrent.status 1 they are the near-seabed real-world current: the Copernicus Marine 1993-2016 yearly mean flow at the model level nearest the seabed, plus hourly tidal flow over a 13 h spring and a 13 h neap window; speed=mean of the two windows' strongest |mean+tide|, bearing=direction of the spring peak. The visible water current uses the same rule at the camera start depth; strength=speed/0.75 m/s clamped 0-2. Model cells are ~9 km, so this is a regional value. realWorldCurrent.status: 0=no lookup; 1=available; 2=no model water or tide near the point; 3=service unavailable. Statuses 2-3 keep the user's values.";
            public RealWorldCurrent realWorldCurrent;
            public string marineCurrentRule = "Smoothly varying prescribed current modified by terrain over a 24m upstream fetch: speed factor=1+min(1,max(0,rise)/2m) on upstream faces, exp(rise/2m) behind rises. Current still fades at boundaries and excludes dry cells. This authoring shelter approximation does not solve flow, tides or waves.";
            public Vector3 marineReposeSlopesSandGravelMud = LayeredSedimentSettings.MarineReposeSlopes;
            public string marineSorting = "Persistent finite active surface mixture. Selective removal retains immobile fractions at the surface; erosion recruits upper substrate and deposition buries excess mixture. Surface coverage and marine supply sample the same active depth. Thick cover protects buried layers. Active depth and repose slopes are assumptions, not measured geology.";
            public string boundaries = "Runoff has open runoff/sediment outlets with tracked solid-volume loss. Marine boundaries are closed and current fades over outer 32m. No post-simulation height blending.";
            public string simulation;
            public double initialSolidVolumeCubicMetres;
            public double finalSolidVolumeCubicMetres;
            public long limitedTransferCellSteps;
            public ProceduralLocationRequest request;
        }
    }
}
