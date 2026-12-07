using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
namespace SHIKI.AvatarOptimization
{
    internal sealed class OccludedFacePreviewData
    {
        internal readonly Dictionary<string, HashSet<int>> RemovedByRendererId =
            new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        internal readonly Dictionary<string, HashSet<int>> ProtectedByRendererId =
            new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        internal OcclusionDiagnostics Diagnostics;
        internal int MorphProtectedCount;
        internal int RemovedCount => RemovedByRendererId.Values.Sum(x => x.Count);
        internal int ProtectedCount => ProtectedByRendererId.Values.Sum(x => x.Count);
    }

    internal sealed class OcclusionSnapshot
    {
        internal Renderer renderer; internal Mesh source;
        internal Vector3[] vertices, normals;
        internal Vector2[] uvs;
        internal int[][] submeshes;
        internal Bounds bounds;
    }

    // 1回のベイクで得たRenderer。役割判定・衣装被覆・多視点検査が同じジオメトリを共有する。
    internal sealed class OcclusionSceneEntry
    {
        internal OcclusionSnapshot snapshot;
        internal MeshOptimizationRule rule;
        internal Material[] materials;
        internal int[] triangles;
        internal int blockerTriangles;
        internal int skippedSubmeshes;
        internal Vector3[] Vertices => snapshot.vertices;
        internal Vector3[] Normals => snapshot.normals;
        internal Renderer Renderer => snapshot.renderer;

        internal string GarmentSummary() => snapshot != null && snapshot.renderer
            ? snapshot.renderer.name + ": 遮蔽" + blockerTriangles.ToString("N0") + "面" +
              (skippedSubmeshes > 0 ? " / 材質不採用サブメッシュ" + skippedSubmeshes.ToString("N0") : string.Empty)
            : string.Empty;
    }

    // 姿勢を適用した直後に作る足場。削除決定用の被覆木と、多視点検査用の全形状を持つ。
    internal sealed class OcclusionScene
    {
        internal readonly List<OcclusionSceneEntry> Entries = new List<OcclusionSceneEntry>();
        internal readonly List<OcclusionSceneEntry> Targets = new List<OcclusionSceneEntry>();
        internal readonly Dictionary<Material, CoverMaterial> Materials =
            new Dictionary<Material, CoverMaterial>();
        // PoseCheckedOcclusionの1回の解析中だけ共有する成功マスク。nullなら従来通りsceneが所有する。
        internal CoverMaterialCache SharedMaterials;
        internal readonly Dictionary<Renderer, OcclusionSceneEntry> ByRenderer =
            new Dictionary<Renderer, OcclusionSceneEntry>();
        internal readonly List<OcclusionRayTree.Triangle> Blockers = new List<OcclusionRayTree.Triangle>();
        internal OcclusionRayTree Tree;
        internal Bounds AvatarBounds;
        internal bool HasAvatarBounds;
        internal float AvatarHeight, AvatarScale, MaxDistance, OpeningSurfaceDistance, MetersPerUnit;

        internal void Complete(OptimizationConfig options)
        {
            AvatarHeight = HasAvatarBounds ? AvatarBounds.size.y : 0;
            if (AvatarHeight < 0.01f && HasAvatarBounds) AvatarHeight = AvatarBounds.size.magnitude;
            if (AvatarHeight < 0.01f) AvatarHeight = 1.7f;
            AvatarScale = Mathf.Clamp(AvatarHeight / 1.7f, 0.05f, 20f);
            MetersPerUnit = 1.7f / AvatarHeight;
            MaxDistance = options.coverMaxDistance * AvatarScale;
            OpeningSurfaceDistance = 0.005f * AvatarScale;
            Tree = new OcclusionRayTree(Blockers, Mathf.Max(0.000001f, AvatarScale * 0.00001f));
        }

        internal bool TryGet(Renderer renderer, out OcclusionSceneEntry entry) =>
            ByRenderer.TryGetValue(renderer, out entry);

        // scene内の結果(null失敗を含む)を優先し、無ければ共有成功キャッシュを使う。
        internal bool TryGetCoverMaterial(Material material, out CoverMaterial coverage)
        {
            if (Materials.TryGetValue(material, out coverage)) return true;
            if (SharedMaterials != null && SharedMaterials.TryGet(material, out coverage))
            {
                Materials[material] = coverage;
                return true;
            }
            return false;
        }

        internal void StoreCoverMaterial(Material material, CoverMaterial coverage)
        {
            Materials[material] = coverage;
            if (coverage != null) SharedMaterials?.Store(material, coverage);
        }

        // 隠れ面の根拠になった衣装（遮蔽三角形を出したRenderer）の一覧。
        internal List<string> Garments()
        {
            var result = new List<string>();
            foreach (var entry in Entries)
                if (entry.blockerTriangles > 0 || entry.skippedSubmeshes > 0) result.Add(entry.GarmentSummary());
            return result;
        }

        internal void Dispose()
        {
            if (SharedMaterials == null)
                foreach (var coverage in Materials.Values) coverage?.Dispose();
            Materials.Clear();
        }
    }

    internal static class OccludedFaceRemover
    {
        internal static OcclusionRole Role(Renderer renderer, MeshOptimizationRule rule)
        {
            if (rule != null && rule.occlusionRole != OcclusionRole.Auto) return rule.occlusionRole;
            string name = renderer.name.ToLowerInvariant();
            return OptimizationNameTokens.ContainsAny(name, "body", "胴体") || name == "胴" ? OcclusionRole.Inner : OcclusionRole.Cover;
        }
        internal static OptimizationReport Preview(GameObject source, OptimizationConfig options, Action<Vector3[],int[],HashSet<int>,HashSet<int>> preview = null)
        {
            return Preview(source, options, preview, out _);
        }

        // Compatibility wrapper for callers of the legacy synchronous preview entrypoint.
        // It drains the same standalone staged preview, so previewing never requires NDMF.
        internal static OptimizationReport Preview(GameObject source, OptimizationConfig options,
            Action<Vector3[],int[],HashSet<int>,HashSet<int>> preview, out OccludedFacePreviewData faceData,
            bool collectDiagnostics = false)
        {
            if (!source || options == null) throw new ArgumentNullException();
            faceData = new OccludedFacePreviewData();
            using (var stage = OccludedFacePreviewStage.Begin(source, options, collectDiagnostics, preview))
            {
                while (!stage.Advance(1e9)) { }
                faceData = stage.FaceData;
                var report = stage.Report;
                report.avatarName = source.name;
                return report;
            }
        }
        internal static Dictionary<Renderer, HashSet<int>> Analyze(GameObject root, OptimizationConfig options,
            Dictionary<Renderer, MeshOptimizationRule> rules, OptimizationReport report, Action<Vector3[],int[],HashSet<int>,HashSet<int>> preview = null)
        {
            return Analyze(root, options, rules, report, preview, null);
        }

        internal static Dictionary<Renderer, HashSet<int>> Analyze(GameObject root, OptimizationConfig options,
            Dictionary<Renderer, MeshOptimizationRule> rules, OptimizationReport report,
            Action<Vector3[],int[],HashSet<int>,HashSet<int>> preview,
            Dictionary<Renderer, HashSet<int>> protectedFaces)
        {
            return Analyze(root, options, rules, report, preview, protectedFaces, null);
        }

        internal static Dictionary<Renderer, HashSet<int>> Analyze(GameObject root, OptimizationConfig options,
            Dictionary<Renderer, MeshOptimizationRule> rules, OptimizationReport report,
            Action<Vector3[],int[],HashSet<int>,HashSet<int>> preview,
            Dictionary<Renderer, HashSet<int>> protectedFaces, OcclusionDiagnostics diagnostics)
        {
            return Analyze(root, options, rules, report, preview, protectedFaces, diagnostics, null);
        }

