using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityCollab
{
    /// <summary>
    /// Realtime scene sync (active scene). Local edits come from ObjectChangeEvents, are diffed against a per-component cache
    /// and only changed properties are sent. Remote edits are applied through SerializedObject and written into the same cache,
    /// so they never echo back.
    ///
    /// Play mode: scene sync pauses (nothing is sent or applied). When you leave Play mode the registry is rebuilt and a resync
    /// happens automatically (guests pull from the host, the host pulls from a guest).
    /// </summary>
    [InitializeOnLoad]
    public static class SceneSync
    {
        const string KeyPlayed = "UnityCollab.Played";
        static readonly HashSet<string> AutoSaveExt = new HashSet<string> { ".anim", ".controller", ".overridecontroller", ".mask", ".playable", ".mat", ".asset" };

        // local change queues (filled by ObjectChangeEvents, drained at ~14 Hz)
        static readonly HashSet<EntityId> created = new HashSet<EntityId>(), destroyed = new HashSet<EntityId>(), dirty = new HashSet<EntityId>(),
            structure = new HashSet<EntityId>(), fullDirty = new HashSet<EntityId>(), assetDirty = new HashSet<EntityId>();
#if UNITY_2022_2_OR_NEWER
        static readonly HashSet<EntityId> childOrder = new HashSet<EntityId>();
#endif
        static readonly HashSet<EntityId> remoteAssetTouched = new HashSet<EntityId>();
        static readonly HashSet<string> prefabRoots = new HashSet<string>(); // ids that are outermost prefab instance roots

        static readonly Dictionary<EntityId, Dictionary<string, string>> propCache = new Dictionary<EntityId, Dictionary<string, string>>();
        static readonly Dictionary<string, string> structCache = new Dictionary<string, string>();

        class Asm { public int total; public Dictionary<int, Snapshot> parts = new Dictionary<int, Snapshot>(); }
        class Held { public List<Node> nodes; public double t; }
        static readonly Dictionary<string, Asm> assembling = new Dictionary<string, Asm>();
        static readonly List<Msg> deferred = new List<Msg>();
        static readonly List<Held> held = new List<Held>(); // new objects waiting for their prefab file to arrive

        static Snapshot pendingSnap;
        static bool awaitingSnap, syncOn;
        static double nextFlush, nextPrune, snapDeadline, saveAt, nextPoll, nextRetry, nextHeld;

        // baked lighting received from a peer, waiting for its files
        static BakeMsg pendingBake;
        static string bakeFrom;
        static double bakeSince, nextBakeCheck;
        static bool bakeRequested;
        static readonly Dictionary<string, List<BakeMsg>> bakeAsm = new Dictionary<string, List<BakeMsg>>();

        // scene-aware syncing
        static bool followPending, resyncWanted, applyingSnapshot;
        static double followDeadline, resyncAt, resyncDeadline;
        static string requestedFrom;

        static SceneSync()
        {
            ObjectChangeEvents.changesPublished += OnChanges;
            EditorApplication.update += Update;
            EditorApplication.playModeStateChanged += OnPlayMode;
            Lightmapping.bakeCompleted += OnBakeCompleted;
            CollabHub.OnRelay += OnRelay;
            CollabHub.OnWelcome += OnWelcome;
            CollabHub.OnDisconnected += OnDisconnected;
            CollabHub.OnPeerJoined += id => { if (syncOn) SendSelection(id); };
            EditorSceneManager.sceneOpened += OnSceneOpened;
            EditorSceneManager.activeSceneChangedInEditMode += OnActiveSceneChanged;
            Selection.selectionChanged += () => { if (syncOn) SendSelection(null); };
        }

        // ------------------------------------------------------------ helpers

        public static bool Ignored(GameObject go)
        {
            if (go == null) return true;
            if ((go.hideFlags & HideFlags.DontSave) != 0) return true;
            if (go.name.StartsWith("__Collab")) return true;
            if (EditorUtility.IsPersistent(go)) return true;
            return go.scene != SceneManager.GetActiveScene();
        }

        static bool CanApply { get { return syncOn && !EditorApplication.isPlayingOrWillChangePlaymode; } }

        static int TypeIndex(Component c)
        {
            var t = c.GetType(); int k = 0;
            foreach (var x in c.gameObject.GetComponents(t))
            {
                if (x == c) break;
                if (x != null && x.GetType() == t) k++;
            }
            return k;
        }

        static Component FindComp(GameObject go, string typeName, int ti)
        {
            var t = Type.GetType(typeName);
            if (t == null) return null;
            int k = 0;
            foreach (var c in go.GetComponents<Component>())
            {
                if (c == null || c.GetType() != t) continue;
                if (k++ == ti) return c;
            }
            return null;
        }

        static string Signature(GameObject go)
        {
            var parent = go.transform.parent != null ? CollabRegistry.IdOf(go.transform.parent.gameObject) : "";
            var types = go.GetComponents<Component>().Where(c => c != null && !(c is CollabIdentity)).Select(c => c.GetType().AssemblyQualifiedName);
            return parent + "|" + go.transform.GetSiblingIndex() + "|" + string.Join(",", types.ToArray());
        }

        static string RelPath(Transform t, Transform root)
        {
            var parts = new List<int>();
            while (t != null && t != root) { parts.Add(t.GetSiblingIndex()); t = t.parent; }
            parts.Reverse();
            return string.Join("/", parts.Select(p => p.ToString()).ToArray());
        }

        static GameObject ResolveRel(GameObject root, string rel)
        {
            if (root == null || string.IsNullOrEmpty(rel)) return null;
            var t = root.transform;
            foreach (var s in rel.Split('/'))
            {
                int i;
                if (!int.TryParse(s, out i) || i >= t.childCount) return null;
                t = t.GetChild(i);
            }
            return t.gameObject;
        }

        static void ResetLocalState()
        {
            propCache.Clear(); structCache.Clear(); prefabRoots.Clear(); remoteAssetTouched.Clear();
            pendingBake = null; bakeAsm.Clear();
            created.Clear(); destroyed.Clear(); dirty.Clear(); structure.Clear(); fullDirty.Clear(); assetDirty.Clear();
#if UNITY_2022_2_OR_NEWER
            childOrder.Clear();
#endif
        }

        // ------------------------------------------------------------ lifecycle

        static void OnWelcome()
        {
            syncOn = CollabSettings.SyncScene;
            bool playing = EditorApplication.isPlayingOrWillChangePlaymode;
            ResetLocalState();
            deferred.Clear(); assembling.Clear(); held.Clear(); pendingSnap = null;
            CollabRegistry.Rebuild(CollabHub.IsHost && !playing);
            awaitingSnap = false; followPending = false; resyncWanted = false; requestedFrom = null;

            // automatic reconnect (script reload, coming back from Play mode...): catch up from someone in the same scene.
            // A fresh join as guest instead follows the host (the hub sends that request).
            if (!playing && SessionState.GetBool(KeyPlayed, false)) SessionState.SetBool(KeyPlayed, false);
            if (!playing && syncOn && !CollabHub.FreshJoin) ScheduleResync();
            if (syncOn) SendSelection(null);
        }

        static void OnDisconnected()
        {
            syncOn = false; awaitingSnap = false; pendingSnap = null;
            deferred.Clear(); assembling.Clear(); held.Clear();
            ResetLocalState();
        }

        static void OnSceneOpened(Scene scene, OpenSceneMode mode)
        {
            propCache.Clear(); structCache.Clear(); prefabRoots.Clear();
            if (!CollabHub.Connected || EditorApplication.isPlayingOrWillChangePlaymode) return;
            CollabRegistry.Rebuild(false);
            CollabHub.SendUserInfo(); // everyone learns which scene I'm in (they hide me / stop syncing with me if it differs)
            if (!applyingSnapshot && CollabSettings.SyncScene) ScheduleResync(); // join whoever is already in this scene
        }

        static void OnActiveSceneChanged(Scene a, Scene b)
        {
            if (!CollabHub.Connected || EditorApplication.isPlayingOrWillChangePlaymode || applyingSnapshot) return;
            propCache.Clear(); structCache.Clear(); prefabRoots.Clear();
            CollabRegistry.Rebuild(false);
            CollabHub.SendUserInfo();
            if (CollabSettings.SyncScene) ScheduleResync();
        }

        static void OnPlayMode(PlayModeStateChange state)
        {
            bool live = CollabHub.Connected && CollabSettings.SyncScene;
            switch (state)
            {
                case PlayModeStateChange.ExitingEditMode:
                    if (live) { try { Flush(); } catch (Exception e) { Debug.LogException(e); } } // don't lose edits made just before pressing Play
                    SessionState.SetBool(KeyPlayed, true);
                    if (CollabHub.Connected) CollabHub.SendUserInfo(); // others see that I'm playing and won't wait for me
                    break;

                case PlayModeStateChange.EnteredPlayMode:
                    ResetLocalState();
                    deferred.Clear(); held.Clear(); assembling.Clear(); pendingSnap = null; awaitingSnap = false;
                    if (CollabHub.Connected) CollabRegistry.Rebuild(false); // play copies keep their ids, so remote selections still resolve
                    break;

                case PlayModeStateChange.EnteredEditMode:
                    ResetLocalState();
                    if (CollabHub.Connected)
                    {
                        CollabRegistry.Rebuild(CollabHub.IsHost);
                        CollabHub.SendUserInfo();
                        if (SessionState.GetBool(KeyPlayed, false))
                        {
                            SessionState.SetBool(KeyPlayed, false);
                            if (live) ScheduleResync(); // everything others changed while I was playing
                        }
                    }
                    break;
            }
        }

        static void Update()
        {
            syncOn = CollabHub.Connected && CollabSettings.SyncScene;
            if (!syncOn) return;
            if (EditorApplication.isPlayingOrWillChangePlaymode) return; // paused during Play mode
            double now = EditorApplication.timeSinceStartup;

            if (followPending && now > followDeadline) followPending = false;
            if (resyncWanted && now >= resyncAt)
            {
                if (SyncWithPeer()) resyncWanted = false;
                else if (now > resyncDeadline) resyncWanted = false;
                else resyncAt = now + 1;
            }

            if (pendingSnap != null && !AssetSync.Busy && !EditorApplication.isCompiling && !EditorApplication.isUpdating)
            {
                var s = pendingSnap; pendingSnap = null;
                try { ApplySnapshot(s); } catch (Exception e) { Debug.LogException(e); }
                ReplayDeferred();
            }
            else if (awaitingSnap && pendingSnap == null && now > snapDeadline) ReplayDeferred();

            if (held.Count > 0 && now > nextHeld) { nextHeld = now + 0.5; TryRelease(); }
            if (pendingBake != null && now > nextBakeCheck) { nextBakeCheck = now + 1; try { TryApplyBake(now); } catch (Exception e) { Debug.LogException(e); pendingBake = null; } }
            if (now > nextRetry) { nextRetry = now + 2; if (!AssetSync.Busy) PropSer.RetryPending(); }
            if (saveAt > 0 && now >= saveAt) { saveAt = 0; AssetDatabase.SaveAssets(); }
            if (now > nextPoll) { nextPoll = now + 1; PollPrefabRoots(); }

            if (now < nextFlush) return;
            nextFlush = now + 0.07;
            if (now > nextPrune) { nextPrune = now + 2; CollabRegistry.PruneStale(); }
            try { Flush(); } catch (Exception e) { Debug.LogException(e); }
        }

        static void ReplayDeferred()
        {
            awaitingSnap = false;
            var list = deferred.ToArray(); deferred.Clear();
            foreach (var m in list)
            {
                if (held.Count > 0) deferred.Add(m); // keep order while a batch waits for its prefab
                else Handle(m);
            }
        }

        static void TryRelease()
        {
            while (held.Count > 0)
            {
                var h = held[0];
                if (MissingPrefabs(h.nodes) && EditorApplication.timeSinceStartup - h.t < 20) return;
                held.RemoveAt(0);
                try { ApplyNodes(h.nodes, false); } catch (Exception e) { Debug.LogException(e); }
            }
            ReplayDeferred();
        }

        static bool MissingPrefabs(List<Node> nodes)
        {
            foreach (var n in nodes)
            {
                if (string.IsNullOrEmpty(n.prefab)) continue;
                var path = AssetDatabase.GUIDToAssetPath(n.prefab);
                if (string.IsNullOrEmpty(path) || AssetDatabase.LoadAssetAtPath<GameObject>(path) == null) return true;
            }
            return false;
        }

        static void PollPrefabRoots()
        {
            foreach (var id in prefabRoots.ToArray())
            {
                var go = CollabRegistry.Find(id);
                if (go == null) { prefabRoots.Remove(id); continue; }
                if (!PrefabUtility.IsOutermostPrefabInstanceRoot(go)) structure.Add(go.GetEntityId()); // unpacked or moved: let SendStruct decide
            }
        }

        // ------------------------------------------------------------ local changes -> network

        static void OnChanges(ref ObjectChangeEventStream stream)
        {
            if (!syncOn || EditorApplication.isPlayingOrWillChangePlaymode) return;
            for (int i = 0; i < stream.length; i++)
            {
                switch (stream.GetEventType(i))
                {
                    case ObjectChangeKind.CreateGameObjectHierarchy:
                    { CreateGameObjectHierarchyEventArgs e; stream.GetCreateGameObjectHierarchyEvent(i, out e); created.Add(e.entityId); break; }
                    case ObjectChangeKind.DestroyGameObjectHierarchy:
                    { DestroyGameObjectHierarchyEventArgs e; stream.GetDestroyGameObjectHierarchyEvent(i, out e); destroyed.Add(e.entityId); break; }
                    case ObjectChangeKind.ChangeGameObjectOrComponentProperties:
                    { ChangeGameObjectOrComponentPropertiesEventArgs e; stream.GetChangeGameObjectOrComponentPropertiesEvent(i, out e); dirty.Add(e.entityId); break; }
                    case ObjectChangeKind.ChangeGameObjectStructure:
                    { ChangeGameObjectStructureEventArgs e; stream.GetChangeGameObjectStructureEvent(i, out e); structure.Add(e.entityId); break; }
                    case ObjectChangeKind.ChangeGameObjectStructureHierarchy:
                    { ChangeGameObjectStructureHierarchyEventArgs e; stream.GetChangeGameObjectStructureHierarchyEvent(i, out e); structure.Add(e.entityId); break; }
                    case ObjectChangeKind.ChangeGameObjectParent:
                    { ChangeGameObjectParentEventArgs e; stream.GetChangeGameObjectParentEvent(i, out e); structure.Add(e.entityId); break; }
                    case ObjectChangeKind.ChangeAssetObjectProperties:
                    { ChangeAssetObjectPropertiesEventArgs e; stream.GetChangeAssetObjectPropertiesEvent(i, out e); assetDirty.Add(e.entityId); break; }
                    case ObjectChangeKind.UpdatePrefabInstances:
                    {
                        UpdatePrefabInstancesEventArgs e; stream.GetUpdatePrefabInstancesEvent(i, out e);
                        foreach (var id in e.entityIds) { structure.Add(id); fullDirty.Add(id); }
                        break;
                    }
#if UNITY_2022_2_OR_NEWER
                    case ObjectChangeKind.ChangeChildrenOrder:
                    { ChangeChildrenOrderEventArgs e; stream.GetChangeChildrenOrderEvent(i, out e); childOrder.Add(e.entityId); break; }
#endif
                }
            }
        }

        static void Flush()
        {
            // created
            foreach (var inst in created.ToArray())
            {
                var go = EditorUtility.EntityIdToObject(inst) as GameObject;
                if (go == null || Ignored(go)) continue;
                if (CollabRegistry.IdByInstance.ContainsKey(inst)) continue; // remote-created or already known
                SendCreate(go);
            }
            created.Clear();

            // destroyed
            foreach (var inst in destroyed.ToArray())
            {
                string id;
                if (!CollabRegistry.IdByInstance.TryGetValue(inst, out id)) continue;
                CollabRegistry.RemoveInstance(inst);
                structCache.Remove(id);
                prefabRoots.Remove(id);
                CollabHub.Relay("go_del", new IdList { ids = new List<string> { id } });
            }
            destroyed.Clear();

            // structure (parent / order / component list / prefab unpack)
            foreach (var inst in structure.ToArray())
            {
                var go = EditorUtility.EntityIdToObject(inst) as GameObject;
                if (go == null || Ignored(go)) continue;
                if (!CollabRegistry.IdByInstance.ContainsKey(inst)) SendCreate(go);
                else SendStruct(go);
            }
            structure.Clear();
#if UNITY_2022_2_OR_NEWER
            foreach (var inst in childOrder.ToArray())
            {
                var go = EditorUtility.EntityIdToObject(inst) as GameObject;
                if (go == null) continue;
                foreach (Transform c in go.transform)
                    if (!Ignored(c.gameObject) && CollabRegistry.IdByInstance.ContainsKey(c.gameObject.GetEntityId())) SendStruct(c.gameObject);
            }
            childOrder.Clear();
#endif

            // prefab apply/revert: resend everything of those instances
            foreach (var inst in fullDirty.ToArray())
            {
                var go = EditorUtility.EntityIdToObject(inst) as GameObject;
                if (go == null || Ignored(go)) continue;
                foreach (var t in go.GetComponentsInChildren<Transform>(true))
                {
                    propCache.Remove(t.gameObject.GetEntityId());
                    SendProps(t.gameObject);
                    foreach (var c in t.GetComponents<Component>())
                    {
                        if (c == null) continue;
                        propCache.Remove(c.GetEntityId());
                        SendProps(c);
                    }
                }
            }
            fullDirty.Clear();

            // property changes
            foreach (var inst in dirty.ToArray())
            {
                var o = EditorUtility.EntityIdToObject(inst);
                if (o == null) continue;
                var g = o as GameObject; var c = o as Component;
                if (g != null && Ignored(g)) continue;
                if (c != null && (c is CollabIdentity || Ignored(c.gameObject))) continue;
                if ((g != null || c != null) && !EditorUtility.IsPersistent(o)) SendProps(o);
            }
            dirty.Clear();

            // asset objects (ScriptableObjects, Materials, animation clips, controllers, prefab assets)
            foreach (var inst in assetDirty.ToArray())
            {
                var o = EditorUtility.EntityIdToObject(inst);
                if (o == null || !EditorUtility.IsPersistent(o)) continue;
                if (remoteAssetTouched.Remove(inst)) continue; // this change came from a remote apply
                QueueAutoSave(o);
                SendAssetProps(o);
            }
            assetDirty.Clear();
            if (remoteAssetTouched.Count > 500) remoteAssetTouched.Clear();
        }

        /// <summary>Animation clips / controllers etc. only reach other machines when their file is written, so save them shortly after an edit.</summary>
        static void QueueAutoSave(UnityEngine.Object o)
        {
            if (!CollabSettings.AutoSaveAssets) return;
            var path = AssetDatabase.GetAssetPath(o);
            if (string.IsNullOrEmpty(path)) return;
            if (AutoSaveExt.Contains(Path.GetExtension(path).ToLowerInvariant())) saveAt = EditorApplication.timeSinceStartup + 1.5;
        }

        static void SendProps(UnityEngine.Object o)
        {
            GameObject go; string type = ""; int ti = 0;
            var g = o as GameObject; var c = o as Component;
            if (g != null) go = g;
            else if (c != null) { if (c is CollabIdentity) return; go = c.gameObject; type = c.GetType().AssemblyQualifiedName; ti = TypeIndex(c); }
            else return;
            var id = CollabRegistry.IdOf(go);
            if (id == null) return;

            var cur = PropSer.Read(o);
            var map = PropSer.ToMap(cur);
            Dictionary<string, string> old;
            propCache.TryGetValue(o.GetEntityId(), out old);
            propCache[o.GetEntityId()] = map;
            var changed = old == null ? cur : cur.Where(p => { string ov; return !old.TryGetValue(p.p, out ov) || ov != PropSer.Sig(p); }).ToList();
            if (changed.Count == 0) return;
            CollabHub.Relay("props", new PropsMsg { id = id, type = type, ti = ti, props = changed });
        }

        static void SendAssetProps(UnityEngine.Object o)
        {
            if (!(o is ScriptableObject || o is Material || o is GameObject || o is Component)) return;
            string guid; long fid;
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(o, out guid, out fid)) return;
            var cur = PropSer.Read(o);
            var map = PropSer.ToMap(cur);
            Dictionary<string, string> old;
            propCache.TryGetValue(o.GetEntityId(), out old);
            propCache[o.GetEntityId()] = map;
            var changed = old == null ? new List<Prop>() : cur.Where(p => { string ov; return !old.TryGetValue(p.p, out ov) || ov != PropSer.Sig(p); }).ToList();
            if (changed.Count == 0) return; // first sighting only primes the cache
            CollabHub.Relay("aprops", new AssetPropsMsg { guid = guid, fid = fid, props = changed });
        }

        static void SendStruct(GameObject go)
        {
            var id = CollabRegistry.IdOf(go);
            if (id == null) return;

            // prefab unpacked?
            string unpack = "";
            bool isRoot = PrefabUtility.IsOutermostPrefabInstanceRoot(go);
            if (prefabRoots.Contains(id) && !isRoot)
            {
                prefabRoots.Remove(id);
                if (!PrefabUtility.IsPartOfPrefabInstance(go))
                {
                    bool nested = false;
                    foreach (var t in go.GetComponentsInChildren<Transform>(true))
                    {
                        if (t.gameObject == go || !PrefabUtility.IsOutermostPrefabInstanceRoot(t.gameObject)) continue;
                        nested = true;
                        var cid = CollabRegistry.IdOf(t.gameObject);
                        if (cid != null) prefabRoots.Add(cid);
                    }
                    unpack = nested ? "outermost" : "completely";
                }
            }
            else if (isRoot) prefabRoots.Add(id);

            var sig = Signature(go);
            string old;
            if (unpack == "" && structCache.TryGetValue(id, out old) && old == sig) return;
            structCache[id] = sig;
            var msg = new StructMsg
            {
                id = id, unpack = unpack,
                parent = go.transform.parent != null ? (CollabRegistry.IdOf(go.transform.parent.gameObject) ?? "") : "",
                index = go.transform.GetSiblingIndex()
            };
            foreach (var c in go.GetComponents<Component>())
                if (c != null && !(c is CollabIdentity)) msg.types.Add(c.GetType().AssemblyQualifiedName);
            CollabHub.Relay("struct", msg);
            foreach (var c in go.GetComponents<Component>())
                if (c != null && !(c is CollabIdentity) && !propCache.ContainsKey(c.GetEntityId())) SendProps(c);
        }

        static void SendCreate(GameObject go)
        {
            var parentGo = go.transform.parent != null ? go.transform.parent.gameObject : null;
            string parentId = "";
            if (parentGo != null) parentId = CollabRegistry.IdOf(parentGo) ?? CollabRegistry.Ensure(parentGo);
            var nodes = new List<Node>();
            Build(go, parentId, nodes);
            SendNodes(nodes, "0", null);
        }

        // ------------------------------------------------------------ snapshots

        /// <summary>mode "1" = host snapshot for guests, "2" = a guest's snapshot pulled by the host after Play mode.</summary>
        public static void BroadcastSnapshot(string to, string mode = "1")
        {
            if (!syncOn) return;
            CollabRegistry.Rebuild(true);
            propCache.Clear(); structCache.Clear(); prefabRoots.Clear();
            var nodes = new List<Node>();
            foreach (var r in SceneManager.GetActiveScene().GetRootGameObjects()) Build(r, "", nodes);
            SendNodes(nodes, mode, to);
            if (mode == "1") { try { SendBakeMsg(BuildBake(), to); } catch (Exception e) { Debug.LogException(e); } } // guests also get the host's baked lighting
        }

        static void Build(GameObject go, string parentId, List<Node> list)
        {
            if (Ignored(go)) return;
            var id = CollabRegistry.Ensure(go);
            var n = new Node { id = id, parent = parentId, index = go.transform.GetSiblingIndex(), name = go.name, prefab = "", inPrefabOf = "", rel = "" };

            if (PrefabUtility.IsPartOfPrefabInstance(go))
            {
                if (PrefabUtility.IsOutermostPrefabInstanceRoot(go))
                {
                    var src = PrefabUtility.GetCorrespondingObjectFromSource(go);
                    if (src != null) n.prefab = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(src));
                }
                else if (PrefabUtility.GetCorrespondingObjectFromSource(go) != null)
                {
                    var outer = PrefabUtility.GetOutermostPrefabInstanceRoot(go);
                    if (outer != null && outer != go)
                    {
                        n.inPrefabOf = CollabRegistry.Ensure(outer);
                        n.rel = RelPath(go.transform, outer.transform);
                    }
                }
            }
            if (PrefabUtility.IsOutermostPrefabInstanceRoot(go)) prefabRoots.Add(id); else prefabRoots.Remove(id);

            n.goProps = PropSer.Read(go);
            propCache[go.GetEntityId()] = PropSer.ToMap(n.goProps);
            foreach (var c in go.GetComponents<Component>())
            {
                if (c == null || c is CollabIdentity) continue;
                var props = PropSer.Read(c);
                propCache[c.GetEntityId()] = PropSer.ToMap(props);
                n.comps.Add(new CompData { type = c.GetType().AssemblyQualifiedName, props = props });
            }
            structCache[id] = Signature(go);
            list.Add(n);
            foreach (Transform child in go.transform) Build(child.gameObject, id, list);
        }

        static void SendNodes(List<Node> nodes, string mode, string to)
        {
            var batches = new List<Snapshot>();
            var cur = new Snapshot { scene = SceneManager.GetActiveScene().path };
            int size = 0;
            foreach (var n in nodes)
            {
                int len = JsonUtility.ToJson(n).Length;
                if (size + len > 300000 && cur.nodes.Count > 0)
                {
                    batches.Add(cur);
                    cur = new Snapshot { scene = SceneManager.GetActiveScene().path };
                    size = 0;
                }
                cur.nodes.Add(n); size += len;
            }
            batches.Add(cur);
            var bid = Guid.NewGuid().ToString("N");
            for (int i = 0; i < batches.Count; i++)
                CollabHub.Send(new Msg { t = "relay", k = "nodes", to = to, a = bid, b = i + "/" + batches.Count, c = mode, d = JsonUtility.ToJson(batches[i]) });
        }

        // ------------------------------------------------------------ network -> local

        static void OnRelay(Msg m)
        {
            switch (m.k)
            {
                case "sync_req":
                {
                    if (!CanApply) return;
                    UserInfo req;
                    CollabHub.Users.TryGetValue(m.f, out req);
                    bool follow = m.c == "follow";
                    if (!follow && !CollabHub.InMyScene(req)) return; // only people in my scene
                    if (awaitingSnap && requestedFrom == m.f)
                    {
                        // we asked each other at the same time: the lower id is the authority, the other one takes its snapshot
                        if (string.CompareOrdinal(CollabHub.MyId, m.f) > 0) return;
                        awaitingSnap = false; ReplayDeferred();
                    }
                    BroadcastSnapshot(m.f, req != null && req.host ? "2" : "1");
                    return;
                }
                case "bake":
                    if (CanApply) OnBakePart(m);
                    return;
                case "nodes":
                case "go_del":
                case "struct":
                case "props":
                case "aprops":
                {
                    if (!CanApply) return; // paused during Play mode; we resync when it ends
                    bool isFull = m.k == "nodes" && (m.c == "1" || m.c == "2");
                    if (m.k != "aprops" && !isFull && !CollabHub.InMyScene(m.f)) return; // edits only apply between people in the same scene
                    if (!isFull && (awaitingSnap || held.Count > 0)) { deferred.Add(m); return; }
                    Handle(m);
                    return;
                }
            }
        }

        static void Handle(Msg m)
        {
            try
            {
                switch (m.k)
                {
                    case "nodes": OnNodes(m); break;
                    case "go_del": foreach (var id in JsonUtility.FromJson<IdList>(m.d).ids) RemoteDelete(id); break;
                    case "struct": ApplyStruct(JsonUtility.FromJson<StructMsg>(m.d)); break;
                    case "props": ApplyProps(JsonUtility.FromJson<PropsMsg>(m.d)); break;
                    case "aprops": ApplyAssetProps(JsonUtility.FromJson<AssetPropsMsg>(m.d)); break;
                }
            }
            catch (Exception e) { Debug.LogException(e); }
        }

        static void OnNodes(Msg m)
        {
            bool full = m.c == "1" || m.c == "2";
            if (m.c == "1" && CollabHub.IsHost) return; // hosts only accept the "pull" kind
            var parts = m.b.Split('/');
            int idx = int.Parse(parts[0]), total = int.Parse(parts[1]);
            Asm a;
            if (!assembling.TryGetValue(m.a, out a)) assembling[m.a] = a = new Asm { total = total };
            a.parts[idx] = JsonUtility.FromJson<Snapshot>(m.d);
            if (a.parts.Count < a.total) return;
            assembling.Remove(m.a);
            var all = new Snapshot();
            for (int i = 0; i < a.total; i++)
            {
                if (i == 0) all.scene = a.parts[i].scene;
                all.nodes.AddRange(a.parts[i].nodes);
            }
            if (full)
            {
                if (all.scene != CollabHub.MyScene && !followPending)
                {
                    CollabHub.Log("Ignored a snapshot of another scene");
                    ReplayDeferred();
                }
                else pendingSnap = all;
            }
            else if (MissingPrefabs(all.nodes)) held.Add(new Held { nodes = all.nodes, t = EditorApplication.timeSinceStartup }); // wait for the prefab file
            else ApplyNodes(all.nodes, false);
        }

        static void ApplySnapshot(Snapshot s)
        {
            if (!string.IsNullOrEmpty(s.scene) && SceneManager.GetActiveScene().path != s.scene && File.Exists(s.scene))
            {
                if (!EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) { CollabHub.Log("Scene join cancelled."); followPending = false; return; }
                applyingSnapshot = true;
                try { EditorSceneManager.OpenScene(s.scene, OpenSceneMode.Single); } finally { applyingSnapshot = false; }
                CollabHub.SendUserInfo();
            }
            CollabRegistry.Rebuild(false);
            ApplyNodes(s.nodes, true);
            CollabHub.Log("Scene synced (" + s.nodes.Count + " objects)");
            followPending = false;
        }

        static void RemoteDelete(string id)
        {
            var go = CollabRegistry.Find(id);
            if (go == null) return;
            CollabRegistry.UnregisterTree(go);
            structCache.Remove(id); prefabRoots.Remove(id);
            try { UnityEngine.Object.DestroyImmediate(go); } catch (Exception e) { Debug.LogWarning("[Collab] delete failed: " + e.Message); }
        }

        static GameObject Adopt(Node n, HashSet<string> snapIds)
        {
            var parent = string.IsNullOrEmpty(n.parent) ? null : CollabRegistry.Find(n.parent);
            GameObject cand = null;
            if (parent != null) { if (n.index < parent.transform.childCount) cand = parent.transform.GetChild(n.index).gameObject; }
            else
            {
                var roots = SceneManager.GetActiveScene().GetRootGameObjects();
                if (n.index < roots.Length) cand = roots[n.index];
            }
            if (cand == null || Ignored(cand) || cand.name != n.name) return null;
            var cid = CollabRegistry.IdOf(cand);
            if (cid != null && snapIds.Contains(cid)) return null; // already matched by id
            return cand;
        }

        static GameObject CreateGo(Node n)
        {
            GameObject go = null;
            if (!string.IsNullOrEmpty(n.inPrefabOf)) go = ResolveRel(CollabRegistry.Find(n.inPrefabOf), n.rel);
            if (go == null && !string.IsNullOrEmpty(n.prefab))
            {
                var path = AssetDatabase.GUIDToAssetPath(n.prefab);
                var asset = string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (asset != null) go = (GameObject)PrefabUtility.InstantiatePrefab(asset, SceneManager.GetActiveScene());
            }
            if (go == null)
            {
                go = new GameObject(n.name);
                SceneManager.MoveGameObjectToScene(go, SceneManager.GetActiveScene());
            }
            return go;
        }

        static void UnpackRoot(GameObject go, bool completely)
        {
            if (go == null || !PrefabUtility.IsOutermostPrefabInstanceRoot(go)) return;
            try
            {
                PrefabUtility.UnpackPrefabInstance(go, completely ? PrefabUnpackMode.Completely : PrefabUnpackMode.OutermostRoot, InteractionMode.AutomatedAction);
            }
            catch (Exception e) { Debug.LogWarning("[Collab] unpack failed: " + e.Message); return; }
            foreach (var t in go.GetComponentsInChildren<Transform>(true))
            {
                var cid = CollabRegistry.IdOf(t.gameObject);
                if (cid == null) continue;
                if (PrefabUtility.IsOutermostPrefabInstanceRoot(t.gameObject)) prefabRoots.Add(cid); else prefabRoots.Remove(cid);
            }
        }

        static List<Component> EnsureComponents(GameObject go, List<string> types, bool removeExtras)
        {
            var used = new HashSet<Component>();
            var result = new List<Component>();
            foreach (var tn in types)
            {
                var t = Type.GetType(tn);
                Component found = null;
                if (t != null)
                {
                    foreach (var h in go.GetComponents<Component>())
                        if (h != null && !(h is CollabIdentity) && h.GetType() == t && !used.Contains(h)) { found = h; break; }
                    if (found == null)
                    {
                        try { found = go.AddComponent(t); } catch (Exception e) { Debug.LogWarning("[Collab] cannot add " + t.Name + ": " + e.Message); }
                    }
                }
                if (found != null) used.Add(found);
                result.Add(found);
            }
            if (removeExtras)
            {
                foreach (var h in go.GetComponents<Component>())
                {
                    if (h == null || h is CollabIdentity || h is Transform || used.Contains(h)) continue;
                    if (PrefabUtility.GetCorrespondingObjectFromSource(h) != null) continue;
                    try { UnityEngine.Object.DestroyImmediate(h); } catch { }
                }
            }
            return result;
        }

        static void TrySetParent(Transform t, Transform parent)
        {
            try { t.SetParent(parent, false); }
            catch (Exception e) { Debug.LogWarning("[Collab] reparent failed: " + e.Message); }
        }

        static void ApplyProps(UnityEngine.Object target, List<Prop> props)
        {
            if (target == null || props == null || props.Count == 0) return;
            var key = target.GetEntityId();
            Dictionary<string, string> cache;
            if (!propCache.TryGetValue(key, out cache)) propCache[key] = cache = PropSer.ToMap(PropSer.Read(target)); // baseline = local state
            PropSer.Apply(target, props);
            foreach (var p in props) cache[p.p] = PropSer.Sig(p);
        }

        /// <summary>Two passes: create/register everything first (so references can resolve), then apply values.</summary>
        static void ApplyNodes(List<Node> nodes, bool full)
        {
            var gos = new List<GameObject>(nodes.Count);
            var comps = new List<List<Component>>(nodes.Count);
            var seen = new HashSet<string>();
            var snapIds = new HashSet<string>(nodes.Select(x => x.id));

            foreach (var n in nodes)
            {
                seen.Add(n.id);
                var go = CollabRegistry.Find(n.id);
                if (go == null && full) go = Adopt(n, snapIds);
                if (go == null) go = CreateGo(n);
                if (go == null) { gos.Add(null); comps.Add(null); continue; }
                CollabRegistry.Assign(go, n.id);

                // the sender unpacked this prefab: do the same here (also fixes it for a plain Resync)
                if (string.IsNullOrEmpty(n.prefab) && string.IsNullOrEmpty(n.inPrefabOf) && PrefabUtility.IsOutermostPrefabInstanceRoot(go)) UnpackRoot(go, false);
                if (!string.IsNullOrEmpty(n.prefab) && PrefabUtility.IsOutermostPrefabInstanceRoot(go)) prefabRoots.Add(n.id);

                var parent = string.IsNullOrEmpty(n.parent) ? null : CollabRegistry.Find(n.parent);
                var pt = parent != null ? parent.transform : null;
                if (go.transform.parent != pt) TrySetParent(go.transform, pt);
                try { go.transform.SetSiblingIndex(n.index); } catch { }
                comps.Add(EnsureComponents(go, n.comps.Select(c => c.type).ToList(), false));
                gos.Add(go);
            }

            for (int i = 0; i < nodes.Count; i++)
            {
                var go = gos[i];
                if (go == null) continue;
                ApplyProps(go, nodes[i].goProps);
                for (int k = 0; k < nodes[i].comps.Count && k < comps[i].Count; k++)
                    if (comps[i][k] != null) ApplyProps(comps[i][k], nodes[i].comps[k].props);
                structCache[nodes[i].id] = Signature(go);
            }

            if (full)
            {
                foreach (var go in CollabRegistry.AllInScene())
                {
                    if (go == null) continue;
                    var id = CollabRegistry.IdOf(go);
                    if (id == null || seen.Contains(id)) continue;
                    CollabRegistry.UnregisterTree(go);
                    try { UnityEngine.Object.DestroyImmediate(go); } catch { }
                }
            }
        }

        static void ApplyStruct(StructMsg s)
        {
            var go = CollabRegistry.Find(s.id);
            if (go == null) return;
            if (!string.IsNullOrEmpty(s.unpack)) UnpackRoot(go, s.unpack == "completely");
            var parent = string.IsNullOrEmpty(s.parent) ? null : CollabRegistry.Find(s.parent);
            var pt = parent != null ? parent.transform : null;
            if (go.transform.parent != pt) TrySetParent(go.transform, pt);
            try { go.transform.SetSiblingIndex(s.index); } catch { }
            EnsureComponents(go, s.types, true);
            structCache[s.id] = Signature(go);
        }

        static void ApplyProps(PropsMsg m)
        {
            var go = CollabRegistry.Find(m.id);
            if (go == null) return;
            UnityEngine.Object target = string.IsNullOrEmpty(m.type) ? (UnityEngine.Object)go : FindComp(go, m.type, m.ti);
            ApplyProps(target, m.props);
        }

        static void ApplyAssetProps(AssetPropsMsg m)
        {
            var target = PropSer.ResolveAsset(m.guid, m.fid);
            if (target == null) return;
            remoteAssetTouched.Add(target.GetEntityId());
            ApplyProps(target, m.props);
        }

        // ------------------------------------------------------------ scene-aware syncing

        static void ScheduleResync()
        {
            resyncWanted = true;
            resyncAt = EditorApplication.timeSinceStartup + 1.5; // give the others a moment to announce their scene / play state
            resyncDeadline = resyncAt + 12;
        }

        /// <summary>Pulls the scene from someone who is in the same scene as me and not in Play mode (host preferred).</summary>
        public static bool SyncWithPeer()
        {
            if (!CollabHub.Connected || !CollabSettings.SyncScene || EditorApplication.isPlayingOrWillChangePlaymode) return false;
            var peer = CollabHub.Users.Values
                .Where(u => u.id != CollabHub.MyId && CollabHub.InMyScene(u) && !u.playing)
                .OrderByDescending(u => u.host).FirstOrDefault();
            if (peer == null) return false;
            requestedFrom = peer.id;
            awaitingSnap = true;
            snapDeadline = EditorApplication.timeSinceStartup + 30; // incoming edits wait until the snapshot is in
            CollabHub.Send(new Msg { t = "relay", k = "sync_req", to = peer.id });
            CollabHub.Log("Syncing scene from " + peer.name);
            return true;
        }

        /// <summary>First join as guest: go to the host's scene and take its state.</summary>
        public static void RequestFollow(string hostId)
        {
            if (!CollabSettings.SyncScene) return;
            double now = EditorApplication.timeSinceStartup;
            followPending = true; followDeadline = now + 45;
            requestedFrom = hostId;
            awaitingSnap = true; snapDeadline = now + 45;
            CollabHub.Send(new Msg { t = "relay", k = "sync_req", to = hostId, c = "follow" });
        }

        // ------------------------------------------------------------ baked lighting

        static void OnBakeCompleted()
        {
            if (!syncOn || EditorApplication.isPlayingOrWillChangePlaymode) return;
            EditorApplication.delayCall += SendLightingNow; // let Unity finish writing/importing the new lightmaps first
        }

        /// <summary>Pushes the lighting data + lightmap files and the per-renderer lightmap data to everyone.</summary>
        public static void SendLightingNow()
        {
            if (!CollabHub.Connected || !CollabSettings.SyncScene || EditorApplication.isPlayingOrWillChangePlaymode) return;
            var all = BuildBake();
            AssetSync.PushFiles(all.files.Select(f => f.path));
            SendBakeMsg(all, null);
            CollabHub.Log("Sent baked lighting (" + all.files.Count + " files, " + all.entries.Count + " renderers)");
        }

        static BakeMsg BuildBake()
        {
            var b = new BakeMsg();
            var lda = Lightmapping.lightingDataAsset;
            if (lda != null)
            {
                var p = AssetDatabase.GetAssetPath(lda);
                if (!string.IsNullOrEmpty(p))
                {
                    b.lightingData = AssetDatabase.AssetPathToGUID(p);
                    var dir = Path.GetDirectoryName(p).Replace('\\', '/');
                    foreach (var f in Directory.GetFiles(dir))
                    {
                        var fp = f.Replace('\\', '/');
                        if (fp.EndsWith(".meta")) continue;
                        var h = AssetSync.LocalHash(fp);
                        if (h != null) b.files.Add(new ManifestEntry { path = fp, hash = h });
                    }
                }
            }
            try
            {
                LightingSettings ls;
                if (Lightmapping.TryGetLightingSettings(out ls) && ls != null)
                {
                    var sp = AssetDatabase.GetAssetPath(ls);
                    var h = string.IsNullOrEmpty(sp) ? null : AssetSync.LocalHash(sp);
                    if (h != null)
                    {
                        b.lightingSettings = AssetDatabase.AssetPathToGUID(sp);
                        if (!b.files.Any(f => f.path == sp)) b.files.Add(new ManifestEntry { path = sp, hash = h });
                    }
                }
            }
            catch { }

            foreach (var go in CollabRegistry.AllInScene())
            {
                var id = CollabRegistry.IdOf(go);
                var r = go.GetComponent<Renderer>();
                if (id == null || r == null) continue;
                if (r.lightmapIndex == -1 && r.realtimeLightmapIndex == -1) continue;
                b.entries.Add(new LmEntry { id = id, idx = r.lightmapIndex, so = r.lightmapScaleOffset, ridx = r.realtimeLightmapIndex, rso = r.realtimeLightmapScaleOffset });
            }
            return b;
        }

        static void SendBakeMsg(BakeMsg all, string to)
        {
            const int per = 1500;
            int n = Math.Max(1, (all.entries.Count + per - 1) / per);
            var bid = Guid.NewGuid().ToString("N");
            for (int i = 0; i < n; i++)
            {
                var part = new BakeMsg();
                if (i == 0) { part.lightingData = all.lightingData; part.lightingSettings = all.lightingSettings; part.files = all.files; }
                part.entries = all.entries.Skip(i * per).Take(per).ToList();
                CollabHub.Send(new Msg { t = "relay", k = "bake", to = to, a = bid, b = i + "/" + n, d = JsonUtility.ToJson(part) });
            }
        }

        static void OnBakePart(Msg m)
        {
            var p = m.b.Split('/');
            int i = int.Parse(p[0]), n = int.Parse(p[1]);
            List<BakeMsg> parts;
            if (!bakeAsm.TryGetValue(m.a, out parts)) bakeAsm[m.a] = parts = new List<BakeMsg>(new BakeMsg[n]);
            parts[i] = JsonUtility.FromJson<BakeMsg>(m.d);
            if (parts.Any(x => x == null)) return;
            bakeAsm.Remove(m.a);
            var all = parts[0];
            for (int k = 1; k < parts.Count; k++) all.entries.AddRange(parts[k].entries);
            pendingBake = all; bakeFrom = m.f; bakeSince = EditorApplication.timeSinceStartup; bakeRequested = false;
        }

        /// <summary>Applies received lighting once every file has arrived (same hash) and the scene itself is in place.</summary>
        static void TryApplyBake(double now)
        {
            var b = pendingBake;
            if (awaitingSnap || pendingSnap != null || held.Count > 0 || AssetSync.Busy || Lightmapping.isRunning) return;
            if (now - bakeSince > 120) { CollabHub.Log("Lighting files never arrived, giving up. Use Sync > Resync."); pendingBake = null; return; }

            var missing = new List<string>();
            foreach (var f in b.files)
            {
                var h = AssetSync.LocalHash(f.path);
                if (h == null || h != f.hash) missing.Add(f.path);
            }
            if (missing.Count > 0)
            {
                if (!bakeRequested && now - bakeSince > 6) { bakeRequested = true; AssetSync.RequestFiles(bakeFrom, missing); }
                return;
            }

            LightingDataAsset lda = null;
            if (!string.IsNullOrEmpty(b.lightingData))
            {
                var path = AssetDatabase.GUIDToAssetPath(b.lightingData);
                if (string.IsNullOrEmpty(path)) return; // not imported yet
                lda = AssetDatabase.LoadAssetAtPath<LightingDataAsset>(path);
                if (lda == null) return;
            }
            if (!string.IsNullOrEmpty(b.lightingSettings))
            {
                var sp = AssetDatabase.GUIDToAssetPath(b.lightingSettings);
                var ls = string.IsNullOrEmpty(sp) ? null : AssetDatabase.LoadAssetAtPath<LightingSettings>(sp);
                if (ls != null) { try { Lightmapping.lightingSettings = ls; } catch (Exception e) { Debug.LogWarning("[Collab] lighting settings: " + e.Message); } }
            }
            Lightmapping.lightingDataAsset = lda;

            int applied = 0;
            foreach (var e in b.entries)
            {
                var go = CollabRegistry.Find(e.id);
                var r = go != null ? go.GetComponent<Renderer>() : null;
                if (r == null) continue;
                r.lightmapIndex = e.idx; r.lightmapScaleOffset = e.so;
                r.realtimeLightmapIndex = e.ridx; r.realtimeLightmapScaleOffset = e.rso;
                EditorUtility.SetDirty(r);
                applied++;
            }
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            pendingBake = null;
            CollabHub.Log("Baked lighting applied (" + applied + " renderers)");
        }

        // ------------------------------------------------------------ selection

        public static void SendSelection(string to)
        {
            var ids = new IdList();
            foreach (var g in Selection.gameObjects)
            {
                if (EditorUtility.IsPersistent(g)) continue;
                var id = CollabRegistry.IdOf(g);
                if (id != null) ids.ids.Add(id);
            }
            CollabHub.Relay("sel", ids, to);
        }
    }
}
