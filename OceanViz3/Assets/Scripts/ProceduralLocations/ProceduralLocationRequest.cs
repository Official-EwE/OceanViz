using System;

namespace OceanViz3
{
    public enum HydraulicErosionQuality
    {
        Fast,
        Balanced,
        High
    }

    public enum ProceduralTerrainShape
    {
        Shore,
        Slope,
        Flat,
        Canyon
    }

    public enum ProceduralTerrainSource
    {
        Synthetic,
        PublicData
    }

    /// <summary>
    /// User-selected inputs for one temporary procedural location generation. Every synthetic shape uses
    /// the selected depth: Shore's offshore plain, and the playable tile centre otherwise (Canyon: its floor).
    /// Slope rises in the compass direction by the selected number of metres per 100 horizontal metres
    /// through the playable tile's centre, then eases into a shelf and a plain.
    /// Public-data mode resolves WGS84 latitude/longitude from saved data or an on-demand download,
    /// using georeferenced LAT elevations and mapped coarse substrate.
    /// Exposed rock is drawn as one rock family per location: chosen by the user, or automatically from the
    /// mapped seabed geology at the public-data coordinates. It selects both the rock texture and how rocky
    /// Procedural Formation shapes outcrops.
    /// Formation is independently optional and material-aware: rock, sand, coarse sediment and mud take
    /// distinct geological shapes across organically warped borders, with controllable feature width, detail
    /// variance, relief and material influence. Sand and coarse bedforms align with the Water Current.
    /// Optional runoff erosion shapes terrain before a separate prescribed-current marine
    /// pass redistributes finite sand/gravel/mud strata. Runoff can weather exposed rock into sediment.
    /// Both passes emit shared material maps.
    /// Sediment depths are explicit assumptions; marine settings specify current variation, sand grain size and physical exposure.
    /// The location's current (speed and direction) comes from the real-world current at the public-data coordinates when
    /// available, otherwise from the user; it drives both marine sediment and the visible water current.
    /// Loose rock density
    /// controls deterministic placement of the Mediterranean seabed boulder through the first ring.
    /// </summary>
    [Serializable]
    public sealed class ProceduralLocationRequest
    {
        public const float DefaultTurbidityStrength = 0.25f;
        public const float DefaultDepth = 102.5f;
        public const float MinimumDepth = 5.0f;
        public const float MaximumDepth = 200.0f;
        public const float DefaultTerrainErosionStrength = 0.315f;
        public const float MaximumTerrainErosionStrength = 0.5f;
        public const float DefaultTerrainGullyStrength = 0.39f;
        public const float DefaultTerrainRelief = 3.0f;
        public const float DefaultFormationFeatureSizeMetres = 100.0f;
        public const float DefaultFormationVariance = 0.52f;
        public const float DefaultFormationMaterialStrength = 0.76f;
        public const float MinimumTerrainRelief = 0.0f;
        public const float MaximumTerrainRelief = 1200.0f;
        public const float DefaultHydraulicErosionStrength = 0.5f;
        public const float DefaultLooseRockDensity = 0.25f;
        public const float DefaultSlopeSteepness = 5.0f;
        public const float MaximumSlopeSteepness = 50.0f;
        public const int StageOneSeed = 1;
        public const float DefaultCurrentSpeed = 0.75f;
        public const float MaximumCurrentSpeed = 2.0f;

