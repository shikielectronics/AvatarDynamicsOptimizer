using System;
using System.Linq;
using UnityEditor;
using UnityEngine;
using SHIKI.AvatarOptimization.Decimation;
namespace SHIKI.AvatarOptimization
{
    internal static class AppearanceMeshReducer
    {
        internal static void Validate(AppearanceReductionConfig s)
        {
            if (s == null || new[] { s.maxSurfaceError, s.maxDeformationError, s.maxUvError, s.maxNormalAngle }.Any(v => float.IsNaN(v) || float.IsInfinity(v) || v <= 0) ||
                s.maxNormalAngle > 90 || s.samplesPerMesh < 64 || s.samplesPerMesh > 16384)
                throw new ArgumentException("外観評価の許容差は有限の正数、法線角度は90度以下、評価点数は64〜16384にしてください。");
        }
        internal static bool FaceProtected(GameObject avatar, Renderer renderer)
        {
            // Retained as a facial-feature classifier for diagnostics. It must never
            // be used to exclude an entire renderer from reduction.
            if (!renderer) return false;
            string name = renderer.name.ToLowerInvariant();
            var mesh = CoreAvatarAnalyzer.MeshOf(renderer);
            return OptimizationNameTokens.ContainsAny(name, "face", "頭", "head") ||
                   ReductionRegionProtection.HasFaceExpressionShapes(mesh);
        }
        internal static bool Protected(GameObject avatar, Renderer renderer, MeshOptimizationRule rule, OptimizationConfig options = null)
        {
            // Auto protects facial regions through per-vertex locks, while all other
            // meshes remain eligible. Only an explicit Keep protects a whole renderer.
            return MeshProtectionPolicy.ShouldKeepWholeMesh(options, rule);
        }
        internal static float Importance(Renderer r)
        {
            return r ? DecimateTargetPlanner.EstimateErrorImportance(CoreAvatarAnalyzer.MeshOf(r)) : 1f;
        }
        internal static int[] Allocate(long[] counts, bool[] keep, float[] importance, int target)
        {
            if (counts.Length != keep.Length || counts.Length != importance.Length) throw new ArgumentException("配列長が一致しません。");
            if (counts.Any(n => n < 0 || n > int.MaxValue) || importance.Any(v => v <= 0 || float.IsNaN(v) || float.IsInfinity(v))) throw new ArgumentException("面数と重要度が不正です。");
            long fixedCount = counts.Where((n, i) => keep[i]).Sum();
            double room = Math.Max(0, target - fixedCount), lo = 0, hi = importance.Length == 0 ? 1 : 1.0 / importance.Min();
            for (int step = 0; step < 48; step++)
            {
                double mid = (lo + hi) / 2;
                double used = counts.Select((n, i) => keep[i] ? 0 : n * Math.Min(1, mid * importance[i])).Sum();
                if (used <= room) lo = mid; else hi = mid;
            }
            return counts.Select((n, i) => keep[i] ? (int)n : Math.Min((int)n, Math.Max(n > 0 ? 1 : 0, (int)Math.Floor(n * Math.Min(1, lo * importance[i]))))).ToArray();
        }
        internal static Mesh Reduce(GameObject avatar, Renderer renderer, Mesh source, int target,
            AppearanceReductionConfig settings, OptimizationReport report, bool preserveBorders = true,
            bool[] vertexLocks = null)
        {
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            Validate(settings);
            long count = CoreMeshUtility.CountTriangles(source);
            if (target < 1) target = 1;
            if (count <= target) return source;
            string unsupportedReason = DecimateMeshReducer.UnsupportedReason(source, renderer);
            if (unsupportedReason != null)
            {
                report.Add(OptimizationSeverity.Warning, "APPEARANCE_UNSUPPORTED", renderer.name, unsupportedReason);
                return source;
            }
            if (renderer != null && renderer.transform.localToWorldMatrix.determinant <= 0f)
            {
                report.Add(OptimizationSeverity.Warning, "APPEARANCE_NEGATIVE_SCALE", renderer.name,
                    "The renderer transform is reflected or degenerate; appearance reduction is skipped.");
                return source;
            }
            // Skin-palette validity (null/missing weighted bone slots, bind-pose mismatch) is
            // enforced by DecimateMeshReducer.UnsupportedReason above, which the planner shares,
            // so a renderer is never silently skipped after it was planned.
            bool canEvaluateAppearance = true;
            AppearanceMeshCheck check = null;
            if (canEvaluateAppearance)
            {
                try { check = new AppearanceMeshCheck(avatar, renderer, source, settings); }
                catch (Exception exception)
                {
                    canEvaluateAppearance = false;
                    report.Add(OptimizationSeverity.Warning, "APPEARANCE_CHECK_SKIPPED", renderer.name,
                        "Appearance evaluation could not be prepared; polygon reduction continues to honor the planned target. " + exception.Message);
                }
            }
            if (vertexLocks == null)
                vertexLocks = ReductionRegionProtection.BuildVertexLocks(avatar, renderer, source);
            Mesh candidate = null;
            try
            {
                if (EditorUtility.DisplayCancelableProgressBar("外観を評価してポリゴン削減", renderer.name + " 候補1/1", 0f))
                    throw new OperationCanceledException("外観評価を中止しました。");
                DecimationResult reduction = DecimateMeshReducer.RunEngine(source, renderer, target,
                    preserveBorders, vertexLocks);
                candidate = reduction.Mesh;
                bool compatible = DecimateMeshReducer.Compatible(source, candidate, out var reason);
                long nextCount = CoreMeshUtility.CountTriangles(candidate);
                if (!compatible || nextCount <= 0)
                {
                    report.Add(OptimizationSeverity.Warning, compatible ? "APPEARANCE_KEPT" : "MESH_CONTRACT_REJECTED", renderer.name,
                        compatible
                            ? $"削減前{count}面、候補{nextCount}面。有効な辺収縮がなく、元メッシュを保持しました。"
                            : reason);
                    return source;
                }

                if (nextCount >= count)
                    report.Add(OptimizationSeverity.Warning, "APPEARANCE_NO_COLLAPSE", renderer.name,
                        $"The engine retained a generated copy at {nextCount} triangles because no valid collapse was found for this topology and lock set.");

                if (check != null)
                {
                    try
                    {
                        var appearanceResult = check.Evaluate(candidate);
                        if (!appearanceResult.accepted)
                            report.Add(OptimizationSeverity.Warning, "APPEARANCE_CHECK_EXCEEDED", renderer.name,
                                $"The candidate exceeded the appearance limits ({appearanceResult}); the planned target is still applied.");
                    }
                    catch (Exception exception)
                    {
                        report.Add(OptimizationSeverity.Warning, "APPEARANCE_CHECK_FAILED", renderer.name,
                            "Appearance evaluation failed; the reduced candidate is retained to honor the planned target. " + exception.Message);
                    }
                }
                candidate.name = source.name + "_Appearance";
                candidate.RecalculateBounds();
                if (nextCount > target)
                {
                    DecimationDiagnostics diagnostics = reduction.Diagnostics;
                    report.Add(OptimizationSeverity.Warning, "APPEARANCE_TARGET_LIMIT", renderer.name,
                        $"The in-house engine reached {nextCount} triangles for a target of {target}. Locked vertices={(vertexLocks == null ? 0 : vertexLocks.Count(value => value))}; rejected flips={diagnostics.RejectedFlip}, normal checks={diagnostics.RejectedNormalDot}, slivers={diagnostics.RejectedSliver}, no placement={diagnostics.RejectedNoPlacement}, deferred={diagnostics.DeferredOverRemaining}.");
                }
                report.Add(OptimizationSeverity.Info, "APPEARANCE_REDUCED", renderer.name,
                    $"{count} -> {nextCount} triangles (in-house QEM / target {target} / {elapsed.ElapsedMilliseconds} ms; appearance check {(canEvaluateAppearance ? "ran" : "was skipped")}).");
                var output = candidate; candidate = null; return output;
            }
            finally { EditorUtility.ClearProgressBar(); if (candidate) UnityEngine.Object.DestroyImmediate(candidate); }
        }
    }
}
