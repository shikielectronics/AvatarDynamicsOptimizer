using System;
using System.Collections.Generic;
using SHIKI.ADO;
using SHIKI.AvatarOptimization;
using SHIKI.AvatarOptimization.Safety;
using UnityEngine;

namespace SHIKI.ADO.Editor
{
    [Serializable]
    public sealed class AdoUnmetReason
    {
        public string metric = "";
        public float current;
        public float limit;
        public string reason = "";

        public AdoUnmetReason() { }

        public AdoUnmetReason(string metric, float current, float limit, string reason)
        {
            this.metric = metric ?? "";
            this.current = current;
            this.limit = limit;
            this.reason = reason ?? "";
        }
    }

    public sealed class AutoBudgetPlanResult
    {
        public PerformanceRankBudget Budget;
        public AvatarMetricsSnapshot Before;
        public AvatarMetricsSnapshot Predicted;
        public AdoProfileData Profile;
        public bool TargetAlreadyMet;
        public bool TargetAchieved;
        public string Summary = "";
        public readonly List<string> AppliedOptimizations = new List<string>();
        public readonly List<AdoUnmetReason> UnmetReasons = new List<AdoUnmetReason>();
    }

    /// <summary>
    /// ADO-only automatic target planner. Starting from the current metrics it enables the
    /// minimum set of optimizations needed to reach the chosen rank, in minimal quality-loss
    /// order, and reports honest unmet reasons when safety floors make the target impossible.
    /// It never runs the pipeline; it produces an applied AdoProfileData plan.
    /// </summary>
    public static class AdoAutoBudgetPlanner
    {
        private const float MinimumTriangleRatio = 0.05f;
        private const float MinimumBoneRatio = 0.10f;

        public static AutoBudgetPlanResult Plan(GameObject avatar, AdoProfileData baseProfile,
            PerformanceRankProfile rankProfile, AdoPerformancePlatform platform,
            AdoPerformanceRank rank, PerformanceRankBudget customBudget = null, bool clusterVrm1 = false)
        {
            var scan = CreatePlan(avatar, baseProfile, rankProfile, platform, rank, customBudget, clusterVrm1);
            while (!scan.Step()) { }
            if (scan.IsCancelled || !scan.IsComplete || scan.Result == null)
                throw new InvalidOperationException("The automatic budget plan did not complete.");
            return scan.Result;
        }

        public static PlanScan CreatePlan(GameObject avatar, AdoProfileData baseProfile,
            PerformanceRankProfile rankProfile, AdoPerformancePlatform platform,
            AdoPerformanceRank rank, PerformanceRankBudget customBudget = null, bool clusterVrm1 = false)
        {
            if (!avatar) throw new ArgumentNullException(nameof(avatar));
            return new PlanScan(avatar, baseProfile, rankProfile, platform, rank, customBudget, clusterVrm1);
        }

        public sealed class PlanScan
        {
            private enum Phase
            {
                Metrics,
                Evaluate,
                ZeroLoss,
                Triangles,
                TriangleGraph,
                SkinnedMeshes,
                MaterialSlots,
                TextureMemory,
                Bones,
                PhysBones,
                Finalize,
                Complete,
                Cancelled
            }

            private readonly GameObject avatar;
            private readonly AdoProfileData baseProfile;
            private readonly PerformanceRankProfile rankProfile;
            private readonly AdoPerformancePlatform platform;
            private readonly AdoPerformanceRank rank;
            private readonly PerformanceRankBudget customBudget;
            private readonly bool clusterVrm1;
            private readonly CoreAvatarAnalyzer.MetricsScan metricsScan;
            private Phase phase = Phase.Metrics;
            private PerformanceRankBudget budget;
            private AvatarMetricsSnapshot before;
            private AvatarMetricsSnapshot predicted;
            private AdoProfileData profile;
            private AutoBudgetPlanResult result;
            private HashSet<AdoMetricKind> excess;
            private AvatarReferenceGraph.BuildScan triangleGraphScan;
            private long triangleSafetyFloor;

