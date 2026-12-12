using System;
using LPMGames.Terrain.Erosion;
using Unity.Mathematics;
using UnityEngine;

#if !ADVANCED_TERRAIN_EROSION_DOUBLE_PRECISION
// The library's float hash collapses to identical cells a few dozen noise cells from the origin,
// which shows as repeated stamps in the gully stripes. Double precision keeps it random.
#error AdvancedTerrainErosion requires the ADVANCED_TERRAIN_EROSION_DOUBLE_PRECISION scripting define.
#endif

namespace OceanViz3
{
    /// <summary>
    /// Procedural Formation: deterministic, material-aware seabed detail layered over the base terrain
    /// and shared by every terrain tile. Each seabed material takes its own geological form and blends
    /// smoothly across organically warped material borders:
    /// - Rock: overlapping heightmap stamps of real seafloor rocky reef outcrops (USGS 2 m multibeam
    ///   sonar bathymetry) selected by the location's Rock Type and combined with smooth maximum, so
    ///   coherent mesas, jointed slabs, granite blocks and craggy reef massifs rise cleanly out of
    ///   smooth sediment channels instead of synthetic noise.
    /// - Sand: smooth, low-contrast sweeping banks with graceful transverse sand waves aligned across
    ///   the location's Water Current, plus soft downslope chutes only on steep slopes.
    /// - Coarse sediment (gravel): smooth, open current-elongated gravel shoals and gentle banks
    ///   (without closed dimples that would trap runoff puddles).
    /// - Mud: very smooth, softly draped plains with faint flow streaks on flat ground, and smooth
    ///   branching submarine gullies on steeper slopes.
    /// Terrain Relief scales vertical height; Erosion Strength scales secondary outcrop density,
    /// sand waves, bars and gullies; Gully Strength controls secondary outcrop variation, wave
    /// sinuosity and steep-slope gully branching; Detail Variance shifts regional scale and strength
    /// across areas roughly 320 m across.
    /// </summary>
    public sealed class AdvancedErosionTerrainDetail
    {
        public const float GullyWidthFactor = 0.225f;
        private const float MinimumGullyWidthMetres = 8.0f;
        private const float MinimumWaveWidthMetres = 12.0f;
        // Detail depth at Erosion Strength 1 relative to Terrain Relief.
        private const float GullyReliefPerStrength = 4.0f;
        private const int GullyOctaves = 3;
        private const float GullyGain = 0.5f;
        private const float GullyCellFrequency = 0.7f;
        private const float GullyPhaseOffset = 0.0f;
        private const float GullyNormalization = 0.5f;
        private const float BranchingSlope = 0.12f;
        private const float FlatDirectionSlope = 0.02f;
        private const float CoherentOrientation = 0.7f;
        // Detail Variance regions are a few per 640 m preview whatever the feature width.
        private const float VarianceScaleMetres = 320.0f;
        private const float OctaveTiltPerOctave = 1.0f;
        private const float VarianceStrengthRange = 0.50f;
        // Keeps the library's seed offset within its precise hash range.
        private const int MaximumLibrarySeed = 100000;
        private const float MaterialThreshold = 0.0005f;
        private const float StampBlendWidth = 0.16f;
        /// <summary>Assembly progress at which every rock stamp has risen; sediment detail fades in after it.</summary>
        public const float RockStampsCompleteProgress = 0.80f;
        // Assembly recordings: each stamp layer appears within its own window, broad to fine,
        // every stamp rising over a short share of the whole assembly at its own hashed moment.
        private static readonly float[] StampLayerAppearanceStart = { 0.0f, 0.25f, 0.50f };
        private const float StampLayerAppearanceWindow = RockStampsCompleteProgress - 0.50f;
        private const float StampRiseDuration = 0.12f;
        private const float SedimentDetailAppearanceStart = RockStampsCompleteProgress;

        private readonly int librarySeed;
        private readonly float variance;
        private readonly float featureWidth;
        private readonly float terrainRelief;
        private readonly float erosionStrength;
        private readonly float gullyRelief;
        private readonly float gullyWidth;
        private readonly float gullyBranching;
        private readonly RockFormationStampLibrary stampLibrary;
        private readonly int[] rockStampPool;
        private readonly RockStampStyle rockStyle;
        private readonly float regionalStrikeAngle;
        private readonly float2 flowDirection;
        private readonly float2 crossFlowDirection;
        private readonly float currentWaveFactor;
        private readonly float2 scaleMaskOffset;
        private readonly float2 strengthMaskOffset;
        private readonly float2 borderWarpOffset;
        private readonly float borderWarpScale;
        private readonly float2 sandWarpOffset;
        private readonly float2 coarseOffset;
        private readonly float flatDirectionScale;
        private readonly float2 flatDirectionOffset;
        private readonly double2 gullyOffset;
        private readonly double2 waveOffset;
        private readonly SamplingDomain primaryDomain;
        private readonly float centerHeight;
        private float assemblyProgress = 1.0f;

