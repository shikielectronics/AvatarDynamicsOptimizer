using System.Collections.Generic;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    // 削除集合を適用した後の最終形状だけを遮蔽物として、多視点で実際に見える面を拾う検査。
    // Optimizerの検証パスと検証ハーネスが同一の関数・同一のしきい値を使うための唯一の実装。
    // 標準は法線から45°以内(削除判定と同じ円錐)、拡大検査だけ60°まで見る。
    // 1本でも何も遮られずに遠くへ抜けたらその面は可視とする。
    internal sealed class OcclusionVisibilityProbe
    {
        internal const int SampleCount = 4;
        internal const int DenseSampleCount = 7;
        // 標準は削除判定と同じ45°円錐。衣装から離れた面の拡大検査だけ60°まで見る。
        internal const float MaximumViewAngleDegrees = 45f;
        internal const float DenseViewAngleDegrees = 60f;
        private static readonly float[] SampleWeights =
        {
            1f / 3f, 1f / 3f, 1f / 3f,
            0.50f, 0.25f, 0.25f,
            0.25f, 0.50f, 0.25f,
            0.25f, 0.25f, 0.50f,
            // 辺の中点寄り。衣装が離れて怪しい面の拡大検査で使う。
            0.45f, 0.45f, 0.10f,
            0.10f, 0.45f, 0.45f,
            0.45f, 0.10f, 0.45f
        };
        // 標準: 法線・25°・45°に 1・6・8本の計15方向。
        // 拡大: 0/15/30/45/60°に 1・8・12・12・12本の計45方向。
        private static readonly float[][] RingCosines =
        {
            Cosines(0f, 25f, MaximumViewAngleDegrees),
            Cosines(0f, 15f, 30f, 45f, DenseViewAngleDegrees)
        };
        private static readonly int[][] RingCounts =
        {
            new[] { 1, 6, 8 },
            new[] { 1, 8, 12, 12, 12 }
        };

        private static float[] Cosines(params float[] degrees)
        {
            var values = new float[degrees.Length];
            for (int index = 0; index < degrees.Length; index++)
                values[index] = Mathf.Cos(degrees[index] * Mathf.Deg2Rad);
            return values;
        }

        private sealed class Ring
        {
            internal readonly float normalPart, tangentPart;
            internal readonly float[] cosines, sines;
            internal Ring(float normalPart, int count)
            {
                this.normalPart = normalPart;
                tangentPart = Mathf.Sqrt(Mathf.Max(0f, 1f - normalPart * normalPart));
                cosines = new float[count];
                sines = new float[count];
                for (int index = 0; index < count; index++)
                {
                    float angle = count <= 1 ? 0f : index * (2f * Mathf.PI / count);
                    cosines[index] = Mathf.Cos(angle);
                    sines[index] = Mathf.Sin(angle);
                }
            }
        }

        private static readonly Ring[][] Rings =
        {
            CreateRings(RingCosines[0], RingCounts[0]),
            CreateRings(RingCosines[1], RingCounts[1])
        };

        private static Ring[] CreateRings(float[] cosines, int[] counts)
        {
            var rings = new Ring[counts.Length];
            for (int index = 0; index < counts.Length; index++)
                rings[index] = new Ring(cosines[index], counts[index]);
            return rings;
        }

        private readonly OcclusionRayTree tree;
        private readonly float rayLength;
        private readonly float depthTolerance;
        internal int FacesTested;
        internal int RaysTested;

        internal OcclusionVisibilityProbe(List<OcclusionRayTree.Triangle> occluders, float avatarScale, Bounds bounds)
            : this(occluders != null && occluders.Count > 0
                    ? new OcclusionRayTree(occluders, Mathf.Max(0.000001f, avatarScale * 0.00001f), false)
                    : null, avatarScale, bounds)
        {
        }

        // 既製のBVHを再利用する(衣装木は被覆判定と同じもので足りるため、組み直ししない)。
        internal OcclusionVisibilityProbe(OcclusionRayTree occluders, float avatarScale, Bounds bounds)
        {
            if (occluders == null || !occluders.HasGeometry) return;
            tree = occluders;
            float diagonal = bounds.size.magnitude;
            if (!(diagonal > 0.0001f)) diagonal = 1.7f * Mathf.Max(0.05f, avatarScale);
            rayLength = diagonal * 2f + 0.05f;
            // 素体に接した衣装は遮蔽物として数える。同一平面の自己命中だけを避ける幅にする。
            depthTolerance = Mathf.Max(0.000001f, 0.00005f * Mathf.Max(0.05f, avatarScale));
        }

        // 遮蔽物が1つも無いなど、観測そのものが不能な状態。この場合は面を削除しない側で扱う。
        internal bool Available => tree != null;

        // 標準は4サンプル×15方向、拡大は7サンプル×45方向。拡大は「衣装が離れた疑い」のある面にだけ使う。
        internal bool Exposed(Vector3[] vertices, int[] triangles, Vector3[] normals, int face, bool dense,
            out int sampleIndex, out int rayIndex)
        {
            sampleIndex = -1;
            rayIndex = -1;
            if (tree == null) return false;
            int start = face * 3;
            if (vertices == null || normals == null || triangles == null ||
                start < 0 || start + 2 >= triangles.Length) return false;
            FacesTested++;
            bool exposed = ExposedIndices(vertices, triangles[start], triangles[start + 1], triangles[start + 2],
                normals, dense, out sampleIndex, out rayIndex, out int rays);
            RaysTested += rays;
            return exposed;
        }

        // スレッドセーフ版: 頂点インデックスを直接受け取り、配列コピーも共有カウンタ競合も起こさない。
        internal bool ExposedIndices(Vector3[] vertices, int ia, int ib, int ic, Vector3[] normals, bool dense,
            out int sampleIndex, out int rayIndex, out int raysTested)
        {
            sampleIndex = -1;
            rayIndex = -1;
            raysTested = 0;
            if (tree == null || vertices == null || normals == null) return false;
            var a = vertices[ia];
            var b = vertices[ib];
            var c = vertices[ic];
            var na = normals[ia];
            var nb = normals[ib];
            var nc = normals[ic];
            var geometric = Vector3.Cross(b - a, c - a);
            if (geometric.sqrMagnitude < 1e-20f) return false;
            geometric = geometric.normalized;
            int samples = dense ? DenseSampleCount : SampleCount;
            var rings = dense ? Rings[1] : Rings[0];
            for (int sample = 0; sample < samples; sample++)
            {
                int weight = sample * 3;
                float wa = SampleWeights[weight], wb = SampleWeights[weight + 1], wc = SampleWeights[weight + 2];
                var point = a * wa + b * wb + c * wc;
                var normal = na * wa + nb * wb + nc * wc;
                if (normal.sqrMagnitude < 0.5f || Vector3.Dot(normal, geometric) < 0f) normal = geometric;
                else normal = normal.normalized;

                var tangent = Vector3.Cross(normal, Mathf.Abs(normal.y) > 0.9f ? Vector3.right : Vector3.up).normalized;
                var bitangent = Vector3.Cross(normal, tangent).normalized;
                if (tangent.sqrMagnitude < 0.5f || bitangent.sqrMagnitude < 0.5f) continue;

                int ray = 0;
                for (int ringIndex = 0; ringIndex < rings.Length; ringIndex++)
                {
                    var ring = rings[ringIndex];
                    int count = ring.cosines.Length;
                    for (int index = 0; index < count; index++, ray++)
                    {
                        var view = (normal * ring.normalPart +
                            ring.tangentPart * (tangent * ring.cosines[index] + bitangent * ring.sines[index])).normalized;
                        raysTested++;
                        // 視点から面へ向かう光線より手前に、実描画される三角形が無ければ見える。
                        if (tree.AnyVisibleHit(point + view * rayLength, -view, rayLength - depthTolerance)) continue;
                        sampleIndex = sample;
                        rayIndex = ray;
                        return true;
                    }
                }
            }
            return false;
        }
    }
}