            internal PlanScan(GameObject avatar, AdoProfileData baseProfile,
                PerformanceRankProfile rankProfile, AdoPerformancePlatform platform,
                AdoPerformanceRank rank, PerformanceRankBudget customBudget, bool clusterVrm1)
            {
                this.avatar = avatar;
                this.baseProfile = CloneProfile(baseProfile ?? new AdoProfileData());
                this.rankProfile = rankProfile ?? PerformanceRankProfile.CreateDefault();
                this.platform = platform;
                this.rank = rank;
                this.customBudget = customBudget;
                this.clusterVrm1 = clusterVrm1;
                metricsScan = CoreAvatarAnalyzer.CreateScan(avatar);
            }

            public AutoBudgetPlanResult Result => result;
            public bool IsComplete => phase == Phase.Complete;
            public bool IsCancelled => phase == Phase.Cancelled;
            public string Stage => phase.ToString();

            public float Progress
            {
                get
                {
                    switch (phase)
                    {
                        case Phase.Metrics: return 0.05f;
                        case Phase.Evaluate: return 0.12f;
                        case Phase.ZeroLoss: return 0.18f;
                        case Phase.Triangles: return 0.20f;
                        case Phase.TriangleGraph:
                            return 0.22f + 0.28f * (triangleGraphScan != null
                                ? triangleGraphScan.Progress : 0f);
                        case Phase.SkinnedMeshes: return 0.52f;
                        case Phase.MaterialSlots: return 0.62f;
                        case Phase.TextureMemory: return 0.72f;
                        case Phase.Bones: return 0.82f;
                        case Phase.PhysBones: return 0.90f;
                        case Phase.Finalize: return 0.97f;
                        case Phase.Complete: return 1f;
                        default: return 0f;
                    }
                }
            }

            public void Cancel()
            {
                if (IsComplete || IsCancelled) return;
                phase = Phase.Cancelled;
                metricsScan.Cancel();
                triangleGraphScan?.Cancel();
                triangleGraphScan = null;
                result = null;
                profile = null;
                predicted = null;
                excess = null;
            }