        /// <summary>
        /// How far the formation has been assembled, for process recordings only: 0 shows no rock stamps or
        /// sediment detail, 1 (the default, used by every generation) the finished formation. Stamps rise one by
        /// one, broad layer first, then sediment detail fades in. Set it only between sampling passes, never
        /// while rows are being sampled in parallel.
        /// </summary>
        public float AssemblyProgress
        {
            get => assemblyProgress;
            set
            {
                Debug.Assert(value >= 0.0f && value <= 1.0f, "Formation assembly progress must be 0-1.");
                assemblyProgress = value;
            }
        }

        /// <summary>Gully and fine-detail spacing in metres.</summary>
        public float GullyWidthMetres => gullyWidth;

        /// <summary>
        /// Distance either side of a point over which slope-driven features measure the base slope,
        /// so they follow landforms at their own scale rather than source-grid interpolation.
        /// </summary>
        public float SlopeStepMetres => gullyWidth * 0.5f;

        /// <summary>Maximum detail sculpting depth in metres, used to scale formation material contrast.</summary>
        public float GullyReliefMetres => gullyRelief;

        public AdvancedErosionTerrainDetail(ProceduralLocationRequest request)
            : this(request, new Color(1.0f, 0.0f, 0.0f, 0.0f))
        {
        }

        public AdvancedErosionTerrainDetail(ProceduralLocationRequest request, Color centerMaterials)
        {
            Debug.Assert(request != null, "Procedural formation requires a procedural location request.");
            Debug.Assert(math.abs(request.seed) <= MaximumLibrarySeed, "Formation seed exceeds the erosion library's precise hash range.");
            Debug.Assert(request.formationVariance >= 0.0f && request.formationVariance <= 1.0f, "Formation variance must be 0-1.");
            librarySeed = request.seed;
            variance = request.formationVariance;
            featureWidth = request.formationFeatureSizeMetres;
            terrainRelief = request.terrainRelief;
            erosionStrength = request.terrainErosionStrength;
            gullyRelief = request.terrainRelief * request.terrainErosionStrength * GullyReliefPerStrength;
            gullyWidth = Mathf.Max(MinimumGullyWidthMetres, featureWidth * GullyWidthFactor);
            gullyBranching = request.terrainGullyStrength;

            // Load the immutable stamp pack on the main thread so parallel row sampling is lock-free.
            stampLibrary = RockFormationStampLibrary.Load();
            rockStampPool = stampLibrary.PoolFor(request.rockType);
            rockStyle = RockStampStyle.For(request.rockType);

            // Compass bearing convention: 0 = north (+Z), 90 = east (+X).
            float currentRadians = request.currentDirectionDegrees * Mathf.Deg2Rad;
            flowDirection = new float2(Mathf.Sin(currentRadians), Mathf.Cos(currentRadians));
            crossFlowDirection = new float2(-flowDirection.y, flowDirection.x);
            float normalizedCurrent = Mathf.Clamp01(request.currentSpeed / ProceduralLocationRequest.DefaultCurrentSpeed);
            currentWaveFactor = Mathf.Lerp(0.32f, 1.0f, normalizedCurrent);

            uint hash = math.hash(new uint2((uint)request.seed, 0x68e31da4u));
            flatDirectionScale = 0.5f / featureWidth;
            flatDirectionOffset = new float2(hash & 0xffu, hash >> 8 & 0xffu) * 0.29f;
            gullyOffset = new double2(hash >> 16 & 0xffu, hash >> 24) / 255.0 * 8.0;
            waveOffset = new double2((hash >> 4) & 0xffu, (hash >> 20) & 0xffu) / 255.0 * 11.0 + 3.7;

            uint varianceHash = math.hash(new uint2((uint)request.seed, 0x3c6ef372u));
            scaleMaskOffset = new float2(varianceHash & 0xffu, varianceHash >> 8 & 0xffu) * 0.31f;
            strengthMaskOffset = new float2(varianceHash >> 16 & 0xffu, varianceHash >> 24) * 0.31f + 97.0f;

            uint borderHash = math.hash(new uint2((uint)request.seed, 0x9e3779b9u));
            borderWarpOffset = new float2(borderHash & 0xffu, borderHash >> 8 & 0xffu) * 0.37f + 13.4f;
            borderWarpScale = Mathf.Clamp(featureWidth, 45.0f, 220.0f);

            uint rockHash = math.hash(new uint2((uint)request.seed, 0x85ebca6bu));
            regionalStrikeAngle = (rockHash & 0xffffu) * (2.0f * math.PI / 65536.0f);

            uint sedimentHash = math.hash(new uint2((uint)request.seed, 0x27d4eb2fu));
            sandWarpOffset = new float2(sedimentHash & 0xffu, (sedimentHash >> 8) & 0xffu) * 0.21f + 29.5f;
            coarseOffset = new float2((sedimentHash >> 16) & 0xffu, (sedimentHash >> 24) & 0xffu) * 0.21f + 61.2f;

            primaryDomain = new SamplingDomain(featureWidth, request.seed, 0);

            Color normalizedCenter = NormalizeMaterials(centerMaterials);
            centerHeight = SampleUncentred(0.0f, 0.0f, float2.zero, normalizedCenter, out _);
        }

