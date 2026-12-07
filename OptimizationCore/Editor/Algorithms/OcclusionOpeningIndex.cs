using System;
using System.Collections.Generic;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    internal sealed class OcclusionOpeningIndex
    {
        private struct Segment
        {
            internal Vector3 a, b;
            internal float cx, cy, cz;
            internal float minX, minY, minZ, maxX, maxY, maxZ;
        }

        private struct FlatNode
        {
            internal float minX, minY, minZ;
            internal float maxX, maxY, maxZ;
            internal int leftOrStart;
            internal int rightOrCount; // < 0 means leaf: start = leftOrStart, count = -rightOrCount
        }

        private readonly Segment[] segments;
        private readonly FlatNode[] nodes;
        private int nodeCount;

        internal OcclusionOpeningIndex(List<OcclusionRayTree.Triangle> triangles, float edgeEpsilon = 0.00001f)
            : this(BuildSegmentsFromTriangles(triangles, edgeEpsilon))
        {
        }

        internal OcclusionOpeningIndex(Vector3[] vertices, int[] indices, float edgeEpsilon = 0.00001f)
            : this(BuildSegmentsFromIndexed(vertices, indices, edgeEpsilon))
        {
        }

        private OcclusionOpeningIndex(Segment[] segs)
        {
            segments = segs ?? Array.Empty<Segment>();
            if (segments.Length > 0)
            {
                nodes = new FlatNode[Math.Max(1, segments.Length * 2)];
                nodeCount = 0;
                Build(0, segments.Length);
            }
        }

        private static Segment[] BuildSegmentsFromTriangles(List<OcclusionRayTree.Triangle> triangles, float edgeEpsilon)
        {
            if (triangles == null || triangles.Count == 0) return Array.Empty<Segment>();
            var vertices = new Vector3[triangles.Count * 3];
            var indices = new int[vertices.Length];
            for (int i = 0; i < triangles.Count; i++)
            {
                int o = i * 3;
                vertices[o] = triangles[i].a;
                vertices[o + 1] = triangles[i].b;
                vertices[o + 2] = triangles[i].c;
                indices[o] = o;
                indices[o + 1] = o + 1;
                indices[o + 2] = o + 2;
            }
            return BuildSegmentsFromIndexed(vertices, indices, edgeEpsilon);
        }

        private static Segment[] BuildSegmentsFromIndexed(Vector3[] vertices, int[] indices, float edgeEpsilon)
        {
            if (vertices == null || indices == null || indices.Length < 3) return Array.Empty<Segment>();
            var edges = OcclusionFaceTopology.BoundaryEdges(vertices, indices, edgeEpsilon);
            var segs = new Segment[edges.Count];
            for (int i = 0; i < edges.Count; i++)
            {
                var a = edges[i].A;
                var b = edges[i].B;
                segs[i] = new Segment
                {
                    a = a,
                    b = b,
                    cx = (a.x + b.x) * 0.5f,
                    cy = (a.y + b.y) * 0.5f,
                    cz = (a.z + b.z) * 0.5f,
                    minX = a.x < b.x ? a.x : b.x,
                    minY = a.y < b.y ? a.y : b.y,
                    minZ = a.z < b.z ? a.z : b.z,
                    maxX = a.x > b.x ? a.x : b.x,
                    maxY = a.y > b.y ? a.y : b.y,
                    maxZ = a.z > b.z ? a.z : b.z
                };
            }
            return segs;
        }

        internal int Count => segments.Length;

        internal bool IsNear(Vector3 point, float maxDistance, out float nearestDistance)
        {
            nearestDistance = float.PositiveInfinity;
            if (nodeCount == 0 || maxDistance < 0f) return false;
            float maxSquared = maxDistance * maxDistance;
            float bestSq = float.PositiveInfinity;
            float px = point.x, py = point.y, pz = point.z;

            Span<int> stack = stackalloc int[64];
            int sp = 0;
            if (BoxSqrDistance(nodes[0], px, py, pz) <= maxSquared)
                stack[sp++] = 0;

            while (sp > 0)
            {
                int idx = stack[--sp];
                ref readonly var node = ref nodes[idx];
                if (BoxSqrDistance(node, px, py, pz) > maxSquared) continue;
                if (node.rightOrCount < 0)
                {
                    int start = node.leftOrStart;
                    int end = start - node.rightOrCount;
                    for (int i = start; i < end; i++)
                    {
                        float dSq = DistanceSquared(point, segments[i].a, segments[i].b);
                        if (dSq <= maxSquared && dSq < bestSq)
                            bestSq = dSq;
                    }
                    continue;
                }

                int left = node.leftOrStart;
                int right = node.rightOrCount;
                float dLeft = BoxSqrDistance(nodes[left], px, py, pz);
                float dRight = BoxSqrDistance(nodes[right], px, py, pz);
                if (dLeft <= dRight)
                {
                    if (dRight <= maxSquared && dRight < bestSq && sp < 64) stack[sp++] = right;
                    if (dLeft <= maxSquared && dLeft < bestSq && sp < 64) stack[sp++] = left;
                }
                else
                {
                    if (dLeft <= maxSquared && dLeft < bestSq && sp < 64) stack[sp++] = left;
                    if (dRight <= maxSquared && dRight < bestSq && sp < 64) stack[sp++] = right;
                }
            }

            if (!float.IsPositiveInfinity(bestSq))
                nearestDistance = Mathf.Sqrt(bestSq);
            return nearestDistance <= maxDistance;
        }

        private int Build(int start, int count)
        {
            int idx = nodeCount++;
            float minX = segments[start].minX, minY = segments[start].minY, minZ = segments[start].minZ;
            float maxX = segments[start].maxX, maxY = segments[start].maxY, maxZ = segments[start].maxZ;
            float cMinX = segments[start].cx, cMinY = segments[start].cy, cMinZ = segments[start].cz;
            float cMaxX = cMinX, cMaxY = cMinY, cMaxZ = cMinZ;
            int end = start + count;
            for (int i = start + 1; i < end; i++)
            {
                ref readonly var s = ref segments[i];
                if (s.minX < minX) minX = s.minX;
                if (s.minY < minY) minY = s.minY;
                if (s.minZ < minZ) minZ = s.minZ;
                if (s.maxX > maxX) maxX = s.maxX;
                if (s.maxY > maxY) maxY = s.maxY;
                if (s.maxZ > maxZ) maxZ = s.maxZ;
                if (s.cx < cMinX) cMinX = s.cx; else if (s.cx > cMaxX) cMaxX = s.cx;
                if (s.cy < cMinY) cMinY = s.cy; else if (s.cy > cMaxY) cMaxY = s.cy;
                if (s.cz < cMinZ) cMinZ = s.cz; else if (s.cz > cMaxZ) cMaxZ = s.cz;
            }

            nodes[idx].minX = minX; nodes[idx].minY = minY; nodes[idx].minZ = minZ;
            nodes[idx].maxX = maxX; nodes[idx].maxY = maxY; nodes[idx].maxZ = maxZ;

            if (count <= 12)
            {
                nodes[idx].leftOrStart = start;
                nodes[idx].rightOrCount = -count;
                return idx;
            }

            float sx = cMaxX - cMinX, sy = cMaxY - cMinY, sz = cMaxZ - cMinZ;
            int axis = sx >= sy ? (sx >= sz ? 0 : 2) : (sy >= sz ? 1 : 2);
            float mid = axis == 0 ? (cMinX + cMaxX) * 0.5f : (axis == 1 ? (cMinY + cMaxY) * 0.5f : (cMinZ + cMaxZ) * 0.5f);

            int split = Partition(start, end, axis, mid);
            if (split <= start || split >= end) split = start + (count >> 1);

            int left = Build(start, split - start);
            int right = Build(split, end - split);
            nodes[idx].leftOrStart = left;
            nodes[idx].rightOrCount = right;
            return idx;
        }

        private int Partition(int start, int end, int axis, float mid)
        {
            int i = start, j = end - 1;
            while (i <= j)
            {
                float c = axis == 0 ? segments[i].cx : (axis == 1 ? segments[i].cy : segments[i].cz);
                if (c < mid) { i++; }
                else
                {
                    var tmp = segments[i];
                    segments[i] = segments[j];
                    segments[j] = tmp;
                    j--;
                }
            }
            return i;
        }

        private static float BoxSqrDistance(in FlatNode n, float px, float py, float pz)
        {
            float dx = px < n.minX ? n.minX - px : (px > n.maxX ? px - n.maxX : 0f);
            float dy = py < n.minY ? n.minY - py : (py > n.maxY ? py - n.maxY : 0f);
            float dz = pz < n.minZ ? n.minZ - pz : (pz > n.maxZ ? pz - n.maxZ : 0f);
            return dx * dx + dy * dy + dz * dz;
        }

        private static float DistanceSquared(Vector3 point, Vector3 a, Vector3 b)
        {
            float ex = b.x - a.x, ey = b.y - a.y, ez = b.z - a.z;
            float lengthSquared = ex * ex + ey * ey + ez * ez;
            float t = lengthSquared > 1e-20f
                ? Mathf.Clamp01(((point.x - a.x) * ex + (point.y - a.y) * ey + (point.z - a.z) * ez) / lengthSquared)
                : 0f;
            float dx = point.x - (a.x + ex * t);
            float dy = point.y - (a.y + ey * t);
            float dz = point.z - (a.z + ez * t);
            return dx * dx + dy * dy + dz * dz;
        }
    }
}