            public bool Step()
            {
                if (IsComplete || IsCancelled) return true;
                if (!avatar)
                {
                    Cancel();
                    return true;
                }

                switch (phase)
                {
                    case Phase.Metrics:
                        if (!metricsScan.Step(8, 16, 64)) return false;
                        if (metricsScan.IsCancelled)
                        {
                            Cancel();
                            return true;
                        }
                        if (!metricsScan.IsComplete) return false;
                        before = metricsScan.Snapshot;
                        budget = customBudget ?? rankProfile.GetBudget(platform, rank, clusterVrm1);
                        profile = CloneProfile(baseProfile);
                        ResetOptimizationFlags(profile);
                        result = new AutoBudgetPlanResult
                        {
                            Budget = budget,
                            Before = before,
                            Profile = profile,
                            Predicted = CopyMetrics(before)
                        };
                        var statuses = budget.Evaluate(before);
                        excess = new HashSet<AdoMetricKind>();
                        foreach (var status in statuses)
                            if (status.Exceeds) excess.Add(status.Kind);
                        predicted = result.Predicted;
                        phase = Phase.Evaluate;
                        return false;
                    case Phase.Evaluate:
                        result.TargetAlreadyMet = excess.Count == 0;
                        if (result.TargetAlreadyMet)
                        {
                            result.TargetAchieved = true;
                            result.Summary = "All metrics already meet the selected budget.";
                            phase = Phase.Complete;
                            return true;
                        }
                        phase = Phase.ZeroLoss;
                        return false;
                    case Phase.ZeroLoss:
                        // Zero-loss tier. These never change the rendered silhouette.
                        profile.removeHiddenObjects = true;
                        profile.optimizeBlendShapes = true;
                        profile.trimUnusedSkinBones = true;
                        AddApplied(result, "HiddenObjectPrune");
                        AddApplied(result, "BlendShapeOptimize");
                        AddApplied(result, "OrphanArmaturePrune");
                        AddApplied(result, "SkinPaletteTrim");
                        phase = Phase.Triangles;
                        return false;
                    case Phase.Triangles:
                        if (excess.Contains(AdoMetricKind.Triangles))
                        {
                            float ratio = budget.triangles <= 0
                                ? MinimumTriangleRatio
                                : Mathf.Clamp((float)budget.triangles / Mathf.Max(1f, before.triangles),
                                    MinimumTriangleRatio, 1f);
                            triangleSafetyFloor = (long)Math.Ceiling(
                                before.triangles * (double)MinimumTriangleRatio);
                            int explicitTarget = (int)Math.Min(int.MaxValue,
                                Math.Max(1L, Math.Max((long)budget.triangles, triangleSafetyFloor)));
                            profile.reducePolygons = true;
                            profile.decimatePolygons = true;
                            profile.appearanceAwareReduction = false;
                            profile.removeCoveredFaces = true;
                            profile.checkCoveredFacesInPoses = true;
                            profile.decimateRatio = ratio;
                            profile.decimateTargetTriangles = explicitTarget;
                            profile.decimateAutoAdjust = true;
                            // Rank limits must actually be reached: relax the face/shape
                            // protections that otherwise leave the plan above budget.
                            profile.decimatePerformancePriority = true;
                            AddApplied(result, "PoseCheckedOcclusion");
                            AddApplied(result, "MeshDecimation");
                            triangleGraphScan = AvatarReferenceGraph.CreateBuild(avatar,
                                profile.conservativeReferenceProtection);
                            phase = Phase.TriangleGraph;
                            return false;
                        }
                        phase = Phase.SkinnedMeshes;
                        return false;
                    case Phase.TriangleGraph:
                        if (triangleGraphScan == null)
                        {
                            phase = Phase.SkinnedMeshes;
                            return false;
                        }
                        if (!triangleGraphScan.Step()) return false;
                        if (triangleGraphScan.IsCancelled)
                        {
                            Cancel();
                            return true;
                        }
                        var graph = triangleGraphScan.Graph;
                        triangleGraphScan = null;

                        // Reuse the same planner the pipeline executes so the prediction reflects fixed,
                        // protected, unreadable and user-locked renderers instead of a raw ratio.
                        var planningConfig = AdoRunner.ToCoreConfig(profile);
                        var externallyFixed = new HashSet<string>(StringComparer.Ordinal);
                        // Performance priority replaces the reference-graph hard protection with
                        // soft per-vertex importance, exactly like ExecuteAbsoluteTarget.
                        if (!planningConfig.decimateUseSoftFaceProtection)
                        {
                            foreach (var renderer in avatar.GetComponentsInChildren<Renderer>(true))
                            {
                                if (!renderer || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                                if (graph.IsProtected(renderer, ProtectionScope.MeshGeometry))
                                    externallyFixed.Add(HierarchyId.Of(avatar.transform, renderer.transform));
                            }
                        }
                        var plan = DecimateTargetPlanner.Calculate(avatar, planningConfig, true,
                            externallyFixed, true);
                        predicted.triangles = plan.estimatedTriangles;
                        if (predicted.triangles > budget.triangles)
                        {
                            AddUnmet(result, AdoMetricKind.Triangles, predicted.triangles,
                                budget.triangles, DescribeTriangleShortfall(plan, budget.triangles,
                                    triangleSafetyFloor, before.triangles));
                        }
                        phase = Phase.SkinnedMeshes;
                        return false;
                    case Phase.SkinnedMeshes:
                        if (excess.Contains(AdoMetricKind.SkinnedMeshes))
                        {
                            profile.mergeSkinnedMeshes = true;
                            AddApplied(result, "SkinnedMeshMerge");
                            predicted.skinnedMeshRenderers = Math.Max(1,
                                Mathf.CeilToInt(before.skinnedMeshRenderers * 0.5f));
                        }
                        phase = Phase.MaterialSlots;
                        return false;
                    case Phase.MaterialSlots:
                        if (excess.Contains(AdoMetricKind.MaterialSlots))
                        {
                            profile.optimizeMaterials = true;
                            profile.mergeEquivalentMaterials = true;
                            profile.atlasCompatibleMaterials = true;
                            AddApplied(result, "MaterialMerge");
                            AddApplied(result, "SafeMaterialAtlas");
                            predicted.materialSlots = Math.Max(1,
                                Mathf.CeilToInt(before.materialSlots * 0.5f));
                        }
                        phase = Phase.TextureMemory;
                        return false;
                    case Phase.TextureMemory:
                        if (excess.Contains(AdoMetricKind.TextureMemoryMB))
                        {
                            profile.optimizeTextures = true;
                            profile.removeUnusedTextureProperties = true;
                            profile.simplifySolidAndFlatTextures = true;
                            profile.deduplicateTextures = true;
                            profile.cropUnusedTextureUv = true;
                            profile.targetTextureMemoryMB = Mathf.Max(1, budget.textureMemoryMB);
                            AddApplied(result, "SolidAndDuplicateTexture");
                            AddApplied(result, "TextureUvCrop");
                            AddApplied(result, "TextureVramBudget");
                            predicted.textureBytesEstimate = (long)budget.textureMemoryMB * 1024L * 1024L;
                        }
                        phase = Phase.Bones;
                        return false;
                    case Phase.Bones:
                        if (excess.Contains(AdoMetricKind.Bones))
                        {
                            profile.trimUnusedSkinBones = true;
                            float ratio = budget.bones <= 0
                                ? MinimumBoneRatio
                                : Mathf.Clamp((float)budget.bones / Mathf.Max(1, before.bones),
                                    MinimumBoneRatio, 1f);
                            profile.boneMergeMode = (int)BoneMergeMode.Auto;
                            profile.boneRemainingRatio = ratio;
                            AddApplied(result, "BoneMerge");
                            predicted.bones = ratio <= MinimumBoneRatio
                                ? Mathf.Max(1, Mathf.CeilToInt(before.bones * ratio))
                                : Mathf.Min(before.bones, budget.bones);
                            if (ratio <= MinimumBoneRatio && predicted.bones > budget.bones)
                            {
                                AddUnmet(result, AdoMetricKind.Bones, predicted.bones, budget.bones,
                                    "Bone count below the humanoid/constraint safety floor; merging further would break the rig.");
                            }
                        }
                        phase = Phase.PhysBones;
                        return false;
                    case Phase.PhysBones:
                        if (excess.Contains(AdoMetricKind.PhysBones) ||
                            excess.Contains(AdoMetricKind.AffectedTransforms))
                        {
                            profile.optimizePhysBones = true;
                            profile.mergeCompatiblePhysBones = true;
                            profile.replacePhysBoneEndBones = true;
                            profile.deduplicatePhysBoneColliders = true;
                            AddApplied(result, "PhysBoneOptimize");
                            AddApplied(result, "PhysBoneEndpointReplace");
                            predicted.physBones = Math.Max(1,
                                Mathf.CeilToInt(before.physBones * 0.5f));
                            predicted.affectedTransforms = Math.Max(1,
                                Mathf.CeilToInt(before.affectedTransforms * 0.5f));
                            if (budget.physBones <= 0 && before.physBones > 0)
                            {
                                predicted.physBones = before.physBones;
                                AddUnmet(result, AdoMetricKind.PhysBones, before.physBones, budget.physBones,
                                    "VRChat Android Excellent requires 0 PhysBones; removing every dynamic component would change the avatar.");
                            }
                        }
                        phase = Phase.Finalize;
                        return false;
                    case Phase.Finalize:
                        // Honest final validation against the budget using the estimated metrics.
                        foreach (var status in budget.Evaluate(predicted))
                        {
                            if (!status.Exceeds) continue;
                            if (result.UnmetReasons.Exists(x => x.metric == status.Kind.ToString())) continue;
                            AddUnmet(result, status.Kind, status.Current, status.Limit,
                                $"{status.Kind} remains above the {budget.label} limit after the safest available optimizations.");
                        }

                        result.TargetAchieved = result.UnmetReasons.Count == 0;
                        result.Summary = result.TargetAchieved
                            ? $"Plan predicts the avatar reaches {budget.label} with {result.AppliedOptimizations.Count} optimizations."
                            : $"Plan cannot fully reach {budget.label}; {result.UnmetReasons.Count} safety-limited metric(s) remain.";
                        phase = Phase.Complete;
                        return true;
                    default:
                        return true;
                }
            }
        }