        public string turbidityPaletteIdentifier;
        public float turbidityStrength = DefaultTurbidityStrength;
        public ProceduralTerrainShape terrainShape = ProceduralTerrainShape.Slope;
        public float depth = DefaultDepth;
        public float slopeSteepness = DefaultSlopeSteepness;
        public int slopeRiseDirectionDegrees;
        public float terrainErosionStrength = DefaultTerrainErosionStrength;
        public float terrainGullyStrength = DefaultTerrainGullyStrength;
        public float terrainRelief = DefaultTerrainRelief;
        public ProceduralTerrainSource terrainSource;
        public string sourceDatasetIdentifier = PublicTerrainPlaces.DefaultIdentifier;
        public double sourceLatitude = PublicTerrainPlaces.DefaultLatitude;
        public double sourceLongitude = PublicTerrainPlaces.DefaultLongitude;
        /// <summary>When set, generation replaces rockType: the mapped seabed rock at the public-data coordinates,
        /// or Generic for a synthetic seabed, which has no real location.</summary>
        public bool rockTypeAutomatic = true;
        public SeabedRockType rockType = SeabedRockType.Generic;
        public bool formationEnabled = true;
        public float formationFeatureSizeMetres = DefaultFormationFeatureSizeMetres;
        public float formationVariance = DefaultFormationVariance;
        public float formationMaterialStrength = DefaultFormationMaterialStrength;
        public float hydraulicErosionStrength = DefaultHydraulicErosionStrength;
        public HydraulicErosionQuality hydraulicErosionQuality = HydraulicErosionQuality.Balanced;
        public float looseRockDensity = DefaultLooseRockDensity;
        public int seed = StageOneSeed;
        /// <summary>Public data only: generation replaces currentSpeed and currentDirectionDegrees with the real-world
        /// near-seabed current (Copernicus Marine) when it is available, and keeps the values below otherwise.</summary>
        public bool realWorldCurrentEnabled;
        /// <summary>The location's main current: typical peak speed in m/s and the compass bearing it flows towards.
        /// Marine Sediment moves material with it, and the visible water current (fish drift, plant sway) follows it.</summary>
        public float currentSpeed = DefaultCurrentSpeed;
        public int currentDirectionDegrees = 90;
        public bool marineErosionEnabled = true;
        public float marineCurrentVariationDegrees = 5.0f;
        public float sedimentSandGrainSizeMillimetres = 0.3f;
        public float sedimentSandDepth = 0.6f;
        public float sedimentCoarseDepth = 0.25f;
        public float sedimentMudDepth = 0.35f;
        public float marineDurationSeconds = 10.0f;

