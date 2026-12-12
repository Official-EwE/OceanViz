using Unity.Mathematics;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Composes an independent synthetic/imported base and optional material-aware formation in world metres.
    /// Formation samples the base profile's material mix through a smooth border warp so rock, sand,
    /// coarse sediment and mud take distinct geological shapes that interlock organically. The connected
    /// hydraulic and marine layers are applied afterward to the complete heightfield, before the terrain
    /// is split into tiles. Shape and formation write explicit continuous material contributions.
    /// </summary>
    internal sealed class ProceduralTerrainHeightLayers
    {
        private readonly ProceduralTerrainProfile shape;
        private readonly AdvancedErosionTerrainDetail formation;
        private readonly bool formationEnabled;
        private readonly float formationMaterialStrength;
        public ProceduralTerrainProfile BaseProfile => shape;

        public ProceduralTerrainHeightLayers(ProceduralLocationRequest request, ProceduralTerrainProfile shape)
        {
            Debug.Assert(request != null, "Terrain layers require a request.");
            Debug.Assert(shape != null, "Terrain layers require a base shape.");
            this.shape = shape;
            formationEnabled = request.formationEnabled;
            formationMaterialStrength = request.formationMaterialStrength;
            if (formationEnabled)
            {
                Color centerMaterials = shape.GetFormationMaterialWeights(0.0f, 0.0f);
                formation = new AdvancedErosionTerrainDetail(request, centerMaterials);
            }
        }

        public bool FormationEnabled => formationEnabled;

        /// <summary>Formation assembly progress for process recordings; see AdvancedErosionTerrainDetail.AssemblyProgress.</summary>
        public float FormationAssemblyProgress
        {
            get
            {
                Debug.Assert(formationEnabled, "Only an enabled formation has an assembly progress.");
                return formation.AssemblyProgress;
            }
            set
            {
                Debug.Assert(formationEnabled, "Only an enabled formation has an assembly progress.");
                formation.AssemblyProgress = value;
            }
        }

        public float Sample(float worldX, float worldZ)
        {
            Sample(worldX, worldZ, out float height, out _);
            return height;
        }

        public void Sample(float worldX, float worldZ, out float height, out float ridge)
        {
            height = shape.GetBaseHeight(worldX, worldZ);
            ridge = 0.0f;
            if (!formationEnabled) return;
            float step = formation.SlopeStepMetres;
            float2 baseGradient = new float2(
                shape.GetBaseHeight(worldX + step, worldZ) - shape.GetBaseHeight(worldX - step, worldZ),
                shape.GetBaseHeight(worldX, worldZ + step) - shape.GetBaseHeight(worldX, worldZ - step)) / (2.0f * step);
            float2 warped = formation.WarpMaterialCoordinates(worldX, worldZ);
            Color materials = shape.GetFormationMaterialWeights(warped.x, warped.y);
            formation.Sample(worldX, worldZ, baseGradient, materials, out float detail, out ridge);
            float influence = shape.GetNoiseWeight(worldX, worldZ);
            height += detail * influence;
            ridge *= influence;
        }

        public void WriteMaterials(ProceduralSubstrateData data, float[,] broadHeights, float[,] ridges,
            int x, int z, ProceduralMaterialLayer shapeWriter, ProceduralMaterialLayer formationWriter)
        {
            float worldX = data.MinimumWorldCoordinate + x * data.CellSizeMetres;
            float worldZ = data.MinimumWorldCoordinate + z * data.CellSizeMetres;
            Color unwarpedBase = shape.GetMaterialWeights(worldX, worldZ);
            shapeWriter.Paint(x, z, unwarpedBase, TerrainMaterialBlend.Replace);
            Debug.Assert((formationWriter != null) == formationEnabled, "Only an enabled formation has a material layer.");
            if (!formationEnabled) return;
            float2 warped = formation.WarpMaterialCoordinates(worldX, worldZ);
            Color warpedBase = shape.GetFormationMaterialWeights(warped.x, warped.y);
            Color target = ProceduralTerrainMaterialFeatures.FormationCoverage(unwarpedBase, warpedBase,
                broadHeights, x, z, data.CellSizeMetres, ridges[z, x],
                formation.GullyWidthMetres, formation.GullyReliefMetres, out float opacity);
            formationWriter.Paint(x, z, target, TerrainMaterialBlend.Blend,
                shape.GetNoiseWeight(worldX, worldZ) * formationMaterialStrength * opacity);
        }
    }
}
