using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using SHIKI.ADO;
using SHIKI.AvatarOptimization;
using SHIKI.AvatarOptimization.Decimation;
using SHIKI.AvatarOptimization.Pipeline;
using SHIKI.AvatarOptimization.Pipeline.Passes;
using SHIKI.AvatarOptimization.Safety;
using SHIKI.AvatarOptimization.UI;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace SHIKI.ADO.Editor
{
    /// <summary>
    /// Debounced polygon-only preview for the ADO Polygons page. It mirrors the production
    /// MeshDecimationPass request selection and validation, but applies the staged Burst results
    /// to the preview copy only. The source avatar and the shared scene are never modified.
    /// </summary>
    internal sealed class AdoPolygonPreview : IDisposable
    {
        private const double DebounceSeconds = 0.32;

        private sealed class PlanItem
        {
            internal string Path;
            internal Mesh Source;
            internal int Before;
            internal int Target;
        }

        private sealed class Plan
        {
            internal readonly List<DecimationBatchRequest> Requests = new List<DecimationBatchRequest>();
            internal readonly List<PlanItem> Items = new List<PlanItem>();
            internal long TotalBefore;
            internal long RequestedTriangles;
            internal int Included;
            internal bool Absolute;
            internal bool PreserveBlendShapes;
            internal bool RelaxBlendShapes;
        }

        private readonly GameObject avatar;
        private readonly AdoProfileData profile;
        private readonly AvatarPreviewView preview;
        private readonly PreviewTaskScheduler scheduler = new PreviewTaskScheduler(DebounceSeconds);
        private readonly List<DecimationEngine.StagedBatchOperation> retiringOperations =
            new List<DecimationEngine.StagedBatchOperation>();
        private readonly Dictionary<string, Mesh> ownedMeshes =
            new Dictionary<string, Mesh>(StringComparer.Ordinal);
        private DecimationEngine.StagedBatchOperation operation;
        private Plan activePlan;
        private string activeKey;
        private string requestedKey;
        private string appliedKey;
        private string error;
        private bool processing;
        private bool disposed;
        private bool updatingHooked;
        private float progress;
        private double lastNotify;
        private long totalBefore;
        private long totalAfter;
        private int includedCount;
        private int changedCount;
        private int rejectedCount;
        private long requestedTriangles;
        private bool absoluteMode;

        internal AdoPolygonPreview(GameObject avatar, AdoProfileData profile,
            AvatarPreviewView preview)
        {
            this.avatar = avatar;
            this.profile = profile;
            this.preview = preview;
            AssemblyReloadEvents.beforeAssemblyReload += Dispose;
            EditorApplication.quitting += Dispose;
            UpdateStatus();
        }

        internal void RequestRefresh(bool debounce = true)
        {
            if (disposed) return;
            if (!CanPreview())
            {
                CancelActive();
                ClearResult();
                error = null;
                processing = false;
                UpdateStatus();
                return;
            }

            string key = CurrentKey();
            if (key != null && string.Equals(key, requestedKey, StringComparison.Ordinal) &&
                (processing || operation != null))
                return;
            requestedKey = key;
            CancelActive();
            error = null;
            processing = true;
            progress = 0f;
            if (debounce) scheduler.Schedule(token => StartOperation(token, key));
            else StartOperation(CancellationToken.None, key);
            EnsureUpdateHook();
            UpdateStatus();
        }

        private bool CanPreview()
        {
            if (disposed || !avatar || profile == null) return false;
            bool appearance = profile.appearanceAwareReduction && !profile.decimatePolygons;
            return profile.reducePolygons &&
                   (appearance || profile.decimateAutoAdjust || profile.decimatePerformancePriority ||
                    profile.decimateRatio < 0.999f || HasPerMeshTarget(profile));
        }

        private static bool HasPerMeshTarget(AdoProfileData data) =>
            data?.meshRules != null && data.meshRules.Any(rule => rule != null &&
                (rule.useTargetTriangles || rule.useCustomDecimateRatio));

        private string CurrentKey()
        {
            if (!avatar || profile == null) return null;
            var builder = new StringBuilder();
            builder.Append(avatar.GetInstanceID()).Append('|')
                .Append(profile.reducePolygons ? 1 : 0).Append('|')
                .Append(profile.decimatePolygons ? 1 : 0).Append('|')
                .Append(profile.appearanceAwareReduction ? 1 : 0).Append('|')
                .Append(profile.decimateAutoAdjust ? 1 : 0).Append('|')
                .Append(profile.decimatePerformancePriority ? 1 : 0).Append('|')
                .Append(profile.decimateRatio.ToString("R", CultureInfo.InvariantCulture)).Append('|')
                .Append(profile.decimateTargetTriangles).Append('|')
                .Append(profile.targetTriangles).Append('|')
                .Append(profile.decimatePreserveSeams ? 1 : 0).Append('|')
                .Append(profile.decimationQualityMode).Append('|')
                .Append(profile.conservativeReferenceProtection ? 1 : 0);
            if (profile.meshRules != null)
            {
                foreach (var rule in profile.meshRules)
                {
                    if (rule == null) continue;
                    builder.Append('|').Append(rule.rendererId)
                        .Append(':').Append(rule.useTargetTriangles ? rule.targetTriangles : 0)
                        .Append(':').Append(rule.useCustomDecimateRatio
                            ? rule.decimateRatio.ToString("R", CultureInfo.InvariantCulture) : "-");
                }
            }
            return builder.ToString();
        }

        private bool IsKeyCurrent(string key) =>
            !disposed && avatar && string.Equals(key, CurrentKey(), StringComparison.Ordinal);

        private void StartOperation(CancellationToken token, string key)
        {
            if (disposed || operation != null) return;
            if (!IsKeyCurrent(key))
            {
                processing = false;
                UpdateStatus();
                return;
            }

            try
            {
                var config = AdoRunner.ToCoreConfig(profile);
                var plan = BuildPlan(avatar, config);
                activePlan = plan;
                activeKey = key;
                totalBefore = plan.TotalBefore;
                totalAfter = plan.TotalBefore;
                includedCount = plan.Included;
                changedCount = 0;
                rejectedCount = 0;
                requestedTriangles = plan.RequestedTriangles;
                absoluteMode = plan.Absolute;
                progress = 0f;

                if (plan.Requests.Count == 0)
                {
                    ApplyMeshes(new Dictionary<string, Mesh>(StringComparer.Ordinal), key);
                    processing = false;
                    progress = 1f;
                    activePlan = null;
                    activeKey = null;
                    UpdateStatus();
                    return;
                }

                operation = DecimationEngine.BeginStagedBatch(plan.Requests, token);
                EnsureUpdateHook();
                UpdateStatus();
            }
            catch (OperationCanceledException)
            {
                processing = false;
                activePlan = null;
                activeKey = null;
                UpdateStatus();
            }
            catch (Exception exception)
            {
                Fail(exception);
            }
        }

        private static Plan BuildPlan(GameObject root, OptimizationConfig config)
        {
            var plan = new Plan
            {
                Absolute = config.decimateAutoAdjust,
                PreserveBlendShapes = config.preserveBlendShapesDuringOptimization,
                RelaxBlendShapes = config.decimateRelaxBlendShapeThreshold
            };
            var visible = root.GetComponentsInChildren<Renderer>(true)
                .Where(renderer => renderer && renderer.enabled && renderer.gameObject.activeInHierarchy)
                .ToArray();
            foreach (var renderer in visible)
            {
                var mesh = CoreAvatarAnalyzer.MeshOf(renderer);
                if (mesh) plan.TotalBefore += CoreMeshUtility.CountTriangles(mesh);
            }

            if (!config.reducePolygons) return plan;
            if (MeshDecimationRules.IsAppearanceMode(config))
            {
                BuildAppearanceTargetPlan(root, config, plan);
                plan.Included = plan.Items.Count;
                return plan;
            }
            if (!config.decimatePolygons) return plan;
            if (!config.decimateAutoAdjust && !MeshDecimationRules.HasPerMeshRatioSettings(config) &&
                config.decimateRatio >= 0.999f) return plan;

            var graph = AvatarReferenceGraph.Build(root, config.conservativeReferenceProtection);
            if (config.decimateAutoAdjust) BuildAbsolutePlan(root, config, graph, visible, plan);
            else BuildRatioPlan(root, config, graph, plan);
            plan.Included = plan.Items.Count;
            return plan;
        }

        // Mirrors MeshDecimationRules.BuildAppearancePlan: an explicit per-mesh target overrides
        // that mesh's share while the remaining meshes still share the overall budget.
        private static void BuildAppearanceTargetPlan(GameObject root, OptimizationConfig config, Plan plan)
        {
            var context = new OptimizationContext(root, config, new OptimizationReport(),
                AvatarReferenceGraph.Build(root, config.conservativeReferenceProtection),
                new AssetCloneRegistry(), CancellationToken.None);
            var rows = MeshDecimationRules.BuildAppearancePlan(context);
            foreach (var row in rows)
            {
                var options = new DecimationOptions
                {
                    EnableSmartLink = true,
                    VertexLocks = row.VertexLocks
                };
                plan.Requests.Add(new DecimationBatchRequest(row.Source,
                    row.Renderer as SkinnedMeshRenderer, row.Target, options));
                plan.Items.Add(new PlanItem
                {
                    Path = row.Id,
                    Source = row.Source,
                    Before = CoreMeshUtility.CountTriangles(row.Source),
                    Target = row.Target
                });
            }
        }

        // Mirrors DefaultOptimizationPasses.MeshDecimationPass.ExecuteLegacyRatio.
        private static void BuildRatioPlan(GameObject root, OptimizationConfig config,
            AvatarReferenceGraph graph, Plan plan)
        {
            foreach (var renderer in root.GetComponentsInChildren<Renderer>(true))
            {
                if (!renderer || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                var mesh = CoreAvatarAnalyzer.MeshOf(renderer);
                if (!mesh || !mesh.isReadable) continue;
                if (graph.IsProtected(renderer, ProtectionScope.MeshGeometry)) continue;

                int triangleCount = CoreMeshUtility.CountTriangles(mesh);
                if (triangleCount <= 1) continue;
                if (!MeshDecimationRules.TryResolveRatioTarget(config, root, renderer, mesh,
                        out string targetId, out int target)) continue;

                bool[] locks = config.decimateUseSoftFaceProtection
                    ? null
                    : ReductionRegionProtection.BuildVertexLocks(root, renderer, mesh);
                float[] importance = config.decimateUseSoftFaceProtection
                    ? ReductionRegionProtection.BuildVertexImportance(root, renderer, mesh)
                    : null;
                var options = new DecimationOptions
                {
                    EnableSmartLink = true,
                    SeamSafeCollapse = config.decimatePreserveSeams,
                    VertexLocks = locks,
                    VertexImportanceWeights = importance,
                    AllowAdaptiveRelaxation = config.decimateAllowAdaptiveRelaxation,
                    QualityMode = config.decimationQualityMode
                };
                if (!config.decimatePreserveSeams)
                {
                    options.BoundaryPenalty = 0f;
                    options.BoundaryPlaneWeight = 0f;
                }

                plan.Requests.Add(new DecimationBatchRequest(mesh, renderer as SkinnedMeshRenderer,
                    target, options));
                plan.Items.Add(new PlanItem
                {
                    Path = targetId,
                    Source = mesh,
                    Before = triangleCount,
                    Target = target
                });
            }
        }

        // Mirrors the target selection of ExecuteAbsoluteTarget, but the preview is a single
        // pass: production budget retries and the post-occlusion measurement are not reused.
        private static void BuildAbsolutePlan(GameObject root, OptimizationConfig config,
            AvatarReferenceGraph graph, Renderer[] visible, Plan plan)
        {
            long requested = Math.Max(1, config.decimateTargetTriangles);
            plan.RequestedTriangles = requested;
            if (plan.TotalBefore <= requested &&
                !MeshDecimationRules.HasExplicitFixedReduction(config, root)) return;

            var renderers = visible.Where(renderer => CoreAvatarAnalyzer.MeshOf(renderer)).ToArray();
            var externallyFixed = new HashSet<string>(StringComparer.Ordinal);
            if (!config.decimateUseSoftFaceProtection)
            {
                foreach (var renderer in renderers)
                {
                    if (graph.IsProtected(renderer, ProtectionScope.MeshGeometry))
                        externallyFixed.Add(HierarchyId.Of(root.transform, renderer.transform));
                }
            }

            DecimateTargetPlanner.Plan targetPlan;
            try
            {
                targetPlan = DecimateTargetPlanner.Calculate(root, config, true, externallyFixed, true);
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException("The decimation target planner failed.", exception);
            }

            foreach (var renderer in renderers)
            {
                var mesh = CoreAvatarAnalyzer.MeshOf(renderer);
                string id = HierarchyId.Of(root.transform, renderer.transform);
                if (!targetPlan.targets.TryGetValue(id, out int planTarget)) continue;
                int triangleCount = CoreMeshUtility.CountTriangles(mesh);
                if (triangleCount <= 1 || planTarget >= triangleCount) continue;
                if (externallyFixed.Contains(id)) continue;
                if (!DecimateTargetPlanner.SupportedForPlanning(mesh, renderer, out _)) continue;

                bool[] locks = config.decimateUseSoftFaceProtection
                    ? null
                    : ReductionRegionProtection.BuildVertexLocks(root, renderer, mesh);
                float[] importance = config.decimateUseSoftFaceProtection
                    ? ReductionRegionProtection.BuildVertexImportance(root, renderer, mesh)
                    : null;
                int minimum = (int)Math.Min(triangleCount,
                    ReductionRegionProtection.MinimumTriangleCount(mesh, locks));
                int target = Math.Max(1, Math.Max(minimum, Math.Min(triangleCount, planTarget)));
                if (target >= triangleCount) continue;

                var options = new DecimationOptions
                {
                    EnableSmartLink = true,
                    SeamSafeCollapse = config.decimatePreserveSeams,
                    VertexLocks = locks,
                    VertexImportanceWeights = importance,
                    AllowAdaptiveRelaxation = config.decimateAllowAdaptiveRelaxation,
                    QualityMode = config.decimationQualityMode
                };
                if (!config.decimatePreserveSeams)
                {
                    options.BoundaryPenalty = 0f;
                    options.BoundaryPlaneWeight = 0f;
                }

                plan.Requests.Add(new DecimationBatchRequest(mesh, renderer as SkinnedMeshRenderer,
                    target, options));
                plan.Items.Add(new PlanItem
                {
                    Path = id,
                    Source = mesh,
                    Before = triangleCount,
                    Target = target
                });
            }
        }

        private void EnsureUpdateHook()
        {
            if (updatingHooked || disposed) return;
            updatingHooked = true;
            EditorApplication.update += Poll;
        }

        private void Poll()
        {
            if (disposed) return;
            for (int i = retiringOperations.Count - 1; i >= 0; i--)
            {
                var retired = retiringOperations[i];
                try
                {
                    if (!retired.Poll()) continue;
                    retired.Dispose();
                    retiringOperations.RemoveAt(i);
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                    retired.Dispose();
                    retiringOperations.RemoveAt(i);
                }
            }

            if (operation != null)
            {
                bool done;
                try { done = operation.PollBudgeted(); }
                catch (Exception exception)
                {
                    Fail(exception);
                    return;
                }
                progress = operation.Progress;
                if (done) CompleteOperation();
                else if (EditorApplication.timeSinceStartup - lastNotify > 0.08)
                {
                    lastNotify = EditorApplication.timeSinceStartup;
                    UpdateStatus();
                }
            }

            if (!disposed && operation == null && retiringOperations.Count == 0 && !processing)
            {
                updatingHooked = false;
                EditorApplication.update -= Poll;
            }
        }

        private void CompleteOperation()
        {
            var completed = operation;
            operation = null;
            if (completed == null) return;
            var transient = new List<Mesh>();
            Dictionary<string, Mesh> accepted = null;
            try
            {
                if (completed.IsFaulted)
                {
                    Fail(completed.Error ?? new InvalidOperationException("The staged decimation failed."));
                    return;
                }
                if (completed.IsCanceled)
                {
                    processing = false;
                    activePlan = null;
                    activeKey = null;
                    UpdateStatus();
                    return;
                }

                var results = completed.TakeResults();
                for (int i = 0; i < results.Length; i++)
                    if (results[i].Mesh) transient.Add(results[i].Mesh);

                if (!IsKeyCurrent(activeKey) || activePlan == null)
                {
                    DestroyMeshes(transient);
                    transient.Clear();
                    processing = false;
                    activePlan = null;
                    activeKey = null;
                    UpdateStatus();
                    return;
                }

                var plan = activePlan;
                var meshes = new Dictionary<string, Mesh>(StringComparer.Ordinal);
                accepted = meshes;
                long after = plan.TotalBefore;
                int changed = 0;
                int rejected = 0;
                for (int i = 0; i < plan.Items.Count && i < results.Length; i++)
                {
                    var item = plan.Items[i];
                    var candidate = results[i].Mesh;
                    bool keepSource = !candidate || candidate == item.Source;
                    string reason = null;
                    if (!keepSource)
                    {
                        if (!OptimizationQualityGate.ValidateMesh(candidate, out reason))
                            keepSource = true;
                        else if (plan.PreserveBlendShapes && item.Source.blendShapeCount > 0 &&
                                 !BlendShapePreservation.Maintained(item.Source, candidate,
                                     item.Target, out reason, plan.RelaxBlendShapes))
                            keepSource = true;
                    }

                    if (keepSource)
                    {
                        if (candidate == item.Source) transient.Remove(candidate);
                        else if (candidate)
                        {
                            rejected++;
                            UnityEngine.Object.DestroyImmediate(candidate);
                            transient.Remove(candidate);
                        }
                        continue;
                    }

                    int achieved = CoreMeshUtility.CountTriangles(candidate);
                    candidate.name = item.Source.name + "_Decimate";
                    candidate.RecalculateBounds();
                    candidate.hideFlags = HideFlags.HideAndDontSave;
                    meshes[item.Path] = candidate;
                    transient.Remove(candidate);
                    after += achieved - item.Before;
                    if (achieved < item.Before) changed++;
                }
                DestroyMeshes(transient);
                transient.Clear();

                try
                {
                    ApplyMeshes(meshes, activeKey);
                    accepted = null;
                }
                catch
                {
                    ClearResult();
                    throw;
                }
                totalAfter = Math.Max(0L, after);
                includedCount = plan.Items.Count;
                changedCount = changed;
                rejectedCount = rejected;
                processing = false;
                progress = 1f;
                UpdateStatus();
            }
            catch (Exception exception)
            {
                DestroyMeshes(transient);
                transient.Clear();
                if (accepted != null) DestroyMeshes(accepted.Values);
                Fail(exception);
            }
            finally
            {
                completed.Dispose();
                activePlan = null;
                activeKey = null;
            }
        }

        private void ApplyMeshes(Dictionary<string, Mesh> meshes, string key)
        {
            if (disposed)
            {
                DestroyMeshes(meshes.Values);
                return;
            }
            if (preview != null && !preview.IsDisposed) preview.SetMeshOverrides(meshes);

            DestroyMeshes(ownedMeshes.Values);
            ownedMeshes.Clear();
            foreach (var pair in meshes)
            {
                if (pair.Key == null || !pair.Value) continue;
                ownedMeshes[pair.Key] = pair.Value;
            }
            appliedKey = key;
        }

        private void Fail(Exception exception)
        {
            if (exception != null) Debug.LogException(exception);
            error = exception != null ? exception.Message : "unknown";
            processing = false;
            if (operation != null)
            {
                operation.Dispose();
                operation = null;
            }
            activePlan = null;
            activeKey = null;
            UpdateStatus();
        }

        private void CancelActive()
        {
            scheduler.Cancel();
            if (operation != null)
            {
                operation.Cancel();
                retiringOperations.Add(operation);
                operation = null;
            }
            activePlan = null;
            activeKey = null;
        }

        private void ClearResult()
        {
            appliedKey = null;
            if (preview != null && !preview.IsDisposed) preview.ClearMeshOverrides();
            DestroyMeshes(ownedMeshes.Values);
            ownedMeshes.Clear();
            totalBefore = 0;
            totalAfter = 0;
            includedCount = 0;
            changedCount = 0;
            rejectedCount = 0;
            requestedTriangles = 0;
            absoluteMode = false;
        }

        private static void DestroyMeshes(IEnumerable<Mesh> meshes)
        {
            foreach (var mesh in meshes)
                if (mesh) UnityEngine.Object.DestroyImmediate(mesh);
        }

        private void UpdateStatus()
        {
            if (preview == null || preview.IsDisposed) return;
            preview.SetStatus(StatusText());
        }

        private string StatusText()
        {
            if (!string.IsNullOrEmpty(error))
                return AdoLocalizer.Format("preview_polygons_failed", error);
            if (!avatar)
                return AdoLocalizer.Get("preview_polygons_choose_avatar");
            if (!CanPreview())
                return AdoLocalizer.Get("preview_polygons_disabled");
            if (processing)
                return AdoLocalizer.Format("preview_polygons_processing", Mathf.RoundToInt(progress * 100f));
            if (appliedKey != null)
            {
                string counts = absoluteMode
                    ? AdoLocalizer.Format("preview_polygons_absolute_counts", requestedTriangles,
                        totalBefore, totalAfter, changedCount, includedCount)
                    : AdoLocalizer.Format("preview_polygons_counts", totalBefore, totalAfter,
                        changedCount, includedCount);
                if (rejectedCount > 0)
                    counts += " " + AdoLocalizer.Format("preview_polygons_kept_source", rejectedCount);
                return counts;
            }
            return AdoLocalizer.Get("preview_polygons_waiting");
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            AssemblyReloadEvents.beforeAssemblyReload -= Dispose;
            EditorApplication.quitting -= Dispose;
            if (updatingHooked)
            {
                EditorApplication.update -= Poll;
                updatingHooked = false;
            }
            scheduler.Dispose();
            CancelActive();
            foreach (var retired in retiringOperations) retired.Dispose();
            retiringOperations.Clear();
            ClearResult();
        }
    }
}
