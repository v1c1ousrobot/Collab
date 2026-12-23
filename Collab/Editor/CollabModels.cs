using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityCollab
{
    /// <summary>Creates the player model folder (Assets/CollabPlayerModels) with a sample prefab and a README the first time.</summary>
    [InitializeOnLoad]
    public static class CollabModels
    {
        const string DoneKey = "UnityCollab.sampleDone";

        static CollabModels() { EditorApplication.delayCall += Auto; }

        static void Auto()
        {
            if (EditorPrefs.GetBool(DoneKey, false)) return;
            EditorPrefs.SetBool(DoneKey, true);
            CreateSample(!EditorPrefs.HasKey("UnityCollab.model"));
        }

        public static void EnsureFolder(string path)
        {
            var parts = path.Split('/');
            var cur = parts[0];
            for (int i = 1; i < parts.Length; i++)
            {
                var next = cur + "/" + parts[i];
                if (!AssetDatabase.IsValidFolder(next)) AssetDatabase.CreateFolder(cur, parts[i]);
                cur = next;
            }
        }

        public static void CreateSample(bool select)
        {
            var folder = CollabSettings.ModelFolder;
            EnsureFolder(folder);

            var prefabPath = folder + "/Player_Capsule.prefab";
            if (AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath) == null)
            {
                var ps = EditorSceneManager.NewPreviewScene(); // keeps the open scene untouched
                var root = new GameObject("Player_Capsule");
                SceneManager.MoveGameObjectToScene(root, ps);
                Add(PrimitiveType.Capsule, "Body", root, ps, new Vector3(0, 0.9f, 0), new Vector3(0.6f, 0.9f, 0.6f));
                Add(PrimitiveType.Cube, "Visor", root, ps, new Vector3(0, 1.45f, 0.26f), new Vector3(0.4f, 0.14f, 0.2f));
                PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
                EditorSceneManager.ClosePreviewScene(ps);
            }

            var readme = folder + "/README.txt";
            if (!File.Exists(readme))
                File.WriteAllText(readme,
                    "Collab player models\n" +
                    "--------------------\n" +
                    "Put the prefab of your own player model in this folder, then pick it in Window > Collab > Player > Model.\n" +
                    "Everyone else gets the file through Asset sync and sees you with it.\n\n" +
                    "Tips:\n" +
                    "- The prefab's origin is the player's feet; the model should face +Z (forward).\n" +
                    "- It is placed 1.6 units below the Scene view camera and scaled by the Model scale slider.\n" +
                    "- Colliders and scripts on the model are removed in the preview, so it is safe to use a full character prefab.\n" +
                    "- Choose \"(wireframe capsule)\" in the Model dropdown if you don't want a model.\n");

            AssetDatabase.Refresh();
            if (select)
            {
                CollabSettings.Model = "Player_Capsule";
                CollabHub.SendUserInfo();
            }
        }

        static void Add(PrimitiveType type, string name, GameObject parent, Scene ps, Vector3 pos, Vector3 scale)
        {
            var g = GameObject.CreatePrimitive(type);
            SceneManager.MoveGameObjectToScene(g, ps);
            g.name = name;
            g.transform.SetParent(parent.transform, false);
            g.transform.localPosition = pos;
            g.transform.localScale = scale;
            var col = g.GetComponent<Collider>();
            if (col != null) Object.DestroyImmediate(col);
        }
    }
}
