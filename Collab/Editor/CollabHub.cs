using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityCollab
{
    public static class CollabSettings
    {
        const string P = "UnityCollab.";
        static string S(string k, string d) { return EditorPrefs.GetString(P + k, d); }
        static bool B(string k, bool d) { return EditorPrefs.GetBool(P + k, d); }

        public static string ServerUrl { get { return S("url", "wss://your-worker.your-name.workers.dev"); } set { EditorPrefs.SetString(P + "url", value); } }
        public static string Room { get { return S("room", ""); } set { EditorPrefs.SetString(P + "room", value); } }
        public static string Password { get { return S("pass", ""); } set { EditorPrefs.SetString(P + "pass", value); } }
        public static string PlayerName { get { return S("name", Environment.UserName); } set { EditorPrefs.SetString(P + "name", value); } }
        public static string Model { get { return S("model", ""); } set { EditorPrefs.SetString(P + "model", value); } }
        public static string ModelFolder { get { return S("modelfolder", "Assets/CollabPlayerModels"); } set { EditorPrefs.SetString(P + "modelfolder", value); } }
        public static float Scale { get { return EditorPrefs.GetFloat(P + "scale", 1f); } set { EditorPrefs.SetFloat(P + "scale", value); } }

        public static bool SyncScene { get { return B("syncscene", true); } set { EditorPrefs.SetBool(P + "syncscene", value); } }
        public static bool SyncAssets { get { return B("syncassets", true); } set { EditorPrefs.SetBool(P + "syncassets", value); } }
        public static bool SyncCode { get { return B("synccode", true); } set { EditorPrefs.SetBool(P + "synccode", value); } }
        public static bool TintAvatar { get { return B("tint", true); } set { EditorPrefs.SetBool(P + "tint", value); } }
        public static bool ShowNames { get { return B("names", true); } set { EditorPrefs.SetBool(P + "names", value); } }
        public static bool ShowPopup { get { return B("popup", true); } set { EditorPrefs.SetBool(P + "popup", value); } }
        public static bool AutoSaveAssets { get { return B("autosave", true); } set { EditorPrefs.SetBool(P + "autosave", value); } }

        public static Color PlayerColor
        {
            get
            {
                Color c;
                return ColorUtility.TryParseHtmlString("#" + S("color", ""), out c) ? c : DefaultColor();
            }
            set { EditorPrefs.SetString(P + "color", ColorUtility.ToHtmlStringRGBA(value)); }
        }

        static Color DefaultColor()
        {
            int h = Math.Abs(DeviceId.GetHashCode()) % 360;
            return Color.HSVToRGB(h / 360f, 0.7f, 1f);
        }

        /// <summary>Stable per install + project path. Used for blocking.</summary>
        public static string DeviceId
        {
            get
            {
                var raw = SystemInfo.deviceUniqueIdentifier + "|" + Application.dataPath;
                using (var md5 = MD5.Create())
                    return BitConverter.ToString(md5.ComputeHash(Encoding.UTF8.GetBytes(raw))).Replace("-", "").ToLowerInvariant();
            }
        }
    }

    public class PendingReq { public string id, name, device; }

    [InitializeOnLoad]
    public static class CollabHub
    {
        const string KeyActive = "UnityCollab.Active";
        const string KeyHost = "UnityCollab.Host";
        const string KeyFresh = "UnityCollab.Fresh";

        public static CollabClient Client;
        public static bool Connected, IsHost, WantHost;
        public static string MyId = "", Status = "Disconnected";
        public static readonly Dictionary<string, UserInfo> Users = new Dictionary<string, UserInfo>();
        public static readonly List<PendingReq> Pending = new List<PendingReq>();
        public static List<BlockInfo> Blocked = new List<BlockInfo>();
        public static readonly List<string> LogLines = new List<string>();

        public static bool FreshJoin; // true when this connection was started by the user (not an automatic reconnect)

        public static event Action Changed;
        public static event Action OnWelcome;
        public static event Action OnDisconnected;
        public static event Action<string> OnPeerJoined;
        public static event Action<string> OnPeerLeft;
        public static event Action<Msg> OnRelay;

        static double reconnectAt, nextPing;
        static int tries;
        static bool fatal;

        static CollabHub()
        {
            EditorApplication.update += Tick;
            AssemblyReloadEvents.beforeAssemblyReload += () => { if (Client != null) Client.Stop(); };
            if (SessionState.GetBool(KeyActive, false))
                EditorApplication.delayCall += () => Connect(SessionState.GetBool(KeyHost, false), false);
        }

        public static string HostId
        {
            get { var h = Users.Values.FirstOrDefault(u => u.host); return h != null ? h.id : null; }
        }

        public static string MyScene { get { return SceneManager.GetActiveScene().path ?? ""; } }

        /// <summary>True if this user has announced that they are in the same active scene as me.</summary>
        public static bool InMyScene(UserInfo u)
        {
            return u != null && u.hasScene && u.scene == MyScene;
        }

        public static bool InMyScene(string userId)
        {
            UserInfo u;
            return userId != null && Users.TryGetValue(userId, out u) && InMyScene(u);
        }

        public static void Log(string s)
        {
            LogLines.Add(DateTime.Now.ToString("HH:mm:ss") + "  " + s);
            if (LogLines.Count > 80) LogLines.RemoveAt(0);
            if (Changed != null) Changed();
        }

        static UserInfo MyInfo(bool host)
        {
            return new UserInfo
            {
                id = MyId, name = CollabSettings.PlayerName, color = CollabSettings.PlayerColor,
                model = CollabSettings.Model, scale = CollabSettings.Scale, host = host,
                scene = MyScene, hasScene = true, playing = EditorApplication.isPlayingOrWillChangePlaymode
            };
        }

        public static void Connect(bool host, bool fresh = true)
        {
            if (Client != null) { Client.Stop(); Client = null; }
            var room = CollabSettings.Room.Trim().ToLowerInvariant();
            if (room.Length < 3) { Status = "Room code needs at least 3 characters."; if (Changed != null) Changed(); return; }
            var url = CollabSettings.ServerUrl.Trim().TrimEnd('/');
            url = url.Replace("https://", "wss://").Replace("http://", "ws://");
            if (!url.StartsWith("ws")) url = "wss://" + url;
            url += "/ws?room=" + Uri.EscapeDataString(room);

            WantHost = host; fatal = false;
            if (fresh) SessionState.SetBool(KeyFresh, true);
            Status = host ? "Starting room…" : "Connecting…";
            var hello = new Msg { t = "hello", a = room, b = CollabSettings.Password, c = CollabSettings.DeviceId, d = JsonUtility.ToJson(MyInfo(host)) };
            Client = new CollabClient();
            Client.Start(url, JsonUtility.ToJson(hello));
            SessionState.SetBool(KeyActive, true);
            SessionState.SetBool(KeyHost, host);
            nextPing = EditorApplication.timeSinceStartup + 20;
            if (Changed != null) Changed();
        }

        public static void Disconnect()
        {
            SessionState.SetBool(KeyActive, false);
            reconnectAt = 0; tries = 0;
            DropConnection();
            Status = "Disconnected";
            if (Changed != null) Changed();
        }

        static void DropConnection()
        {
            if (Client != null) Client.Stop();
            Client = null; Connected = false; IsHost = false;
            Users.Clear(); Pending.Clear();
            if (OnDisconnected != null) OnDisconnected();
            if (Changed != null) Changed();
        }

        public static void Send(Msg m) { if (Client != null) Client.Send(JsonUtility.ToJson(m)); }

        public static void Relay(string kind, object payload, string to = null)
        {
            if (Client == null || !Connected) return;
            Send(new Msg { t = "relay", k = kind, to = to, d = JsonUtility.ToJson(payload) });
        }

        public static void SendUserInfo(string to = null)
        {
            if (!Connected) return;
            var u = MyInfo(IsHost); u.id = MyId;
            Users[MyId] = u;
            Relay("user", u, to);
            if (Changed != null) Changed();
        }

        /// <summary>
        /// follow = first join: go to the host's scene. Otherwise only sync with someone who is in the same scene as me.
        /// Host: pushes its scene to everyone (people in other scenes ignore it).
        /// </summary>
        public static void RequestSync(bool follow = false)
        {
            if (!Connected) return;
            if (IsHost) { SceneSync.BroadcastSnapshot(null); AssetSync.SendManifest(null); return; }
            var host = HostId;
            if (host == null) return;
            if (follow) AssetSync.PrepareHostSnapshotPull();
            Relay("asset_req", new IdList(), host);
            AssetSync.ExpectManifest();
            AssetSync.SendManifest(host);
            if (follow) SceneSync.RequestFollow(host); else SceneSync.SyncWithPeer();
        }

        public static void Decide(string id, string action)
        {
            Send(new Msg { t = "decide", a = id, b = action });
            Pending.RemoveAll(p => p.id == id);
            if (Changed != null) Changed();
        }

        public static void Unblock(string device) { Send(new Msg { t = "unblock", a = device }); }

        static void Tick()
        {
            double now = EditorApplication.timeSinceStartup;
            if (Client != null)
            {
                string s; int guard = 0;
                while (guard++ < 60 && Client != null && Client.TryRead(out s)) Handle(s);
                if (Client != null && Client.Closed)
                {
                    var err = Client.LastError;
                    DropConnection();
                    if (SessionState.GetBool(KeyActive, false) && !fatal)
                    {
                        Status = "Connection lost, retrying…" + (string.IsNullOrEmpty(err) ? "" : " (" + err + ")");
                        reconnectAt = now + 2.5;
                    }
                    else if (!fatal) Status = string.IsNullOrEmpty(err) ? "Disconnected" : "Disconnected: " + err;
                    if (Changed != null) Changed();
                }
                else if (Client != null && Connected && now > nextPing)
                {
                    Client.Send("{\"t\":\"ping\"}");
                    nextPing = now + 20;
                }
            }
            else if (reconnectAt > 0 && now >= reconnectAt)
            {
                reconnectAt = 0;
                if (++tries <= 8) Connect(SessionState.GetBool(KeyHost, false), false);
                else { Status = "Gave up reconnecting."; SessionState.SetBool(KeyActive, false); if (Changed != null) Changed(); }
            }
        }

        static void Fatal(string status)
        {
            fatal = true;
            SessionState.SetBool(KeyActive, false);
            DropConnection();
            Status = status;
            Log(status);
        }

        static void Handle(string json)
        {
            Msg m;
            try { m = JsonUtility.FromJson<Msg>(json); } catch { return; }
            if (m == null || string.IsNullOrEmpty(m.t)) return;

            switch (m.t)
            {
                case "error": Fatal(m.d); break;
                case "denied": Fatal("The host denied your request."); break;
                case "blocked": Fatal("You are blocked from this room."); break;
                case "pending": Status = "Waiting for the host to accept you…"; if (Changed != null) Changed(); break;

                case "welcome":
                {
                    MyId = m.a; IsHost = m.b == "host"; Connected = true; tries = 0;
                    var ul = JsonUtility.FromJson<UserList>(m.d);
                    Users.Clear();
                    foreach (var u in ul.users) Users[u.id] = u;
                    Blocked = ul.blocked ?? new List<BlockInfo>();
                    Status = (IsHost ? "Hosting room \"" : "Joined room \"") + CollabSettings.Room + "\"";
                    Log(Status);
                    FreshJoin = SessionState.GetBool(KeyFresh, false);
                    SessionState.SetBool(KeyFresh, false);
                    if (OnWelcome != null) OnWelcome();
                    SendUserInfo();
                    if (!IsHost && FreshJoin && !EditorApplication.isPlayingOrWillChangePlaymode) RequestSync(true);
                    break;
                }

                case "peer_join":
                {
                    var u = JsonUtility.FromJson<UserInfo>(m.d);
                    Users[u.id] = u;
                    Log(u.name + " joined");
                    SendUserInfo(u.id);
                    if (OnPeerJoined != null) OnPeerJoined(u.id);
                    if (Changed != null) Changed();
                    break;
                }

                case "peer_leave":
                {
                    UserInfo u;
                    if (Users.TryGetValue(m.a, out u)) Log(u.name + " left");
                    Users.Remove(m.a);
                    if (OnPeerLeft != null) OnPeerLeft(m.a);
                    if (Changed != null) Changed();
                    break;
                }

                case "request":
                {
                    Pending.Add(new PendingReq { id = m.a, name = m.b, device = m.c });
                    Log(m.b + " wants to join");
                    var id = m.a;
                    if (CollabSettings.ShowPopup) EditorApplication.delayCall += () => Prompt(id);
                    if (Changed != null) Changed();
                    break;
                }

                case "request_cancel":
                    Pending.RemoveAll(p => p.id == m.a);
                    if (Changed != null) Changed();
                    break;

                case "blocklist":
                    Blocked = JsonUtility.FromJson<UserList>(m.d).blocked ?? new List<BlockInfo>();
                    if (Changed != null) Changed();
                    break;

                case "relay":
                    if (m.k == "user")
                    {
                        var u = JsonUtility.FromJson<UserInfo>(m.d);
                        u.id = m.f;
                        UserInfo old;
                        if (Users.TryGetValue(m.f, out old)) u.host = old.host;
                        Users[m.f] = u;
                        if (Changed != null) Changed();
                    }
                    if (OnRelay != null) OnRelay(m);
                    break;
            }
        }

        static void Prompt(string id)
        {
            var req = Pending.FirstOrDefault(p => p.id == id);
            if (req == null || !Connected) return;
            int r = EditorUtility.DisplayDialogComplex("Collab join request",
                "\"" + req.name + "\" wants to join room \"" + CollabSettings.Room + "\".",
                "Accept", "Deny", "Block");
            Decide(id, r == 0 ? "accept" : r == 2 ? "block" : "deny");
        }
    }
}