        /// <summary>
        /// Smooth, organic world-space displacement applied to material borders during formation so
        /// rock outcrops and sediment plains interlock naturally instead of following coarse source cells.
        /// </summary>
        public float2 WarpMaterialCoordinates(float worldX, float worldZ)
        {
            float2 broadCoord = new float2(worldX, worldZ) / (borderWarpScale * 1.15f) + borderWarpOffset;
            float2 fineCoord = new float2(worldX, worldZ) / (borderWarpScale * 0.38f) + borderWarpOffset + new float2(41.7f, -23.9f);
            float2 broad = new float2(noise.snoise(broadCoord), noise.snoise(broadCoord + new float2(31.4f, 67.2f))) * (borderWarpScale * 0.26f);
            float2 fine = new float2(noise.snoise(fineCoord), noise.snoise(fineCoord + new float2(-19.3f, 52.8f))) * (borderWarpScale * 0.08f);
            return new float2(worldX, worldZ) + broad + fine;
        }

        /// <summary>Height over flat rocky ground; used where no base slope or material map applies, and by validation.</summary>
        public float SampleHeight(float worldX, float worldZ)
        {
            Sample(worldX, worldZ, float2.zero, new Color(1.0f, 0.0f, 0.0f, 0.0f), out float height, out _);
            return height;
        }

        /// <summary>Samples formation over rocky ground with a base slope.</summary>
        public void Sample(float worldX, float worldZ, float2 baseGradient, out float height, out float ridge)
        {
            Sample(worldX, worldZ, baseGradient, new Color(1.0f, 0.0f, 0.0f, 0.0f), out height, out ridge);
        }

        /// <summary>
        /// Samples material-aware formation height (metres) and signed feature prominence (-1 crevice to 1 ridge).
        /// </summary>
        /// <param name="baseGradient">Base terrain slope (m/m) measured over <see cref="SlopeStepMetres"/>.</param>
        /// <param name="materials">Normalized RGBA surface weights: R=rock, G=sand, B=coarse, A=mud.</param>
        public void Sample(float worldX, float worldZ, float2 baseGradient, Color materials, out float height, out float ridge)
        {
            if (terrainRelief <= 0.0f)
            {
                height = 0.0f;
                ridge = 0.0f;
                return;
            }
            Color normalized = NormalizeMaterials(materials);
            height = SampleUncentred(worldX, worldZ, baseGradient, normalized, out ridge) - centerHeight;
        }

        private float SampleUncentred(float worldX, float worldZ, float2 baseGradient, Color materials, out float ridge)
        {
            if (terrainRelief <= 0.0f)
            {
                ridge = 0.0f;
                return 0.0f;
            }
            SampleVariance(worldX, worldZ, out float tilt, out float strength);

            // Sharpen rock emergence across rock/sediment borders so stamped rock reefs rise crisply
            // out of smooth sediment plains without fading into a wide mushy ramp.
            float rockWeight = math.smoothstep(0.08f, 0.88f, materials.r);
            float sedimentTotal = materials.g + materials.b + materials.a;
            float sandWeight = 0.0f;
            float coarseWeight = 0.0f;
            float mudWeight = 0.0f;
            if (sedimentTotal > 0.00001f)
            {
                float sedimentShare = (1.0f - rockWeight) / sedimentTotal;
                sandWeight = materials.g * sedimentShare;
                coarseWeight = materials.b * sedimentShare;
                mudWeight = materials.a * sedimentShare;
            }
            else
            {
                rockWeight = 1.0f;
            }

            float totalHeight = 0.0f;
            float totalRidge = 0.0f;
            float sedimentAppearance = SedimentDetailAppearance();
            sandWeight *= sedimentAppearance;
            coarseWeight *= sedimentAppearance;
            mudWeight *= sedimentAppearance;
            if (rockWeight > MaterialThreshold)
            {
                float rockHeight = SampleRock(worldX, worldZ, baseGradient, tilt, strength, out float rockRidge);
                totalHeight += rockHeight * rockWeight;
                totalRidge += rockRidge * rockWeight;
            }
            if (sandWeight > MaterialThreshold)
            {
                float sandHeight = SampleSand(worldX, worldZ, baseGradient, tilt, strength, out float sandRidge);
                totalHeight += sandHeight * sandWeight;
                totalRidge += sandRidge * sandWeight;
            }
            if (coarseWeight > MaterialThreshold)
            {
                float coarseHeight = SampleCoarse(worldX, worldZ, baseGradient, tilt, strength, out float coarseRidge);
                totalHeight += coarseHeight * coarseWeight;
                totalRidge += coarseRidge * coarseWeight;
            }
            if (mudWeight > MaterialThreshold)
            {
                float mudHeight = SampleMud(worldX, worldZ, baseGradient, tilt, strength, out float mudRidge);
                totalHeight += mudHeight * mudWeight;
                totalRidge += mudRidge * mudWeight;
            }

            ridge = Mathf.Clamp(totalRidge, -1.0f, 1.0f);
            return totalHeight;
        }