        public static void ApplyToProfile(AdoProfileData target, AutoBudgetPlanResult result)
        {
            if (target == null || result == null || result.Profile == null) return;
            JsonUtility.FromJsonOverwrite(JsonUtility.ToJson(result.Profile), target);
        }

        private static string DescribeTriangleShortfall(DecimateTargetPlanner.Plan plan, float limit,
            long safetyFloor, long sourceTriangles)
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
            string fixedText = fixedParts.Count == 0 ? "none" : string.Join(", ", fixedParts);
            string floorText = safetyFloor > limit
                ? " The " + (MinimumTriangleRatio * 100f).ToString("F0") +
                  "% safety floor raises the practical target to " + safetyFloor + "."
                : "";
            return "Triangles cannot be reduced to " + limit + " without an unsafe collapse: planned " +
                plan.estimatedTriangles + " from " + sourceTriangles + " (fixed load " + plan.fixedTriangles +
                " [" + fixedText + "], adjustable floor " + plan.adjustableMinimumTriangles + ")." + floorText;
        }

        private static void AddApplied(AutoBudgetPlanResult result, string optimization)
        {
            if (!result.AppliedOptimizations.Contains(optimization))
                result.AppliedOptimizations.Add(optimization);
        }

        private static void AddUnmet(AutoBudgetPlanResult result, AdoMetricKind kind, float current,
            float limit, string reason)
        {
            result.UnmetReasons.Add(new AdoUnmetReason(kind.ToString(), current, limit, reason));
        }

