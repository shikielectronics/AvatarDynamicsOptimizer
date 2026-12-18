using System;
using System.Collections.Generic;
using System.Linq;
using SHIKI.AvatarOptimization.Algorithms;
using SHIKI.AvatarOptimization.Decimation;
using SHIKI.AvatarOptimization.Safety;
using Unity.Collections;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Pipeline.Passes
{
    public static class DefaultOptimizationPasses
    {
        public static IOptimizationPass[] Create(OptimizationConfig config)
        {
            var passes = new List<IOptimizationPass>
            {
                new HiddenObjectPrunePass(),
                new BlendShapeOptimizePass(),
                new OccludedFaceRemovalPass(),
                new MeshDecimationPass(),
                new SkinnedMeshMergePass(),
                new SkinPaletteTrimPass(),
                new BoneMergePass(),
                new OrphanArmaturePrunerPass(),
                new PhysBoneOptimizePass(),
                new TextureResizePass()
            };
            // Phase 4+ passes are opt-in so the legacy pass list and behaviour are unchanged.
            if (config != null && config.optimizeAnimators) passes.Add(new AnimatorOptimizePass());
            if (config != null && config.optimizeMaterials) passes.Add(new MaterialOptimizePass());
            if (config != null && config.optimizeTextures) passes.Add(new TextureOptimizePass());
            return passes.ToArray();
        }
    }

    internal sealed class HiddenObjectPrunePass : IOptimizationPass
    {
        public string Name => "HiddenObjectPrune";
        public bool ShouldExecute(OptimizationContext context) => context.Config.removeHiddenObjects;

        public void Execute(OptimizationContext context)
        {
            var root = context.WorkingRoot;
            var toDestroy = new List<GameObject>();
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
            {
                if (!t || t == root.transform) continue;
                var go = t.gameObject;
                if (go.activeSelf) continue;
                if (context.ReferenceGraph.IsProtected(go, ProtectionScope.GameObjectActive))
                    continue;
                toDestroy.Add(go);
            }
            foreach (var go in toDestroy)
                if (go) UnityEngine.Object.DestroyImmediate(go);

            // Also remove disabled Renderers on active GameObjects when not animation-protected
            // so their bones can be reclaimed by OrphanArmaturePrunerPass.
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (!r || r.enabled) continue;
                if (context.ReferenceGraph.IsProtected(r, ProtectionScope.RendererEnabled) ||
                    context.ReferenceGraph.IsProtected(r.gameObject, ProtectionScope.GameObjectActive))
                    continue;
                var go = r.gameObject;
                bool wasMeshRenderer = r is MeshRenderer;
                UnityEngine.Object.DestroyImmediate(r);
                if (wasMeshRenderer && go && !go.GetComponent<MeshRenderer>())
                {
                    var mf = go.GetComponent<MeshFilter>();
                    if (mf) UnityEngine.Object.DestroyImmediate(mf);
                }
            }
        }
    }

    internal sealed class OccludedFaceRemovalPass : IStagedOptimizationPass
    {
        public string Name => "OccludedFaceRemoval";
        public bool ShouldExecute(OptimizationContext context) => context.Config.removeCoveredFaces;

        public void Execute(OptimizationContext context)
        {
            var rules = BuildRules(context);
            var cuts = PoseCheckedOcclusion.Analyze(context.WorkingRoot, context.Config, rules, context.Report);
            foreach (var pair in cuts)
                ApplyCut(context, rules, pair.Key, pair.Value);
        }

        public IOptimizationPassStep BeginStaged(OptimizationContext context)
        {
            return new StagedStep(context);
        }

        private static Dictionary<Renderer, MeshOptimizationRule> BuildRules(OptimizationContext context)
        {
            var rules = context.WorkingRoot.GetComponentsInChildren<Renderer>(true)
                .ToDictionary(r => r, r => context.Config.FindRule(HierarchyId.Of(context.WorkingRoot.transform, r.transform)));
            DynamicOutfitOcclusionGuard.ApplyToRules(context.WorkingRoot, context.ReferenceGraph, rules, context.Report);
            return rules;
        }

        private static void ApplyCut(OptimizationContext context, Dictionary<Renderer, MeshOptimizationRule> rules,
            Renderer r, HashSet<int> faces)
        {
            if (!r || faces == null || faces.Count == 0) return;
            if (context.ReferenceGraph.IsProtected(r, ProtectionScope.MeshGeometry)) return;
            var mesh = CoreAvatarAnalyzer.MeshOf(r);
            if (!mesh || !mesh.isReadable) return;
            var edited = MeshReducer.Process(mesh, rules[r], context.Report, faces, null, r);
            if (edited && edited != mesh)
            {
                if (OptimizationQualityGate.ValidateMesh(edited, out _))
                {
                    context.CloneRegistry.RegisterClone(mesh, edited);
                    CoreAvatarAnalyzer.SetMesh(r, edited);
                }
                else
                {
                    UnityEngine.Object.DestroyImmediate(edited);
                }
            }
        }

        private sealed class StagedStep : IOptimizationPassStep
        {
            private const double AnalysisBudgetMilliseconds = 8.0;

            private readonly OptimizationContext context;
            private readonly Dictionary<Renderer, MeshOptimizationRule> rules;
            private PoseCheckedOcclusion.AnalysisStage analysis;
            private List<KeyValuePair<Renderer, HashSet<int>>> cuts;
            private int cursor;
            private bool complete;

            internal StagedStep(OptimizationContext context)
            {
                this.context = context;
                rules = BuildRules(context);
                if (CoreExternalHooks.HasExternalPreprocessComponents != null &&
                    CoreExternalHooks.HasExternalPreprocessComponents(context.WorkingRoot))
                    throw new InvalidOperationException("先にMA衣装をベイクしてください。");
                analysis = new PoseCheckedOcclusion.AnalysisStage(context.WorkingRoot, context.Config, rules,
                    context.Report, null, null, context.CancellationToken);
            }

            public bool IsComplete => complete;

            public float Progress
            {
                get
                {
                    if (complete) return 1f;
                    if (analysis != null) return 0f;
                    if (cuts == null || cuts.Count == 0) return 1f;
                    return Mathf.Clamp01((float)cursor / cuts.Count);
                }
            }

            public bool Poll()
            {
                if (complete) return true;
                try
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    if (analysis != null)
                    {
                        if (!analysis.Advance(AnalysisBudgetMilliseconds)) return false;
                        var result = analysis.Result;
                        analysis.Dispose();
                        analysis = null;
                        cuts = result != null
                            ? result.RemovedFaces.Where(pair => pair.Value != null && pair.Value.Count > 0).ToList()
                            : new List<KeyValuePair<Renderer, HashSet<int>>>();
                        cursor = 0;
                    }

                    if (cuts == null || cursor >= cuts.Count)
                    {
                        cuts = null;
                        complete = true;
                        return true;
                    }

                    var pair = cuts[cursor++];
                    context.CancellationToken.ThrowIfCancellationRequested();
                    ApplyCut(context, rules, pair.Key, pair.Value);
                    if (cursor >= cuts.Count)
                    {
                        cuts = null;
                        complete = true;
                    }
                    return complete;
                }
                catch
                {
                    complete = true;
                    throw;
                }
            }

            public void Dispose()
            {
                complete = true;
                cuts = null;
                if (analysis == null) return;
                analysis.Dispose();
                analysis = null;
            }
        }
    }

    internal sealed class MeshDecimationPass : IStagedOptimizationPass
    {
        private const int MaxBudgetRounds = 6;
        private const int MaxReportedShortfallRows = 5;

        private sealed class BudgetRow
        {
            internal Renderer renderer;
            internal Mesh source;
            internal string id;
            internal string label;
            internal int sourceTriangles;
            internal int target;
            internal int minimum;
            internal bool adjustable;
            internal bool[] vertexLocks;
            internal float[] vertexImportance;
            internal Mesh accepted;
            internal int achieved;
            internal int lastAttemptedTarget = -1;
            internal bool exhausted;
            internal string lastRejectReason;
        }

        public string Name => "MeshDecimation";
        public bool ShouldExecute(OptimizationContext context) =>
            MeshDecimationRules.ShouldExecute(context.Config);

        public void Execute(OptimizationContext context)
        {
            if (MeshDecimationRules.IsAppearanceMode(context.Config))
            {
                ExecuteAppearance(context);
                return;
            }
            if (context.Config.decimateAutoAdjust)
            {
                ExecuteAbsoluteTarget(context);
                return;
            }
            ExecuteLegacyRatio(context);
        }

        public IOptimizationPassStep BeginStaged(OptimizationContext context)
        {
            if (MeshDecimationRules.IsAppearanceMode(context.Config))
                return new AppearanceTargetStep(context);
            return context.Config.decimateAutoAdjust
                ? new AbsoluteTargetStep(context)
                : new LegacyRatioStep(context);
        }

        private sealed class LegacyBatch
        {
            internal readonly List<DecimationBatchRequest> Requests = new List<DecimationBatchRequest>();
            internal readonly List<Renderer> Targets = new List<Renderer>();
        }

        private static LegacyBatch BuildLegacyBatch(OptimizationContext context)
        {
            var renderers = context.WorkingRoot.GetComponentsInChildren<Renderer>(true)
                .Where(r => r && r.enabled && r.gameObject.activeInHierarchy)
                .ToArray();

            var batch = new LegacyBatch();
            foreach (var r in renderers)
            {
                var mesh = CoreAvatarAnalyzer.MeshOf(r);
                if (!mesh || !mesh.isReadable) continue;
                if (context.ReferenceGraph.IsProtected(r, ProtectionScope.MeshGeometry)) continue;
                string unsupported = DecimateMeshReducer.UnsupportedReason(mesh, r);
                if (unsupported != null)
                {
                    context.Report.Add(OptimizationSeverity.Warning, "DECIMATE_UNSUPPORTED", r.name, unsupported);
                    continue;
                }
                if (!MeshDecimationRules.TryResolveRatioTarget(context.Config, context.WorkingRoot, r, mesh,
                        out string id, out int targetTris))
                {
                    var rule = context.Config.FindRule(id);
                    bool selected = DecimateMeshReducer.Selected(context.Config, id);
                    bool kept = DecimateMeshReducer.Protected(context.WorkingRoot, r, rule,
                        context.Config.decimateSelectedOnly && selected, context.Config);
                    if (!selected || kept)
                        context.Report.Add(OptimizationSeverity.Info, "DECIMATE_EXCLUDED", r.name,
                            $"選択対象={selected}, 保護={kept}。個別の保護設定は全体設定より優先されます。");
                    continue;
                }

                bool[] locks = context.Config.decimateUseSoftFaceProtection
                    ? null
                    : ReductionRegionProtection.BuildVertexLocks(context.WorkingRoot, r, mesh);
                float[] importance = context.Config.decimateUseSoftFaceProtection
                    ? ReductionRegionProtection.BuildVertexImportance(context.WorkingRoot, r, mesh)
                    : null;
                var opts = CreateDecimationOptions(context.Config, locks, importance);
                batch.Requests.Add(new DecimationBatchRequest(mesh, r as SkinnedMeshRenderer, targetTris, opts));
                batch.Targets.Add(r);
            }
            return batch;
        }

        private static void ExecuteLegacyRatio(OptimizationContext context)
        {
            var batch = BuildLegacyBatch(context);
            if (batch.Requests.Count == 0) return;
            var results = DecimationEngine.DecimateBatch(batch.Requests, context.CancellationToken);
            ApplyLegacyBatch(context, batch, results);
        }

        private static void ApplyLegacyBatch(OptimizationContext context, LegacyBatch batch,
            DecimationResult[] results)
        {
            var originals = new Mesh[results.Length];
            var validMask = new bool[results.Length];
            var crackRequests = new List<OptimizationQualityGate.CrackInspectionRequest>();
            var crackIndices = new List<int>();

            for (int i = 0; i < results.Length; i++)
            {
                var res = results[i];
                if (!res.Mesh) continue;
                var original = CoreAvatarAnalyzer.MeshOf(batch.Targets[i]);
                originals[i] = original;
                if (!OptimizationQualityGate.ValidateMesh(res.Mesh, out string reason))
                {
                    UnityEngine.Object.DestroyImmediate(res.Mesh);
                    context.Report.Add(OptimizationSeverity.Warning, "DECIMATE_GATE_REJECTED", batch.Targets[i].name, reason);
                    continue;
                }
                validMask[i] = true;
                if (context.Config.decimatePreserveSeams)
                {
                    crackRequests.Add(new OptimizationQualityGate.CrackInspectionRequest(
                        original, res.Mesh, batch.Targets[i] as SkinnedMeshRenderer));
                    crackIndices.Add(i);
                }
            }

            var crackReports = new MeshCrackReport[results.Length];
            if (crackRequests.Count > 0)
            {
                var batchReports = OptimizationQualityGate.InspectCracksBatch(
                    crackRequests, 1e-4f, 4, stopOnFirstFailure: true);
                for (int k = 0; k < crackIndices.Count; k++)
                    crackReports[crackIndices[k]] = batchReports[k];
            }

            for (int i = 0; i < results.Length; i++)
            {
                if (!validMask[i]) continue;
                var res = results[i];
                var original = originals[i];
                if (context.Config.decimatePreserveSeams && crackReports[i] != null && !crackReports[i].Passed)
                {
                    var crack = crackReports[i];
                    UnityEngine.Object.DestroyImmediate(res.Mesh);
                    context.Report.Add(OptimizationSeverity.Warning, "DECIMATE_CRACK_REJECTED",
                        batch.Targets[i].name, $"[{crack.MeshName} / {crack.PoseName}] {crack.Cause}");
                    continue;
                }
                if (context.Config.preserveBlendShapesDuringOptimization && original.blendShapeCount > 0 &&
                    !BlendShapePreservation.Maintained(original, res.Mesh, batch.Requests[i].TargetTriangleCount, out string bsReason))
                {
                    UnityEngine.Object.DestroyImmediate(res.Mesh);
                    context.Report.Add(OptimizationSeverity.Warning, "BLENDSHAPE_PRESERVED", batch.Targets[i].name, bsReason);
                    continue;
                }
                context.CloneRegistry.RegisterClone(original, res.Mesh);
                CoreAvatarAnalyzer.SetMesh(batch.Targets[i], res.Mesh);
            }
        }

        private sealed class LegacyRatioStep : IOptimizationPassStep
        {
            private readonly OptimizationContext context;
            private readonly LegacyBatch batch;
            private DecimationEngine.StagedBatchOperation operation;
            private bool complete;

            internal LegacyRatioStep(OptimizationContext context)
            {
                this.context = context;
                batch = BuildLegacyBatch(context);
                if (batch.Requests.Count == 0)
                {
                    complete = true;
                    return;
                }
                operation = DecimationEngine.BeginStagedBatch(batch.Requests, context.CancellationToken);
            }

            public bool IsComplete => complete;
            public float Progress => complete ? 1f : operation != null ? operation.Progress : 0f;

            public bool Poll()
            {
                if (complete) return true;
                bool finished = operation.PollBudgeted();
                if (!finished) return false;
                complete = true;
                try
                {
                    if (operation.IsCanceled) throw new OperationCanceledException(context.CancellationToken);
                    if (operation.IsFaulted)
                        throw new InvalidOperationException("The staged decimation batch failed.", operation.Error);
                    ApplyLegacyBatch(context, batch, operation.TakeResults());
                    return true;
                }
                finally
                {
                    operation.Dispose();
                    operation = null;
                }
            }

            public void Dispose()
            {
                complete = true;
                if (operation == null) return;
                operation.Dispose();
                operation = null;
            }
        }

        private static void ExecuteAppearance(OptimizationContext context)
        {
            var rows = MeshDecimationRules.BuildAppearancePlan(context);
            foreach (var row in rows)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                Mesh reduced = AppearanceMeshReducer.Reduce(context.WorkingRoot, row.Renderer, row.Source,
                    row.Target, context.Config.appearance, context.Report,
                    true, row.VertexLocks);
                MeshDecimationRules.ApplyAppearance(context, row, reduced);
            }
        }

        private sealed class AppearanceTargetStep : IOptimizationPassStep
        {
            private readonly OptimizationContext context;
            private List<MeshDecimationTargetRow> rows;
            private int cursor;
            private bool complete;

            internal AppearanceTargetStep(OptimizationContext context)
            {
                this.context = context;
                rows = MeshDecimationRules.BuildAppearancePlan(context);
                if (rows.Count == 0)
                {
                    rows = null;
                    complete = true;
                }
            }

            public bool IsComplete => complete;
            public float Progress => complete || rows == null || rows.Count == 0
                ? 1f
                : Mathf.Clamp01((float)cursor / rows.Count);

            public bool Poll()
            {
                if (complete) return true;
                try
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    var row = rows[cursor++];
                    Mesh reduced = AppearanceMeshReducer.Reduce(context.WorkingRoot, row.Renderer, row.Source,
                        row.Target, context.Config.appearance, context.Report,
                        true, row.VertexLocks);
                    MeshDecimationRules.ApplyAppearance(context, row, reduced);
                    if (cursor >= rows.Count)
                    {
                        rows = null;
                        complete = true;
                    }
                    return complete;
                }
                catch
                {
                    complete = true;
                    throw;
                }
            }

            public void Dispose()
            {
                complete = true;
                rows = null;
            }
        }

        private sealed class AbsoluteTargetStep : IOptimizationPassStep, IBlockingOptimizationPassStep
        {
            private readonly OptimizationContext context;
            private bool complete;

            internal AbsoluteTargetStep(OptimizationContext context)
            {
                this.context = context;
            }

            public bool IsComplete => complete;
            public float Progress => complete ? 1f : 0f;

            public bool Poll()
            {
                if (complete) return true;
                try
                {
                    ExecuteAbsoluteTarget(context);
                    return true;
                }
                finally
                {
                    complete = true;
                }
            }

            public void Dispose()
            {
                complete = true;
            }
        }

        // Absolute mode measures the post-occlusion avatar, subtracts protected, unreadable and
        // user-pinned renderers as fixed load, then spends only the remaining budget through the
        // shared target planner. Measured shortfalls are retried on reachable adjustable rows for a
        // bounded number of rounds instead of silently overshooting the requested budget.
        private static void ExecuteAbsoluteTarget(OptimizationContext context)
        {
            var config = context.Config;
            var root = context.WorkingRoot;
            long requested = Math.Max(1, config.decimateTargetTriangles);
            var renderers = root.GetComponentsInChildren<Renderer>(true)
                .Where(r => r && r.enabled && r.gameObject.activeInHierarchy && CoreAvatarAnalyzer.MeshOf(r))
                .ToArray();

            long sourceTriangles = 0;
            foreach (var renderer in renderers)
                sourceTriangles += CoreMeshUtility.CountTriangles(CoreAvatarAnalyzer.MeshOf(renderer));

            if (sourceTriangles <= requested &&
                !MeshDecimationRules.HasExplicitFixedReduction(config, root))
            {
                context.Report.Add(OptimizationSeverity.Info, "DECIMATE_BUDGET_ALREADY_MET", "",
                    "The avatar has " + sourceTriangles + " triangles, at or below the " + requested +
                    " triangle budget; no polygon reduction was applied.");
                return;
            }

            var externallyFixed = new HashSet<string>(StringComparer.Ordinal);
            if (!config.decimateUseSoftFaceProtection)
            {
                foreach (var renderer in renderers)
                {
                    if (context.ReferenceGraph.IsProtected(renderer, ProtectionScope.MeshGeometry))
                        externallyFixed.Add(HierarchyId.Of(root.transform, renderer.transform));
                }
            }

            var plan = DecimateTargetPlanner.Calculate(root, config, true, externallyFixed, true);
            var rows = new List<BudgetRow>();
            foreach (var renderer in renderers)
            {
                var mesh = CoreAvatarAnalyzer.MeshOf(renderer);
                string id = HierarchyId.Of(root.transform, renderer.transform);
                if (!plan.targets.TryGetValue(id, out int planTarget)) continue;
                int sourceCount = CoreMeshUtility.CountTriangles(mesh);
                if (sourceCount <= 1 || planTarget >= sourceCount) continue;
                if (externallyFixed.Contains(id)) continue;

                string unsupported;
                if (!DecimateTargetPlanner.SupportedForPlanning(mesh, renderer, out unsupported))
                {
                    context.Report.Add(OptimizationSeverity.Warning, "DECIMATE_UNSUPPORTED", renderer.name, unsupported);
                    continue;
                }

                bool[] locks = config.decimateUseSoftFaceProtection
                    ? null
                    : ReductionRegionProtection.BuildVertexLocks(root, renderer, mesh);
                float[] importance = config.decimateUseSoftFaceProtection
                    ? ReductionRegionProtection.BuildVertexImportance(root, renderer, mesh)
                    : null;
                int minimum = (int)Math.Min(sourceCount, ReductionRegionProtection.MinimumTriangleCount(mesh, locks));
                int target = Math.Max(1, Math.Max(minimum, Math.Min(sourceCount, planTarget)));
                if (target >= sourceCount) continue;

                rows.Add(new BudgetRow
                {
                    renderer = renderer,
                    source = mesh,
                    id = id,
                    label = HierarchyId.Label(root.transform, renderer.transform),
                    sourceTriangles = sourceCount,
                    target = target,
                    minimum = minimum,
                    adjustable = plan.adjustable.Contains(id),
                    vertexLocks = locks,
                    vertexImportance = importance,
                    achieved = sourceCount
                });
            }

            if (rows.Count == 0)
            {
                AddBudgetUnmetReport(context, plan, requested, sourceTriangles, sourceTriangles, rows, 0);
                return;
            }

            context.Report.Add(OptimizationSeverity.Info, "DECIMATE_BUDGET", "",
                "Measured " + sourceTriangles + " triangles against a " + requested + " triangle budget. Fixed load " +
                plan.fixedTargetTriangles + " target / " + plan.fixedTriangles + " planned; adjustable source " +
                plan.adjustableSourceTriangles + ", floor " + plan.adjustableMinimumTriangles + ".");

            int rounds = 0;
            var options = new Dictionary<string, DecimationOptions>(StringComparer.Ordinal);
            foreach (var row in rows)
                options[row.id] = CreateDecimationOptions(config, row.vertexLocks, row.vertexImportance);

            try
            {
                while (rounds < MaxBudgetRounds)
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    rounds++;
                    var requestRows = new List<BudgetRow>();
                    var requests = new List<DecimationBatchRequest>();
                    foreach (var row in rows)
                    {
                        if (row.target >= row.achieved || row.target == row.lastAttemptedTarget) continue;
                        row.lastAttemptedTarget = row.target;
                        requestRows.Add(row);
                        requests.Add(new DecimationBatchRequest(row.source, row.renderer as SkinnedMeshRenderer,
                            row.target, options[row.id]));
                    }
                    if (requests.Count == 0) break;

                    var results = DecimationEngine.DecimateBatch(requests, context.CancellationToken);
                    var crackReports = new MeshCrackReport[requestRows.Count];
                    if (config.decimatePreserveSeams && !config.decimateSkipCoarseBoundaryDriftReject)
                    {
                        var crackReqs = new List<OptimizationQualityGate.CrackInspectionRequest>(requestRows.Count);
                        var crackIdx = new List<int>(requestRows.Count);
                        for (int i = 0; i < requestRows.Count; i++)
                        {
                            var cand = results[i]?.Mesh;
                            if (!cand || cand == requestRows[i].source) continue;
                            crackReqs.Add(new OptimizationQualityGate.CrackInspectionRequest(
                                requestRows[i].source, cand, requestRows[i].renderer as SkinnedMeshRenderer));
                            crackIdx.Add(i);
                        }
                        if (crackReqs.Count > 0)
                        {
                            var batchCracks = OptimizationQualityGate.InspectCracksBatch(
                                crackReqs, 1e-4f, 4, stopOnFirstFailure: true);
                            for (int k = 0; k < crackIdx.Count; k++)
                                crackReports[crackIdx[k]] = batchCracks[k];
                        }
                    }

                    for (int i = 0; i < requestRows.Count; i++)
                        AcceptBudgetCandidate(context, requestRows[i], results[i], requestRows[i].target, crackReports[i]);

                    long measured = MeasureBudgetTotal(sourceTriangles, rows);
                    if (measured <= requested) break;
                    if (rounds >= MaxBudgetRounds) break;
                    if (!RetargetBudgetRows(rows, measured - requested)) break;
                }

                long finalTriangles = MeasureBudgetTotal(sourceTriangles, rows);
                if (finalTriangles > requested)
                {
                    AddBudgetUnmetReport(context, plan, requested, sourceTriangles, finalTriangles, rows, rounds);
                }
                else
                {
                    context.Report.Add(OptimizationSeverity.Info, "DECIMATE_BUDGET_MET", "",
                        "Reduced " + sourceTriangles + " -> " + finalTriangles + " triangles against a " +
                        requested + " triangle budget in " + rounds + " round(s).");
                }

                ApplyBudgetRows(context, rows);
            }
            finally
            {
                DestroyBudgetCandidates(rows);
            }
        }

        private static DecimationOptions CreateDecimationOptions(OptimizationConfig config, bool[] locks,
            float[] importance = null)
        {
            var options = new DecimationOptions
            {
                EnableSmartLink = true,
                SeamSafeCollapse = config.decimatePreserveSeams,
                VertexLocks = locks,
                VertexImportanceWeights = importance,
                QualityMode = config.decimationQualityMode,
                AllowAdaptiveRelaxation = config.decimateAllowAdaptiveRelaxation
            };
            if (!config.decimatePreserveSeams)
            {
                options.BoundaryPenalty = 0f;
                options.BoundaryPlaneWeight = 0f;
            }
            return options;
        }

        private static void AcceptBudgetCandidate(OptimizationContext context, BudgetRow row,
            DecimationResult result, int target, MeshCrackReport precomputedCrack = null)
        {
            if (result == null || !result.Mesh) { row.exhausted = true; return; }
            Mesh candidate = result.Mesh;
            if (candidate == row.source) { row.exhausted = true; return; }
            bool accepted = false;
            try
            {
                if (!OptimizationQualityGate.ValidateMesh(candidate, out string reason))
                {
                    row.lastRejectReason = "quality gate: " + reason;
                    row.exhausted = true;
                    context.Report.Add(OptimizationSeverity.Warning, "DECIMATE_GATE_REJECTED", row.renderer.name, reason);
                    return;
                }
                if (context.Config.decimatePreserveSeams && !context.Config.decimateSkipCoarseBoundaryDriftReject)
                {
                    var crack = precomputedCrack ?? OptimizationQualityGate.InspectCracks(row.source, candidate,
                        row.renderer as SkinnedMeshRenderer, 1e-4f, 4, stopOnFirstFailure: true);
                    if (!crack.Passed)
                    {
                        row.lastRejectReason = $"seam crack ({crack.PoseName}): {crack.Cause}";
                        row.exhausted = true;
                        context.Report.Add(OptimizationSeverity.Warning, "DECIMATE_CRACK_REJECTED",
                            row.renderer.name, $"[{crack.MeshName} / {crack.PoseName}] {crack.Cause}");
                        return;
                    }
                }
                if (context.Config.preserveBlendShapesDuringOptimization && row.source.blendShapeCount > 0 &&
                    !BlendShapePreservation.Maintained(row.source, candidate, target, out string blendShapeReason,
                        context.Config.decimateRelaxBlendShapeThreshold))
                {
                    row.lastRejectReason = "blend shapes: " + blendShapeReason;
                    row.exhausted = true;
                    context.Report.Add(OptimizationSeverity.Warning, "BLENDSHAPE_PRESERVED", row.renderer.name, blendShapeReason);
                    return;
                }

                int achieved = CoreMeshUtility.CountTriangles(candidate);
                if (achieved <= 0 || achieved >= row.achieved)
                {
                    row.exhausted = true;
                    return;
                }

                if (row.accepted && row.accepted != row.source)
                    UnityEngine.Object.DestroyImmediate(row.accepted);
                candidate.name = row.source.name + "_Decimate";
                candidate.RecalculateBounds();
                row.accepted = candidate;
                row.achieved = achieved;
                row.lastRejectReason = null;
                accepted = true;

                if (achieved > target)
                {
                    // Engine reached its safe collapse floor for this mesh; do not waste further
                    // rounds or headroom retrying it — reallocate remaining budget to other meshes.
                    row.exhausted = true;
                    context.Report.Add(OptimizationSeverity.Warning, "DECIMATE_TARGET_LIMIT", row.renderer.name,
                        "The engine reached " + achieved + " triangles for a planned target of " + target +
                        "; the remaining budget is reallocated to reachable renderers when possible.");
                }
            }
            finally
            {
                if (!accepted) UnityEngine.Object.DestroyImmediate(candidate);
            }
        }

        private static bool RetargetBudgetRows(List<BudgetRow> rows, long deficit)
        {
            if (deficit <= 0) return false;
            var pool = rows.Where(row => row.adjustable && !row.exhausted && row.achieved > row.minimum)
                .OrderByDescending(row => row.achieved - row.minimum)
                .ThenBy(row => row.id, StringComparer.Ordinal)
                .ToList();
            if (pool.Count == 0) return false;

            long headroom = pool.Sum(row => (long)(row.achieved - row.minimum));
            long assignable = Math.Min(deficit, headroom);
            if (assignable <= 0) return false;

            long remaining = assignable;
            long managedHeadroom = headroom;
            bool changed = false;
            foreach (var row in pool)
            {
                long capacity = row.achieved - row.minimum;
                if (capacity <= 0) continue;
                long share = managedHeadroom > 0
                    ? (long)Math.Round((double)capacity * remaining / managedHeadroom, MidpointRounding.AwayFromZero)
                    : 1;
                if (share < 1) share = 1;
                if (share > capacity) share = capacity;
                if (share > remaining) share = remaining;
                int target = row.achieved - (int)share;
                if (target < row.minimum) target = row.minimum;
                if (target < row.target)
                {
                    row.target = target;
                    changed = true;
                }
                remaining -= share;
                managedHeadroom -= capacity;
                if (remaining <= 0) break;
            }

            if (remaining > 0)
            {
                foreach (var row in pool)
                {
                    long capacity = row.target - (long)row.minimum;
                    if (capacity <= 0) continue;
                    int step = (int)Math.Min(capacity, Math.Max(1, remaining));
                    row.target -= step;
                    remaining -= step;
                    changed = true;
                    if (remaining <= 0) break;
                }
            }
            return changed;
        }

        private static long MeasureBudgetTotal(long sourceTriangles, List<BudgetRow> rows)
        {
            long total = sourceTriangles;
            foreach (var row in rows)
                total += row.achieved - (long)row.sourceTriangles;
            return total;
        }

        private static void ApplyBudgetRows(OptimizationContext context, List<BudgetRow> rows)
        {
            foreach (var row in rows)
            {
                if (!row.accepted || row.accepted == row.source) continue;
                Mesh clone = row.accepted;
                row.accepted = null;
                context.CloneRegistry.RegisterClone(row.source, clone);
                CoreAvatarAnalyzer.SetMesh(row.renderer, clone);
            }
        }

        private static void DestroyBudgetCandidates(List<BudgetRow> rows)
        {
            foreach (var row in rows)
            {
                if (!row.accepted || row.accepted == row.source) continue;
                UnityEngine.Object.DestroyImmediate(row.accepted);
                row.accepted = null;
            }
        }

        private static void AddBudgetUnmetReport(OptimizationContext context, DecimateTargetPlanner.Plan plan,
            long requested, long sourceTriangles, long achievedTriangles, List<BudgetRow> rows, int rounds)
        {
            var fixedParts = new List<string>();
            if (plan.protectedTriangles > 0)
                fixedParts.Add("protected " + plan.protectedTriangles);
            if (plan.unsupportedTriangles > 0)
                fixedParts.Add("unreadable/unsupported " + plan.unsupportedTriangles);
            if (plan.lockedTriangles > 0)
                fixedParts.Add("user-locked " + plan.lockedTriangles);
            if (plan.fixedTargetTriangles > 0)
                fixedParts.Add("fixed-target " + plan.fixedTargetTriangles);

            long engineShortfall = 0;
            long pinnedShortfall = 0;
            var limited = new List<string>();
            foreach (var row in rows)
            {
                if (row.achieved <= row.target) continue;
                long delta = row.achieved - row.target;
                if (!row.adjustable)
                {
                    pinnedShortfall += delta;
                    continue;
                }
                engineShortfall += delta;
                if (limited.Count < MaxReportedShortfallRows)
                {
                    string reason = string.IsNullOrEmpty(row.lastRejectReason)
                        ? "" : " [" + row.lastRejectReason + "]";
                    limited.Add(row.label + " +" + delta + reason);
                }
            }

            string fixedText = fixedParts.Count == 0 ? "none" : string.Join(", ", fixedParts);
            string shortfallText = limited.Count == 0 ? "none" : string.Join(", ", limited);
            string message = "Requested " + requested + " triangles; measured " + achievedTriangles +
                " (" + (achievedTriangles - requested) + " over) after " + rounds + " reduction round(s). " +
                "Fixed load: " + fixedText + " (planned " + plan.fixedTriangles + "). Adjustable source " +
                plan.adjustableSourceTriangles + ", floor " + plan.adjustableMinimumTriangles + ". " +
                "Engine shortfall on adjustable candidates: " + engineShortfall + " (" + shortfallText + "); " +
                "fixed-target/locked shortfall: " + pinnedShortfall + ". " +
                "Protected facial regions, unreadable meshes, user locks, or the engine's safe collapse floor " +
                "consume the budget; no unsafe collapse is forced.";
            context.Report.Add(OptimizationSeverity.Warning, "DECIMATE_BUDGET_UNMET", "", message);
            Debug.LogWarning("[AvatarTransmute] DECIMATE_BUDGET_UNMET: " + message, context.WorkingRoot);
        }
    }

    internal sealed class SkinPaletteTrimPass : IOptimizationPass
    {
        public string Name => "SkinPaletteTrim";
        public bool ShouldExecute(OptimizationContext context) => context.Config.trimUnusedSkinBones;

        public void Execute(OptimizationContext context)
        {
            foreach (var skin in context.WorkingRoot.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (!skin || !skin.sharedMesh || !skin.sharedMesh.isReadable) continue;
                var bones = skin.bones;
                var mesh = skin.sharedMesh;
                var bindposes = mesh.bindposes;
                if (bones == null || bones.Length == 0) continue;
                if (bindposes == null || bindposes.Length != bones.Length)
                {
                    context.Report.Add(OptimizationSeverity.Warning, "SKIN_PALETTE_BIND_POSE_MISMATCH",
                        skin.name, "The bind pose palette (" + (bindposes == null ? 0 : bindposes.Length) +
                        ") does not match the bone palette (" + bones.Length + "); the skin palette was not trimmed.");
                    continue;
                }

                byte[] boneCounts;
                BoneWeight1[] allWeights;
                using (var nativeCounts = mesh.GetBonesPerVertex())
                using (var nativeWeights = mesh.GetAllBoneWeights())
                {
                    boneCounts = nativeCounts.ToArray();
                    allWeights = nativeWeights.ToArray();
                }
                if (boneCounts.Length != mesh.vertexCount) continue;
                long totalInfluences = 0;
                for (int i = 0; i < boneCounts.Length; i++) totalInfluences += boneCounts[i];
                if (totalInfluences != allWeights.Length)
                {
                    context.Report.Add(OptimizationSeverity.Warning, "SKIN_PALETTE_INVALID_LAYOUT",
                        skin.name, "The per-vertex influence counts do not match the stored bone weights; the skin palette was not trimmed.");
                    continue;
                }

                string invalidReason = ValidateInfluences(allWeights, bones);
                if (invalidReason != null)
                {
                    context.Report.Add(OptimizationSeverity.Warning, "SKIN_PALETTE_INVALID_INDEX",
                        skin.name, invalidReason + " The skin palette was not trimmed.");
                    continue;
                }

                var used = new bool[bones.Length];
                for (int i = 0; i < allWeights.Length; i++)
                {
                    BoneWeight1 weight = allWeights[i];
                    if (weight.weight > 0f && (uint)weight.boneIndex < (uint)used.Length)
                        used[weight.boneIndex] = true;
                }

                int usedCount = 0;
                for (int i = 0; i < used.Length; i++) if (used[i]) usedCount++;
                if (usedCount == bones.Length || usedCount == 0) continue;

                var remap = new int[bones.Length];
                var newBones = new List<Transform>(usedCount);
                var newBindposes = new List<Matrix4x4>(usedCount);
                for (int i = 0; i < bones.Length; i++)
                {
                    if (used[i])
                    {
                        remap[i] = newBones.Count;
                        newBones.Add(bones[i]);
                        newBindposes.Add(bindposes[i]);
                    }
                    else
                    {
                        remap[i] = 0;
                    }
                }
                if (newBindposes.Count != newBones.Count || newBones.Count == 0) continue;

                for (int i = 0; i < allWeights.Length; i++)
                {
                    BoneWeight1 weight = allWeights[i];
                    if (weight.weight > 0f)
                    {
                        weight.boneIndex = remap[weight.boneIndex];
                    }
                    else
                    {
                        weight.boneIndex = 0;
                        weight.weight = 0f;
                    }
                    allWeights[i] = weight;
                }

                var clone = UnityEngine.Object.Instantiate(mesh);
                using (var nativeCounts = new NativeArray<byte>(boneCounts, Allocator.Temp))
                using (var nativeWeights = new NativeArray<BoneWeight1>(allWeights, Allocator.Temp))
                    clone.SetBoneWeights(nativeCounts, nativeWeights);
                clone.bindposes = newBindposes.ToArray();
                skin.bones = newBones.ToArray();
                context.CloneRegistry.RegisterClone(mesh, clone);
                CoreAvatarAnalyzer.SetMesh(skin, clone);
                context.Report.Add(OptimizationSeverity.Info, "SKIN_PALETTE_TRIMMED", skin.name,
                    "Trimmed " + bones.Length + " -> " + newBones.Count + " bones while preserving " +
                    totalInfluences + " variable-length skin influences.");
            }
        }

        private static string ValidateInfluences(BoneWeight1[] weights, Transform[] bones)
        {
            for (int i = 0; i < weights.Length; i++)
            {
                BoneWeight1 weight = weights[i];
                if (float.IsNaN(weight.weight) || float.IsInfinity(weight.weight) || weight.weight < 0f)
                    return "Influence " + i + " has an invalid weight.";
                if (weight.weight <= 0f) continue;
                if ((uint)weight.boneIndex >= (uint)bones.Length)
                    return "Influence " + i + " references missing bone slot " + weight.boneIndex + ".";
                if (!bones[weight.boneIndex])
                    return "Influence " + i + " references a null bone slot " + weight.boneIndex + ".";
            }
            return null;
        }
    }

    internal sealed class BoneMergePass : IOptimizationPass
    {
        public string Name => "BoneMerge";
        public bool ShouldExecute(OptimizationContext context) => context.Config.boneMergeMode != BoneMergeMode.Keep;

        public void Execute(OptimizationContext context)
        {
            BoneMergeOptimizer.Run(context.WorkingRoot, context.Config, context.Report);
        }
    }

    internal sealed class OrphanArmaturePrunerPass : IOptimizationPass
    {
        public string Name => "OrphanArmaturePrune";
        public bool ShouldExecute(OptimizationContext context) => context.Config.removeHiddenObjects;

        public void Execute(OptimizationContext context)
        {
            var root = context.WorkingRoot;
            var protectedTransforms = new HashSet<Transform> { root.transform };
            Action<Transform> protectWithAncestors = t =>
            {
                while (t && (t == root.transform || t.IsChildOf(root.transform)))
                {
                    if (!protectedTransforms.Add(t)) break;
                    if (t == root.transform) break;
                    t = t.parent;
                }
            };

            // Only active, visible SkinnedMeshRenderers with a valid mesh protect their bones.
            // Hidden, disabled, or meshless renderers do NOT keep unused outfit/mesh bones alive.
            foreach (var skin in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (!skin || !skin.enabled || !skin.gameObject.activeInHierarchy || !skin.sharedMesh)
                    continue;
                protectWithAncestors(skin.transform);
                protectWithAncestors(skin.rootBone);
                if (skin.bones != null)
                {
                    for (int i = 0; i < skin.bones.Length; i++)
                        if (skin.bones[i]) protectWithAncestors(skin.bones[i]);
                }
            }

            // Always preserve Humanoid rig bones and their ancestors.
            foreach (var animator in root.GetComponentsInChildren<Animator>(true))
            {
                if (!animator || !animator.isHuman) continue;
                for (int i = 0; i < (int)HumanBodyBones.LastBone; i++)
                {
                    try
                    {
                        var bone = animator.GetBoneTransform((HumanBodyBones)i);
                        if (bone) protectWithAncestors(bone);
                    }
                    catch { }
                }
            }

            // Protect transforms referenced by non-mesh, non-physics protection sources (e.g. Animator,
            // VRCAvatarDescriptor.EyeLook, VRCContact, Constraints). Stale SkinnedMeshRenderer:* and
            // discardable physics entries from before HiddenObjectPrune are ignored here because
            // active visible SkinnedMeshRenderers are already scanned live above.
            if (context.Config.conservativeReferenceProtection && context.ReferenceGraph != null)
            {
                foreach (var entry in context.ReferenceGraph.AllProtections)
                {
                    if (entry == null || entry.Scope != ProtectionScope.BoneTransform) continue;
                    var targetTransform = entry.Target as Transform;
                    if (!targetTransform) continue;
                    string src = entry.Source ?? "";
                    if (src.StartsWith("SkinnedMeshRenderer:", StringComparison.Ordinal)) continue;
                    if (src == "VRCPhysBone" || src == "VRCPhysBoneCollider" ||
                        src == "DynamicBone" || src == "DynamicBoneCollider") continue;
                    protectWithAncestors(targetTransform);
                }
            }

            // Protect transforms carrying non-discardable active components (e.g. active MeshRenderers,
            // Constraints, Contacts, Animators, Cameras). Discardable physics components (PhysBone/
            // DynamicBone) attached solely to dead bones of hidden/deleted meshes are pruned with them.
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
            {
                if (!t || t == root.transform) continue;
                var comps = t.GetComponents<Component>();
                for (int i = 0; i < comps.Length; i++)
                {
                    var c = comps[i];
                    if (!c || c is Transform) continue;
                    if (IsDiscardablePhysicsComponent(c)) continue;
                    if (c is Renderer r && (!r.enabled || !r.gameObject.activeInHierarchy)) continue;
                    if (c is MeshFilter)
                    {
                        var mr = t.GetComponent<MeshRenderer>();
                        if (!mr || !mr.enabled || !mr.gameObject.activeInHierarchy) continue;
                    }
                    protectWithAncestors(t);
                    break;
                }
            }

            int prunedBones = 0;
            bool changed;
            do
            {
                changed = false;
                foreach (var t in root.GetComponentsInChildren<Transform>(true))
                {
                    if (!t || t == root.transform) continue;
                    if (t.childCount > 0) continue;
                    if (protectedTransforms.Contains(t)) continue;
                    UnityEngine.Object.DestroyImmediate(t.gameObject);
                    prunedBones++;
                    changed = true;
                }
            } while (changed);

            if (prunedBones > 0)
            {
                context.Report.Add(OptimizationSeverity.Info, "ORPHAN_BONES_PRUNED", root.name,
                    $"非表示・削除済みメッシュの未使用ボーン {prunedBones} 件を削除しました。");
            }
        }

        private static bool IsDiscardablePhysicsComponent(Component component)
        {
            if (!component) return false;
            string name = component.GetType().Name;
            return name == "VRCPhysBone" ||
                   name == "VRCPhysBoneCollider" ||
                   name == "DynamicBone" ||
                   name == "DynamicBoneCollider" ||
                   name == "DynamicBoneColliderBase" ||
                   name == "DynamicBonePlaneCollider";
        }
    }

    internal sealed class TextureResizePass : IOptimizationPass
    {
        public string Name => "TextureResize";
        public bool ShouldExecute(OptimizationContext context) =>
            context.Config.resizeTextures && context.Config.maxTextureSize >= 32;

        public void Execute(OptimizationContext context)
        {
            // Legacy placeholder kept for pass-order and behaviour compatibility. Phase 4
            // texture work is performed by TextureOptimizePass when config.optimizeTextures is on.
        }
    }

    internal sealed class MaterialOptimizePass : IOptimizationPass
    {
        public string Name => "MaterialOptimize";
        public bool ShouldExecute(OptimizationContext context) => context.Config.optimizeMaterials;

        public void Execute(OptimizationContext context)
        {
            MaterialOptimizer.Optimize(context.WorkingRoot, context.Config, context.ReferenceGraph,
                context.Report, context.CloneRegistry, context.CancellationToken);
        }
    }

    internal sealed class TextureOptimizePass : IOptimizationPass
    {
        public string Name => "TextureOptimize";
        public bool ShouldExecute(OptimizationContext context) => context.Config.optimizeTextures;

        public void Execute(OptimizationContext context)
        {
            TextureOptimizer.Optimize(context.WorkingRoot, context.Config, context.ReferenceGraph,
                context.Report, context.CloneRegistry, context.CancellationToken);
        }
    }
}
