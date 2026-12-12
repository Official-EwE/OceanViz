#if UNITY_EDITOR
using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace OceanViz3.Editor
{
    public static class OceanVizBuildContentBuilder
    {
        public static BuildReport Build(OceanVizBuildContentPreset preset, string outputFolder)
        {
            OceanVizBuildContentCatalog.ValidateOrThrow(preset);

            Debug.Assert(!string.IsNullOrEmpty(outputFolder), "OceanVizBuildContentBuilder: Output folder is required.");
            if (string.IsNullOrEmpty(outputFolder))
            {
                throw new ArgumentException("Output folder is required.", nameof(outputFolder));
            }

            Directory.CreateDirectory(outputFolder);

            BuildTarget buildTarget = EditorUserBuildSettings.activeBuildTarget;
            string outputPath = GetBuildOutputPath(outputFolder, buildTarget);
            string[] scenePaths = OceanVizBuildContentCatalog.GetBuildScenePaths(preset).ToArray();
            Debug.Assert(scenePaths.Length > 2, "OceanVizBuildContentBuilder: Expected Main, the procedural shell, and at least one selected authored location scene.");
            Debug.Log("OceanViz build content preset scene list:\n" + string.Join("\n", scenePaths));

            BuildPlayerOptions buildPlayerOptions = new BuildPlayerOptions();
            buildPlayerOptions.scenes = scenePaths;
            buildPlayerOptions.locationPathName = outputPath;
            buildPlayerOptions.target = buildTarget;
            buildPlayerOptions.options = BuildOptions.None;

            // BuildPlayer can unload assets nothing else references, including a preset loaded only for this build,
            // so the preset is loaded again by its path for trimming.
            string presetPath = AssetDatabase.GetAssetPath(preset);
            Debug.Assert(!string.IsNullOrEmpty(presetPath), "OceanVizBuildContentBuilder: The preset must be a saved asset.");
            BuildReport report = BuildPipeline.BuildPlayer(buildPlayerOptions);
            bool buildSucceeded = report.summary.result == BuildResult.Succeeded;
            Debug.Assert(buildSucceeded, "OceanVizBuildContentBuilder: Build failed with result " + report.summary.result + ".");

            if (!buildSucceeded)
            {
                throw new InvalidOperationException("Build failed with result " + report.summary.result + ".");
            }

            preset = AssetDatabase.LoadAssetAtPath<OceanVizBuildContentPreset>(presetPath);
            Debug.Assert(preset != null, "OceanVizBuildContentBuilder: The preset could not be reloaded from " + presetPath + ".");
            string builtStreamingAssetsPath = GetBuiltStreamingAssetsPath(outputPath, outputFolder, buildTarget);
            OceanVizBuildContentTrimmer.TrimBuiltStreamingAssets(builtStreamingAssetsPath, preset);

            Debug.Log("OceanViz build content preset build completed: " + outputPath);
            return report;
        }

        public static string GetBuildOutputPath(string outputFolder, BuildTarget buildTarget)
        {
            string productName = Application.productName;
            Debug.Assert(!string.IsNullOrEmpty(productName), "OceanVizBuildContentBuilder: Application.productName is required.");

            if (buildTarget == BuildTarget.StandaloneWindows || buildTarget == BuildTarget.StandaloneWindows64)
            {
                return Path.Combine(outputFolder, productName + ".exe");
            }

            if (buildTarget == BuildTarget.StandaloneLinux64)
            {
                return Path.Combine(outputFolder, productName + ".x86_64");
            }

            if (buildTarget == BuildTarget.StandaloneOSX)
            {
                return Path.Combine(outputFolder, productName + ".app");
            }

            return Path.Combine(outputFolder, productName);
        }

        public static string GetBuiltStreamingAssetsPath(string outputPath, string outputFolder, BuildTarget buildTarget)
        {
            string productName = Application.productName;

            if (buildTarget == BuildTarget.StandaloneOSX)
            {
                return Path.Combine(outputPath, "Contents", "Resources", "Data", "StreamingAssets");
            }

            if (buildTarget == BuildTarget.StandaloneWindows ||
                buildTarget == BuildTarget.StandaloneWindows64 ||
                buildTarget == BuildTarget.StandaloneLinux64)
            {
                return Path.Combine(outputFolder, productName + "_Data", "StreamingAssets");
            }

            return Path.Combine(outputFolder, productName + "_Data", "StreamingAssets");
        }
    }
}
#endif