        // keepFaces: 姿勢・多視点検証で可視と判定された面。ここでは絶対に削除しない。
        // Standalone preview stage: it captures the currently assigned hierarchy on the main
        // thread, never runs NDMF/Modular Avatar, and advances the exact analysis in bounded
        // chunks. The clone lives in its own editor preview scene, so the original scene never
        // sees a live clone or temporary poses. The caller owns the stage and must Dispose it
        // when the preview closes.
        internal sealed class OccludedFacePreviewStage : IDisposable
        {
            private Scene previewScene;
            private GameObject previewRoot;
            private GameObject copy;
            private readonly CancellationTokenSource cancellation = new CancellationTokenSource();
            private PoseCheckedOcclusion.AnalysisStage analysis;
            private CoreAvatarAnalyzer.MetricsScan beforeScan;
            private OccludedFacePreviewData faceData;
            private OptimizationReport report;
            private string sourceName;
            private Action<Vector3[], int[], HashSet<int>, HashSet<int>> preview;
            private bool done;
            private bool disposed;

            internal static OccludedFacePreviewStage Begin(GameObject source, OptimizationConfig options,
                bool collectDiagnostics, Action<Vector3[], int[], HashSet<int>, HashSet<int>> preview = null)
            {
                if (!source || options == null) throw new ArgumentNullException();
                if (!source.activeInHierarchy)
                    throw new InvalidOperationException("有効なアバターで隠れ面を解析してください。");
                var stage = new OccludedFacePreviewStage { sourceName = source.name, preview = preview };
                try
                {
                    stage.previewScene = EditorSceneManager.NewPreviewScene();
                    stage.previewRoot = new GameObject("SHIKI Occlusion Preview")
                    {
                        hideFlags = HideFlags.HideAndDontSave
                    };
                    stage.previewRoot.SetActive(false);
                    EditorSceneManager.MoveGameObjectToScene(stage.previewRoot, stage.previewScene);
                    stage.copy = UnityEngine.Object.Instantiate(source, stage.previewRoot.transform, true);
                    // Disable preview-only behaviour and collider activation before the holder
                    // becomes active, so cloning has no side effects beyond the preview scene.
                    foreach (var behaviour in stage.copy.GetComponentsInChildren<Behaviour>(true))
                        if (behaviour) behaviour.enabled = false;
                    foreach (var collider in stage.copy.GetComponentsInChildren<Collider>(true))
                        if (collider) collider.enabled = false;
                    foreach (string id in options.excludedObjectIds ?? new List<string>())
                    {
                        var t = HierarchyId.Resolve(stage.copy.transform, id);
                        if (!t || t == stage.copy.transform) throw new ArgumentException("除外対象が無効です: " + id);
                        t.gameObject.SetActive(false);
                    }
                    stage.previewRoot.SetActive(true);
                    var rules = stage.copy.GetComponentsInChildren<Renderer>(true).ToDictionary(r => r,
                        r => options.meshRules.Find(x => x.rendererId == HierarchyId.Of(stage.copy.transform, r.transform)));
                    stage.report = new OptimizationReport { avatarName = source.name };
                    stage.beforeScan = CoreAvatarAnalyzer.CreateScan(stage.copy, stage.report);
                    stage.faceData = new OccludedFacePreviewData();
                    var data = stage.faceData;
                    Action<Vector3[], int[], HashSet<int>, HashSet<int>> trackMorphs = (vertices, triangles, cuts, morphs) =>
                    {
                        data.MorphProtectedCount += morphs.Count;
                        stage.preview?.Invoke(vertices, triangles, cuts, morphs);
                    };
                    var diagnostics = collectDiagnostics ? new OcclusionDiagnostics(stage.copy) : null;
                    stage.analysis = new PoseCheckedOcclusion.AnalysisStage(stage.copy, options, rules,
                        stage.report, trackMorphs, diagnostics, stage.cancellation.Token);
                    return stage;
                }
                catch
                {
                    stage.Dispose();
                    throw;
                }
            }

            internal OptimizationReport Report => report;
            internal OccludedFacePreviewData FaceData => faceData;
            internal bool IsCompleted => done;

