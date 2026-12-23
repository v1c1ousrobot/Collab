using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace UnityCollab
{
    /// <summary>
    /// Shows the other creators in the Scene view: player model (from the model folder, else a wire capsule), name tag above it,
    /// and a colored outline + name on whatever they have selected (also tinted in the Hierarchy).
    /// </summary>
    [InitializeOnLoad]
    public static class RemotePlayers
    {
        class State
        {
            public Vector3 pos; public Quaternion rot = Quaternion.identity; public bool hasCam;
            public List<string> sel = new List<string>();
            public GameObject avatar; public string avatarModel = ""; public Vector3 baseScale = Vector3.one; public Color tint; public double nextTry;
        }

        static readonly Dictionary<string, State> states = new Dictionary<string, State>();
        static readonly Dictionary<EntityId, List<string>> hl = new Dictionary<EntityId, List<string>>();
        static bool hlDirty = true;
        static double nextCam, nextHl;
        static Vector3 lastPos; static Quaternion lastRot;
        static GUIStyle tagStyle, hierStyle;

        static RemotePlayers()
        {
            SceneView.duringSceneGui += OnScene;
            EditorApplication.update += Update;
            EditorApplication.hierarchyWindowItemByEntityIdOnGUI += OnHierarchy;
            CollabHub.OnRelay += OnRelay;
            CollabHub.OnPeerLeft += Remove;
            CollabHub.OnDisconnected += ClearAll;
            EditorApplication.delayCall += CleanupLeftovers;
        }

        static void CleanupLeftovers()
        {
            foreach (var go in Resources.FindObjectsOfTypeAll<GameObject>())
                if (go != null && go.name.StartsWith("__CollabAvatar") && !EditorUtility.IsPersistent(go)) Object.DestroyImmediate(go);
        }

        static void Remove(string id)
        {
            State s;
            if (states.TryGetValue(id, out s) && s.avatar != null) Object.DestroyImmediate(s.avatar);
            states.Remove(id);
            hlDirty = true;
            SceneView.RepaintAll();
        }

        static void ClearAll()
        {
            foreach (var s in states.Values) if (s.avatar != null) Object.DestroyImmediate(s.avatar);
            states.Clear(); hl.Clear();
            SceneView.RepaintAll();
        }

        static State Get(string id)
        {
            State s;
            if (!states.TryGetValue(id, out s)) states[id] = s = new State();
            return s;
        }

        static void OnRelay(Msg m)
        {
            switch (m.k)
            {
                case "cam":
                {
                    var c = JsonUtility.FromJson<CamMsg>(m.d);
                    var s = Get(m.f); s.pos = c.pos; s.rot = c.rot; s.hasCam = true;
                    SceneView.RepaintAll();
                    break;
                }
                case "sel":
                {
                    Get(m.f).sel = JsonUtility.FromJson<IdList>(m.d).ids;
                    hlDirty = true;
                    EditorApplication.RepaintHierarchyWindow();
                    SceneView.RepaintAll();
                    break;
                }
                case "user":
                    hlDirty = true;
                    EditorApplication.RepaintHierarchyWindow();
                    SceneView.RepaintAll();
                    break;
            }
        }

        // ------------------------------------------------------------ update: send my camera, move avatars

        static void Update()
        {
            if (!CollabHub.Connected) return;
            double now = EditorApplication.timeSinceStartup;

            if (now > nextCam)
            {
                nextCam = now + 0.1;
                var sv = SceneView.lastActiveSceneView;
                if (sv != null && sv.camera != null)
                {
                    var t = sv.camera.transform;
                    if ((t.position - lastPos).sqrMagnitude > 0.0001f || Quaternion.Angle(t.rotation, lastRot) > 0.2f)
                    {
                        lastPos = t.position; lastRot = t.rotation;
                        CollabHub.Relay("cam", new CamMsg { pos = lastPos, rot = lastRot });
                    }
                }
            }

            if (now > nextHl) { nextHl = now + 1; hlDirty = true; }

            foreach (var kv in states)
            {
                UserInfo u;
                if (kv.Key == CollabHub.MyId || !CollabHub.Users.TryGetValue(kv.Key, out u)) continue;
                var s = kv.Value;
                if (!CollabHub.InMyScene(u))
                {
                    // different scene: no model for them
                    if (s.avatar != null) { Object.DestroyImmediate(s.avatar); s.avatar = null; s.avatarModel = ""; }
                    continue;
                }
                if (!s.hasCam) continue;
                EnsureAvatar(kv.Key, s, u);
                if (s.avatar == null) continue;
                float sc = Mathf.Max(0.05f, u.scale);
                s.avatar.transform.position = s.pos - Vector3.up * 1.6f * sc;
                s.avatar.transform.rotation = Quaternion.Euler(0, s.rot.eulerAngles.y, 0);
                s.avatar.transform.localScale = s.baseScale * sc;
            }
        }

        static GameObject FindModel(string name)
        {
            if (string.IsNullOrEmpty(name) || !AssetDatabase.IsValidFolder(CollabSettings.ModelFolder)) return null;
            foreach (var guid in AssetDatabase.FindAssets("t:Prefab", new[] { CollabSettings.ModelFolder }))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (System.IO.Path.GetFileNameWithoutExtension(path) == name) return AssetDatabase.LoadAssetAtPath<GameObject>(path);
            }
            return null;
        }

        static void SetFlags(GameObject go)
        {
            foreach (var t in go.GetComponentsInChildren<Transform>(true)) t.gameObject.hideFlags = HideFlags.HideAndDontSave;
        }

        static void EnsureAvatar(string id, State s, UserInfo u)
        {
            string want = u.model ?? "";
            var tint = CollabSettings.TintAvatar ? u.color : Color.white;
            if (s.avatar != null && s.avatarModel == want)
            {
                if (s.tint != tint) ApplyTint(s, tint);
                return;
            }
            if (s.avatar != null) { Object.DestroyImmediate(s.avatar); s.avatar = null; }
            if (string.IsNullOrEmpty(want)) { s.avatarModel = ""; return; } // wireframe capsule chosen

            double now = EditorApplication.timeSinceStartup;
            if (now < s.nextTry) return;
            s.nextTry = now + 2; // the prefab may still be syncing: keep retrying, wireframe is shown meanwhile
            var prefab = FindModel(want);
            if (prefab == null) return;

            var go = (GameObject)Object.Instantiate(prefab);
            go.name = "__CollabAvatar_" + id;
            foreach (var c in go.GetComponentsInChildren<Collider>(true)) Object.DestroyImmediate(c);
            foreach (var b in go.GetComponentsInChildren<MonoBehaviour>(true)) if (b != null) Object.DestroyImmediate(b);
            SetFlags(go);
            s.baseScale = prefab.transform.localScale;
            s.avatar = go;
            s.avatarModel = want;
            ApplyTint(s, tint);
        }

        static void ApplyTint(State s, Color c)
        {
            s.tint = c;
            var mpb = new MaterialPropertyBlock();
            mpb.SetColor("_Color", c);
            mpb.SetColor("_BaseColor", c);
            foreach (var r in s.avatar.GetComponentsInChildren<Renderer>(true)) r.SetPropertyBlock(mpb);
        }

        // ------------------------------------------------------------ scene view drawing

        static void EnsureStyles()
        {
            if (tagStyle == null)
                tagStyle = new GUIStyle(EditorStyles.boldLabel) { alignment = TextAnchor.MiddleCenter, fontSize = 12, padding = new RectOffset(4, 4, 1, 1) };
            if (hierStyle == null)
                hierStyle = new GUIStyle(EditorStyles.miniBoldLabel) { alignment = TextAnchor.MiddleRight };
        }

        static void OnScene(SceneView sv)
        {
            if (!CollabHub.Connected || Event.current.type != EventType.Repaint) return;
            EnsureStyles();
            var oldZ = Handles.zTest;
            Handles.zTest = CompareFunction.Always;

            foreach (var kv in states)
            {
                UserInfo u;
                if (kv.Key == CollabHub.MyId || !CollabHub.Users.TryGetValue(kv.Key, out u)) continue;
                var s = kv.Value;
                if (!CollabHub.InMyScene(u)) continue;
                var col = u.color; col.a = 1f;

                // selection outline + name
                foreach (var id in s.sel)
                {
                    var go = CollabRegistry.Find(id);
                    if (go == null || !go.activeInHierarchy) continue;
                    var b = GetBounds(go);
                    Handles.color = col;
                    DrawBox(b, col);
                    if (CollabSettings.ShowNames) DrawTag(sv, new Vector3(b.center.x, b.max.y, b.center.z), u.name, col);
                }

                if (!s.hasCam) continue;
                float sc = Mathf.Max(0.05f, u.scale);
                Handles.color = col;
                Handles.DrawLine(s.pos, s.pos + s.rot * Vector3.forward * 1.5f * sc);
                if (s.avatar == null) DrawFallback(s, sc);
                if (CollabSettings.ShowNames) DrawTag(sv, s.pos + Vector3.up * 0.55f * sc, u.name, col);
            }
            Handles.zTest = oldZ;
        }

        static void DrawFallback(State s, float sc)
        {
            var feet = s.pos - Vector3.up * 1.6f * sc;
            float r = 0.3f * sc;
            var lo = feet + Vector3.up * r; var hi = feet + Vector3.up * (1.6f * sc - r);
            Handles.DrawWireDisc(lo, Vector3.up, r);
            Handles.DrawWireDisc(hi, Vector3.up, r);
            Handles.DrawLine(lo + Vector3.right * r, hi + Vector3.right * r);
            Handles.DrawLine(lo - Vector3.right * r, hi - Vector3.right * r);
            Handles.DrawLine(lo + Vector3.forward * r, hi + Vector3.forward * r);
            Handles.DrawLine(lo - Vector3.forward * r, hi - Vector3.forward * r);
        }

        static Bounds GetBounds(GameObject go)
        {
            var rs = go.GetComponentsInChildren<Renderer>();
            if (rs.Length > 0)
            {
                var b = rs[0].bounds;
                for (int i = 1; i < rs.Length; i++) b.Encapsulate(rs[i].bounds);
                return b;
            }
            var rt = go.transform as RectTransform;
            if (rt != null)
            {
                var c = new Vector3[4]; rt.GetWorldCorners(c);
                var b = new Bounds(c[0], Vector3.zero);
                for (int i = 1; i < 4; i++) b.Encapsulate(c[i]);
                b.Expand(new Vector3(0, 0, 0.01f));
                return b;
            }
            return new Bounds(go.transform.position, Vector3.one * 0.5f);
        }

        static void DrawBox(Bounds b, Color c)
        {
            var mn = b.min; var mx = b.max;
            var v = new[]
            {
                new Vector3(mn.x, mn.y, mn.z), new Vector3(mx.x, mn.y, mn.z), new Vector3(mx.x, mn.y, mx.z), new Vector3(mn.x, mn.y, mx.z),
                new Vector3(mn.x, mx.y, mn.z), new Vector3(mx.x, mx.y, mn.z), new Vector3(mx.x, mx.y, mx.z), new Vector3(mn.x, mx.y, mx.z)
            };
            int[,] e = { { 0, 1 }, { 1, 2 }, { 2, 3 }, { 3, 0 }, { 4, 5 }, { 5, 6 }, { 6, 7 }, { 7, 4 }, { 0, 4 }, { 1, 5 }, { 2, 6 }, { 3, 7 } };
            Handles.color = c;
            for (int i = 0; i < 12; i++) Handles.DrawAAPolyLine(3f, v[e[i, 0]], v[e[i, 1]]);
        }

        static void DrawTag(SceneView sv, Vector3 world, string text, Color col)
        {
            var cam = sv.camera;
            if (cam == null || Vector3.Dot(cam.transform.forward, world - cam.transform.position) <= 0) return;
            Vector2 gp = HandleUtility.WorldToGUIPoint(world);
            var content = new GUIContent(text);
            var size = tagStyle.CalcSize(content);
            var r = new Rect(gp.x - size.x / 2 - 4, gp.y - size.y - 4, size.x + 8, size.y + 2);
            Handles.BeginGUI();
            EditorGUI.DrawRect(r, new Color(0, 0, 0, 0.6f));
            tagStyle.normal.textColor = col;
            GUI.Label(r, content, tagStyle);
            Handles.EndGUI();
        }

        // ------------------------------------------------------------ hierarchy tint

        static void RebuildHl()
        {
            hl.Clear();
            foreach (var kv in states)
            {
                UserInfo hu;
                if (kv.Key == CollabHub.MyId || !CollabHub.Users.TryGetValue(kv.Key, out hu) || !CollabHub.InMyScene(hu)) continue;
                foreach (var id in kv.Value.sel)
                {
                    var go = CollabRegistry.Find(id);
                    if (go == null) continue;
                    List<string> list;
                    if (!hl.TryGetValue(go.GetEntityId(), out list)) hl[go.GetEntityId()] = list = new List<string>();
                    list.Add(kv.Key);
                }
            }
            hlDirty = false;
        }

        static void OnHierarchy(EntityId instanceId, Rect r)
        {
            if (!CollabHub.Connected) return;
            EnsureStyles();
            if (hlDirty) RebuildHl();
            List<string> users;
            if (!hl.TryGetValue(instanceId, out users)) return;
            UserInfo first = null;
            var names = new List<string>();
            foreach (var id in users)
            {
                UserInfo u;
                if (!CollabHub.Users.TryGetValue(id, out u)) continue;
                if (first == null) first = u;
                names.Add(u.name);
            }
            if (first == null) return;
            var c = first.color;
            EditorGUI.DrawRect(r, new Color(c.r, c.g, c.b, 0.28f));
            hierStyle.normal.textColor = new Color(c.r, c.g, c.b, 1f);
            GUI.Label(new Rect(r.x, r.y, r.width - 4, r.height), string.Join(", ", names.ToArray()), hierStyle);
        }
    }
}