        /// <summary>
        /// Rock formation built from real 2-metre multibeam sonar seafloor outcrop heightmap stamps.
        /// Two overlapping world-space stamp layers (broad reef massifs + medium outcrops/knolls)
        /// merge via smooth maximum so rocky reefs rise cleanly above smooth inter-reef channels.
        /// Detail Variance shifts regional balance between the broad and medium stamp layers.
        /// </summary>
        private float SampleRock(float worldX, float worldZ, float2 baseGradient, float tilt, float strength, out float ridge)
        {
            float coarseWeight = math.clamp(math.exp2(-tilt * 0.65f), 0.45f, 1.75f);
            float mediumWeight = math.clamp(math.exp2(tilt * 0.65f), 0.45f, 1.85f);
            float fineWeight = math.clamp(math.exp2(tilt * 1.35f), 0.28f, 2.50f);

            // Primary layer: bold coherent reef massifs, mesas and jointed bedrock blocks.
            float primaryCell = Mathf.Max(42.0f, featureWidth * 1.15f);
            float primaryStamp = SampleStampLayer(worldX, worldZ, primaryCell, 1.95f, 0u, rockStyle.RotationSpreadRadians);

            // Secondary layer: medium rocky spurs, knolls and outcrops filling in detail.
            float secondaryCell = Mathf.Max(22.0f, featureWidth * 0.54f);
            float secondaryStamp = SampleStampLayer(worldX, worldZ, secondaryCell, 1.55f, 1u, rockStyle.RotationSpreadRadians * 1.35f);

            // Fine outcrop/ledge layer: crisp real-sonar ledges riding on top of broad reef massifs
            // so fine Detail Variance regions gain intricate rocky texture while coarse regions stay broad.
            float erosionNormalized = Mathf.Clamp01(erosionStrength / ProceduralLocationRequest.MaximumTerrainErosionStrength);
            float fineStamp = 0.0f;
            if (erosionNormalized > 0.001f)
            {
                float fineCell = Mathf.Clamp(featureWidth * 0.22f, 14.0f, 44.0f);
                fineStamp = SampleStampLayer(worldX, worldZ, fineCell, 1.38f, 2u, math.PI);
            }

            // Combine broad massifs and medium spurs with smooth maximum so overlapping reefs fuse cleanly.
            float primaryScaled = primaryStamp * coarseWeight;
            float secondaryMix = (0.48f + 0.30f * erosionNormalized + 0.14f * gullyBranching) * mediumWeight;
            float combined = SmoothMax(primaryScaled, secondaryStamp * secondaryMix, StampBlendWidth);

            // Broaden outcrop shoulders slightly so rocky zones read as dominant, sculptural reefs
            // separated by crisp sediment-filled channels rather than sparse pebbles in sand.
            if (combined > 0.0001f)
            {
                combined = math.pow(combined, 0.78f);
            }

            // Optional subtle terraced shelf accent for layered sedimentary rocks (Sandstone / Limestone).
            if (rockStyle.TerraceAccent > 0.001f && combined > 0.06f)
            {
                float steps = rockStyle.TerraceSteps;
                float u = combined * steps;
                float f = math.floor(u);
                float frac = u - f;
                float stepped = (f + math.smoothstep(0.35f, 0.85f, frac)) / steps;
                combined = math.lerp(combined, stepped, rockStyle.TerraceAccent);
            }

            // Layer fine rocky detail on top of the outcrops (and gently across inter-reef shoulders).
            if (erosionNormalized > 0.001f)
            {
                float fineAmplitude = (0.24f + 0.16f * gullyBranching) * erosionNormalized * fineWeight;
                float outcropPresence = math.lerp(0.50f, 1.0f, math.smoothstep(0.02f, 0.30f, combined));
                combined += fineStamp * fineAmplitude * outcropPresence;
            }

            // Real outcrops rise proudly from 0 (inter-reef floor) up to ~1.5-2.0x relief at crests.
            float verticalScale = (1.10f + 0.45f * erosionNormalized) * rockStyle.ReliefScale;
            float height = (combined * verticalScale - 0.10f) * terrainRelief * strength;

            // Ridge signal reflects the real outcrop vs inter-reef channel geometry:
            // raised outcrops and shoulders stay crisp bare rock; only deep flat channels collect sediment.
            float featureRidge = math.smoothstep(0.03f, 0.28f, combined) * 1.65f - 0.65f;

            // Soft mudstone and steep rock walls still pick up subtle downslope weathering grooves.
            if (gullyRelief > 0.0f && rockStyle.GullyShare > 0.001f)
            {
                float slopeMag = math.length(baseGradient);
                float steepShare = rockStyle.GullyShare * math.lerp(0.18f, 1.0f, math.smoothstep(0.06f, 0.26f, slopeMag));
                float rockGully = SampleSlopeGullies(worldX, worldZ, baseGradient, tilt, strength,
                    gullyBranching * 0.65f, out float gullyRidge);
                float gullyAppearance = SedimentDetailAppearance();
                height += rockGully * (0.36f * steepShare) * gullyAppearance;
                featureRidge += gullyRidge * (0.24f * steepShare) * gullyAppearance;
            }

            ridge = Mathf.Clamp(featureRidge, -1.0f, 1.0f);
            return height;
        }

