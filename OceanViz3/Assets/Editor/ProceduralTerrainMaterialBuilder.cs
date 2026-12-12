using System;
using UnityEditor;
using UnityEngine;

namespace OceanViz3.Editor
{
    /// <summary>
    /// Builds the procedural seabed's own terrain layers, the runtime palette and its anti-tiling, height-blended
    /// terrain material. Handmade location layers are never used or modified.
    /// Run Tools/TerrainSurfaces/prepare_procedural_surfaces.py first; it writes the surface textures and mask maps.
    /// </summary>
    public static class ProceduralTerrainMaterialBuilder
    {
        private const string PalettePath = "Assets/Resources/ProceduralTerrainMaterials.asset";
        private const string MaterialPath = "Assets/Resources/ProceduralTerrainLit.mat";
        private const string LayerFolder = "Assets/ProceduralTerrain/Layers";
        private const string SurfaceFolder = "Assets/EnvironmentSurfaces";
        /// <summary>Highest smoothness any procedural layer may reach. The source textures were measured in air,
        /// where wet or polished rock gives clear highlights. Under water a surface reflects far less (water and
        /// rock bend light almost alike), so the textures' smoothness is squeezed into 0 to this value. The relative
        /// variation inside each texture is kept.</summary>
        private const float UnderwaterSmoothnessCap = 0.1f;

        /// <summary>One procedural layer. Height min/max place the surface's 0-1 mask height on the shared
        /// height-blend and parallax scale: higher layers poke through lower ones, wider ranges look deeper.
        /// Brightness scales the base colour, e.g. to keep pale rock from washing out in bright shallow water.
        /// Rotation range (rocks only) limits how far the anti-tiling turns the texture either side of upright:
        /// 180 is fully random, a small range keeps bedding and joints of layered rock running one way.
        /// Patch scale (rocks only) sizes the anti-tiling patches: 1 gives patches about 0.3 texture repeats across,
        /// larger values show bigger unbroken pieces of rock with large slabs and joints.</summary>
        private readonly struct SurfaceLayer
        {
            public readonly string LayerName;
            public readonly string Surface;
            public readonly float TileSize;
            public readonly float NormalScale;
            public readonly float HeightMin;
            public readonly float HeightMax;
            public readonly float Brightness;
            public readonly float RotationRangeDegrees;
            public readonly float PatchScale;
            public readonly SeabedMaterial Material;

            public SurfaceLayer(string layerName, string surface, float tileSize, float normalScale, float heightMin, float heightMax, float brightness, SeabedMaterial material, float rotationRangeDegrees = 180.0f, float patchScale = 1.0f)
            {
                PatchScale = patchScale;
                LayerName = layerName;
                Surface = surface;
                TileSize = tileSize;
                NormalScale = normalScale;
                HeightMin = heightMin;
                HeightMax = heightMax;
                Brightness = brightness;
                RotationRangeDegrees = rotationRangeDegrees;
                Material = material;
            }

            public string LayerPath => LayerFolder + "/" + LayerName + ".terrainlayer";
            public string TexturePath(string map) => SurfaceFolder + "/" + Surface + "/Textures/" + Surface + "_" + map + ".png";
        }

        // One rock layer per SeabedRockType, in enum order. Brightness evens out how light the rocks are, so pale
        // rock does not wash out in bright shallow water and dark rock stays readable at depth.
        private static readonly SurfaceLayer[] Rocks =
        {
            new SurfaceLayer("ProceduralRock", "Marble Rock 01", 2.5f, 1.0f, 0.3f, 0.95f, 0.35f, SeabedMaterial.Rock),
            new SurfaceLayer("ProceduralRockGranite", "Tiger Rock", 2.5f, 1.0f, 0.3f, 0.95f, 0.6f, SeabedMaterial.Rock),
            new SurfaceLayer("ProceduralRockBasalt", "Dark Rock", 2.5f, 1.0f, 0.3f, 0.95f, 1.0f, SeabedMaterial.Rock),
            new SurfaceLayer("ProceduralRockLimestone", "Rock 2", 2.5f, 1.0f, 0.3f, 0.95f, 0.4f, SeabedMaterial.Rock),
            new SurfaceLayer("ProceduralRockSandstone", "Rock Face 03", 3.5f, 1.0f, 0.3f, 0.95f, 0.45f, SeabedMaterial.Rock),
            new SurfaceLayer("ProceduralRockMudstone", "Rock Surface", 4.0f, 1.0f, 0.3f, 0.95f, 0.5f, SeabedMaterial.Rock)
        };
        private static readonly SurfaceLayer Sand = new SurfaceLayer("ProceduralSand", "Rippled Sand", 2.0f, 2.0f, 0.3f, 0.6f, 1.0f, SeabedMaterial.Sand);
        private static readonly SurfaceLayer Coarse = new SurfaceLayer("ProceduralGravel", "Shoreline Beach Rocks", 3.0f, 2.0f, 0.3f, 0.75f, 1.0f, SeabedMaterial.Gravel);
        private static readonly SurfaceLayer Mud = new SurfaceLayer("ProceduralMud", "Brown Mud 02", 2.0f, 1.0f, 0.15f, 0.45f, 1.0f, SeabedMaterial.Mud);

