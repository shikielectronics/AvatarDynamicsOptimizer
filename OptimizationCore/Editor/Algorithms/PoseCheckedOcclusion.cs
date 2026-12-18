using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    internal sealed class OccludedFaceAnalysis
    {
        internal readonly Dictionary<Renderer, HashSet<int>> RemovedFaces;
        internal readonly Dictionary<Renderer, HashSet<int>> ProtectedFaces;
        internal readonly OcclusionDiagnostics Diagnostics;
        internal readonly OcclusionVisibilityMeasurement Measurement;

        internal OccludedFaceAnalysis(Dictionary<Renderer, HashSet<int>> removedFaces,
            Dictionary<Renderer, HashSet<int>> protectedFaces, OcclusionDiagnostics diagnostics = null,
            OcclusionVisibilityMeasurement measurement = null)
        {
            RemovedFaces = removedFaces ?? new Dictionary<Renderer, HashSet<int>>();
            ProtectedFaces = protectedFaces ?? new Dictionary<Renderer, HashSet<int>>();
            Diagnostics = diagnostics;
            Measurement = measurement;
        }
    }

    // 1状態ごとの再検証結果。Optimizationの報告と検証ハーネスが同じ数字を読む。
    internal sealed class OcclusionVisibilityResult
    {
        internal readonly string State;
        internal readonly Dictionary<Renderer, HashSet<int>> ViewExposed = new Dictionary<Renderer, HashSet<int>>();
        internal readonly Dictionary<Renderer, HashSet<int>> CoverageUncovered = new Dictionary<Renderer, HashSet<int>>();
        internal bool Applied;
        internal string Reason;
        internal int CandidateFaces;
        internal int RaysTested;
        // 衣装基準では抜けるが、素体や小物が視線を塞いで実描画では見えない面数(診断用)。
        internal int BodyOnlyShieldedFaces;
        internal int ViewExposedFaces => ViewExposed.Values.Sum(x => x.Count);
        internal int CoverageUncoveredFaces => CoverageUncovered.Values.Sum(x => x.Count);

        internal OcclusionVisibilityResult(string state) { State = state; }
    }

    internal sealed class OcclusionVisibilityMeasurement
    {
        internal readonly List<OcclusionVisibilityResult> Results = new List<OcclusionVisibilityResult>();
        internal bool ProbeAvailable = true;
        internal int PoseStates;
        internal int Passes;
        internal List<string> Garments = new List<string>();
        internal int ViewExposedFaces => Results.Sum(x => x.ViewExposedFaces);
        internal int CoverageUncoveredFaces => Results.Sum(x => x.CoverageUncoveredFaces);
        internal int RaysTested => Results.Sum(x => x.RaysTested);
    }

    internal static class PoseCheckedOcclusion
    {
        private const int MaxValidationPasses = 4;

        private struct DeferredPreview
        {
            internal Vector3[] vertices;
            internal int[] triangles;
            internal HashSet<int> removed;
            internal HashSet<int> shapeProtected;
        }

        internal static Dictionary<Renderer, HashSet<int>> Analyze(GameObject root, OptimizationConfig options,
            Dictionary<Renderer, MeshOptimizationRule> rules, OptimizationReport report)
        {
            return AnalyzeDetailed(root, options, rules, report).RemovedFaces;
        }

        // 削除決定 → 全姿勢での可視性検証 → 復元 → 決定を作り直し、未検証面が無くなるまで繰り返す。
        // 検証が通った面だけを最終候補として返し、報告・プレビュー・診断はその最終状態で作る。
        internal static OccludedFaceAnalysis AnalyzeDetailed(GameObject root, OptimizationConfig options,
            Dictionary<Renderer, MeshOptimizationRule> rules, OptimizationReport report,
            Action<Vector3[], int[], HashSet<int>, HashSet<int>> preview = null,
            OcclusionDiagnostics diagnostics = null)
        {
            // 成功した被覆マテリアルだけをこの解析の間だけ共有し、外れ値の失敗は各sceneに残す。
            using (var sharedMaterials = new CoverMaterialCache())
                return AnalyzeDetailed(root, options, rules, report, preview, diagnostics, sharedMaterials);
        }

        private static OccludedFaceAnalysis AnalyzeDetailed(GameObject root, OptimizationConfig options,
            Dictionary<Renderer, MeshOptimizationRule> rules, OptimizationReport report,
            Action<Vector3[], int[], HashSet<int>, HashSet<int>> preview,
            OcclusionDiagnostics diagnostics, CoverMaterialCache sharedMaterials)
        {
            var protectedFaces = new Dictionary<Renderer, HashSet<int>>();
            List<DeferredPreview> previewFrames = preview == null ? null : new List<DeferredPreview>();
            Action<Vector3[], int[], HashSet<int>, HashSet<int>> deferPreview = preview == null ? null :
                (vertices, triangles, removed, shapeProtected) =>
                    previewFrames.Add(new DeferredPreview
                    {
                        vertices = vertices,
                        triangles = triangles,
                        removed = removed,
                        shapeProtected = shapeProtected
                    });
            var keep = new Dictionary<Renderer, HashSet<int>>();

            if (!options.checkCoveredFacesInPoses)
            {
                var plain = OccludedFaceRemover.Analyze(root, options, rules, report, deferPreview, protectedFaces,
                    diagnostics, keep, sharedMaterials);
                ReportDiagnostics(root, report, diagnostics);
                FlushPreview(preview, previewFrames);
                return new OccludedFaceAnalysis(plain, protectedFaces, diagnostics);
            }

            var animator = root.GetComponent<Animator>();
            if (!animator || !animator.avatar || !animator.avatar.isValid || !animator.avatar.isHuman)
            {
                return WithoutValidation(root, options, rules, report, preview, previewFrames, deferPreview,
                    protectedFaces, diagnostics, keep, "COVER_POSES_UNAVAILABLE",
                    "Humanoid姿勢を検証できないため、このモードでは隠れ面の自動削除をすべて保持しました。",
                    "Humanoid姿勢を検証できないため候補を保持", sharedMaterials);
            }

            var poseSet = OcclusionPoseSet.Create(root, animator);
            if (poseSet.States.Count <= 1)
            {
                return WithoutValidation(root, options, rules, report, preview, previewFrames, deferPreview,
                    protectedFaces, diagnostics, keep, "COVER_POSES_UNAVAILABLE",
                    "検証可能なHumanoid骨がありません。未検証の削除を避けるため候補を保持しました。",
                    "検証可能なHumanoid骨がないため候補を保持", sharedMaterials);
            }

            var measurement = new OcclusionVisibilityMeasurement { PoseStates = poseSet.States.Count };
            var verified = new Dictionary<Renderer, HashSet<int>>();
            var scratch = new OptimizationReport();
            Dictionary<Renderer, HashSet<int>> result =
                OccludedFaceRemover.Analyze(root, options, rules, scratch, null, null, null, keep, sharedMaterials);
            int before = result.Values.Sum(v => v.Count);
            int restoredByView = 0, coverLostKept = 0, passes = 0;
            var cachedScenes = new OcclusionScene[poseSet.States.Count];
            try
            {
                try
                {
                    while (passes < MaxValidationPasses)
                    {
                        var pending = PendingFaces(result, verified);
                        if (pending.Count == 0) break;
                        passes++;
                        measurement.Passes = passes;
                        var passResult = Measure(root, options, rules, poseSet, pending, result, null,
                            "隠れ面を全姿勢で多視点検証", passes, sharedMaterials, cachedScenes,
                            skipAlreadyExposed: true);
                        MergeMeasurement(measurement, passResult);
                        int views = 0, coverage = 0;
                        // 可視面はこの場で候補から外し、keepへ移す。復元は候補を減らすだけなので
                        // 残った面の可視性を悪化させない。
                        if (ApplyMeasurement(passResult, result, protectedFaces, keep, verified,
                                diagnostics, ref views, ref coverage) == 0) break;
                        restoredByView += views;
                        coverLostKept += coverage;
                    }
                }
                catch (OperationCanceledException)
                {
                    poseSet.Restore();
                    EditorUtility.ClearProgressBar();
                    throw;
                }
                catch (Exception error)
                {
                    // 検証自体が壊れたときは削除を全保留に変換し、変換失敗にはしない。
                    poseSet.Restore();
                    EditorUtility.ClearProgressBar();
                    report.Add(OptimizationSeverity.Warning, "COVER_POSE_VALIDATION_FAILED", root.name,
                        "姿勢・視点検証でエラーが出たため、削除候補をすべて保持しました: " + error.Message);
                    RestoreAllCandidates(result, protectedFaces, diagnostics, "検証エラーのため候補を保持");
                    FlushPreview(preview, previewFrames);
                    return new OccludedFaceAnalysis(result, protectedFaces, diagnostics, measurement);
                }
                finally
                {
                    poseSet.Restore();
                    EditorUtility.ClearProgressBar();
                }

                // 報告・プレビュー・診断は最終的な保持集合で作る。
                result = OccludedFaceRemover.Analyze(root, options, rules, report, deferPreview, protectedFaces,
                    diagnostics, keep, sharedMaterials);
                // 再計算で新たに候補へ戻った面(開口リングや島の判定が変わり得る)を検証し直す。
                int extraViews = 0, extraCoverage = 0;
                try
                {
                    for (int refine = 0; refine < 2; refine++)
                    {
                        var unmeasured = PendingFaces(result, verified);
                        if (unmeasured.Count == 0) break;
                        passes++;
                        measurement.Passes = passes;
                        var extra = Measure(root, options, rules, poseSet, unmeasured, result, diagnostics,
                            "隠れ面を全姿勢で多視点検証", passes, sharedMaterials, cachedScenes,
                            skipAlreadyExposed: true);
                        MergeMeasurement(measurement, extra);
                        if (ApplyMeasurement(extra, result, protectedFaces, keep, verified, diagnostics,
                                ref extraViews, ref extraCoverage) == 0) break;
                        restoredByView += extraViews;
                        coverLostKept += extraCoverage;
                        extraViews = 0; extraCoverage = 0;
                    }
                }
                finally
                {
                    poseSet.Restore();
                    EditorUtility.ClearProgressBar();
                }
            }
            finally
            {
                for (int i = 0; i < cachedScenes.Length; i++)
                {
                    cachedScenes[i]?.Dispose();
                    cachedScenes[i] = null;
                }
            }
            // 検証していない面を1枚も残さないための最終関門。
            int unverified = DropUnverified(result, verified, protectedFaces, keep, diagnostics);
            if (unverified > 0)
                report.Add(OptimizationSeverity.Warning, "COVER_POSE_UNVERIFIED", root.name,
                    $"姿勢・視点検証を完了できなかった{unverified:N0}面を保持しました（検証{passes}回 / 上限{MaxValidationPasses + 2}回）。");

            int after = result.Values.Sum(v => v.Count);
            report.Add(OptimizationSeverity.Info, "COVER_POSE_VALIDATION", root.name,
                $"{measurement.PoseStates}状態（立位を含む）で{before:N0}面を検証し、視点で見える{restoredByView:N0}面を復元しました。" +
                $"衣装から離れた{coverLostKept:N0}面は全視点で隠れているため削除を維持します。検証後の候補は{after:N0}面です。");
            report.Add(OptimizationSeverity.Info, "COVER_POSE_INTERSECTION", root.name,
                $"基準姿勢の{before:N0}面から、全姿勢で可視にならなかった{after:N0}面だけを残しました（再検証{passes}回 / 視線{measurement.RaysTested:N0}本）。");
            if (!measurement.ProbeAvailable)
                report.Add(OptimizationSeverity.Warning, "COVER_VIEW_PROBE_UNAVAILABLE", root.name,
                    "視線を遮るジオメトリを構築できなかったため、検証できた面だけを削除候補に残しました。");
            if (measurement.Garments.Count > 0)
                report.Add(OptimizationSeverity.Info, "COVER_GARMENTS", root.name,
                    "遮蔽に使った衣装: " + string.Join(" / ", measurement.Garments.ToArray()));
            foreach (var state in measurement.Results)
            {
                if (state.ViewExposedFaces == 0 && state.CoverageUncoveredFaces == 0) continue;
                report.Add(OptimizationSeverity.Info, "COVER_VIEW_STATE", root.name,
                    $"{state.State}: 衣装が視線を塞がない{state.ViewExposedFaces:N0}面" +
                    $"（うち素体や小物だけで隠れる{state.BodyOnlyShieldedFaces:N0}面） / " +
                    $"衣装から離れたが拡大検査で見えなかった{state.CoverageUncoveredFaces:N0}面。");
                if (state.CandidateFaces > 1 && state.ViewExposedFaces * 2 >= state.CandidateFaces)
                    report.Add(OptimizationSeverity.Warning, "COVER_VIEW_STATE_MASS_EXPOSURE", root.name,
                        $"{state.State} で削除候補の半数以上が可視になりました。この姿勢で開く・消える衣装が隠れ面の根拠になっています。" +
                        "該当する衣装を常に着せる設定にするか、この姿勢の検証を外すと削除数を戻せます。");
            }
            ReportDiagnostics(root, report, diagnostics);
            FlushPreview(preview, previewFrames);
            return new OccludedFaceAnalysis(result, protectedFaces, diagnostics, measurement);
        }

        private static OccludedFaceAnalysis WithoutValidation(GameObject root, OptimizationConfig options,
            Dictionary<Renderer, MeshOptimizationRule> rules, OptimizationReport report,
            Action<Vector3[], int[], HashSet<int>, HashSet<int>> preview, List<DeferredPreview> previewFrames,
            Action<Vector3[], int[], HashSet<int>, HashSet<int>> deferPreview,
            Dictionary<Renderer, HashSet<int>> protectedFaces, OcclusionDiagnostics diagnostics,
            Dictionary<Renderer, HashSet<int>> keep, string code, string message, string reason,
            CoverMaterialCache sharedMaterials)
        {
            var result = OccludedFaceRemover.Analyze(root, options, rules, report, deferPreview, protectedFaces,
                diagnostics, keep, sharedMaterials);
            RestoreAllCandidates(result, protectedFaces, diagnostics, reason);
            report.Add(OptimizationSeverity.Warning, code, root.name, message);
            ReportDiagnostics(root, report, diagnostics);
            FlushPreview(preview, previewFrames);
            return new OccludedFaceAnalysis(result, protectedFaces, diagnostics);
        }

        // Optimizerの検証パスと検証ハーネスが呼ぶ唯一の可視性測定。同じ姿勢集合・同じ視線検査・
        // 同じ衣装三角形集合を使うため、ハーネスの「可視だった削除面」は検証パスの判定と一致する。
        // 返す数字:
        //   ViewExposed       ... その姿勢で衣装が視線を1本も塞げない面。復元する(不合格基準)。
        //   CoverageUncovered ... 衣装は視線を塞ぐが coverMaxDistance より離れた面。削除を維持し診断に出す。
        internal static OcclusionVisibilityMeasurement Measure(GameObject root, OptimizationConfig options,
            Dictionary<Renderer, MeshOptimizationRule> rules, OcclusionPoseSet poseSet,
            Dictionary<Renderer, HashSet<int>> candidates, Dictionary<Renderer, HashSet<int>> removals,
            OcclusionDiagnostics diagnostics, string progressTitle, int pass = 1,
            CoverMaterialCache sharedMaterials = null, OcclusionScene[] cachedScenes = null,
            bool skipAlreadyExposed = false)
        {
            var measurement = new OcclusionVisibilityMeasurement();
            if (root == null || options == null || poseSet == null || candidates == null) return measurement;
            measurement.PoseStates = poseSet.States.Count;
            var activeCandidates = skipAlreadyExposed ? CloneCandidateSets(candidates) : candidates;
            for (int index = 0; index < poseSet.States.Count; index++)
            {
                if (skipAlreadyExposed && CountTotalFaces(activeCandidates) == 0) break;
                var poseResult = MeasurePose(root, options, rules, poseSet, activeCandidates, removals, diagnostics,
                    progressTitle, pass, sharedMaterials, measurement, index,
                    cachedScenes: cachedScenes);
                if (skipAlreadyExposed && poseResult != null && poseResult.ViewExposed.Count > 0)
                {
                    foreach (var pair in poseResult.ViewExposed)
                    {
                        if (activeCandidates.TryGetValue(pair.Key, out var set))
                            set.ExceptWith(pair.Value);
                    }
                }
            }
            poseSet.Restore();
            return measurement;
        }

        private static Dictionary<Renderer, HashSet<int>> CloneCandidateSets(Dictionary<Renderer, HashSet<int>> source)
        {
            var copy = new Dictionary<Renderer, HashSet<int>>(source.Count);
            foreach (var pair in source)
                if (pair.Value != null && pair.Value.Count > 0)
                    copy[pair.Key] = new HashSet<int>(pair.Value);
            return copy;
        }

        private static int CountTotalFaces(Dictionary<Renderer, HashSet<int>> sets)
        {
            int total = 0;
            foreach (var pair in sets) total += pair.Value.Count;
            return total;
        }



        private static OcclusionVisibilityResult MeasurePose(GameObject root, OptimizationConfig options,
            Dictionary<Renderer, MeshOptimizationRule> rules, OcclusionPoseSet poseSet,
            Dictionary<Renderer, HashSet<int>> candidates, Dictionary<Renderer, HashSet<int>> removals,
            OcclusionDiagnostics diagnostics, string progressTitle, int pass,
            CoverMaterialCache sharedMaterials, OcclusionVisibilityMeasurement measurement, int index,
            bool showProgress = true, CancellationToken token = default, OcclusionScene[] cachedScenes = null)
        {
            if (token.IsCancellationRequested) throw new OperationCanceledException(token);
                var state = poseSet.States[index];
                var result = new OcclusionVisibilityResult(state.Name);
                measurement.Results.Add(result);
                if (showProgress && EditorUtility.DisplayCancelableProgressBar(progressTitle,
                        $"{state.Name} {index + 1}/{poseSet.States.Count}{(pass > 1 ? " pass " + pass : string.Empty)}",
                        poseSet.States.Count == 0 ? 1f : (float)index / poseSet.States.Count))
                    throw new OperationCanceledException("隠れ面の姿勢検証を中止しました。");
                var scratch = new OptimizationReport();
                bool ownedScene = false;
                OcclusionScene scene = cachedScenes != null && index >= 0 && index < cachedScenes.Length
                    ? cachedScenes[index]
                    : null;
                try
                {
                    if (scene == null)
                    {
                        poseSet.Apply(state);
                        scene = OccludedFaceRemover.CapturePose(root, options, rules, scratch, null, sharedMaterials);
                        if (scratch.HasErrors) throw new InvalidOperationException("姿勢別の隠れ面解析に失敗しました: " + state.Name);
                        if (cachedScenes != null && index >= 0 && index < cachedScenes.Length)
                            cachedScenes[index] = scene;
                        else
                            ownedScene = true;
                    }
                    result.CandidateFaces = candidates.Values.Sum(x => x.Count);
                    if (measurement.Garments.Count == 0) measurement.Garments = scene.Garments();
                    var covered = OccludedFaceRemover.CoveredFaces(scene, candidates);
                    var garmentProbe = OccludedFaceRemover.BuildGarmentProbe(scene);
                    if (!garmentProbe.Available) measurement.ProbeAvailable = false;
                    OcclusionVisibilityProbe probe = null;
                    int totalRaysTested = 0;
                    foreach (var pair in candidates)
                    {
                        if (pair.Value.Count == 0) continue;
                        if (!scene.TryGet(pair.Key, out var entry))
                        {
                            // ベイクできないため観測不能。削除しない側で扱う。
                            result.ViewExposed[pair.Key] = new HashSet<int>(pair.Value);
                            continue;
                        }
                        covered.TryGetValue(pair.Key, out var stillCovered);
                        var viewExposed = new HashSet<int>();
                        var uncovered = new HashSet<int>();
                        // 立位は削除判定そのものを引き締めるので全面を検査する。その他の姿勢は
                        // 衣装が近傍に無くなった面だけを再検査する(無意味な復元を減らす)。
                        bool restState = index == 0 && state.Name == "rest";
                        var faceList = new int[pair.Value.Count];
                        pair.Value.CopyTo(faceList);
                        int faceCount = faceList.Length;
                        var exposedFlags = new bool[faceCount];
                        var uncoveredFlags = new bool[faceCount];
                        var nearGarmentFlags = new bool[faceCount];
                        var escapedSamples = new int[faceCount];
                        var escapedRays = new int[faceCount];
                        var iaArr = new int[faceCount];
                        var ibArr = new int[faceCount];
                        var icArr = new int[faceCount];
                        int garmentRaysSum = 0;

                        Parallel.For(0, faceCount,
                            () => 0,
                            (fi, loopState, localRays) =>
                            {
                                if ((fi & 255) == 0 && token.IsCancellationRequested)
                                    token.ThrowIfCancellationRequested();
                                int face = faceList[fi];
                                bool nearGarment = stillCovered != null && stillCovered.Contains(face);
                                nearGarmentFlags[fi] = nearGarment;
                                if (!restState && nearGarment) return localRays;
                                OccludedFaceRemover.OrientSoleFaceIndices(entry, face, scene.AvatarBounds,
                                    scene.AvatarHeight, out int ia, out int ib, out int ic);
                                iaArr[fi] = ia; ibArr[fi] = ib; icArr[fi] = ic;
                                int escapedSample = -1, escapedRay = -1;
                                bool escaped = !garmentProbe.Available;
                                if (!escaped)
                                {
                                    escaped = garmentProbe.ExposedIndices(entry.Vertices, ia, ib, ic, entry.Normals,
                                        false, out escapedSample, out escapedRay, out int r1);
                                    localRays += r1;
                                }
                                if (!escaped && !nearGarment)
                                {
                                    if (!garmentProbe.Available)
                                    {
                                        escaped = true;
                                    }
                                    else
                                    {
                                        escaped = garmentProbe.ExposedIndices(entry.Vertices,
                                            ia, ib, ic, entry.Normals, true, out escapedSample, out escapedRay, out int r2);
                                        localRays += r2;
                                    }
                                    if (!escaped)
                                    {
                                        uncoveredFlags[fi] = true;
                                        return localRays;
                                    }
                                }
                                if (escaped)
                                {
                                    exposedFlags[fi] = true;
                                    escapedSamples[fi] = escapedSample;
                                    escapedRays[fi] = escapedRay;
                                }
                                return localRays;
                            },
                            localRays => Interlocked.Add(ref garmentRaysSum, localRays));

                        totalRaysTested += garmentRaysSum;
                        bool anyExposed = false;
                        for (int fi = 0; fi < faceCount; fi++)
                            if (exposedFlags[fi]) { anyExposed = true; break; }

                        if (anyExposed && diagnostics != null)
                        {
                            if (probe == null)
                            {
                                probe = OccludedFaceRemover.BuildProbe(scene, removals ?? candidates, scratch);
                                if (!probe.Available) measurement.ProbeAvailable = false;
                            }
                            if (probe.Available)
                            {
                                int bodyShielded = 0;
                                int probeRaysSum = 0;
                                Parallel.For(0, faceCount,
                                    () => (shielded: 0, rays: 0),
                                    (fi, loopState, acc) =>
                                    {
                                        if (!exposedFlags[fi]) return acc;
                                        bool pExp = probe.ExposedIndices(entry.Vertices, iaArr[fi], ibArr[fi], icArr[fi],
                                            entry.Normals, false, out _, out _, out int r);
                                        acc.rays += r;
                                        if (!pExp) acc.shielded++;
                                        return acc;
                                    },
                                    acc =>
                                    {
                                        Interlocked.Add(ref bodyShielded, acc.shielded);
                                        Interlocked.Add(ref probeRaysSum, acc.rays);
                                    });
                                result.BodyOnlyShieldedFaces += bodyShielded;
                                totalRaysTested += probeRaysSum;
                            }
                        }

                        for (int fi = 0; fi < faceCount; fi++)
                        {
                            int face = faceList[fi];
                            if (uncoveredFlags[fi])
                            {
                                uncovered.Add(face);
                                continue;
                            }
                            if (!exposedFlags[fi]) continue;
                            viewExposed.Add(face);
                            diagnostics?.RecordFace(pair.Key, face, OcclusionDecisionStage.ViewExposure,
                                escapedSamples[fi], escapedRays[fi], OcclusionMissKind.NoGeometry,
                                state.Name + (nearGarmentFlags[fi]
                                    ? ": 衣装の近くだが視線を抜ける方向がある"
                                    : ": この姿勢で衣装が視線を塞いでいない"));
                        }
                        if (viewExposed.Count > 0) result.ViewExposed[pair.Key] = viewExposed;
                        if (uncovered.Count > 0) result.CoverageUncovered[pair.Key] = uncovered;
                    }
                    result.RaysTested = totalRaysTested;
                    result.Applied = true;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception error)
                {
                    result.Applied = false;
                    result.Reason = error.Message;
                }
                finally
                {
                    if (ownedScene) scene?.Dispose();
                }
            return result;
        }



        // Cooperative, cancellable orchestration around the exact same analysis calls used by
        // AnalyzeDetailed. Unity capture/apply stays on the main thread; the pump decides how
        // much work one editor tick may perform.
        internal sealed class AnalysisStage : IDisposable
        {
            private enum Purpose { Plain, PlainNoValidation, Initial, Final }
            private enum Mode { RunAnalysis, StartPass, MeasurePass, StartRefine, MeasureRefine, Finish, Done }

            private readonly GameObject root;
            private readonly OptimizationConfig options;
            private readonly Dictionary<Renderer, MeshOptimizationRule> rules;
            private readonly OptimizationReport report;
            private readonly Action<Vector3[], int[], HashSet<int>, HashSet<int>> preview;
            private readonly OcclusionDiagnostics diagnostics;
            private readonly CoverMaterialCache sharedMaterials;
            private readonly CancellationToken token;
            private readonly List<DeferredPreview> previewFrames;
            private readonly Action<Vector3[], int[], HashSet<int>, HashSet<int>> deferPreview;
            private readonly Dictionary<Renderer, HashSet<int>> protectedFaces =
                new Dictionary<Renderer, HashSet<int>>();
            private readonly Dictionary<Renderer, HashSet<int>> keep = new Dictionary<Renderer, HashSet<int>>();
            private readonly Dictionary<Renderer, HashSet<int>> verified = new Dictionary<Renderer, HashSet<int>>();

            private IEnumerator<bool> analysis;
            private OccludedFaceRemover.OcclusionAnalysisState analysisState;
            private Purpose purpose;
            private Mode mode;
            private Dictionary<Renderer, HashSet<int>> result;
            private OcclusionVisibilityMeasurement measurement;
            private OcclusionVisibilityMeasurement pass;
            private Dictionary<Renderer, HashSet<int>> passCandidates;
            private OcclusionPoseSet poseSet;
            private int passes;
            private int poseIndex;
            private int refine;
            private int before;
            private int restoredByView;
            private int coverLostKept;
            private string noValidationCode;
            private string noValidationMessage;
            private string noValidationReason;
            private bool disposed;
            private bool done;
            private OccludedFaceAnalysis completed;

            internal AnalysisStage(GameObject root, OptimizationConfig options,
                Dictionary<Renderer, MeshOptimizationRule> rules, OptimizationReport report,
                Action<Vector3[], int[], HashSet<int>, HashSet<int>> preview,
                OcclusionDiagnostics diagnostics, CancellationToken token)
            {
                this.root = root;
                this.options = options;
                this.rules = rules ?? new Dictionary<Renderer, MeshOptimizationRule>();
                this.report = report;
                this.preview = preview;
                this.diagnostics = diagnostics;
                this.token = token;
                sharedMaterials = new CoverMaterialCache();
                previewFrames = preview == null ? null : new List<DeferredPreview>();
                deferPreview = preview == null ? null :
                    (vertices, triangles, removed, shapeProtected) =>
                        previewFrames.Add(new DeferredPreview
                        {
                            vertices = vertices,
                            triangles = triangles,
                            removed = removed,
                            shapeProtected = shapeProtected
                        });

                if (!options.checkCoveredFacesInPoses)
                {
                    BeginAnalysis(Purpose.Plain, report, deferPreview, protectedFaces, diagnostics, keep);
                    return;
                }

                var animator = root ? root.GetComponent<Animator>() : null;
                if (!animator || !animator.avatar || !animator.avatar.isValid || !animator.avatar.isHuman)
                {
                    noValidationCode = "COVER_POSES_UNAVAILABLE";
                    noValidationMessage = "Humanoid姿勢を検証できないため、このモードでは隠れ面の自動削除をすべて保持しました。";
                    noValidationReason = "Humanoid姿勢を検証できないため候補を保持";
                    BeginAnalysis(Purpose.PlainNoValidation, report, deferPreview, protectedFaces, diagnostics, keep);
                    return;
                }

                poseSet = OcclusionPoseSet.Create(root, animator);
                if (poseSet.States.Count <= 1)
                {
                    noValidationCode = "COVER_POSES_UNAVAILABLE";
                    noValidationMessage = "検証可能なHumanoid骨がありません。未検証の削除を避けるため候補を保持しました。";
                    noValidationReason = "検証可能なHumanoid骨がないため候補を保持";
                    BeginAnalysis(Purpose.PlainNoValidation, report, deferPreview, protectedFaces, diagnostics, keep);
                    return;
                }

                measurement = new OcclusionVisibilityMeasurement { PoseStates = poseSet.States.Count };
                BeginAnalysis(Purpose.Initial, new OptimizationReport(), null, null, null, keep);
            }

            internal bool IsCompleted => done;
            internal OccludedFaceAnalysis Result => completed;

            private void BeginAnalysis(Purpose next, OptimizationReport targetReport,
                Action<Vector3[], int[], HashSet<int>, HashSet<int>> targetPreview,
                Dictionary<Renderer, HashSet<int>> targetProtected, OcclusionDiagnostics targetDiagnostics,
                Dictionary<Renderer, HashSet<int>> targetKeep)
            {
                purpose = next;
                analysisState = new OccludedFaceRemover.OcclusionAnalysisState();
                analysis = OccludedFaceRemover.AnalyzeStaged(root, options, rules, targetReport,
                    targetPreview, targetProtected, targetDiagnostics, targetKeep, sharedMaterials,
                    false, token, false, analysisState).GetEnumerator();
                mode = Mode.RunAnalysis;
            }

            internal bool Advance(double budgetMilliseconds)
            {
                if (disposed) return true;
                if (done) return true;
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                long budgetTicks = Math.Max(1L, (long)(budgetMilliseconds / 1000.0 *
                    System.Diagnostics.Stopwatch.Frequency));
                while (!done)
                {
                    if (analysis != null)
                    {
                        if (analysis.MoveNext()) { }
                        else
                        {
                            analysis.Dispose();
                            analysis = null;
                            OnAnalysisCompleted();
                        }
                    }
                    else
                    {
                        Step();
                    }
                    if (System.Diagnostics.Stopwatch.GetTimestamp() - started >= budgetTicks) break;
                }
                return done;
            }

            private void Step()
            {
                switch (mode)
                {
                    case Mode.StartPass:
                        if (passes >= MaxValidationPasses || PendingFaces(result, verified).Count == 0)
                        {
                            BeginFinal();
                            break;
                        }
                        passes++;
                        measurement.Passes = passes;
                        passCandidates = PendingFaces(result, verified);
                        pass = new OcclusionVisibilityMeasurement();
                        poseIndex = 0;
                        mode = Mode.MeasurePass;
                        break;
                    case Mode.MeasurePass:
                        if (poseIndex < poseSet.States.Count)
                        {
                            if (!MeasureOnePose()) return;
                            poseIndex++;
                            break;
                        }
                        FinishPass(StartRefine: false);
                        break;
                    case Mode.StartRefine:
                        if (refine >= 2)
                        {
                            Finish();
                            break;
                        }
                        if (PendingFaces(result, verified).Count == 0)
                        {
                            Finish();
                            break;
                        }
                        passes++;
                        measurement.Passes = passes;
                        passCandidates = PendingFaces(result, verified);
                        pass = new OcclusionVisibilityMeasurement();
                        poseIndex = 0;
                        mode = Mode.MeasureRefine;
                        break;
                    case Mode.MeasureRefine:
                        if (poseIndex < poseSet.States.Count)
                        {
                            if (!MeasureOnePose()) return;
                            poseIndex++;
                            break;
                        }
                        FinishRefinePass();
                        break;
                    case Mode.Finish:
                        Finish();
                        break;
                }
            }

            private bool MeasureOnePose()
            {
                try
                {
                    MeasurePose(root, options, rules, poseSet, passCandidates, result, diagnostics,
                        string.Empty, passes, sharedMaterials, pass, poseIndex, false, token);
                    return true;
                }
                catch (OperationCanceledException)
                {
                    poseSet?.Restore();
                    throw;
                }
                catch (Exception error)
                {
                    FinishValidationError(error);
                    return false;
                }
            }

            private void FinishPass(bool StartRefine)
            {
                poseSet.Restore();
                MergeMeasurement(measurement, pass);
                int views = 0, coverage = 0;
                int applied = ApplyMeasurement(pass, result, protectedFaces, keep, verified,
                    diagnostics, ref views, ref coverage);
                restoredByView += views;
                coverLostKept += coverage;
                pass = null;
                if (StartRefine || applied == 0)
                    BeginFinal();
                else
                    mode = Mode.StartPass;
            }

            private void FinishRefinePass()
            {
                poseSet.Restore();
                MergeMeasurement(measurement, pass);
                int views = 0, coverage = 0;
                int applied = ApplyMeasurement(pass, result, protectedFaces, keep, verified,
                    diagnostics, ref views, ref coverage);
                restoredByView += views;
                coverLostKept += coverage;
                pass = null;
                if (applied == 0)
                {
                    Finish();
                    return;
                }
                refine++;
                mode = Mode.StartRefine;
            }

            private void BeginFinal()
            {
                BeginAnalysis(Purpose.Final, report, deferPreview, protectedFaces, diagnostics, keep);
            }

            private void OnAnalysisCompleted()
            {
                switch (purpose)
                {
                    case Purpose.Plain:
                        ReportDiagnostics(root, report, diagnostics);
                        FlushPreview(preview, previewFrames);
                        completed = new OccludedFaceAnalysis(analysisState.Result, protectedFaces, diagnostics);
                        done = true;
                        mode = Mode.Done;
                        return;
                    case Purpose.PlainNoValidation:
                        RestoreAllCandidates(analysisState.Result, protectedFaces, diagnostics, noValidationReason);
                        report.Add(OptimizationSeverity.Warning, noValidationCode, root.name, noValidationMessage);
                        ReportDiagnostics(root, report, diagnostics);
                        FlushPreview(preview, previewFrames);
                        completed = new OccludedFaceAnalysis(analysisState.Result, protectedFaces, diagnostics);
                        done = true;
                        mode = Mode.Done;
                        return;
                    case Purpose.Initial:
                        result = analysisState.Result;
                        before = result.Values.Sum(v => v.Count);
                        mode = Mode.StartPass;
                        return;
                    case Purpose.Final:
                        result = analysisState.Result;
                        refine = 0;
                        mode = Mode.StartRefine;
                        return;
                }
            }

            private void FinishValidationError(Exception error)
            {
                poseSet?.Restore();
                report.Add(OptimizationSeverity.Warning, "COVER_POSE_VALIDATION_FAILED", root.name,
                    "姿勢・視点検証でエラーが出たため、削除候補をすべて保持しました: " + error.Message);
                RestoreAllCandidates(result, protectedFaces, diagnostics, "検証エラーのため候補を保持");
                FlushPreview(preview, previewFrames);
                completed = new OccludedFaceAnalysis(result, protectedFaces, diagnostics, measurement);
                done = true;
                mode = Mode.Done;
            }

            private void Finish()
            {
                poseSet?.Restore();
                int unverified = DropUnverified(result, verified, protectedFaces, keep, diagnostics);
                if (unverified > 0)
                    report.Add(OptimizationSeverity.Warning, "COVER_POSE_UNVERIFIED", root.name,
                        $"姿勢・視点検証を完了できなかった{unverified:N0}面を保持しました（検証{passes}回 / 上限{MaxValidationPasses + 2}回）。");
                int after = result.Values.Sum(v => v.Count);
                report.Add(OptimizationSeverity.Info, "COVER_POSE_VALIDATION", root.name,
                    $"{measurement.PoseStates}状態（立位を含む）で{before:N0}面を検証し、視点で見える{restoredByView:N0}面を復元しました。" +
                    $"衣装から離れた{coverLostKept:N0}面は全視点で隠れているため削除を維持します。検証後の候補は{after:N0}面です。");
                report.Add(OptimizationSeverity.Info, "COVER_POSE_INTERSECTION", root.name,
                    $"基準姿勢の{before:N0}面から、全姿勢で可視にならなかった{after:N0}面だけを残しました（再検証{passes}回 / 視線{measurement.RaysTested:N0}本）。");
                if (!measurement.ProbeAvailable)
                    report.Add(OptimizationSeverity.Warning, "COVER_VIEW_PROBE_UNAVAILABLE", root.name,
                        "視線を遮るジオメトリを構築できなかったため、検証できた面だけを削除候補に残しました。");
                if (measurement.Garments.Count > 0)
                    report.Add(OptimizationSeverity.Info, "COVER_GARMENTS", root.name,
                        "遮蔽に使った衣装: " + string.Join(" / ", measurement.Garments.ToArray()));
                foreach (var state in measurement.Results)
                {
                    if (state.ViewExposedFaces == 0 && state.CoverageUncoveredFaces == 0) continue;
                    report.Add(OptimizationSeverity.Info, "COVER_VIEW_STATE", root.name,
                        $"{state.State}: 衣装が視線を塞がない{state.ViewExposedFaces:N0}面" +
                        $"（うち素体や小物だけで隠れる{state.BodyOnlyShieldedFaces:N0}面） / " +
                        $"衣装から離れたが拡大検査で見えなかった{state.CoverageUncoveredFaces:N0}面。");
                    if (state.CandidateFaces > 1 && state.ViewExposedFaces * 2 >= state.CandidateFaces)
                        report.Add(OptimizationSeverity.Warning, "COVER_VIEW_STATE_MASS_EXPOSURE", root.name,
                            $"{state.State} で削除候補の半数以上が可視になりました。この姿勢で開く・消える衣装が隠れ面の根拠になっています。" +
                            "該当する衣装を常に着せる設定にするか、この姿勢の検証を外すと削除数を戻せます。");
                }
                ReportDiagnostics(root, report, diagnostics);
                FlushPreview(preview, previewFrames);
                completed = new OccludedFaceAnalysis(result, protectedFaces, diagnostics, measurement);
                done = true;
                mode = Mode.Done;
            }

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                analysis?.Dispose();
                analysis = null;
                if (!done) poseSet?.Restore();
                poseSet = null;
                sharedMaterials?.Dispose();
            }
        }

        private static Dictionary<Renderer, HashSet<int>> PendingFaces(Dictionary<Renderer, HashSet<int>> result,
            Dictionary<Renderer, HashSet<int>> verified)
        {
            var pending = new Dictionary<Renderer, HashSet<int>>();
            foreach (var pair in result)
            {
                if (pair.Value.Count == 0) continue;
                verified.TryGetValue(pair.Key, out var done);
                var faces = done == null ? new HashSet<int>(pair.Value)
                    : pair.Value.Where(face => !done.Contains(face)).ToHashSet();
                if (faces.Count > 0) pending[pair.Key] = faces;
            }
            return pending;
        }

        private static int ApplyMeasurement(OcclusionVisibilityMeasurement measurement,
            Dictionary<Renderer, HashSet<int>> result, Dictionary<Renderer, HashSet<int>> protectedFaces,
            Dictionary<Renderer, HashSet<int>> keep, Dictionary<Renderer, HashSet<int>> verified,
            OcclusionDiagnostics diagnostics, ref int views, ref int coverage)
        {
            int restored = 0;
            bool allStatesMeasured = measurement.Results.Count > 0 && measurement.Results.All(x => x.Applied);
            foreach (var pair in result)
            {
                if (!keep.TryGetValue(pair.Key, out var kept)) keep[pair.Key] = kept = new HashSet<int>();
                if (!verified.TryGetValue(pair.Key, out var safe)) verified[pair.Key] = safe = new HashSet<int>();
                if (!protectedFaces.TryGetValue(pair.Key, out var protectedSet))
                    protectedFaces[pair.Key] = protectedSet = new HashSet<int>();
                foreach (int face in pair.Value.ToArray())
                {
                    bool exposedByView = false, uncovered = false;
                    string state = null;
                    foreach (var item in measurement.Results)
                    {
                        if (!item.Applied) continue;
                        if (!exposedByView && item.ViewExposed.TryGetValue(pair.Key, out var exposed) &&
                            exposed.Contains(face)) { exposedByView = true; state = item.State; }
                        if (!uncovered && item.CoverageUncovered.TryGetValue(pair.Key, out var lost) &&
                            lost.Contains(face)) uncovered = true;
                        if (exposedByView && uncovered) break;
                    }
                    // 復元判断は「その姿勢で衣装が視線を塞いでいるか」だけ。衣装が離れても
                    // 拡大検査まで通る面は削除を維持する(被覆距離だけの変化で削除数を減らさない)。
                    // uncovered は診断用の件数として coverage に数える。
                    if (uncovered) coverage++;
                    if (!exposedByView)
                    {
                        if (allStatesMeasured) safe.Add(face);
                        continue;
                    }
                    if (!pair.Value.Remove(face)) continue;
                    kept.Add(face);
                    protectedSet.Add(face);
                    restored++;
                    views++;
                    diagnostics?.RecordFace(pair.Key, face, OcclusionDecisionStage.ViewExposure,
                        detail: (state ?? measurement.Results.FirstOrDefault(x => x.Applied)?.State ?? "unknown") +
                            ": その姿勢で衣装が視線を塞いでいない");
                }
            }
            return restored;
        }

        private static int DropUnverified(Dictionary<Renderer, HashSet<int>> result,
            Dictionary<Renderer, HashSet<int>> verified, Dictionary<Renderer, HashSet<int>> protectedFaces,
            Dictionary<Renderer, HashSet<int>> keep, OcclusionDiagnostics diagnostics)
        {
            int dropped = 0;
            foreach (var pair in result)
            {
                if (pair.Value.Count == 0) continue;
                verified.TryGetValue(pair.Key, out var safe);
                if (!protectedFaces.TryGetValue(pair.Key, out var protectedSet))
                    protectedFaces[pair.Key] = protectedSet = new HashSet<int>();
                if (!keep.TryGetValue(pair.Key, out var kept)) keep[pair.Key] = kept = new HashSet<int>();
                foreach (int face in pair.Value.ToArray())
                {
                    if (safe != null && safe.Contains(face)) continue;
                    pair.Value.Remove(face);
                    protectedSet.Add(face);
                    kept.Add(face);
                    dropped++;
                    diagnostics?.RecordFace(pair.Key, face, OcclusionDecisionStage.PoseVisible,
                        detail: "姿勢・視点検証を完了できなかったため保持");
                }
            }
            return dropped;
        }

        private static void MergeMeasurement(OcclusionVisibilityMeasurement target, OcclusionVisibilityMeasurement added)
        {
            target.ProbeAvailable &= added.ProbeAvailable;
            target.PoseStates = Math.Max(target.PoseStates, added.PoseStates);
            if (target.Garments.Count == 0) target.Garments = new List<string>(added.Garments);
            foreach (var state in added.Results) target.Results.Add(state);
        }

        private static void RestoreAllCandidates(Dictionary<Renderer, HashSet<int>> result,
            Dictionary<Renderer, HashSet<int>> protectedFaces, OcclusionDiagnostics diagnostics, string reason)
        {
            foreach (var pair in result)
            {
                if (!protectedFaces.TryGetValue(pair.Key, out var protectedSet))
                    protectedFaces[pair.Key] = protectedSet = new HashSet<int>();
                foreach (int face in pair.Value)
                {
                    protectedSet.Add(face);
                    diagnostics?.RecordFace(pair.Key, face, OcclusionDecisionStage.PoseVisible, detail: reason);
                }
                pair.Value.Clear();
            }
        }

        private static void FlushPreview(Action<Vector3[], int[], HashSet<int>, HashSet<int>> preview,
            List<DeferredPreview> previewFrames)
        {
            if (preview == null || previewFrames == null) return;
            foreach (var frame in previewFrames)
                preview(frame.vertices, frame.triangles, frame.removed, frame.shapeProtected);
        }

        private static void ReportDiagnostics(GameObject root, OptimizationReport report, OcclusionDiagnostics diagnostics)
        {
            if (diagnostics != null)
                report.Add(OptimizationSeverity.Info, "COVER_DIAGNOSTIC_STAGES", root.name,
                    "隠れ面の判定段階別件数: " + diagnostics.Summary());
        }
    }
}