        /// <summary>
        /// Evaluates one infinite world-space jittered grid of real bathymetry rock stamps around (worldX, worldZ).
        /// Checks the 3x3 cells surrounding the point and merges overlapping footprints with smooth maximum.
        /// </summary>
        private float SampleStampLayer(float worldX, float worldZ, float cellSize, float diameterInCells,
            uint layerId, float rotationSpread)
        {
            float gx = worldX / cellSize;
            float gz = worldZ / cellSize;
            int baseCellX = (int)math.floor(gx);
            int baseCellZ = (int)math.floor(gz);
            float baseRadius = 0.5f * diameterInCells * cellSize;
            int poolLength = rockStampPool.Length;
            float result = 0.0f;

            for (int dz = -1; dz <= 1; dz++)
            {
                int cz = baseCellZ + dz;
                for (int dx = -1; dx <= 1; dx++)
                {
                    int cx = baseCellX + dx;
                    uint h1 = math.hash(new uint4((uint)cx, (uint)cz, layerId, (uint)(librarySeed + 1013904223)));
                    uint h2 = math.hash(new uint2(h1, 0x9e3779b9u));

                    // Jittered stamp centre inside its cell (0.12..0.88) prevents any regular grid alignment.
                    float jx = 0.12f + ((h1 & 0x3ffu) / 1023.0f) * 0.76f;
                    float jz = 0.12f + (((h1 >> 10) & 0x3ffu) / 1023.0f) * 0.76f;
                    float centreX = (cx + jx) * cellSize;
                    float centreZ = (cz + jz) * cellSize;

                    float scale = 0.80f + (((h1 >> 20) & 0xffu) / 255.0f) * 0.44f;
                    float radius = baseRadius * scale;
                    float ox = worldX - centreX;
                    float oz = worldZ - centreZ;
                    if (ox * ox + oz * oz >= radius * radius) continue;

                    float angleJitter = (((h2 & 0xfffu) / 4095.0f) * 2.0f - 1.0f) * rotationSpread;
                    float angle = regionalStrikeAngle + angleJitter;
                    math.sincos(angle, out float sine, out float cosine);
                    float invDiameter = 0.5f / radius;
                    float rx = (ox * cosine - oz * sine) * invDiameter;
                    float rz = (ox * sine + oz * cosine) * invDiameter;
                    if (((h2 >> 12) & 1u) != 0u) rx = -rx;
                    float u = rx + 0.5f;
                    float v = rz + 0.5f;

                    int stampIndex = rockStampPool[(int)((h2 >> 13) % (uint)poolLength)];
                    float weight = 0.72f + (((h2 >> 20) & 0xffu) / 255.0f) * 0.44f;
                    if (assemblyProgress < 1.0f) weight *= StampAppearance(layerId, h1);
                    float sample = stampLibrary.Sample(stampIndex, u, v) * weight;
                    if (sample > 0.0001f)
                    {
                        if (result <= 0.0001f) result = sample;
                        else result = SmoothMax(result, sample, StampBlendWidth);
                    }
                }
            }
            return result;
        }

        /// <summary>
        /// Sand formation: gentle, velvety broad swells with organic transverse sand waves aligned
        /// across the Water Current. Flat sand stays clean and smooth; steep sandy slopes (such as
        /// submarine canyon walls) smoothly blend in soft downslope chutes.
        /// </summary>
        private float SampleSand(float worldX, float worldZ, float2 baseGradient, float tilt, float strength, out float ridge)
        {
            float2 pos = new float2(worldX, worldZ);
            float broad = primaryDomain.SampleSmooth(worldX * 0.65f, worldZ * 0.65f, tilt, 2);
            float height = (broad * 0.28f - 0.10f) * terrainRelief * strength;
            float featureRidge = broad * 0.18f;

            if (gullyRelief > 0.0f)
            {
                float slopeMag = math.length(baseGradient);
                float steepness = math.smoothstep(0.08f, 0.25f, slopeMag);

                // Transverse sand waves: long, graceful crests running perpendicular to Water Current.
                float waveSpacing = Mathf.Max(MinimumWaveWidthMetres * 1.4f, featureWidth * 0.36f);
                float2 warp = SampleSmallWarp(pos / (waveSpacing * 3.0f) + sandWarpOffset) * (0.45f + 0.45f * gullyBranching);
                double2 waveCoord = new double2(worldX + warp.x * waveSpacing, worldZ + warp.y * waveSpacing) / waveSpacing + waveOffset;
                float meanderAngle = noise.snoise(pos / (waveSpacing * 4.5f) + sandWarpOffset + new float2(17.3f, 8.9f)) * (0.24f + 0.22f * gullyBranching);
                math.sincos(meanderAngle, out float mSin, out float mCos);
                double2 crestDir = new double2(
                    crossFlowDirection.x * mCos - crossFlowDirection.y * mSin,
                    crossFlowDirection.x * mSin + crossFlowDirection.y * mCos);

                double4 primaryWave = AdvancedTerrainErosion.PhacelleNoise(waveCoord, crestDir,
                    0.68, GullyPhaseOffset, GullyNormalization, librarySeed + 17);
                double4 secondaryWave = AdvancedTerrainErosion.PhacelleNoise(waveCoord * 2.0, crestDir,
                    0.68, GullyPhaseOffset, GullyNormalization, librarySeed + 31);
                float w0 = OctaveTilt(tilt, 0, 2);
                float w1 = 0.14f * OctaveTilt(tilt, 1, 2);
                float waveProfile = (float)((primaryWave.x * w0 + secondaryWave.x * w1) / (w0 + w1));
                float smoothWave = waveProfile / (1.0f + 0.35f * math.abs(waveProfile));
                float waveDepth = gullyRelief * strength * 0.18f * currentWaveFactor * (1.0f - 0.65f * steepness);
                height += smoothWave * waveDepth;
                featureRidge += smoothWave * 0.18f * currentWaveFactor * (1.0f - 0.65f * steepness);

                // Soft downslope chutes on genuinely steep sandy slopes (e.g. submarine canyon walls).
                if (steepness > 0.001f)
                {
                    float chute = SampleSlopeGullies(worldX, worldZ, baseGradient, tilt, strength,
                        gullyBranching * 0.45f, out float chuteRidge);
                    height += chute * (0.44f * steepness);
                    featureRidge += chuteRidge * (0.50f * steepness);
                }
            }

            ridge = Mathf.Clamp(featureRidge, -1.0f, 1.0f);
            return height;
        }

