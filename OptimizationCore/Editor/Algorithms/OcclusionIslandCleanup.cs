using System.Collections.Generic;

namespace SHIKI.AvatarOptimization
{
    internal static class OcclusionIslandCleanup
    {
        internal static bool IsSmallEnclosedIsland(OcclusionFaceTopology topology,
            HashSet<int> component, HashSet<int> removalCandidates, HashSet<int> protectedOrOpeningFaces,
            float areaSquareMillimeters, int maximumFaces = 8, float maximumAreaSquareMillimeters = 25f)
        {
            if (topology == null || component == null || component.Count == 0 ||
                component.Count > maximumFaces || areaSquareMillimeters > maximumAreaSquareMillimeters)
                return false;
            if (topology.AdjacentToAny(component, protectedOrOpeningFaces)) return false;
            return topology.FullyEnclosedBy(component, removalCandidates);
        }
    }
}
