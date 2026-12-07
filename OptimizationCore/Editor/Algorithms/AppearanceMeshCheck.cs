using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
namespace SHIKI.AvatarOptimization
{
    internal sealed class AppearanceMeshCheck
    {
        internal struct Result
        {
            internal bool accepted;
            internal float position, motion, uv, normal;
            internal string reason;
            public override string ToString() => $"表面{position * 1000:F2}mm / 変形{motion * 1000:F2}mm / UV{uv:F5} / 法線{normal:F1}度 ({reason})";
        }
        private sealed class Data
        {
            internal Vector3[] local, normal;
            internal Vector2[] uv;
            internal Color[] colors;
            internal readonly List<Vector4[]> uvChannels = new List<Vector4[]>();
            internal Vector3[][] poses;
            internal readonly List<Vector3[]> morphs = new List<Vector3[]>();
            internal int[][] triangles;
        }
        private readonly Renderer renderer;
        private readonly Mesh source;
        private readonly AppearanceReductionConfig settings;
        private readonly Matrix4x4 toModel;
        private readonly List<Matrix4x4[]> bonePoses = new List<Matrix4x4[]>();
        private readonly Data original;
        internal AppearanceMeshCheck(GameObject avatar, Renderer renderer, Mesh source, AppearanceReductionConfig settings)
        {
            this.renderer = renderer; this.source = source; this.settings = settings;
            toModel = avatar.transform.worldToLocalMatrix * renderer.localToWorldMatrix;
            if (renderer is SkinnedMeshRenderer skin && source.boneWeights.Length > 0)
            {
                var bones = skin.bones;
                if (bones == null || bones.Length != source.bindposes.Length || ReductionBoneWeightUtility.InvalidWeightedBoneReason(source, skin) != null) throw new InvalidOperationException("スキンの参照が不正です。");
                // 非破壊の変形ストレス試験。実歩行や物理シミュレーションと同一ではない。
                var moving = new HashSet<Transform>(bones.Where(b => b != avatar.transform));
                foreach (var axis in new[] { Vector3.zero, Vector3.right, -Vector3.right, Vector3.up, -Vector3.up, Vector3.forward, -Vector3.forward })
                {
                    var matrices = new Dictionary<Transform, Matrix4x4>();
                    Matrix4x4 World(Transform t)
                    {
                        if (t == avatar.transform) return Matrix4x4.identity;
                        if (!t || !t.IsChildOf(avatar.transform)) throw new InvalidOperationException("アバター外のスキン参照です。");
                        if (matrices.TryGetValue(t, out var cached)) return cached;
                        var rotation = t.localRotation;
                        if (axis != Vector3.zero && moving.Contains(t)) rotation *= Quaternion.AngleAxis(20, axis);
                        var m = World(t.parent) * Matrix4x4.TRS(t.localPosition, rotation, t.localScale); matrices[t] = m; return m;
                    }
                    bonePoses.Add(bones.Select((b, i) => b
                        ? World(b) * source.bindposes[i]
                        : Matrix4x4.identity).ToArray());
                }
            }
            original = Read(source);
        }
        private Data Read(Mesh mesh)
        {
            var data = new Data { local = mesh.vertices, normal = mesh.normals, uv = mesh.uv,
                triangles = Enumerable.Range(0, mesh.subMeshCount).Select(i => mesh.GetTriangles(i)).ToArray(), colors = mesh.colors };
            for (int channel = 0; channel < 8; channel++)
            {
                var values = new List<Vector4>(); mesh.GetUVs(channel, values); data.uvChannels.Add(values.ToArray());
            }
            if (data.local.Any(v => !Finite(v.x) || !Finite(v.y) || !Finite(v.z))) throw new InvalidOperationException("非有限の頂点座標です。");
            if (data.uvChannels.Any(v => v.Length != 0 && v.Length != data.local.Length) ||
                (data.normal.Length != 0 && data.normal.Length != data.local.Length) || (data.colors.Length != 0 && data.colors.Length != data.local.Length))
                throw new InvalidOperationException("頂点属性の数が一致しません。");
            var weights = mesh.boneWeights;
            if (weights.Length > 0 && weights.Length != data.local.Length) throw new InvalidOperationException("ウェイト数が一致しません。");
            Vector3[] Deform(Vector3[] vertices, Matrix4x4[] matrices)
            {
                var result = new Vector3[vertices.Length];
                for (int i = 0; i < result.Length; i++)
                {
                    if (matrices == null) { result[i] = toModel.MultiplyPoint3x4(vertices[i]); continue; }
                    var w = weights[i];
                    Vector3 Part(int b, float amount) => amount <= 0 ? Vector3.zero : matrices[b].MultiplyPoint3x4(vertices[i]) * amount;
                    result[i] = Part(w.boneIndex0, w.weight0) + Part(w.boneIndex1, w.weight1) + Part(w.boneIndex2, w.weight2) + Part(w.boneIndex3, w.weight3);
                }
                return result;
            }
            data.poses = bonePoses.Count == 0 ? new[] { Deform(data.local, null) } : bonePoses.Select(m => Deform(data.local, m)).ToArray();
            var delta = new Vector3[data.local.Length];
            for (int s = 0; s < mesh.blendShapeCount; s++) for (int f = 0; f < mesh.GetBlendShapeFrameCount(s); f++)
            {
                Array.Clear(delta, 0, delta.Length);
                mesh.GetBlendShapeFrameVertices(s, f, delta, null, null);
                for (int i = 0; i < delta.Length; i++) delta[i] += data.local[i];
                data.morphs.Add(Deform(delta, bonePoses.Count == 0 ? null : bonePoses[0]));
            }
            return data;
        }
        internal Result Evaluate(Mesh candidate)
        {
            var result = new Result { accepted = false, reason = "属性構造が不一致" };
            if (candidate.vertexCount < 3 || candidate.subMeshCount != source.subMeshCount || candidate.blendShapeCount != source.blendShapeCount) return result;
            if (bonePoses.Count > 0 && candidate.boneWeights.Length != candidate.vertexCount) return result;
            if (!candidate.bindposes.SequenceEqual(source.bindposes)) return result;
            for (int s = 0; s < source.blendShapeCount; s++)
            {
                if (source.GetBlendShapeName(s) != candidate.GetBlendShapeName(s) || source.GetBlendShapeFrameCount(s) != candidate.GetBlendShapeFrameCount(s)) return result;
                for (int f = 0; f < source.GetBlendShapeFrameCount(s); f++)
                    if (source.GetBlendShapeFrameWeight(s, f) != candidate.GetBlendShapeFrameWeight(s, f)) return result;
            }
            var reduced = Read(candidate);
            if ((original.uv.Length == 0) != (reduced.uv.Length == 0) || (original.normal.Length == 0) != (reduced.normal.Length == 0)) return result;
            if ((original.colors.Length == 0) != (reduced.colors.Length == 0)) return result;
            for (int channel = 0; channel < 8; channel++)
                if ((original.uvChannels[channel].Length == 0) != (reduced.uvChannels[channel].Length == 0)) return result;
            result.reason = "許容差以内";
            // 26方向の投影範囲を全頂点で照合。輪郭画像そのものの一致を保証する検査ではない。
            for (int p = 0; p < original.poses.Length; p++)
                for (int x = -1; x <= 1; x++) for (int y = -1; y <= 1; y++) for (int z = -1; z <= 1; z++)
                {
                    if (x == 0 && y == 0 && z == 0) continue;
                    var direction = new Vector3(x, y, z).normalized;
                    float Difference(Vector3[] a, Vector3[] b)
                    {
                        float minA = float.PositiveInfinity, maxA = float.NegativeInfinity;
                        float minB = float.PositiveInfinity, maxB = float.NegativeInfinity;
                        for (int i = 0; i < a.Length; i++)
                        {
                            float dotA = Vector3.Dot(a[i], direction);
                            if (dotA < minA) minA = dotA;
                            if (dotA > maxA) maxA = dotA;
                        }
                        for (int i = 0; i < b.Length; i++)
                        {
                            float dotB = Vector3.Dot(b[i], direction);
                            if (dotB < minB) minB = dotB;
                            if (dotB > maxB) maxB = dotB;
                        }
                        return Mathf.Max(Mathf.Abs(minA - minB), Mathf.Abs(maxA - maxB));
                    }
                    float error = Difference(original.poses[p], reduced.poses[p]);
                    if (p == 0) result.position = Mathf.Max(result.position, error); else result.motion = Mathf.Max(result.motion, error);
                    if (!Finite(error) || result.position > settings.maxSurfaceError || result.motion > settings.maxDeformationError)
                    { result.reason = "投影範囲の差が超過"; return result; }
                }
            if (!Compare(original, reduced, ref result) || !Compare(reduced, original, ref result)) return result;
            result.accepted = true; return result;
        }
        private bool Compare(Data from, Data to, ref Result result)
        {
            int total = from.triangles.Sum(t => t.Length / 3);
            for (int s = 0; s < from.triangles.Length; s++)
            {
                var indices = from.triangles[s]; int count = indices.Length / 3;
                if (count == 0) continue;
                var tree = new SurfaceIndex(to.poses[0], to.triangles[s]);
                int sampleTriangles = Math.Min(count, Math.Max(1, settings.samplesPerMesh * count / Math.Max(1, total) / 4));
                for (int n = 0; n < sampleTriangles; n++)
                {
                    int triangle = sampleTriangles <= 1 ? 0 : (int)((long)n * (count - 1) / (sampleTriangles - 1));
                    int a = indices[triangle * 3], b = indices[triangle * 3 + 1], c = indices[triangle * 3 + 2];
                    foreach (var w in new[] { Vector3.right, Vector3.up, Vector3.forward, Vector3.one / 3 })
                    {
                        Vector3 Sample(Vector3[] v) => v[a] * w.x + v[b] * w.y + v[c] * w.z;
                        var point = Sample(from.poses[0]);
                        float TieScore(SurfaceIndex.Hit h)
                        {
                            float score = 0;
                            for (int channel = 0; channel < 8; channel++)
                            {
                                var left = from.uvChannels[channel]; var right = to.uvChannels[channel];
                                if (left.Length == 0) continue;
                                score += (left[a] * w.x + left[b] * w.y + left[c] * w.z -
                                    (right[h.a] * h.weights.x + right[h.b] * h.weights.y + right[h.c] * h.weights.z)).sqrMagnitude;
                            }
                            if (from.normal.Length > 0) score += (Sample(from.normal) -
                                (to.normal[h.a] * h.weights.x + to.normal[h.b] * h.weights.y + to.normal[h.c] * h.weights.z)).sqrMagnitude;
                            for (int p = 1; p < from.poses.Length; p++) score += (Sample(from.poses[p]) -
                                (to.poses[p][h.a] * h.weights.x + to.poses[p][h.b] * h.weights.y + to.poses[p][h.c] * h.weights.z)).sqrMagnitude;
                            return score;
                        }
                        if (!tree.Nearest(point, out var hit, TieScore)) { result.reason = "サブメッシュの面が消失"; return false; }
                        Vector3 Match(Vector3[] v) => v[hit.a] * hit.weights.x + v[hit.b] * hit.weights.y + v[hit.c] * hit.weights.z;
                        result.position = Mathf.Max(result.position, Vector3.Distance(point, hit.point));
                        for (int p = 1; p < from.poses.Length; p++) result.motion = Mathf.Max(result.motion, Vector3.Distance(Sample(from.poses[p]), Match(to.poses[p])));
                        for (int p = 0; p < from.morphs.Count; p++) result.motion = Mathf.Max(result.motion, Vector3.Distance(Sample(from.morphs[p]), Match(to.morphs[p])));
                        for (int channel = 0; channel < 8; channel++)
                        {
                            var left = from.uvChannels[channel]; var right = to.uvChannels[channel];
                            if (left.Length == 0) continue;
                            var uv = left[a] * w.x + left[b] * w.y + left[c] * w.z;
                            var match = right[hit.a] * hit.weights.x + right[hit.b] * hit.weights.y + right[hit.c] * hit.weights.z;
                            result.uv = Mathf.Max(result.uv, Vector4.Distance(uv, match));
                        }
                        if (from.colors.Length > 0)
                        {
                            var color = from.colors[a] * w.x + from.colors[b] * w.y + from.colors[c] * w.z;
                            var other = to.colors[hit.a] * hit.weights.x + to.colors[hit.b] * hit.weights.y + to.colors[hit.c] * hit.weights.z;
                            for (int ch = 0; ch < 4; ch++) if (!Finite(color[ch] - other[ch]) || Mathf.Abs(color[ch] - other[ch]) > 0.01f)
                            { result.reason = "頂点色の差が超過"; return false; }
                        }
                        if (from.normal.Length > 0) result.normal = Mathf.Max(result.normal, Vector3.Angle(Sample(from.normal), Match(to.normal)));
                        if (!Finite(result.position) || !Finite(result.motion) || !Finite(result.uv) || !Finite(result.normal) ||
                            result.position > settings.maxSurfaceError || result.motion > settings.maxDeformationError ||
                            result.uv > settings.maxUvError || result.normal > settings.maxNormalAngle)
                        { result.reason = "許容差を超過"; return false; }
                    }
                }
            }
            return true;
        }
        private static bool Finite(float f) => !float.IsNaN(f) && !float.IsInfinity(f);
    }
}
