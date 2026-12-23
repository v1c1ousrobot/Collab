using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityCollab
{
    /// <summary>
    /// Syncs Assets/, Packages/ and ProjectSettings/ through the room host. A fresh join pulls the host's current files;
    /// generated Library data and the Collab tool itself are excluded.
    /// </summary>
    [InitializeOnLoad]
    public static class AssetSync
    {
        const int Chunk = 192 * 1024;
        const long MaxBytes = 256L * 1024 * 1024; // lightmaps can be big
        const string ToolFolder = "Assets/Collab";

        class HashEntry { public long mtime, size; public string hash; }
        class Incoming { public string path, hash; public long mtime; public int n, got; public byte[][] parts; }

        static readonly ConcurrentDictionary<string, string> known = new ConcurrentDictionary<string, string>();
        static readonly ConcurrentDictionary<string, HashEntry> hashCache = new ConcurrentDictionary<string, HashEntry>();
        static readonly ConcurrentQueue<Action> main = new ConcurrentQueue<Action>();
        static readonly Dictionary<string, Incoming> incoming = new Dictionary<string, Incoming>();
        class SendJob { public Msg msg; public string path, to, id, hash; public long mtime; public byte[] data; public int n, i; }
        static readonly Queue<SendJob> sendQ = new Queue<SendJob>(); // chunks are built lazily so big files don't sit in memory as base64
        static readonly HashSet<string> needed = new HashSet<string>();
        static readonly HashSet<string> suppressDelete = new HashSet<string>();
        static readonly Dictionary<string, List<ManifestEntry>> manifestAsm = new Dictionary<string, List<ManifestEntry>>();

        static volatile bool codeOn = true;
        static bool assetsOn, expectingManifest, preferHostSnapshot;
        static double refreshAt, lastActivity, manifestDeadline;
        static DateTime connectedAtUtc = DateTime.UtcNow;
        static bool seeded, scanning;
        static double nextScan;

        static AssetSync()
        {
            EditorApplication.update += Update;
            CollabHub.OnRelay += OnRelay;
            CollabHub.OnWelcome += () =>
            {
                connectedAtUtc = DateTime.UtcNow;
                seeded = false; scanning = false; nextScan = EditorApplication.timeSinceStartup + 2;
                needed.Clear(); incoming.Clear(); manifestAsm.Clear(); sendQ.Clear();
            };
            CollabHub.OnDisconnected += () => { expectingManifest = false; needed.Clear(); incoming.Clear(); sendQ.Clear(); };
        }

        public static bool Busy
        {
            get
            {
                if (!assetsOn) return false;
                double now = EditorApplication.timeSinceStartup;
                if (expectingManifest && now < manifestDeadline) return true;
                if (needed.Count > 0 && now - lastActivity < 30) return true;
                return refreshAt > 0 || incoming.Count > 0 || EditorApplication.isUpdating || EditorApplication.isCompiling;
            }
        }

        public static void ExpectManifest()
        {
            expectingManifest = true;
            manifestDeadline = EditorApplication.timeSinceStartup + 25;
        }

        public static void PrepareHostSnapshotPull()
        {
            preferHostSnapshot = true;
            ExpectManifest();
        }

        // ------------------------------------------------------------ paths

        static bool Allowed(string p)
        {
            if (string.IsNullOrEmpty(p)) return false;
            p = p.Replace('\\', '/');
            if (!(p.StartsWith("Assets/") || p.StartsWith("Packages/") || p.StartsWith("ProjectSettings/")) || p.Contains("..") || p.Contains("//")) return false;
            if (p == ToolFolder || p.StartsWith(ToolFolder + "/") || p == ToolFolder + ".meta") return false;
            foreach (var seg in p.Split('/'))
                if (seg.StartsWith(".") || seg.EndsWith("~")) return false;
            var q = p.EndsWith(".meta") ? p.Substring(0, p.Length - 5) : p;
            if (!codeOn && p.StartsWith("Assets/"))
            {
                var ext = Path.GetExtension(q).ToLowerInvariant();
                if (ext == ".cs" || ext == ".dll" || ext == ".asmdef" || ext == ".asmref" || ext == ".rsp") return false;
            }
            return true;
        }

        static bool IsOpenScene(string p)
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
                if (SceneManager.GetSceneAt(i).path == p) return true;
            return false;
        }

        static string Md5(byte[] data)
        {
            using (var md5 = MD5.Create()) return BitConverter.ToString(md5.ComputeHash(data)).Replace("-", "");
        }

        static string HashFile(string path)
        {
            using (var md5 = MD5.Create())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                return BitConverter.ToString(md5.ComputeHash(fs)).Replace("-", "");
        }

        // ------------------------------------------------------------ update loop

        static void Update()
        {
            Action a;
            while (main.TryDequeue(out a)) { try { a(); } catch (Exception e) { Debug.LogException(e); } }
            codeOn = CollabSettings.SyncCode;
            assetsOn = CollabHub.Connected && CollabSettings.SyncAssets;
            if (!assetsOn) return;

            while (sendQ.Count > 0 && CollabHub.Client != null && CollabHub.Client.OutboxCount < 6)
            {
                var j = sendQ.Peek();
                if (j.msg != null) { CollabHub.Send(j.msg); sendQ.Dequeue(); continue; }
                int len = Math.Min(Chunk, j.data.Length - j.i * Chunk);
                var fc = new FileChunk
                {
                    id = j.id, path = j.path, i = j.i, n = j.n, mtime = j.mtime, hash = j.hash,
                    b64 = Convert.ToBase64String(j.data, j.i * Chunk, Math.Max(0, len))
                };
                CollabHub.Send(new Msg { t = "relay", k = "af", to = j.to, d = JsonUtility.ToJson(fc) });
                if (++j.i >= j.n) sendQ.Dequeue();
            }

            double now = EditorApplication.timeSinceStartup;
            if (refreshAt > 0 && now >= refreshAt && incoming.Count == 0 && !EditorApplication.isCompiling)
            {
                refreshAt = 0;
                AssetDatabase.Refresh();
            }
            if (expectingManifest && now >= manifestDeadline) expectingManifest = false;
            if (now >= nextScan && !scanning) { nextScan = now + 6; Scan(); }
        }

        /// <summary>
        /// Safety net next to the import callback: every few seconds compare files on disk with what we last sent/received and
        /// push anything that changed (files copied into Assets keep their old modified date, which the callback alone can miss).
        /// The first pass only records the current state.
        /// </summary>
        static void Scan()
        {
            scanning = true;
            Task.Run(() =>
            {
                Dictionary<string, ManifestEntry> local = null;
                try { local = BuildLocal(); } catch { }
                main.Enqueue(() =>
                {
                    scanning = false;
                    if (local == null || !assetsOn) return;
                    if (!seeded)
                    {
                        foreach (var e in local.Values) known.TryAdd(e.path, e.hash);
                        seeded = true;
                        return;
                    }
                    foreach (var e in local.Values)
                    {
                        string kh;
                        if (known.TryGetValue(e.path, out kh) && kh == e.hash) continue;
                        if (needed.Contains(e.path)) continue;
                        QueueRaw(e.path, null, true);
                    }
                });
            });
        }

        // ------------------------------------------------------------ local changes -> network

        public static void OnLocalChanges(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
        {
            if (!assetsOn) return;
            var del = new PathList();
            foreach (var d in deleted.Concat(movedFrom))
            {
                if (!Allowed(d) || suppressDelete.Remove(d)) continue;
                string dummy;
                known.TryRemove(d, out dummy);
                del.paths.Add(d);
                del.paths.Add(d + ".meta");
            }
            if (del.paths.Count > 0) CollabHub.Relay("ad", del);
            foreach (var p in imported) if (Allowed(p)) QueueFile(p, null, false);
            foreach (var p in moved) if (Allowed(p)) QueueFile(p, null, true);
        }

        static void QueueFile(string p, string to, bool force)
        {
            if (Directory.Exists(p))
            {
                sendQ.Enqueue(new SendJob { msg = new Msg { t = "relay", k = "af", to = to, d = JsonUtility.ToJson(new FileChunk { id = Guid.NewGuid().ToString("N"), path = p, n = 0 }) } });
                QueueRaw(p + ".meta", to, force);
                return;
            }
            QueueRaw(p + ".meta", to, force); // meta first so the importer on the other side sees the right GUID
            QueueRaw(p, to, force);
        }

        static void QueueRaw(string p, string to, bool force)
        {
            FileInfo fi;
            try { fi = new FileInfo(p); if (!fi.Exists) return; } catch { return; }
            if (fi.Length > MaxBytes) { CollabHub.Log("Skipped (over 256 MB): " + p); return; }
            byte[] data;
            try { data = File.ReadAllBytes(p); } catch { return; }
            var hash = Md5(data);
            string kh;
            if (to == null && known.TryGetValue(p, out kh) && kh == hash) return;
            if (to == null) known[p] = hash;

            int n = Math.Max(1, (data.Length + Chunk - 1) / Chunk);
            sendQ.Enqueue(new SendJob { path = p, to = to, id = Guid.NewGuid().ToString("N"), hash = hash, mtime = fi.LastWriteTimeUtc.Ticks, data = data, n = n });
        }

        // ------------------------------------------------------------ helpers used by the lighting sync

        /// <summary>MD5 of a local file (cached by size + modified time), or null if it doesn't exist.</summary>
        public static string LocalHash(string p)
        {
            try
            {
                var fi = new FileInfo(p);
                if (!fi.Exists) return null;
                long mt = fi.LastWriteTimeUtc.Ticks, sz = fi.Length;
                HashEntry hc;
                if (!hashCache.TryGetValue(p, out hc) || hc.mtime != mt || hc.size != sz)
                {
                    hc = new HashEntry { mtime = mt, size = sz, hash = HashFile(p) };
                    hashCache[p] = hc;
                }
                return hc.hash;
            }
            catch { return null; }
        }

        /// <summary>Queues these files (and their .meta) for everyone right away.</summary>
        public static void PushFiles(IEnumerable<string> paths)
        {
            if (!assetsOn) return;
            foreach (var p in paths) if (Allowed(p)) QueueFile(p, null, true);
        }

        /// <summary>Asks one peer for these files (and their .meta).</summary>
        public static void RequestFiles(string from, List<string> paths)
        {
            if (!assetsOn || string.IsNullOrEmpty(from)) return;
            var list = new List<string>();
            foreach (var p in paths) { if (!Allowed(p)) continue; list.Add(p + ".meta"); list.Add(p); }
            foreach (var p in list) needed.Add(p);
            lastActivity = EditorApplication.timeSinceStartup;
            for (int i = 0; i < list.Count; i += 300)
                CollabHub.Send(new Msg { t = "relay", k = "an", to = from, d = JsonUtility.ToJson(new PathList { paths = list.Skip(i).Take(300).ToList() }) });
        }

        // ------------------------------------------------------------ manifests

        static Dictionary<string, ManifestEntry> BuildLocal()
        {
            var d = new Dictionary<string, ManifestEntry>();
            foreach (var root in new[] { "Assets", "Packages", "ProjectSettings" })
            {
                if (!Directory.Exists(root)) continue;
                foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    var p = f.Replace('\\', '/');
                    if (!Allowed(p)) continue;
                    long mt, sz;
                    try { var fi = new FileInfo(p); mt = fi.LastWriteTimeUtc.Ticks; sz = fi.Length; } catch { continue; }
                    if (sz > MaxBytes) continue;
                    HashEntry hc;
                    if (!hashCache.TryGetValue(p, out hc) || hc.mtime != mt || hc.size != sz)
                    {
                        try { hc = new HashEntry { mtime = mt, size = sz, hash = HashFile(p) }; } catch { continue; }
                        hashCache[p] = hc;
                    }
                    d[p] = new ManifestEntry { path = p, hash = hc.hash, mtime = mt, size = sz };
                }
            }
            return d;
        }

        /// <summary>Sends our file list (to = one peer, or null = everyone). Hashing runs on a background thread.</summary>
        public static void SendManifest(string to)
        {
            if (!assetsOn && !(CollabHub.Connected && CollabSettings.SyncAssets)) return;
            Task.Run(() =>
            {
                var list = BuildLocal().Values.ToList();
                main.Enqueue(() =>
                {
                    const int per = 400;
                    int batches = Math.Max(1, (list.Count + per - 1) / per);
                    for (int i = 0; i < batches; i++)
                    {
                        var man = new Manifest { files = list.Skip(i * per).Take(per).ToList() };
                        CollabHub.Send(new Msg { t = "relay", k = "am", to = to, a = i == batches - 1 ? "1" : "0", d = JsonUtility.ToJson(man) });
                    }
                });
            });
        }

        static void OnManifestComplete(string from, List<ManifestEntry> remote)
        {
            var hostId = CollabHub.HostId;
            Task.Run(() =>
            {
                var local = BuildLocal();
                var need = new List<string>();
                var stale = new List<string>();
                var remotePaths = new HashSet<string>(remote.Select(r => r.path));
                foreach (var r in remote)
                {
                    ManifestEntry l;
                    if (!local.TryGetValue(r.path, out l)) need.Add(r.path);
                    else if (l.hash != r.hash && (from == hostId && preferHostSnapshot || r.mtime > l.mtime || (r.path.EndsWith(".meta") && from == hostId))) need.Add(r.path);
                }
                if (from == hostId && preferHostSnapshot)
                    stale = local.Keys.Where(p => Allowed(p) && !remotePaths.Contains(p)).ToList();
                main.Enqueue(() =>
                {
                    need = need.Where(p => Allowed(p) && !(p.EndsWith(".unity") && IsOpenScene(p))).ToList();
                    foreach (var p in need) needed.Add(p);
                    lastActivity = EditorApplication.timeSinceStartup;
                    for (int i = 0; i < need.Count; i += 300)
                        CollabHub.Send(new Msg { t = "relay", k = "an", to = from, d = JsonUtility.ToJson(new PathList { paths = need.Skip(i).Take(300).ToList() }) });
                    foreach (var p in stale) RemoveStaleFile(p);
                    if (from == hostId) { expectingManifest = false; preferHostSnapshot = false; }
                    if (need.Count > 0) CollabHub.Log("Requesting " + need.Count + " files");
                    if (stale.Count > 0) CollabHub.Log("Removed " + stale.Count + " local files absent from host snapshot (backups saved)");
                });
            });
        }

        static void RemoveStaleFile(string path)
        {
            if (!Allowed(path) || !File.Exists(path)) return;
            try
            {
                var backupRoot = Path.Combine("Library", "CollabBackups", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
                var backupPath = Path.Combine(backupRoot, path.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(backupPath));
                if (!File.Exists(backupPath)) File.Copy(path, backupPath);
                if (path.StartsWith("Assets/")) AssetDatabase.DeleteAsset(path);
                if (File.Exists(path)) File.Delete(path);
                known.TryRemove(path, out _);
            }
            catch (Exception e) { CollabHub.Log("Could not remove stale file " + path + ": " + e.Message); }
        }

        // ------------------------------------------------------------ network -> local

        static void OnRelay(Msg m)
        {
            if (!assetsOn) return;
            switch (m.k)
            {
                case "asset_req":
                    if (CollabHub.IsHost) SendManifest(m.f);
                    break;

                case "am":
                {
                    List<ManifestEntry> list;
                    if (!manifestAsm.TryGetValue(m.f, out list)) manifestAsm[m.f] = list = new List<ManifestEntry>();
                    list.AddRange(JsonUtility.FromJson<Manifest>(m.d).files);
                    if (m.a == "1") { manifestAsm.Remove(m.f); OnManifestComplete(m.f, list); }
                    break;
                }

                case "an":
                    foreach (var p in JsonUtility.FromJson<PathList>(m.d).paths)
                    {
                        if (!Allowed(p)) continue;
                        if (Directory.Exists(p)) QueueFile(p, m.f, true);
                        else QueueRaw(p, m.f, true);
                    }
                    break;

                case "af": HandleChunk(JsonUtility.FromJson<FileChunk>(m.d)); break;

                case "ad":
                    foreach (var p in JsonUtility.FromJson<PathList>(m.d).paths)
                    {
                        if (!Allowed(p)) continue;
                        string dummy;
                        known.TryRemove(p, out dummy);
                        if (File.Exists(p) || Directory.Exists(p))
                        {
                            suppressDelete.Add(p);
                            AssetDatabase.DeleteAsset(p);
                            if (File.Exists(p)) File.Delete(p);
                        }
                    }
                    refreshAt = EditorApplication.timeSinceStartup + 0.8;
                    break;
            }
        }

        static void HandleChunk(FileChunk c)
        {
            if (!Allowed(c.path)) return;
            lastActivity = EditorApplication.timeSinceStartup;
            if (c.n == 0)
            {
                Directory.CreateDirectory(c.path);
                refreshAt = lastActivity + 0.8;
                return;
            }
            Incoming inc;
            if (!incoming.TryGetValue(c.id, out inc))
                incoming[c.id] = inc = new Incoming { path = c.path, hash = c.hash, mtime = c.mtime, n = c.n, parts = new byte[c.n][] };
            if (c.i < 0 || c.i >= inc.n || inc.parts[c.i] != null) return;
            inc.parts[c.i] = Convert.FromBase64String(c.b64 ?? "");
            inc.got++;
            if (inc.got < inc.n) return;

            incoming.Remove(c.id);
            needed.Remove(inc.path);
            int total = 0;
            foreach (var part in inc.parts) total += part.Length;
            var bytes = new byte[total];
            int off = 0;
            foreach (var part in inc.parts) { Buffer.BlockCopy(part, 0, bytes, off, part.Length); off += part.Length; }
            if (Md5(bytes) != inc.hash) { CollabHub.Log("Hash mismatch, dropped " + inc.path); return; }
            if (inc.path.EndsWith(".unity") && IsOpenScene(inc.path)) return; // open scenes sync live instead

            if (File.Exists(inc.path))
            {
                try { if (HashFile(inc.path) == inc.hash) return; } catch { }
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(inc.path));
                if (File.Exists(inc.path))
                {
                    var backupRoot = Path.Combine("Library", "CollabBackups", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
                    var backupPath = Path.Combine(backupRoot, inc.path.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(backupPath));
                    if (!File.Exists(backupPath)) File.Copy(inc.path, backupPath);
                }
                known[inc.path] = inc.hash;
                File.WriteAllBytes(inc.path, bytes);
                File.SetLastWriteTimeUtc(inc.path, new DateTime(inc.mtime, DateTimeKind.Utc));
                refreshAt = EditorApplication.timeSinceStartup + 0.8;
            }
            catch (Exception e) { CollabHub.Log("Write failed: " + inc.path + " (" + e.Message + ")"); }
        }
    }

    class CollabAssetPostprocessor : AssetPostprocessor
    {
        static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
        {
            AssetSync.OnLocalChanges(imported, deleted, moved, movedFrom);
        }
    }
}
