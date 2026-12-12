using System;
using System.Reflection;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace OceanViz3.Editor
{
    /// <summary>Checks public-data scale/orientation, disabled shaping, source coverage and optional decoration.</summary>
    public static class PublicTerrainValidation
    {
        public static string Result { get; private set; } = "Not run";

        [MenuItem("Tools/OceanViz/Validate Public Terrain")]
        public static void Run()
        {
            ValidateSourceResponses();
            ValidateSeabedGeology();
            ValidateFormation();
            PublicTerrainDataset dataset = PublicTerrainDataset.Load(PublicTerrainPlaces.DefaultIdentifier);
            PublicTerrainPlace defaultPlace = PublicTerrainPlaces.Get(PublicTerrainPlaces.DefaultIdentifier);
            Check(defaultPlace.latitude == PublicTerrainPlaces.DefaultLatitude && defaultPlace.longitude == PublicTerrainPlaces.DefaultLongitude,
                "The default request coordinates differ from the Capbreton preset.");
            Check(dataset.Source.rows == 174 && dataset.Source.columns == 240, "Unexpected packaged source dimensions.");
            Check(Mathf.Abs(dataset.Source.eastSpacingMetres - 84.03769f) < 0.01f &&
                Mathf.Abs(dataset.Source.northSpacingMetres - 115.73480f) < 0.01f, "Source scale changed.");
            dataset.ValidatePatch(0, 0, 640);
            // Independent Python monotone cubic interpolation of the original downloaded grid.
            Check(Mathf.Abs(dataset.SampleElevation(0, 0) + 141.97318f) < 0.01f, "LAT elevation changed at source centre.");
            Check(Mathf.Abs(dataset.SampleElevation(-320, 320) + 272.60990f) < 0.01f, "Source north/west orientation or scale changed.");
            Check(Mathf.Abs(dataset.SampleElevation(320, -320) + 103.53938f) < 0.01f, "Source south/east orientation or scale changed.");
            ValidateInterpolation(dataset);
            Vector2 northCoordinate = dataset.LocalPosition(43.651, -1.62);
            Vector2 eastCoordinate = dataset.LocalPosition(43.65, -1.619);
            // Independent WGS84 calculation with the Python acquisition tool's metric_axes contract.
            Check(Mathf.Abs(northCoordinate.y - 111.10541f) < 0.001f && northCoordinate.x == 0,
                "Latitude does not move the patch north at the original metre scale.");
            Check(Mathf.Abs(eastCoordinate.x - 80.67618f) < 0.001f && eastCoordinate.y == 0,
                "Longitude does not move the patch east at the original metre scale.");
            ProceduralLocationRequest request = new ProceduralLocationRequest
            {
                terrainSource = ProceduralTerrainSource.PublicData,
                formationEnabled = false,
                terrainRelief = 1200,
                formationMaterialStrength = 1,
                hydraulicErosionStrength = 0,
                marineErosionEnabled = false,
                looseRockDensity = 0
            };
            MethodInfo factory = typeof(ProceduralLocationGenerator).GetMethod("CreateTerrainProfile", BindingFlags.Static | BindingFlags.NonPublic);
            ProceduralTerrainProfile profile = (ProceduralTerrainProfile)factory.Invoke(null, new object[] { request });
            dataset.GetPatchElevationRange(0, 0, 640, out float sourceMinimum, out float sourceMaximum);
            Check(profile.TerrainBaseY < sourceMinimum && profile.TerrainBaseY + profile.VerticalSize > sourceMaximum,
                "Terrain encoding does not contain every contributing source elevation.");
            Type layerType = typeof(ProceduralLocationGenerator).Assembly.GetType("OceanViz3.ProceduralTerrainHeightLayers", true);
            object layers = Activator.CreateInstance(layerType, request, profile);
            MethodInfo sample = layerType.GetMethod("Sample", new[] { typeof(float), typeof(float) });
            MethodInfo paint = layerType.GetMethod("WriteMaterials");
            ProceduralSubstrateData data = new ProceduralSubstrateData(3, 128);
            float[,] heights = new float[3, 3];
            float[,] ridges = new float[3, 3];
            ProceduralMaterialLayer source = data.Materials.GetOrCreateLayer("imported-substrate");
            for (int z = 0; z < 3; z++)
                for (int x = 0; x < 3; x++)
                {
                    float east = -64 + x * 64;
                    float north = -64 + z * 64;
                    float height = (float)sample.Invoke(layers, new object[] { east, north });
                    Check(Mathf.Abs(height - dataset.SampleElevation(east, north)) < 0.0001f, "Disabled formation changed source elevation.");
                    heights[z, x] = height;
                    data.InitializeCell(x, z, height, 0);
                    paint.Invoke(layers, new object[] { data, heights, ridges, x, z, source, null });
                    Check(data.Materials.CoverageAt(x, z) == dataset.SampleMaterialWeights(east, north), "Source-only substrate was overwritten.");
                }
            request.formationEnabled = true;
            request.terrainRelief = 1;
            request.formationFeatureSizeMetres = 80;
            layers = Activator.CreateInstance(layerType, request, profile);
            float decorated = (float)sample.Invoke(layers, new object[] { 37.0f, 19.0f });
            float change = decorated - dataset.SampleElevation(37, 19);
            Check(Mathf.Abs(change) > 0.0001f && Mathf.Abs(change) <= 2.501f, "Fine decoration did not respect its small relief setting.");
            // Sand coating must preserve the relative non-sand channels.
            Color mudAndCoarse = new Color(0.1f, 0.2f, 0.3f, 0.4f);
            Color coated = ProceduralMaterialMap.WithSandCoverage(mudAndCoarse, 0.5f);
            Check(Mathf.Abs(coated.b / coated.a - 0.75f) < 0.0001f, "Sand modification erased coarse/mud composition.");
            foreach (PublicTerrainPlace place in PublicTerrainPlaces.All)
            {
                PublicTerrainDataset placeDataset = PublicTerrainDataset.FindForPatch(place.latitude, place.longitude);
                Check(placeDataset.Source.identifier == place.identifier, "Preset resolved to a different geographic source.");
                placeDataset.ValidateGeographicPatch(place.latitude, place.longitude);
                if (place.showAsPreset)
                {
                    Check(PublicTerrainCoverage.HasMappedMaterial(place.latitude, place.longitude), "A featured preset is outside the mapped material overview.");
                    Vector2 centre = placeDataset.LocalPosition(place.latitude, place.longitude);
                    Check(SampledRelief(placeDataset, centre, 640) >= 25 && SampledRelief(placeDataset, centre, 128) >= 5,
                        "A featured preset must have substantial relief across both the full patch and playable tile: " + place.displayName);
                }
                request.sourceDatasetIdentifier = place.identifier;
                request.sourceLatitude = place.latitude;
                request.sourceLongitude = place.longitude;
                request.formationEnabled = false;
                ProceduralTerrainProfile placeProfile = (ProceduralTerrainProfile)factory.Invoke(null, new object[] { request });
                Vector2 presetCentre = placeDataset.LocalPosition(place.latitude, place.longitude);
                Check(Mathf.Abs(placeProfile.GetBaseHeight(37, 19) - placeDataset.SampleElevation(37 + presetCentre.x, 19 + presetCentre.y)) < 0.0001f,
                    "Preset latitude/longitude changed the source height or orientation.");
                request.sourceLatitude = place.latitude + 0.001;
                request.sourceLongitude = place.longitude + 0.001;
                Vector2 moved = placeDataset.LocalPosition(request.sourceLatitude, request.sourceLongitude);
                placeProfile = (ProceduralTerrainProfile)factory.Invoke(null, new object[] { request });
                Check(Mathf.Abs(placeProfile.GetBaseHeight(37, 19) - placeDataset.SampleElevation(37 + moved.x, 19 + moved.y)) < 0.0001f,
                    "Custom latitude/longitude is not applied to source sampling.");
            }
            request.turbidityPaletteIdentifier = "mediterranean";
            request.sourceLatitude = 91;
            Check(!request.TryValidate(out _), "Out-of-range latitude was accepted.");
            request.sourceLatitude = double.NaN;
            Check(!request.TryValidate(out _), "Non-finite latitude was accepted.");
            bool rejectedUnpackaged = false;
            try { PublicTerrainDataset.FindForPatch(0, 0); }
            catch (ArgumentOutOfRangeException) { rejectedUnpackaged = true; }
            Check(rejectedUnpackaged, "An unavailable geographic location resolved to an unrelated source map.");
            Result = "Passed: source CSV/GeoJSON parsing, polygon holes/conflicts, original LAT values, WGS84 scale/direction, packaged/custom patches, invalid coordinates, seabed geology parsing/rock families/fallbacks/bundled answers, source-only height/materials, material-aware formation (rock/sand/coarse/mud, rock types, current-aligned sand waves), regional detail variance, even detail without repetition, cache dependencies and bounded decoration.";
            Debug.Log("[PublicTerrainValidation] " + Result);
        }

        private static void ValidateFormation()
        {
            var request = new ProceduralLocationRequest { turbidityPaletteIdentifier = "mediterranean",
                terrainSource = ProceduralTerrainSource.PublicData, formationFeatureSizeMetres = 100,
                formationMaterialStrength = 1, terrainRelief = 10, currentSpeed = 0.9f, currentDirectionDegrees = 90 };
            Type layerType = typeof(ProceduralLocationGenerator).Assembly.GetType("OceanViz3.ProceduralTerrainHeightLayers", true);
            Type profileType = typeof(ProceduralLocationGenerator).Assembly.GetType("OceanViz3.ImportedTerrainProfile", true);
            MethodInfo sample = layerType.GetMethod("Sample", new[] { typeof(float), typeof(float),
                typeof(float).MakeByRefType(), typeof(float).MakeByRefType() });
            MethodInfo paint = layerType.GetMethod("WriteMaterials");
            MethodInfo create = typeof(PublicTerrainDataset).GetMethod("Create", BindingFlags.Static | BindingFlags.NonPublic);
            // Roughness (mean absolute Laplacian) and average painted rock coverage for each Folk 5-class substrate:
            // 1=mud, 2=sand, 3=coarse, 4=mixed, 5=rock.
            float[] materialRoughness = new float[5];
            float[] averagePaintedRock = new float[5];
            const int sampleGrid = 17;
            const float sampleSpacing = 8.0f;
            for (byte material = 1; material <= 5; material++)
            {
                var metadata = new PublicTerrainDataset.Metadata { schemaVersion = 1, identifier = "formation-validation-" + material,
                    rows = 3, columns = 3, minimumEastMetres = -512, minimumNorthMetres = -512,
                    eastSpacingMetres = 512, northSpacingMetres = 512, centerLatitude = request.sourceLatitude,
                    centerLongitude = request.sourceLongitude, verticalDatum = "Lowest Astronomical Tide (LAT)" };
                float[] values = new float[9]; byte[] heights = new byte[36], classes = new byte[9];
                for (int i = 0; i < 9; i++) { values[i] = -100; classes[i] = material; }
                Buffer.BlockCopy(values, 0, heights, 0, heights.Length);
                var dataset = (PublicTerrainDataset)create.Invoke(null, new object[] { metadata, heights, classes, new byte[9] });
                var profile = (ProceduralTerrainProfile)Activator.CreateInstance(profileType, request, dataset, 40.0f);
                object layers = Activator.CreateInstance(layerType, request, profile);
                var data = new ProceduralSubstrateData(sampleGrid, (sampleGrid - 1) * sampleSpacing);
                float[,] broad = new float[sampleGrid, sampleGrid], ridges = new float[sampleGrid, sampleGrid];
                for (int z = 0; z < sampleGrid; z++)
                    for (int x = 0; x < sampleGrid; x++)
                    {
                        float wx = data.MinimumWorldCoordinate + x * sampleSpacing;
                        float wz = data.MinimumWorldCoordinate + z * sampleSpacing;
                        object[] arguments = { wx, wz, 0.0f, 0.0f };
                        sample.Invoke(layers, arguments);
                        broad[z, x] = (float)arguments[2]; ridges[z, x] = (float)arguments[3];
                    }
                double curvatureSum = 0;
                int interiorCount = 0;
                for (int z = 1; z < sampleGrid - 1; z++)
                    for (int x = 1; x < sampleGrid - 1; x++)
                    {
                        curvatureSum += Mathf.Abs(broad[z, x - 1] + broad[z, x + 1] + broad[z - 1, x] + broad[z + 1, x] - 4 * broad[z, x]);
                        interiorCount++;
                    }
                materialRoughness[material - 1] = (float)(curvatureSum / interiorCount);

                var source = data.Materials.GetOrCreateLayer("imported-substrate");
                var formed = data.Materials.GetOrCreateLayer("formation");
                double rockSum = 0;
                for (int z = 0; z < sampleGrid; z++)
                    for (int x = 0; x < sampleGrid; x++)
                    {
                        paint.Invoke(layers, new object[] { data, broad, ridges, x, z, source, formed });
                        rockSum += data.Materials.CoverageAt(x, z).r;
                    }
                averagePaintedRock[material - 1] = (float)(rockSum / (sampleGrid * sampleGrid));
                Check(dataset.SampleSubstrateClass(0, 0) == material, "Formation changed original source classification.");
            }
            // Rock (class 5) must be substantially rougher than flat sand (class 2) and flat mud (class 1),
            // and coarse sediment (class 3) must sit rougher than smooth flat mud.
            Check(materialRoughness[4] > materialRoughness[1] * 2.0f,
                "Rocky formation was not substantially rougher than flat sand (" + materialRoughness[4] + " vs " + materialRoughness[1] + ").");
            Check(materialRoughness[4] > materialRoughness[0] * 3.0f,
                "Rocky formation was not substantially rougher than flat mud (" + materialRoughness[4] + " vs " + materialRoughness[0] + ").");
            Check(materialRoughness[2] > materialRoughness[0] * 1.5f,
                "Coarse sediment formation was not rougher than flat mud (" + materialRoughness[2] + " vs " + materialRoughness[0] + ").");
            // Material-aware painting must keep flat sand and flat mud predominantly sediment, and solid rock predominantly rock.
            Check(averagePaintedRock[1] < 0.05f, "Formation painted rock across a flat pure sand plain (" + averagePaintedRock[1] + ").");
            Check(averagePaintedRock[0] < 0.05f, "Formation painted rock across a flat pure mud plain (" + averagePaintedRock[0] + ").");
            Check(averagePaintedRock[4] > 0.70f, "Formation painted away too much rock on solid rock (" + averagePaintedRock[4] + ").");

            // Rock Type shaping: different rock families must produce distinct rocky geometry.
            var sandstoneRequest = new ProceduralLocationRequest { rockType = SeabedRockType.Sandstone, terrainRelief = 10, formationFeatureSizeMetres = 100 };
            var graniteRequest = new ProceduralLocationRequest { rockType = SeabedRockType.Granite, terrainRelief = 10, formationFeatureSizeMetres = 100 };
            var sandstoneDetail = new AdvancedErosionTerrainDetail(sandstoneRequest);
            var graniteDetail = new AdvancedErosionTerrainDetail(graniteRequest);
            double rockTypeDifference = 0;
            for (int i = -4; i <= 4; i++)
                rockTypeDifference += Mathf.Abs(sandstoneDetail.SampleHeight(i * 19, i * 13 + 7) - graniteDetail.SampleHeight(i * 19, i * 13 + 7));
            Check(rockTypeDifference > 1.0, "Different Rock Types did not produce distinct rock formations.");

            // Current-aligned sand waves: turning Water Current by 90 degrees must change sand-wave geometry.
            var eastCurrentRequest = new ProceduralLocationRequest { currentSpeed = 1.0f, currentDirectionDegrees = 90, terrainRelief = 10, formationFeatureSizeMetres = 100 };
            var northCurrentRequest = new ProceduralLocationRequest { currentSpeed = 1.0f, currentDirectionDegrees = 0, terrainRelief = 10, formationFeatureSizeMetres = 100 };
            var eastSand = new AdvancedErosionTerrainDetail(eastCurrentRequest, new Color(0, 1, 0, 0));
            var northSand = new AdvancedErosionTerrainDetail(northCurrentRequest, new Color(0, 1, 0, 0));
            double currentDifference = 0;
            for (int i = -4; i <= 4; i++)
            {
                eastSand.Sample(i * 17 + 5, i * 11 - 3, Unity.Mathematics.float2.zero, new Color(0, 1, 0, 0), out float hEast, out _);
                northSand.Sample(i * 17 + 5, i * 11 - 3, Unity.Mathematics.float2.zero, new Color(0, 1, 0, 0), out float hNorth, out _);
                currentDifference += Mathf.Abs(hEast - hNorth);
            }
            Check(currentDifference > 0.5, "Turning Water Current did not reorient sand waves.");

            var uniform = new AdvancedErosionTerrainDetail(request);
            var repeat = new AdvancedErosionTerrainDetail(request);
            for (int z = -384; z <= 384; z += 32)
                for (int x = -384; x <= 384; x += 32)
                {
                    float height = uniform.SampleHeight(x, z);
                    Check(ProceduralSubstrateData.IsFinite(height) && Mathf.Abs(height) <= 3.0f * request.terrainRelief,
                        "Formation escaped its finite relief bound.");
                    Check(height == repeat.SampleHeight(x, z), "Formation did not repeat exactly.");
                }
            Check(uniform.SampleHeight(0, 0) == 0, "Formation shifted the location origin's elevation.");
            float repetition = FormationRepetition(uniform, 220, 220);
            Check(repetition < 0.6f, "Formation detail repeats near the patch edge (library hash precision).");
            ValidateEvenFormationDetail();
            float uniformSpread = FormationScaleSpread(0);
            float variedSpread = FormationScaleSpread(1);
            Check(variedSpread > uniformSpread * 1.6f && variedSpread > 0.4f, "Detail Variance did not vary detail scale between regions.");
            request.terrainRelief = 0;
            Check(new AdvancedErosionTerrainDetail(request).SampleHeight(37, 19) == 0, "Zero relief must disable both height components.");
            Debug.Log("[PublicTerrainValidation] Roughness (mud/sand/coarse/rock)=" +
                materialRoughness[0].ToString("F2") + "/" + materialRoughness[1].ToString("F2") + "/" +
                materialRoughness[2].ToString("F2") + "/" + materialRoughness[4].ToString("F2") +
                "; fine/coarse detail spread at variance 0/1=" + uniformSpread + "/" + variedSpread +
                "; strongest edge-detail repetition=" + repetition);

            Type cache = typeof(ProceduralLocationGenerator).Assembly.GetType("OceanViz3.ProceduralGenerationCache", true);
            string Key() => (string)cache.GetMethod("BaseKey").Invoke(null, new object[] { request });
            request.formationVariance = 0; string zeroKey = Key();
            request.formationVariance = 1;
            Check(Key() != zeroKey, "Detail Variance reused stale formation samples.");
            request.rockType = SeabedRockType.Granite; string graniteKey = Key();
            request.rockType = SeabedRockType.Sandstone;
            Check(Key() != graniteKey, "Rock Type reused stale formation samples.");
            request.currentDirectionDegrees = 0; string northKey = Key();
            request.currentDirectionDegrees = 90;
            Check(Key() != northKey, "Water Current direction reused stale formation samples.");
            request.formationEnabled = false; string disabledKey = Key();
            request.formationVariance = 0;
            request.rockType = SeabedRockType.Basalt;
            request.currentDirectionDegrees = 180;
            Check(Key() == disabledKey, "Disabled formation needlessly invalidated the base cache.");
            request.formationVariance = float.NaN;
            Check(!request.TryValidate(out _), "Non-finite formation variance was accepted.");
            request.formationVariance = 1.01f;
            Check(!request.TryValidate(out _), "Out-of-range formation variance was accepted.");
        }

        // Standard deviation, over 128 m blocks, of log(fine / coarse curvature). Detail Variance must
        // make some regions favour fine detail and others coarse relief.
        private static float FormationScaleSpread(float variance)
        {
            var request = new ProceduralLocationRequest { formationFeatureSizeMetres = 833, formationVariance = variance,
                terrainRelief = 40, terrainErosionStrength = 0.161f, terrainGullyStrength = 0.02f };
            var detail = new AdvancedErosionTerrainDetail(request);
            float Curvature(float x, float z, float step) => Mathf.Abs(detail.SampleHeight(x - step, z) + detail.SampleHeight(x + step, z) +
                detail.SampleHeight(x, z - step) + detail.SampleHeight(x, z + step) - 4 * detail.SampleHeight(x, z)) / (step * step);
            const int blocks = 6;
            double sum = 0, squares = 0;
            for (int block = 0; block < blocks * blocks; block++)
            {
                float originX = -384 + block % blocks * 128, originZ = -384 + block / blocks * 128;
                double fine = 0, coarse = 0;
                for (int z = 0; z < 6; z++)
                    for (int x = 0; x < 6; x++)
                    {
                        float px = originX + 12 + x * 20, pz = originZ + 12 + z * 20;
                        fine += Curvature(px, pz, 4);
                        coarse += Curvature(px, pz, 40);
                    }
                Check(fine > 0 && coarse > 0, "Formation produced no detail to compare scales.");
                double ratio = Math.Log(fine / coarse);
                sum += ratio; squares += ratio * ratio;
            }
            double mean = sum / (blocks * blocks);
            return (float)Math.Sqrt(Math.Max(0, squares / (blocks * blocks) - mean * mean));
        }

        // Wide formations at zero variance must carry gully detail in every 128 m block of the patch, on
        // level ground and on a steep base slope alike (wide features once left most of the patch bare).
        private static void ValidateEvenFormationDetail()
        {
            var request = new ProceduralLocationRequest { formationFeatureSizeMetres = 833,
                terrainRelief = 40, terrainErosionStrength = 0.161f, terrainGullyStrength = 0.02f };
            var detail = new AdvancedErosionTerrainDetail(request);
            foreach (Vector2 baseSlope in new[] { Vector2.zero, new Vector2(0.25f, 0.1f) })
            {
                var gradient = new Unity.Mathematics.float2(baseSlope.x, baseSlope.y);
                float Height(float x, float z) { detail.Sample(x, z, gradient, out float height, out _); return height; }
                const int blocks = 6;
                float[] blockCurvature = new float[blocks * blocks];
                float total = 0;
                for (int block = 0; block < blockCurvature.Length; block++)
                {
                    float originX = -384 + block % blocks * 128, originZ = -384 + block / blocks * 128;
                    for (int z = 0; z < 8; z++)
                        for (int x = 0; x < 8; x++)
                        {
                            float px = originX + 8 + x * 16, pz = originZ + 8 + z * 16;
                            blockCurvature[block] += Mathf.Abs(Height(px - 4, pz) + Height(px + 4, pz) +
                                Height(px, pz - 4) + Height(px, pz + 4) - 4 * Height(px, pz));
                        }
                    total += blockCurvature[block];
                }
                float mean = total / blockCurvature.Length;
                Check(mean > 0.05f, "Wide formation produced no gully detail.");
                foreach (float curvature in blockCurvature)
                    Check(curvature > mean * 0.3f, "Wide formation left part of the patch without gully detail (base slope " + baseSlope + ").");
            }
        }

        // Returns the strongest correlation of fine curvature with itself shifted by 16-60 m.
        // A collapsed noise hash stamps identical erosion cells, which correlate strongly at such shifts.
        private static float FormationRepetition(AdvancedErosionTerrainDetail sampler, float startX, float startZ)
        {
            const int size = 60, maximumLag = 30, minimumLag = 8, span = size + maximumLag + 2;
            const float step = 2.0f;
            float[,] heights = new float[span, span];
            for (int z = 0; z < span; z++)
                for (int x = 0; x < span; x++)
                    heights[z, x] = sampler.SampleHeight(startX + x * step, startZ + z * step);
            float[,] curvature = new float[span - 2, span - 2];
            for (int z = 1; z < span - 1; z++)
                for (int x = 1; x < span - 1; x++)
                    curvature[z - 1, x - 1] = heights[z, x - 1] + heights[z, x + 1] + heights[z - 1, x] + heights[z + 1, x] - 4 * heights[z, x];
            float strongest = 0;
            for (int lag = minimumLag; lag <= maximumLag; lag++)
                for (int axis = 0; axis < 2; axis++)
                {
                    double product = 0, first = 0, second = 0;
                    for (int z = 0; z < size; z++)
                        for (int x = 0; x < size; x++)
                        {
                            float a = curvature[z, x];
                            float b = curvature[z + lag * axis, x + lag * (1 - axis)];
                            product += a * b; first += a * a; second += b * b;
                        }
                    Check(first > 0 && second > 0, "Formation produced no fine curvature to test for repetition.");
                    strongest = Mathf.Max(strongest, (float)(product / Math.Sqrt(first * second)));
                }
            return strongest;
        }

        // Service corruption and polygon holes cannot be made repeatable through a live public endpoint.
        private static void ValidateInterpolation(PublicTerrainDataset dataset)
        {
            for (int i = 0; i <= 100; i++)
            {
                float t = i / 100.0f;
                float value = ProceduralInterpolation.Cubic(-20, -10, 5, 80, t);
                Check(value >= -10 && value <= 5, "Smooth interpolation overshot a monotone source interval.");
            }
            const float epsilon = 0.001f;
            float left = (ProceduralInterpolation.Cubic(-20, -10, 5, 80, 1) -
                ProceduralInterpolation.Cubic(-20, -10, 5, 80, 1 - epsilon)) / epsilon;
            float right = (ProceduralInterpolation.Cubic(-10, 5, 80, 90, epsilon) - 5) / epsilon;
            Check(Mathf.Abs(left - right) < 0.25f, "Source-cell boundaries have a discontinuous interpolation slope.");
            byte[] bytes = File.ReadAllBytes(Path.Combine(Application.streamingAssetsPath, "PublicLocations/Capbreton/elevation.bytes"));
            for (int z = 84; z < 90; z++)
                for (int x = 117; x < 123; x++)
                {
                    float east = dataset.Source.minimumEastMetres + x * dataset.Source.eastSpacingMetres;
                    float north = dataset.Source.minimumNorthMetres + z * dataset.Source.northSpacingMetres;
                    float original = BitConverter.ToSingle(bytes, (z * dataset.Source.columns + x) * sizeof(float));
                    Check(Mathf.Abs(dataset.SampleElevation(east, north) - original) < 0.01f,
                        "Smoothing changed a measured source node.");
                    Color weights = dataset.SampleMaterialWeights(east + 10, north + 10);
                    Check(Mathf.Abs(weights.r + weights.g + weights.b + weights.a - 1) < 0.00001f,
                        "Blended source material weights are not normalized.");
                }
        }

        private static void ValidateSourceResponses()
        {
            Type type = typeof(PublicTerrainDataset).Assembly.GetType("OceanViz3.PublicTerrainGrid", true);
            MethodInfo parse = type.GetMethod("ParseDepth");
            string csv = "latitude,longitude,elevation,interpolation_flag\ndegrees_north,degrees_east,m,\n";
            for (int y = 0; y < 3; y++)
                for (int x = 0; x < 3; x++)
                    csv += (54 + (y - 1) * 0.01).ToString(System.Globalization.CultureInfo.InvariantCulture) + "," +
                        (2 + (x - 1) * 0.01).ToString(System.Globalization.CultureInfo.InvariantCulture) + "," + (-10 - y * 3 - x) + ",1\n";
            object grid = parse.Invoke(null, new object[] { csv, 54.0, 2.0 });
            byte[] heights = (byte[])type.GetProperty("Heights").GetValue(grid);
            Check(BitConverter.ToSingle(heights, 0) == -10 && BitConverter.ToSingle(heights, 32) == -18,
                "Downloaded depth orientation or numeric values changed.");

            // The backup depth server (EMODnet Bathymetry WCS) sends the same grid as GML, north row first, without interpolation flags.
            string values = "";
            for (int j = 0; j < 3; j++)
            {
                for (int i = 0; i < 3; i++) values += (-10 - (2 - j) * 3 - i) + " ";
                values += "\n";
            }
            string coverage = "<?xml version=\"1.0\"?><gml:RectifiedGridCoverage xmlns:gml=\"http://www.opengis.net/gml/3.2\"><gml:domainSet><gml:RectifiedGrid>" +
                "<gml:limits><gml:GridEnvelope><gml:low>1 0</gml:low><gml:high>3 2</gml:high></gml:GridEnvelope></gml:limits>" +
                "<gml:origin><gml:Point><gml:pos>1.98 54.01</gml:pos></gml:Point></gml:origin>" +
                "<gml:offsetVector>0.01 0.0</gml:offsetVector><gml:offsetVector>0.0 -0.01</gml:offsetVector></gml:RectifiedGrid></gml:domainSet>" +
                "<gml:rangeSet><gml:DataBlock><tupleList>" + values + "</tupleList></gml:DataBlock></gml:rangeSet></gml:RectifiedGridCoverage>";
            MethodInfo parseCoverage = type.GetMethod("ParseDepthCoverage");
            object backupGrid = parseCoverage.Invoke(null, new object[] { coverage, 54.0, 2.0 });
            byte[] backupHeights = (byte[])type.GetProperty("Heights").GetValue(backupGrid);
            byte[] backupFlags = (byte[])type.GetProperty("Flags").GetValue(backupGrid);
            Check(backupHeights.SequenceEqual(heights), "The backup depth server's grid is not read in the same orientation as the main server's.");
            Check(backupFlags.All(flag => flag == 127), "The backup depth server has no interpolation flags; cells must be marked unknown.");
            bool serviceErrorRejected = false;
            try { parseCoverage.Invoke(null, new object[] { "<?xml version=\"1.0\"?><ows:ExceptionReport xmlns:ows=\"http://www.opengis.net/ows/2.0\"><ows:Exception><ows:ExceptionText>Could not locate coverage</ows:ExceptionText></ows:Exception></ows:ExceptionReport>", 54.0, 2.0 }); }
            catch (TargetInvocationException exception) when (exception.InnerException is InvalidDataException) { serviceErrorRejected = true; }
            Check(serviceErrorRejected, "A backup depth server error answer was accepted as depth.");
            string ring = "[[1.98,53.98],[2.02,53.98],[2.02,54.02],[1.98,54.02],[1.98,53.98]]";
            string hole = "[[1.998,53.998],[2.002,53.998],[2.002,54.002],[1.998,54.002],[1.998,53.998]]";
            JObject feature = new JObject {
                ["type"] = "Feature", ["properties"] = new JObject { ["folk_5cl_txt"] = "2. Sand" },
                ["geometry"] = new JObject { ["type"] = "Polygon", ["coordinates"] = JArray.Parse("[" + ring + "," + hole + "]") }
            };
            JObject collection = new JObject { ["type"] = "FeatureCollection", ["features"] = new JArray(feature) };
            Action read = () => {
                IEnumerator routine = (IEnumerator)type.GetMethod("ReadSubstrate").Invoke(grid, new object[] { collection.ToString() });
                try { while (routine.MoveNext()) { } }
                finally { (routine as IDisposable)?.Dispose(); }
            };
            read();
            byte[] classes = (byte[])type.GetProperty("Classes").GetValue(grid);
            Check(classes[0] == 2 && classes[4] == 0, "Polygon holes were filled with invented substrate.");
            JObject conflicting = (JObject)feature.DeepClone();
            conflicting["properties"]["folk_5cl_txt"] = "3. Coarse-grained sediment";
            conflicting["geometry"]["coordinates"] = JArray.Parse("[" + ring + "]");
            ((JArray)collection["features"]).Add(conflicting);
            read();
            Check(classes[0] == 6 && classes[4] == 3, "Conflicting maps or polygon holes were silently overwritten.");
            JObject restricted = (JObject)feature.DeepClone();
            restricted["properties"]["folk_5cl_txt"] = "9. Restricted data";
            ((JArray)collection["features"]).Add(restricted);
            read();
            Check(classes[0] == 9 && classes[4] == 3, "Restricted material data must be preserved only where its polygon applies.");
            restricted["properties"]["folk_5cl_txt"] = "6. No data at this level";
            read();
            Check(classes[0] == 6 && classes[4] == 3, "A no-data polygon must not invent a material or replace other classifications.");
            bool rejected = false;
            try { parse.Invoke(null, new object[] { csv + "54,2,-9,1\n", 54.0, 2.0 }); }
            catch (TargetInvocationException exception) when (exception.InnerException is InvalidDataException) { rejected = true; }
            Check(rejected, "An incomplete/duplicated source grid was accepted.");
        }

        // Every first and second lithology value in the EMODnet Geology pre-Quaternary lithology map (bgr:pre_quaternary_lithology).
        private static readonly string[] LithologyLegend =
        {
            "compound material", "sedimentary material", "clastic sedimentary material", "clastic sediment", "sand", "silt", "mud", "clay",
            "gravel", "ooze", "biogenic sediment", "iron rich sedimentary material", "pyroclastic material", "carbonate",
            "non-clastic siliceous sedimentary rock", "biogenic silica sedimentary rock",
            "clastic sedimentary rock", "diamictite", "conglomerate", "breccia", "siltstone", "arenit", "wacke", "mudstone", "shale", "sandstone",
            "claystone", "coal", "calcareous carbonate sedimentary material", "calcareous carbonate sediment",
            "impure calcareous carbonate sediment", "calcareous carbonate sedimentary rock", "impure limestone", "limestone", "chalk",
            "carbonate sediment", "dolomitic sediment", "impure carbonate sediment", "carbonate sedimentary rock", "carbonate mudstone",
            "carbonate wackestone", "grainstone", "boundstone", "dolomite", "impure dolomite", "evaporite", "impure carbonate sedimentary rock",
            "rock salt", "gypsum or anhydrite", "rock", "sedimentary rock", "carbonate rich mudstone", "organic bearing mudstone", "tuffite",
            "silicate mudstone", "metamorphic rock", "gneiss", "orthogneiss", "granulite",
            "paragneiss", "phyllite", "schist", "mica schist", "slate", "serpentinite", "quartzite", "amphibolite", "marble", "migmatite",
            "gravel size sediment", "mud size sediment", "ash tuff, lapillistone, and lapilli tuff", "igneous material", "pyroclastic rock",
            "tuff-breccia, agglomerate, or pyroclastic breccia", "acidic igneous material", "acidic igneous rock", "granitoid", "granite",
            "monzogranite", "tonalite", "granodiorite", "granodiorite-diorite group", "rhyolite", "dacite", "basic igneous rock",
            "gabbroic rock", "gabbro", "basalt", "tholeiitic basalt", "basanite", "igneous rock", "doleritic rock", "fine grained igneous rock",
            "andesite", "phonolite", "trachytic rock", "trachyte", "intermediate composition igneous rock", "diorite", "quartz diorite",
            "monzodiorite", "phaneritic igneous rock", "aplite", "pegmatite", "anorthosite", "syenite", "monzonite", "peridotite", "porphyry",
            "pyroxenite", "ultrabasic igneous rock", "ultramafic igneous rock", "meta-granite group", "n/a"
        };

        /// <summary>Offline checks of the geology answer parser, the rock family table, the gap handling and the bundled presets.</summary>
        private static void ValidateSeabedGeology()
        {
            // An unknown map term logs a warning; the map's terms must be covered completely, so any warning here is a failure.
            int rockTerms = 0;
            foreach (string term in LithologyLegend)
            {
                LogAssert(() => { if (SeabedGeologyLookup.TryClassify(term, out _)) rockTerms++; },
                    "The rock family table does not cover the map term '" + term + "'.");
            }
            Check(rockTerms == 85, "The number of map terms that name a rock family changed: " + rockTerms);
            Check(Classified("granite") == SeabedRockType.Granite && Classified("Gneiss") == SeabedRockType.Granite &&
                Classified("tholeiitic basalt") == SeabedRockType.Basalt && Classified("chalk") == SeabedRockType.Limestone &&
                Classified("sandstone") == SeabedRockType.Sandstone && Classified("carbonate rich mudstone") == SeabedRockType.Mudstone,
                "A lithology term maps to the wrong rock family.");
            List<SeabedGeologyMapEntry> none = new List<SeabedGeologyMapEntry>();

            // Features as the service returns them; where maps overlap the most detailed one wins.
            string overlapping = "{\"type\":\"FeatureCollection\",\"features\":[" +
                "{\"type\":\"Feature\",\"geometry\":null,\"properties\":{\"lithology1\":\"sandstone\",\"lithology2\":\"claystone\",\"nation\":\"Portugal\",\"scale\":2000000,\"copyright\":\"LNEG\",\"reference\":\"Map A\"}}," +
                "{\"type\":\"Feature\",\"geometry\":null,\"properties\":{\"lithology1\":\"chalk\",\"lithology2\":null,\"nation\":\"United Kingdom\",\"scale\":250000,\"copyright\":\"BGS\",\"reference\":\"Map B\"}}]}";
            SeabedGeology geology = SeabedGeologyLookup.Interpret(SeabedGeologyLookup.ParseEntries(overlapping), none, 0);
            Check(geology.status == SeabedGeologyStatus.Mapped && geology.rockType == SeabedRockType.Limestone && geology.rockLithology == "chalk" &&
                geology.atPoint.lithology2 == "" && geology.atPoint.nation == "United Kingdom" && geology.atPoint.mapScale == 250000 &&
                geology.atPoint.reference == "Map B", "The most detailed overlapping geology map was not used, or its fields were misread.");
            Check(geology.Describe().StartsWith("Mapped seabed rock: chalk") && geology.Describe().Contains("Limestone & Chalk"),
                "A mapped rock is not named to the user.");

            // A vague or loose first term with a rock as second term is still a real map answer.
            geology = SeabedGeologyLookup.Interpret(Entries(Entry("rock", "sandstone", 250000)), none, 0);
            Check(geology.status == SeabedGeologyStatus.Mapped && geology.rockType == SeabedRockType.Sandstone && geology.rockLithology == "sandstone" &&
                geology.Describe().Contains("listed after 'rock'"), "A rock named as second lithology was not used, or not explained.");

            // Nothing usable at the point: the most detailed nearby map entry naming a rock gives an estimate.
            List<SeabedGeologyMapEntry> nearby = Entries(Entry("sand", "", 100000), Entry("granite", "", 1000000), Entry("rock", "limestone", 250000));
            geology = SeabedGeologyLookup.Interpret(Entries(Entry("n/a", "", 5000000)), nearby, 5);
            Check(geology.status == SeabedGeologyStatus.Estimated && geology.rockType == SeabedRockType.Limestone && geology.UsesMappedRock &&
                geology.Describe().StartsWith("Estimate:") && geology.Describe().Contains("within about 5 km") &&
                geology.Describe().Contains("names no specific rock here ('n/a')"), "A nearby mapped rock was not used as a labelled estimate.");
            geology = SeabedGeologyLookup.Interpret(none, nearby, 2);
            Check(geology.status == SeabedGeologyStatus.Estimated && geology.Describe().Contains("has no entry here"),
                "An unmapped point with a nearby rock must be an estimate.");

            // Round trip through the saved answer format keeps the estimate.
            SeabedGeology saved = JsonUtility.FromJson<SeabedGeology>(JsonUtility.ToJson(geology));
            SeabedGeologyLookup.Classify(saved);
            Check(saved.status == SeabedGeologyStatus.Estimated && saved.rockType == SeabedRockType.Limestone && saved.nearbyWithinKm == 2 &&
                saved.schemaVersion == SeabedGeology.CurrentSchemaVersion, "A saved estimate does not read back unchanged.");

            // Nothing usable nearby either: Generic rock, and the reason says whether the map shows loose sediment.
            geology = SeabedGeologyLookup.Interpret(Entries(Entry("clay", "silt", 1000000)), none, 0);
            Check(geology.status == SeabedGeologyStatus.Unspecific && geology.rockType == SeabedRockType.Generic && !geology.UsesMappedRock &&
                geology.Describe().StartsWith("No mapped rock:") && geology.Describe().Contains("loose sediment ('clay')") &&
                geology.Describe().Contains("Generic rock"), "Loose sediment without nearby rock must fall back to Generic rock and say why.");
            foreach (string unspecific in new[] { "n/a", "sedimentary rock", "Null" })
            {
                geology = SeabedGeologyLookup.Interpret(Entries(Entry(unspecific, "", 1000000)), none, 0);
                Check(geology.status == SeabedGeologyStatus.Unspecific && geology.rockType == SeabedRockType.Generic &&
                    geology.Describe().Contains("names no specific rock"), "An unspecific map term must fall back to Generic rock and say so: " + unspecific);
            }
            geology = SeabedGeologyLookup.Interpret(SeabedGeologyLookup.ParseEntries("{\"type\":\"FeatureCollection\",\"features\":[]}"), none, 0);
            Check(geology.status == SeabedGeologyStatus.NotMapped && geology.rockType == SeabedRockType.Generic &&
                geology.Describe().Contains("has no entry here") && geology.Describe().Contains("Generic rock"),
                "A point without mapped geology must fall back to Generic rock and say so.");
            bool rejected = false;
            try { SeabedGeologyLookup.ParseEntries("<?xml version=\"1.0\"?><ows:ExceptionReport><ows:Exception exceptionCode=\"InvalidParameterValue\"/></ows:ExceptionReport>"); }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected, "A service error answer was accepted as geology.");

            foreach (PublicTerrainPlace place in PublicTerrainPlaces.All)
            {
                Check(SeabedGeologyLookup.TryGetKnown(place.latitude, place.longitude, out SeabedGeology bundled) &&
                    HasBundledGeology(place), "A bundled place has no bundled seabed geology for offline use: " + place.displayName);
                Check(bundled.status != SeabedGeologyStatus.NotQueried && bundled.status != SeabedGeologyStatus.Unavailable &&
                    !string.IsNullOrWhiteSpace(bundled.sourceUrl) && !string.IsNullOrWhiteSpace(bundled.retrievedUtc),
                    "Bundled seabed geology must be a recorded service answer: " + place.displayName);
            }
            Check(SeabedGeologyLookup.TryGetKnown(43.65, -1.62, out SeabedGeology capbreton) && capbreton.rockType == SeabedRockType.Mudstone,
                "Capbreton's bundled seabed geology changed.");
            Check(SeabedGeologyLookup.TryGetKnown(43.654, -1.616, out SeabedGeology nearbyPoint) && nearbyPoint == capbreton,
                "Points within the same 0.01 degree cell must share one geology answer.");

            ProceduralLocationRequest request = new ProceduralLocationRequest { turbidityPaletteIdentifier = "mediterranean" };
            Check(request.rockTypeAutomatic && request.rockType == SeabedRockType.Generic && request.TryValidate(out _),
                "Rock type must default to automatic, starting from Generic rock.");
            request.rockType = (SeabedRockType)99;
            Check(!request.TryValidate(out _), "An undefined rock type was accepted.");
        }

        private static SeabedGeologyMapEntry Entry(string lithology1, string lithology2, double mapScale)
        {
            string json = "{\"features\":[{\"properties\":{\"lithology1\":\"" + lithology1 + "\",\"lithology2\":\"" + lithology2 +
                "\",\"nation\":\"Test\",\"scale\":" + mapScale.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}}]}";
            return SeabedGeologyLookup.ParseEntries(json)[0];
        }

        private static List<SeabedGeologyMapEntry> Entries(params SeabedGeologyMapEntry[] entries)
        {
            return new List<SeabedGeologyMapEntry>(entries);
        }

        private static SeabedRockType Classified(string term)
        {
            Check(SeabedGeologyLookup.TryClassify(term, out SeabedRockType rockType), "No rock family for '" + term + "'.");
            return rockType;
        }

        private static bool HasBundledGeology(PublicTerrainPlace place)
        {
            return File.Exists(SeabedGeologyLookup.BundledPath(place));
        }

        /// <summary>
        /// Asks the geology service for every bundled place and writes the answers next to their grids, so the
        /// presets show their mapped rock offline. Fails without writing a file when the service is unreachable.
        /// </summary>
        [MenuItem("Tools/OceanViz/Refresh Bundled Seabed Geology")]
        public static void RefreshBundledSeabedGeology()
        {
            List<SeabedGeology> answers = new List<SeabedGeology>();
            foreach (PublicTerrainPlace place in PublicTerrainPlaces.All)
            {
                SeabedGeology geology = null;
                IEnumerator lookup = new SeabedGeologyLookup().Resolve(place.latitude, place.longitude, _ => { }, result => geology = result, true);
                try { while (lookup.MoveNext()) System.Threading.Thread.Sleep(20); }
                finally { (lookup as IDisposable)?.Dispose(); }
                if (geology.status == SeabedGeologyStatus.Unavailable)
                    throw new IOException("Cannot refresh the bundled seabed geology for " + place.displayName + ": " + geology.failure + " No file was changed.");
                answers.Add(geology);
            }
            for (int index = 0; index < answers.Count; index++)
            {
                PublicTerrainPlace place = PublicTerrainPlaces.All[index];
                File.WriteAllText(SeabedGeologyLookup.BundledPath(place), JsonUtility.ToJson(answers[index], true));
                Debug.Log("[PublicTerrainValidation] " + place.displayName + ": " + answers[index].Describe());
            }
            AssetDatabase.Refresh();
        }

        /// <summary>Runs an action and fails if it logs a warning or error.</summary>
        private static void LogAssert(Action action, string message)
        {
            bool logged = false;
            Application.LogCallback watch = (_, __, type) => { if (type != LogType.Log) logged = true; };
            Application.logMessageReceived += watch;
            try { action(); }
            finally { Application.logMessageReceived -= watch; }
            Check(!logged, message);
        }

        private static float SampledRelief(PublicTerrainDataset dataset, Vector2 centre, float size)
        {
            float minimum = float.PositiveInfinity;
            float maximum = float.NegativeInfinity;
            for (int z = 0; z <= 32; z++)
                for (int x = 0; x <= 32; x++)
                {
                    float height = dataset.SampleElevation(centre.x - size * 0.5f + x * size / 32,
                        centre.y - size * 0.5f + z * size / 32);
                    minimum = Mathf.Min(minimum, height);
                    maximum = Mathf.Max(maximum, height);
                }
            return maximum - minimum;
        }

        private static void Check(bool valid, string message)
        {
            if (!valid) throw new InvalidOperationException(message);
        }
    }
}