        private static AdoProfileData CloneProfile(AdoProfileData source) =>
            JsonUtility.FromJson<AdoProfileData>(JsonUtility.ToJson(source ?? new AdoProfileData()));

        private static void ResetOptimizationFlags(AdoProfileData profile)
        {
            profile.removeHiddenObjects = false;
            profile.removeCoveredFaces = false;
            profile.checkCoveredFacesInPoses = false;
            profile.reducePolygons = false;
            profile.decimateRatio = 1f;
            profile.decimateAutoAdjust = false;
            profile.decimatePerformancePriority = false;
            profile.trimUnusedSkinBones = false;
            profile.boneMergeMode = 0;
            profile.boneRemainingRatio = 1f;
            profile.optimizeBlendShapes = false;
            profile.mergeSkinnedMeshes = false;
            profile.optimizePhysBones = false;
            profile.resizeTextures = false;
            profile.optimizeTextures = false;
            profile.optimizeMaterials = false;
            profile.targetTextureMemoryMB = 0f;
            profile.cropUnusedTextureUv = true;
            profile.deduplicateTextures = true;
            profile.simplifySolidAndFlatTextures = true;
            profile.removeUnusedTextureProperties = true;
            profile.mergeEquivalentMaterials = true;
            profile.atlasCompatibleMaterials = true;
        }

        private static AvatarMetricsSnapshot CopyMetrics(AvatarMetricsSnapshot source)
        {
            return new AvatarMetricsSnapshot
            {
                avatarName = source.avatarName,
                triangles = source.triangles,
                vertices = source.vertices,
                renderers = source.renderers,
                skinnedMeshRenderers = source.skinnedMeshRenderers,
                meshRenderers = source.meshRenderers,
                materials = source.materials,
                materialSlots = source.materialSlots,
                bones = source.bones,
                blendShapes = source.blendShapes,
                physBones = source.physBones,
                colliders = source.colliders,
                affectedTransforms = source.affectedTransforms,
                textureBytesEstimate = source.textureBytesEstimate
            };
        }
    }
}
