using System;
using System.Collections.Generic;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    // SceneのPhysics設定やColliderを変更しない、メッシュ専用の読み取り用BVH。
    // フラット配列・非再帰スタック・スラブ交差により構築/検索ともに高速かつ完全スレッドセーフ。
    internal sealed class OcclusionRayTree
    {
        internal struct Triangle
        {
            internal Vector3 a, b, c, normal, center;
            internal Vector2 uvA, uvB, uvC;
            internal Func<Vector2, bool> covers;
            internal int facing; // 1: Back culling, -1: Front culling, 0: double sided

            internal Triangle(Vector3 a, Vector3 b, Vector3 c)
            {
                facing = 1;
                uvA = uvB = uvC = Vector2.zero;
                covers = null;
                this.a = a;
                this.b = b;
                this.c = c;
                normal = Vector3.Cross(b - a, c - a).normalized;
                center = (a + b + c) * (1f / 3f);
            }
        }

        private struct FlatTriangle
        {
            internal Vector3 a, b, c;
            internal Vector3 e1, e2;
            internal Vector3 normal;
            internal float cx, cy, cz;
            internal Vector2 uvA, uvB, uvC;
            internal Func<Vector2, bool> covers;
            internal int facing;
        }

        private struct FlatNode
        {
            internal float minX, minY, minZ;
            internal float maxX, maxY, maxZ;
            internal int leftOrStart;
            internal int rightOrCount; // < 0 means leaf: start = leftOrStart, count = -rightOrCount
        }

        private readonly FlatTriangle[] triangles;
        private readonly FlatNode[] nodes;
        private int nodeCount;
        private readonly bool trackOpenings;
        private readonly float openingEdgeEpsilon;
        private readonly object openingLock = new object();
        private volatile OcclusionOpeningIndex openings;

        internal OcclusionRayTree(List<Triangle> source, float openingEdgeEpsilon = 0.00001f, bool trackOpenings = true)
        {
            this.trackOpenings = trackOpenings;
            this.openingEdgeEpsilon = openingEdgeEpsilon;
            int count = source != null ? source.Count : 0;
            if (count == 0)
            {
                triangles = Array.Empty<FlatTriangle>();
                nodes = Array.Empty<FlatNode>();
                nodeCount = 0;
                return;
            }

            triangles = new FlatTriangle[count];
            for (int i = 0; i < count; i++)
            {
                var t = source[i];
                triangles[i] = new FlatTriangle
                {
                    a = t.a,
                    b = t.b,
                    c = t.c,
                    e1 = t.b - t.a,
                    e2 = t.c - t.a,
                    normal = t.normal,
                    cx = t.center.x,
                    cy = t.center.y,
                    cz = t.center.z,
                    uvA = t.uvA,
                    uvB = t.uvB,
                    uvC = t.uvC,
                    covers = t.covers,
                    facing = t.facing
                };
            }

            nodes = new FlatNode[Math.Max(1, count * 2)];
            nodeCount = 0;
            Build(0, count);
        }

        private int Build(int start, int count)
        {
            int idx = nodeCount++;
            ref readonly var t0 = ref triangles[start];
            float minX = t0.a.x, minY = t0.a.y, minZ = t0.a.z;
            float maxX = minX, maxY = minY, maxZ = minZ;
            float cMinX = t0.cx, cMinY = t0.cy, cMinZ = t0.cz;
            float cMaxX = cMinX, cMaxY = cMinY, cMaxZ = cMinZ;
            int end = start + count;
            for (int i = start; i < end; i++)
            {
                ref readonly var t = ref triangles[i];
                Encapsulate(t.a, ref minX, ref minY, ref minZ, ref maxX, ref maxY, ref maxZ);
                Encapsulate(t.b, ref minX, ref minY, ref minZ, ref maxX, ref maxY, ref maxZ);
                Encapsulate(t.c, ref minX, ref minY, ref minZ, ref maxX, ref maxY, ref maxZ);
                if (t.cx < cMinX) cMinX = t.cx; else if (t.cx > cMaxX) cMaxX = t.cx;
                if (t.cy < cMinY) cMinY = t.cy; else if (t.cy > cMaxY) cMaxY = t.cy;
                if (t.cz < cMinZ) cMinZ = t.cz; else if (t.cz > cMaxZ) cMaxZ = t.cz;
            }
            const float pad = 0.000001f;
            nodes[idx].minX = minX - pad; nodes[idx].minY = minY - pad; nodes[idx].minZ = minZ - pad;
            nodes[idx].maxX = maxX + pad; nodes[idx].maxY = maxY + pad; nodes[idx].maxZ = maxZ + pad;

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
                float c = axis == 0 ? triangles[i].cx : (axis == 1 ? triangles[i].cy : triangles[i].cz);
                if (c < mid) { i++; }
                else
                {
                    var tmp = triangles[i];
                    triangles[i] = triangles[j];
                    triangles[j] = tmp;
                    j--;
                }
            }
            return i;
        }

        private static void Encapsulate(in Vector3 p, ref float minX, ref float minY, ref float minZ,
            ref float maxX, ref float maxY, ref float maxZ)
        {
            if (p.x < minX) minX = p.x; else if (p.x > maxX) maxX = p.x;
            if (p.y < minY) minY = p.y; else if (p.y > maxY) maxY = p.y;
            if (p.z < minZ) minZ = p.z; else if (p.z > maxZ) maxZ = p.z;
        }

        private static Vector3 SafeInvDir(in Vector3 d)
        {
            return new Vector3(
                Mathf.Abs(d.x) > 1e-20f ? 1f / d.x : (d.x >= 0f ? 1e20f : -1e20f),
                Mathf.Abs(d.y) > 1e-20f ? 1f / d.y : (d.y >= 0f ? 1e20f : -1e20f),
                Mathf.Abs(d.z) > 1e-20f ? 1f / d.z : (d.z >= 0f ? 1e20f : -1e20f));
        }

        private static bool IntersectBox(in FlatNode n, in Vector3 origin, in Vector3 invDir, float maxDist, out float tEnter)
        {
            float tx1 = (n.minX - origin.x) * invDir.x;
            float tx2 = (n.maxX - origin.x) * invDir.x;
            float tmin = tx1 < tx2 ? tx1 : tx2;
            float tmax = tx1 > tx2 ? tx1 : tx2;

            float ty1 = (n.minY - origin.y) * invDir.y;
            float ty2 = (n.maxY - origin.y) * invDir.y;
            float tymin = ty1 < ty2 ? ty1 : ty2;
            float tymax = ty1 > ty2 ? ty1 : ty2;
            if (tymin > tmin) tmin = tymin;
            if (tymax < tmax) tmax = tymax;

            float tz1 = (n.minZ - origin.z) * invDir.z;
            float tz2 = (n.maxZ - origin.z) * invDir.z;
            float tzmin = tz1 < tz2 ? tz1 : tz2;
            float tzmax = tz1 > tz2 ? tz1 : tz2;
            if (tzmin > tmin) tmin = tzmin;
            if (tzmax < tmax) tmax = tzmax;

            tEnter = tmin > 0f ? tmin : 0f;
            return tmax >= tEnter && tEnter <= maxDist;
        }

        private static bool IntersectBoxUnbounded(in FlatNode n, in Vector3 origin, in Vector3 invDir, out float tEnter)
        {
            float tx1 = (n.minX - origin.x) * invDir.x;
            float tx2 = (n.maxX - origin.x) * invDir.x;
            float tmin = tx1 < tx2 ? tx1 : tx2;
            float tmax = tx1 > tx2 ? tx1 : tx2;

            float ty1 = (n.minY - origin.y) * invDir.y;
            float ty2 = (n.maxY - origin.y) * invDir.y;
            float tymin = ty1 < ty2 ? ty1 : ty2;
            float tymax = ty1 > ty2 ? ty1 : ty2;
            if (tymin > tmin) tmin = tymin;
            if (tymax < tmax) tmax = tymax;

            float tz1 = (n.minZ - origin.z) * invDir.z;
            float tz2 = (n.maxZ - origin.z) * invDir.z;
            float tzmin = tz1 < tz2 ? tz1 : tz2;
            float tzmax = tz1 > tz2 ? tz1 : tz2;
            if (tzmin > tmin) tmin = tzmin;
            if (tzmax < tmax) tmax = tzmax;

            tEnter = tmin > 0f ? tmin : 0f;
            return tmax >= tEnter;
        }

        internal bool Hit(Vector3 origin, Vector3 direction, Vector3 surfaceNormal, float maxDistance) =>
            Hit(origin, direction, surfaceNormal, maxDistance, 0.00005f);

        internal bool Hit(Vector3 origin, Vector3 direction, Vector3 surfaceNormal, float maxDistance, float minDistance)
        {
            if (nodeCount == 0) return false;
            var invDir = SafeInvDir(direction);
            Span<int> stack = stackalloc int[64];
            int sp = 0;
            if (!IntersectBox(nodes[0], origin, invDir, maxDistance, out _)) return false;
            stack[sp++] = 0;

            while (sp > 0)
            {
                ref readonly var node = ref nodes[stack[--sp]];
                if (node.rightOrCount < 0)
                {
                    int start = node.leftOrStart;
                    int end = start - node.rightOrCount;
                    for (int i = start; i < end; i++)
                    {
                        ref readonly var t = ref triangles[i];
                        float alignment = t.normal.x * surfaceNormal.x + t.normal.y * surfaceNormal.y + t.normal.z * surfaceNormal.z;
                        if ((t.facing == 0 ? Mathf.Abs(alignment) : alignment * t.facing) < 0.2f) continue;
                        if (!Intersect(t, origin, direction, out float u, out float v, out float d)) continue;
                        if (d > minDistance && d <= maxDistance &&
                            (t.covers == null || t.covers(t.uvA * (1f - u - v) + t.uvB * u + t.uvC * v)))
                            return true;
                    }
                    continue;
                }

                int left = node.leftOrStart;
                int right = node.rightOrCount;
                if (IntersectBox(nodes[right], origin, invDir, maxDistance, out _) && sp < 64) stack[sp++] = right;
                if (IntersectBox(nodes[left], origin, invDir, maxDistance, out _) && sp < 64) stack[sp++] = left;
            }
            return false;
        }

        internal bool HitDetailed(Vector3 origin, Vector3 direction, Vector3 surfaceNormal,
            float maxDistance, float minDistance, out OcclusionMissKind missKind)
        {
            bool sawBackface = false, sawMaterialHole = false, sawBeyond = false;
            bool hit = false;
            if (nodeCount > 0)
            {
                var invDir = SafeInvDir(direction);
                Span<int> stack = stackalloc int[64];
                int sp = 0;
                if (IntersectBoxUnbounded(nodes[0], origin, invDir, out float rootDist))
                {
                    if (rootDist > maxDistance) sawBeyond = true;
                    else stack[sp++] = 0;
                }

                while (sp > 0)
                {
                    ref readonly var node = ref nodes[stack[--sp]];
                    if (node.rightOrCount < 0)
                    {
                        int start = node.leftOrStart;
                        int end = start - node.rightOrCount;
                        for (int i = start; i < end; i++)
                        {
                            ref readonly var triangle = ref triangles[i];
                            if (!Intersect(triangle, origin, direction, out float u, out float v, out float distance) ||
                                distance <= minDistance)
                                continue;
                            if (distance > maxDistance) { sawBeyond = true; continue; }
                            float alignment = triangle.normal.x * surfaceNormal.x +
                                              triangle.normal.y * surfaceNormal.y +
                                              triangle.normal.z * surfaceNormal.z;
                            if ((triangle.facing == 0 ? Mathf.Abs(alignment) : alignment * triangle.facing) < 0.2f)
                            {
                                sawBackface = true;
                                continue;
                            }
                            if (triangle.covers != null)
                            {
                                var uv = triangle.uvA * (1f - u - v) + triangle.uvB * u + triangle.uvC * v;
                                if (!triangle.covers(uv)) { sawMaterialHole = true; continue; }
                            }
                            hit = true;
                            sp = 0;
                            break;
                        }
                        continue;
                    }

                    int left = node.leftOrStart;
                    int right = node.rightOrCount;
                    if (IntersectBoxUnbounded(nodes[right], origin, invDir, out float rDist))
                    {
                        if (rDist > maxDistance) sawBeyond = true;
                        else if (sp < 64) stack[sp++] = right;
                    }
                    if (IntersectBoxUnbounded(nodes[left], origin, invDir, out float lDist))
                    {
                        if (lDist > maxDistance) sawBeyond = true;
                        else if (sp < 64) stack[sp++] = left;
                    }
                }
            }

            missKind = hit ? OcclusionMissKind.None : sawMaterialHole ? OcclusionMissKind.MaterialHole :
                sawBackface ? OcclusionMissKind.Backface : sawBeyond ? OcclusionMissKind.BeyondDistance : OcclusionMissKind.NoGeometry;
            return hit;
        }

        internal bool HasGeometry => nodeCount > 0;

        internal bool NearOpening(Vector3 point, float maxDistance, out float nearestDistance)
        {
            if (!trackOpenings || triangles.Length == 0)
            {
                nearestDistance = float.PositiveInfinity;
                return false;
            }
            var index = openings;
            if (index == null)
            {
                lock (openingLock)
                {
                    index = openings;
                    if (index == null)
                    {
                        var verts = new Vector3[triangles.Length * 3];
                        var indices = new int[verts.Length];
                        for (int i = 0; i < triangles.Length; i++)
                        {
                            int o = i * 3;
                            verts[o] = triangles[i].a;
                            verts[o + 1] = triangles[i].b;
                            verts[o + 2] = triangles[i].c;
                            indices[o] = o;
                            indices[o + 1] = o + 1;
                            indices[o + 2] = o + 2;
                        }
                        index = new OcclusionOpeningIndex(verts, indices, openingEdgeEpsilon);
                        openings = index;
                    }
                }
            }
            return index.IsNear(point, maxDistance, out nearestDistance);
        }

        // カメラ視点からの遮蔽専用。maxDistance以下の実描画三角形が1枚でもあればtrue。
        internal bool AnyVisibleHit(Vector3 origin, Vector3 direction, float maxDistance)
        {
            if (nodeCount == 0 || !(maxDistance > 0f)) return false;
            if (float.IsPositiveInfinity(maxDistance))
                return NearestVisibleHit(origin, direction, maxDistance, out _);

            var invDir = SafeInvDir(direction);
            if (!IntersectBox(nodes[0], origin, invDir, maxDistance, out _)) return false;

            Span<int> stack = stackalloc int[64];
            int sp = 0;
            stack[sp++] = 0;

            while (sp > 0)
            {
                ref readonly var node = ref nodes[stack[--sp]];
                if (node.rightOrCount < 0)
                {
                    int start = node.leftOrStart;
                    int end = start - node.rightOrCount;
                    for (int i = start; i < end; i++)
                    {
                        ref readonly var triangle = ref triangles[i];
                        if (!Intersect(triangle, origin, direction, out float u, out float v, out float distance)) continue;
                        if (distance > maxDistance) continue;
                        if (!VisibleFromCamera(triangle, direction, u, v)) continue;
                        return true;
                    }
                    continue;
                }

                int left = node.leftOrStart;
                int right = node.rightOrCount;
                bool hitLeft = IntersectBox(nodes[left], origin, invDir, maxDistance, out float dLeft);
                bool hitRight = IntersectBox(nodes[right], origin, invDir, maxDistance, out float dRight);
                if (hitLeft && hitRight)
                {
                    if (dLeft <= dRight)
                    {
                        if (sp < 64) stack[sp++] = right;
                        if (sp < 64) stack[sp++] = left;
                    }
                    else
                    {
                        if (sp < 64) stack[sp++] = left;
                        if (sp < 64) stack[sp++] = right;
                    }
                }
                else if (hitLeft)
                {
                    if (sp < 64) stack[sp++] = left;
                }
                else if (hitRight)
                {
                    if (sp < 64) stack[sp++] = right;
                }
            }
            return false;
        }

        internal bool NearestVisibleHit(Vector3 origin, Vector3 direction, float maxDistance, out float hitDistance)
        {
            hitDistance = float.PositiveInfinity;
            if (nodeCount == 0 || !(maxDistance > 0f)) return false;
            var invDir = SafeInvDir(direction);
            float best = float.PositiveInfinity;
            if (!IntersectBox(nodes[0], origin, invDir, maxDistance, out _)) return false;

            Span<int> stack = stackalloc int[64];
            int sp = 0;
            stack[sp++] = 0;

            while (sp > 0)
            {
                ref readonly var node = ref nodes[stack[--sp]];
                float limit = best < maxDistance ? best : maxDistance;
                if (node.rightOrCount < 0)
                {
                    int start = node.leftOrStart;
                    int end = start - node.rightOrCount;
                    for (int i = start; i < end; i++)
                    {
                        ref readonly var triangle = ref triangles[i];
                        if (!Intersect(triangle, origin, direction, out float u, out float v, out float distance)) continue;
                        if (distance >= best || distance > maxDistance) continue;
                        if (!VisibleFromCamera(triangle, direction, u, v)) continue;
                        best = distance;
                    }
                    continue;
                }

                int left = node.leftOrStart;
                int right = node.rightOrCount;
                bool hitLeft = IntersectBox(nodes[left], origin, invDir, limit, out float dLeft);
                bool hitRight = IntersectBox(nodes[right], origin, invDir, limit, out float dRight);
                if (hitLeft && hitRight)
                {
                    if (dLeft <= dRight)
                    {
                        if (sp < 64) stack[sp++] = right;
                        if (sp < 64) stack[sp++] = left;
                    }
                    else
                    {
                        if (sp < 64) stack[sp++] = left;
                        if (sp < 64) stack[sp++] = right;
                    }
                }
                else if (hitLeft)
                {
                    if (sp < 64) stack[sp++] = left;
                }
                else if (hitRight)
                {
                    if (sp < 64) stack[sp++] = right;
                }
            }

            hitDistance = best;
            return !float.IsPositiveInfinity(hitDistance);
        }

        private static bool VisibleFromCamera(in FlatTriangle triangle, in Vector3 direction, float u, float v)
        {
            float side = triangle.normal.x * direction.x + triangle.normal.y * direction.y + triangle.normal.z * direction.z;
            if (triangle.facing == 1 && side > 0f) return false;
            if (triangle.facing == -1 && side < 0f) return false;
            if (triangle.covers != null &&
                !triangle.covers(triangle.uvA * (1f - u - v) + triangle.uvB * u + triangle.uvC * v)) return false;
            return true;
        }

        internal bool Contact(Vector3 point, Vector3 geometricNormal, float tolerance)
        {
            if (nodeCount == 0 || tolerance <= 0f || geometricNormal.sqrMagnitude < 0.5f) return false;
            var gNorm = geometricNormal.normalized;
            float tolSq = tolerance * tolerance;
            float px = point.x, py = point.y, pz = point.z;

            Span<int> stack = stackalloc int[64];
            int sp = 0;
            if (BoxSqrDistance(nodes[0], px, py, pz) > tolSq) return false;
            stack[sp++] = 0;

            while (sp > 0)
            {
                ref readonly var node = ref nodes[stack[--sp]];
                if (node.rightOrCount < 0)
                {
                    int start = node.leftOrStart;
                    int end = start - node.rightOrCount;
                    for (int i = start; i < end; i++)
                    {
                        ref readonly var triangle = ref triangles[i];
                        float dot = triangle.normal.x * gNorm.x + triangle.normal.y * gNorm.y + triangle.normal.z * gNorm.z;
                        if (Mathf.Abs(dot) < 0.55f) continue;
                        var weights = SurfaceIndex.ClosestWeights(point, triangle.a, triangle.b, triangle.c);
                        var nearest = triangle.a * weights.x + triangle.b * weights.y + triangle.c * weights.z;
                        if ((point - nearest).sqrMagnitude > tolSq) continue;
                        if (triangle.covers != null)
                        {
                            var uv = triangle.uvA * weights.x + triangle.uvB * weights.y + triangle.uvC * weights.z;
                            if (!triangle.covers(uv)) continue;
                        }
                        return true;
                    }
                    continue;
                }

                int left = node.leftOrStart;
                int right = node.rightOrCount;
                if (BoxSqrDistance(nodes[right], px, py, pz) <= tolSq && sp < 64) stack[sp++] = right;
                if (BoxSqrDistance(nodes[left], px, py, pz) <= tolSq && sp < 64) stack[sp++] = left;
            }
            return false;
        }

        private static float BoxSqrDistance(in FlatNode n, float px, float py, float pz)
        {
            float dx = px < n.minX ? n.minX - px : (px > n.maxX ? px - n.maxX : 0f);
            float dy = py < n.minY ? n.minY - py : (py > n.maxY ? py - n.maxY : 0f);
            float dz = pz < n.minZ ? n.minZ - pz : (pz > n.maxZ ? pz - n.maxZ : 0f);
            return dx * dx + dy * dy + dz * dz;
        }

        private static bool Intersect(in FlatTriangle triangle, in Vector3 origin, in Vector3 dir,
            out float u, out float v, out float distance)
        {
            // p = cross(dir, e2)
            float px = dir.y * triangle.e2.z - dir.z * triangle.e2.y;
            float py = dir.z * triangle.e2.x - dir.x * triangle.e2.z;
            float pz = dir.x * triangle.e2.y - dir.y * triangle.e2.x;

            float det = triangle.e1.x * px + triangle.e1.y * py + triangle.e1.z * pz;
            if (det > -1e-12f && det < 1e-12f) { u = v = distance = 0f; return false; }
            float invDet = 1f / det;

            float ox = origin.x - triangle.a.x;
            float oy = origin.y - triangle.a.y;
            float oz = origin.z - triangle.a.z;
            u = (ox * px + oy * py + oz * pz) * invDet;
            if (u < 0f || u > 1f) { v = distance = 0f; return false; }

            // q = cross(offset, e1)
            float qx = oy * triangle.e1.z - oz * triangle.e1.y;
            float qy = oz * triangle.e1.x - ox * triangle.e1.z;
            float qz = ox * triangle.e1.y - oy * triangle.e1.x;
            v = (dir.x * qx + dir.y * qy + dir.z * qz) * invDet;
            if (v < 0f || u + v > 1f) { distance = 0f; return false; }

            distance = (triangle.e2.x * qx + triangle.e2.y * qy + triangle.e2.z * qz) * invDet;
            return distance > 0f;
        }
    }
}
