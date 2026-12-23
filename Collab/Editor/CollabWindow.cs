using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace UnityCollab
{
    /// <summary>Dockable tab: Window > Collab.</summary>
    public class CollabWindow : EditorWindow
    {
        static readonly string[] Tabs = { "Connect", "Player", "Users", "Sync" };
        int tab, unblockIdx;
        Vector2 scroll;

        [MenuItem("Window/Collab")]
        [MenuItem("Tools/Collab/Open window")] // second entry in case a UI/layout asset hides the Window menu
        static void Open() { GetWindow<CollabWindow>("Collab").Show(); }

        void OnEnable() { CollabHub.Changed += Repaint; }
        void OnDisable() { CollabHub.Changed -= Repaint; }

        void OnGUI()
        {
            tab = GUILayout.Toolbar(tab, Tabs, GUILayout.Height(24));
            scroll = EditorGUILayout.BeginScrollView(scroll);
            GUILayout.Space(6);
            switch (tab)
            {
                case 0: DrawConnect(); break;
                case 1: DrawPlayer(); break;
                case 2: DrawUsers(); break;
                case 3: DrawSync(); break;
            }
            EditorGUILayout.EndScrollView();
        }

        // ------------------------------------------------------------ Connect

        void DrawConnect()
        {
            bool busy = CollabHub.Client != null;
            EditorGUILayout.HelpBox(CollabHub.Status, CollabHub.Connected ? MessageType.Info : MessageType.None);

            using (new EditorGUI.DisabledScope(busy))
            {
                CollabSettings.ServerUrl = EditorGUILayout.TextField("Server URL", CollabSettings.ServerUrl);
                CollabSettings.Room = EditorGUILayout.TextField("Room code", CollabSettings.Room);
                CollabSettings.Password = EditorGUILayout.PasswordField("Password", CollabSettings.Password);
            }

            GUILayout.Space(6);
            if (!busy)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Host room", GUILayout.Height(28))) CollabHub.Connect(true);
                    if (GUILayout.Button("Join room", GUILayout.Height(28))) CollabHub.Connect(false);
                }
                EditorGUILayout.HelpBox("Host: creates the room with this code + password (the first host to use a code owns it). " +
                    "Join: asks the host for permission.", MessageType.None);
            }
            else if (GUILayout.Button("Disconnect", GUILayout.Height(28))) CollabHub.Disconnect();

            if (CollabHub.Connected)
            {
                GUILayout.Space(6);
                EditorGUILayout.LabelField("Role", CollabHub.IsHost ? "Host" : "Guest");
                EditorGUILayout.LabelField("Players online", CollabHub.Users.Count.ToString());
            }
        }

        // ------------------------------------------------------------ Player

        void DrawPlayer()
        {
            EditorGUI.BeginChangeCheck();
            CollabSettings.PlayerName = EditorGUILayout.TextField("Name (shown above you)", CollabSettings.PlayerName);
            CollabSettings.PlayerColor = EditorGUILayout.ColorField(new GUIContent("Color", "Used for your name tag and for the outline on objects you select."),
                CollabSettings.PlayerColor, true, false, false);
            CollabSettings.Scale = EditorGUILayout.Slider("Model scale", CollabSettings.Scale, 0.25f, 3f);

            GUILayout.Space(6);
            EditorGUILayout.LabelField("Player model", EditorStyles.boldLabel);
            CollabSettings.ModelFolder = EditorGUILayout.TextField("Model folder", CollabSettings.ModelFolder);

            var names = new List<string> { "(wireframe capsule)" };
            names.AddRange(ListModels());
            int cur = Mathf.Max(0, names.IndexOf(CollabSettings.Model));
            int sel = EditorGUILayout.Popup("Model", cur, names.ToArray());
            CollabSettings.Model = sel == 0 ? "" : names[sel];

            CollabSettings.TintAvatar = EditorGUILayout.Toggle("Tint models with my color", CollabSettings.TintAvatar);
            CollabSettings.ShowNames = EditorGUILayout.Toggle("Show name tags", CollabSettings.ShowNames);
            if (EditorGUI.EndChangeCheck()) CollabHub.SendUserInfo();

            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Create folder + sample model")) CollabModels.CreateSample(true);
                if (GUILayout.Button("Show folder"))
                {
                    var o = AssetDatabase.LoadAssetAtPath<Object>(CollabSettings.ModelFolder);
                    if (o != null) { EditorGUIUtility.PingObject(o); Selection.activeObject = o; }
                }
            }
            EditorGUILayout.HelpBox("Put your own model prefab in the model folder (a README.txt there explains it) and pick it above, or choose " +
                "(wireframe capsule) to skip models. Asset sync copies the prefab to everyone. Feet at the prefab's origin, facing +Z.", MessageType.None);
        }

        static IEnumerable<string> ListModels()
        {
            var folder = CollabSettings.ModelFolder;
            if (!AssetDatabase.IsValidFolder(folder)) return new string[0];
            return AssetDatabase.FindAssets("t:Prefab", new[] { folder })
                .Select(g => Path.GetFileNameWithoutExtension(AssetDatabase.GUIDToAssetPath(g))).Distinct().OrderBy(s => s);
        }

        // ------------------------------------------------------------ Users

        void DrawUsers()
        {
            if (!CollabHub.Connected) { EditorGUILayout.HelpBox("Not connected.", MessageType.Info); return; }

            EditorGUILayout.LabelField("In this room", EditorStyles.boldLabel);
            foreach (var u in CollabHub.Users.Values.ToList())
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    var r = GUILayoutUtility.GetRect(14, 14, GUILayout.Width(14));
                    EditorGUI.DrawRect(new Rect(r.x, r.y + 2, 12, 12), u.color);
                    string where = !u.hasScene ? "" : "  - " + (string.IsNullOrEmpty(u.scene) ? "untitled scene" : Path.GetFileNameWithoutExtension(u.scene))
                        + (u.playing ? " (Play mode)" : "") + (u.id != CollabHub.MyId && !CollabHub.InMyScene(u) ? " [other scene]" : "");
                    GUILayout.Label(u.name + (u.host ? "  (host)" : "") + (u.id == CollabHub.MyId ? "  (you)" : "") + where);
                    GUILayout.FlexibleSpace();
                    if (CollabHub.IsHost && !u.host && u.id != CollabHub.MyId && GUILayout.Button("Block", GUILayout.Width(60)))
                        if (EditorUtility.DisplayDialog("Block user", "Block \"" + u.name + "\" and disconnect them?", "Block", "Cancel"))
                            CollabHub.Decide(u.id, "block");
                }
            }

            if (!CollabHub.IsHost)
            {
                EditorGUILayout.HelpBox("Only the host can accept, deny or block people.", MessageType.None);
                return;
            }

            GUILayout.Space(10);
            EditorGUILayout.LabelField("Join requests", EditorStyles.boldLabel);
            if (CollabHub.Pending.Count == 0) EditorGUILayout.LabelField("None waiting.");
            foreach (var p in CollabHub.Pending.ToList())
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    GUILayout.Label(p.name);
                    GUILayout.FlexibleSpace();
                    if (GUILayout.Button("Accept", GUILayout.Width(60))) CollabHub.Decide(p.id, "accept");
                    if (GUILayout.Button("Deny", GUILayout.Width(50))) CollabHub.Decide(p.id, "deny");
                    if (GUILayout.Button("Block", GUILayout.Width(50))) CollabHub.Decide(p.id, "block");
                }
            }
            CollabSettings.ShowPopup = EditorGUILayout.ToggleLeft("Pop up a dialog for new join requests", CollabSettings.ShowPopup);

            GUILayout.Space(10);
            EditorGUILayout.LabelField("Blocked", EditorStyles.boldLabel);
            if (CollabHub.Blocked.Count == 0) EditorGUILayout.LabelField("Nobody is blocked.");
            else
            {
                var labels = CollabHub.Blocked.Select(b => b.name + "  (" + (b.device.Length > 6 ? b.device.Substring(0, 6) : b.device) + ")").ToArray();
                unblockIdx = Mathf.Clamp(unblockIdx, 0, labels.Length - 1);
                using (new EditorGUILayout.HorizontalScope())
                {
                    unblockIdx = EditorGUILayout.Popup("Unblock", unblockIdx, labels);
                    if (GUILayout.Button("Unblock", GUILayout.Width(70)))
                    {
                        CollabHub.Unblock(CollabHub.Blocked[unblockIdx].device);
                        unblockIdx = 0;
                    }
                }
            }
        }

        // ------------------------------------------------------------ Sync

        void DrawSync()
        {
            CollabSettings.SyncScene = EditorGUILayout.ToggleLeft("Sync active scene live (objects, components, script values)", CollabSettings.SyncScene);
            CollabSettings.SyncAssets = EditorGUILayout.ToggleLeft("Sync project files (Assets, Packages, ProjectSettings)", CollabSettings.SyncAssets);
            CollabSettings.SyncCode = EditorGUILayout.ToggleLeft("...including scripts (.cs / .dll / .asmdef)", CollabSettings.SyncCode);
            if (CollabSettings.SyncCode)
                EditorGUILayout.HelpBox("Synced scripts run on everyone's machine. Only join hosts you trust.", MessageType.Warning);
            EditorGUILayout.HelpBox("A fresh guest join makes the host's Assets, Packages, and ProjectSettings files authoritative. Guest-only files in those folders are removed. Replaced and removed files are backed up under Library/CollabBackups. Library and Unity/editor installs are never copied. Use the same Unity editor version as the host, then restart Unity after Packages or ProjectSettings change.", MessageType.Info);
            CollabSettings.AutoSaveAssets = EditorGUILayout.ToggleLeft("Auto-save edited animations / controllers / materials / ScriptableObjects so the files sync", CollabSettings.AutoSaveAssets);

            GUILayout.Space(6);
            using (new EditorGUI.DisabledScope(!CollabHub.Connected))
            {
                if (GUILayout.Button("Resync now")) CollabHub.RequestSync();
                if (GUILayout.Button("Send baked lighting to everyone")) SceneSync.SendLightingNow();
            }
            if (GUILayout.Button("Remove CollabIdentity components from open scene (before a build)"))
            {
                int n = 0;
                foreach (var ci in Resources.FindObjectsOfTypeAll<CollabIdentity>())
                {
                    if (ci == null || EditorUtility.IsPersistent(ci)) continue;
                    Object.DestroyImmediate(ci); n++;
                }
                CollabRegistry.Clear();
                CollabHub.Log("Removed " + n + " identities");
            }

            GUILayout.Space(8);
            EditorGUILayout.LabelField("Log", EditorStyles.boldLabel);
            foreach (var l in Enumerable.Reverse(CollabHub.LogLines).Take(30)) EditorGUILayout.LabelField(l, EditorStyles.miniLabel);
        }
    }
}