            internal bool Advance(double budgetMilliseconds)
            {
                if (disposed) return true;
                if (done) return true;
                try
                {
                    // Amortize the pre-existing baseline metrics created in Begin instead of
                    // running the full CoreAvatarAnalyzer.Analyze synchronously there.
                    if (beforeScan != null)
                    {
                        if (!beforeScan.Step()) return false;
                        report.before = beforeScan.Snapshot;
                        beforeScan = null;
                    }
                    if (analysis == null)
                    {
                        Complete();
                        return true;
                    }
                    if (!analysis.Advance(budgetMilliseconds)) return false;
                    Complete();
                    return true;
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            private void Complete()
            {
                if (done) return;
                try
                {
                    var analysisResult = analysis?.Result;
                    if (analysisResult != null)
                    {
                        foreach (var pair in analysisResult.RemovedFaces)
                        {
                            var id = HierarchyId.Of(copy.transform, pair.Key.transform);
                            if (!string.IsNullOrEmpty(id)) faceData.RemovedByRendererId[id] = new HashSet<int>(pair.Value);
                        }
                        foreach (var pair in analysisResult.ProtectedFaces)
                        {
                            var id = HierarchyId.Of(copy.transform, pair.Key.transform);
                            if (!string.IsNullOrEmpty(id) && pair.Value.Count > 0)
                                faceData.ProtectedByRendererId[id] = new HashSet<int>(pair.Value);
                        }
                        faceData.Diagnostics = analysisResult.Diagnostics;
                    }
                    report.avatarName = sourceName;
                    if (beforeScan != null && beforeScan.IsComplete) report.before = beforeScan.Snapshot;
                }
                finally
                {
                    cancellation.Cancel();
                    analysis?.Dispose();
                    analysis = null;
                    beforeScan?.Cancel();
                    beforeScan = null;
                    ClosePreviewScene();
                    done = true;
                }
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                try
                {
                    cancellation.Cancel();
                    analysis?.Dispose();
                    analysis = null;
                    beforeScan?.Cancel();
                    beforeScan = null;
                }
                finally
                {
                    ClosePreviewScene();
                    cancellation.Dispose();
                }
            }

            private void ClosePreviewScene()
            {
                if (copy) UnityEngine.Object.DestroyImmediate(copy);
                copy = null;
                if (previewRoot) UnityEngine.Object.DestroyImmediate(previewRoot);
                previewRoot = null;
                if (previewScene.IsValid())
                {
                    try { EditorSceneManager.ClosePreviewScene(previewScene); }
                    catch { }
                }
                previewScene = default;
            }
        }
        internal sealed class OcclusionAnalysisState
        {
            internal Dictionary<Renderer, HashSet<int>> Result;
        }

        internal static Dictionary<Renderer, HashSet<int>> Analyze(GameObject root, OptimizationConfig options,
            Dictionary<Renderer, MeshOptimizationRule> rules, OptimizationReport report,
            Action<Vector3[],int[],HashSet<int>,HashSet<int>> preview,
            Dictionary<Renderer, HashSet<int>> protectedFaces, OcclusionDiagnostics diagnostics,
            Dictionary<Renderer, HashSet<int>> keepFaces, CoverMaterialCache sharedMaterials = null)
        {
            var state = new OcclusionAnalysisState();
            foreach (bool _ in AnalyzeStaged(root, options, rules, report, preview, protectedFaces,
                         diagnostics, keepFaces, sharedMaterials, true, CancellationToken.None, true, state))
            {
            }
            return state.Result ?? new Dictionary<Renderer, HashSet<int>>();
        }

        // Cooperative version of Analyze. It runs the exact same loops and decisions, but yields
        // after bounded chunks so editor previews can advance it over several ticks.
        internal static IEnumerable<bool> AnalyzeStaged(GameObject root, OptimizationConfig options,
            Dictionary<Renderer, MeshOptimizationRule> rules, OptimizationReport report,
            Action<Vector3[],int[],HashSet<int>,HashSet<int>> preview,
            Dictionary<Renderer, HashSet<int>> protectedFaces, OcclusionDiagnostics diagnostics,
            Dictionary<Renderer, HashSet<int>> keepFaces, CoverMaterialCache sharedMaterials,
            bool requirePreprocessed, CancellationToken token, bool showProgress, OcclusionAnalysisState state)
        {
            if (!root || options == null) throw new ArgumentNullException();
            if (!root.activeInHierarchy) throw new InvalidOperationException("有効なアバターで隠れ面を解析してください。");
            if (requirePreprocessed && (CoreExternalHooks.HasExternalPreprocessComponents != null && CoreExternalHooks.HasExternalPreprocessComponents(root))) throw new InvalidOperationException("先にMA衣装をベイクしてください。");
            if (float.IsNaN(options.coverMaxDistance) || float.IsInfinity(options.coverMaxDistance) ||
                options.coverMaxDistance < 0.001f || options.coverMaxDistance > 0.1f ||
                options.coverBoundaryRings < 0 || options.coverBoundaryRings > 3)
                throw new ArgumentException("隠れ面判定距離は0.001〜0.1、境界保護は0〜3周にしてください。");

            rules = rules ?? new Dictionary<Renderer, MeshOptimizationRule>();
            var scene = new OcclusionScene { SharedMaterials = sharedMaterials };
            var result = new Dictionary<Renderer, HashSet<int>>();
            try
            {
                if (token.IsCancellationRequested) throw new OperationCanceledException(token);
                Prepare(scene, root, options, rules, report, diagnostics, false);
                scene.Complete(options);
                yield return true;
                var avatarBounds = scene.AvatarBounds;
                float avatarHeight = scene.AvatarHeight;
                float avatarScale = scene.AvatarScale;
                float metersPerUnit = scene.MetersPerUnit;
                float maxDistance = scene.MaxDistance;
                float openingSurfaceDistance = scene.OpeningSurfaceDistance;
                var tree = scene.Tree;
                int total = 0;
                foreach (var target in scene.Targets)
                {
                    var snapshot = target.snapshot;
                    var triangles = target.triangles;
                    int faceCount = triangles.Length / 3;
                    var protection = ProtectedVertices(root, snapshot, options, target.rule, report);
                    bool tightFit = target.rule != null && target.rule.coverTightFit;
                    if (tightFit)
                        report.Add(OptimizationSeverity.Warning, "COVER_TIGHT_FIT", snapshot.renderer.name,
                            "密着衣服では狭い角度と追加サンプルを使います。実際の衣装形状と開口部の安全リングは維持します。");

                    var materialExcludedFaces = new HashSet<int>();
                    int faceOffset = 0;
                    for (int submesh = 0; submesh < snapshot.submeshes.Length; submesh++)
                    {
                        var materials = target.materials;
                        var material = submesh < materials.Length ? materials[submesh] : null;
                        int submeshFaceCount = snapshot.submeshes[submesh].Length / 3;
                        if (material && (CoverMaterial.IsSkirt(material.name) || CoverMaterial.Transparent(material)))
                            for (int face = 0; face < submeshFaceCount; face++) materialExcludedFaces.Add(faceOffset + face);
                        faceOffset += submeshFaceCount;
                    }

                    // 検証パスが可視と判定した面は、被覆評価すら行わずに必ず残す。
                    var forcedKeep = keepFaces != null && keepFaces.TryGetValue(snapshot.renderer, out var forced)
                        ? new HashSet<int>(forced.Where(face => face >= 0 && face < faceCount))
                        : new HashSet<int>();

                    var removed = new HashSet<int>();
                    var morphBlocked = new HashSet<int>();
                    var geometricMisses = new bool[faceCount];
                    var openingSeeds = new HashSet<int>();
                    var morphFaces = new HashSet<int>();
                    var headFaces = new HashSet<int>();
                    int excludedCount = 0, headCount = 0, morphCount = 0, invalidNormal = 0;
                    int geometryCount = 0, missCount = 0, borderlineCount = 0, contactCount = 0, restoredCount = 0;
                    var verts = snapshot.vertices;
                    var norms = snapshot.normals;
                    var evalStatus = new byte[faceCount]; // 0=skip, 1=eval, 2=invalid, 3=matExcl, 4=head, 5=forcedKeep
                    var evalResults = new OcclusionCoverageResult[faceCount];
                    var evalSole = new bool[faceCount];
                    var evalBorderline = new bool[faceCount];
                    const int batchSize = 2048;

                    for (int batchStart = 0; batchStart < faceCount; batchStart += batchSize)
                    {
                        if (token.IsCancellationRequested)
                            throw new OperationCanceledException(token);
                        if (showProgress && EditorUtility.DisplayCancelableProgressBar("衣装に隠れた面を解析",
                                snapshot.renderer.name, faceCount == 0 ? 1 : (float)batchStart / faceCount))
                            throw new OperationCanceledException("隠れ面の解析を中止しました。");
                        yield return true;

                        int batchEnd = Math.Min(faceCount, batchStart + batchSize);
                        Parallel.For(batchStart, batchEnd, face =>
                        {
                            if (materialExcludedFaces.Contains(face)) { evalStatus[face] = 3; return; }
                            int idx = face * 3;
                            int a = triangles[idx], b = triangles[idx + 1], c = triangles[idx + 2];
                            if (protection.head[a] || protection.head[b] || protection.head[c]) { evalStatus[face] = 4; return; }
                            var geometricNormal = OcclusionGeometry.GeometricNormal(verts[a], verts[b], verts[c]);
                            if (geometricNormal.sqrMagnitude < 0.5f) { evalStatus[face] = 2; return; }
                            if (forcedKeep.Contains(face)) { evalStatus[face] = 5; return; }

                            bool sole = IsSoleFace(verts[a], verts[b], verts[c],
                                geometricNormal, norms[a], norms[b], norms[c],
                                avatarBounds, avatarHeight);
                            var coverage = EvaluateCoverage(verts[a], verts[b], verts[c],
                                norms[a], norms[b], norms[c], tree, maxDistance,
                                avatarScale, sole, false, tightFit);
                            bool borderline = coverage.Borderline;
                            if (borderline)
                            {
                                var verified = EvaluateCoverage(verts[a], verts[b], verts[c],
                                    norms[a], norms[b], norms[c], tree, maxDistance,
                                    avatarScale, sole, true, tightFit);
                                verified.OpeningMiss |= coverage.OpeningMiss;
                                coverage = verified;
                            }
                            evalSole[face] = sole;
                            evalBorderline[face] = borderline;
                            evalResults[face] = coverage;
                            evalStatus[face] = 1;
                        });

                        for (int face = batchStart; face < batchEnd; face++)
                        {
                            byte st = evalStatus[face];
                            if (st == 3)
                            {
                                excludedCount++;
                                diagnostics?.RecordFace(snapshot.renderer, face, OcclusionDecisionStage.MaterialExcluded,
                                    detail: "Target face uses a transparent or excluded material.");
                                continue;
                            }
                            if (st == 4)
                            {
                                headCount++;
                                headFaces.Add(face);
                                diagnostics?.RecordFace(snapshot.renderer, face, OcclusionDecisionStage.HeadProtection,
                                    detail: "Head, neck, or unresolved skin weights keep this face.");
                                continue;
                            }
                            if (st == 2)
                            {
                                invalidNormal++;
                                diagnostics?.RecordFace(snapshot.renderer, face, OcclusionDecisionStage.InvalidGeometry,
                                    detail: "Triangle has zero or invalid geometric area.");
                                continue;
                            }
                            if (st == 5)
                            {
                                restoredCount++;
                                diagnostics?.RecordFace(snapshot.renderer, face, OcclusionDecisionStage.PoseVisible,
                                    detail: "Restored by the pose and multi-view validation pass.");
                                continue;
                            }
                            if (st != 1) continue;

                            if (evalBorderline[face]) borderlineCount++;
                            var coverage = evalResults[face];
                            contactCount += coverage.ContactSampleCount;
                            if (!coverage.Covered)
                            {
                                missCount++;
                                geometricMisses[face] = true;
                                if (coverage.OpeningMiss) openingSeeds.Add(face);
                                diagnostics?.RecordFace(snapshot.renderer, face,
                                    coverage.OpeningMiss ? OcclusionDecisionStage.OpeningBoundary : OcclusionDecisionStage.GeometryMiss,
                                    coverage.FailedSampleIndex, coverage.FailedRayIndex, coverage.MissKind,
                                    coverage.OpeningMiss ? "Coverage miss is near a garment opening or alpha hole." : "Coverage score failed at this sample.");
                                continue;
                            }

                            geometryCount++;
                            int idx = face * 3;
                            int a = triangles[idx], b = triangles[idx + 1], c = triangles[idx + 2];
                            if (protection.morph[a] || protection.morph[b] || protection.morph[c])
                            {
                                morphCount++;
                                morphBlocked.Add(face);
                                morphFaces.Add(face);
                                diagnostics?.RecordFace(snapshot.renderer, face, OcclusionDecisionStage.ShapeProtection,
                                    detail: "A position-changing BlendShape protects this face.");
                                continue;
                            }
                            removed.Add(face);
                            diagnostics?.RecordFace(snapshot.renderer, face, OcclusionDecisionStage.RemovedCandidate,
                                detail: evalSole[face] ? "Covered sole face passed geometric and contact checks." : "All adaptive coverage samples passed.");
                        }
                    }

                    // 検証パスが可視と判定した面は、開口リングや島の判定からも外れている。
                    var topology = new OcclusionFaceTopology(snapshot.vertices, triangles,
                        Mathf.Max(0.000001f, avatarHeight * 0.000001f));
                    int boundaryRings = Mathf.Max(2, options.coverBoundaryRings);
                    var boundaryProtected = topology.ProtectOpeningRings(removed, openingSeeds,
                        boundaryRings, openingSurfaceDistance);
                    foreach (int face in boundaryProtected)
                    {
                        removed.Remove(face);
                        diagnostics?.RecordFace(snapshot.renderer, face, OcclusionDecisionStage.BoundaryProtection,
                            detail: "Opening safety ring: at least two edge rings and five millimeters along the surface.");
                    }

                    var unsafeIslandNeighbors = new HashSet<int>(openingSeeds);
                    unsafeIslandNeighbors.UnionWith(boundaryProtected);
                    unsafeIslandNeighbors.UnionWith(morphFaces);
                    unsafeIslandNeighbors.UnionWith(headFaces);
                    unsafeIslandNeighbors.UnionWith(forcedKeep);
                    var eligibleMisses = new HashSet<int>();
                    for (int face = 0; face < geometricMisses.Length; face++)
                        if (geometricMisses[face] && !openingSeeds.Contains(face)) eligibleMisses.Add(face);
                    foreach (var component in topology.Components(eligibleMisses))
                    {
                        float areaSquareMillimeters = topology.AreaSquareMillimeters(component, metersPerUnit);
                        if (!OcclusionIslandCleanup.IsSmallEnclosedIsland(topology, component, removed,
                                unsafeIslandNeighbors, areaSquareMillimeters)) continue;

                        bool allDenseSamplesPass = true;
                        var failed = new Dictionary<int, OcclusionCoverageResult>();
                        foreach (int face in component)
                        {
                            int offset = face * 3;
                            int a = triangles[offset], b = triangles[offset + 1], c = triangles[offset + 2];
                            var geometricNormal = OcclusionGeometry.GeometricNormal(snapshot.vertices[a], snapshot.vertices[b], snapshot.vertices[c]);
                            bool sole = IsSoleFace(snapshot.vertices[a], snapshot.vertices[b], snapshot.vertices[c],
                                geometricNormal, snapshot.normals[a], snapshot.normals[b], snapshot.normals[c],
                                avatarBounds, avatarHeight);
                            var verification = EvaluateCoverage(snapshot.vertices[a], snapshot.vertices[b], snapshot.vertices[c],
                                snapshot.normals[a], snapshot.normals[b], snapshot.normals[c], tree, maxDistance,
                                avatarScale, sole, true, tightFit);
                            if (verification.Covered) continue;
                            allDenseSamplesPass = false;
                            failed[face] = verification;
                        }

                        if (allDenseSamplesPass)
                        {
                            foreach (int face in component)
                            {
                                removed.Add(face);
                                diagnostics?.RecordFace(snapshot.renderer, face, OcclusionDecisionStage.RemovedCandidate,
                                    detail: "Dense local rays confirmed a small enclosed island was covered.");
                            }
                        }
                        else
                        {
                            foreach (var pair in failed)
                                diagnostics?.RecordFace(snapshot.renderer, pair.Key, OcclusionDecisionStage.IslandRecheckKept,
                                    pair.Value.FailedSampleIndex, pair.Value.FailedRayIndex, pair.Value.MissKind,
                                    "Dense local ray recheck still found uncovered geometry.");
                        }
                    }

                    var protectedFaceIndices = new HashSet<int>(morphBlocked);
                    protectedFaceIndices.UnionWith(boundaryProtected);
                    protectedFaceIndices.UnionWith(openingSeeds);
                    protectedFaceIndices.UnionWith(forcedKeep);
                    if (removed.Count > 0 && removed.Count == faceCount)
                    {
                        report.Add(OptimizationSeverity.Warning, "COVER_WHOLE_MESH", snapshot.renderer.name,
                            "メッシュ全体が削除候補です。自動全消去は行わず保持しました。不要な衣装なら非表示指定してください。");
                        protectedFaceIndices.UnionWith(removed);
                        foreach (int face in removed)
                            diagnostics?.RecordFace(snapshot.renderer, face, OcclusionDecisionStage.WholeMeshProtection,
                                detail: "Whole-mesh safety guard kept every face.");
                        removed.Clear();
                    }

                    int boundaryCount = boundaryProtected.Count;
                    report.Add(OptimizationSeverity.Info, "COVER_BREAKDOWN", snapshot.renderer.name,
                        $"全{faceCount:N0}面 / 材質除外{excludedCount:N0} / 頭部・不明Skin保護{headCount:N0} / 法線不正{invalidNormal:N0} / 被覆不成立{missCount:N0} / 幾何学的被覆{geometryCount:N0}（位置Shape保護{morphCount:N0}） / 境界保護{boundaryCount:N0} / 接触サンプル{contactCount:N0} / 境界再検証{borderlineCount:N0} / 検証復元{restoredCount:N0} / 最終{removed.Count:N0}。距離{maxDistance:F3}モデル単位。");
                    if (missCount > 0)
                        report.Add(OptimizationSeverity.Info, "COVER_MISS_DETAIL", snapshot.renderer.name,
                            $"被覆不成立{missCount:N0}面。サンプル密度は面積に応じて変化し、斜め方向の孤立ミスは比率で評価します。開口部の近く以外では内部ミスから境界保護を広げません。");
                    if (morphCount > 0 && removed.Count == 0)
                        report.Add(OptimizationSeverity.Warning, "COVER_MORPH_BLOCKED", snapshot.renderer.name,
                            "衣服に隠れた面はありますが、位置を動かす体型・表情Shapeで保護されています。体型を固定する用途なら、このメッシュだけ『現在の体型で隠れ面判定』を有効にできます。頭・首の保護は解除しません。");

                    preview?.Invoke(snapshot.vertices, triangles, removed, morphBlocked);
                    if (protectedFaces != null) protectedFaces[snapshot.renderer] = protectedFaceIndices;
                    result[snapshot.renderer] = removed;
                    total += removed.Count;
                    report.Add(OptimizationSeverity.Info, "COVER_CANDIDATES", snapshot.renderer.name,
                        $"削除予定 {removed.Count:N0} / {faceCount:N0}面（開口部・顔・表情保護後）。");

                    yield return true;
                }

                report.Add(OptimizationSeverity.Warning, "COVER_STATIC_POSE", "",
                    $"隠れ面削除の基準候補は計{total:N0}面。姿勢検証が有効な場合は立位・着座・屈伸・首肩腕の姿勢で多視点検証し、露出する面を復元します。");
                if (scene.Targets.Count == 0 || scene.Blockers.Count == 0)
                    report.Add(OptimizationSeverity.Warning, "COVER_NO_PAIR", "", "削除候補または不透明な覆う衣装がありません。各メッシュの隠れ面判定の役割を確認してください。");
                state.Result = result;
                yield break;
            }
            finally
            {
                scene.Dispose();
                if (showProgress) EditorUtility.ClearProgressBar();
            }
        }

        // Rendererの役割判定とベイクを1か所で。削除決定と姿勢検証が同じ分類を使うため、
        // プレビュー・生成・ハーネスで削除集合がズレない。
        private static void Prepare(OcclusionScene scene, GameObject root, OptimizationConfig options,
            Dictionary<Renderer, MeshOptimizationRule> rules, OptimizationReport report, OcclusionDiagnostics diagnostics,
            bool collectAllRenderers)
        {
            foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                var source = CoreAvatarAnalyzer.MeshOf(renderer);
                if (!renderer.enabled || !renderer.gameObject.activeInHierarchy)
                {
                    diagnostics?.RecordRenderer(renderer, OcclusionDecisionStage.RendererExcluded, "Renderer is disabled or inactive.");
                    continue;
                }
                if (!source)
                {
                    diagnostics?.RecordRenderer(renderer, OcclusionDecisionStage.RendererExcluded, "Renderer has no supported mesh.");
                    continue;
                }
                rules.TryGetValue(renderer, out var rule);
                var role = Role(renderer, rule);
                bool excludedFromAnalysis = false;
                if (CoverMaterial.IsSkirt(renderer.name))
                {
                    excludedFromAnalysis = true;
                    diagnostics?.RecordRenderer(renderer, OcclusionDecisionStage.RendererExcluded, "Skirt renderer excluded by existing policy.");
                    report.Add(OptimizationSeverity.Info, "COVER_SKIRT_EXCLUDED", renderer.name, "スカートを削除候補・覆う衣服の両方から除外しました。");
                }
                if (!excludedFromAnalysis && role == OcclusionRole.Exclude)
                {
                    excludedFromAnalysis = true;
                    diagnostics?.RecordRenderer(renderer, OcclusionDecisionStage.RendererExcluded, "Occlusion role is Exclude.");
                }
                if (!excludedFromAnalysis && role == OcclusionRole.Inner &&
                    (MeshProtectionPolicy.Resolve(options, rule) == MeshProtection.Keep || FaceName(renderer.name)))
                {
                    excludedFromAnalysis = true;
                    diagnostics?.RecordRenderer(renderer, OcclusionDecisionStage.RendererExcluded, "Face renderer or mesh protection policy keeps this renderer.");
                    report.Add(OptimizationSeverity.Info, "COVER_KEEP", renderer.name, "顔またはKeep指定のメッシュを隠れ面削除から保護しました。");
                }
                if (!source.isReadable)
                {
                    if (!excludedFromAnalysis)
                    {
                        diagnostics?.RecordRenderer(renderer, OcclusionDecisionStage.RendererSkipped, "Mesh is not readable.");
                        report.Add(OptimizationSeverity.Warning, "COVER_UNREADABLE", renderer.name, "読み取り不可のため隠れ面の解析を省略しました。");
                    }
                    continue;
                }
                if (excludedFromAnalysis && !collectAllRenderers) continue;

                OcclusionSnapshot snapshot;
                try { snapshot = Capture(root, renderer, collectAllRenderers); }
                catch (OperationCanceledException) { throw; }
                catch (Exception exception)
                {
                    diagnostics?.RecordRenderer(renderer, OcclusionDecisionStage.RendererSkipped, exception.Message);
                    if (!excludedFromAnalysis)
                        report.Add(OptimizationSeverity.Warning, "COVER_RENDERER_SKIPPED", renderer.name,
                            "Occlusion analysis skipped this renderer because its mesh or transform is unsupported: " + exception.Message);
                    continue;
                }
                var entry = new OcclusionSceneEntry
                {
                    snapshot = snapshot,
                    rule = rule,
                    materials = renderer.sharedMaterials,
                    triangles = snapshot.submeshes.SelectMany(x => x).ToArray()
                };
                scene.Entries.Add(entry);
                scene.ByRenderer[snapshot.renderer] = entry;
                if (excludedFromAnalysis) continue;
                if (!scene.HasAvatarBounds) { scene.AvatarBounds = snapshot.bounds; scene.HasAvatarBounds = true; }
                else scene.AvatarBounds.Encapsulate(snapshot.bounds);

                if (role == OcclusionRole.Inner)
                {
                    scene.Targets.Add(entry);
                    continue;
                }
                int rendererBlockersBefore = scene.Blockers.Count;
                for (int submesh = 0; submesh < snapshot.submeshes.Length; submesh++)
                {
                    var materials = entry.materials;
                    var material = submesh < materials.Length ? materials[submesh] : null;
                    string rejection = CoverMaterial.Rejection(material, true);
                    CoverMaterial coverage = null;
                    if (rejection == null)
                    {
                        if (!scene.TryGetCoverMaterial(material, out coverage))
                        {
                            try { coverage = CoverMaterial.Create(material); }
                            catch (Exception exception) { rejection = "アルファ判定を準備できません: " + exception.Message; }
                            scene.StoreCoverMaterial(material, coverage);
                        }
                        if (coverage == null && rejection == null) rejection = "アルファ判定の準備に失敗した材質";
                        if (coverage != null && coverage.UsesAlpha && source.uv.Length != source.vertexCount)
                            rejection = "カットアウト判定に必要なUV0がありません";
                    }
                    if (rejection != null)
                    {
                        entry.skippedSubmeshes++;
                        diagnostics?.RecordRenderer(renderer, OcclusionDecisionStage.MaterialExcluded,
                            $"subMesh {submesh}: {rejection}");
                        report.Add(OptimizationSeverity.Info, "COVER_MATERIAL_SKIPPED", renderer.name,
                            $"subMesh {submesh} / 材質 {material?.name} / Shader {material?.shader?.name} / RenderType {material?.GetTag("RenderType", false, "")} / Queue {material?.renderQueue}: {rejection}");
                        continue;
                    }

                    var submeshIndices = snapshot.submeshes[submesh];
                    var uv = snapshot.uvs ?? (snapshot.uvs = source.uv);
                    int facing = CoverMaterial.Facing(material);
                    Func<Vector2,bool> covers = coverage.UsesAlpha ? (Func<Vector2,bool>)coverage.Covers : null;
                    for (int index = 0; index < submeshIndices.Length; index += 3)
                    {
                        var triangle = new OcclusionRayTree.Triangle(snapshot.vertices[submeshIndices[index]],
                            snapshot.vertices[submeshIndices[index + 1]], snapshot.vertices[submeshIndices[index + 2]]);
                        triangle.facing = facing;
                        if (covers != null)
                        {
                            triangle.uvA = uv[submeshIndices[index]];
                            triangle.uvB = uv[submeshIndices[index + 1]];
                            triangle.uvC = uv[submeshIndices[index + 2]];
                            triangle.covers = covers;
                        }
                        scene.Blockers.Add(triangle);
                    }
                    report.Add(OptimizationSeverity.Info, "COVER_MATERIAL_USED", renderer.name,
                        $"subMesh {submesh} / {material.name}: " +
                        (coverage.UsesAlpha ? "アルファ値を確認して衣服として判定します。" : "不透明な衣服として判定します。"));
                }
                if (rendererBlockersBefore == scene.Blockers.Count)
                    diagnostics?.RecordRenderer(renderer, OcclusionDecisionStage.MaterialExcluded,
                        "No submesh supplied supported opaque garment coverage.");
                entry.blockerTriangles = scene.Blockers.Count - rendererBlockersBefore;
            }
        }

