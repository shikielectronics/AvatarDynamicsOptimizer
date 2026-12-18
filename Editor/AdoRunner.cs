using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using SHIKI.ADO;
using SHIKI.AvatarOptimization;
using SHIKI.AvatarOptimization.Pipeline;
using SHIKI.AvatarOptimization.Pipeline.Passes;
using UnityEngine;

namespace SHIKI.ADO.Editor
{
    public static class AdoRunner
    {
        public static AdoAvatarOptimizer FindOptimizerComponent(GameObject avatarRoot)
        {
            if (!avatarRoot) return null;
            return avatarRoot.GetComponentInChildren<AdoAvatarOptimizer>(true);
        }

        public static OptimizationConfig ToCoreConfig(AdoProfileData profile)
        {
            profile ??= new AdoProfileData();
            var config = new OptimizationConfig
            {
                reducePolygons = profile.reducePolygons,
                decimatePolygons = profile.decimatePolygons,
                appearanceAwareReduction = profile.appearanceAwareReduction,
                decimateRatio = profile.decimateRatio,
                decimateTargetTriangles = profile.decimateTargetTriangles,
                appearanceTargetTriangles = profile.targetTriangles,
                decimateAutoAdjust = profile.decimateAutoAdjust,
                decimatePreserveSeams = profile.decimatePreserveSeams,
                decimateDisabledRendererIds = Copy(profile.decimateDisabledRendererIds),
                decimateLockedRendererIds = Copy(profile.decimateLockedRendererIds),
                decimateAutoManagedRendererIds = Copy(profile.decimateAutoManagedRendererIds),
                defaultMeshProtection = (MeshProtection)Mathf.Clamp(profile.defaultMeshProtection, 0, 2),
                decimateSelectedOnly = profile.decimateSelectedOnly,
                decimateRendererIds = Copy(profile.decimateRendererIds),
                appearance = ToCoreAppearance(profile.appearance),
                removeHiddenObjects = profile.removeHiddenObjects,
                removeCoveredFaces = profile.removeCoveredFaces,
                checkCoveredFacesInPoses = profile.checkCoveredFacesInPoses,
                coverMaxDistance = profile.coverMaxDistance,
                coverBoundaryRings = profile.coverBoundaryRings,
                coverProtectMorphVertices = profile.coverProtectMorphVertices,
                compactMeshes = profile.compactMeshes,
                preserveBlendShapesDuringOptimization = profile.preserveBlendShapesDuringOptimization,
                trimUnusedSkinBones = profile.trimUnusedSkinBones,
                optimizeBlendShapes = profile.optimizeBlendShapes,
                freezeConstantBlendShapes = profile.freezeConstantBlendShapes,
                removeZeroDeltaBlendShapes = profile.removeZeroDeltaBlendShapes,
                mergeEquivalentBlendShapes = profile.mergeEquivalentBlendShapes,
                mergeSkinnedMeshes = profile.mergeSkinnedMeshes,
                smrMergeMaxBoundsVolumeRatio = profile.smrMergeMaxBoundsVolumeRatio,
                optimizePhysBones = profile.optimizePhysBones,
                mergeCompatiblePhysBones = profile.mergeCompatiblePhysBones,
                physBoneMergeMode = (PhysBoneMergeMode)Mathf.Clamp(profile.physBoneMergeMode, 0, 1),
                replacePhysBoneEndBones = profile.replacePhysBoneEndBones,
                deduplicatePhysBoneColliders = profile.deduplicatePhysBoneColliders,
                boneMergeMode = (BoneMergeMode)Mathf.Clamp(profile.boneMergeMode, 0, 3),
                selectedBoneMergePaths = Copy(profile.selectedBoneMergePaths),
                boneRemainingRatio = profile.boneRemainingRatio,
                boneAutoMaxAverageWeight = profile.boneAutoMaxAverageWeight,
                preserveHumanoidBones = profile.preserveHumanoidBones,
                autoBoneMergeOutfitOnly = profile.autoBoneMergeOutfitOnly,
                allowUnsafeBodyBoneMerge = profile.allowUnsafeBodyBoneMerge,
                preservePhysicsBones = profile.preservePhysicsBones,
                preserveConstraintBones = profile.preserveConstraintBones,
                preserveAnimatedBones = profile.preserveAnimatedBones,
                preserveBranchingBones = profile.preserveBranchingBones,
                removeMergedBoneTransforms = profile.removeMergedBoneTransforms,
                resizeTextures = profile.resizeTextures,
                maxTextureSize = profile.maxTextureSize,
                decimationQualityMode = (DecimationQualityMode)Mathf.Clamp(profile.decimationQualityMode, 0, 2),
                optimizeTextures = profile.optimizeTextures,
                removeUnusedTextureProperties = profile.removeUnusedTextureProperties,
                simplifySolidAndFlatTextures = profile.simplifySolidAndFlatTextures,
                deduplicateTextures = profile.deduplicateTextures,
                cropUnusedTextureUv = profile.cropUnusedTextureUv,
                targetTextureMemoryMB = profile.targetTextureMemoryMB,
                optimizeMaterials = profile.optimizeMaterials,
                mergeEquivalentMaterials = profile.mergeEquivalentMaterials,
                atlasCompatibleMaterials = profile.atlasCompatibleMaterials,
                atlasMaxSize = profile.atlasMaxSize,
                atlasPadding = profile.atlasPadding,
                materialMergeRules = profile.materialMergeRules?.Where(rule => rule != null)
                    .Select(ToCoreMaterialRule).ToList() ?? new List<MaterialMergeRule>(),
                conservativeReferenceProtection = profile.conservativeReferenceProtection,
                meshRules = profile.meshRules?.Where(rule => rule != null).Select(ToCoreRule).ToList()
                    ?? new List<MeshOptimizationRule>(),
                excludedObjectIds = Copy(profile.excludedObjectIds),
                disabledPhysBoneIds = Copy(profile.disabledPhysBoneIds),
                outputFolder = string.IsNullOrEmpty(profile.outputFolder) ? "Assets/ADO_Generated" : profile.outputFolder
            };
            if (profile.decimatePerformancePriority)
                MeshDecimationRules.SetPerformancePriority(config, true);
            if (profile.decimatePerformancePriority && profile.reducePolygons && profile.decimatePolygons)
                config.decimateAutoAdjust = true;
            return config;
        }

