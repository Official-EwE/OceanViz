#if UNITY_EDITOR
using UnityEditor;
using UnityEditor.SceneManagement;

/// <summary>
/// Owns the Play Mode start scene. After every editor reload it applies the scene chosen in
/// Tools > Set Play Mode Start Scene, or Assets/Scenes/Main/Main.unity when nothing was chosen.
/// The choice is stored per user and per project in EditorUserSettings, so it survives recompiles
/// and editor restarts without being shared through version control.
/// </summary>
[InitializeOnLoad]
public static class DefaultSceneLoader
{
    public const string MainScenePath = "Assets/Scenes/Main/Main.unity";
    private const string StartScenePathKey = "OceanViz.PlayModeStartScenePath";

    static DefaultSceneLoader()
    {
        string savedPath = EditorUserSettings.GetConfigValue(StartScenePathKey);
        if (!string.IsNullOrEmpty(savedPath))
        {
            SceneAsset savedScene = AssetDatabase.LoadAssetAtPath<SceneAsset>(savedPath);
            if (savedScene != null)
            {
                EditorSceneManager.playModeStartScene = savedScene;
                return;
            }

            UnityEngine.Debug.LogWarning("DefaultSceneLoader: Saved Play Mode start scene no longer exists at " + savedPath + ". Using " + MainScenePath + " instead.");
            EditorUserSettings.SetConfigValue(StartScenePathKey, null);
        }

        ApplyMainScene();
    }

    /// <summary>
    /// Makes the given scene the Play Mode start scene and remembers it across recompiles.
    /// </summary>
    public static void SetStartScene(SceneAsset scene)
    {
        UnityEngine.Debug.Assert(scene != null, "DefaultSceneLoader.SetStartScene requires a scene.");
        string scenePath = AssetDatabase.GetAssetPath(scene);
        UnityEngine.Debug.Assert(!string.IsNullOrEmpty(scenePath), "DefaultSceneLoader.SetStartScene requires a scene asset saved in the project.");

        EditorUserSettings.SetConfigValue(StartScenePathKey, scenePath);
        EditorSceneManager.playModeStartScene = scene;
    }

    /// <summary>
    /// Forgets the chosen start scene and returns to Main.unity.
    /// </summary>
    public static void ResetToMainScene()
    {
        EditorUserSettings.SetConfigValue(StartScenePathKey, null);
        ApplyMainScene();
    }

    private static void ApplyMainScene()
    {
        SceneAsset mainScene = AssetDatabase.LoadAssetAtPath<SceneAsset>(MainScenePath);
        UnityEngine.Debug.Assert(mainScene != null, "DefaultSceneLoader: Could not find main scene at path: " + MainScenePath);
        EditorSceneManager.playModeStartScene = mainScene;
    }
}
#endif