        // 姿勢適用済みのジオメトリを1回だけベイクし、被覆検査と多視点検査の両方に使う。
        internal static OcclusionScene CapturePose(GameObject root, OptimizationConfig options,
            Dictionary<Renderer, MeshOptimizationRule> rules, OptimizationReport report, OcclusionDiagnostics diagnostics,
            CoverMaterialCache sharedMaterials = null)
        {
            if (!root || options == null) throw new ArgumentNullException();
            rules = rules ?? new Dictionary<Renderer, MeshOptimizationRule>();
            var scene = new OcclusionScene { SharedMaterials = sharedMaterials };
            try
            {
                Prepare(scene, root, options, rules, report, diagnostics, true);
                scene.Complete(options);
                return scene;
            }
            catch
            {
                scene.Dispose();
                throw;
            }
        }

        // 削除候補面にだけ被覆を評価し直す。返り値は姿勢中でも衣装に覆われ続けた面。
        internal static Dictionary<Renderer, HashSet<int>> CoveredFaces(OcclusionScene scene,
            Dictionary<Renderer, HashSet<int>> candidates)
        {
            var covered = new Dictionary<Renderer, HashSet<int>>();
            if (scene == null || candidates == null) return covered;
            foreach (var entry in scene.Targets)
            {
                if (!candidates.TryGetValue(entry.Renderer, out var faces) || faces.Count == 0) continue;
                var snapshot = entry.snapshot;
                var triangles = entry.triangles;
                int faceCount = triangles.Length / 3;
                bool tightFit = entry.rule != null && entry.rule.coverTightFit;
                var faceArray = new int[faces.Count];
                faces.CopyTo(faceArray);
                var coveredFlags = new bool[faceArray.Length];
                var verts = snapshot.vertices;
                var norms = snapshot.normals;
                var tree = scene.Tree;
                var avatarBounds = scene.AvatarBounds;
                float avatarHeight = scene.AvatarHeight;
                float maxDistance = scene.MaxDistance;
                float avatarScale = scene.AvatarScale;

                Parallel.For(0, faceArray.Length, fi =>
                {
                    int face = faceArray[fi];
                    if (face < 0 || face >= faceCount) return;
                    int index = face * 3;
                    int a = triangles[index], b = triangles[index + 1], c = triangles[index + 2];
                    var geometricNormal = OcclusionGeometry.GeometricNormal(verts[a], verts[b], verts[c]);
                    if (geometricNormal.sqrMagnitude < 0.5f) return;
                    bool sole = IsSoleFace(verts[a], verts[b], verts[c],
                        geometricNormal, norms[a], norms[b], norms[c],
                        avatarBounds, avatarHeight);
                    var coverage = EvaluateCoverage(verts[a], verts[b], verts[c],
                        norms[a], norms[b], norms[c], tree, maxDistance,
                        avatarScale, sole, false, tightFit);
                    if (coverage.Borderline)
                    {
                        var verified = EvaluateCoverage(verts[a], verts[b], verts[c],
                            norms[a], norms[b], norms[c], tree, maxDistance,
                            avatarScale, sole, true, tightFit);
                        verified.OpeningMiss |= coverage.OpeningMiss;
                        coverage = verified;
                    }
                    if (coverage.Covered) coveredFlags[fi] = true;
                });

                var stillCovered = new HashSet<int>();
                for (int fi = 0; fi < faceArray.Length; fi++)
                    if (coveredFlags[fi]) stillCovered.Add(faceArray[fi]);
                covered[entry.Renderer] = stillCovered;
            }
            return covered;
        }

