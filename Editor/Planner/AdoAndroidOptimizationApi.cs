using System;
using System.Collections.Generic;
using System.Threading;
using SHIKI.AvatarOptimization;
using SHIKI.AvatarOptimization.Algorithms;
using SHIKI.AvatarOptimization.Pipeline;
using SHIKI.AvatarOptimization.Pipeline.Passes;
using SHIKI.AvatarOptimization.Safety;
using UnityEngine;

namespace SHIKI.ADO.Editor
{
    /// <summary>
    /// Budget and policy request passed by an external Android build/upload tool to ADO.
    /// Shader/texture conversion and target rank selection are owned by the caller; ADO
    /// focuses on reliably converging geometry, bones, meshes, and Avatar Dynamics within
    /// the specified VRChat Android limits.
    /// </summary>
    [Serializable]
    public sealed class AdoMaterialMergeRequestRule
    {
        [NonSerialized] public Material material;
        public string materialGuid = "";
        public string materialPath = "";
        public string materialName = "";
        public MaterialMergePolicy policy = MaterialMergePolicy.Auto;
        public string groupId = "";
    }

    [Serializable]
    public sealed class AdoAndroidBudgetRequest
    {
        public long maxTriangles = 15000;
        public int maxSkinnedMeshes = 2;
        public int maxBasicMeshes = 2;
        /// <summary>Set &lt; 0 when material merging/shader conversion is handled by the caller.</summary>
        public int maxMaterialSlots = -1;
        public int maxBones = 150;
        public int maxAnimators = 1;
        public int maxPhysBones = 6;
        public int maxAffectedTransforms = 32;
        public int maxPhysBoneColliders = 8;
        public int maxCollisionChecks = 32;
        public int maxContacts = 8;
        public int maxConstraints = 120;
        public int maxConstraintDepth = 35;

        public bool pruneUnsupportedComponents = true;
        public bool useOcclusionRemoval = true;
        public bool useSoftFaceProtection = true;
        public bool allowMaterialMerge = false;
        public bool allowTextureOptimization = false;
        public float targetTextureMemoryMB = 0f;
        public DecimationQualityMode decimationQuality = DecimationQualityMode.Balanced;
        public List<AdoMaterialMergeRequestRule> materialMergeRules = new List<AdoMaterialMergeRequestRule>();
        [NonSerialized] public Func<Material, bool> excludeFromMerge;

        /// <summary>
        /// Creates a request matching the official VRChat Mobile (Android/iOS/Quest)
        /// Performance Rank thresholds. Texture/material conversion defaults to disabled so
        /// the external Android build tool can convert shaders/textures without interference.
        /// </summary>
        public static AdoAndroidBudgetRequest ForRank(AdoPerformanceRank rank)
        {
            switch (rank)
            {
                case AdoPerformanceRank.Excellent:
                    return new AdoAndroidBudgetRequest
                    {
                        maxTriangles = 7500,
                        maxSkinnedMeshes = 1,
                        maxBasicMeshes = 1,
                        maxMaterialSlots = -1,
                        maxBones = 75,
                        maxAnimators = 1,
                        maxPhysBones = 0,
                        maxAffectedTransforms = 0,
                        maxPhysBoneColliders = 0,
                        maxCollisionChecks = 0,
                        maxContacts = 2,
                        maxConstraints = 30,
                        maxConstraintDepth = 5
                    };
                case AdoPerformanceRank.Good:
                    return new AdoAndroidBudgetRequest
                    {
                        maxTriangles = 10000,
                        maxSkinnedMeshes = 1,
                        maxBasicMeshes = 1,
                        maxMaterialSlots = -1,
                        maxBones = 90,
                        maxAnimators = 1,
                        maxPhysBones = 4,
                        maxAffectedTransforms = 16,
                        maxPhysBoneColliders = 4,
                        maxCollisionChecks = 16,
                        maxContacts = 4,
                        maxConstraints = 60,
                        maxConstraintDepth = 15
                    };
                case AdoPerformanceRank.Poor:
                    return new AdoAndroidBudgetRequest
                    {
                        maxTriangles = 20000,
                        maxSkinnedMeshes = 2,
                        maxBasicMeshes = 2,
                        maxMaterialSlots = -1,
                        maxBones = 150,
                        maxAnimators = 2,
                        maxPhysBones = 8,
                        maxAffectedTransforms = 64,
                        maxPhysBoneColliders = 16,
                        maxCollisionChecks = 64,
                        maxContacts = 16,
                        maxConstraints = 150,
                        maxConstraintDepth = 50
                    };
                default: // Medium (VRChat Mobile default Minimum Displayed Performance Rank)
                    return new AdoAndroidBudgetRequest
                    {
                        maxTriangles = 15000,
                        maxSkinnedMeshes = 2,
                        maxBasicMeshes = 2,
                        maxMaterialSlots = -1,
                        maxBones = 150,
                        maxAnimators = 1,
                        maxPhysBones = 6,
                        maxAffectedTransforms = 32,
                        maxPhysBoneColliders = 8,
                        maxCollisionChecks = 32,
                        maxContacts = 8,
                        maxConstraints = 120,
                        maxConstraintDepth = 35
                    };
            }
        }

