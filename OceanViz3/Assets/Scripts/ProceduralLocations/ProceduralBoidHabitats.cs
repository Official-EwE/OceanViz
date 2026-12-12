using System.Collections.Generic;
using Unity.Entities;
using UnityEngine;

namespace OceanViz3
{
    /// <summary>
    /// What a placement rule knows about one grid cell of a habitat: its footprint seen from above (world x/z) and the
    /// seabed under it. Grows with the rules that need more, such as substrate or rock cover.
    /// </summary>
    public struct HabitatCellInfo
    {
        public Vector2 Centre;
        public Vector2 Size;
        public float LowestSeabedY;
        public float HighestSeabedY;
    }

    /// <summary>Decides whether a habitat may have boxes in a grid cell; cells it rejects stay empty.</summary>
    public delegate bool HabitatPlacementRule(HabitatCellInfo cell);

    /// <summary>
    /// Fills the camera's playable area, plus a margin, with ordinary BoidBounds boxes for each fish habitat, tiling all
    /// the water the habitat allows with boxes of the habitat's own size, so its fish are spread evenly and the camera
    /// finds them wherever it goes. Each box is one school with the group's full population, so a habitat's density
    /// depends only on its box size and the population slider, not on the water depth. Box sizes are set per habitat
    /// in the habitat table (small for shrimp, huge for whales); far schools hold no boids (see
    /// BoidSchoolSpawnSystem), so the box count is not limited.
    /// Each habitat is defined by height above the seabed, depth below the surface and water depth. The grid is
    /// centred on the camera's start at the world origin, with narrower or wider cells at the area's edges. Habitats
    /// close to the seabed (Near Bottom, Seaweed, Shrimp, Dungon) and at the surface are one thin layer, a box per
    /// cell. Open-water habitats (Coastal Zone, Deep Water, whales, Megalodon) stack each cell's column from the seabed
    /// up to their surface limit in boxes about their box height tall. A box's floor sits above the highest seabed
    /// point under it, so no box intersects the terrain; seabed layers and stacked columns tilt to the plane that
    /// floats least above the seabed, so boxes follow slopes and canyon walls as well as the grid allows. A tilted
    /// stack turns level box by box towards its top, so it still reaches the level surface limit. A habitat's
    /// placement rule can leave cells out, for habitats found only in particular spots. Also provides the seabed
    /// surface boids use for seabed-bound species and for keeping open-water species off the bottom. Handmade
    /// locations reuse the same rules through <see cref="CreateBounds"/> to bake boxes for habitats they do not author
    /// by hand.
    /// </summary>
    public sealed class ProceduralBoidHabitats : MonoBehaviour
    {
        public const float Margin = 32.0f;
        public const float RegionHalfSize = ProceduralTerrainProfile.TerrainSize * 0.5f + Margin;
        // Matches the main terrain's heightmap spacing, so seabed-bound boids follow the rendered surface.
        public const float SampleSpacing = 0.25f;
        public const float Hardness = 0.1f;
        private const float WaterSurfaceY = 0.0f;
        // How far a seabed layer's tilted floor may float above the seabed on average before its cell counts as too
        // rough, at least this and otherwise a share of the layer's height; rougher cells are left empty.
        private const float MinimumAllowedFloat = 4.0f;
        private const float AllowedFloatShareOfLayer = 0.4f;
        // Steepest floor tilt, as height change per metre (45 degrees).
        private const float MaximumFloorSlope = 1.0f;
        // An edge cell narrower than this share of the box width joins its neighbour instead of standing alone.
        private const float SmallestEdgeCellShare = 0.5f;

        /// <summary>
        /// The rules of one fish habitat. Water depths are measured at a cell's shallowest point, which keeps the whole
        /// box inside the allowed range.
        /// </summary>
        private sealed class Habitat
        {
            public string Name;
            // Box size: the grid's cell width seen from above, and for stacked habitats the target height of each
            // box in a column. Thin layers take the layer's own thickness instead.
            public float BoxWidth;
            public float BoxHeight;
            public float MinimumHeightAboveSeabed;
            public float MaximumHeightAboveSeabed = float.PositiveInfinity;
            public float MinimumDepthBelowSurface;
            public float MaximumDepthBelowSurface = float.PositiveInfinity;
            // Fixed vertical range for surface habitats; overrides the seabed and depth limits when set.
            public bool FixedLayer;
            public float FixedBottomY;
            public float FixedTopY;
            public float MinimumWaterDepth;
            public float MaximumWaterDepth = float.PositiveInfinity;
            // Thinnest box, and for stacked habitats the thinnest layer.
            public float MinimumThickness;
            // Which cells may hold the habitat at all; everywhere unless the habitat lives only in particular spots.
            public HabitatPlacementRule Placement = Everywhere;

            // Habitats with no seabed or surface ceiling fill the water column with stacked boxes.
            public bool Stacks
            {
                get
                {
                    return !FixedLayer && float.IsPositiveInfinity(MaximumHeightAboveSeabed) &&
                           float.IsPositiveInfinity(MaximumDepthBelowSurface);
                }
            }

