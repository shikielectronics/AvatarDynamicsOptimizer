using System;
using System.Collections.Generic;
using UnityEngine;

namespace SHIKI.ADO
{
    [Serializable]
    public sealed class AdoRemovalBoxRule
    {
        public string name = "除去範囲";
        public bool enabled = true;
        public Bounds bounds = new Bounds(Vector3.zero, Vector3.one * 0.1f);
    }

    [Serializable]
    public sealed class AdoMeshRule
    {
        // AvatarTransmute.MeshRule と同じ sibling-index パス (HierarchyId.Of / AvatarIds.Of)。
        public string rendererId = "";
        public bool useCustomProtection;
        public int protection; // 0=Auto, 1=Keep, 2=Reduce (SHIKI.AvatarOptimization.MeshProtection)
        public int occlusionRole; // 0=Auto, 1=Inner, 2=Cover, 3=Exclude (SHIKI.AvatarOptimization.OcclusionRole)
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
        public List<AdoRemovalBoxRule> removalBoxes = new List<AdoRemovalBoxRule>();
        public bool protectBlendShapes = true;
    }

    [Serializable]
    public sealed class AdoAppearanceSettings
    {
        public float maxSurfaceError = 0.002f;
        public float maxDeformationError = 0.004f;
        public float maxUvError = 0.002f;
        public float maxNormalAngle = 15f;
        public int samplesPerMesh = 2048;
    }

    [Serializable]
    public sealed class AdoMaterialRule
    {
        public string materialGuid = "";
        public string materialPath = "";
        public string materialName = "";
        public int policy; // 0=Auto, 1=Never, 2=GroupWith (SHIKI.AvatarOptimization.MaterialMergePolicy)
        public string groupId = "";
    }

    [Serializable]
    public sealed class AdoProfileData
    {
        public bool removeHiddenObjects = true;
        public bool removeCoveredFaces = true;
        public bool checkCoveredFacesInPoses = true;
        [Range(0.001f, 0.1f)] public float coverMaxDistance = 0.03f;
        [Range(0, 3)] public int coverBoundaryRings = 1;
        public bool coverProtectMorphVertices = true;
        public bool reducePolygons = true;
        [Range(0.05f, 1f)] public float decimateRatio = 0.7f;
        public int decimateTargetTriangles = 70000;
        public bool decimateAutoAdjust;
        // パフォーマンス優先。コアの保護緩和フラグ4つをまとめて有効にする。
        public bool decimatePerformancePriority;
        public bool decimatePreserveSeams = true;
        // AT の「見た目優先」モード。コアパイプラインに外観パスができるまで値のみ保持する。
        public bool appearanceAwareReduction;
        // AT の見た目優先モードの絶対目標。OptimizationConfig に同名フィールドはない。
        public int targetTriangles = 70000;
        public AdoAppearanceSettings appearance = new AdoAppearanceSettings();
        // ADO の従来動作（比率削減）を既定で維持する。
        public bool decimatePolygons = true;
        public List<string> decimateDisabledRendererIds = new List<string>();
        public List<string> decimateLockedRendererIds = new List<string>();
        public List<string> decimateAutoManagedRendererIds = new List<string>();
        public int defaultMeshProtection; // 0=Auto, 1=Keep, 2=Reduce
        public bool decimateSelectedOnly;
        public List<string> decimateRendererIds = new List<string>();
        public bool compactMeshes = true;
        public bool preserveBlendShapesDuringOptimization = true;
        public bool trimUnusedSkinBones = true;
        public int boneMergeMode = 0; // 0=Keep, 1=Auto, 2=Reduce, 3=SelectedToParent
        public List<string> selectedBoneMergePaths = new List<string>();
        [Range(0.1f, 1f)] public float boneRemainingRatio = 0.75f;
        [Range(0.001f, 0.5f)] public float boneAutoMaxAverageWeight = 0.12f;
        public bool preserveHumanoidBones = true;
        public bool autoBoneMergeOutfitOnly = true;
        public bool allowUnsafeBodyBoneMerge;
        public bool preservePhysicsBones = true;
        public bool preserveConstraintBones = true;
        public bool preserveAnimatedBones = true;
        public bool preserveBranchingBones = true;
        public bool removeMergedBoneTransforms = true;
        public bool conservativeReferenceProtection = true;
        public bool optimizeBlendShapes = true;
        public bool freezeConstantBlendShapes = true;
        public bool removeZeroDeltaBlendShapes = true;
        public bool mergeEquivalentBlendShapes = true;
        public bool mergeSkinnedMeshes = true;
        public float smrMergeMaxBoundsVolumeRatio = 3f;
        public bool optimizePhysBones = true;
        public bool mergeCompatiblePhysBones = true;
        public int physBoneMergeMode = 0; // 0=LegacySingleGroup, 1=AllCompatibleGroups
        public bool replacePhysBoneEndBones = true;
        public bool deduplicatePhysBoneColliders = true;
        public bool resizeTextures = false;
        public int maxTextureSize = 2048;

        // Phase 4 (opt-in; defaults preserve the Phase 3 behaviour exactly).
        public int decimationQualityMode; // 0=Fast, 1=Balanced, 2=HighQuality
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
        public List<AdoMaterialRule> materialMergeRules = new List<AdoMaterialRule>();

        // ADO-only target-rank planner state.
        public int targetPlatform; // 0=VRChatPC, 1=VRChatAndroid, 2=Cluster, 3=Custom
        public int targetRank;     // 0=Excellent, 1=Good, 2=Medium, 3=Poor
        public bool clusterVrm1;
        public bool clusterPreserveSeams = true;

        public List<AdoMeshRule> meshRules = new List<AdoMeshRule>();
        public List<string> excludedObjectIds = new List<string>();
        public List<string> disabledPhysBoneIds = new List<string>();

        public string outputFolder = "Assets/ADO_Generated";
    }
}
