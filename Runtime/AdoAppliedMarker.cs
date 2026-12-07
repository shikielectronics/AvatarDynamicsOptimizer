using UnityEngine;

namespace SHIKI.ADO
{
    /// <summary>
    /// Marker attached to Standalone-generated copies to prevent accidental double optimization.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class AdoAppliedMarker : MonoBehaviour
    {
        public string appliedAtIso = "";
        public string executionSource = "Standalone";
    }
}