            // Thin layers that hang from the seabed.
            public bool IsSeabedLayer
            {
                get { return !FixedLayer && !float.IsPositiveInfinity(MaximumHeightAboveSeabed); }
            }

            // Seabed layers and stacked columns tilt their boxes to follow the seabed; surface layers stay level.
            public bool FollowsSlope
            {
                get { return IsSeabedLayer || Stacks; }
            }

            // How far a seabed layer's tilted floor may float above the seabed on average.
            public float MaximumAverageFloat
            {
                get
                {
                    return Mathf.Max(MinimumAllowedFloat,
                        AllowedFloatShareOfLayer * (MaximumHeightAboveSeabed - MinimumHeightAboveSeabed));
                }
            }
        }

        private static bool Everywhere(HabitatCellInfo cell)
        {
            return true;
        }

        // Rules follow each habitat's real-world depth zone, widened a little so the small area shows variety. Box
        // sizes follow the animals: small boxes for small, local animals, huge ones for whales that roam widely.
        private static readonly Habitat[] Habitats =
        {
            // Open-water species, 1 m above the seabed to 1 m below the surface.
            new Habitat { Name = "Coastal Zone", BoxWidth = 64.0f, BoxHeight = 16.0f,
                MinimumHeightAboveSeabed = 1.0f, MinimumDepthBelowSurface = 1.0f,
                MinimumWaterDepth = 3.0f, MaximumWaterDepth = 250.0f, MinimumThickness = 1.5f },
            // Bottom-living fish, cuttlefish and octopus close above the seabed at any depth.
            new Habitat { Name = "Near Bottom", BoxWidth = 32.0f,
                MinimumHeightAboveSeabed = 0.5f, MaximumHeightAboveSeabed = 8.0f,
                MinimumDepthBelowSurface = 1.0f, MinimumWaterDepth = 3.0f, MinimumThickness = 1.5f },
            // Small pelagic shoals in the top few metres.
            new Habitat { Name = "Near Surface", BoxWidth = 48.0f,
                MinimumHeightAboveSeabed = 2.0f, MinimumDepthBelowSurface = 1.0f,
                MaximumDepthBelowSurface = 8.0f, MinimumWaterDepth = 4.0f, MinimumThickness = 2.0f },
            // Seabirds resting on the water, matching the authored locations' surface layer.
            new Habitat { Name = "Water Surface", BoxWidth = 64.0f,
                FixedLayer = true, FixedBottomY = 0.37f, FixedTopY = 0.63f, MinimumWaterDepth = 1.0f },
            // Reef and seagrass fish close above the bottom in sunlit water.
            new Habitat { Name = "Seaweed", BoxWidth = 24.0f,
                MinimumHeightAboveSeabed = 0.5f, MaximumHeightAboveSeabed = 6.0f,
                MinimumDepthBelowSurface = 1.0f, MinimumWaterDepth = 2.0f, MaximumWaterDepth = 50.0f,
                MinimumThickness = 1.5f },
            // Shrimp just above the bottom.
            new Habitat { Name = "Shrimp", BoxWidth = 16.0f,
                MinimumHeightAboveSeabed = 0.3f, MaximumHeightAboveSeabed = 2.5f,
                MinimumDepthBelowSurface = 0.5f, MinimumWaterDepth = 1.5f, MinimumThickness = 1.0f },
            // Shallow seagrass grazers near the bottom; few, large animals.
            new Habitat { Name = "Dungon", BoxWidth = 64.0f,
                MinimumHeightAboveSeabed = 0.5f, MaximumHeightAboveSeabed = 5.0f,
                MinimumDepthBelowSurface = 0.5f, MinimumWaterDepth = 2.0f, MaximumWaterDepth = 30.0f,
                MinimumThickness = 1.5f },
            // Deep-sea fish such as lanternfish: dim water below 40 m, in water at least 60 m deep.
            new Habitat { Name = "Deep Water", BoxWidth = 64.0f, BoxHeight = 20.0f,
                MinimumHeightAboveSeabed = 2.0f, MinimumDepthBelowSurface = 40.0f,
                MinimumWaterDepth = 60.0f, MinimumThickness = 4.0f },
            // Large whales need deep open water and roam widely.
            new Habitat { Name = "Deepwater Zone", BoxWidth = 192.0f, BoxHeight = 48.0f,
                MinimumHeightAboveSeabed = 4.0f, MinimumDepthBelowSurface = 5.0f,
                MinimumWaterDepth = 20.0f, MinimumThickness = 8.0f },
            // A giant open-water predator: a large roaming range in moderately deep water.
            new Habitat { Name = "Megalodon", BoxWidth = 192.0f, BoxHeight = 48.0f,
                MinimumHeightAboveSeabed = 3.0f, MinimumDepthBelowSurface = 3.0f,
                MinimumWaterDepth = 12.0f, MinimumThickness = 6.0f },
        };

