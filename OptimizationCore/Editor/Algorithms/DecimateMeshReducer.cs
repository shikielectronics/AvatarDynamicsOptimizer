using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using UnityEngine;
using SHIKI.AvatarOptimization.Decimation;

namespace SHIKI.AvatarOptimization
{
    /// <summary>Blender Collapseと同種の辺収縮。Blenderの実装や同一結果を再現するものではない。</summary>
    internal static class DecimateMeshReducer
    {
        internal static bool Selected(OptimizationConfig options, string rendererId) =>
            (options.decimateDisabledRendererIds == null || !options.decimateDisabledRendererIds.Contains(rendererId)) &&
            (!options.decimateSelectedOnly || (options.decimateRendererIds != null && options.decimateRendererIds.Contains(rendererId)));
        internal static bool Protected(GameObject avatar, Renderer renderer, MeshOptimizationRule rule, bool explicitlySelected, OptimizationConfig options = null)
        {
            // Facial protection is vertex-scoped. Explicit Keep rules remain the only
            // whole-renderer exclusion; Auto and Reduce both allow the rest to simplify.
            return MeshProtectionPolicy.ShouldKeepWholeMesh(options, rule);
        }
        internal static void ValidateRatio(float ratio)
        {
            if (float.IsNaN(ratio) || float.IsInfinity(ratio) || ratio < 0.01f || ratio > 1)
                throw new ArgumentOutOfRangeException(nameof(ratio), "デシメートの残存比率は0.01〜1にしてください。");
        }
        internal static int Target(long triangles, float ratio)
        {
            ValidateRatio(ratio);
            if (triangles < 0 || triangles > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(triangles));
            return triangles == 0 ? 0 : Math.Max(1, (int)Math.Ceiling(triangles * (double)ratio));
        }
        internal static float Ratio(OptimizationConfig options, MeshOptimizationRule rule)
        {
            float ratio = rule != null && rule.useCustomDecimateRatio ? rule.decimateRatio : options.decimateRatio;
            ValidateRatio(ratio);
            return ratio;
        }

        internal static string UnsupportedReason(Mesh source, Renderer renderer)
        {
            if (!source) return "The source mesh is missing.";
            if (!source.isReadable) return "The source mesh is not readable.";
            if (ReductionBoneWeightUtility.HasMoreThanFourInfluences(source))
                return "The source mesh has more than four bone influences on at least one vertex.";
            for (int submesh = 0; submesh < source.subMeshCount; submesh++)
                if (source.GetTopology(submesh) != MeshTopology.Triangles)
                    return "The in-house engine supports triangle submeshes only.";
            return ReductionBoneWeightUtility.InvalidWeightedBoneReason(source,
                renderer as SkinnedMeshRenderer);
        }

        internal static DecimationResult RunEngine(Mesh source, Renderer renderer, int target,
            bool preserveSeams, bool[] vertexLocks,
            CancellationToken cancellationToken = default(CancellationToken),
            DecimationQualityMode qualityMode = DecimationQualityMode.Fast)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var engineOptions = new DecimationOptions
            {
                VertexLocks = vertexLocks,
                EnableSmartLink = true,
                SeamSafeCollapse = preserveSeams,
                QualityMode = qualityMode
            };
            if (!preserveSeams)
            {
                engineOptions.BoundaryPenalty = 0f;
                engineOptions.BoundaryPlaneWeight = 0f;
            }
            return DecimationEngine.Decimate(source, renderer as SkinnedMeshRenderer,
                target, engineOptions, cancellationToken);
        }

