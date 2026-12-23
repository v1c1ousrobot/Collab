using UnityEngine;

namespace UnityCollab
{
    /// <summary>
    /// Stable network id for a GameObject. Added automatically by the Collab tool (hidden in the inspector).
    /// Use Window > Collab > Sync > "Remove identities" before making a build if you don't want it shipped.
    /// </summary>
    [DisallowMultipleComponent]
    [AddComponentMenu("")]
    public class CollabIdentity : MonoBehaviour
    {
        public string id;
    }
}
