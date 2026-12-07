using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Safety
{
    /// <summary>
    /// Tracks Copy-on-Write cloned assets created during optimization so source assets are never mutated.
    /// </summary>
    public sealed class AssetCloneRegistry
    {
        private readonly Dictionary<UnityEngine.Object, UnityEngine.Object> clones =
            new Dictionary<UnityEngine.Object, UnityEngine.Object>();
        private readonly HashSet<string> createdAssetPaths = new HashSet<string>(StringComparer.Ordinal);

        public IReadOnlyCollection<string> CreatedAssetPaths => createdAssetPaths;

        public void RegisterClone(UnityEngine.Object source, UnityEngine.Object clone, string assetPath = null)
        {
            if (source && clone) clones[source] = clone;
            if (!string.IsNullOrEmpty(assetPath)) createdAssetPaths.Add(assetPath);
        }

        public bool TryGetClone<T>(T source, out T clone) where T : UnityEngine.Object
        {
            if (source && clones.TryGetValue(source, out var obj) && obj is T typed)
            {
                clone = typed;
                return true;
            }
            clone = null;
            return false;
        }
    }
}
