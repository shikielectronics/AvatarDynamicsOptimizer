using System;
using SHIKI.ADO;
using UnityEditor;
using UnityEngine;

namespace SHIKI.ADO.Editor
{
    /// <summary>Project-level window state. The profile stays editable without a scene avatar.</summary>
    [FilePath("ProjectSettings/AdoWindowState.asset", FilePathAttribute.Location.ProjectFolder)]
    internal sealed class AdoWindowState : ScriptableSingleton<AdoWindowState>
    {
        [SerializeField] internal string avatarGlobalObjectId = "";
        [SerializeField] internal AdoProfileData profile = new AdoProfileData();
        [SerializeField] internal int page;
        [SerializeField] internal bool sidebarCollapsed;

        internal void EnsureInitialized()
        {
            if (profile == null) profile = new AdoProfileData();
            if (avatarGlobalObjectId == null) avatarGlobalObjectId = "";
        }

        internal GameObject ResolveAvatar()
        {
            if (string.IsNullOrEmpty(avatarGlobalObjectId)) return null;
            if (!GlobalObjectId.TryParse(avatarGlobalObjectId, out var id)) return null;
            return GlobalObjectId.GlobalObjectIdentifierToObjectSlow(id) as GameObject;
        }

        internal void SetAvatar(GameObject avatar)
        {
            avatarGlobalObjectId = avatar ? GlobalObjectId.GetGlobalObjectIdSlow(avatar).ToString() : "";
        }

        internal void SaveNow()
        {
            EnsureInitialized();
            Save(true);
        }
    }
}