        /// <summary>
        /// Coarse sediment / gravel formation: smooth, open current-elongated gravel shoals and
        /// gentle banks without closed dimples or bowls (so runoff drains cleanly instead of trapping
        /// polka-dot sand puddles).
        /// </summary>
        private float SampleCoarse(float worldX, float worldZ, float2 baseGradient, float tilt, float strength, out float ridge)
        {
            float2 pos = new float2(worldX, worldZ);
            float along = math.dot(pos, flowDirection);
            float across = math.dot(pos, crossFlowDirection);
            float stretch = Mathf.Lerp(1.5f, 2.4f, currentWaveFactor);
            float2 aligned = new float2(along / stretch, across);

            // Smooth, broad current-elongated banks—open drainage, zero egg-carton pits.
            float broad = primaryDomain.SampleSmooth(aligned.x * 0.78f, aligned.y * 0.78f, tilt, 2);
            float height = (broad * 0.24f - 0.08f) * terrainRelief * strength;
            float featureRidge = broad * 0.18f;

            if (gullyRelief > 0.0f)
            {
                float slopeMag = math.length(baseGradient);
                float steepness = math.smoothstep(0.08f, 0.26f, slopeMag);

                // Gentle flow-aligned gravel ribbons / subtle shoal ridges.
                float ribbonSpacing = Mathf.Max(MinimumWaveWidthMetres * 1.4f, featureWidth * 0.36f);
                float2 warp = SampleSmallWarp(pos / (ribbonSpacing * 3.2f) + coarseOffset) * 0.42f;
                double2 ribbonCoord = new double2(worldX + warp.x * ribbonSpacing, worldZ + warp.y * ribbonSpacing) / ribbonSpacing + waveOffset + new double2(7.3, 4.1);
                double4 ribbons = AdvancedTerrainErosion.PhacelleNoise(ribbonCoord, new double2(flowDirection.x, flowDirection.y),
                    0.65, GullyPhaseOffset, GullyNormalization, librarySeed + 41);
                float ribbonDepth = gullyRelief * strength * 0.11f * currentWaveFactor * (1.0f - 0.60f * steepness);
                height += (float)ribbons.x * ribbonDepth;
                featureRidge += (float)ribbons.x * 0.18f * (1.0f - 0.60f * steepness);

                if (steepness > 0.001f)
                {
                    float chute = SampleSlopeGullies(worldX, worldZ, baseGradient, tilt, strength,
                        gullyBranching * 0.50f, out float chuteRidge);
                    height += chute * (0.40f * steepness);
                    featureRidge += chuteRidge * (0.45f * steepness);
                }
            }

            ridge = Mathf.Clamp(featureRidge, -1.0f, 1.0f);
            return height;
        }

        /// <summary>
        /// Mud formation: glassy-smooth softly draped plains with faint flow streaks on flat ground,
        /// and smooth, fluid branching submarine gullies on steeper slopes.
        /// </summary>
        private float SampleMud(float worldX, float worldZ, float2 baseGradient, float tilt, float strength, out float ridge)
        {
            float broad = primaryDomain.SampleSmooth(worldX * 0.58f, worldZ * 0.58f, tilt, 2);
            float height = (broad * 0.18f - 0.12f) * terrainRelief * strength;
            float featureRidge = broad * 0.14f;

            if (gullyRelief > 0.0f)
            {
                float slopeMag = math.length(baseGradient);
                float steepness = math.smoothstep(0.05f, 0.22f, slopeMag);

                float streakSpacing = Mathf.Max(MinimumWaveWidthMetres * 1.4f, featureWidth * 0.36f);
                double2 streakCoord = new double2(worldX, worldZ) / streakSpacing + waveOffset + new double2(5.1, 2.3);
                double4 streaks = AdvancedTerrainErosion.PhacelleNoise(streakCoord, new double2(flowDirection.x, flowDirection.y),
                    0.65, GullyPhaseOffset, GullyNormalization, librarySeed + 53);
                float calm = 1.0f - steepness;
                height += (float)streaks.x * (0.07f * gullyRelief * strength * currentWaveFactor * calm);
                featureRidge += (float)streaks.x * (0.10f * currentWaveFactor * calm);

                if (steepness > 0.001f)
                {
                    float mudGully = SampleSlopeGullies(worldX, worldZ, baseGradient, tilt, strength,
                        gullyBranching, out float gullyRidge);
                    height += mudGully * (0.68f * steepness);
                    featureRidge += gullyRidge * (0.78f * steepness);
                }
            }

            ridge = Mathf.Clamp(featureRidge, -1.0f, 1.0f);
            return height;
        }