        // 削除を適用した後の全形状（素体・衣装・小物・スカート含む）を作る。
        // 半透明や特殊描画は視線を遮らないため、実描画で不透明に描かれる面だけを残す。
        internal static OcclusionVisibilityProbe BuildProbe(OcclusionScene scene,
            Dictionary<Renderer, HashSet<int>> removals, OptimizationReport report)
        {
            var occluders = new List<OcclusionRayTree.Triangle>();
            if (scene == null) return new OcclusionVisibilityProbe(occluders, 1f, new Bounds());
            removals = removals ?? new Dictionary<Renderer, HashSet<int>>();
            foreach (var entry in scene.Entries)
            {
                var snapshot = entry.snapshot;
                var materials = entry.materials ?? Array.Empty<Material>();
                removals.TryGetValue(snapshot.renderer, out var removed);
                var uv = snapshot.uvs ?? Array.Empty<Vector2>();
                bool hasUvs = uv.Length == snapshot.vertices.Length;
                int faceOffset = 0;
                for (int submesh = 0; submesh < snapshot.submeshes.Length; submesh++)
                {
                    var material = submesh < materials.Length ? materials[submesh] : null;
                    var submeshIndices = snapshot.submeshes[submesh];
                    // 透明・特殊描画は奥を隠さない。描画されない面は遮蔽物にしない。
                    if (!CoverMaterial.Occludes(material))
                    {
                        faceOffset += submeshIndices.Length / 3;
                        continue;
                    }
                    int facing = CoverMaterial.Facing(material);
                    CoverMaterial coverage = null;
                    bool usable = material && CoverMaterial.Rejection(material, true) == null;
                    if (usable)
                    {
                        if (!scene.TryGetCoverMaterial(material, out coverage))
                        {
                            try { coverage = CoverMaterial.Create(material); }
                            catch (Exception exception)
                            {
                                coverage = null;
                                report?.Add(OptimizationSeverity.Info, "COVER_VIEW_ALPHA_UNREADABLE", snapshot.renderer.name,
                                    $"subMesh {submesh} / {material.name}: {exception.Message} アルファは不透明として扱います。");
                            }
                            scene.StoreCoverMaterial(material, coverage);
                        }
                    }
                    bool usesAlpha = coverage != null && coverage.UsesAlpha && hasUvs;
                    Func<Vector2,bool> covers = usesAlpha ? (Func<Vector2,bool>)coverage.Covers : null;
                    for (int index = 0; index < submeshIndices.Length; index += 3)
                    {
                        int face = faceOffset + index / 3;
                        if (removed != null && removed.Contains(face)) continue;
                        var triangle = new OcclusionRayTree.Triangle(snapshot.vertices[submeshIndices[index]],
                            snapshot.vertices[submeshIndices[index + 1]], snapshot.vertices[submeshIndices[index + 2]]);
                        triangle.facing = facing;
                        if (usesAlpha)
                        {
                            triangle.uvA = uv[submeshIndices[index]];
                            triangle.uvB = uv[submeshIndices[index + 1]];
                            triangle.uvC = uv[submeshIndices[index + 2]];
                            triangle.covers = covers;
                        }
                        occluders.Add(triangle);
                    }
                    faceOffset += submeshIndices.Length / 3;
                }
            }
            return new OcclusionVisibilityProbe(occluders, scene.AvatarScale, scene.AvatarBounds);
        }

