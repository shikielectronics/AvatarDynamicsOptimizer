using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Pipeline
{
    public sealed class MeshCrackReport
    {
        public string MeshName = "";
        public string PoseName = "Rest";
        public string Cause = "";
        public int SourceRestOpenEdges;
        public int CandidateRestOpenEdges;
        public int NewRestOpenEdges;
        public int NewDeformedOpenEdges;
        public int NewBlendShapeOpenEdges;
        public int DegenerateTriangles;
        public int InvalidIndices;
        public bool Passed => InvalidIndices == 0 && NewRestOpenEdges == 0 &&
                              NewDeformedOpenEdges == 0 && NewBlendShapeOpenEdges == 0;
    }

    public static class OptimizationQualityGate
    {
        public readonly struct CrackInspectionRequest
        {
            public readonly Mesh Source;
            public readonly Mesh Candidate;
            public readonly SkinnedMeshRenderer Skin;

            public CrackInspectionRequest(Mesh source, Mesh candidate, SkinnedMeshRenderer skin)
            {
                Source = source;
                Candidate = candidate;
                Skin = skin;
            }
        }

        public static bool ValidateMesh(Mesh mesh, out string reason)
        {
            if (!mesh)
            {
                reason = "Mesh is null.";
                return false;
            }
            if (mesh.vertexCount == 0)
            {
                reason = "Mesh has 0 vertices.";
                return false;
            }
            var verts = mesh.vertices;
            for (int i = 0; i < verts.Length; i++)
            {
                var v = verts[i];
                if (float.IsNaN(v.x) || float.IsNaN(v.y) || float.IsNaN(v.z) ||
                    float.IsInfinity(v.x) || float.IsInfinity(v.y) || float.IsInfinity(v.z))
                {
                    reason = $"Mesh {mesh.name} contains non-finite vertex at index {i}.";
                    return false;
                }
            }
            reason = null;
            return true;
        }

        public static bool ValidateBoneWeights(Mesh mesh, int boneCount, out string reason)
        {
            if (!mesh)
            {
                reason = "Mesh is null.";
                return false;
            }
            if (mesh.vertexCount == 0)
            {
                reason = "Mesh has 0 vertices.";
                return false;
            }
            if (boneCount <= 0)
            {
                reason = "Bone count must be positive.";
                return false;
            }

            var weights = mesh.boneWeights;
            if (weights == null || weights.Length != mesh.vertexCount)
            {
                reason = $"Mesh {mesh.name} has {weights?.Length ?? 0} bone weights for {mesh.vertexCount} vertices.";
                return false;
            }

            for (int i = 0; i < weights.Length; i++)
            {
                var w = weights[i];
                if (!IsFinite(w.weight0) || !IsFinite(w.weight1) || !IsFinite(w.weight2) || !IsFinite(w.weight3))
                {
                    reason = $"Mesh {mesh.name} contains a non-finite bone weight at vertex {i}.";
                    return false;
                }
                if (w.weight0 < -1e-4f || w.weight1 < -1e-4f || w.weight2 < -1e-4f || w.weight3 < -1e-4f)
                {
                    reason = $"Mesh {mesh.name} contains a negative bone weight at vertex {i}.";
                    return false;
                }
                if (w.weight0 > 0f && (uint)w.boneIndex0 >= (uint)boneCount)
                {
                    reason = $"Mesh {mesh.name} references bone index {w.boneIndex0} at vertex {i} (boneCount={boneCount}).";
                    return false;
                }
                if (w.weight1 > 0f && (uint)w.boneIndex1 >= (uint)boneCount)
                {
                    reason = $"Mesh {mesh.name} references bone index {w.boneIndex1} at vertex {i} (boneCount={boneCount}).";
                    return false;
                }
                if (w.weight2 > 0f && (uint)w.boneIndex2 >= (uint)boneCount)
                {
                    reason = $"Mesh {mesh.name} references bone index {w.boneIndex2} at vertex {i} (boneCount={boneCount}).";
                    return false;
                }
                if (w.weight3 > 0f && (uint)w.boneIndex3 >= (uint)boneCount)
                {
                    reason = $"Mesh {mesh.name} references bone index {w.boneIndex3} at vertex {i} (boneCount={boneCount}).";
                    return false;
                }
            }

            reason = null;
            return true;
        }

        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private sealed class ExtractedCrackData
        {
            public string MeshName;
            public bool Valid;
            public Vector3[] SrcVerts;
            public Vector3[] DstVerts;
            public int[] SrcTris;
            public int[] DstTris;
            public int InvalidIndices;
            public float Tol;
            public float MatchRadius;

            // Skinned poses (pre-extracted bone matrices on main thread)
            public bool HasSkin;
            public BoneWeight[] SrcWeights;
            public BoneWeight[] DstWeights;
            public string[] PoseNames;
            public Matrix4x4[][] SrcPoseMats;
            public Matrix4x4[][] DstPoseMats;

            // Active BlendShape deltas (pre-extracted on main thread)
            public List<(string name, Vector3[] srcDelta, Vector3[] dstDelta)> BlendShapes;
        }

        /// <summary>
        /// Inspects a decimated mesh against its source for newly opened geometric cracks (in
        /// position-welded space so UV/normal/material splits are distinguished from real holes),
        /// checking rest pose, representative skinned poses, and active BlendShape frames.
        /// </summary>
        public static MeshCrackReport InspectCracks(Mesh source, Mesh candidate,
            SkinnedMeshRenderer skin = null, float positionTolerance = 1e-4f,
            int maxBlendShapesToCheck = 8)
        {
            return InspectCracks(source, candidate, skin, positionTolerance, maxBlendShapesToCheck, false);
        }

        public static MeshCrackReport InspectCracks(Mesh source, Mesh candidate,
            SkinnedMeshRenderer skin, float positionTolerance,
            int maxBlendShapesToCheck, bool stopOnFirstFailure)
        {
            var data = ExtractOnMainThread(source, candidate, skin, positionTolerance, maxBlendShapesToCheck);
            return EvaluateExtracted(data, stopOnFirstFailure, parallelInner: true);
        }

        /// <summary>
        /// Batch version of InspectCracks: extracts all Unity mesh data once on the main thread,
        /// then runs all geometric crack inspections in parallel across CPU cores.
        /// </summary>
        public static MeshCrackReport[] InspectCracksBatch(IReadOnlyList<CrackInspectionRequest> requests,
            float positionTolerance = 1e-4f, int maxBlendShapesToCheck = 4, bool stopOnFirstFailure = true)
        {
            if (requests == null || requests.Count == 0) return Array.Empty<MeshCrackReport>();
            int count = requests.Count;
            var extracted = new ExtractedCrackData[count];
            for (int i = 0; i < count; i++)
            {
                var r = requests[i];
                extracted[i] = ExtractOnMainThread(r.Source, r.Candidate, r.Skin,
                    positionTolerance, maxBlendShapesToCheck);
            }

            var reports = new MeshCrackReport[count];
            if (count == 1)
            {
                reports[0] = EvaluateExtracted(extracted[0], stopOnFirstFailure, parallelInner: true);
            }
            else
            {
                Parallel.For(0, count, i =>
                {
                    reports[i] = EvaluateExtracted(extracted[i], stopOnFirstFailure, parallelInner: false);
                });
            }
            return reports;
        }

        private static ExtractedCrackData ExtractOnMainThread(Mesh source, Mesh candidate,
            SkinnedMeshRenderer skin, float positionTolerance, int maxBlendShapesToCheck)
        {
            var data = new ExtractedCrackData
            {
                MeshName = source ? source.name : (candidate ? candidate.name : "<null>")
            };
            if (!source || !candidate || !source.isReadable || !candidate.isReadable)
                return data;

            data.SrcVerts = source.vertices;
            data.DstVerts = candidate.vertices;
            data.SrcTris = CollectTriangles(source, out _);
            data.DstTris = CollectTriangles(candidate, out int invalidIdx);
            data.InvalidIndices = invalidIdx;
            data.Valid = true;
            if (invalidIdx > 0) return data;

            data.Tol = Mathf.Max(positionTolerance, 1e-5f);
            data.MatchRadius = Mathf.Max(data.Tol * 20f, 0.005f);

            // Extract skinning arrays & pose matrices once on main thread
            if (skin != null)
            {
                var bones = skin.bones;
                if (bones != null && bones.Length > 0)
                {
                    var srcBind = source.bindposes;
                    var dstBind = candidate.bindposes;
                    if (srcBind != null && srcBind.Length == bones.Length &&
                        dstBind != null && dstBind.Length == bones.Length)
                    {
                        var srcWeights = source.boneWeights;
                        var dstWeights = candidate.boneWeights;
                        if (srcWeights != null && srcWeights.Length == data.SrcVerts.Length &&
                            dstWeights != null && dstWeights.Length == data.DstVerts.Length)
                        {
                            data.HasSkin = true;
                            data.SrcWeights = srcWeights;
                            data.DstWeights = dstWeights;
                            var worldToLocal = skin.transform.worldToLocalMatrix;
                            var boneWorld = new Matrix4x4[bones.Length];
                            var boneValid = new bool[bones.Length];
                            for (int b = 0; b < bones.Length; b++)
                            {
                                if (bones[b])
                                {
                                    boneWorld[b] = bones[b].localToWorldMatrix;
                                    boneValid[b] = true;
                                }
                            }
                            var rots = new[]
                            {
                                ("PoseBendPos35", Matrix4x4.Rotate(Quaternion.Euler(35f, 0f, 15f))),
                                ("PoseBendNeg35", Matrix4x4.Rotate(Quaternion.Euler(-35f, 0f, -15f)))
                            };
                            data.PoseNames = new string[rots.Length];
                            data.SrcPoseMats = new Matrix4x4[rots.Length][];
                            data.DstPoseMats = new Matrix4x4[rots.Length][];
                            for (int p = 0; p < rots.Length; p++)
                            {
                                data.PoseNames[p] = rots[p].Item1;
                                var rotMat = rots[p].Item2;
                                var sMats = new Matrix4x4[bones.Length];
                                var dMats = new Matrix4x4[bones.Length];
                                for (int b = 0; b < bones.Length; b++)
                                {
                                    if (boneValid[b])
                                    {
                                        Matrix4x4 baseMat = worldToLocal * (boneWorld[b] * rotMat);
                                        sMats[b] = baseMat * srcBind[b];
                                        dMats[b] = baseMat * dstBind[b];
                                    }
                                    else
                                    {
                                        sMats[b] = Matrix4x4.identity;
                                        dMats[b] = Matrix4x4.identity;
                                    }
                                }
                                data.SrcPoseMats[p] = sMats;
                                data.DstPoseMats[p] = dMats;
                            }
                        }
                    }
                }
            }

            // Extract up to maxBlendShapesToCheck active BlendShape deltas on main thread
            int shapeCount = Math.Min(source.blendShapeCount, candidate.blendShapeCount);
            if (shapeCount > 0 && maxBlendShapesToCheck > 0)
            {
                data.BlendShapes = new List<(string, Vector3[], Vector3[])>(maxBlendShapesToCheck);
                var tmpSrc = new Vector3[data.SrcVerts.Length];
                for (int s = 0; s < shapeCount && data.BlendShapes.Count < maxBlendShapesToCheck; s++)
                {
                    int srcFrames = source.GetBlendShapeFrameCount(s);
                    int dstFrames = candidate.GetBlendShapeFrameCount(s);
                    if (srcFrames <= 0 || dstFrames <= 0) continue;
                    Array.Clear(tmpSrc, 0, tmpSrc.Length);
                    source.GetBlendShapeFrameVertices(s, srcFrames - 1, tmpSrc, null, null);
                    bool anyDelta = false;
                    for (int i = 0; i < tmpSrc.Length; i++)
                        if (tmpSrc[i].sqrMagnitude > 1e-10f) { anyDelta = true; break; }
                    if (!anyDelta) continue;

                    var srcDeltaCopy = new Vector3[data.SrcVerts.Length];
                    Array.Copy(tmpSrc, srcDeltaCopy, tmpSrc.Length);
                    var dstDelta = new Vector3[data.DstVerts.Length];
                    candidate.GetBlendShapeFrameVertices(s, dstFrames - 1, dstDelta, null, null);
                    data.BlendShapes.Add((source.GetBlendShapeName(s), srcDeltaCopy, dstDelta));
                }
            }

            return data;
        }

        private static MeshCrackReport EvaluateExtracted(ExtractedCrackData data, bool stopOnFirstFailure, bool parallelInner)
        {
            var report = new MeshCrackReport { MeshName = data.MeshName };
            if (!data.Valid) return report;

            report.InvalidIndices = data.InvalidIndices;
            if (data.InvalidIndices > 0)
            {
                report.Cause = $"Invalid triangle index count: {data.InvalidIndices}.";
                return report;
            }

            report.DegenerateTriangles = CountDegenerateTriangles(data.DstVerts, data.DstTris);

            var srcOpenRest = ExtractPositionWeldedOpenEdges(data.SrcVerts, data.SrcTris, data.Tol);
            var dstOpenRest = ExtractPositionWeldedOpenEdges(data.DstVerts, data.DstTris, data.Tol);
            report.SourceRestOpenEdges = srcOpenRest.Count;
            report.CandidateRestOpenEdges = dstOpenRest.Count;
            report.NewRestOpenEdges = CountNewOpenEdges(srcOpenRest, dstOpenRest, data.MatchRadius);
            if (report.NewRestOpenEdges > 0)
            {
                report.PoseName = "Rest";
                report.Cause = $"{report.NewRestOpenEdges} new geometric open boundary edge(s) in Rest pose (source={srcOpenRest.Count}, candidate={dstOpenRest.Count}).";
                if (stopOnFirstFailure) return report;
            }

            // Representative skinned pose check
            if (data.HasSkin && data.PoseNames != null)
            {
                int poseCount = data.PoseNames.Length;
                var poseNewCounts = new int[poseCount];
                if (parallelInner && poseCount > 1 && !stopOnFirstFailure)
                {
                    Parallel.For(0, poseCount, p =>
                    {
                        var srcDef = ApplyBoneMatrices(data.SrcVerts, data.SrcWeights, data.SrcPoseMats[p]);
                        var dstDef = ApplyBoneMatrices(data.DstVerts, data.DstWeights, data.DstPoseMats[p]);
                        var srcOpen = ExtractPositionWeldedOpenEdges(srcDef, data.SrcTris, data.Tol * 2f);
                        var dstOpen = ExtractPositionWeldedOpenEdges(dstDef, data.DstTris, data.Tol * 2f);
                        poseNewCounts[p] = CountNewOpenEdges(srcOpen, dstOpen, data.MatchRadius);
                    });
                }
                else
                {
                    for (int p = 0; p < poseCount; p++)
                    {
                        var srcDef = ApplyBoneMatrices(data.SrcVerts, data.SrcWeights, data.SrcPoseMats[p]);
                        var dstDef = ApplyBoneMatrices(data.DstVerts, data.DstWeights, data.DstPoseMats[p]);
                        var srcOpen = ExtractPositionWeldedOpenEdges(srcDef, data.SrcTris, data.Tol * 2f);
                        var dstOpen = ExtractPositionWeldedOpenEdges(dstDef, data.DstTris, data.Tol * 2f);
                        int c = CountNewOpenEdges(srcOpen, dstOpen, data.MatchRadius);
                        poseNewCounts[p] = c;
                        if (stopOnFirstFailure && c > 0) break;
                    }
                }

                for (int p = 0; p < poseCount; p++)
                {
                    int newDef = poseNewCounts[p];
                    if (newDef > report.NewDeformedOpenEdges)
                    {
                        report.NewDeformedOpenEdges = newDef;
                        if (string.IsNullOrEmpty(report.Cause))
                        {
                            report.PoseName = data.PoseNames[p];
                            report.Cause = $"{newDef} new geometric open boundary edge(s) under {data.PoseNames[p]}.";
                        }
                    }
                }
                if (stopOnFirstFailure && report.NewDeformedOpenEdges > 0) return report;
            }

            // BlendShape deformation check
            if (data.BlendShapes != null && data.BlendShapes.Count > 0)
            {
                int bsCount = data.BlendShapes.Count;
                var bsNewCounts = new int[bsCount];
                if (parallelInner && bsCount > 1 && !stopOnFirstFailure)
                {
                    Parallel.For(0, bsCount, s =>
                    {
                        var (_, srcDelta, dstDelta) = data.BlendShapes[s];
                        var srcMorphed = AddVectors(data.SrcVerts, srcDelta);
                        var dstMorphed = AddVectors(data.DstVerts, dstDelta);
                        var srcOpen = ExtractPositionWeldedOpenEdges(srcMorphed, data.SrcTris, data.Tol * 2f);
                        var dstOpen = ExtractPositionWeldedOpenEdges(dstMorphed, data.DstTris, data.Tol * 2f);
                        bsNewCounts[s] = CountNewOpenEdges(srcOpen, dstOpen, data.MatchRadius);
                    });
                }
                else
                {
                    var srcMorphed = new Vector3[data.SrcVerts.Length];
                    var dstMorphed = new Vector3[data.DstVerts.Length];
                    for (int s = 0; s < bsCount; s++)
                    {
                        var (_, srcDelta, dstDelta) = data.BlendShapes[s];
                        for (int i = 0; i < srcMorphed.Length; i++) srcMorphed[i] = data.SrcVerts[i] + srcDelta[i];
                        for (int i = 0; i < dstMorphed.Length; i++) dstMorphed[i] = data.DstVerts[i] + dstDelta[i];
                        var srcOpen = ExtractPositionWeldedOpenEdges(srcMorphed, data.SrcTris, data.Tol * 2f);
                        var dstOpen = ExtractPositionWeldedOpenEdges(dstMorphed, data.DstTris, data.Tol * 2f);
                        int c = CountNewOpenEdges(srcOpen, dstOpen, data.MatchRadius);
                        bsNewCounts[s] = c;
                        if (stopOnFirstFailure && c > 0) break;
                    }
                }

                for (int s = 0; s < bsCount; s++)
                {
                    int newBs = bsNewCounts[s];
                    if (newBs > report.NewBlendShapeOpenEdges)
                    {
                        report.NewBlendShapeOpenEdges = newBs;
                        if (string.IsNullOrEmpty(report.Cause))
                        {
                            string shapeName = data.BlendShapes[s].name;
                            report.PoseName = "BlendShape:" + shapeName;
                            report.Cause = $"{newBs} new geometric open boundary edge(s) under BlendShape '{shapeName}'.";
                        }
                    }
                }
            }

            return report;
        }

        private static Vector3[] AddVectors(Vector3[] a, Vector3[] b)
        {
            var res = new Vector3[a.Length];
            for (int i = 0; i < a.Length; i++) res[i] = a[i] + b[i];
            return res;
        }

        private readonly struct QuantizedPos : IEquatable<QuantizedPos>
        {
            public readonly int X, Y, Z;

            public QuantizedPos(int x, int y, int z)
            {
                X = x; Y = y; Z = z;
            }

            public QuantizedPos(Vector3 p, float invTol)
            {
                X = Mathf.RoundToInt(p.x * invTol);
                Y = Mathf.RoundToInt(p.y * invTol);
                Z = Mathf.RoundToInt(p.z * invTol);
            }

            public bool Equals(QuantizedPos o) => X == o.X && Y == o.Y && Z == o.Z;
            public override bool Equals(object o) => o is QuantizedPos q && Equals(q);
            public override int GetHashCode() => unchecked((X * 73856093) ^ (Y * 19349663) ^ (Z * 83492791));
        }

        private static int[] CollectTriangles(Mesh mesh, out int invalidIndices)
        {
            invalidIndices = 0;
            int vc = mesh.vertexCount;
            int totalIdx = 0;
            int subCount = mesh.subMeshCount;
            for (int s = 0; s < subCount; s++)
                if (mesh.GetTopology(s) == MeshTopology.Triangles)
                    totalIdx += (int)mesh.GetIndexCount(s);

            var result = new List<int>(totalIdx);
            for (int s = 0; s < subCount; s++)
            {
                if (mesh.GetTopology(s) != MeshTopology.Triangles) continue;
                var idx = mesh.GetTriangles(s);
                for (int i = 0; i + 2 < idx.Length; i += 3)
                {
                    int a = idx[i], b = idx[i + 1], c = idx[i + 2];
                    if ((uint)a >= (uint)vc || (uint)b >= (uint)vc || (uint)c >= (uint)vc)
                    {
                        invalidIndices++;
                        continue;
                    }
                    result.Add(a);
                    result.Add(b);
                    result.Add(c);
                }
            }
            return result.ToArray();
        }

        private static int CountDegenerateTriangles(Vector3[] verts, int[] tris)
        {
            int count = 0;
            for (int i = 0; i + 2 < tris.Length; i += 3)
            {
                int a = tris[i], b = tris[i + 1], c = tris[i + 2];
                if (a == b || b == c || c == a) { count++; continue; }
                if (Vector3.Cross(verts[b] - verts[a], verts[c] - verts[a]).sqrMagnitude <= 1e-16f)
                    count++;
            }
            return count;
        }

        private readonly struct OpenEdgeSegment
        {
            public readonly Vector3 A;
            public readonly Vector3 B;
            public readonly Vector3 Mid;

            public OpenEdgeSegment(Vector3 a, Vector3 b)
            {
                A = a;
                B = b;
                Mid = (a + b) * 0.5f;
            }
        }

        private static List<OpenEdgeSegment> ExtractPositionWeldedOpenEdges(Vector3[] verts, int[] tris, float tol)
        {
            float invTol = 1f / Mathf.Max(tol, 1e-6f);
            int vLen = verts.Length;
            var posToId = new Dictionary<QuantizedPos, int>(vLen);
            var vertToPos = new int[vLen];
            var repPos = new List<Vector3>(vLen);
            for (int i = 0; i < vLen; i++)
            {
                var q = new QuantizedPos(verts[i], invTol);
                if (!posToId.TryGetValue(q, out int id))
                {
                    id = repPos.Count;
                    posToId[q] = id;
                    repPos.Add(verts[i]);
                }
                vertToPos[i] = id;
            }

            // Use packed ulong key (min << 32 | max) for fast hashing without custom struct overhead.
            var edgeCounts = new Dictionary<ulong, int>(tris.Length);
            for (int i = 0; i + 2 < tris.Length; i += 3)
            {
                int a = vertToPos[tris[i]], b = vertToPos[tris[i + 1]], c = vertToPos[tris[i + 2]];
                if (a == b || b == c || c == a) continue;
                IncrementEdge(edgeCounts, a, b);
                IncrementEdge(edgeCounts, b, c);
                IncrementEdge(edgeCounts, c, a);
            }

            var openSegments = new List<OpenEdgeSegment>();
            foreach (var kv in edgeCounts)
            {
                if (kv.Value == 1)
                {
                    int a = (int)(kv.Key >> 32);
                    int b = (int)(kv.Key & 0xFFFFFFFFUL);
                    openSegments.Add(new OpenEdgeSegment(repPos[a], repPos[b]));
                }
            }
            return openSegments;
        }

        private static void IncrementEdge(Dictionary<ulong, int> map, int a, int b)
        {
            ulong key = a < b ? ((ulong)(uint)a << 32) | (uint)b : ((ulong)(uint)b << 32) | (uint)a;
            map[key] = map.TryGetValue(key, out int c) ? c + 1 : 1;
        }

        private static int CountNewOpenEdges(List<OpenEdgeSegment> sourceOpen, List<OpenEdgeSegment> candidateOpen,
            float baseMatchRadius)
        {
            if (candidateOpen.Count == 0) return 0;
            if (sourceOpen.Count == 0) return candidateOpen.Count;

            float cellSize = Mathf.Max(baseMatchRadius * 8f, 0.04f);
            float invCell = 1f / cellSize;
            var grid = new Dictionary<QuantizedPos, List<int>>(sourceOpen.Count * 2);
            float maxSrcHalfEdgeSq = 0f;

            void IndexPoint(Vector3 p, int segIdx)
            {
                var key = new QuantizedPos(p, invCell);
                if (!grid.TryGetValue(key, out var list))
                {
                    list = new List<int>(4);
                    grid[key] = list;
                }
                list.Add(segIdx);
            }

            for (int i = 0; i < sourceOpen.Count; i++)
            {
                var seg = sourceOpen[i];
                IndexPoint(seg.A, i);
                IndexPoint(seg.B, i);
                IndexPoint(seg.Mid, i);
                float halfSq = (seg.B - seg.A).sqrMagnitude * 0.25f;
                if (halfSq > maxSrcHalfEdgeSq) maxSrcHalfEdgeSq = halfSq;
            }
            float maxSrcQuarterLen = Mathf.Sqrt(maxSrcHalfEdgeSq) * 0.5f;

            bool NearSourceBoundary(Vector3 p, float radius)
            {
                float radSq = radius * radius;
                float searchDist = radius + maxSrcQuarterLen;
                int span = Mathf.Clamp(Mathf.CeilToInt(searchDist * invCell), 1, 3);
                var baseCell = new QuantizedPos(p, invCell);
                int bx = baseCell.X, by = baseCell.Y, bz = baseCell.Z;
                for (int dx = -span; dx <= span; dx++)
                for (int dy = -span; dy <= span; dy++)
                for (int dz = -span; dz <= span; dz++)
                {
                    var key = new QuantizedPos(bx + dx, by + dy, bz + dz);
                    if (!grid.TryGetValue(key, out var list)) continue;
                    for (int k = 0; k < list.Count; k++)
                    {
                        var seg = sourceOpen[list[k]];
                        if (PointToSegmentDistanceSq(p, seg.A, seg.B) <= radSq)
                            return true;
                    }
                }
                // Only fall back to linear scan when searchDist exceeded the grid span.
                if (searchDist > span * cellSize && sourceOpen.Count <= 4096)
                {
                    for (int i = 0; i < sourceOpen.Count; i++)
                        if (PointToSegmentDistanceSq(p, sourceOpen[i].A, sourceOpen[i].B) <= radSq)
                            return true;
                }
                return false;
            }

            int newlyOpened = 0;
            for (int i = 0; i < candidateOpen.Count; i++)
            {
                var seg = candidateOpen[i];
                float edgeLen = Vector3.Distance(seg.A, seg.B);
                float endRadius = Mathf.Max(baseMatchRadius * 3f, edgeLen * 0.55f);
                float midRadius = Mathf.Max(baseMatchRadius * 4f, edgeLen * 0.65f);
                if (!NearSourceBoundary(seg.A, endRadius) ||
                    !NearSourceBoundary(seg.B, endRadius) ||
                    !NearSourceBoundary(seg.Mid, midRadius))
                {
                    newlyOpened++;
                }
            }
            return newlyOpened;
        }

        private static float PointToSegmentDistanceSq(in Vector3 p, in Vector3 a, in Vector3 b)
        {
            float abx = b.x - a.x, aby = b.y - a.y, abz = b.z - a.z;
            float lenSq = abx * abx + aby * aby + abz * abz;
            if (lenSq <= 1e-16f)
            {
                float dx0 = p.x - a.x, dy0 = p.y - a.y, dz0 = p.z - a.z;
                return dx0 * dx0 + dy0 * dy0 + dz0 * dz0;
            }
            float t = ((p.x - a.x) * abx + (p.y - a.y) * aby + (p.z - a.z) * abz) / lenSq;
            if (t < 0f) t = 0f; else if (t > 1f) t = 1f;
            float dx = p.x - (a.x + abx * t);
            float dy = p.y - (a.y + aby * t);
            float dz = p.z - (a.z + abz * t);
            return dx * dx + dy * dy + dz * dz;
        }

        private static Vector3[] ApplyBoneMatrices(Vector3[] verts, BoneWeight[] weights, Matrix4x4[] mats)
        {
            int boneCount = mats.Length;
            var deformed = new Vector3[verts.Length];
            for (int v = 0; v < verts.Length; v++)
            {
                var p = verts[v];
                var w = weights[v];
                Vector3 acc = Vector3.zero;
                if (w.weight0 > 0f && (uint)w.boneIndex0 < (uint)boneCount)
                    acc += mats[w.boneIndex0].MultiplyPoint3x4(p) * w.weight0;
                if (w.weight1 > 0f && (uint)w.boneIndex1 < (uint)boneCount)
                    acc += mats[w.boneIndex1].MultiplyPoint3x4(p) * w.weight1;
                if (w.weight2 > 0f && (uint)w.boneIndex2 < (uint)boneCount)
                    acc += mats[w.boneIndex2].MultiplyPoint3x4(p) * w.weight2;
                if (w.weight3 > 0f && (uint)w.boneIndex3 < (uint)boneCount)
                    acc += mats[w.boneIndex3].MultiplyPoint3x4(p) * w.weight3;
                deformed[v] = acc;
            }
            return deformed;
        }
    }
}