        /// <summary>
        /// Slope-aligned branching Phacelle gullies used on steep mud slopes, steep sandy canyon walls
        /// and soft mudstone ribs. Uses doubled-angle orientation blending so gullies never crease
        /// across valleys or ridges.
        /// </summary>
        private float SampleSlopeGullies(float worldX, float worldZ, float2 baseSlope, float tilt, float strength,
            float branchingScale, out float ridge)
        {
            float angle = noise.snoise(new float2(worldX, worldZ) * flatDirectionScale + flatDirectionOffset) * math.PI;
            math.sincos(angle, out float sine, out float cosine);
            double2 baseOrientation = DoubledAngle(baseSlope);
            float2 flatSlope = new float2(cosine, sine) * FlatDirectionSlope;
            double2 flatOrientation = DoubledAngle(flatSlope);
            double2 orientation = baseOrientation + flatOrientation;
            double coherence = math.length(orientation) /
                (math.length(baseOrientation) + math.length(flatOrientation));
            float amount = strength * math.smoothstep(0.0f, CoherentOrientation, (float)coherence);

            math.sincos(math.atan2(orientation.y, orientation.x) * 0.5, out double axisSine, out double axisCosine);
            double2 axis = new double2(axisCosine, axisSine);
            double2 axisSlope = axis * math.dot(axis, (double2)(baseSlope + flatSlope));
            double branching = branchingScale * math.smoothstep(0.0, BranchingSlope, math.length(axisSlope));
            double2 bend = double2.zero;
            double2 q = new double2(worldX, worldZ) / gullyWidth + gullyOffset;

            double untiltedSum = 0.0;
            double tiltedSum = 0.0;
            double untilted = 1.0;
            double sizeWeight = 1.0;
            for (int octave = 0; octave < GullyOctaves; octave++)
            {
                untiltedSum += untilted * sizeWeight;
                tiltedSum += untilted * OctaveTilt(tilt, octave, GullyOctaves) * sizeWeight;
                untilted *= GullyGain;
                sizeWeight *= math.SQRT2_DBL;
            }
            double untiltedTotal = (1.0 - math.pow(GullyGain, GullyOctaves)) / (1.0 - GullyGain);
            double normalization = untiltedSum / (tiltedSum * untiltedTotal);

            double frequency = 1.0;
            double untiltedAmplitude = 1.0;
            double height = 0.0;
            double profile = 0.0;
            for (int octave = 0; octave < GullyOctaves; octave++)
            {
                double amplitude = untiltedAmplitude * OctaveTilt(tilt, octave, GullyOctaves) * normalization;
                double2 stripeDirection = math.normalizesafe(axisSlope + bend, axis);
                double4 stripes = AdvancedTerrainErosion.PhacelleNoise(q * frequency, stripeDirection,
                    GullyCellFrequency, GullyPhaseOffset, GullyNormalization, librarySeed);
                double depth = gullyRelief * amount * amplitude;
                height += stripes.x * depth;
                profile += stripes.x * amplitude;
                double2 octaveSlope = -stripes.y * stripes.zw * (depth * frequency / gullyWidth);
                bend += octaveSlope * branching;
                frequency *= 2.0;
                untiltedAmplitude *= GullyGain;
            }
            ridge = (float)profile * amount;
            return (float)height;
        }

        private void SampleVariance(float worldX, float worldZ, out float tilt, out float strength)
        {
            float2 p = new float2(worldX, worldZ) / VarianceScaleMetres;
            float scaleMask = math.smoothstep(-0.6f, 0.6f, noise.snoise(p + scaleMaskOffset)) * 2.0f - 1.0f;
            float strengthMask = math.smoothstep(-0.6f, 0.6f, noise.snoise(p + strengthMaskOffset)) * 2.0f - 1.0f;
            tilt = scaleMask * variance;
            strength = 1.0f + strengthMask * variance * VarianceStrengthRange;
        }

        private static float OctaveTilt(float tilt, int octave, int octaveCount)
        {
            return math.exp2(OctaveTiltPerOctave * tilt * (octave - (octaveCount - 1) * 0.5f));
        }

        /// <summary>Height share (0-1) of one stamp at the current assembly progress.</summary>
        private float StampAppearance(uint layerId, uint stampHash)
        {
            Debug.Assert(layerId < StampLayerAppearanceStart.Length, "Every stamp layer needs an assembly window.");
            float order = (math.hash(new uint2(stampHash, 0x2545f491u)) & 0xffffu) / 65535.0f;
            float start = StampLayerAppearanceStart[layerId] + order * (StampLayerAppearanceWindow - StampRiseDuration);
            return math.smoothstep(start, start + StampRiseDuration, assemblyProgress);
        }

        private float SedimentDetailAppearance()
        {
            return math.smoothstep(SedimentDetailAppearanceStart, 1.0f, assemblyProgress);
        }