        // 削除決定と同じ衣装三角形だけを通す視点検査。素体・小物・床に隠れている面は
        // 「衣装で隠れている」根拠にならないため、これを通らない面は復元対象にする。
        // 被覆判定と同じBVHを再利用するので、木を組み直すコストは掛からない。
        internal static OcclusionVisibilityProbe BuildGarmentProbe(OcclusionScene scene) =>
            scene == null
                ? new OcclusionVisibilityProbe(new List<OcclusionRayTree.Triangle>(), 1f, new Bounds())
                : new OcclusionVisibilityProbe(scene.Tree, scene.AvatarScale, scene.AvatarBounds);

        private static bool FaceName(string value)
        { return OptimizationNameTokens.ContainsAny(value, "face", "head", "顔"); }
        internal static bool IsSoleFace(Vector3 a, Vector3 b, Vector3 c, Vector3 geometricNormal,
            Bounds avatarBounds, float avatarHeight)
        {
            if (geometricNormal.sqrMagnitude < 0.5f || geometricNormal.y > -0.55f) return false;
            return IsSoleRegion(a, b, c, avatarBounds, avatarHeight);
        }

        private static bool IsSoleFace(Vector3 a, Vector3 b, Vector3 c, Vector3 geometricNormal,
            Vector3 na, Vector3 nb, Vector3 nc, Bounds avatarBounds, float avatarHeight)
        {
            if (geometricNormal.sqrMagnitude < 0.5f || Mathf.Abs(geometricNormal.y) < 0.55f) return false;
            if (geometricNormal.y < -0.55f) return IsSoleRegion(a, b, c, avatarBounds, avatarHeight);
            // Treat only a genuine disagreement as inverted winding. A low upward-facing surface with
            // matching vertex normals remains an ordinary face and keeps its natural view hemisphere.
            var averageNormal = na + nb + nc;
            if (averageNormal.sqrMagnitude < 0.5f || Vector3.Dot(averageNormal, geometricNormal) >= 0f ||
                averageNormal.normalized.y > -0.55f) return false;
            return IsSoleRegion(a, b, c, avatarBounds, avatarHeight);
        }

