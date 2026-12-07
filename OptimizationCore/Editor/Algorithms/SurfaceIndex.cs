using System;
using UnityEngine;
namespace SHIKI.AvatarOptimization
{
    // サブメッシュ単位の最近傍三角形検索。UV境界をまたいだ対応付けを避ける。
    internal sealed class SurfaceIndex
    {
        internal struct Hit { internal int a, b, c; internal Vector3 weights, point; }
        private struct Triangle { internal int a, b, c; internal Bounds bounds; internal Vector3 center; }
        private sealed class Node { internal Bounds bounds; internal int start, count; internal Node left, right; }
        private readonly Vector3[] vertices;
        private readonly Triangle[] triangles;
        private readonly Node root;
        internal SurfaceIndex(Vector3[] vertices, int[] indices)
        {
            this.vertices = vertices; triangles = new Triangle[indices.Length / 3];
            for (int i = 0; i < triangles.Length; i++)
            {
                int a = indices[i * 3], b = indices[i * 3 + 1], c = indices[i * 3 + 2];
                var box = new Bounds(vertices[a], Vector3.zero); box.Encapsulate(vertices[b]); box.Encapsulate(vertices[c]);
                triangles[i] = new Triangle { a = a, b = b, c = c, bounds = box, center = box.center };
            }
            if (triangles.Length > 0) root = Build(0, triangles.Length);
        }
        private Node Build(int start, int count)
        {
            var box = triangles[start].bounds;
            for (int i = start + 1; i < start + count; i++) box.Encapsulate(triangles[i].bounds);
            var node = new Node { bounds = box, start = start, count = count };
            if (count <= 8) return node;
            int axis = box.size.x > box.size.y ? 0 : 1; if (box.size.z > box.size[axis]) axis = 2;
            Array.Sort(triangles, start, count, System.Collections.Generic.Comparer<Triangle>.Create((a, b) => a.center[axis].CompareTo(b.center[axis])));
            int half = count / 2; node.left = Build(start, half); node.right = Build(start + half, count - half);
            return node;
        }
        internal bool Nearest(Vector3 point, out Hit hit, Func<Hit, float> tieScore = null)
        {
            hit = default; if (root == null) return false;
            float distance = float.PositiveInfinity, score = float.PositiveInfinity; Search(root, point, ref distance, ref score, ref hit, tieScore); return true;
        }
        private void Search(Node n, Vector3 p, ref float best, ref float bestScore, ref Hit hit, Func<Hit, float> tieScore)
        {
            if (n.bounds.SqrDistance(p) > best + 1e-12f) return;
            if (n.left != null)
            {
                var a = n.left; var b = n.right;
                if (a.bounds.SqrDistance(p) > b.bounds.SqrDistance(p)) { var swap = a; a = b; b = swap; }
                Search(a, p, ref best, ref bestScore, ref hit, tieScore); Search(b, p, ref best, ref bestScore, ref hit, tieScore); return;
            }
            for (int i = n.start; i < n.start + n.count; i++)
            {
                var t = triangles[i]; var w = ClosestWeights(p, vertices[t.a], vertices[t.b], vertices[t.c]);
                var q = vertices[t.a] * w.x + vertices[t.b] * w.y + vertices[t.c] * w.z;
                float d = (p - q).sqrMagnitude;
                if (d <= best + 1e-12f)
                {
                    var next = new Hit { a = t.a, b = t.b, c = t.c, weights = w, point = q };
                    float score = tieScore == null ? 0 : tieScore(next);
                    if (d < best - 1e-12f || score < bestScore)
                    { best = d; bestScore = score; hit = next; }
                }
            }
        }
        internal static Vector3 ClosestWeights(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        {
            var u = b - a; var v = c - a; var q = p - a;
            float uu = Vector3.Dot(u, u), uv = Vector3.Dot(u, v), vv = Vector3.Dot(v, v);
            float qu = Vector3.Dot(q, u), qv = Vector3.Dot(q, v), determinant = uu * vv - uv * uv;
            if (determinant > 1e-20f)
            {
                float y = (vv * qu - uv * qv) / determinant, z = (uu * qv - uv * qu) / determinant;
                if (y >= 0 && z >= 0 && y + z <= 1) return new Vector3(1 - y - z, y, z);
            }
            float ab = Fraction(p, a, b), bc = Fraction(p, b, c), ca = Fraction(p, c, a);
            float dab = (p - Vector3.Lerp(a, b, ab)).sqrMagnitude;
            float dbc = (p - Vector3.Lerp(b, c, bc)).sqrMagnitude;
            float dca = (p - Vector3.Lerp(c, a, ca)).sqrMagnitude;
            if (dab <= dbc && dab <= dca) return new Vector3(1 - ab, ab, 0);
            return dbc <= dca ? new Vector3(0, 1 - bc, bc) : new Vector3(ca, 0, 1 - ca);
        }
        private static float Fraction(Vector3 p, Vector3 a, Vector3 b) => (b - a).sqrMagnitude < 1e-20f ? 0 : Mathf.Clamp01(Vector3.Dot(p - a, b - a) / (b - a).sqrMagnitude);
    }
}