        private static float SmoothMax(float a, float b, float blendWidth)
        {
            float h = math.saturate(0.5f + 0.5f * (b - a) / blendWidth);
            return math.lerp(a, b, h) + blendWidth * 0.5f * h * (1.0f - h);
        }

        private static float2 SampleSmallWarp(float2 p)
        {
            return new float2(noise.snoise(p), noise.snoise(p + new float2(31.41f, 74.21f)));
        }

        private static double2 DoubledAngle(double2 slope)
        {
            return new double2(slope.x * slope.x - slope.y * slope.y, 2.0 * slope.x * slope.y);
        }

        private static Color NormalizeMaterials(Color materials)
        {
            float r = Mathf.Max(0.0f, materials.r);
            float g = Mathf.Max(0.0f, materials.g);
            float b = Mathf.Max(0.0f, materials.b);
            float a = Mathf.Max(0.0f, materials.a);
            float total = r + g + b + a;
            if (total <= 0.000001f) return new Color(1.0f, 0.0f, 0.0f, 0.0f);
            return new Color(r / total, g / total, b / total, a / total);
        }

        /// <summary>Stamp placement and shaping personality per SeabedRockType.</summary>
        private readonly struct RockStampStyle
        {
            public readonly float ReliefScale;
            public readonly float RotationSpreadRadians;
            public readonly float TerraceAccent;
            public readonly float TerraceSteps;
            public readonly float GullyShare;

            private RockStampStyle(float reliefScale, float rotationSpreadRadians, float terraceAccent,
                float terraceSteps, float gullyShare)
            {
                ReliefScale = reliefScale;
                RotationSpreadRadians = rotationSpreadRadians;
                TerraceAccent = terraceAccent;
                TerraceSteps = terraceSteps;
                GullyShare = gullyShare;
            }

            public static RockStampStyle For(SeabedRockType rockType)
            {
                switch (rockType)
                {
                    case SeabedRockType.Granite:
                        return new RockStampStyle(1.14f, math.PI, 0.0f, 3.0f, 0.05f);
                    case SeabedRockType.Basalt:
                        return new RockStampStyle(1.16f, math.PI, 0.14f, 4.5f, 0.08f);
                    case SeabedRockType.Limestone:
                        return new RockStampStyle(1.08f, 0.85f, 0.30f, 3.5f, 0.06f);
                    case SeabedRockType.Sandstone:
                        return new RockStampStyle(1.10f, 0.72f, 0.34f, 4.0f, 0.10f);
                    case SeabedRockType.Mudstone:
                        return new RockStampStyle(0.95f, 0.65f, 0.18f, 6.0f, 0.42f);
                    case SeabedRockType.Generic:
                        return new RockStampStyle(1.05f, math.PI, 0.08f, 4.0f, 0.10f);
                    default:
                        throw new ArgumentOutOfRangeException(nameof(rockType), rockType, "Unsupported seabed rock type.");
                }
            }
        }

        /// <summary>
        /// Continuous seeded rotation, translation and two-scale distortion for broad sediment swells.
        /// Coordinates never restart per tile.
        /// </summary>
        private readonly struct SamplingDomain
        {
            private readonly float inverseWidth;
            private readonly float2 rotation;
            private readonly float2 offset;
            private readonly float2 warpOffset;

            public SamplingDomain(float width, int seed, int layer)
            {
                inverseWidth = 1.0f / width;
                uint hash = math.hash(new uint3((uint)seed, (uint)layer, 0x9e3779b9u));
                uint placement = math.hash(new uint2(hash, 0x27d4eb2fu));
                float angle = (hash & 0xffffu) * (2.0f * math.PI / 65536.0f);
                math.sincos(angle, out float sine, out float cosine);
                rotation = new float2(cosine, sine);
                warpOffset = new float2(hash & 0xffffu, hash >> 16) * 0.001953125f;
                offset = (new float2(placement & 0xffffu, placement >> 16) / 65535.0f - 0.5f) * 8.0f;
            }

            public float SampleSmooth(float x, float z, float tilt, int octaves)
            {
                float2 p = WarpedCoordinate(x, z);
                float sum = 0.0f;
                float amplitude = 1.0f;
                float frequency = 1.0f;
                float normalization = 0.0f;
                for (int octave = 0; octave < octaves; octave++)
                {
                    float weight = amplitude * OctaveTilt(tilt, octave, octaves);
                    sum += noise.srdnoise(p * frequency, 0.0f).x * weight;
                    normalization += weight;
                    frequency *= 2.0f;
                    amplitude *= 0.45f;
                }
                float raw = sum / normalization * 1.85f;
                return raw / (1.0f + math.abs(raw));
            }

            private float2 WarpedCoordinate(float x, float z)
            {
                float2 p = new float2(x * rotation.x - z * rotation.y, x * rotation.y + z * rotation.x) * inverseWidth;
                float2 slow = p * 0.35f + warpOffset;
                float2 fast = p * 0.83f + warpOffset + new float2(19.73f, 43.17f);
                float2 warp = new float2(noise.snoise(slow), noise.snoise(slow + new float2(31.41f, 74.21f))) * 0.55f;
                warp += new float2(noise.snoise(fast), noise.snoise(fast + new float2(59.83f, 11.29f))) * 0.18f;
                return p + warp + offset;
            }
        }
    }
}