        private static bool IsSoleRegion(Vector3 a, Vector3 b, Vector3 c, Bounds avatarBounds, float avatarHeight)
        {
            if (avatarHeight <= 0f) return false;
            float centerY = (a.y + b.y + c.y) / 3f;
            return centerY <= avatarBounds.min.y + avatarHeight * 0.22f;
        }

        private static OcclusionCoverageResult EvaluateCoverage(Vector3 a, Vector3 b, Vector3 c,
            Vector3 na, Vector3 nb, Vector3 nc, OcclusionRayTree tree, float maxDistance,
            float avatarScale, bool sole, bool dense, bool tightFit)
        {
            if (sole && OcclusionGeometry.GeometricNormal(a, b, c).y > 0f)
            {
                var vertex = b; b = c; c = vertex;
                var normal = nb; nb = nc; nc = normal;
            }
            return OcclusionGeometry.Evaluate(a, b, c, na, nb, nc, tree, maxDistance,
                avatarScale, sole, dense, tightFit);
        }

        // View probeは三角形windingから照射半球を得る。足裏の逆windingを検査時だけ反転し、
        // PoseCheckedOcclusionでも靴の底側からの視線を調べられるようにする。
        internal static void OrientSoleFaceIndices(OcclusionSceneEntry entry, int face,
            Bounds avatarBounds, float avatarHeight, out int ia, out int ib, out int ic)
        {
            int offset = face * 3;
            var triangles = entry.triangles;
            ia = triangles[offset];
            ib = triangles[offset + 1];
            ic = triangles[offset + 2];
            var verts = entry.Vertices;
            var norms = entry.Normals;
            var geometricNormal = OcclusionGeometry.GeometricNormal(verts[ia], verts[ib], verts[ic]);
            if (IsSoleFace(verts[ia], verts[ib], verts[ic], geometricNormal,
                    norms[ia], norms[ib], norms[ic], avatarBounds, avatarHeight) &&
                geometricNormal.y > 0f)
            {
                int tmp = ib; ib = ic; ic = tmp;
            }
        }

