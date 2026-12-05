using System.IO;

using UnityEditor;
using UnityEditor.SceneManagement;

using UnityEngine;
using UnityEngine.SceneManagement;

namespace Simph.Unity
{
    /// <summary>
    /// Opens the motion bench scene: an AppRoot and the bench panel, nothing of v1, so
    /// that v1's own daemons (which use the same MBC port) are not started beside it.
    /// Made by this menu the first time, then kept in the project.
    /// </summary>
    internal static class MotionBenchScene
    {
        private const string Folder = "Assets/Simph/Scenes";
        private const string ScenePath = Folder + "/MotionBench.unity";

        [MenuItem("Simph/Motion bench/Open the bench scene")]
        private static void Open()
        {
            if (EditorApplication.isPlaying)
            {
                Debug.LogWarning("Motion bench: leave Play mode first.");
                return;
            }

            // Never asks to save or discard someone's work: it leaves it alone.
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var open = SceneManager.GetSceneAt(i);
                if (open.isDirty)
                {
                    Debug.LogWarning($"Motion bench: the scene {open.name} has unsaved changes; save or discard them " +
                                     "first. Nothing was changed.");
                    return;
                }
            }

            if (File.Exists(ScenePath))
            {
                EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
                return;
            }

            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
            var root = new GameObject("AppRoot");
            root.AddComponent<AppRoot>();
            root.AddComponent<MotionBenchPanel>();

            Directory.CreateDirectory(Folder);
            EditorSceneManager.SaveScene(scene, ScenePath);
            Debug.Log($"Motion bench: made {ScenePath}. Press Play; AppRoot starts the daemon with the simulated MBC " +
                      "unless one runs (uncheck Simulated Mbc on AppRoot for the platform).");
        }
    }
}