        internal static Mesh Reduce(GameObject avatar, Renderer renderer, Mesh source,
            OptimizationConfig options, MeshOptimizationRule rule, OptimizationReport report,
            int? plannedTargetTriangles = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            float ratio = Ratio(options, rule);
            long before = CoreMeshUtility.CountTriangles(source);
            if (plannedTargetTriangles.HasValue && plannedTargetTriangles.Value < 0)
                throw new ArgumentOutOfRangeException(nameof(plannedTargetTriangles));
            bool fixedRule = rule != null && rule.useTargetTriangles;
            if (!options.reducePolygons || !options.decimatePolygons ||
                (ratio == 1 && !plannedTargetTriangles.HasValue && !fixedRule) || before <= 1)
            {
                report.Add(OptimizationSeverity.Info, "DECIMATE_SKIPPED", renderer ? renderer.name : source.name,
                    $"削減ON={options.reducePolygons}, デシメートON={options.decimatePolygons}, 残存比率={ratio:F3}, 入力={before}面。比率1は削減しません。");
                return source;
            }
            string unsupportedReason = UnsupportedReason(source, renderer);
            if (unsupportedReason != null)
            {
                report.Add(OptimizationSeverity.Warning, "DECIMATE_UNSUPPORTED", renderer.name, unsupportedReason);
                return source;
            }
            report.Add(OptimizationSeverity.Info, "DECIMATE_INPUT", renderer.name,
                $"入力{before}面、残存比率{ratio:F3}、境界・UV保護={options.decimatePreserveSeams}、外観評価={options.appearanceAwareReduction}。");
            int target = plannedTargetTriangles.HasValue
                ? (int)Math.Max(1, Math.Min(before, (long)plannedTargetTriangles.Value))
                : fixedRule
                    ? (int)Math.Max(1L, Math.Min(before, (long)rule.targetTriangles))
                    : Target(before, ratio);
            if (target >= before)
            {
                report.Add(OptimizationSeverity.Info, "DECIMATE_TARGET_UNCHANGED", renderer.name,
                    $"The planned target ({target}) is at or above the current count ({before}); the source mesh is retained.");
                return source;
            }
            bool[] vertexLocks = ReductionRegionProtection.BuildVertexLocks(avatar, renderer, source);
            if (options.appearanceAwareReduction)
            {
                cancellationToken.ThrowIfCancellationRequested();
                report.Add(OptimizationSeverity.Info, "DECIMATE_GUARDED", renderer.name,
                    "Appearance mode runs the in-house engine to the planned target and reports quality-check failures without reverting the candidate.");
                return AppearanceMeshReducer.Reduce(avatar, renderer, source, target, options.appearance, report,
                    options.decimatePreserveSeams, vertexLocks);
            }
            DecimationResult reduction = RunEngine(source, renderer, target,
                options.decimatePreserveSeams, vertexLocks, cancellationToken);
            Mesh candidate = reduction.Mesh;
            try
            {
                long after = CoreMeshUtility.CountTriangles(candidate);
                bool compatible = Compatible(source, candidate, out string reason);
                if (!compatible)
                {
                    report.Add(OptimizationSeverity.Warning, "DECIMATE_CANDIDATE_REJECTED", renderer.name,
                        $"入力{before} → 候補{after}面。{reason} 元メッシュを保持します。");
                    return source;
                }

                if (after <= 0)
                {
                    report.Add(OptimizationSeverity.Warning, "DECIMATE_NO_COLLAPSE", renderer.name,
                        $"入力{before} → 候補{after}面。辺収縮で面が減っていません。境界・UV・表情頂点保護={options.decimatePreserveSeams}。");
                    return source;
                }

                if (after >= before)
                    report.Add(OptimizationSeverity.Warning, "DECIMATE_NO_COLLAPSE", renderer.name,
                        $"The engine retained a generated copy at {after} triangles because no valid collapse was found for this topology and lock set.");

                candidate.name = source.name + "_Decimate";
                candidate.RecalculateBounds();
                if (after > target)
                {
                    DecimationDiagnostics diagnostics = reduction.Diagnostics;
                    report.Add(OptimizationSeverity.Warning, "DECIMATE_TARGET_LIMIT", renderer.name,
                        $"The in-house engine reached {after} triangles for a target of {target}. Locked vertices={(vertexLocks == null ? 0 : vertexLocks.Count(value => value))}; rejected flips={diagnostics.RejectedFlip}, normal checks={diagnostics.RejectedNormalDot}, slivers={diagnostics.RejectedSliver}, no placement={diagnostics.RejectedNoPlacement}, deferred={diagnostics.DeferredOverRemaining}.");
                }
                report.Add(OptimizationSeverity.Info, "DECIMATE_REDUCED", renderer.name,
                    $"{before} → {after}面（内蔵QEM / 指定比率{ratio:F3} / 目標{target} / {elapsed.ElapsedMilliseconds}ms）。生成コピーの輪郭・UV・関節・表情を確認してください。");
                var result = candidate; candidate = null; return result;
            }
            finally { if (candidate) UnityEngine.Object.DestroyImmediate(candidate); }
        }

