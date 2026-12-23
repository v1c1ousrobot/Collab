using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace UnityCollab
{
    /// <summary>
    /// Reads/writes every serialized field of a GameObject, Component, ScriptableObject or Material as (path,type,value).
    /// Object references are encoded so they resolve on other machines:
    ///   N = null, G|id = scene GameObject, C|id|type|index = scene component, A|guid|fileId = asset.
    /// </summary>
    public static class PropSer
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        static readonly HashSet<string> Skip = new HashSet<string>
        {
            "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset", "m_GameObject",
            "m_Script", "m_Component", "m_Father", "m_Children", "m_EditorHideFlags", "m_EditorClassIdentifier",
            "m_Icon", "m_RootOrder", "m_LocalEulerAnglesHint"
        };

        static readonly Dictionary<string, UnityEngine.Object> assetCache = new Dictionary<string, UnityEngine.Object>();

        public static string Sig(Prop p) { return p.t + "|" + p.v; }

        public static Dictionary<string, string> ToMap(List<Prop> list)
        {
            var d = new Dictionary<string, string>(list.Count);
            foreach (var p in list) d[p.p] = Sig(p);
            return d;
        }

        static string F(float f) { return f.ToString("R", Inv); }
        static float[] Fl(string v)
        {
            var s = v.Split(',');
            var r = new float[s.Length];
            for (int i = 0; i < s.Length; i++) r[i] = float.Parse(s[i], Inv);
            return r;
        }

        // ---------------------------------------------------------------- read

        public static List<Prop> Read(UnityEngine.Object obj)
        {
            var list = new List<Prop>();
            if (obj == null) return list;
            using (var so = new SerializedObject(obj))
            {
                var it = so.GetIterator();
                bool enter = true;
                while (it.Next(enter))
                {
                    enter = false;
                    if (it.depth == 0 && Skip.Contains(it.name)) continue;
                    var pt = it.propertyType;
                    if (pt == SerializedPropertyType.Generic) { enter = true; continue; }
                    string v;
                    if (!TryEncode(it, out v)) continue;
                    list.Add(new Prop { p = it.propertyPath, t = (int)pt, v = v });
                }
            }
            return list;
        }

        static bool TryEncode(SerializedProperty sp, out string v)
        {
            v = null;
            switch (sp.propertyType)
            {
                case SerializedPropertyType.Integer: v = sp.longValue.ToString(Inv); return true;
                case SerializedPropertyType.Boolean: v = sp.boolValue ? "1" : "0"; return true;
                case SerializedPropertyType.Float: v = sp.doubleValue.ToString("R", Inv); return true;
                case SerializedPropertyType.String: v = sp.stringValue ?? ""; return true;
                case SerializedPropertyType.Color: { var c = sp.colorValue; v = F(c.r) + "," + F(c.g) + "," + F(c.b) + "," + F(c.a); return true; }
                case SerializedPropertyType.ObjectReference: v = EncodeRef(sp.objectReferenceValue); return true;
                case SerializedPropertyType.LayerMask:
                case SerializedPropertyType.Enum:
                case SerializedPropertyType.ArraySize:
                case SerializedPropertyType.Character: v = sp.intValue.ToString(Inv); return true;
                case SerializedPropertyType.Vector2: { var x = sp.vector2Value; v = F(x.x) + "," + F(x.y); return true; }
                case SerializedPropertyType.Vector3: { var x = sp.vector3Value; v = F(x.x) + "," + F(x.y) + "," + F(x.z); return true; }
                case SerializedPropertyType.Vector4: { var x = sp.vector4Value; v = F(x.x) + "," + F(x.y) + "," + F(x.z) + "," + F(x.w); return true; }
                case SerializedPropertyType.Quaternion: { var x = sp.quaternionValue; v = F(x.x) + "," + F(x.y) + "," + F(x.z) + "," + F(x.w); return true; }
                case SerializedPropertyType.Rect: { var x = sp.rectValue; v = F(x.x) + "," + F(x.y) + "," + F(x.width) + "," + F(x.height); return true; }
                case SerializedPropertyType.Bounds: { var x = sp.boundsValue; v = F(x.center.x) + "," + F(x.center.y) + "," + F(x.center.z) + "," + F(x.size.x) + "," + F(x.size.y) + "," + F(x.size.z); return true; }
                case SerializedPropertyType.Vector2Int: { var x = sp.vector2IntValue; v = x.x + "," + x.y; return true; }
                case SerializedPropertyType.Vector3Int: { var x = sp.vector3IntValue; v = x.x + "," + x.y + "," + x.z; return true; }
                case SerializedPropertyType.AnimationCurve:
                {
                    var cv = sp.animationCurveValue;
                    var sb = new StringBuilder();
                    if (cv != null)
                    {
                        sb.Append("W,").Append((int)cv.preWrapMode).Append(',').Append((int)cv.postWrapMode).Append(';');
                        foreach (var k in cv.keys)
                            sb.Append(F(k.time)).Append(',').Append(F(k.value)).Append(',').Append(F(k.inTangent)).Append(',').Append(F(k.outTangent)).Append(',')
                              .Append(F(k.inWeight)).Append(',').Append(F(k.outWeight)).Append(',').Append((int)k.weightedMode).Append(';');
                    }
                    v = sb.ToString();
                    return true;
                }
            }
            return false;
        }

        // ---------------------------------------------------------------- apply

        /// <summary>Applies props to the object (no undo entry). Array sizes are applied first.</summary>
        public static void Apply(UnityEngine.Object target, List<Prop> props)
        {
            if (target == null || props == null || props.Count == 0) return;
            if (pending.Count > 0) pending.RemoveAll(q => q.target == target && props.Exists(p => p.p == q.path));
            using (var so = new SerializedObject(target))
            {
                bool resized = false;
                foreach (var p in props)
                {
                    if (p.t != (int)SerializedPropertyType.ArraySize) continue;
                    var sp = so.FindProperty(p.p);
                    if (sp == null) continue;
                    try { sp.intValue = int.Parse(p.v, Inv); resized = true; } catch { }
                }
                if (resized) { so.ApplyModifiedPropertiesWithoutUndo(); so.Update(); }

                foreach (var p in props)
                {
                    if (p.t == (int)SerializedPropertyType.ArraySize) continue;
                    var sp = so.FindProperty(p.p);
                    if (sp == null || (int)sp.propertyType != p.t) continue;
                    try { Set(sp, p.v); } catch (Exception e) { Debug.LogWarning("[Collab] could not set " + p.p + ": " + e.Message); }
                }
                so.ApplyModifiedPropertiesWithoutUndo();
            }
            EditorUtility.SetDirty(target);
        }

        static void Set(SerializedProperty sp, string v)
        {
            switch (sp.propertyType)
            {
                case SerializedPropertyType.Integer: sp.longValue = long.Parse(v, Inv); break;
                case SerializedPropertyType.Boolean: sp.boolValue = v == "1"; break;
                case SerializedPropertyType.Float: sp.doubleValue = double.Parse(v, Inv); break;
                case SerializedPropertyType.String: sp.stringValue = v; break;
                case SerializedPropertyType.Color: { var f = Fl(v); sp.colorValue = new Color(f[0], f[1], f[2], f[3]); break; }
                case SerializedPropertyType.ObjectReference:
                {
                    var o = DecodeRef(v);
                    if (o == null && v != "N")
                    {
                        // asset not imported yet (file still syncing): remember it and retry later
                        if (v.StartsWith("A|")) QueuePending(sp.serializedObject.targetObject, sp.propertyPath, v);
                        return;
                    }
                    sp.objectReferenceValue = o;
                    break;
                }
                case SerializedPropertyType.LayerMask:
                case SerializedPropertyType.Enum:
                case SerializedPropertyType.Character: sp.intValue = int.Parse(v, Inv); break;
                case SerializedPropertyType.Vector2: { var f = Fl(v); sp.vector2Value = new Vector2(f[0], f[1]); break; }
                case SerializedPropertyType.Vector3: { var f = Fl(v); sp.vector3Value = new Vector3(f[0], f[1], f[2]); break; }
                case SerializedPropertyType.Vector4: { var f = Fl(v); sp.vector4Value = new Vector4(f[0], f[1], f[2], f[3]); break; }
                case SerializedPropertyType.Quaternion: { var f = Fl(v); sp.quaternionValue = new Quaternion(f[0], f[1], f[2], f[3]); break; }
                case SerializedPropertyType.Rect: { var f = Fl(v); sp.rectValue = new Rect(f[0], f[1], f[2], f[3]); break; }
                case SerializedPropertyType.Bounds: { var f = Fl(v); sp.boundsValue = new Bounds(new Vector3(f[0], f[1], f[2]), new Vector3(f[3], f[4], f[5])); break; }
                case SerializedPropertyType.Vector2Int: { var f = Fl(v); sp.vector2IntValue = new Vector2Int((int)f[0], (int)f[1]); break; }
                case SerializedPropertyType.Vector3Int: { var f = Fl(v); sp.vector3IntValue = new Vector3Int((int)f[0], (int)f[1], (int)f[2]); break; }
                case SerializedPropertyType.AnimationCurve:
                {
                    var keys = new List<Keyframe>();
                    var pre = WrapMode.ClampForever; var post = WrapMode.ClampForever;
                    foreach (var part in v.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (part.StartsWith("W,"))
                        {
                            var w = part.Split(',');
                            pre = (WrapMode)int.Parse(w[1], Inv); post = (WrapMode)int.Parse(w[2], Inv);
                            continue;
                        }
                        var f = Fl(part);
                        var kf = new Keyframe(f[0], f[1], f[2], f[3]);
                        if (f.Length >= 7) { kf = new Keyframe(f[0], f[1], f[2], f[3], f[4], f[5]); kf.weightedMode = (WeightedMode)(int)f[6]; }
                        keys.Add(kf);
                    }
                    var curve = new AnimationCurve(keys.ToArray());
                    curve.preWrapMode = pre; curve.postWrapMode = post;
                    sp.animationCurveValue = curve;
                    break;
                }
            }
        }

        // ---------------------------------------------------------------- references to assets that have not arrived yet

        class PendingRef { public UnityEngine.Object target; public string path, v; public int tries; }
        static readonly List<PendingRef> pending = new List<PendingRef>();

        static void QueuePending(UnityEngine.Object target, string path, string v)
        {
            pending.RemoveAll(q => q.target == target && q.path == path);
            pending.Add(new PendingRef { target = target, path = path, v = v });
        }

        /// <summary>Retries asset references (e.g. an Animator controller) whose files were not imported when the value arrived.</summary>
        public static void RetryPending()
        {
            if (pending.Count == 0) return;
            foreach (var q in pending.ToArray())
            {
                if (q.target == null || ++q.tries > 40) { pending.Remove(q); continue; }
                var o = DecodeRef(q.v);
                if (o == null) continue;
                pending.Remove(q);
                try
                {
                    using (var so = new SerializedObject(q.target))
                    {
                        var sp = so.FindProperty(q.path);
                        if (sp != null && sp.propertyType == SerializedPropertyType.ObjectReference)
                        {
                            sp.objectReferenceValue = o;
                            so.ApplyModifiedPropertiesWithoutUndo();
                        }
                    }
                    EditorUtility.SetDirty(q.target);
                }
                catch (Exception e) { Debug.LogWarning("[Collab] late reference failed: " + e.Message); }
            }
        }

        // ---------------------------------------------------------------- object references

        static string EncodeRef(UnityEngine.Object o)
        {
            if (o == null) return "N";
            if (EditorUtility.IsPersistent(o))
            {
                string guid; long fid;
                if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(o, out guid, out fid)) return "A|" + guid + "|" + fid;
                return "N";
            }
            var c = o as Component;
            var go = c != null ? c.gameObject : o as GameObject;
            if (go == null) return "N";
            var id = CollabRegistry.IdOf(go);
            if (id == null) return "N";
            if (c == null) return "G|" + id;
            var t = c.GetType();
            int ti = 0;
            foreach (var x in go.GetComponents(t))
            {
                if (x == c) break;
                if (x != null && x.GetType() == t) ti++;
            }
            return "C|" + id + "|" + t.AssemblyQualifiedName + "|" + ti;
        }

        static UnityEngine.Object DecodeRef(string v)
        {
            if (string.IsNullOrEmpty(v) || v == "N") return null;
            var p = v.Split('|');
            switch (p[0])
            {
                case "G": return CollabRegistry.Find(p[1]);
                case "C":
                {
                    var go = CollabRegistry.Find(p[1]);
                    if (go == null) return null;
                    var t = Type.GetType(p[2]);
                    if (t == null) return null;
                    int ti = int.Parse(p[3]), k = 0;
                    foreach (var c in go.GetComponents(t))
                    {
                        if (c == null || c.GetType() != t) continue;
                        if (k++ == ti) return c;
                    }
                    return null;
                }
                case "A": return ResolveAsset(p[1], long.Parse(p[2]));
            }
            return null;
        }

        public static UnityEngine.Object ResolveAsset(string guid, long fid)
        {
            var key = guid + "|" + fid;
            UnityEngine.Object cached;
            if (assetCache.TryGetValue(key, out cached) && cached != null) return cached;
            var path = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(path)) return null;
            var all = AssetDatabase.LoadAllAssetsAtPath(path);
            foreach (var a in all)
            {
                if (a == null) continue;
                string g; long f;
                if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(a, out g, out f) && f == fid)
                {
                    assetCache[key] = a;
                    return a;
                }
            }
            return all.Length == 1 ? all[0] : null;
        }
    }
}
