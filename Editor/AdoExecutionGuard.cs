using System.Collections.Generic;
using SHIKI.ADO;
using UnityEngine;

namespace SHIKI.ADO.Editor
{
    public enum AdoExecutionSource
    {
        Standalone = 0,
        VrcSdk = 1,
        Ndmf = 2
    }

    public static class AdoExecutionGuard
    {
        private static readonly HashSet<int> ExecutedAvatarIds = new HashSet<int>();
        public static bool IsNdmfActive { get; private set; }

        public static void RegisterNdmfAvailability(bool active = true)
        {
            IsNdmfActive = active;
        }

        public static bool HasExecuted(GameObject avatarRoot) =>
            avatarRoot && ExecutedAvatarIds.Contains(avatarRoot.GetInstanceID());

        public static void MarkExecuted(GameObject avatarRoot)
        {
            if (avatarRoot) ExecutedAvatarIds.Add(avatarRoot.GetInstanceID());
        }

        public static void Clear(GameObject avatarRoot)
        {
            if (avatarRoot) ExecutedAvatarIds.Remove(avatarRoot.GetInstanceID());
        }

        public static bool ShouldSkipVrcSdk(GameObject avatarRoot)
        {
            if (!avatarRoot) return true;
            if (IsNdmfActive) return true;
            if (HasExecuted(avatarRoot)) return true;
            if (avatarRoot.GetComponentInChildren<AdoAppliedMarker>(true) != null) return true;
            return false;
        }
    }
}