        /// <summary>Production batch options shared by rendering-free callers such as previews.</summary>
        internal static DecimationOptions CreateBatchOptions(OptimizationConfig options, bool[] vertexLocks)
        {
            var decOpts = new DecimationOptions
            {
                EnableSmartLink = true,
                SeamSafeCollapse = options.decimatePreserveSeams,
                LockBoundaryVertices = false,
                QualityMode = options.decimationQualityMode,
                VertexLocks = vertexLocks
            };
            if (!options.decimatePreserveSeams)
            {
                decOpts.BoundaryPenalty = 0f;
                decOpts.BoundaryPlaneWeight = 0f;
            }
            return decOpts;
        }

        internal static Dictionary<Renderer, Mesh> ReduceBatch(GameObject avatar,
            IReadOnlyList<(Renderer renderer, Mesh source, MeshOptimizationRule rule, int? plannedTarget)> items,
            OptimizationConfig options, OptimizationReport report,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var results = new Dictionary<Renderer, Mesh>();
            if (items == null || items.Count == 0) return results;

            var batchItems = new List<(Renderer renderer, Mesh source, float ratio, long before, int target, bool[] vertexLocks)>();
            var batchRequests = new List<DecimationBatchRequest>();

            for (int i = 0; i < items.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (renderer, source, rule, plannedTarget) = items[i];
                float ratio = Ratio(options, rule);
                long before = CoreMeshUtility.CountTriangles(source);
                if (plannedTarget.HasValue && plannedTarget.Value < 0)
                    throw new ArgumentOutOfRangeException(nameof(plannedTarget));
                bool fixedRule = rule != null && rule.useTargetTriangles;
                if (!options.reducePolygons || !options.decimatePolygons ||
                    (ratio == 1 && !plannedTarget.HasValue && !fixedRule) || before <= 1)
                {
                    report.Add(OptimizationSeverity.Info, "DECIMATE_SKIPPED", renderer ? renderer.name : source.name,
                        $"削減ON={options.reducePolygons}, デシメートON={options.decimatePolygons}, 残存比率={ratio:F3}, 入力={before}面。比率1は削減しません。");
                    results[renderer] = source;
                    continue;
                }
                string unsupportedReason = UnsupportedReason(source, renderer);
                if (unsupportedReason != null)
                {
                    report.Add(OptimizationSeverity.Warning, "DECIMATE_UNSUPPORTED", renderer.name, unsupportedReason);
                    results[renderer] = source;
                    continue;
                }
                report.Add(OptimizationSeverity.Info, "DECIMATE_INPUT", renderer.name,
                    $"入力{before}面、残存比率{ratio:F3}、境界・UV・保護={options.decimatePreserveSeams}、外観評価={options.appearanceAwareReduction}。");
                int target = plannedTarget.HasValue
                    ? (int)Math.Max(1, Math.Min(before, (long)plannedTarget.Value))
                    : fixedRule
                        ? (int)Math.Max(1L, Math.Min(before, (long)rule.targetTriangles))
                        : Target(before, ratio);
                if (target >= before)
                {
                    report.Add(OptimizationSeverity.Info, "DECIMATE_TARGET_UNCHANGED", renderer.name,
                        $"The planned target ({target}) is at or above the current count ({before}); the source mesh is retained.");
                    results[renderer] = source;
                    continue;
                }
                bool[] vertexLocks = ReductionRegionProtection.BuildVertexLocks(avatar, renderer, source);
                if (options.appearanceAwareReduction)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    report.Add(OptimizationSeverity.Info, "DECIMATE_GUARDED", renderer.name,
                        "Appearance mode runs the in-house engine to the planned target and reports quality-check failures without reverting the candidate.");
                    results[renderer] = AppearanceMeshReducer.Reduce(avatar, renderer, source, target, options.appearance, report,
                        options.decimatePreserveSeams, vertexLocks);
                    continue;
                }
                var decOpts = CreateBatchOptions(options, vertexLocks);
                batchItems.Add((renderer, source, ratio, before, target, vertexLocks));
                batchRequests.Add(new DecimationBatchRequest(source, renderer as SkinnedMeshRenderer, target, decOpts));
            }

