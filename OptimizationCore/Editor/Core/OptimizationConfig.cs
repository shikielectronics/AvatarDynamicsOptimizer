using System;
using System.Collections.Generic;
using UnityEngine;

namespace SHIKI.AvatarOptimization
{
    [Serializable]
    public sealed class RemovalBoxRule
    {
        public string name = "除去範囲";
        public bool enabled = true;
        public Bounds bounds = new Bounds(Vector3.zero, Vector3.one * 0.1f);
    }

    [Serializable]
    public sealed class MeshOptimizationRule
    {
        public string rendererId = "";
        public bool useCustomProtection;
        public MeshProtection protection = MeshProtection.Auto;
        public OcclusionRole occlusionRole = OcclusionRole.Auto;
        public bool coverUseCurrentMorphPose;
        public bool coverTightFit;
        public List<string> coverFixedBlendShapes = new List<string>();
        [Range(0.1f, 1f)] public float triangleRatio = 1f;
        [Range(0.0001f, 0.05f)] public float maxEdgeLength = 0.005f;
        public bool useCustomDecimateRatio;
        [Range(0.01f, 1f)] public float decimateRatio = 0.7f;
        public bool useTargetTriangles;
        public int targetTriangles;
        public bool removeInsideBox;
        public Bounds localRemovalBox = new Bounds(Vector3.zero, Vector3.one * 0.1f);
        public List<RemovalBoxRule> removalBoxes = new List<RemovalBoxRule>();
        public bool protectBlendShapes = true;
    }

    [Serializable]
    public sealed class AppearanceReductionConfig
    {
        public float maxSurfaceError = 0.002f;
        public float maxDeformationError = 0.004f;
        public float maxUvError = 0.002f;
        public float maxNormalAngle = 15f;
        public int samplesPerMesh = 2048;
    }

    [Serializable]
    public sealed class MaterialMergeRule
    {
        public string materialGuid = "";
        public string materialPath = "";
        public string materialName = "";
        public MaterialMergePolicy policy = MaterialMergePolicy.Auto;
        public string groupId = "";
        [NonSerialized] public Material material;
    }

    [Serializable]
    public sealed class OptimizationConfig
    {
        public bool reducePolygons;
        public bool decimatePolygons;
        public bool appearanceAwareReduction;
        [Range(0.01f, 1f)] public float decimateRatio = 0.7f;
        public bool decimatePreserveSeams = true;
        public int decimateTargetTriangles = 70000;
        public int appearanceTargetTriangles;
        public int appearanceMaxTriangles = 80000;
        public bool decimateAutoAdjust;
        public List<string> decimateDisabledRendererIds = new List<string>();
        public List<string> decimateLockedRendererIds = new List<string>();
        public List<string> decimateAutoManagedRendererIds = new List<string>();
        public MeshProtection defaultMeshProtection = MeshProtection.Auto;
        public bool decimateSelectedOnly;
        public List<string> decimateRendererIds = new List<string>();
        public AppearanceReductionConfig appearance = new AppearanceReductionConfig();

        public bool removeHiddenObjects = true;
        public bool removeCoveredFaces;
        public bool checkCoveredFacesInPoses;
        [Range(0.001f, 0.1f)] public float coverMaxDistance = 0.03f;
        [Range(0, 3)] public int coverBoundaryRings = 1;
        public bool coverProtectMorphVertices = true;

        public bool compactMeshes = true;
        public bool preserveBlendShapesDuringOptimization = true;
        public bool trimUnusedSkinBones = true;

        public bool optimizeBlendShapes;
        public bool freezeConstantBlendShapes = true;
        public bool removeZeroDeltaBlendShapes = true;
        public bool mergeEquivalentBlendShapes = true;
        public bool mergeSkinnedMeshes;
        public bool mergeStaticMeshesIntoSkinned;
        public float smrMergeMaxBoundsVolumeRatio = 3.0f;
        public bool optimizeAnimators;
        public bool optimizePhysBones;
        public bool mergeCompatiblePhysBones = true;
        public PhysBoneMergeMode physBoneMergeMode = PhysBoneMergeMode.LegacySingleGroup;
        public bool replacePhysBoneEndBones = true;
        public bool deduplicatePhysBoneColliders = true;

        public BoneMergeMode boneMergeMode = BoneMergeMode.Keep;
        public List<string> selectedBoneMergePaths = new List<string>();
        [Range(0.1f, 1f)] public float boneRemainingRatio = 0.75f;
        [Range(0.001f, 0.5f)] public float boneAutoMaxAverageWeight = 0.12f;
        public bool preserveHumanoidBones = true;
        public bool autoBoneMergeOutfitOnly = true;
        public bool allowUnsafeBodyBoneMerge = false;
        public bool preservePhysicsBones = true;
        public bool preserveConstraintBones = true;
        public bool preserveAnimatedBones = true;
        public bool preserveBranchingBones = true;
        public bool removeMergedBoneTransforms = true;

        public bool resizeTextures = true;
        public int maxTextureSize = 2048;

        // Phase 4 (all opt-in; existing behaviour is unchanged while these stay at their defaults).
        public DecimationQualityMode decimationQualityMode = DecimationQualityMode.Fast;
        public bool decimateUseSoftFaceProtection;
        public bool decimateAllowAdaptiveRelaxation;
        public bool decimateRelaxBlendShapeThreshold;
        public bool decimateSkipCoarseBoundaryDriftReject;
        public bool optimizeTextures;
        public bool removeUnusedTextureProperties = true;
        public bool simplifySolidAndFlatTextures = true;
        public bool deduplicateTextures = true;
        public bool cropUnusedTextureUv = true;
        public float targetTextureMemoryMB;
        public bool optimizeMaterials;
        public bool mergeEquivalentMaterials = true;
        public bool atlasCompatibleMaterials = true;
        public int atlasMaxSize = 2048;
        public int atlasPadding = 4;
        public List<MaterialMergeRule> materialMergeRules = new List<MaterialMergeRule>();
        [NonSerialized] public Func<Material, bool> excludeFromMerge;

        public bool conservativeReferenceProtection = true;
        public List<MeshOptimizationRule> meshRules = new List<MeshOptimizationRule>();
        public List<string> excludedObjectIds = new List<string>();
        public List<string> disabledPhysBoneIds = new List<string>();

        public string outputFolder = "Assets/SHIKI_Optimized";

        public MeshOptimizationRule FindRule(string rendererId) =>
            meshRules?.Find(x => x != null && x.rendererId == rendererId);
    }
}