        public AndroidComplianceLimits ToComplianceLimits()
        {
            return new AndroidComplianceLimits
            {
                maxTriangles = maxTriangles,
                maxSkinnedMeshes = maxSkinnedMeshes,
                maxBasicMeshes = maxBasicMeshes,
                maxMaterialSlots = allowMaterialMerge ? maxMaterialSlots : -1,
                maxBones = maxBones,
                maxAnimators = maxAnimators,
                maxPhysBones = maxPhysBones,
                maxAffectedTransforms = maxAffectedTransforms,
                maxPhysBoneColliders = maxPhysBoneColliders,
                maxCollisionChecks = maxCollisionChecks,
                maxContacts = maxContacts,
                maxConstraints = maxConstraints,
                maxConstraintDepth = maxConstraintDepth,
                pruneUnsupportedComponents = pruneUnsupportedComponents
            };
        }
    }

    public sealed class AdoAndroidComplianceResult
    {
        public GameObject OptimizedAvatar;
        public bool AllLimitsMet;
        public AvatarMetricsSnapshot Before;
        public AvatarMetricsSnapshot After;
        public AndroidComplianceReport Compliance;
        public OptimizationReport PipelineReport;
        public readonly List<string> Violations = new List<string>();
    }

    /// <summary>
    /// External entry point for Android auto-build/upload tools invoking ADO to converge
    /// avatar geometry, bones, meshes, and Avatar Dynamics within VRChat Android limits.
    /// </summary>
    public static class AdoAndroidOptimizationApi
    {
        public static AdoAndroidComplianceResult OptimizeForAndroid(GameObject avatarRoot,
            AdoAndroidBudgetRequest request = null, bool cloneAvatar = true,
            CancellationToken cancellationToken = default)
        {
            if (!avatarRoot) throw new ArgumentNullException(nameof(avatarRoot));
            request = request ?? AdoAndroidBudgetRequest.ForRank(AdoPerformanceRank.Medium);
            cancellationToken.ThrowIfCancellationRequested();

            GameObject working = cloneAvatar
                ? UnityEngine.Object.Instantiate(avatarRoot)
                : avatarRoot;
            if (cloneAvatar) working.name = avatarRoot.name + "_AndroidOptimized";

            var before = CoreAvatarAnalyzer.Analyze(working);
            var limits = request.ToComplianceLimits();
            var compliance = new AndroidComplianceReport();
            var preReport = new OptimizationReport { avatarName = working.name };

            if (request.pruneUnsupportedComponents)
            {
                compliance.unsupportedComponentsRemoved =
                    AndroidComplianceOptimizer.PruneUnsupportedAndroidComponents(working, preReport);
            }

            var config = BuildConfig(request);
            var passes = DefaultOptimizationPasses.Create(config);
            var pipelineReport = OptimizationPipeline.Run(working, config, passes, cancellationToken);

            for (int i = 0; i < preReport.findings.Count; i++)
                pipelineReport.findings.Insert(i, preReport.findings[i]);

            AndroidComplianceOptimizer.EnforceAvatarDynamicsLimits(working, limits, pipelineReport, compliance);

            var clones = new AssetCloneRegistry();
            if (limits.maxSkinnedMeshes > 0)
            {
                AndroidComplianceOptimizer.EnforceSkinnedMeshLimit(working, limits.maxSkinnedMeshes,
                    pipelineReport, clones);
            }

            if (limits.maxBones > 0)
            {
                compliance.bonesMergedForLimit =
                    AndroidComplianceOptimizer.EnforceBoneLimit(working, limits.maxBones, pipelineReport, clones);
            }

            var evaluated = AndroidComplianceOptimizer.EvaluateCompliance(working, limits);
            evaluated.unsupportedComponentsRemoved = compliance.unsupportedComponentsRemoved;
            evaluated.physBonesRemoved = compliance.physBonesRemoved;
            evaluated.collidersRemoved = compliance.collidersRemoved;
            evaluated.contactsRemoved = compliance.contactsRemoved;
            evaluated.constraintsRemoved = compliance.constraintsRemoved;
            evaluated.bonesMergedForLimit = compliance.bonesMergedForLimit;

            var after = CoreAvatarAnalyzer.Analyze(working);
            var result = new AdoAndroidComplianceResult
            {
                OptimizedAvatar = working,
                AllLimitsMet = evaluated.allLimitsMet,
                Before = before,
                After = after,
                Compliance = evaluated,
                PipelineReport = pipelineReport
            };
            result.Violations.AddRange(evaluated.violations);
            return result;
        }

