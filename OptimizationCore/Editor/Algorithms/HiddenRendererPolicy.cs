using SHIKI.AvatarOptimization.Safety;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    // Single decision point for whether hidden-object pruning removes a Renderer.
    // Matches the HEAD HiddenObjectPrunePass rule; the remaining checks only keep more Renderers.
    internal static class HiddenRendererPolicy
    {
        internal static bool IsRemoved(Renderer renderer, GameObject root, AvatarReferenceGraph graph,
            bool removeHiddenObjects, bool preserveBlendShapes)
        {
            if (!renderer || !removeHiddenObjects) return false;
            if (preserveBlendShapes && HasBlendShapes(renderer)) return false;

            var rootTransform = root ? root.transform : null;
            for (var current = renderer.transform; current && current != rootTransform; current = current.parent)
            {
                if (current.gameObject.activeSelf) continue;
                if (graph != null)
                {
                    if (graph.IsProtected(current.gameObject, ProtectionScope.GameObjectActive)) continue;
                    if (graph.CanBecomeActiveSelf(current)) continue;
                }
                return true;
            }

            if (!renderer.enabled)
            {
                if (graph != null)
                {
                    if (graph.IsProtected(renderer, ProtectionScope.RendererEnabled) ||
                        graph.IsProtected(renderer.gameObject, ProtectionScope.GameObjectActive))
                        return false;
                    if (graph.CanBecomeEnabled(renderer)) return false;
                }
                return true;
            }
            return false;
        }

        internal static bool IsKept(Renderer renderer, GameObject root, AvatarReferenceGraph graph,
            bool removeHiddenObjects, bool preserveBlendShapes) =>
            renderer && !IsRemoved(renderer, root, graph, removeHiddenObjects, preserveBlendShapes);

        internal static bool HasBlendShapes(Renderer renderer)
        {
            var mesh = CoreAvatarAnalyzer.MeshOf(renderer);
            return mesh && mesh.blendShapeCount > 0;
        }
    }
}