        public bool TryValidate(out string error)
        {
            if (!ProceduralSubstrateData.IsFinite(turbidityStrength) || !ProceduralSubstrateData.IsFinite(depth) ||
                !ProceduralSubstrateData.IsFinite(formationVariance) || !ProceduralSubstrateData.IsFinite(formationFeatureSizeMetres) || !ProceduralSubstrateData.IsFinite(formationMaterialStrength) ||
                !ProceduralSubstrateData.IsFinite(slopeSteepness) || !ProceduralSubstrateData.IsFinite(terrainErosionStrength) ||
                !ProceduralSubstrateData.IsFinite(terrainGullyStrength) || !ProceduralSubstrateData.IsFinite(terrainRelief) ||
                !ProceduralSubstrateData.IsFinite(hydraulicErosionStrength) || !ProceduralSubstrateData.IsFinite(looseRockDensity) ||
                !ProceduralSubstrateData.IsFinite(marineCurrentVariationDegrees) || !ProceduralSubstrateData.IsFinite(currentSpeed) || !ProceduralSubstrateData.IsFinite(sedimentSandGrainSizeMillimetres) ||
                !ProceduralSubstrateData.IsFinite(sedimentCoarseDepth) || !ProceduralSubstrateData.IsFinite(sedimentMudDepth) || !ProceduralSubstrateData.IsFinite(sedimentSandDepth) || !ProceduralSubstrateData.IsFinite(marineDurationSeconds))
            {
                error = "Generation settings must contain finite numbers.";
                return false;
            }
            if (terrainSource == ProceduralTerrainSource.PublicData && !PublicTerrainCoordinates.IsValid(sourceLatitude, sourceLongitude))
            {
                error = "Latitude must be between -90 and 90, and longitude between -180 and 180 degrees.";
                return false;
            }
            if (realWorldCurrentEnabled && terrainSource != ProceduralTerrainSource.PublicData)
            {
                error = "The real-world current needs public seabed data, which has real coordinates.";
                return false;
            }
            if (currentSpeed < 0.0f || currentSpeed > MaximumCurrentSpeed ||
                currentDirectionDegrees < 0 || currentDirectionDegrees > 359 ||
                marineCurrentVariationDegrees < 0 || marineCurrentVariationDegrees > 90 ||
                sedimentSandGrainSizeMillimetres < 0.1f || sedimentSandGrainSizeMillimetres > 1.0f ||
                sedimentSandDepth < 0.0f || sedimentSandDepth > 2.0f || sedimentCoarseDepth < 0 || sedimentCoarseDepth > 2 || sedimentMudDepth < 0 || sedimentMudDepth > 2 ||
                marineDurationSeconds < 0.0f || marineDurationSeconds > 600.0f)
            {
                error = "Marine settings require current 0-2 m/s, direction 0-359 degrees, variation 0-90 degrees either side, sand 0.1-1 mm, each sediment depth 0-2 m, and duration 0-600 s.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(turbidityPaletteIdentifier))
            {
                error = "Choose a turbidity palette.";
                return false;
            }

            if (turbidityStrength < -1.0f || turbidityStrength > 1.0f)
            {
                error = "Turbidity strength must be between -1 and 1.";
                return false;
            }

            if (!Enum.IsDefined(typeof(ProceduralTerrainShape), terrainShape))
            {
                error = "Choose a valid terrain shape.";
                return false;
            }

            if (!Enum.IsDefined(typeof(ProceduralTerrainSource), terrainSource) ||
                formationFeatureSizeMetres < 10.0f || formationFeatureSizeMetres > 3200.0f ||
                formationVariance < 0.0f || formationVariance > 1.0f ||
                formationMaterialStrength < 0.0f || formationMaterialStrength > 1.0f)
            {
                error = "Choose a terrain source, formation width 10-3200 m, variance 0-1, and material influence 0-1.";
                return false;
            }

            if (terrainSource == ProceduralTerrainSource.Synthetic && (depth < MinimumDepth || depth > MaximumDepth))
            {
                error = "Depth must be between 5 and 200 metres.";
                return false;
            }

            if (terrainShape == ProceduralTerrainShape.Slope &&
                (slopeSteepness < 0.0f || slopeSteepness > MaximumSlopeSteepness ||
                 slopeRiseDirectionDegrees < 0 || slopeRiseDirectionDegrees > 359))
            {
                error = "Slope must rise 0-50 metres per 100 metres in a direction from 0-359 degrees.";
                return false;
            }

            if (terrainErosionStrength < 0.0f || terrainErosionStrength > MaximumTerrainErosionStrength)
            {
                error = "Erosion strength must be between 0 and 0.5.";
                return false;
            }

            if (terrainGullyStrength < 0.0f || terrainGullyStrength > 1.0f)
            {
                error = "Gully strength must be between 0 and 1.";
                return false;
            }

            if (terrainRelief < MinimumTerrainRelief || terrainRelief > MaximumTerrainRelief)
            {
                error = "Terrain relief must be between 0 and 1200 metres.";
                return false;
            }

            if (hydraulicErosionStrength < 0.0f || hydraulicErosionStrength > 1.0f)
            {
                error = "Hydraulic erosion strength must be between 0 and 1.";
                return false;
            }

            if (!Enum.IsDefined(typeof(HydraulicErosionQuality), hydraulicErosionQuality))
            {
                error = "Choose a valid generation quality.";
                return false;
            }

            if (!Enum.IsDefined(typeof(SeabedRockType), rockType))
            {
                error = "Choose a valid rock type.";
                return false;
            }

            if (looseRockDensity < 0.0f || looseRockDensity > 1.0f)
            {
                error = "Loose rock density must be between 0 and 1.";
                return false;
            }

            error = string.Empty;
            return true;
        }
    }
}
