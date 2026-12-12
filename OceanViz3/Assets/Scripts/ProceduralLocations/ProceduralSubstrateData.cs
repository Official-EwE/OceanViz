using System;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Authoritative generated substrate grid in world metres, indexed [z,x]. Rock foundation
    /// plus finite sand, gravel and mud strata defines elevation. All terrain stages compose continuous
    /// surface weights through Materials; textures and habitat queries share those weights.
    /// </summary>
    public sealed class ProceduralSubstrateData
    {
        public const int RockMaterialId = 1;
        public const int SandMaterialId = 2;
        public const float SedimentCoatingDepthMetres = ProceduralSedimentLayers.VisibleCoatingDepth;
        public int Resolution { get; }
        public float DomainSizeMetres { get; }
        public float CellSizeMetres => DomainSizeMetres / (Resolution - 1);
        public float MinimumWorldCoordinate => -DomainSizeMetres * 0.5f;
        public float[,] BedrockElevation { get; }
        public ProceduralSedimentLayers Sediments { get; }
        public Vector3 InitialMaterialSolidVolumes { get; set; }
        public Vector3 FinalMaterialSolidVolumes { get; set; }
        public double WeatheredRockSolidVolume { get; set; }
        public double PassWeatheredRockSolidVolume { get; set; }
        public Vector3 ExportedSedimentSolidVolumes { get; set; }
        public Vector3 PassExportedSedimentSolidVolumes { get; set; }
        public ProceduralMaterialMap Materials { get; }
        public string SimulationDescription { get; set; } = "Terrain-feature surface classification; marine processing disabled.";
        public double InitialSolidVolume { get; set; }
        public double FinalSolidVolume { get; set; }
        public long LimitedTransferCellSteps { get; set; }
        public ProceduralLocationRequest GenerationRequest { get; set; }
        public PublicTerrainDataset.Metadata SourceMetadata { get; set; }
        /// <summary>The one rock family this location's exposed rock is drawn as. It changes the look only.</summary>
        public SeabedRockType RockType { get; set; }
        /// <summary>The geology lookup behind an automatic rock type; null for synthetic seabeds and manual choices.</summary>
        public SeabedGeology Geology { get; set; }
        /// <summary>The real-world current lookup behind the location's current; null when the current was set by hand.</summary>
        public RealWorldCurrent RealWorldCurrent { get; set; }
        /// <summary>Exported bedrock type ID: 1 = generic rock, then one per SeabedRockType.</summary>
        public int BedrockTypeId => RockMaterialId + (int)RockType;
        public byte[,] SourceSubstrateClasses { get; set; }
        public byte[,] SourceInterpolationFlags { get; set; }

        public ProceduralSubstrateData(int resolution, float domainSizeMetres)
        {
            Debug.Assert(resolution >= 3 && domainSizeMetres > 0.0f, "Substrate requires a positive connected grid.");
            Resolution = resolution;
            DomainSizeMetres = domainSizeMetres;
            BedrockElevation = new float[resolution, resolution];
            Sediments = new ProceduralSedimentLayers(resolution);
            Materials = new ProceduralMaterialMap(resolution);
        }

        public float HeightAt(int x, int z) => BedrockElevation[z, x] + Sediments.ThicknessAt(x, z);

        /// <summary>Independent managed snapshot, including signed material contributions; never shares mutable simulation arrays.</summary>
        public ProceduralSubstrateData Copy()
        {
            ProceduralSubstrateData copy = new ProceduralSubstrateData(Resolution, DomainSizeMetres);
            Array.Copy(BedrockElevation, copy.BedrockElevation, BedrockElevation.Length);
            Sediments.CopyTo(copy.Sediments);
            copy.InitialMaterialSolidVolumes = InitialMaterialSolidVolumes;
            copy.FinalMaterialSolidVolumes = FinalMaterialSolidVolumes;
            copy.WeatheredRockSolidVolume = WeatheredRockSolidVolume;
            copy.PassWeatheredRockSolidVolume = PassWeatheredRockSolidVolume;
            copy.ExportedSedimentSolidVolumes = ExportedSedimentSolidVolumes;
            copy.PassExportedSedimentSolidVolumes = PassExportedSedimentSolidVolumes;
            Materials.CopyTo(copy.Materials);
            copy.SourceMetadata = SourceMetadata;
            copy.RockType = RockType;
            copy.Geology = Geology;
            copy.RealWorldCurrent = RealWorldCurrent;
            if (SourceSubstrateClasses != null) copy.SourceSubstrateClasses = (byte[,])SourceSubstrateClasses.Clone();
            if (SourceInterpolationFlags != null) copy.SourceInterpolationFlags = (byte[,])SourceInterpolationFlags.Clone();
            if (GenerationRequest != null) copy.GenerationRequest = JsonUtility.FromJson<ProceduralLocationRequest>(JsonUtility.ToJson(GenerationRequest));
            copy.SimulationDescription = SimulationDescription;
            copy.InitialSolidVolume = InitialSolidVolume;
            copy.FinalSolidVolume = FinalSolidVolume;
            copy.LimitedTransferCellSteps = LimitedTransferCellSteps;
            return copy;
        }

        public void InitializeCell(int x, int z, float surfaceHeight, float sandThickness)
        {
            Debug.Assert(IsFinite(surfaceHeight) && IsFinite(sandThickness) && sandThickness >= 0.0f,
                "Substrate initialization must contain finite elevations and nonnegative thickness.");
            if (!IsFinite(surfaceHeight)) throw new ArgumentOutOfRangeException(nameof(surfaceHeight));
            if (!IsFinite(sandThickness) || sandThickness < 0.0f) throw new ArgumentOutOfRangeException(nameof(sandThickness));
            for (int layer = 0; layer < ProceduralSedimentLayers.Count; layer++) Sediments.Set(layer, x, z, new Color(0, 0, 0, 0));
            Sediments.Set(1, x, z, new Color(0, sandThickness, 0, 0));
            BedrockElevation[z, x] = surfaceHeight - sandThickness;
            Materials.InitializeCoverage(x, z, Sediments.SurfaceCoverage(x, z));
        }

        /// <summary>Establishes explicit assumed finite deposits below the surveyed/formed surface.</summary>
        public void InitializeDeposits(int x, int z, ProceduralLocationRequest request, ProceduralMaterialLayer writer)
        {
            float surface = HeightAt(x, z);
            Sediments.Initialize(x, z, Materials.CoverageAt(x, z), request);
            BedrockElevation[z, x] = surface - Sediments.ThicknessAt(x, z);
            RefreshCoverage(x, z, writer);
        }

        public void RefreshCoverage(int x, int z, ProceduralMaterialLayer writer)
        {
            Debug.Assert(writer != null && writer.Owner == Materials, "Physical coverage requires this substrate's layer writer.");
            writer.Paint(x, z, Sediments.SurfaceCoverage(x, z), TerrainMaterialBlend.Replace);
        }

        public bool Contains(float worldX, float worldZ)
        {
            float half = DomainSizeMetres * 0.5f;
            return worldX >= -half && worldX <= half && worldZ >= -half && worldZ <= half;
        }

        public float SampleSedimentThickness(float worldX, float worldZ)
        {
            Coordinates(worldX, worldZ, out int x, out int z, out float fx, out float fz);
            return Mathf.Lerp(Mathf.Lerp(Sediments.ThicknessAt(x, z), Sediments.ThicknessAt(x + 1, z), fx),
                Mathf.Lerp(Sediments.ThicknessAt(x, z + 1), Sediments.ThicknessAt(x + 1, z + 1), fx), fz);
        }
        public float SampleBedrockElevation(float worldX, float worldZ) => Sample(BedrockElevation, worldX, worldZ);
        public float SampleHeight(float worldX, float worldZ) =>
            SampleBedrockElevation(worldX, worldZ) + SampleSedimentThickness(worldX, worldZ);

        public Color SampleCoverage(float worldX, float worldZ)
        {
            Coordinates(worldX, worldZ, out int x, out int z, out float fx, out float fz);
            return Color.Lerp(Color.Lerp(Materials.CoverageAt(x, z), Materials.CoverageAt(x + 1, z), fx),
                Color.Lerp(Materials.CoverageAt(x, z + 1), Materials.CoverageAt(x + 1, z + 1), fx), fz);
        }

        public Color SampleTerrainMetrics(float worldX, float worldZ)
        {
            Coordinates(worldX, worldZ, out int x, out int z, out float fx, out float fz);
            return Color.Lerp(Color.Lerp(TerrainMetricsAt(x, z), TerrainMetricsAt(x + 1, z), fx),
                Color.Lerp(TerrainMetricsAt(x, z + 1), TerrainMetricsAt(x + 1, z + 1), fx), fz);
        }

        public Color TerrainMetricsAt(int x, int z)
        {
            int left = Mathf.Max(0, x - 1);
            int right = Mathf.Min(Resolution - 1, x + 1);
            int bottom = Mathf.Max(0, z - 1);
            int top = Mathf.Min(Resolution - 1, z + 1);
            float dx = (HeightAt(right, z) - HeightAt(left, z)) / ((right - left) * CellSizeMetres);
            float dz = (HeightAt(x, top) - HeightAt(x, bottom)) / ((top - bottom) * CellSizeMetres);
            float minimum = float.PositiveInfinity;
            float maximum = float.NegativeInfinity;
            for (int row = bottom; row <= top; row++)
                for (int column = left; column <= right; column++)
                {
                    float h = HeightAt(column, row);
                    minimum = Mathf.Min(minimum, h);
                    maximum = Mathf.Max(maximum, h);
                }
            float elevation = HeightAt(x, z);
            return new Color(Mathf.Max(0.0f, -elevation),
                Mathf.Atan(Mathf.Sqrt(dx * dx + dz * dz)) * Mathf.Rad2Deg, maximum - minimum, elevation);
        }

        public static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private float Sample(float[,] values, float worldX, float worldZ)
        {
            Coordinates(worldX, worldZ, out int x, out int z, out float fx, out float fz);
            return Mathf.Lerp(Mathf.Lerp(values[z, x], values[z, x + 1], fx),
                Mathf.Lerp(values[z + 1, x], values[z + 1, x + 1], fx), fz);
        }

        private void Coordinates(float worldX, float worldZ, out int x, out int z, out float fx, out float fz)
        {
            Debug.Assert(Contains(worldX, worldZ), "Substrate queries must lie inside the generated domain.");
            if (!Contains(worldX, worldZ)) throw new ArgumentOutOfRangeException("worldX/worldZ", "Outside substrate domain.");
            float sx = (worldX - MinimumWorldCoordinate) / CellSizeMetres;
            float sz = (worldZ - MinimumWorldCoordinate) / CellSizeMetres;
            x = Mathf.Clamp(Mathf.FloorToInt(sx), 0, Resolution - 2);
            z = Mathf.Clamp(Mathf.FloorToInt(sz), 0, Resolution - 2);
            fx = sx - x;
            fz = sz - z;
        }
    }
}
