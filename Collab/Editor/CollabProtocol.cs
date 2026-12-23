using System;
using System.Collections.Generic;
using UnityEngine;

namespace UnityCollab
{
    /// <summary>Envelope sent over the websocket. t=type, f=from, to=target, k=relay kind, d=payload json, a/b/c=misc.</summary>
    [Serializable]
    public class Msg
    {
        public string t, f, to, k, d, a, b, c;
    }

    [Serializable]
    public class UserInfo
    {
        public string id, name, model, device;
        public string scene;          // active scene path of this user
        public bool hasScene;         // false until the user has announced a scene
        public bool playing;          // in (or entering) Play mode
        public Color color = Color.white;
        public bool host;
        public float scale = 1f;
    }

    [Serializable] public class BlockInfo { public string device, name; }

    [Serializable]
    public class UserList
    {
        public List<UserInfo> users = new List<UserInfo>();
        public List<BlockInfo> blocked = new List<BlockInfo>();
    }

    /// <summary>One serialized property. p=path, t=SerializedPropertyType, v=encoded value.</summary>
    [Serializable] public class Prop { public string p; public int t; public string v; }

    [Serializable]
    public class CompData
    {
        public string type;
        public List<Prop> props = new List<Prop>();
    }

    [Serializable]
    public class Node
    {
        public string id, parent, name, prefab, inPrefabOf, rel;
        public int index;
        public List<Prop> goProps = new List<Prop>();
        public List<CompData> comps = new List<CompData>();
    }

    [Serializable]
    public class Snapshot
    {
        public string scene;
        public List<Node> nodes = new List<Node>();
    }

    /// <summary>type == "" means the GameObject itself; otherwise component type + index among same-type components.</summary>
    [Serializable]
    public class PropsMsg
    {
        public string id, type;
        public int ti;
        public List<Prop> props = new List<Prop>();
    }

    [Serializable]
    public class StructMsg
    {
        public string id, parent, unpack;   // unpack: "", "completely" or "outermost" (prefab was unpacked)
        public int index;
        public List<string> types = new List<string>();
    }

    [Serializable] public class AssetPropsMsg { public string guid; public long fid; public List<Prop> props = new List<Prop>(); }
    [Serializable] public class IdList { public List<string> ids = new List<string>(); }
    [Serializable] public class CamMsg { public Vector3 pos; public Quaternion rot = Quaternion.identity; }

    [Serializable]
    public class FileChunk
    {
        public string id, path, hash, b64;
        public int i, n;       // n == 0 means "create directory"
        public long mtime;
    }

    [Serializable] public class ManifestEntry { public string path, hash; public long mtime, size; }
    [Serializable] public class Manifest { public List<ManifestEntry> files = new List<ManifestEntry>(); }
    [Serializable] public class PathList { public List<string> paths = new List<string>(); }

    /// <summary>Per-renderer baked lightmap data (index + scale/offset) for one GameObject.</summary>
    [Serializable] public class LmEntry { public string id; public int idx, ridx; public Vector4 so, rso; }

    /// <summary>Baked lighting: the LightingData asset, the lighting settings asset, the files that belong to them and per-renderer lightmap data.</summary>
    [Serializable]
    public class BakeMsg
    {
        public string lightingData, lightingSettings;
        public List<ManifestEntry> files = new List<ManifestEntry>();
        public List<LmEntry> entries = new List<LmEntry>();
    }
}
