using SHIKI.ADO;
using UnityEngine;

namespace SHIKI.ADO.Editor
{
    [CreateAssetMenu(menuName = "SHIKI Avatar Tools/ADO Profile", fileName = "ADO_Profile")]
    public sealed class AdoProfileAsset : ScriptableObject
    {
        public AdoProfileData profile = new AdoProfileData();
    }
}
