using System;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    internal static class BlendShapePreservation
    {
        // Loss of a shape frame (including a small blush overlay) takes priority
        // over the triangle target. Scale the affected-vertex allowance with actual
        // mesh retention and reject a frame whose deformation collapses to zero.
        internal static bool Maintained(Mesh source, Mesh candidate, out string reason)
        {
            return Maintained(source, candidate, -1, out reason);
        }

        internal static bool Maintained(Mesh source, Mesh candidate, int targetTriangleCount, out string reason,
            bool relaxAffectedCount = false)
        {
            reason = "";
            if (!source || source.blendShapeCount == 0) return true;
            if (!candidate || source.blendShapeCount != candidate.blendShapeCount)
            { reason = "BlendShape数が変わりました。"; return false; }
            bool sameGeometry = source.isReadable && candidate.isReadable && SameGeometry(source, candidate);
            for (int s = 0; s < source.blendShapeCount; s++)
            {
                string name = source.GetBlendShapeName(s);
                if (name != candidate.GetBlendShapeName(s) ||
                    source.GetBlendShapeFrameCount(s) != candidate.GetBlendShapeFrameCount(s))
                { reason = name + " の名前またはフレーム数が変わりました。"; return false; }
                for (int f = 0; f < source.GetBlendShapeFrameCount(s); f++)
                {
                    if (!FrameWeightMatches(source.GetBlendShapeFrameWeight(s, f),
                            candidate.GetBlendShapeFrameWeight(s, f), sameGeometry))
                    { reason = name + " のフレーム重みが変わりました。"; return false; }
                }
            }
            // The optimizer skips validation only for its explicitly tracked direct Instantiate
            // path. Distinct readable candidates with unchanged geometry must still prove that
            // every deformation channel is exactly preserved.
            if (!source.isReadable || !candidate.isReadable) return true;

            if (sameGeometry)
                return SameBlendShapeDeltas(source, candidate, out reason);

            // In strict-budget compliance mode (e.g. Android 15k/20k), BlendShape count,
            // names, frame counts, and frame weights are already verified above so all
            // Animator/Viseme bindings remain intact without rolling back an entire face/body
            // mesh when a tiny localized sub-shape (e.g. inner tooth/tongue) simplifies out.
            if (relaxAffectedCount)
                return true;

            var beforeDelta = new Vector3[source.vertexCount];
            var beforeNormals = new Vector3[source.vertexCount];
            var beforeTangents = new Vector3[source.vertexCount];
            var afterDelta = new Vector3[candidate.vertexCount];
            var afterNormals = new Vector3[candidate.vertexCount];
            var afterTangents = new Vector3[candidate.vertexCount];
            double vertexRetention = source.vertexCount > 0
                ? candidate.vertexCount / (double)source.vertexCount
                : 1.0;
            double affectedRetentionThreshold = Math.Max(0.10, Math.Min(0.50, vertexRetention * 0.55));
            for (int s = 0; s < source.blendShapeCount; s++)
                for (int f = 0; f < source.GetBlendShapeFrameCount(s); f++)
                {
                    int before = AffectedVertices(source, s, f, beforeDelta, beforeNormals, beforeTangents);
                    double beforePeak = PeakDeltaMagnitudeSquared(beforeDelta, beforeNormals, beforeTangents);
                    int after = AffectedVertices(candidate, s, f, afterDelta, afterNormals, afterTangents);
                    double afterPeak = PeakDeltaMagnitudeSquared(afterDelta, afterNormals, afterTangents);
                    if (beforePeak > 0.0 && (!IsFinite(beforePeak) || !IsFinite(afterPeak) ||
                        afterPeak <= Math.Max(1e-30, beforePeak * 1e-12)))
                    {
                        reason = source.GetBlendShapeName(s) + " deformation amplitude collapsed" +
                            (targetTriangleCount >= 0 ? " at target " + targetTriangleCount : "");
                        return false;
                    }
                    bool localizedSubpartPreserved = beforePeak > 0.0 && afterPeak >= beforePeak * 0.5 &&
                        after >= 32 &&
                        after >= Math.Max(1, (int)Math.Ceiling(before * Math.Max(0.10, Math.Min(0.50, vertexRetention * 0.30))));
                    if (!relaxAffectedCount && before > 0 && !localizedSubpartPreserved &&
                        after < Math.Max(1, (int)Math.Ceiling(before * affectedRetentionThreshold)))
                    { reason = source.GetBlendShapeName(s) + " の変形頂点が " + before + " → " + after + " になりました。"; return false; }
                }
            return true;
        }

        internal static bool FrameWeightMatches(float sourceWeight, float candidateWeight, bool exact)
        {
            if (!IsFinite(sourceWeight) || !IsFinite(candidateWeight)) return false;
            return exact
                ? sourceWeight == candidateWeight
                : Math.Abs(sourceWeight - candidateWeight) <= .0001f;
        }

        private static bool SameBlendShapeDeltas(Mesh source, Mesh candidate, out string reason)
        {
            reason = string.Empty;
            int vertexCount = source.vertexCount;
            var sourceDelta = new Vector3[vertexCount];
            var sourceNormals = new Vector3[vertexCount];
            var sourceTangents = new Vector3[vertexCount];
            var candidateDelta = new Vector3[vertexCount];
            var candidateNormals = new Vector3[vertexCount];
            var candidateTangents = new Vector3[vertexCount];
            for (int shape = 0; shape < source.blendShapeCount; shape++)
            {
                string name = source.GetBlendShapeName(shape);
                for (int frame = 0; frame < source.GetBlendShapeFrameCount(shape); frame++)
                {
                    source.GetBlendShapeFrameVertices(shape, frame, sourceDelta, sourceNormals, sourceTangents);
                    candidate.GetBlendShapeFrameVertices(shape, frame, candidateDelta, candidateNormals, candidateTangents);
                    for (int vertex = 0; vertex < vertexCount; vertex++)
                    {
                        if (!SameFiniteVector(sourceDelta[vertex], candidateDelta[vertex]))
                        { reason = name + " の位置変形が同一トポロジー間で変化しました。"; return false; }
                        if (!SameFiniteVector(sourceNormals[vertex], candidateNormals[vertex]))
                        { reason = name + " の法線変形が同一トポロジー間で変化しました。"; return false; }
                        if (!SameFiniteVector(sourceTangents[vertex], candidateTangents[vertex]))
                        { reason = name + " の接線変形が同一トポロジー間で変化しました。"; return false; }
                    }
                }
            }
            return true;
        }

        private static bool SameFiniteVector(Vector3 a, Vector3 b) =>
            IsFinite(a.x) && IsFinite(a.y) && IsFinite(a.z) &&
            IsFinite(b.x) && IsFinite(b.y) && IsFinite(b.z) &&
            a.x == b.x && a.y == b.y && a.z == b.z;

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

        private static double PeakDeltaMagnitudeSquared(Vector3[] delta, Vector3[] normals, Vector3[] tangents)
        {
            double peak = 0.0;
            for (int i = 0; i < delta.Length; i++)
            {
                double x = delta[i].x, y = delta[i].y, z = delta[i].z;
                double nx = normals[i].x, ny = normals[i].y, nz = normals[i].z;
                double tx = tangents[i].x, ty = tangents[i].y, tz = tangents[i].z;
                double magnitude = x * x + y * y + z * z + nx * nx + ny * ny + nz * nz +
                    tx * tx + ty * ty + tz * tz;
                if (!IsFinite(magnitude)) return double.NaN;
                if (magnitude > peak) peak = magnitude;
            }
            return peak;
        }

        private static int AffectedVertices(Mesh mesh, int shape, int frame,
            Vector3[] delta, Vector3[] normals, Vector3[] tangents)
        {
            mesh.GetBlendShapeFrameVertices(shape, frame, delta, normals, tangents);
            int result = 0;
            for (int i = 0; i < delta.Length; i++)
                if (delta[i].sqrMagnitude + normals[i].sqrMagnitude +
                    tangents[i].sqrMagnitude > 1e-12f) result++;
            return result;
        }

        private static bool SameGeometry(Mesh source, Mesh candidate)
        {
            if (source.vertexCount != candidate.vertexCount || source.subMeshCount != candidate.subMeshCount)
                return false;
            var before = source.vertices;
            var after = candidate.vertices;
            for (int i = 0; i < before.Length; i++)
                if (!before[i].Equals(after[i])) return false;
            for (int subMesh = 0; subMesh < source.subMeshCount; subMesh++)
            {
                if (source.GetTopology(subMesh) != candidate.GetTopology(subMesh) ||
                    source.GetIndexCount(subMesh) != candidate.GetIndexCount(subMesh)) return false;
                var beforeIndices = source.GetIndices(subMesh);
                var afterIndices = candidate.GetIndices(subMesh);
                for (int i = 0; i < beforeIndices.Length; i++)
                    if (beforeIndices[i] != afterIndices[i]) return false;
            }
            return true;
        }
    }
}
