using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

/// <summary>
/// Tools > Set Play Mode Start Scene. Picks the scene Play mode starts from; DefaultSceneLoader
/// remembers the choice across recompiles until it is reset to Main.unity.
/// </summary>
public class PlayModeSceneSetter : EditorWindow
{
    private SceneAsset startScene;

    [MenuItem("Tools/Set Play Mode Start Scene")]
    public static void ShowWindow()
    {
        GetWindow<PlayModeSceneSetter>("Set Start Scene");
    }

    private void OnEnable()
    {
        startScene = EditorSceneManager.playModeStartScene;
    }

    private void OnGUI()
    {
        startScene = (SceneAsset)EditorGUILayout.ObjectField("Start Scene", startScene, typeof(SceneAsset), false);

        using (new EditorGUI.DisabledScope(startScene == null))
        {
            if (GUILayout.Button("Set as Play Mode Start Scene"))
            {
                DefaultSceneLoader.SetStartScene(startScene);
                Debug.Log("Play Mode Start Scene set to: " + startScene.name);
            }
        }

        if (GUILayout.Button("Reset to Main Scene"))
        {
            DefaultSceneLoader.ResetToMainScene();
            startScene = EditorSceneManager.playModeStartScene;
            Debug.Log("Play Mode Start Scene reset to: " + DefaultSceneLoader.MainScenePath);
        }
    }
}
