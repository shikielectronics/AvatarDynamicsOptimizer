using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace SHIKI.AvatarOptimization
{
    /// <summary>境界・スキン差・表情を保護する短辺収縮。目標率に必ず到達する方式ではありません。</summary>
    internal static class MeshReducer
    {
        private struct Face
        {
            public int a, b, c, s;
            public Face(int a, int b, int c, int s)
            {
                this.a = a;
                this.b = b;
                this.c = c;
                this.s = s;
            }
        }
        private struct Edge : IEquatable<Edge>
        {
            public int a, b;
            public Edge(int x, int y)
            {
                a = Math.Min(x, y);
                b = Math.Max(x, y);
            }
            public bool Equals(Edge e) => a == e.a && b == e.b;
            public override bool Equals(object o) => o is Edge e && Equals(e);
            public override int GetHashCode() => unchecked(a * 397 ^ b);
        }
        public static Mesh Process(Mesh source, MeshOptimizationRule rule, OptimizationReport report, ISet<int> hiddenFaces = null,
            Vector3[] boxPosePositions = null, Renderer renderer = null)
        {
            if (!source) throw new ArgumentNullException(nameof(source));
            bool hasIndices = false;
            for (int sub = 0; sub < source.subMeshCount; sub++)
                hasIndices |= source.GetIndexCount(sub) > 0;
            if (!hasIndices)
            {
                report.Add(OptimizationSeverity.Warning, "EMPTY_MESH_PRESERVED", source.name,
                    "入力メッシュに面がありません。面編集を省略し、元の内容を複製して保持しました。");
                return UnityEngine.Object.Instantiate(source);
            }
            if (!source.isReadable)
                throw new InvalidOperationException(source.name +
                                                    (": " + "Read/Writeを有効にしてください。"));
            string rendererName = renderer ? renderer.name : source.name;
            if (Enumerable.Range(0, source.subMeshCount).Any(sub => source.GetTopology(sub) != MeshTopology.Triangles))
            {
                report.Add(OptimizationSeverity.Warning, "MESH_UNSUPPORTED_TOPOLOGY", rendererName,
                    "A submesh uses a non-triangle topology; mesh editing was skipped for this renderer.");
                return UnityEngine.Object.Instantiate(source);
            }
            var counts = source.GetBonesPerVertex();
            if (counts.Any(x => x > 4))
            {
                report.Add(OptimizationSeverity.Warning, "MESH_UNSUPPORTED_WEIGHTS", rendererName,
                    "A vertex has more than four bone weights; mesh editing was skipped for this renderer.");
                return UnityEngine.Object.Instantiate(source);
            }
            // Mesh所有メモリへのビューなのでDisposeしない。
            var positions = source.vertices;
            var boxPositions = boxPosePositions != null && boxPosePositions.Length == positions.Length
                ? boxPosePositions : positions;
            var faces = new List<Face>();
            int inputFaces = 0, faceOrdinal = 0, boxRemoved = 0;
            for (int s = 0; s < source.subMeshCount; s++)
            {
                var indices = source.GetTriangles(s);
                for (int i = 0; i < indices.Length; i += 3)
                {
                    int ordinal = faceOrdinal++;
                    int a = indices[i], b = indices[i + 1], c = indices[i + 2];
                    if (a == b || b == c || c == a) continue;
                    inputFaces++;
                    if (hiddenFaces != null && hiddenFaces.Contains(ordinal)) continue;
                    // 全頂点が、いずれか1つの有効な除去箱に入る面だけを除去。
                    // 複数箱は和集合として扱い、複雑な除去領域を組み立てられる。
                    if (rule != null && rule.removeInsideBox && InsideAnyRemovalBox(rule, boxPositions[a], boxPositions[b], boxPositions[c]))
                    { boxRemoved++; continue; }
                    if (a != b && b != c && c != a)
                        faces.Add(new Face(a, b, c, s));
                }
            }
            if (inputFaces == 0)
            {
                report.Add(OptimizationSeverity.Warning, "DEGENERATE_MESH_PRESERVED", source.name,
                    "入力が頂点インデックスの重複した面だけのため、面編集を省略して複製しました。");
                return UnityEngine.Object.Instantiate(source);
            }
            if (rule != null && rule.removeInsideBox)
                report.Add(boxRemoved == 0 ? OptimizationSeverity.Warning : OptimizationSeverity.Info,
                    boxRemoved == 0 ? "BOX_NO_FACES_REMOVED" : "BOX_FACES_REMOVED", source.name,
                    $"除去箱で {boxRemoved}/{inputFaces} 面を削除判定しました。" +
                    (boxPosePositions != null ? "現在ポーズで判定。" : "メッシュ基準姿勢で判定。") +
                    (boxRemoved == 0 ? "面の3頂点が同じ有効箱に収まる必要があります。箱の位置・大きさ・Rendererを確認してください。" : ""));
            if (faces.Count == 0)
            {
                report.Add(OptimizationSeverity.Info, "MESH_ALL_FACES_REMOVED", source.name,
                    $"入力の全{inputFaces}面が削除対象です。軽量化コピーから描画Rendererを取り除きます。");
                return new Mesh { name = source.name + "_Removed" };
            }
            if (rule != null && rule.triangleRatio < 0.999f)
                Reduce(source, positions, faces, rule);
            if (faces.Count == 0)
                throw new InvalidOperationException(
                    $"メッシュ「{source.name}」: 三角形削減後に面が0枚になりました。目標三角形比率を1に戻してください。");
            var result = Rebuild(source, faces);
            report.Add(
                OptimizationSeverity.Info, "MESH_RESULT", source.name,
                $"頂点 {source.vertexCount} → {result.vertexCount}、三角形 {source.triangles.Length/3} → {faces.Count}");
            return result;
        }
        private static bool InsideAnyRemovalBox(MeshOptimizationRule rule, Vector3 a, Vector3 b, Vector3 c)
        {
            if (rule.removalBoxes != null && rule.removalBoxes.Count > 0)
                foreach (var box in rule.removalBoxes)
                    if (box != null && box.enabled && box.bounds.Contains(a) && box.bounds.Contains(b) && box.bounds.Contains(c))
                        return true;
            // 0.8.xの保存データを直接APIから渡した場合の互換フォールバック。
            return (rule.removalBoxes == null || rule.removalBoxes.Count == 0) &&
                rule.localRemovalBox.Contains(a) && rule.localRemovalBox.Contains(b) && rule.localRemovalBox.Contains(c);
        }
        private static void Reduce(Mesh mesh, Vector3[] p, List<Face> faces, MeshOptimizationRule rule)
        {
            int target = Math.Max(1, Mathf.CeilToInt(faces.Count * rule.triangleRatio));
            var protectedVertices = new HashSet<int>();
            if (rule.protectBlendShapes)
                for (int s = 0; s < mesh.blendShapeCount; s++)
                    for (int f = 0; f < mesh.GetBlendShapeFrameCount(s); f++)
                    {
                        var d = new Vector3[p.Length];
                        var n = new Vector3[p.Length];
                        var t = new Vector3[p.Length];
                        mesh.GetBlendShapeFrameVertices(s, f, d, n, t);
                        for (int i = 0; i < d.Length; i++)
                            if (d[i].sqrMagnitude + n[i].sqrMagnitude + t[i].sqrMagnitude > 1e-14f)
                                protectedVertices.Add(i);
                    }
            // 同座標に別頂点がある箇所はUV/法線の継ぎ目として保護。
            var same = new Dictionary<Vector3, int>();
            for (int i = 0; i < p.Length; i++)
                if (same.TryGetValue(p[i], out var j))
                {
                    protectedVertices.Add(i);
                    protectedVertices.Add(j);
                }
                else
                    same[p[i]] = i;
            var weights = mesh.boneWeights;
            var uv = mesh.uv;
            for (int round = 0; round < 32 && faces.Count > target; round++)
            {
                var edges = new Dictionary<Edge, List<int>>();
                var adjacent = new Dictionary<int, HashSet<int>>();
                var vertexFaces = new Dictionary<int, List<int>>();
                for (int i = 0; i < faces.Count; i++)
                {
                    var f = faces[i];
                    foreach (var v in new[] { f.a, f.b, f.c })
                    {
                        if (!vertexFaces.ContainsKey(v))
                            vertexFaces[v] = new List<int>();
                        vertexFaces[v].Add(i);
                    }
                    foreach (var e in new[] { new Edge(f.a, f.b), new Edge(f.b, f.c),
                                              new Edge(f.c, f.a) })
                    {
                        if (!edges.ContainsKey(e))
                            edges[e] = new List<int>();
                        edges[e].Add(i);
                        if (!adjacent.ContainsKey(e.a))
                            adjacent[e.a] = new HashSet<int>();
                        if (!adjacent.ContainsKey(e.b))
                            adjacent[e.b] = new HashSet<int>();
                        adjacent[e.a].Add(e.b);
                        adjacent[e.b].Add(e.a);
                    }
                }
                var locked = new HashSet<int>(protectedVertices);
                foreach (var e in edges)
                    if (e.Value.Count != 2 || faces[e.Value[0]].s != faces[e.Value[1]].s)
                    {
                        locked.Add(e.Key.a);
                        locked.Add(e.Key.b);
                    }
                var candidates = edges.Keys
                                     .Where(e => !locked.Contains(e.a) && !locked.Contains(e.b) &&
                                                 (p[e.a] - p[e.b]).sqrMagnitude <=
                                                     rule.maxEdgeLength * rule.maxEdgeLength)
                                     .OrderBy(e => (p[e.a] - p[e.b]).sqrMagnitude)
                                     .ThenBy(e => e.a)
                                     .ThenBy(e => e.b)
                                     .ToList();
                var remap = new Dictionary<int, int>();
                var touched = new HashSet<int>();
                int estimated = faces.Count;
                foreach (var e in candidates)
                {
                    if (estimated <= target)
                        break;
                    if (touched.Contains(e.a) || touched.Contains(e.b))
                        continue;
                    if (weights.Length > 0 && !weights[e.a].Equals(weights[e.b]))
                        continue;
                    if (uv.Length == p.Length && (uv[e.a] - uv[e.b]).sqrMagnitude > 0.0025f)
                        continue;
                    if (adjacent[e.a].Intersect(adjacent[e.b]).Count() != 2)
                        continue;
                    bool valid = true;
                    foreach (var fi in vertexFaces[e.b])
                    {
                        var f = faces[fi];
                        if (f.a == e.a || f.b == e.a || f.c == e.a)
                            continue;
                        var old = Vector3.Cross(p[f.b] - p[f.a], p[f.c] - p[f.a]);
                        var a = p[f.a == e.b ? e.a : f.a];
                        var b = p[f.b == e.b ? e.a : f.b];
                        var c = p[f.c == e.b ? e.a : f.c];
                        var next = Vector3.Cross(b - a, c - a);
                        if (next.sqrMagnitude < 1e-16f ||
                            Vector3.Dot(old.normalized, next.normalized) < 0.5f)
                        {
                            valid = false;
                            break;
                        }
                    }
                    if (!valid)
                        continue;
                    remap[e.b] = e.a;
                    estimated -= 2;
                    touched.Add(e.a);
                    touched.Add(e.b);
                    touched.UnionWith(adjacent[e.a]);
                    touched.UnionWith(adjacent[e.b]);
                }
                if (remap.Count == 0)
                    break;
                for (int i = faces.Count - 1; i >= 0; i--)
                {
                    var f = faces[i];
                    if (remap.TryGetValue(f.a, out var a))
                        f.a = a;
                    if (remap.TryGetValue(f.b, out var b))
                        f.b = b;
                    if (remap.TryGetValue(f.c, out var c))
                        f.c = c;
                    if (f.a == f.b || f.b == f.c || f.c == f.a)
                        faces.RemoveAt(i);
                    else
                        faces[i] = f;
                }
            }
        }
        private static Mesh Rebuild(Mesh source, List<Face> faces)
        {
            var used =
                faces.SelectMany(f => new[] { f.a, f.b, f.c }).Distinct().OrderBy(x => x).ToArray();
            var map = new Dictionary<int, int>();
            for (int i = 0; i < used.Length; i++)
                map[used[i]] = i;
            var mesh = new Mesh { name = source.name + "_Transmute",
                                  indexFormat = used.Length > 65535 ? IndexFormat.UInt32
                                                                    : IndexFormat.UInt16 };
            var positions = source.vertices;
            mesh.vertices = used.Select(i => positions[i]).ToArray();
            var normals = source.normals;
            if (normals.Length == source.vertexCount)
                mesh.normals = used.Select(i => normals[i]).ToArray();
            var tangents = source.tangents;
            if (tangents.Length == source.vertexCount)
                mesh.tangents = used.Select(i => tangents[i]).ToArray();
            var colors = source.colors;
            if (colors.Length == source.vertexCount)
                mesh.colors = used.Select(i => colors[i]).ToArray();
            for (int channel = 0; channel < 8; channel++)
            {
                var uv = new List<Vector4>();
                source.GetUVs(channel, uv);
                if (uv.Count == source.vertexCount)
                    mesh.SetUVs(channel, used.Select(i => uv[i]).ToList());
            }
            var weights = source.boneWeights;
            mesh.bindposes = source.bindposes;
            if (weights.Length == source.vertexCount)
                mesh.boneWeights = used.Select(i => weights[i]).ToArray();
            mesh.subMeshCount = source.subMeshCount;
            for (int s = 0; s < source.subMeshCount; s++)
                mesh.SetTriangles(faces.Where(f => f.s == s)
                                      .SelectMany(f => new[] { map[f.a], map[f.b], map[f.c] })
                                      .ToArray(),
                                  s);
            for (int s = 0; s < source.blendShapeCount; s++)
                for (int f = 0; f < source.GetBlendShapeFrameCount(s); f++)
                {
                    var v = new Vector3[source.vertexCount];
                    var n = new Vector3[v.Length];
                    var t = new Vector3[v.Length];
                    source.GetBlendShapeFrameVertices(s, f, v, n, t);
                    mesh.AddBlendShapeFrame(
                        source.GetBlendShapeName(s), source.GetBlendShapeFrameWeight(s, f),
                        used.Select(i => v[i]).ToArray(), used.Select(i => n[i]).ToArray(),
                        used.Select(i => t[i]).ToArray());
                }
            mesh.RecalculateBounds();
            return mesh;
        }
    }
}
