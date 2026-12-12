using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// Produces a large winding submarine canyon that spans the whole generated area, roughly north-south.
    /// The playable tile sits on the canyon floor at the selected depth; a lumpy plateau rises on both
    /// sides, roughly 150-250 m apart rim to rim. The canyon meanders, varies in width, and slowly deepens
    /// southward. Steep walls ease into a smooth sediment floor and a rounded rim, and formation detail is
    /// softened on the floor so it reads as infilled. Relief scales with depth and the rim stays under water.
    /// </summary>
    public sealed class CanyonTerrainProfile : ProceduralTerrainProfile
    {
        private const float MeanderWavelength = 380.0f;
        private const float MeanderMetres = 60.0f;
        private const float WiggleWavelength = 90.0f;
        private const float WiggleMetres = 10.0f;
        private const float WidthVariationWavelength = 250.0f;
        private const float WidthVariation = 0.3f;
        private const float FloorHalfWidth = 30.0f;
        private const float WallWidth = 70.0f;
        private const float FloorDescentPerMetre = 0.02f;
        private const float MinimumRimDepth = 3.0f;
        private const float MoundWavelength = 60.0f;
        private const float SwellWavelength = 200.0f;
        private const float FloorNoiseWeight = 0.35f;
        private const float FloorSand = 0.95f;
        private const float PlateauSand = 0.4f;

        private readonly float relief;
        private readonly float undulation;
        private readonly ProceduralBaseNoise meander;
        private readonly ProceduralBaseNoise widthVariation;
        private readonly ProceduralBaseNoise mounds;
        private readonly ProceduralBaseNoise swells;
        private readonly float centrelineOffset;
        private readonly float floorCentreOffset;

        public CanyonTerrainProfile(float depth, float detailAmplitude, int seed) : base(depth, detailAmplitude)
        {
            relief = Mathf.Min(Mathf.Clamp(depth * 0.6f, 10.0f, 60.0f), Mathf.Max(0.0f, depth - MinimumRimDepth));
            undulation = Mathf.Clamp(depth * 0.04f, 0.8f, 3.0f);
            meander = new ProceduralBaseNoise(seed, 31);
            widthVariation = new ProceduralBaseNoise(seed, 32);
            mounds = new ProceduralBaseNoise(seed, 33);
            swells = new ProceduralBaseNoise(seed, 34);
            // The centreline passes through the playable tile's centre, which sits on the floor at the selected depth.
            centrelineOffset = RawCentrelineX(0.0f);
            floorCentreOffset = FloorUndulation(0.0f, 0.0f);
        }

        private float FloorDescentRange => ProceduralLocationGenerator.VisualTerrainSize * 0.5f * FloorDescentPerMetre;
        public override float TerrainBaseY => -Depth - FloorDescentRange - undulation * 2.0f - DetailAmplitude;
        public override float VerticalSize => relief + FloorDescentRange * 2.0f + undulation * 4.0f + DetailAmplitude * 2.0f;

        public override Vector3 CameraStartPosition
        {
            get
            {
                Vector3 position = base.CameraStartPosition;
                position.x = CentrelineX(position.z);
                return position;
            }
        }

        public override float GetBaseHeight(float worldX, float worldZ)
        {
            float rim = Rim(worldX, worldZ);
            float plateau = -Depth + relief + undulation * (swells.Sample(worldX, worldZ, SwellWavelength) * 0.6f +
                                                             mounds.Sample(worldX, worldZ, MoundWavelength) * 0.8f);
            float floor = -Depth + worldZ * FloorDescentPerMetre + FloorUndulation(worldX, worldZ) - floorCentreOffset;
            return Mathf.Lerp(floor, plateau, rim);
        }

        public override float GetNoiseWeight(float worldX, float worldZ)
        {
            return Mathf.Lerp(FloorNoiseWeight, 1.0f, Rim(worldX, worldZ));
        }

        public override Color GetMaterialWeights(float worldX, float worldZ)
        {
            Color slopeMaterials = base.GetMaterialWeights(worldX, worldZ);
            float rim = Rim(worldX, worldZ);
            // Lows fill with sediment and highs stay rocky; steep walls keep the base slope classification.
            float settingSand = Mathf.Lerp(FloorSand, PlateauSand, rim);
            float wall = 1.0f - Mathf.Abs(rim * 2.0f - 1.0f);
            return ProceduralMaterialMap.RockAndSand(Mathf.Lerp(settingSand, slopeMaterials.g, wall));
        }

        private float FloorUndulation(float worldX, float worldZ)
        {
            return undulation * 0.25f * swells.Sample(worldX, worldZ, SwellWavelength);
        }

        /// <summary>0 on the canyon floor, 1 on the plateau, with a steep but smooth wall between.</summary>
        private float Rim(float worldX, float worldZ)
        {
            float distance = Mathf.Abs(worldX - CentrelineX(worldZ));
            float widthScale = 1.0f + widthVariation.Sample(worldZ, WidthVariationWavelength) * WidthVariation;
            float wallProgress = Mathf.Clamp01((distance - FloorHalfWidth * widthScale) / (WallWidth * widthScale));
            // Smootherstep keeps the wall steep in the middle and rounds both the toe and the rim.
            return wallProgress * wallProgress * wallProgress * (wallProgress * (wallProgress * 6.0f - 15.0f) + 10.0f);
        }

        private float CentrelineX(float worldZ)
        {
            return RawCentrelineX(worldZ) - centrelineOffset;
        }

        private float RawCentrelineX(float worldZ)
        {
            return meander.Sample(worldZ, MeanderWavelength) * MeanderMetres +
                   meander.Sample(worldZ + 500.0f, WiggleWavelength) * WiggleMetres;
        }
    }
}