        public static MeshOptimizationRule ToCoreRule(AdoMeshRule rule)
        {
            if (rule == null) return null;
            return new MeshOptimizationRule
            {
                rendererId = rule.rendererId ?? "",
                useCustomProtection = rule.useCustomProtection,
                protection = (MeshProtection)Mathf.Clamp(rule.protection, 0, 2),
                occlusionRole = (OcclusionRole)Mathf.Clamp(rule.occlusionRole, 0, 3),
                coverUseCurrentMorphPose = rule.coverUseCurrentMorphPose,
                coverTightFit = rule.coverTightFit,
                coverFixedBlendShapes = Copy(rule.coverFixedBlendShapes),
                triangleRatio = rule.triangleRatio,
                maxEdgeLength = rule.maxEdgeLength,
                useCustomDecimateRatio = rule.useCustomDecimateRatio,
                decimateRatio = rule.decimateRatio,
                useTargetTriangles = rule.useTargetTriangles,
                targetTriangles = rule.targetTriangles,
                removeInsideBox = rule.removeInsideBox,
                localRemovalBox = rule.localRemovalBox,
                removalBoxes = rule.removalBoxes?.Where(box => box != null)
                    .Select(box => new RemovalBoxRule
                    {
                        name = box.name,
                        enabled = box.enabled,
                        bounds = box.bounds
                    }).ToList() ?? new List<RemovalBoxRule>(),
                protectBlendShapes = rule.protectBlendShapes
            };
        }

        public static MaterialMergeRule ToCoreMaterialRule(AdoMaterialRule rule)
        {
            if (rule == null) return null;
            return new MaterialMergeRule
            {
                materialGuid = rule.materialGuid ?? "",
                materialPath = rule.materialPath ?? "",
                materialName = rule.materialName ?? "",
                policy = (MaterialMergePolicy)Mathf.Clamp(rule.policy, 0, 2),
                groupId = rule.groupId ?? ""
            };
        }

        private static AppearanceReductionConfig ToCoreAppearance(AdoAppearanceSettings settings)
        {
            if (settings == null) return new AppearanceReductionConfig();
            return new AppearanceReductionConfig
            {
                maxSurfaceError = settings.maxSurfaceError,
                maxDeformationError = settings.maxDeformationError,
                maxUvError = settings.maxUvError,
                maxNormalAngle = settings.maxNormalAngle,
                samplesPerMesh = settings.samplesPerMesh
            };
        }

        private static List<string> Copy(List<string> values) =>
            values == null ? new List<string>() : new List<string>(values);

        public static OptimizationReport RunInPlace(GameObject workingRoot, AdoProfileData profile,
            AdoExecutionSource source, CancellationToken cancellationToken = default)
        {
            return RunInPlace(workingRoot, profile, source, cancellationToken, out _);
        }

        public static OptimizationReport RunInPlace(GameObject workingRoot, AdoProfileData profile,
            AdoExecutionSource source, CancellationToken cancellationToken,
            out OptimizationPipelineMetrics metrics)
        {
            if (!workingRoot) throw new ArgumentNullException(nameof(workingRoot));
            var config = ToCoreConfig(profile);
            var report = CoreOptimizationRunner.RunInPlace(workingRoot, config, null, cancellationToken, out metrics);
            StripAdoComponents(workingRoot);
            AdoExecutionGuard.MarkExecuted(workingRoot);
            return report;
        }

        public static void StripAdoComponents(GameObject root)
        {
            if (!root) return;
            foreach (var opt in root.GetComponentsInChildren<AdoAvatarOptimizer>(true))
                if (opt) UnityEngine.Object.DestroyImmediate(opt);
            foreach (var marker in root.GetComponentsInChildren<AdoAppliedMarker>(true))
                if (marker) UnityEngine.Object.DestroyImmediate(marker);
        }
    }
}
