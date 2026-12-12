using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEditor;
using UnityEngine;

namespace OceanViz3.Editor
{
    /// <summary>
    /// End-to-end Play Mode check of generated fish habitats: generates each terrain shape and verifies every generated
    /// boid bound stays inside the camera area plus margin and clears the terrain; that each habitat tiles its water
    /// evenly with boxes of its own size (one cell width, edge cells within half a box of it, stacked boxes about its
    /// box height); and that its boxes cover the water it allows over the camera area without large gaps. It checks
    /// the reason for a habitat a shallow seabed cannot offer, that a 150 m flat stacks Coastal Zone from the seabed to
    /// the surface and offers Deep Water, and that Near Bottom and the lowest Coastal Zone boxes hug a steep canyon. It
    /// then spawns real dynamic groups and verifies that only schools within culling range of the camera hold boids,
    /// with their full population, and no boid goes below the seabed while the groups carry over between regenerated
    /// locations. Start Play Mode from Main.unity first. The result is written to
    /// Library/ProceduralBoidHabitatsPlayModeValidation.txt.
    /// </summary>
    public static class ProceduralBoidHabitatsPlayModeValidation
    {
        private const string ResultPath = "Library/ProceduralBoidHabitatsPlayModeValidation.txt";
        private const int Population = 15;
        private const double SimulationSeconds = 8.0;
        // Share of a habitat's allowed water over the camera area its boxes must cover. On a flat seabed nearly all of
        // it is covered, less in shallow water and for thin seabed layers, where the seabed's small bumps take a larger
        // share of a column only a few metres tall (a cell's floor must clear the highest bump under it, and wider
        // cells hold higher bumps). On slopes, canyons and shores it drops further: the floor must clear the highest
        // seabed point under the cell, and beside a shore the beach's. Habitats with huge boxes (whales, Megalodon)
        // need the whole 192 m area deep enough, which uneven ground rarely offers, so there they may not appear.
        private const float FlatStackedCover = 0.7f;
        private const float FlatLayerCover = 0.55f;
        private const float VariedStackedCover = 0.2f;
        private const float VariedLayerCover = 0.1f;
        private const float HugeBoxVariedCover = 0.02f;
        private const float HugeBoxWidth = 128.0f;
        private static readonly string[] SpawnedSpecies =
            { "Red Mullet", "Common Bottlenose Dolphin", "European Pilchard", "Shrimp", "European Anchovy", "Green Crab" };

        private static readonly Stack<IEnumerator> running = new Stack<IEnumerator>();
        public static string Status { get; private set; } = "Idle";
        public static string Result { get; private set; } = string.Empty;

        [MenuItem("Tools/OceanViz/Validate Procedural Boid Habitats In Play Mode")]
        public static void Run()
        {
            if (!EditorApplication.isPlaying) throw new InvalidOperationException("Enter Play Mode from Main.unity before running this validation.");
            if (running.Count > 0) throw new InvalidOperationException("Procedural boid habitat validation is already running.");
            Status = "Running";
            Result = string.Empty;
            File.WriteAllText(ResultPath, Status);
            running.Push(Validate());
            EditorApplication.update += Tick;
        }