        private enum Failure
        {
            None,
            TooShallow,
            TooDeep,
            NoRoom,
            // The seabed under a seabed layer's cell varies too much around its slope, so a box would float far
            // above its low parts; the cell is left without a box.
            TooRough,
            // The habitat's placement rule leaves the cell out.
            NotPlaced
        }

        /// <summary>Seabed heights over the habitat region, indexed [z, x] at <see cref="SampleSpacing"/>.</summary>
        private sealed class SeabedSamples
        {
            public float[,] Heights;
            public int Count;
            public float Lowest;
            public float Highest;
        }

        private readonly Dictionary<string, string> unavailableReasons = new Dictionary<string, string>();
        private readonly Dictionary<string, int> boundsCounts = new Dictionary<string, int>();
        private SeabedSurface seabedSurface;

        public IReadOnlyDictionary<string, int> BoundsCounts => boundsCounts;

        /// <summary>Samples the seabed from the given terrain tiles and creates the habitat bounds as children.</summary>
        public void Build(IReadOnlyList<Terrain> terrains)
        {
            Debug.Assert(seabedSurface == null, "Procedural boid habitats are built once per location.");
            SeabedSamples samples = SampleSeabed(terrains);
            seabedSurface = CreateSeabedSurface(samples);
            GameObject boundsRoot = new GameObject("BoidBounds");
            boundsRoot.transform.SetParent(transform, false);
            foreach (Habitat habitat in Habitats)
            {
                CreateHabitatBounds(habitat, samples, boundsRoot.transform, boundsCounts, unavailableReasons);
            }

            if (isActiveAndEnabled)
            {
                ApplySeabedSurface();
            }
        }

        /// <summary>
        /// Creates bounds for the named habitats over the given terrain, centred on the world origin like the
        /// playable area, as children of the parent. Used to bake boxes into handmade locations. Returns the box
        /// count per habitat; habitats the terrain cannot offer get a reason instead.
        /// </summary>
        public static Dictionary<string, int> CreateBounds(IReadOnlyList<Terrain> terrains, Transform parent,
            IReadOnlyCollection<string> habitatNames, Dictionary<string, string> unavailable)
        {
            Debug.Assert(parent != null, "Habitat bounds need a parent.");
            Debug.Assert(habitatNames != null && habitatNames.Count > 0, "Name at least one habitat to create.");
            Debug.Assert(unavailable != null, "A dictionary for unavailable habitat reasons is required.");
            SeabedSamples samples = SampleSeabed(terrains);
            Dictionary<string, int> counts = new Dictionary<string, int>();
            foreach (string habitatName in habitatNames)
            {
                CreateHabitatBounds(FindHabitat(habitatName), samples, parent, counts, unavailable);
            }
            return counts;
        }

        /// <summary>Width of the named habitat's boxes seen from above; edge cells may be up to half a box narrower or wider.</summary>
        public static float GetBoxWidth(string habitatName)
        {
            return FindHabitat(habitatName).BoxWidth;
        }

        /// <summary>Target height of a stacked habitat's boxes; thin layers have none.</summary>
        public static float GetBoxHeight(string habitatName)
        {
            Habitat habitat = FindHabitat(habitatName);
            Debug.Assert(habitat.Stacks, habitatName + " is a thin layer without a box height.");
            return habitat.BoxHeight;
        }

        /// <summary>True when the named habitat fills its water column with stacked boxes rather than one thin layer.</summary>
        public static bool IsStacked(string habitatName)
        {
            return FindHabitat(habitatName).Stacks;
        }

        /// <summary>
        /// The water the named habitat may use above a seabed point at the given height: false when that water depth
        /// does not suit the habitat or leaves it no room. Used by checks of how fully the boxes cover it.
        /// </summary>
        public static bool TryGetAllowedWater(string habitatName, float seabedY, out float bottomY, out float topY)
        {
            return Evaluate(FindHabitat(habitatName), seabedY, out bottomY, out topY) == Failure.None;
        }

        /// <summary>Explains why this location has no bounds for a habitat; null when it has some.</summary>
        public string GetUnavailableReason(string habitatName)
        {
            if (unavailableReasons.TryGetValue(habitatName, out string reason))
            {
                return reason;
            }
            if (boundsCounts.ContainsKey(habitatName))
            {
                return null;
            }
            return "no " + habitatName + " habitat in generated locations";
        }

        private void OnEnable()
        {
            if (seabedSurface != null)
            {
                ApplySeabedSurface();
            }
        }

        private void ApplySeabedSurface()
        {
            World world = World.DefaultGameObjectInjectionWorld;
            Debug.Assert(world != null && world.IsCreated, "Applying the seabed surface requires the default ECS world.");
            seabedSurface.Apply(world.EntityManager);
        }

        private static Habitat FindHabitat(string habitatName)
        {
            foreach (Habitat habitat in Habitats)
            {
                if (habitat.Name == habitatName)
                {
                    return habitat;
                }
            }
            Debug.Assert(false, "Unknown fish habitat: " + habitatName);
            return null;
        }

