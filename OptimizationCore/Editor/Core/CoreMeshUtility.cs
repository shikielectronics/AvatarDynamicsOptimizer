using System;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    public static class CoreMeshUtility
    {
        public static int CountTriangles(Mesh mesh)
        {
            if (!mesh) return 0;
            int total = 0;
            for (int s = 0; s < mesh.subMeshCount; s++)
            {
                if (mesh.GetTopology(s) == MeshTopology.Triangles)
                    total += (int)(mesh.GetIndexCount(s) / 3);
            }
            return total;
        }
    }
}
