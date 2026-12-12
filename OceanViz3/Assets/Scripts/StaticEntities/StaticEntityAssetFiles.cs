using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEngine;

namespace OceanViz3
{
/// <summary>
/// Resolves the files of one static species folder in StreamingAssets/StaticEntities/{preset name}.
/// Shared by the preset validator and the runtime loader so both follow the same naming rules:
/// model1.glb, model2.glb, ... are mesh variants (numbered from 1 without gaps), base_color.png and normal.png
/// are required, and metallic.png, roughness.png and emission.png are optional.
/// </summary>
public sealed class StaticEntityAssetFiles
{
    public const string FolderName = "StaticEntities";
    public const string BaseColorFileName = "base_color.png";
    public const string NormalFileName = "normal.png";
    public const string MetallicFileName = "metallic.png";
    public const string RoughnessFileName = "roughness.png";
    public const string EmissionFileName = "emission.png";

    private static readonly Regex ModelVariantFileNamePattern =
        new Regex(@"^model(\d+)\.glb$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ModelVariantLodFileNamePattern =
        new Regex(@"^model(\d+)_LOD([12])\.glb$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public string FolderPath { get; private set; }

    /// <summary>Mesh variant paths ordered model1.glb, model2.glb, ... Always contains at least one path.</summary>
    public string[] ModelVariantPaths { get; private set; }

    /// <summary>
    /// Number of LOD levels available (1 when only modelN.glb exists; 2 or 3 when modelN_LOD1.glb / modelN_LOD2.glb exist).
    /// </summary>
    public int LodCount { get; private set; }

    /// <summary>
    /// Flattened LOD paths indexed by lodLevel * VariantCount + variantIndex.
    /// When a variant lacks an authored higher LOD file, it falls back to the previous available LOD level.
    /// </summary>
    public string[] ModelLodPaths { get; private set; }

    public string GetModelPath(int variantIndex, int lodLevel)
    {
        Debug.Assert(variantIndex >= 0 && variantIndex < ModelVariantPaths.Length, "[StaticEntityAssetFiles] Variant index out of range.");
        Debug.Assert(lodLevel >= 0 && lodLevel < LodCount, "[StaticEntityAssetFiles] LOD level out of range.");
        return ModelLodPaths[lodLevel * ModelVariantPaths.Length + variantIndex];
    }

    public string BaseColorPath { get; private set; }
    public string NormalPath { get; private set; }

    /// <summary>Optional metallic map path (red channel), or null when the folder has none.</summary>
    public string MetallicPath { get; private set; }

    /// <summary>Optional roughness map path (red channel, converted to smoothness by the shader), or null.</summary>
    public string RoughnessPath { get; private set; }

    /// <summary>Optional emission map path, or null when the folder has none.</summary>
    public string EmissionPath { get; private set; }

    /// <summary>Files in the folder that the loader ignores (Unity .meta files excluded).</summary>
    public string[] UnrecognizedFileNames { get; private set; }

    /// <summary>
    /// Resolves the asset folder of a static preset. Returns false with a readable error when the folder
    /// is missing a required file or its model variants are not numbered model1.glb, model2.glb, ... without gaps.
    /// </summary>
    public static bool TryResolve(string presetName, out StaticEntityAssetFiles files, out string error)
    {
        Debug.Assert(!string.IsNullOrEmpty(presetName), "[StaticEntityAssetFiles] Preset name must not be empty.");
        files = null;
        string folderPath = Path.Combine(Application.streamingAssetsPath, FolderName, presetName);
        if (!Directory.Exists(folderPath))
        {
            error = "asset folder not found: " + folderPath;
            return false;
        }

        var modelVariantsByNumber = new SortedDictionary<int, string>();
        var lod1ByNumber = new Dictionary<int, string>();
        var lod2ByNumber = new Dictionary<int, string>();
        var unrecognizedFileNames = new List<string>();
        var result = new StaticEntityAssetFiles { FolderPath = folderPath };
        foreach (string filePath in Directory.GetFiles(folderPath))
        {
            string fileName = Path.GetFileName(filePath);
            if (fileName.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Match modelMatch = ModelVariantFileNamePattern.Match(fileName);
            Match lodMatch = ModelVariantLodFileNamePattern.Match(fileName);
            if (modelMatch.Success)
            {
                modelVariantsByNumber[int.Parse(modelMatch.Groups[1].Value)] = filePath;
            }
            else if (lodMatch.Success)
            {
                int variantNumber = int.Parse(lodMatch.Groups[1].Value);
                int lodNumber = int.Parse(lodMatch.Groups[2].Value);
                if (lodNumber == 1)
                {
                    lod1ByNumber[variantNumber] = filePath;
                }
                else
                {
                    lod2ByNumber[variantNumber] = filePath;
                }
            }
            else if (IsFileName(fileName, BaseColorFileName))
            {
                result.BaseColorPath = filePath;
            }
            else if (IsFileName(fileName, NormalFileName))
            {
                result.NormalPath = filePath;
            }
            else if (IsFileName(fileName, MetallicFileName))
            {
                result.MetallicPath = filePath;
            }
            else if (IsFileName(fileName, RoughnessFileName))
            {
                result.RoughnessPath = filePath;
            }
            else if (IsFileName(fileName, EmissionFileName))
            {
                result.EmissionPath = filePath;
            }
            else
            {
                unrecognizedFileNames.Add(fileName);
            }
        }

        if (modelVariantsByNumber.Count == 0)
        {
            error = "model1.glb not found in " + folderPath;
            return false;
        }

        var modelVariantPaths = new List<string>(modelVariantsByNumber.Count);
        int expectedNumber = 1;
        foreach (KeyValuePair<int, string> variant in modelVariantsByNumber)
        {
            if (variant.Key != expectedNumber)
            {
                error = "model" + expectedNumber + ".glb is missing in " + folderPath +
                        ". Mesh variants must be numbered model1.glb, model2.glb, ... without gaps.";
                return false;
            }
            modelVariantPaths.Add(variant.Value);
            expectedNumber++;
        }

        if (result.BaseColorPath == null)
        {
            error = BaseColorFileName + " not found in " + folderPath;
            return false;
        }

        if (result.NormalPath == null)
        {
            error = NormalFileName + " not found in " + folderPath;
            return false;
        }

        result.ModelVariantPaths = modelVariantPaths.ToArray();
        int variantCount = result.ModelVariantPaths.Length;
        bool hasAnyLod1 = false;
        bool hasAnyLod2 = false;
        for (int number = 1; number <= variantCount; number++)
        {
            if (lod1ByNumber.ContainsKey(number))
            {
                hasAnyLod1 = true;
            }
            if (lod2ByNumber.ContainsKey(number))
            {
                hasAnyLod2 = true;
            }
        }

        int lodCount = 1;
        if (hasAnyLod2)
        {
            lodCount = 3;
        }
        else if (hasAnyLod1)
        {
            lodCount = 2;
        }

        result.LodCount = lodCount;
        result.ModelLodPaths = new string[lodCount * variantCount];
        for (int variantIndex = 0; variantIndex < variantCount; variantIndex++)
        {
            int variantNumber = variantIndex + 1;
            string lod0Path = result.ModelVariantPaths[variantIndex];
            result.ModelLodPaths[variantIndex] = lod0Path;
            if (lodCount >= 2)
            {
                string lod1Path = lod0Path;
                if (lod1ByNumber.TryGetValue(variantNumber, out string foundLod1))
                {
                    lod1Path = foundLod1;
                }
                result.ModelLodPaths[variantCount + variantIndex] = lod1Path;
            }
            if (lodCount >= 3)
            {
                string lod2Path = result.ModelLodPaths[variantCount + variantIndex];
                if (lod2ByNumber.TryGetValue(variantNumber, out string foundLod2))
                {
                    lod2Path = foundLod2;
                }
                result.ModelLodPaths[2 * variantCount + variantIndex] = lod2Path;
            }
        }

        result.UnrecognizedFileNames = unrecognizedFileNames.ToArray();
        files = result;
        error = null;
        return true;
    }

    private static bool IsFileName(string fileName, string expectedFileName)
    {
        return string.Equals(fileName, expectedFileName, StringComparison.OrdinalIgnoreCase);
    }
}
}