        /// <summary>
        /// Size-driven re-optimization for a caller that measured the built bundle. The avatar must
        /// already be a Copy-on-Write working copy; no source asset is modified.
        /// </summary>
        public static AdoSizeReoptimizationResult ReoptimizeForSize(GameObject avatarRoot,
            AdoAndroidBudgetRequest request, long measuredBytes, long limitBytes, int attempt,
            CancellationToken cancellationToken = default) =>
            AdoSizeReoptimizer.Reoptimize(avatarRoot, request, measuredBytes, limitBytes, attempt,
                cancellationToken);

        /// <summary>Plan-only variant used by the VRCSDK bridge to log a re-optimization plan.</summary>
        public static AdoSizeReoptimizationPlan CreateSizeReoptimizationPlan(GameObject avatarRoot,
            AdoAndroidBudgetRequest request, long measuredBytes, long limitBytes, int attempt,
            CancellationToken cancellationToken = default) =>
            AdoSizeReoptimizer.CreatePlan(avatarRoot, request, measuredBytes, limitBytes, attempt,
                cancellationToken);

        public static OptimizationConfig BuildConfig(AdoAndroidBudgetRequest request)
        {
            request = request ?? AdoAndroidBudgetRequest.ForRank(AdoPerformanceRank.Medium);
            return new OptimizationConfig
            {
                removeHiddenObjects = true,
                optimizeBlendShapes = true,
                freezeConstantBlendShapes = true,
                removeZeroDeltaBlendShapes = true,
                mergeEquivalentBlendShapes = true,
                trimUnusedSkinBones = true,
                removeCoveredFaces = request.useOcclusionRemoval,
                checkCoveredFacesInPoses = request.useOcclusionRemoval,
                reducePolygons = request.maxTriangles > 0,
                decimatePolygons = request.maxTriangles > 0,
                decimateAutoAdjust = request.maxTriangles > 0,
                decimateTargetTriangles = (int)Math.Min(int.MaxValue, Math.Max(1L, request.maxTriangles)),
                decimateRatio = 0.25f,
                decimatePreserveSeams = true,
                decimationQualityMode = request.decimationQuality,
                decimateUseSoftFaceProtection = request.useSoftFaceProtection,
                decimateAllowAdaptiveRelaxation = true,
                decimateRelaxBlendShapeThreshold = true,
                decimateSkipCoarseBoundaryDriftReject = true,
                conservativeReferenceProtection = false,
                preserveBlendShapesDuringOptimization = true,
                mergeSkinnedMeshes = request.maxSkinnedMeshes > 0,
                mergeStaticMeshesIntoSkinned = request.maxBasicMeshes >= 0 || request.maxSkinnedMeshes > 0,
                smrMergeMaxBoundsVolumeRatio = 100f,
                optimizeAnimators = true,
                boneMergeMode = request.maxBones > 0 ? BoneMergeMode.Auto : BoneMergeMode.Keep,
                autoBoneMergeOutfitOnly = false,
                preserveHumanoidBones = true,
                preservePhysicsBones = true,
                preserveConstraintBones = true,
                preserveAnimatedBones = true,
                optimizePhysBones = true,
                mergeCompatiblePhysBones = true,
                physBoneMergeMode = PhysBoneMergeMode.AllCompatibleGroups,
                replacePhysBoneEndBones = true,
                deduplicatePhysBoneColliders = true,
                optimizeMaterials = request.allowMaterialMerge,
                mergeEquivalentMaterials = request.allowMaterialMerge,
                atlasCompatibleMaterials = request.allowMaterialMerge,
                materialMergeRules = ToCoreMaterialRules(request.materialMergeRules),
                excludeFromMerge = request.excludeFromMerge,
                optimizeTextures = request.allowTextureOptimization,
                targetTextureMemoryMB = request.targetTextureMemoryMB,
                resizeTextures = false
            };
        }

        private static List<MaterialMergeRule> ToCoreMaterialRules(
            List<AdoMaterialMergeRequestRule> rules)
        {
            var result = new List<MaterialMergeRule>();
            if (rules == null) return result;
            foreach (var rule in rules)
            {
                if (rule == null) continue;
                result.Add(new MaterialMergeRule
                {
                    material = rule.material,
                    materialGuid = rule.materialGuid ?? "",
                    materialPath = rule.materialPath ?? "",
                    materialName = rule.materialName ?? "",
                    policy = rule.policy,
                    groupId = rule.groupId ?? ""
                });
            }
            return result;
        }
    }
}