            if (batchRequests.Count == 0) return results;

            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            DecimationResult[] reductions = DecimationEngine.DecimateBatch(batchRequests, cancellationToken);
            elapsed.Stop();

            for (int i = 0; i < batchItems.Count; i++)
            {
                var (renderer, source, ratio, before, target, vertexLocks) = batchItems[i];
                DecimationResult reduction = reductions[i];
                Mesh candidate = reduction.Mesh;
                try
                {
                    long after = CoreMeshUtility.CountTriangles(candidate);
                    bool compatible = Compatible(source, candidate, out string reason);
                    if (!compatible)
                    {
                        report.Add(OptimizationSeverity.Warning, "DECIMATE_CANDIDATE_REJECTED", renderer.name,
                            $"入力{before} → 候補{after}面。{reason} 元メッシュを保持します。");
                        results[renderer] = source;
                        continue;
                    }
                    if (after <= 0)
                    {
                        report.Add(OptimizationSeverity.Warning, "DECIMATE_NO_COLLAPSE", renderer.name,
                            $"入力{before} → 候補{after}面。辺収縮で面が減っていません。境界・UV・表情頂点保護={options.decimatePreserveSeams}。");
                        results[renderer] = source;
                        continue;
                    }
                    if (after >= before)
                        report.Add(OptimizationSeverity.Warning, "DECIMATE_NO_COLLAPSE", renderer.name,
                            $"The engine retained a generated copy at {after} triangles because no valid collapse was found for this topology and lock set.");

                    candidate.name = source.name + "_Decimate";
                    candidate.RecalculateBounds();
                    if (after > target)
                    {
                        DecimationDiagnostics diagnostics = reduction.Diagnostics;
                        report.Add(OptimizationSeverity.Warning, "DECIMATE_TARGET_LIMIT", renderer.name,
                            $"The in-house engine reached {after} triangles for a target of {target}. Locked vertices={(vertexLocks == null ? 0 : vertexLocks.Count(value => value))}; rejected flips={diagnostics.RejectedFlip}, normal checks={diagnostics.RejectedNormalDot}, slivers={diagnostics.RejectedSliver}, no placement={diagnostics.RejectedNoPlacement}, deferred={diagnostics.DeferredOverRemaining}.");
                    }
                    report.Add(OptimizationSeverity.Info, "DECIMATE_REDUCED", renderer.name,
                        $"{before} → {after}面（内蔵QEM並列 / 指定比率{ratio:F3} / 目標{target} / {elapsed.ElapsedMilliseconds}ms）。生成コピーの輪郭・UV・関節・表情を確認してください。");
                    results[renderer] = candidate;
                    candidate = null;
                }
                finally { if (candidate) UnityEngine.Object.DestroyImmediate(candidate); }
            }
            return results;
        }
        internal static bool Compatible(Mesh source, Mesh candidate, out string reason)
        {
            reason = "";
            if (source.subMeshCount != candidate.subMeshCount) { reason = "サブメッシュ数が変化。"; return false; }
            if (source.blendShapeCount != candidate.blendShapeCount) { reason = "ブレンドシェイプ数が変化。"; return false; }
            if (!source.bindposes.SequenceEqual(candidate.bindposes)) { reason = "バインドポーズが変化。"; return false; }
            if (source.boneWeights.Length > 0 && candidate.boneWeights.Length != candidate.vertexCount) { reason = "頂点とウェイトの数が不一致。"; return false; }
            for (int s = 0; s < source.subMeshCount; s++)
                if (source.GetIndexCount(s) > 0 && candidate.GetIndexCount(s) == 0) { reason = $"サブメッシュ{s}の面が消失。"; return false; }
            for (int s = 0; s < source.blendShapeCount; s++)
            {
                if (source.GetBlendShapeName(s) != candidate.GetBlendShapeName(s) || source.GetBlendShapeFrameCount(s) != candidate.GetBlendShapeFrameCount(s)) { reason = $"Shape{s}の名前・フレーム数が変化。"; return false; }
                for (int f = 0; f < source.GetBlendShapeFrameCount(s); f++)
                    if (source.GetBlendShapeFrameWeight(s, f) != candidate.GetBlendShapeFrameWeight(s, f)) { reason = $"Shape{s}のフレーム重みが変化。"; return false; }
            }
            return true;
        }
    }
}
