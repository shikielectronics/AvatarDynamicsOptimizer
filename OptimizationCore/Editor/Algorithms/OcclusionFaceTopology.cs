using System;
using System.Collections.Generic;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    internal sealed class OcclusionFaceTopology
    {
        internal struct BoundaryEdge
        {
            internal readonly Vector3 A;
            internal readonly Vector3 B;

            internal BoundaryEdge(Vector3 a, Vector3 b)
            {
                A = a;
                B = b;
            }
        }

        private struct PointKey : IEquatable<PointKey>, IComparable<PointKey>
        {
            internal readonly int X, Y, Z;
            internal PointKey(Vector3 value, float epsilon)
            {
                X = Mathf.RoundToInt(value.x / epsilon);
                Y = Mathf.RoundToInt(value.y / epsilon);
                Z = Mathf.RoundToInt(value.z / epsilon);
            }
            public bool Equals(PointKey other) => X == other.X && Y == other.Y && Z == other.Z;
            public int CompareTo(PointKey other)
            {
                int x = X.CompareTo(other.X);
                if (x != 0) return x;
                int y = Y.CompareTo(other.Y);
                return y != 0 ? y : Z.CompareTo(other.Z);
            }
            public override bool Equals(object obj) => obj is PointKey other && Equals(other);
            public override int GetHashCode() => unchecked((X * 397 ^ Y) * 397 ^ Z);
        }

        private struct EdgeKey : IEquatable<EdgeKey>
        {
            internal readonly PointKey A, B;
            internal EdgeKey(PointKey a, PointKey b)
            {
                if (a.CompareTo(b) <= 0) { A = a; B = b; }
                else { A = b; B = a; }
            }
            public bool Equals(EdgeKey other) => A.Equals(other.A) && B.Equals(other.B);
            public override bool Equals(object obj) => obj is EdgeKey other && Equals(other);
            public override int GetHashCode() => unchecked(A.GetHashCode() * 397 ^ B.GetHashCode());
        }

        private sealed class EdgeUse
        {
            internal Vector3 a, b;
            internal readonly List<int> faces = new List<int>(2);
        }

        private readonly Vector3[] vertices;
        private readonly int[] indices;
        private readonly Dictionary<EdgeKey, EdgeUse> edges;
        private readonly List<EdgeUse>[] incidentEdges;
        private readonly int[][] neighbors;

        internal int FaceCount => indices.Length / 3;

        internal OcclusionFaceTopology(Vector3[] vertices, int[] indices, float epsilon = 0.00001f)
        {
            this.vertices = vertices ?? throw new ArgumentNullException(nameof(vertices));
            this.indices = indices ?? throw new ArgumentNullException(nameof(indices));
            if (indices.Length % 3 != 0) throw new ArgumentException("Triangle index count must be divisible by three.", nameof(indices));
            float edgeEpsilon = Mathf.Max(0.000001f, epsilon);
            edges = BuildEdges(vertices, indices, edgeEpsilon);
            incidentEdges = new List<EdgeUse>[FaceCount];
            for (int face = 0; face < incidentEdges.Length; face++) incidentEdges[face] = new List<EdgeUse>(3);
            var adjacent = new HashSet<int>[FaceCount];
            for (int face = 0; face < adjacent.Length; face++) adjacent[face] = new HashSet<int>();
            foreach (var edge in edges.Values)
            {
                for (int i = 0; i < edge.faces.Count; i++)
                {
                    incidentEdges[edge.faces[i]].Add(edge);
                    for (int j = i + 1; j < edge.faces.Count; j++)
                    {
                        adjacent[edge.faces[i]].Add(edge.faces[j]);
                        adjacent[edge.faces[j]].Add(edge.faces[i]);
                    }
                }
            }
            neighbors = new int[FaceCount][];
            for (int face = 0; face < neighbors.Length; face++)
            {
                neighbors[face] = new int[adjacent[face].Count];
                adjacent[face].CopyTo(neighbors[face]);
            }
        }

        internal int[] Neighbors(int face) => face < 0 || face >= neighbors.Length ? Array.Empty<int>() : neighbors[face];

        internal List<HashSet<int>> Components(HashSet<int> faces)
        {
            var result = new List<HashSet<int>>();
            if (faces == null || faces.Count == 0) return result;
            var visited = new HashSet<int>();
            var pending = new Queue<int>();
            foreach (int start in faces)
            {
                if (!visited.Add(start)) continue;
                var component = new HashSet<int> { start };
                pending.Enqueue(start);
                while (pending.Count > 0)
                {
                    int current = pending.Dequeue();
                    foreach (int next in neighbors[current])
                        if (faces.Contains(next) && visited.Add(next))
                        {
                            component.Add(next);
                            pending.Enqueue(next);
                        }
                }
                result.Add(component);
            }
            return result;
        }

        internal bool FullyEnclosedBy(HashSet<int> component, HashSet<int> candidateFaces)
        {
            if (component == null || component.Count == 0 || candidateFaces == null) return false;
            foreach (int face in component)
            {
                foreach (var edge in incidentEdges[face])
                {
                    if (edge.faces.Count != 2) return false;
                    int other = edge.faces[0] == face ? edge.faces[1] : edge.faces[0];
                    if (!component.Contains(other) && !candidateFaces.Contains(other)) return false;
                }
            }
            return true;
        }

        internal bool AdjacentToAny(HashSet<int> component, HashSet<int> faces)
        {
            if (component == null || faces == null || faces.Count == 0) return false;
            foreach (int face in component)
                foreach (int neighbor in neighbors[face])
                    if (!component.Contains(neighbor) && faces.Contains(neighbor)) return true;
            return false;
        }

        internal float AreaSquareMillimeters(HashSet<int> faces, float metersPerUnit)
        {
            if (faces == null || faces.Count == 0) return 0;
            double area = 0;
            foreach (int face in faces)
            {
                int offset = face * 3;
                var a = vertices[indices[offset]];
                var b = vertices[indices[offset + 1]];
                var c = vertices[indices[offset + 2]];
                area += Vector3.Cross(b - a, c - a).magnitude * 0.5;
            }
            double millimetersPerUnit = 1000.0 * Mathf.Max(0.000001f, metersPerUnit);
            return (float)(area * millimetersPerUnit * millimetersPerUnit);
        }

        internal HashSet<int> ProtectOpeningRings(HashSet<int> removalCandidates,
            HashSet<int> openingSeeds, int rings, float surfaceDistance)
        {
            var protectedFaces = new HashSet<int>();
            if (removalCandidates == null || removalCandidates.Count == 0 || openingSeeds == null || openingSeeds.Count == 0)
                return protectedFaces;

            int ringLimit = Mathf.Max(2, rings);
            var bestDepth = new int[FaceCount];
            var bestDistance = new float[FaceCount];
            for (int i = 0; i < bestDepth.Length; i++) { bestDepth[i] = int.MaxValue; bestDistance[i] = float.PositiveInfinity; }
            var pending = new Queue<int>();
            foreach (int seed in openingSeeds)
            {
                if (seed < 0 || seed >= FaceCount) continue;
                bestDepth[seed] = 0;
                bestDistance[seed] = 0;
                pending.Enqueue(seed);
            }

            while (pending.Count > 0)
            {
                int current = pending.Dequeue();
                int depth = bestDepth[current];
                float distance = bestDistance[current];
                foreach (int next in neighbors[current])
                {
                    int nextDepth = depth + 1;
                    float nextDistance = distance + Vector3.Distance(Center(current), Center(next));
                    if (nextDepth > ringLimit && nextDistance > surfaceDistance) continue;
                    if (!removalCandidates.Contains(next)) continue;
                    if (nextDepth >= bestDepth[next] && nextDistance >= bestDistance[next]) continue;
                    bestDepth[next] = nextDepth;
                    bestDistance[next] = nextDistance;
                    protectedFaces.Add(next);
                    pending.Enqueue(next);
                }
            }
            return protectedFaces;
        }

        internal static List<BoundaryEdge> BoundaryEdges(Vector3[] vertices, int[] indices, float epsilon = 0.00001f)
        {
            var result = new List<BoundaryEdge>();
            foreach (var edge in BuildEdges(vertices, indices, Mathf.Max(0.000001f, epsilon)).Values)
                if (edge.faces.Count == 1) result.Add(new BoundaryEdge(edge.a, edge.b));
            return result;
        }

        private Vector3 Center(int face)
        {
            int offset = face * 3;
            return (vertices[indices[offset]] + vertices[indices[offset + 1]] + vertices[indices[offset + 2]]) / 3f;
        }

        private static Dictionary<EdgeKey, EdgeUse> BuildEdges(Vector3[] vertices, int[] indices, float epsilon)
        {
            var result = new Dictionary<EdgeKey, EdgeUse>();
            int faceCount = indices.Length / 3;
            for (int face = 0; face < faceCount; face++)
            {
                int offset = face * 3;
                AddEdge(vertices[indices[offset]], vertices[indices[offset + 1]], face, epsilon, result);
                AddEdge(vertices[indices[offset + 1]], vertices[indices[offset + 2]], face, epsilon, result);
                AddEdge(vertices[indices[offset + 2]], vertices[indices[offset]], face, epsilon, result);
            }
            return result;
        }

        private static void AddEdge(Vector3 a, Vector3 b, int face, float epsilon, Dictionary<EdgeKey, EdgeUse> edges)
        {
            var key = new EdgeKey(new PointKey(a, epsilon), new PointKey(b, epsilon));
            if (!edges.TryGetValue(key, out var use))
                edges[key] = use = new EdgeUse { a = a, b = b };
            use.faces.Add(face);
        }
    }
}