        private static void Tick()
        {
            try
            {
                if (!EditorApplication.isPlaying) throw new InvalidOperationException("Play Mode ended during validation.");
                while (running.Count > 0)
                {
                    IEnumerator step = running.Peek();
                    if (!step.MoveNext())
                    {
                        running.Pop();
                        continue;
                    }
                    if (step.Current is IEnumerator nested)
                    {
                        running.Push(nested);
                        continue;
                    }
                    return;
                }
                Status = "Passed";
                Debug.Log("[ProceduralBoidHabitatsPlayModeValidation] " + Result);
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
            running.Clear();
            File.WriteAllText(ResultPath, Status + "\n" + Result);
        }

        private static IEnumerator Validate()
        {
            MainScene mainScene = UnityEngine.Object.FindFirstObjectByType<MainScene>();
            Require(mainScene != null, "Main.unity must be playing.");
            yield return WaitUntil(() => MainScene.IsReady && mainScene.currentLocationScript != null, 120.0, "the first location to load");
            if (!mainScene.currentLocationScript.IsProcedural)
            {
                mainScene.SwitchProceduralLocation();
                yield return WaitUntil(() => !MainScene.IsReady, 30.0, "the procedural location to start loading");
                yield return WaitUntil(() => MainScene.IsReady && mainScene.currentLocationScript != null &&
                                             mainScene.currentLocationScript.IsProcedural, 300.0, "the procedural starter location");
                yield return null;
            }

            StringBuilder report = new StringBuilder();
            yield return Generate(mainScene, ProceduralTerrainShape.Flat, 8.0f);
            report.Append("Flat 8 m: ").Append(ValidateBounds(false)).Append(' ');
            string deepReason = mainScene.currentLocationScript.GetBoidHabitatUnavailableReason("Deepwater Zone");
            Require(!mainScene.currentLocationScript.GetAvailableBoidHabitatNames().Contains("Deepwater Zone"),
                "An 8 m seabed must not offer Deepwater Zone.");
            Require(deepReason.Contains("too shallow"), "Deepwater Zone on an 8 m seabed must explain it is too shallow, got: " + deepReason);
            report.Append("Deepwater Zone reason: ").Append(deepReason).Append(". ");

            yield return Generate(mainScene, ProceduralTerrainShape.Flat, 150.0f);
            report.Append("Flat 150 m: ").Append(ValidateBounds(false)).Append(' ');
            report.Append(ValidateDeepLayers()).Append(' ');

            yield return Generate(mainScene, ProceduralTerrainShape.Flat, 30.0f);
            report.Append("Flat 30 m: ").Append(ValidateBounds(false)).Append(' ');
            List<DynamicEntitiesGroup> groups = new List<DynamicEntitiesGroup>();
            foreach (string species in SpawnedSpecies)
            {
                mainScene.simulationModeManager.SpawnDynamicPreset(species, species);
                DynamicEntitiesGroup group = null;
                yield return WaitUntil(() =>
                {
                    group = mainScene.simulationModeManager.dynamicEntitiesGroups.Find(g => g != null && g.name == species);
                    return group != null && group.IsReady && MainScene.IsReady;
                }, 120.0, species + " to load");
                group.SetPopulationAndUpdateGUIState(Population);
                groups.Add(group);
            }
            yield return ValidateBoids(report, groups);

            yield return Generate(mainScene, ProceduralTerrainShape.Slope, 25.0f);
            report.Append("Slope 25 m: ").Append(ValidateBounds(true)).Append(' ');
            yield return ValidateBoids(report, groups);

            yield return Generate(mainScene, ProceduralTerrainShape.Canyon, 40.0f);
            report.Append("Canyon 40 m: ").Append(ValidateBounds(true)).Append(' ');
            yield return ValidateBoids(report, groups);

            yield return Generate(mainScene, ProceduralTerrainShape.Canyon, 120.0f);
            report.Append("Canyon 120 m: ").Append(ValidateBounds(true)).Append(' ').Append(ValidateFloorHeights()).Append(' ');
            yield return ValidateBoids(report, groups);

            yield return Generate(mainScene, ProceduralTerrainShape.Shore, 25.0f);
            report.Append("Shore 25 m: ").Append(ValidateBounds(true)).Append(' ');
            yield return ValidateBoids(report, groups);

            foreach (DynamicEntitiesGroup group in groups)
            {
                group.DeleteGroup();
            }
            Result = "Passed: " + report;
        }

        private static IEnumerator Generate(MainScene mainScene, ProceduralTerrainShape shape, float depth)
        {
            ProceduralLocationRequest request = new ProceduralLocationRequest
            {
                turbidityPaletteIdentifier = "mediterranean",
                terrainShape = shape,
                depth = depth,
                slopeSteepness = 20.0f
            };
            mainScene.GenerateProceduralLocation(request);
            yield return WaitUntil(() => !MainScene.IsReady, 30.0, shape + " generation to start");
            yield return WaitUntil(() => MainScene.IsReady, 900.0, shape + " generation to finish");
            Require(mainScene.currentLocationScript != null && mainScene.currentLocationScript.IsProcedural, "The procedural location must be active.");
            yield return null;
        }

        // Checks every box (camera area plus margin, terrain clearance), then per habitat: an even grid at the
        // habitat's box size, and how much of the water the habitat allows above the camera area its boxes cover,
        // with no large gap between them.
        private static string ValidateBounds(bool unevenSeabed)
        {
            Dictionary<string, List<BoxCollider>> habitats = new Dictionary<string, List<BoxCollider>>();
            float limit = ProceduralBoidHabitats.RegionHalfSize + 0.05f;
            float smallestClearance = float.PositiveInfinity;
            foreach (GameObject boundsObject in GameObject.FindGameObjectsWithTag("BoidBounds"))
            {
                BoidBounds bounds = boundsObject.GetComponent<BoidBounds>();
                Require(bounds != null, boundsObject.name + " has no BoidBounds.");
                Bounds box = boundsObject.GetComponent<Collider>().bounds;
                Require(box.size.x > 0.0f && box.size.y > 0.0f, boundsObject.name + " is empty.");
                BoxCollider collider = (BoxCollider)boundsObject.GetComponent<Collider>();
                for (int corner = 0; corner < 4; corner++)
                {
                    Vector3 local = new Vector3(collider.size.x * ((corner & 1) - 0.5f), -collider.size.y * 0.5f, collider.size.z * ((corner >> 1) - 0.5f));
                    Vector3 point = collider.transform.TransformPoint(collider.center + local);
                    Require(Mathf.Abs(point.x) <= limit && Mathf.Abs(point.z) <= limit,
                        boundsObject.name + " leaves the camera area plus margin at " + point);
                }
                float clearance = FloorClearance(collider);
                Require(clearance > -0.05f, boundsObject.name + " intersects the terrain by " + (-clearance).ToString("F2") + " m.");
                smallestClearance = Mathf.Min(smallestClearance, clearance);
                if (!habitats.TryGetValue(bounds.HabitatName, out List<BoxCollider> boxes))
                {
                    boxes = new List<BoxCollider>();
                    habitats[bounds.HabitatName] = boxes;
                }
                boxes.Add(collider);
            }

            StringBuilder summary = new StringBuilder();
            foreach (KeyValuePair<string, List<BoxCollider>> habitat in habitats)
            {
                float minimumCover = MinimumCover(habitat.Key, unevenSeabed);
                summary.Append(habitat.Key).Append(' ').Append(habitat.Value.Count).Append(" boxes ")
                    .Append(ValidateGrid(habitat.Key, habitat.Value)).Append(' ')
                    .Append(ValidateCover(habitat.Key, habitat.Value, minimumCover)).Append("; ");
            }
            Require(habitats.ContainsKey("Coastal Zone"), "Every generated shape must offer Coastal Zone.");
            Require(habitats.ContainsKey("Near Bottom"), "Every generated shape must offer Near Bottom.");
            summary.Append("lowest terrain clearance ").Append(smallestClearance.ToString("F2")).Append(" m.");
            return summary.ToString();
        }

        private static float MinimumCover(string habitat, bool unevenSeabed)
        {
            bool stacked = ProceduralBoidHabitats.IsStacked(habitat);
            if (!unevenSeabed)
            {
                if (stacked) return FlatStackedCover;
                return FlatLayerCover;
            }
            if (ProceduralBoidHabitats.GetBoxWidth(habitat) >= HugeBoxWidth) return HugeBoxVariedCover;
            if (stacked) return VariedStackedCover;
            return VariedLayerCover;
        }

        // The habitat's boxes must tile its area at its box width seen from above: cells away from the area's edges
        // exactly that wide, edge cells within half a box of it. Stacked boxes must be about the habitat's box height:
        // in a column of several, from 0.6 to 2.3 times it (whole layers per column, plus the small overlaps of a
        // tilted stack); a lone box, where shallow water leaves room for one, at most 1.5 times it.
        private static string ValidateGrid(string habitat, List<BoxCollider> boxes)
        {
            float boxWidth = ProceduralBoidHabitats.GetBoxWidth(habitat);
            float edge = ProceduralBoidHabitats.RegionHalfSize - 0.05f;
            int edgeCells = 0;
            Dictionary<Vector2Int, List<float>> columns = new Dictionary<Vector2Int, List<float>>();
            foreach (BoxCollider box in boxes)
            {
                Transform transform = box.transform;
                Vector3 floorCentre = transform.TransformPoint(box.center - new Vector3(0.0f, box.size.y * 0.5f, 0.0f));
                float widthX = box.size.x * transform.right.x;
                float widthZ = box.size.z * transform.forward.z + box.size.x * Mathf.Abs(transform.right.z);
                bool edgeX = Mathf.Abs(floorCentre.x) + widthX * 0.5f > edge;
                bool edgeZ = Mathf.Abs(floorCentre.z) + widthZ * 0.5f > edge;
                if (edgeX || edgeZ) edgeCells++;
                RequireCellWidth(habitat, widthX, boxWidth, edgeX);
                RequireCellWidth(habitat, widthZ, boxWidth, edgeZ);
                // Boxes stacked in one cell have their floor centres straight above each other.
                Vector2Int column = new Vector2Int(Mathf.RoundToInt(floorCentre.x), Mathf.RoundToInt(floorCentre.z));
                if (!columns.TryGetValue(column, out List<float> heights))
                {
                    heights = new List<float>();
                    columns[column] = heights;
                }
                heights.Add(box.size.y / transform.up.y);
            }
            string grid = columns.Count + " cells of " + boxWidth.ToString("0") + " m (" + edgeCells + " boxes at the edges)";
            if (!ProceduralBoidHabitats.IsStacked(habitat))
            {
                return grid;
            }

            float boxHeight = ProceduralBoidHabitats.GetBoxHeight(habitat);
            float lowest = float.PositiveInfinity;
            float highest = 0.0f;
            foreach (List<float> heights in columns.Values)
            {
                foreach (float height in heights)
                {
                    if (heights.Count == 1)
                    {
                        Require(height <= boxHeight * 1.5f + 0.01f, habitat + " has a lone box " + height.ToString("F1") + " m tall, over 1.5 times its box height.");
                        continue;
                    }
                    Require(height >= boxHeight * 0.6f - 0.01f && height <= boxHeight * 2.3f + 0.01f, habitat + " has a stacked box " +
                            height.ToString("F1") + " m tall for a box height of " + boxHeight.ToString("F0") + " m.");
                    lowest = Mathf.Min(lowest, height);
                    highest = Mathf.Max(highest, height);
                }
            }
            if (float.IsPositiveInfinity(lowest))
            {
                return grid + ", one box per column";
            }
            return grid + ", stacked boxes " + lowest.ToString("F0") + "-" + highest.ToString("F0") + " m tall";
        }

        private static void RequireCellWidth(string habitat, float width, float boxWidth, bool atEdge)
        {
            if (atEdge)
            {
                Require(width >= boxWidth * 0.5f - 0.05f && width <= boxWidth * 1.5f + 0.05f, habitat + " has an edge cell " +
                        width.ToString("F1") + " m wide for a box width of " + boxWidth.ToString("F0") + " m.");
                return;
            }
            Require(Mathf.Abs(width - boxWidth) <= 0.05f, habitat + " has a cell " + width.ToString("F1") + " m wide for a box width of " +
                    boxWidth.ToString("F0") + " m.");
        }

        // Samples the water the habitat allows over the camera area every 4 m across and 1 m up. The share of it inside
        // the habitat's boxes must reach the minimum, and at most 5% of it may lie in uncovered runs between covered
        // points of one column: the boxes fill the water evenly instead of leaving layers of it empty. Tilted stacks
        // leave thin strips near their cells' edges, where a box's leaning side misses part of a column.
        private static string ValidateCover(string habitat, List<BoxCollider> boxes, float minimumCover)
        {
            int count = boxes.Count;
            Matrix4x4[] worldToBox = new Matrix4x4[count];
            Vector3[] halfSizes = new Vector3[count];
            for (int i = 0; i < count; i++)
            {
                worldToBox[i] = boxes[i].transform.worldToLocalMatrix;
                halfSizes[i] = boxes[i].size * 0.5f + new Vector3(0.01f, 0.01f, 0.01f);
            }
            int samples = 0;
            int covered = 0;
            float gapMetres = 0.0f;
            float largestGap = 0.0f;
            const float verticalStep = 1.0f;
            for (float z = -62.0f; z <= 62.0f; z += 4.0f)
            {
                for (float x = -62.0f; x <= 62.0f; x += 4.0f)
                {
                    if (!ProceduralBoidHabitats.TryGetAllowedWater(habitat, SampleTerrainHeight(x, z), out float bottom, out float top)) continue;
                    float lastCovered = float.NaN;
                    float columnGap = 0.0f;
                    for (float y = bottom + verticalStep * 0.5f; y < top; y += verticalStep)
                    {
                        samples++;
                        Vector3 point = new Vector3(x, y, z);
                        bool inside = false;
                        for (int i = 0; i < count && !inside; i++)
                        {
                            Vector3 local = worldToBox[i].MultiplyPoint3x4(point) - boxes[i].center;
                            inside = Mathf.Abs(local.x) <= halfSizes[i].x && Mathf.Abs(local.y) <= halfSizes[i].y &&
                                     Mathf.Abs(local.z) <= halfSizes[i].z;
                        }
                        if (!inside) continue;
                        covered++;
                        if (!float.IsNaN(lastCovered))
                        {
                            float gap = y - lastCovered - verticalStep;
                            columnGap = Mathf.Max(columnGap, gap);
                            gapMetres += gap;
                        }
                        lastCovered = y;
                    }
                    largestGap = Mathf.Max(largestGap, columnGap);
                }
            }
            if (samples == 0)
            {
                return "(no allowed water in the camera area)";
            }
            float share = (float)covered / samples;
            Require(share >= minimumCover, habitat + " boxes cover only " + (share * 100.0f).ToString("F0") + "% of its water in the camera area, needs " +
                    (minimumCover * 100.0f).ToString("F0") + "%.");
            float gapShare = gapMetres / verticalStep / samples;
            Require(gapShare <= 0.05f, habitat + " leaves " + (gapShare * 100.0f).ToString("F0") + "% of its water in gaps between its boxes (largest " +
                    largestGap.ToString("F0") + " m).");
            return "covering " + (share * 100.0f).ToString("F0") + "%, " + (gapShare * 100.0f).ToString("F1") + "% in gaps between boxes (largest " +
                   largestGap.ToString("F0") + " m)";
        }

        // Smallest height of the box's floor above the terrain, sampled across the floor, so tilted boxes count too.
        private static float FloorClearance(BoxCollider collider)
        {
            Transform transform = collider.transform;
            Vector3 half = collider.size * 0.5f;
            float smallest = float.PositiveInfinity;
            for (float v = -half.z; v <= half.z + 0.001f; v += 0.5f)
            {
                for (float u = -half.x; u <= half.x + 0.001f; u += 0.5f)
                {
                    Vector3 point = transform.TransformPoint(collider.center + new Vector3(u, -half.y, v));
                    if (Mathf.Abs(point.x) > ProceduralBoidHabitats.RegionHalfSize || Mathf.Abs(point.z) > ProceduralBoidHabitats.RegionHalfSize) continue;
                    smallest = Mathf.Min(smallest, point.y - SampleTerrainHeight(point.x, point.z));
                }
            }
            return smallest;
        }

        // On a steep canyon, Near Bottom boxes and the lowest Coastal Zone boxes must tilt with the slope rather than
        // float above its low side. Coastal Zone's 64 m cells span the canyon's floor and walls, so they float about
        // 13 m above the seabed there.
        private static string ValidateFloorHeights()
        {
            return ValidateFloorHeight("Near Bottom", 4.0f, float.PositiveInfinity, 0) + " " +
                   ValidateFloorHeight("Coastal Zone", 15.0f, 40.0f, 50);
        }

        // Samples the camera area every 4 m; where the habitat has a box with its floor within bandHeight of the
        // seabed, measures how far the lowest floor sits above the seabed. The average must stay under the limit and
        // such boxes must cover at least the given share of the camera area. Higher boxes, such as upper layers of a
        // stack, are not counted.
        private static string ValidateFloorHeight(string habitat, float averageLimit, float bandHeight, int minimumCoverPercent)
        {
            List<BoxCollider> boxes = new List<BoxCollider>();
            foreach (GameObject boundsObject in GameObject.FindGameObjectsWithTag("BoidBounds"))
            {
                if (boundsObject.GetComponent<BoidBounds>().HabitatName == habitat)
                {
                    boxes.Add((BoxCollider)boundsObject.GetComponent<Collider>());
                }
            }
            float total = 0.0f;
            int covered = 0;
            int points = 0;
            for (float z = -62.0f; z <= 62.0f; z += 4.0f)
            {
                for (float x = -62.0f; x <= 62.0f; x += 4.0f)
                {
                    points++;
                    float lowestFloor = float.PositiveInfinity;
                    foreach (BoxCollider box in boxes)
                    {
                        Transform transform = box.transform;
                        Vector3 floorCentre = transform.TransformPoint(box.center - new Vector3(0.0f, box.size.y * 0.5f, 0.0f));
                        Vector3 up = transform.up;
                        float floorY = floorCentre.y - (up.x * (x - floorCentre.x) + up.z * (z - floorCentre.z)) / up.y;
                        Vector3 local = transform.InverseTransformPoint(new Vector3(x, floorY, z)) - box.center;
                        if (Mathf.Abs(local.x) > box.size.x * 0.5f || Mathf.Abs(local.z) > box.size.z * 0.5f) continue;
                        lowestFloor = Mathf.Min(lowestFloor, floorY);
                    }
                    if (float.IsPositiveInfinity(lowestFloor)) continue;
                    float height = lowestFloor - SampleTerrainHeight(x, z);
                    if (height > bandHeight) continue;
                    total += height;
                    covered++;
                }
            }
            Require(covered > 0, habitat + " must cover part of the camera area.");
            float average = total / covered;
            int coverPercent = 100 * covered / points;
            Require(coverPercent >= minimumCoverPercent, habitat + " seabed boxes cover only " + coverPercent + "% of the camera area.");
            Require(average < averageLimit, habitat + " floors float " + average.ToString("F1") + " m above the seabed on average.");
            return habitat + " floor " + average.ToString("F1") + " m above the seabed on average over " + coverPercent + "% of the camera area.";
        }

        // On a 150 m flat the Coastal Zone boxes over the centre must stack from just above the seabed to just below
        // the surface, so open-water schools are found at any depth, and Deep Water must be offered.
        private static string ValidateDeepLayers()
        {
            float seabed = SampleTerrainHeight(1.0f, 1.0f);
            float lowestBottom = float.PositiveInfinity;
            float highestTop = float.NegativeInfinity;
            int layersAtCentre = 0;
            bool hasDeepWater = false;
            foreach (GameObject boundsObject in GameObject.FindGameObjectsWithTag("BoidBounds"))
            {
                BoidBounds bounds = boundsObject.GetComponent<BoidBounds>();
                if (bounds.HabitatName == "Deep Water") hasDeepWater = true;
                if (bounds.HabitatName != "Coastal Zone") continue;
                Bounds box = boundsObject.GetComponent<Collider>().bounds;
                if (box.min.x > 1.0f || box.max.x < 1.0f || box.min.z > 1.0f || box.max.z < 1.0f) continue;
                layersAtCentre++;
                lowestBottom = Mathf.Min(lowestBottom, box.min.y);
                highestTop = Mathf.Max(highestTop, box.max.y);
            }
            Require(hasDeepWater, "A 150 m seabed must offer Deep Water.");
            Require(layersAtCentre >= 2, "A 150 m column must stack Coastal Zone boxes, found " + layersAtCentre + " over the centre.");
            Require(lowestBottom - seabed < 3.0f, "The lowest Coastal Zone box starts " + (lowestBottom - seabed).ToString("F1") + " m above the seabed.");
            Require(highestTop > -3.0f, "The highest Coastal Zone box ends " + (-highestTop).ToString("F1") + " m below the surface.");
            return "Coastal Zone over the centre: " + layersAtCentre + " stacked boxes from " + (lowestBottom - seabed).ToString("F1") +
                   " m above the seabed to " + (-highestTop).ToString("F1") + " m below the surface.";
        }

        // Runs the spawned groups for a few seconds: no boid may go below the seabed and some must reach the camera
        // area. Then every school must hold its full population when its bounds are within its boids' culling distance
        // of the camera and none beyond (BoidSchoolSpawnSystem), so far schools cost nothing however many there are.
        private static IEnumerator ValidateBoids(StringBuilder report, List<DynamicEntitiesGroup> groups)
        {
            EntityManager entityManager = World.DefaultGameObjectInjectionWorld.EntityManager;
            EntityQuery query = entityManager.CreateEntityQuery(
                ComponentType.ReadOnly<BoidSchoolMember>(),
                ComponentType.ReadOnly<LocalToWorld>(),
                ComponentType.ReadOnly<BoidUnique>());
            double end = EditorApplication.timeSinceStartup + SimulationSeconds;
            float lowestClearance = float.PositiveInfinity;
            int largestCount = 0;
            int nearCamera = 0;
            while (EditorApplication.timeSinceStartup < end)
            {
                yield return null;
                entityManager.CompleteAllTrackedJobs();
                NativeArray<LocalToWorld> transforms = query.ToComponentDataArray<LocalToWorld>(Allocator.Temp);
                NativeArray<BoidUnique> uniques = query.ToComponentDataArray<BoidUnique>(Allocator.Temp);
                largestCount = Mathf.Max(largestCount, transforms.Length);
                nearCamera = 0;
                for (int i = 0; i < transforms.Length; i++)
                {
                    if (uniques[i].Disabled) continue;
                    float3 position = transforms[i].Position;
                    if (math.abs(position.x) > ProceduralBoidHabitats.RegionHalfSize ||
                        math.abs(position.z) > ProceduralBoidHabitats.RegionHalfSize) continue;
                    if (math.abs(position.x) <= 64.0f && math.abs(position.z) <= 64.0f) nearCamera++;
                    float clearance = position.y - SampleTerrainHeight(position.x, position.z);
                    lowestClearance = math.min(lowestClearance, clearance);
                }
                transforms.Dispose();
                uniques.Dispose();
            }
            query.Dispose();

            entityManager.CompleteAllTrackedJobs();
            float3 camera = entityManager.CreateEntityQuery(ComponentType.ReadOnly<SceneData>()).GetSingleton<SceneData>().CameraPosition;
            EntityQuery schoolQuery = entityManager.CreateEntityQuery(ComponentType.ReadOnly<BoidSchoolComponent>(), ComponentType.ReadOnly<BoidSchoolRuntimeData>());
            NativeArray<BoidSchoolComponent> schools = schoolQuery.ToComponentDataArray<BoidSchoolComponent>(Allocator.Temp);
            NativeArray<BoidSchoolRuntimeData> runtimes = schoolQuery.ToComponentDataArray<BoidSchoolRuntimeData>(Allocator.Temp);
            int spawnedSchools = 0;
            int expectedBoids = 0;
            for (int i = 0; i < schools.Length; i++)
            {
                BoidSchoolComponent school = schools[i];
                if (school.DestroyRequested) continue;
                Require(school.SpawnOnlyInCameraRange, "Dynamic group schools must spawn only within camera range.");
                float3 outside = math.max(math.max(runtimes[i].BoundsMin - camera, camera - runtimes[i].BoundsMax), 0.0f);
                float distance = math.length(outside);
                float range = runtimes[i].CullingMaxDistance;
                if (school.InCameraRange)
                {
                    spawnedSchools++;
                    expectedBoids += school.RequestedCount;
                    Require(school.Count == school.RequestedCount, "A school in camera range holds " + school.Count + " of its " + school.RequestedCount + " boids.");
                    Require(distance <= range * 1.2f + 0.01f, "A school " + distance.ToString("F0") + " m away still holds boids, culling range " + range.ToString("F0") + " m.");
                }
                else
                {
                    Require(school.Count == 0, "A school out of camera range holds " + school.Count + " boids.");
                    Require(distance > range - 0.01f, "A school " + distance.ToString("F0") + " m away, within its " + range.ToString("F0") + " m culling range, holds no boids.");
                }
            }
            int schoolCount = schools.Length;
            schools.Dispose();
            runtimes.Dispose();
            schoolQuery.Dispose();
            EntityQuery allBoids = entityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<BoidUnique>() },
                Options = EntityQueryOptions.IncludeDisabledEntities
            });
            int boidCount = allBoids.CalculateEntityCount();
            allBoids.Dispose();
            Require(boidCount == expectedBoids, boidCount + " boids exist, but the schools in camera range hold " + expectedBoids + ".");
            Require(largestCount > 0, "No boids spawned.");
            Require(nearCamera > 0, "No boids are inside the camera area.");
            // Seabed-bound boids sit on the surface; the seabed surface is sampled at the terrain heightmap spacing.
            Require(lowestClearance > -0.05f, "A boid went " + (-lowestClearance).ToString("F2") + " m below the seabed.");
            report.Append("Boids: ").Append(spawnedSchools).Append(" of ").Append(schoolCount).Append(" schools in camera range holding ")
                .Append(boidCount).Append(" boids, ").Append(nearCamera).Append(" active in camera area, lowest seabed clearance ")
                .Append(lowestClearance.ToString("F2")).Append(" m. ");
        }

        private static float SampleTerrainHeight(float x, float z)
        {
            Vector3 point = new Vector3(x, 0.0f, z);
            foreach (Terrain terrain in Terrain.activeTerrains)
            {
                Vector3 position = terrain.transform.position;
                Vector3 size = terrain.terrainData.size;
                if (x >= position.x && x <= position.x + size.x && z >= position.z && z <= position.z + size.z)
                {
                    return terrain.SampleHeight(point) + position.y;
                }
            }
            throw new InvalidOperationException("No terrain under " + point + ".");
        }

        private static IEnumerator WaitUntil(Func<bool> condition, double timeoutSeconds, string description)
        {
            double deadline = EditorApplication.timeSinceStartup + timeoutSeconds;
            while (!condition())
            {
                if (EditorApplication.timeSinceStartup > deadline) throw new TimeoutException("Timed out waiting for " + description + ".");
                yield return null;
            }
        }

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("[ProceduralBoidHabitatsPlayModeValidation] " + message);
        }
    }
}