        private static SeabedSamples SampleSeabed(IReadOnlyList<Terrain> terrains)
        {
            Debug.Assert(terrains != null && terrains.Count > 0, "Fish habitats require terrain.");
            List<float[,]> terrainHeights = new List<float[,]>(terrains.Count);
            foreach (Terrain terrain in terrains)
            {
                int resolution = terrain.terrainData.heightmapResolution;
                terrainHeights.Add(terrain.terrainData.GetHeights(0, 0, resolution, resolution));
            }

            SeabedSamples samples = new SeabedSamples
            {
                Count = Mathf.RoundToInt(RegionHalfSize * 2.0f / SampleSpacing) + 1,
                Lowest = float.PositiveInfinity,
                Highest = float.NegativeInfinity
            };
            samples.Heights = new float[samples.Count, samples.Count];
            for (int z = 0; z < samples.Count; z++)
            {
                float worldZ = -RegionHalfSize + z * SampleSpacing;
                for (int x = 0; x < samples.Count; x++)
                {
                    float worldX = -RegionHalfSize + x * SampleSpacing;
                    float height = SampleTerrainHeight(terrains, terrainHeights, worldX, worldZ);
                    samples.Heights[z, x] = height;
                    samples.Lowest = Mathf.Min(samples.Lowest, height);
                    samples.Highest = Mathf.Max(samples.Highest, height);
                }
            }
            return samples;
        }

        private static SeabedSurface CreateSeabedSurface(SeabedSamples samples)
        {
            float verticalSize = Mathf.Max(samples.Highest - samples.Lowest, 0.01f);
            float[,] normalizedHeights = new float[samples.Count, samples.Count];
            for (int z = 0; z < samples.Count; z++)
            {
                for (int x = 0; x < samples.Count; x++)
                {
                    normalizedHeights[z, x] = (samples.Heights[z, x] - samples.Lowest) / verticalSize;
                }
            }
            return new SeabedSurface(normalizedHeights,
                new Vector3(-RegionHalfSize, samples.Lowest, -RegionHalfSize),
                new Vector3(RegionHalfSize * 2.0f, verticalSize, RegionHalfSize * 2.0f));
        }

        // Uses the tile containing the point, or the nearest tile's edge when the point lies outside every tile.
        private static float SampleTerrainHeight(IReadOnlyList<Terrain> terrains, List<float[,]> terrainHeights, float worldX, float worldZ)
        {
            int bestIndex = -1;
            float bestDistance = float.PositiveInfinity;
            for (int index = 0; index < terrains.Count; index++)
            {
                Vector3 position = terrains[index].transform.position;
                Vector3 size = terrains[index].terrainData.size;
                float outsideX = Mathf.Max(0.0f, Mathf.Max(position.x - worldX, worldX - (position.x + size.x)));
                float outsideZ = Mathf.Max(0.0f, Mathf.Max(position.z - worldZ, worldZ - (position.z + size.z)));
                float distance = outsideX + outsideZ;
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    bestIndex = index;
                }
            }

            Terrain terrain = terrains[bestIndex];
            float[,] heights = terrainHeights[bestIndex];
            Vector3 terrainPosition = terrain.transform.position;
            Vector3 terrainSize = terrain.terrainData.size;
            int resolution = heights.GetLength(0);
            float u = Mathf.Clamp01((worldX - terrainPosition.x) / terrainSize.x) * (resolution - 1);
            float v = Mathf.Clamp01((worldZ - terrainPosition.z) / terrainSize.z) * (resolution - 1);
            int x0 = Mathf.Min(Mathf.FloorToInt(u), resolution - 2);
            int z0 = Mathf.Min(Mathf.FloorToInt(v), resolution - 2);
            float tx = u - x0;
            float tz = v - z0;
            float bottom = Mathf.Lerp(heights[z0, x0], heights[z0, x0 + 1], tx);
            float top = Mathf.Lerp(heights[z0 + 1, x0], heights[z0 + 1, x0 + 1], tx);
            return terrainPosition.y + Mathf.Lerp(bottom, top, tz) * terrainSize.y;
        }

        /// <summary>One run of seabed samples along an axis: a grid row or column.</summary>
        private struct Span
        {
            public int Start;
            public int Intervals;
        }

        /// <summary>One grid cell and the boxes it holds.</summary>
        private sealed class Cell
        {
            public Span X;
            public Span Z;
            public Failure Failure;
            // Floor and ceiling heights at the cell's centre; the boxes follow SlopeX/SlopeZ (height change per metre).
            public float BottomY;
            public float TopY;
            public float SlopeX;
            public float SlopeZ;
            // For a tilted stack: the level ceiling the column may reach, and how far from the cell's centre the
            // tilted floor was fitted along each axis, which sets how much a tilt raises or lowers a box's corners.
            public float CeilingY;
            public float HalfReachX;
            public float HalfReachZ;
            // Boxes stacked between floor and ceiling; 0 for a cell without boxes.
            public int Layers;
            // True when the stack blends from the tilted floor to the level ceiling (see CreateStack).
            public bool Blend;
        }