        internal static int[] OrientSoleFaceForProbe(OcclusionSceneEntry entry, int face,
            Bounds avatarBounds, float avatarHeight)
        {
            if (entry == null || entry.triangles == null || entry.snapshot == null ||
                face < 0 || face * 3 + 2 >= entry.triangles.Length) return entry?.triangles;
            int offset = face * 3;
            var triangles = entry.triangles;
            OrientSoleFaceIndices(entry, face, avatarBounds, avatarHeight, out int a, out int b, out int c);
            if (b == triangles[offset + 1] && c == triangles[offset + 2]) return triangles;
            var oriented = (int[])triangles.Clone();
            oriented[offset + 1] = b;
            oriented[offset + 2] = c;
            return oriented;
        }
        internal static bool Opaque(Material material) => CoverMaterial.Rejection(material, false) == null;
        internal static OcclusionSnapshot Capture(GameObject root, Renderer renderer, bool captureUvs = false)
        {
            var source = CoreAvatarAnalyzer.MeshOf(renderer); Mesh baked = null;
            try
            {
                if (renderer is SkinnedMeshRenderer skin) { baked = new Mesh(); skin.BakeMesh(baked, false); }
                else baked = UnityEngine.Object.Instantiate(source);
                if (baked.vertexCount != source.vertexCount) throw new InvalidOperationException("判定用メッシュの頂点数が一致しません: " + renderer.name);
                if (baked.normals.Length != baked.vertexCount) baked.RecalculateNormals();
                var matrix = root.transform.worldToLocalMatrix * renderer.localToWorldMatrix;
                if (matrix.determinant <= 0) throw new InvalidOperationException("反転・ゼロScaleの隠れ面判定は対象外です: " + renderer.name);
                var normalMatrix = matrix.inverse.transpose;
                var rawVerts = baked.vertices;
                int vCount = rawVerts.Length;
                var vertices = new Vector3[vCount];
                if (vCount > 0)
                {
                    Vector3 v0 = matrix.MultiplyPoint3x4(rawVerts[0]);
                    vertices[0] = v0;
                    float minX = v0.x, minY = v0.y, minZ = v0.z;
                    float maxX = v0.x, maxY = v0.y, maxZ = v0.z;
                    for (int i = 1; i < vCount; i++)
                    {
                        Vector3 p = matrix.MultiplyPoint3x4(rawVerts[i]);
                        vertices[i] = p;
                        if (p.x < minX) minX = p.x; else if (p.x > maxX) maxX = p.x;
                        if (p.y < minY) minY = p.y; else if (p.y > maxY) maxY = p.y;
                        if (p.z < minZ) minZ = p.z; else if (p.z > maxZ) maxZ = p.z;
                    }
                    var bounds = new Bounds();
                    bounds.SetMinMax(new Vector3(minX, minY, minZ), new Vector3(maxX, maxY, maxZ));
                    var rawNorms = baked.normals;
                    var normals = new Vector3[rawNorms.Length];
                    for (int i = 0; i < rawNorms.Length; i++)
                        normals[i] = normalMatrix.MultiplyVector(rawNorms[i]).normalized;
                    var snapshot = new OcclusionSnapshot { renderer = renderer, source = source,
                        vertices = vertices,
                        normals = normals,
                        uvs = captureUvs ? source.uv : null,
                        submeshes = new int[source.subMeshCount][], bounds = bounds };
                    for (int i = 0; i < source.subMeshCount; i++)
                    {
                        if (source.GetTopology(i) != MeshTopology.Triangles) throw new InvalidOperationException("隠れ面判定は三角形メッシュのみ対応します。");
                        snapshot.submeshes[i] = source.GetTriangles(i);
                    }
                    return snapshot;
                }
                var emptyBounds = new Bounds(Vector3.zero, Vector3.zero);
                var emptySnapshot = new OcclusionSnapshot { renderer = renderer, source = source,
                    vertices = vertices,
                    normals = Array.Empty<Vector3>(),
                    uvs = captureUvs ? source.uv : null,
                    submeshes = new int[source.subMeshCount][], bounds = emptyBounds };
                for (int i = 0; i < source.subMeshCount; i++)
                {
                    if (source.GetTopology(i) != MeshTopology.Triangles) throw new InvalidOperationException("隠れ面判定は三角形メッシュのみ対応します。");
                    emptySnapshot.submeshes[i] = source.GetTriangles(i);
                }
                return emptySnapshot;
            }
            finally { if (baked) UnityEngine.Object.DestroyImmediate(baked); }
        }
        private sealed class Protection
        {
            internal bool[] head, morph;
            internal Protection(int count) {head=new bool[count];morph=new bool[count];}
        }
        private static Protection ProtectedVertices(GameObject root, OcclusionSnapshot snapshot, OptimizationConfig options, MeshOptimizationRule rule, OptimizationReport report)
        {
            var mesh=snapshot.source;var protection=new Protection(mesh.vertexCount);
            bool fixedPose=rule!=null && rule.coverUseCurrentMorphPose;
            if (rule != null && rule.coverFixedBlendShapes != null && rule.coverFixedBlendShapes.Count > 0)
                report.Add(OptimizationSeverity.Warning, "COVER_FIXED_SHAPES", snapshot.renderer.name,
                    "固定体型として保護を外したShape: " + string.Join(", ", rule.coverFixedBlendShapes) + "。頭・首と衣装による被覆判定は維持します。体型変更後は再生成してください。");
            if(fixedPose)report.Add(OptimizationSeverity.Warning,"COVER_FIXED_MORPH_POSE",snapshot.renderer.name,"現在の体型で判定します。頭・首以外の位置Shape保護を省略します。体型変更や衣装切替後は再生成してください。");
            if(options.coverProtectMorphVertices && !fixedPose)
            {
                var v=new Vector3[mesh.vertexCount];
                for(int shape=0;shape<mesh.blendShapeCount;shape++)
                {
                    if (rule != null && rule.coverFixedBlendShapes != null && rule.coverFixedBlendShapes.Contains(mesh.GetBlendShapeName(shape))) continue;
                    for(int frame=0;frame<mesh.GetBlendShapeFrameCount(shape);frame++)
                    {
                        // 法線・接線の変化は形状を移動しない。全身の陰影補正で全頂点を保護しない。
                        mesh.GetBlendShapeFrameVertices(shape,frame,v,null,null);
                        for(int i=0;i<v.Length;i++)if(OcclusionGeometry.PositionChanges(v[i]))protection.morph[i]=true;
                    }
                }
            }
            if(snapshot.renderer is SkinnedMeshRenderer skin)
            {
                var animator=root.GetComponent<Animator>();
                var head=animator && animator.avatar && animator.avatar.isHuman ? animator.GetBoneTransform(HumanBodyBones.Head):null;
                if(!head)
                {
                    for(int index=0;index<protection.head.Length;index++)protection.head[index]=true;
                    report.Add(OptimizationSeverity.Warning,"COVER_HEAD_UNRESOLVED",skin.name,"HumanoidのHeadを確定できないため全頂点を保護しました。アバタールートのAnimatorを確認してください。");
                    return protection;
                }
                var neck=animator.GetBoneTransform(HumanBodyBones.Neck);var bones=skin.bones;
                // 5本以上の影響も全て調べる。Unity所有の読み取り用配列はDisposeしない。
                var counts=mesh.GetBonesPerVertex();var weights=mesh.GetAllBoneWeights();
                if(counts.Any(x=>x>4))report.Add(OptimizationSeverity.Warning,"COVER_HIGH_WEIGHT_COUNT",skin.name,"5本以上の影響も含めて頭部を判定しました。ただし通常メッシュ編集・VRM出力の4ウェイト制限は別に残っています。");
                if(counts.Length!=mesh.vertexCount)
                {
                    for(int index=0;index<protection.head.Length;index++)protection.head[index]=true;
                    report.Add(OptimizationSeverity.Warning,"COVER_SKIN_INVALID",skin.name,$"頂点別ボーン数が不正なため全頂点を保護しました。");return protection;
                }
                var guardedBones=bones.Select(b=> !b || b==head || b==neck || b.IsChildOf(head)).ToArray();
                int invalid=OcclusionGeometry.ProtectSkinVertices(counts.ToArray(),weights.ToArray(),guardedBones,protection.head);
                if(invalid>0)report.Add(OptimizationSeverity.Warning,"COVER_SKIN_INVALID",skin.name,$"不正なSkinの頂点{invalid:N0}個を保護しました。");
            }
            report.Add(OptimizationSeverity.Info,"COVER_VERTEX_PROTECTION",snapshot.renderer.name,
                $"頂点{mesh.vertexCount:N0} / 頭・首・不明Skin {protection.head.Count(x=>x):N0} / 位置Shape {protection.morph.Count(x=>x):N0}（重複あり）。法線・接線のみのShapeは保護対象外です。");
            return protection;
        }
        internal static bool Covered(Vector3 a, Vector3 b, Vector3 c, Vector3 n, OcclusionRayTree tree, float distance) => OcclusionGeometry.Covered(a,b,c,n,n,n,tree,distance);
        internal static void ProtectBoundary(int[] triangles, HashSet<int> removed, int rings)
        {
            for (int ring = 0; ring < rings; ring++)
            {
                var boundaryVertices = new HashSet<int>();
                for (int f = 0; f < triangles.Length / 3; f++) if (!removed.Contains(f))
                { boundaryVertices.Add(triangles[f * 3]); boundaryVertices.Add(triangles[f * 3 + 1]); boundaryVertices.Add(triangles[f * 3 + 2]); }
                removed.RemoveWhere(f => boundaryVertices.Contains(triangles[f * 3]) || boundaryVertices.Contains(triangles[f * 3 + 1]) || boundaryVertices.Contains(triangles[f * 3 + 2]));
            }
        }
    }
}