        [MenuItem("Tools/OceanViz/Rebuild Procedural Material Palette")]
        public static void Rebuild()
        {
            ProceduralTerrainMaterials palette = AssetDatabase.LoadAssetAtPath<ProceduralTerrainMaterials>(PalettePath);
            if (palette == null)
            {
                palette = ScriptableObject.CreateInstance<ProceduralTerrainMaterials>();
                AssetDatabase.CreateAsset(palette, PalettePath);
            }
            Debug.Assert(Rocks.Length == ProceduralTerrainMaterials.RockTypeCount, "Every seabed rock type needs one rock surface.");
            palette.rocks = new TerrainLayer[Rocks.Length];
            palette.rockRotationRangesDegrees = new float[Rocks.Length];
            palette.rockPatchScales = new float[Rocks.Length];
            for (int rockType = 0; rockType < Rocks.Length; rockType++)
            {
                palette.rockPatchScales[rockType] = Rocks[rockType].PatchScale;
                palette.rocks[rockType] = BuildLayer(Rocks[rockType]);
                palette.rockRotationRangesDegrees[rockType] = Rocks[rockType].RotationRangeDegrees;
            }
            palette.sand = BuildLayer(Sand);
            palette.coarse = BuildLayer(Coarse);
            palette.mud = BuildLayer(Mud);
            palette.terrainMaterial = LoadOrCreateTerrainMaterial();
            EditorUtility.SetDirty(palette);
            AssetDatabase.SaveAssetIfDirty(palette);
            // Placement reads materials through the catalog, so keep it in step with the palette.
            SeabedMaterialCatalogBuilder.Rebuild();
        }

        private static TerrainLayer BuildLayer(SurfaceLayer surface)
        {
            Texture2D albedo = LoadTexture(surface.TexturePath("BaseColor"), TextureImporterType.Default, true);
            Texture2D normal = LoadTexture(surface.TexturePath("Normal"), TextureImporterType.NormalMap, false);
            Texture2D mask = LoadTexture(surface.TexturePath("Mask"), TextureImporterType.Default, false);

            if (!AssetDatabase.IsValidFolder(LayerFolder))
            {
                AssetDatabase.CreateFolder("Assets", "ProceduralTerrain");
                AssetDatabase.CreateFolder("Assets/ProceduralTerrain", "Layers");
            }
            TerrainLayer layer = AssetDatabase.LoadAssetAtPath<TerrainLayer>(surface.LayerPath);
            if (layer == null)
            {
                layer = new TerrainLayer();
                AssetDatabase.CreateAsset(layer, surface.LayerPath);
            }
            layer.diffuseTexture = albedo;
            layer.normalMapTexture = normal;
            layer.maskMapTexture = mask;
            layer.tileSize = new Vector2(surface.TileSize, surface.TileSize);
            layer.tileOffset = Vector2.zero;
            layer.normalScale = surface.NormalScale;
            layer.diffuseRemapMin = Vector4.zero;
            layer.diffuseRemapMax = new Vector4(surface.Brightness, surface.Brightness, surface.Brightness, 1.0f);
            layer.metallic = 0.0f;
            layer.smoothness = 0.0f;
            // Mask channels: R metallic, G occlusion, B height, A smoothness.
            layer.maskMapRemapMin = new Vector4(0.0f, 0.0f, surface.HeightMin, 0.0f);
            layer.maskMapRemapMax = new Vector4(1.0f, 1.0f, surface.HeightMax, UnderwaterSmoothnessCap);
            EditorUtility.SetDirty(layer);
            AssetDatabase.SaveAssetIfDirty(layer);
            // The seabed material catalog reads each layer's material from this label.
            AssetDatabase.SetLabels(layer, new[] { SeabedMaterialCatalogBuilder.LabelFor(surface.Material) });
            return layer;
        }

        private static Texture2D LoadTexture(string path, TextureImporterType type, bool sRGB)
        {
            TextureImporter importer = AssetImporter.GetAtPath(path) as TextureImporter;
            if (importer == null) throw new InvalidOperationException("Missing procedural surface texture (run prepare_procedural_surfaces.py): " + path);
            if (importer.textureType != type || importer.sRGBTexture != sRGB || importer.maxTextureSize != 2048)
            {
                importer.textureType = type;
                importer.sRGBTexture = sRGB;
                importer.maxTextureSize = 2048;
                importer.SaveAndReimport();
            }
            return AssetDatabase.LoadAssetAtPath<Texture2D>(path);
        }

        // Keeps tuned anti-tiling, height and parallax values on an existing material; only the shader and keywords are enforced.
        private static Material LoadOrCreateTerrainMaterial()
        {
            Shader shader = Shader.Find("OceanViz/Procedural Terrain Lit");
            if (shader == null) throw new InvalidOperationException("Missing shader: OceanViz/Procedural Terrain Lit");
            Material material = AssetDatabase.LoadAssetAtPath<Material>(MaterialPath);
            if (material == null)
            {
                material = new Material(shader);
                AssetDatabase.CreateAsset(material, MaterialPath);
            }
            material.shader = shader;
            // All four layers have normal and mask maps; per-pixel normals match URP's default terrain material.
            material.EnableKeyword("_NORMALMAP");
            material.EnableKeyword("_TERRAIN_INSTANCED_PERPIXEL_NORMAL");
            material.SetFloat("_EnableInstancedPerPixelNormal", 1.0f);
            material.EnableKeyword("_MASKMAP");
            material.EnableKeyword("_TERRAIN_BLEND_HEIGHT");
            material.SetFloat("_EnableHeightBlend", 1.0f);
            material.EnableKeyword("_TERRAIN_PARALLAX");
            EditorUtility.SetDirty(material);
            AssetDatabase.SaveAssetIfDirty(material);
            return material;
        }
    }
}
