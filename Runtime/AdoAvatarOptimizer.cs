using UnityEngine;

namespace SHIKI.ADO
{
    [DisallowMultipleComponent]
    [AddComponentMenu("SHIKI Avatar Tools/Avatar Dynamics Optimizer")]
    public sealed class AdoAvatarOptimizer : MonoBehaviour
    {
        public bool enabledOptimization = true;
        public bool applyOnVrcSdkBuild = true;
        public bool applyOnNdmfBuild = true;
        public AdoProfileData profile = new AdoProfileData();
    }
}