        // Tiles the habitat's area with cells of its box width and fills each cell's allowed water. When no cell has
        // a box, the most common reason explains why.
        private static void CreateHabitatBounds(Habitat habitat, SeabedSamples samples, Transform boundsRoot,
            Dictionary<string, int> counts, Dictionary<string, string> unavailable)
        {
            Debug.Assert(habitat.BoxWidth > 0.0f, habitat.Name + " needs a box width.");
            Debug.Assert(habitat.Stacks == (habitat.BoxHeight > 0.0f), habitat.Name + ": only stacked habitats have a box height.");
            Debug.Assert(!habitat.Stacks || habitat.BoxHeight >= habitat.MinimumThickness,
                habitat.Name + " boxes must not be thinner than its minimum thickness.");
            List<Span> spans = SplitIntoSpans(samples.Count - 1, habitat.BoxWidth);
            List<Cell> cells = new List<Cell>();
            int created = 0;
            foreach (Span spanZ in spans)
            {
                foreach (Span spanX in spans)
                {
                    Cell cell = CreateCell(habitat, samples, spanX, spanZ);
                    cells.Add(cell);
                    if (cell.Failure != Failure.None) continue;
                    cell.Layers = 1;
                    if (habitat.Stacks)
                    {
                        cell.Layers = LayersFor(habitat, cell, habitat.BoxHeight, out cell.Blend);
                    }
                    CreateStack(boundsRoot, habitat.Name, cell, ref created);
                }
            }

            if (created == 0)
            {
                unavailable[habitat.Name] = DescribeFailure(habitat, MostCommonFailure(cells));
                return;
            }
            counts[habitat.Name] = created;
        }

        // Cuts the sample run into cells of the box width, one centred on the world origin (the camera's start) so a
        // box sits where the camera begins. Cells at the area's edges are cut off by it; one that would end up
        // narrower than half a box joins its neighbour instead.
        private static List<Span> SplitIntoSpans(int intervals, float boxWidth)
        {
            float widthInSamples = boxWidth / SampleSpacing;
            int width = Mathf.RoundToInt(widthInSamples);
            Debug.Assert(Mathf.Abs(widthInSamples - width) < 0.001f && width % 2 == 0,
                "Box widths must be multiples of " + (SampleSpacing * 2.0f) + " m so a cell can be centred on the origin.");
            Debug.Assert(intervals % 2 == 0, "The habitat area must have a centre sample.");
            int firstStart = intervals / 2 - width / 2;
            while (firstStart > 0)
            {
                firstStart -= width;
            }

            List<Span> spans = new List<Span>();
            int smallest = Mathf.CeilToInt(width * SmallestEdgeCellShare);
            for (int start = firstStart; start < intervals; start += width)
            {
                int from = Mathf.Max(0, start);
                int to = Mathf.Min(intervals, start + width);
                spans.Add(new Span { Start = from, Intervals = to - from });
            }
            if (spans.Count > 1 && spans[0].Intervals < smallest)
            {
                spans[1] = new Span { Start = 0, Intervals = spans[0].Intervals + spans[1].Intervals };
                spans.RemoveAt(0);
            }
            int last = spans.Count - 1;
            if (spans.Count > 1 && spans[last].Intervals < smallest)
            {
                spans[last - 1] = new Span { Start = spans[last - 1].Start, Intervals = spans[last - 1].Intervals + spans[last].Intervals };
                spans.RemoveAt(last);
            }
            return spans;
        }

        // Creates the cell's boxes. Where the column is tall enough for its tilt, the bottom box follows the tilted
        // floor, the top box is level under the surface limit and the boxes between change tilt evenly; each box
        // reaches up past the next one's floor by the tilt difference across the cell, so they overlap slightly
        // instead of leaving wedges, and none rises above the ceiling or dips below the tilted floor. Otherwise all
        // boxes share the floor's tilt, each floor a parallel plane one layer higher, stopping where the tilted top
        // meets the surface limit.
        private static void CreateStack(Transform boundsRoot, string habitatName, Cell cell, ref int created)
        {
            float centreX = -RegionHalfSize + (cell.X.Start + cell.X.Intervals * 0.5f) * SampleSpacing;
            float centreZ = -RegionHalfSize + (cell.Z.Start + cell.Z.Intervals * 0.5f) * SampleSpacing;
            float widthX = cell.X.Intervals * SampleSpacing;
            float widthZ = cell.Z.Intervals * SampleSpacing;
            int layers = cell.Layers;
            if (!cell.Blend)
            {
                float layerHeight = (cell.TopY - cell.BottomY) / layers;
                for (int layer = 0; layer < layers; layer++)
                {
                    created++;
                    CreateBox(boundsRoot, habitatName, created,
                        new Vector3(centreX, cell.BottomY + layer * layerHeight, centreZ), widthX, widthZ,
                        layerHeight, cell.SlopeX, cell.SlopeZ);
                }
                return;
            }

            float step = (cell.CeilingY - cell.BottomY) / layers;
            float overlap = Lean(cell) / (layers - 1);
            for (int layer = 0; layer < layers; layer++)
            {
                float tilt = (float)(layers - 1 - layer) / (layers - 1);
                float floorY = cell.BottomY + layer * step;
                float topY = cell.CeilingY;
                if (layer < layers - 1)
                {
                    topY = cell.BottomY + (layer + 1) * step + overlap;
                }
                created++;
                CreateBox(boundsRoot, habitatName, created, new Vector3(centreX, floorY, centreZ), widthX, widthZ,
                    topY - floorY, cell.SlopeX * tilt, cell.SlopeZ * tilt);
            }
        }

