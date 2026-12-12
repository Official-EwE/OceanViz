using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace OceanViz3.Editor
{
    /// <summary>
    /// Bakes boid bounds for the fish habitats handmade locations do not author by hand (Near Bottom and Deep Water)
    /// into each handmade location scene, using the same rules as generated locations over the scene's terrain.
    /// Locations are discovered like the app and build presets do: every folder in StreamingAssets/Locations,
    /// with its scene of the same name under Assets/Scenes/Locations. A location without a scene stops the
    /// whole bake with a logged error before any scene is changed.
    /// The boxes are ordinary scene objects under a "Generated BoidBounds" root, which a run replaces when the baked
    /// boxes differ from it, so hand edits to that root are lost on the next bake. Scenes whose boxes did not change
    /// are left unsaved, keeping their files untouched. The summary is written to
    /// Library/HandmadeLocationHabitatBaker.txt.
    /// </summary>
    public static class HandmadeLocationHabitatBaker
    {
        private const string ResultPath = "Library/HandmadeLocationHabitatBaker.txt";
        private const string GeneratedRootName = "Generated BoidBounds";
        private static readonly string[] BakedHabitats = { "Near Bottom", "Deep Water" };

        [MenuItem("Tools/OceanViz/Bake Generated Habitat Bounds Into Handmade Locations")]
        public static void Bake()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                Debug.LogError("[HandmadeLocationHabitatBaker] Exit Play Mode before baking handmade habitat bounds.");
                return;
            }
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                if (SceneManager.GetSceneAt(i).isDirty)
                {
                    Debug.LogError("[HandmadeLocationHabitatBaker] Save or discard changes to " + SceneManager.GetSceneAt(i).path + " first.");
                    return;
                }
            }

            List<string> locations = OceanVizBuildContentCatalog.GetLocationFolderNames();
            List<string> scenePaths = new List<string>();
            foreach (string location in locations)
            {
                string scenePath = OceanVizBuildContentCatalog.GetLocationScenePath(location, false);
                if (scenePath.Length == 0)
                {
                    Debug.LogError("[HandmadeLocationHabitatBaker] Location " + location + " needs exactly one scene named " + location +
                                   ".unity under Assets/Scenes/Locations. Nothing was baked.");
                    return;
                }
                scenePaths.Add(scenePath);
            }

            SceneSetup[] previousScenes = EditorSceneManager.GetSceneManagerSetup();
            StringBuilder report = new StringBuilder();
            for (int i = 0; i < locations.Count; i++)
            {
                string location = locations[i];
                string path = scenePaths[i];
                Scene scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                report.Append(location).Append(": ").Append(BakeScene(scene, out bool changed));
                if (changed)
                {
                    bool saved = EditorSceneManager.SaveScene(scene);
                    Debug.Assert(saved, "Saving " + path + " failed.");
                    report.Append("updated\n");
                }
                else
                {
                    report.Append("unchanged\n");
                }
            }
            if (previousScenes.Length > 0)
            {
                EditorSceneManager.RestoreSceneManagerSetup(previousScenes);
            }

            System.IO.File.WriteAllText(ResultPath, report.ToString());
            Debug.Log("[HandmadeLocationHabitatBaker]\n" + report);
        }

        // Bakes into a new root. When its boxes match the scene's current ones, the new root is discarded and the
        // scene left untouched, since recreated objects get new file IDs and would rewrite the scene file for nothing.
        private static string BakeScene(Scene scene, out bool changed)
        {
            List<Terrain> terrains = new List<Terrain>();
            GameObject previousRoot = null;
            foreach (GameObject root in scene.GetRootGameObjects())
            {
                if (root.name == GeneratedRootName)
                {
                    Debug.Assert(previousRoot == null, scene.path + " has more than one " + GeneratedRootName + " root.");
                    previousRoot = root;
                    continue;
                }
                terrains.AddRange(root.GetComponentsInChildren<Terrain>(true));
            }
            Debug.Assert(terrains.Count > 0, scene.path + " has no terrain to bake habitats over.");

            GameObject generatedRoot = new GameObject(GeneratedRootName);
            SceneManager.MoveGameObjectToScene(generatedRoot, scene);
            Dictionary<string, string> unavailable = new Dictionary<string, string>();
            Dictionary<string, int> counts = ProceduralBoidHabitats.CreateBounds(terrains, generatedRoot.transform, BakedHabitats, unavailable);
            changed = previousRoot == null || !SameBounds(previousRoot.transform, generatedRoot.transform);
            if (changed)
            {
                if (previousRoot != null)
                {
                    Object.DestroyImmediate(previousRoot);
                }
                EditorSceneManager.MarkSceneDirty(scene);
            }
            else
            {
                Object.DestroyImmediate(generatedRoot);
            }

            StringBuilder summary = new StringBuilder();
            foreach (string habitat in BakedHabitats)
            {
                if (counts.TryGetValue(habitat, out int count))
                {
                    summary.Append(habitat).Append(' ').Append(count).Append(" boxes; ");
                }
                else
                {
                    summary.Append(habitat).Append(" none (").Append(unavailable[habitat]).Append("); ");
                }
            }
            return summary.ToString();
        }

        // True when both roots hold the same boxes in the same order: names, placement, collider and bounds settings.
        private static bool SameBounds(Transform previous, Transform baked)
        {
            const float tolerance = 0.0001f;
            if (previous.childCount != baked.childCount) return false;
            for (int i = 0; i < baked.childCount; i++)
            {
                Transform a = previous.GetChild(i);
                Transform b = baked.GetChild(i);
                BoxCollider colliderA = a.GetComponent<BoxCollider>();
                BoxCollider colliderB = b.GetComponent<BoxCollider>();
                BoidBounds boundsA = a.GetComponent<BoidBounds>();
                BoidBounds boundsB = b.GetComponent<BoidBounds>();
                Debug.Assert(colliderB != null && boundsB != null, "Baked boxes need a BoxCollider and BoidBounds.");
                if (colliderA == null || boundsA == null) return false;
                if (a.name != b.name || a.tag != b.tag) return false;
                if (Vector3.Distance(a.localPosition, b.localPosition) > tolerance) return false;
                if (Quaternion.Angle(a.localRotation, b.localRotation) > tolerance) return false;
                if (Vector3.Distance(colliderA.size, colliderB.size) > tolerance) return false;
                if (Vector3.Distance(colliderA.center, colliderB.center) > tolerance) return false;
                if (colliderA.isTrigger != colliderB.isTrigger) return false;
                if (boundsA.HabitatName != boundsB.HabitatName || boundsA.Hardness != boundsB.Hardness) return false;
            }
            return true;
        }
    }
}
