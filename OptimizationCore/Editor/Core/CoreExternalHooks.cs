using System;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    /// <summary>
    /// Optional external preprocess hooks (e.g., ModularAvatarBake registered by AvatarTransmute).
    /// Remains null/no-op when ADO runs standalone.
    /// </summary>
    public static class CoreExternalHooks
    {
        public static Func<GameObject, bool> HasExternalPreprocessComponents;
        public static Func<GameObject, bool, Action<bool>, GameObject> RunExternalPreprocess;
    }
}