        // How far the cell's tilted floor rises or falls from its centre to its highest or lowest corner.
        private static float Lean(Cell cell)
        {
            return Mathf.Abs(cell.SlopeX) * cell.HalfReachX + Mathf.Abs(cell.SlopeZ) * cell.HalfReachZ;
        }

        // Layers for a column at the given layer height. A tilted column blends up to the level ceiling when its
        // layers are tall enough for the overlaps the blend needs (each box overlaps the next by Lean / (layers - 1),
        // and the box under the level top may grow by two of those without poking above the ceiling); otherwise it
        // stacks parallel boxes under its tilted top.
        private static int LayersFor(Habitat habitat, Cell cell, float layerHeight, out bool blend)
        {
            float lean = Lean(cell);
            if (cell.CeilingY > cell.TopY && lean > 0.0f)
            {
                float blendedHeight = cell.CeilingY - cell.BottomY;
                int blendedLayers = LayersForHeight(habitat, blendedHeight, layerHeight);
                if (blendedLayers >= 2 && 2.0f * lean / (blendedLayers - 1) <= blendedHeight / blendedLayers)
                {
                    blend = true;
                    return blendedLayers;
                }
            }
            blend = false;
            return LayersForHeight(habitat, cell.TopY - cell.BottomY, layerHeight);
        }

        // The whole number of layers closest to the column's height divided by the layer height: at least one and
        // never thinner than the habitat's minimum thickness.
        private static int LayersForHeight(Habitat habitat, float columnHeight, float layerHeight)
        {
            int thickestAllowed = Mathf.Max(1, Mathf.FloorToInt(columnHeight / habitat.MinimumThickness));
            return Mathf.Clamp(Mathf.RoundToInt(columnHeight / layerHeight), 1, thickestAllowed);
        }

        private static Failure MostCommonFailure(List<Cell> cells)
        {
            Dictionary<Failure, int> failures = new Dictionary<Failure, int>();
            foreach (Cell cell in cells)
            {
                failures.TryGetValue(cell.Failure, out int count);
                failures[cell.Failure] = count + 1;
            }
            Failure mostCommon = Failure.NoRoom;
            int mostCommonCount = -1;
            foreach (KeyValuePair<Failure, int> failure in failures)
            {
                if (failure.Key != Failure.None && failure.Value > mostCommonCount)
                {
                    mostCommon = failure.Key;
                    mostCommonCount = failure.Value;
                }
            }
            return mostCommon;
        }

        private static Cell CreateCell(Habitat habitat, SeabedSamples samples, Span spanX, Span spanZ)
        {
            float highestSeabed = float.NegativeInfinity;
            float lowestSeabed = float.PositiveInfinity;
            for (int z = spanZ.Start; z <= spanZ.Start + spanZ.Intervals; z++)
            {
                for (int x = spanX.Start; x <= spanX.Start + spanX.Intervals; x++)
                {
                    highestSeabed = Mathf.Max(highestSeabed, samples.Heights[z, x]);
                    lowestSeabed = Mathf.Min(lowestSeabed, samples.Heights[z, x]);
                }
            }

            Cell cell = new Cell { X = spanX, Z = spanZ };
            HabitatCellInfo info = new HabitatCellInfo
            {
                Centre = new Vector2(-RegionHalfSize + (spanX.Start + spanX.Intervals * 0.5f) * SampleSpacing,
                    -RegionHalfSize + (spanZ.Start + spanZ.Intervals * 0.5f) * SampleSpacing),
                Size = new Vector2(spanX.Intervals * SampleSpacing, spanZ.Intervals * SampleSpacing),
                LowestSeabedY = lowestSeabed,
                HighestSeabedY = highestSeabed
            };
            if (!habitat.Placement(info))
            {
                cell.Failure = Failure.NotPlaced;
                return cell;
            }

            cell.Failure = Evaluate(habitat, highestSeabed, out cell.BottomY, out cell.TopY);
            cell.CeilingY = cell.TopY;
            if (cell.Failure == Failure.None && habitat.FollowsSlope)
            {
                FollowSlope(habitat, samples, cell);
            }
            return cell;
        }

