using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityCollab
{
    /// <summary>Maps stable ids (CollabIdentity) to scene GameObjects.</summary>
    public static class CollabRegistry
    {
        static readonly Dictionary<string, CollabIdentity> byId = new Dictionary<string, CollabIdentity>();
        public static readonly Dictionary<EntityId, string> IdByInstance = new Dictionary<EntityId, string>();

        public static GameObject Find(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            CollabIdentity ci;
            if (byId.TryGetValue(id, out ci) && ci != null) return ci.gameObject;
            return null;
        }

        public static string IdOf(GameObject go)
        {
            string id;
            return go != null && IdByInstance.TryGetValue(go.GetEntityId(), out id) ? id : null;
        }

        static CollabIdentity GetOrAdd(GameObject go)
        {
            var ci = go.GetComponent<CollabIdentity>();
            if (ci == null)
            {
                ci = go.AddComponent<CollabIdentity>();
                ci.hideFlags = HideFlags.HideInInspector;
                ci.id = "";
            }
            return ci;
        }

        /// <summary>Makes sure the object has a unique id (regenerates it for duplicated objects).</summary>
        public static string Ensure(GameObject go)
        {
            var ci = GetOrAdd(go);
            CollabIdentity other;
            if (string.IsNullOrEmpty(ci.id) || (byId.TryGetValue(ci.id, out other) && other != null && other != ci))
            {
                ci.id = Guid.NewGuid().ToString("N");
                EditorUtility.SetDirty(ci);
            }
            byId[ci.id] = ci;
            IdByInstance[go.GetEntityId()] = ci.id;
            return ci.id;
        }

        /// <summary>Gives the object a specific (remote) id.</summary>
        public static void Assign(GameObject go, string id)
        {
            var ci = GetOrAdd(go);
            CollabIdentity other;
            if (byId.TryGetValue(id, out other) && other != null && other != ci)
            {
                other.id = Guid.NewGuid().ToString("N");
                byId[other.id] = other;
                IdByInstance[other.gameObject.GetEntityId()] = other.id;
                EditorUtility.SetDirty(other);
            }
            CollabIdentity self;
            if (!string.IsNullOrEmpty(ci.id) && ci.id != id && byId.TryGetValue(ci.id, out self) && self == ci) byId.Remove(ci.id);
            ci.id = id;
            byId[id] = ci;
            IdByInstance[go.GetEntityId()] = id;
            EditorUtility.SetDirty(ci);
        }

        public static void UnregisterTree(GameObject go)
        {
            foreach (var t in go.GetComponentsInChildren<Transform>(true))
            {
                string id;
                var inst = t.gameObject.GetEntityId();
                if (!IdByInstance.TryGetValue(inst, out id)) continue;
                IdByInstance.Remove(inst);
                CollabIdentity c;
                if (byId.TryGetValue(id, out c) && (c == null || c.gameObject == t.gameObject)) byId.Remove(id);
            }
        }

        public static void RemoveInstance(EntityId inst)
        {
            string id;
            if (!IdByInstance.TryGetValue(inst, out id)) return;
            IdByInstance.Remove(inst);
            byId.Remove(id);
        }

        public static void PruneStale()
        {
            var dead = new List<EntityId>();
            foreach (var kv in IdByInstance)
                if (EditorUtility.EntityIdToObject(kv.Key) == null) dead.Add(kv.Key);
            foreach (var d in dead) RemoveInstance(d);
        }

        public static void Clear() { byId.Clear(); IdByInstance.Clear(); }

        public static List<GameObject> AllInScene()
        {
            var list = new List<GameObject>();
            foreach (var r in SceneManager.GetActiveScene().GetRootGameObjects()) Collect(r, list);
            return list;
        }

        static void Collect(GameObject go, List<GameObject> l)
        {
            if (SceneSync.Ignored(go)) return;
            l.Add(go);
            foreach (Transform c in go.transform) Collect(c.gameObject, l);
        }

        /// <summary>Rebuilds the maps from the active scene. ensureAll = give every object an id (host).</summary>
        public static void Rebuild(bool ensureAll)
        {
            Clear();
            foreach (var go in AllInScene())
                if (ensureAll || go.GetComponent<CollabIdentity>() != null) Ensure(go);
        }
    }
}