        // Tilts the cell's floor to the plane that floats least on average while staying above every seabed point under
        // the cell (and a metre beyond, as the tilted box's sides lean slightly past it). On a uniform slope this is
        // the slope itself; beside a wall the floor rises gently towards it instead of sitting level at the wall's
        // top. The floor then sits the habitat's minimum height above that plane, and the ceiling is parallel to it,
        // as high as the surface limit allows at its highest corner. A seabed layer's cell whose floor floats more
        // than the layer's MaximumAverageFloat on average fails as too rough, since fish floating far above the
        // seabed defeat the point of such layers. When a tilted box has no room, the cell keeps its level box.
        private static void FollowSlope(Habitat habitat, SeabedSamples samples, Cell cell)
        {
            Debug.Assert(float.IsPositiveInfinity(habitat.MaximumDepthBelowSurface), "Slope-following habitats hang from the seabed only.");
            const int edgeSamples = 4;
            int lastSample = samples.Count - 1;
            int firstZ = Mathf.Max(0, cell.Z.Start - edgeSamples);
            int lastZ = Mathf.Min(lastSample, cell.Z.Start + cell.Z.Intervals + edgeSamples);
            int firstX = Mathf.Max(0, cell.X.Start - edgeSamples);
            int lastX = Mathf.Min(lastSample, cell.X.Start + cell.X.Intervals + edgeSamples);
            float centreX = cell.X.Start + cell.X.Intervals * 0.5f;
            float centreZ = cell.Z.Start + cell.Z.Intervals * 0.5f;

            // The plane's height at the centre is the highest seabed point once the slope is taken away, and the
            // average float is that minus the mean seabed height; both depend only on the two slopes. That function
            // is convex, so a shrinking pattern search on a coarse sample grid finds its minimum.
            int stride = Mathf.Max(1, Mathf.Max(cell.X.Intervals, cell.Z.Intervals) / 32);
            float slopeX = 0.0f;
            float slopeZ = 0.0f;
            float best = HighestAbovePlane(samples, firstX, lastX, firstZ, lastZ, stride, centreX, centreZ, slopeX, slopeZ);
            float step = MaximumFloorSlope * 0.5f;
            while (step > 0.002f)
            {
                bool improved = false;
                for (int direction = 0; direction < 4; direction++)
                {
                    float candidateX = slopeX;
                    float candidateZ = slopeZ;
                    if (direction == 0) candidateX += step;
                    else if (direction == 1) candidateX -= step;
                    else if (direction == 2) candidateZ += step;
                    else candidateZ -= step;
                    if (Mathf.Abs(candidateX) > MaximumFloorSlope || Mathf.Abs(candidateZ) > MaximumFloorSlope) continue;
                    float value = HighestAbovePlane(samples, firstX, lastX, firstZ, lastZ, stride, centreX, centreZ, candidateX, candidateZ);
                    if (value < best)
                    {
                        best = value;
                        slopeX = candidateX;
                        slopeZ = candidateZ;
                        improved = true;
                    }
                }
                if (!improved)
                {
                    step *= 0.5f;
                }
            }

            // Recheck every sample so nothing pokes through the floor between the coarse ones.
            float planeCentre = HighestAbovePlane(samples, firstX, lastX, firstZ, lastZ, 1, centreX, centreZ, slopeX, slopeZ);
            if (habitat.IsSeabedLayer)
            {
                float averageFloat = planeCentre - MeanHeight(samples, firstX, lastX, firstZ, lastZ, centreX, centreZ, slopeX, slopeZ);
                if (averageFloat > habitat.MaximumAverageFloat)
                {
                    cell.Failure = Failure.TooRough;
                    cell.Layers = 0;
                    return;
                }
            }

            float floorCentre = planeCentre + habitat.MinimumHeightAboveSeabed;
            float halfX = (cell.X.Intervals * 0.5f + edgeSamples) * SampleSpacing;
            float halfZ = (cell.Z.Intervals * 0.5f + edgeSamples) * SampleSpacing;
            float highestFloor = floorCentre + Mathf.Abs(slopeX) * halfX + Mathf.Abs(slopeZ) * halfZ;
            float thickness = Mathf.Min(habitat.MaximumHeightAboveSeabed - habitat.MinimumHeightAboveSeabed,
                WaterSurfaceY - habitat.MinimumDepthBelowSurface - highestFloor);
            if (thickness < habitat.MinimumThickness)
            {
                return;
            }

            cell.SlopeX = slopeX;
            cell.SlopeZ = slopeZ;
            cell.BottomY = floorCentre;
            cell.TopY = floorCentre + thickness;
            cell.HalfReachX = halfX;
            cell.HalfReachZ = halfZ;
            cell.CeilingY = cell.TopY;
            if (habitat.Stacks)
            {
                // A stack can blend its boxes from the tilted floor to a level top (see CreateStack), so it may
                // reach the level surface limit rather than stopping where its tilted top meets it.
                cell.CeilingY = WaterSurfaceY - habitat.MinimumDepthBelowSurface;
            }
        }

        // Highest seabed sample after removing the given slopes, i.e. the height at the cell's centre of the lowest
        // plane with those slopes that clears every sample.
        private static float HighestAbovePlane(SeabedSamples samples, int firstX, int lastX, int firstZ, int lastZ, int stride,
            float centreX, float centreZ, float slopeX, float slopeZ)
        {
            float highest = float.NegativeInfinity;
            for (int z = firstZ; z <= lastZ; z += stride)
            {
                float dz = (z - centreZ) * SampleSpacing;
                for (int x = firstX; x <= lastX; x += stride)
                {
                    float dx = (x - centreX) * SampleSpacing;
                    highest = Mathf.Max(highest, samples.Heights[z, x] - slopeX * dx - slopeZ * dz);
                }
            }
            return highest;
        }

        private static float MeanHeight(SeabedSamples samples, int firstX, int lastX, int firstZ, int lastZ,
            float centreX, float centreZ, float slopeX, float slopeZ)
        {
            double sum = 0.0;
            int count = 0;
            for (int z = firstZ; z <= lastZ; z++)
            {
                float dz = (z - centreZ) * SampleSpacing;
                for (int x = firstX; x <= lastX; x++)
                {
                    float dx = (x - centreX) * SampleSpacing;
                    sum += samples.Heights[z, x] - slopeX * dx - slopeZ * dz;
                    count++;
                }
            }
            return (float)(sum / count);
        }

        // The habitat's level vertical range above a seabed at the given height, or why it has none.
        private static Failure Evaluate(Habitat habitat, float highestSeabed, out float bottomY, out float topY)
        {
            float shallowestWaterDepth = WaterSurfaceY - highestSeabed;
            bottomY = 0.0f;
            topY = 0.0f;
            if (shallowestWaterDepth < habitat.MinimumWaterDepth) return Failure.TooShallow;
            if (shallowestWaterDepth > habitat.MaximumWaterDepth) return Failure.TooDeep;

            if (habitat.FixedLayer)
            {
                bottomY = habitat.FixedBottomY;
                topY = habitat.FixedTopY;
                return Failure.None;
            }

            bottomY = Mathf.Max(highestSeabed + habitat.MinimumHeightAboveSeabed,
                WaterSurfaceY - habitat.MaximumDepthBelowSurface);
            topY = Mathf.Min(highestSeabed + habitat.MaximumHeightAboveSeabed,
                WaterSurfaceY - habitat.MinimumDepthBelowSurface);
            if (topY - bottomY < habitat.MinimumThickness) return Failure.NoRoom;
            return Failure.None;
        }

        private static string DescribeFailure(Habitat habitat, Failure failure)
        {
            if (failure == Failure.TooShallow)
            {
                return "too shallow here, needs " + habitat.MinimumWaterDepth.ToString("0") + " m+ of water";
            }
            if (failure == Failure.TooDeep)
            {
                return "too deep here, needs under " + habitat.MaximumWaterDepth.ToString("0") + " m";
            }
            if (failure == Failure.TooRough)
            {
                return "seabed too rough here";
            }
            if (failure == Failure.NotPlaced)
            {
                return "none of its spots in this area";
            }
            return "not enough open water here";
        }

        // Places a box whose floor passes through floorCentre with the given slope, the given vertical thickness and a
        // footprint of widthX by widthZ seen from above. A flat box has zero slopes.
        private static void CreateBox(Transform parent, string habitatName, int number, Vector3 floorCentre, float widthX,
            float widthZ, float verticalThickness, float slopeX, float slopeZ)
        {
            Vector3 normal = new Vector3(-slopeX, 1.0f, -slopeZ).normalized;
            float thickness = verticalThickness * normal.y;
            GameObject boundsObject = new GameObject(habitatName + " " + number);
            boundsObject.tag = "BoidBounds";
            boundsObject.transform.SetParent(parent, false);
            // The local z axis runs north-south along the slope; the local x axis then also leans a little north or
            // south on a slope that falls both ways, so the box is shortened along z to keep its floor in the cell.
            Quaternion rotation = Quaternion.LookRotation(new Vector3(0.0f, slopeZ, 1.0f), normal);
            Vector3 right = rotation * Vector3.right;
            Vector3 forward = rotation * Vector3.forward;
            float sizeX = widthX / right.x;
            float sizeZ = (widthZ - sizeX * Mathf.Abs(right.z)) / forward.z;
            Debug.Assert(sizeZ > 0.0f, "A slope too steep in both directions leaves no room for a box.");
            boundsObject.transform.SetPositionAndRotation(floorCentre + normal * (thickness * 0.5f), rotation);
            BoxCollider collider = boundsObject.AddComponent<BoxCollider>();
            collider.size = new Vector3(sizeX, thickness, sizeZ);
            collider.isTrigger = true;
            BoidBounds bounds = boundsObject.AddComponent<BoidBounds>();
            bounds.HabitatName = habitatName;
            bounds.Hardness = Hardness;
            bounds.SourceCollider = collider;
        }
    }
}
