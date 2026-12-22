using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using SHIKI.AvatarOptimization.Safety;
using SHIKI.AvatarOptimization.Safety.Animation;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;

namespace SHIKI.AvatarOptimization.Algorithms
{
    public sealed class PhysBoneOptimizeResult
    {
        public int MergedPhysBones;
        public int MergedGroups;
        public int PreservedPhysBones;
        public int RemovedDuplicatePhysBones;
        public int RemovedEndBones;
        public int DeduplicatedColliders;
        public readonly HashSet<int> RemovedPhysBoneIds = new HashSet<int>();
        public readonly Dictionary<int, int> PhysBoneReplacements = new Dictionary<int, int>();
        public readonly Dictionary<int, int> ColliderReplacements = new Dictionary<int, int>();

        public bool Changed =>
            MergedPhysBones > 0 || RemovedDuplicatePhysBones > 0 ||
            RemovedEndBones > 0 || DeduplicatedColliders > 0;
    }

    public static class PhysBoneOptimizer
    {
        private const float EndpointTolerance = 1e-6f;
        private const int MaxAffectedTransformsPerMergedPhysBone = 128;
        private const string PhysBoneReferencePrefix = "Referenced by VRCPhysBone.";
        private const string PhysBoneColliderReferencePrefix = "Referenced by VRCPhysBoneCollider.";

        internal static Func<Component, bool> TestBeforeVerifyHook;

        private static readonly HashSet<string> SignatureExcludedProperties =
            new HashSet<string>(StringComparer.Ordinal)
            {
                "m_ObjectHideFlags", "m_CorrespondingSourceObject", "m_PrefabInstance", "m_PrefabAsset",
                "m_GameObject", "m_Script", "m_Name", "m_EditorHideFlags", "m_EditorClassIdentifier",
                "foldout_transforms", "foldout_forces", "foldout_collision", "foldout_stretchsquish",
                "foldout_limits", "foldout_grabpose", "foldout_options", "foldout_gizmos",
                "showGizmos", "boneOpacity", "limitOpacity", "configHasUpdated"
            };

        private sealed class PhysBoneAnimationIndex
        {
            public readonly HashSet<Transform> AnimatedTransforms = new HashSet<Transform>();
            public readonly HashSet<Component> AnimatedPhysicsComponents = new HashSet<Component>();
        }

        private sealed class PhysBoneCandidate
        {
            public Component Component;
            public Transform Root;
            public Transform Parent;
            public string SettingsSignature;
            public ulong SettingsHash;
            public string StructureSignature;
            public ulong StructureHash;
            public HashSet<Transform> InternalIgnores;
        }

        public static PhysBoneOptimizeResult Optimize(GameObject workingRoot, AvatarReferenceGraph graph,
            OptimizationConfig config, OptimizationReport report)
        {
            return OptimizeInternal(workingRoot, graph, config, report, true);
        }

        internal static PhysBoneOptimizeResult OptimizeInternal(GameObject workingRoot, AvatarReferenceGraph graph,
            OptimizationConfig config, OptimizationReport report, bool verifyReadable)
        {
            var result = new PhysBoneOptimizeResult();
            if (!workingRoot || config == null || !config.optimizePhysBones) return result;
            if (verifyReadable && !PhysicsRetention.TryCheckReadable(workingRoot, report, out _)) return result;

            if (!TryCollectAnimationIndex(workingRoot, out var animationIndex))
            {
                report?.Add(OptimizationSeverity.Warning, "PHYSBONE_ANIMATION_SCAN_FAILED", workingRoot.name,
                    "Skipped PhysBone optimization because animation clips could not be inspected safely.");
                return result;
            }

            var externalProtected = BuildExternalProtectionIndex(graph);

            if (config.mergeCompatiblePhysBones)
                result.RemovedDuplicatePhysBones = DeduplicateSameRootPhysBones(workingRoot, graph,
                    animationIndex, report, result);

            if (config.mergeCompatiblePhysBones)
            {
                if (config.physBoneMergeMode == PhysBoneMergeMode.AllCompatibleGroups)
                {
                    result.MergedPhysBones = MergeAllCompatiblePhysBones(workingRoot, graph, animationIndex,
                        report, result, out int mergedGroups, out int preservedCount);
                    result.MergedGroups = mergedGroups;
                    result.PreservedPhysBones = preservedCount;
                }
                else
                {
                    result.MergedPhysBones = MergeCompatiblePhysBones(workingRoot, graph, animationIndex,
                        externalProtected, report, result);
                }
            }

            if (config.replacePhysBoneEndBones)
                result.RemovedEndBones = ReplaceEndBones(workingRoot, graph, animationIndex, report);

            if (config.deduplicatePhysBoneColliders)
                result.DeduplicatedColliders = DeduplicateColliders(workingRoot, animationIndex, report, result);

            return result;
        }

        public static bool ComponentsMatch(Component a, Component b)
        {
            if (!a || !b) return false;
            return BuildSignature(a) == BuildSignature(b);
        }

        public static string BuildSignature(Component component) =>
            BuildComponentSignature(component, true);

        private static string BuildMergeSettingsSignature(Component component) =>
            BuildComponentSignature(component, false);

        private static string BuildComponentSignature(Component component, bool includeTransformReferences)
        {
            if (!component) return string.Empty;
            var builder = new StringBuilder();
            try
            {
                using var so = new SerializedObject(component);
                var property = so.GetIterator();
                bool enterChildren = true;
                while (property.NextVisible(enterChildren))
                {
                    enterChildren = false;
                    if (property.depth != 0) continue;
                    if (SignatureExcludedProperties.Contains(property.name)) continue;
                    if (!includeTransformReferences &&
                        (property.name == "rootTransform" || property.name == "ignoreTransforms"))
                        continue;

                    builder.Append(property.propertyPath).Append('=');
                    AppendPropertyValue(builder, property);
                    builder.Append(';');
                }
            }
            catch (Exception e)
            {
                builder.Append("<error>").Append(e.GetType().Name).Append(':').Append(e.Message);
            }
            return builder.ToString();
        }

        private static int DeduplicateSameRootPhysBones(GameObject workingRoot, AvatarReferenceGraph graph,
            PhysBoneAnimationIndex animationIndex, OptimizationReport report, PhysBoneOptimizeResult result)
        {
            int removed = 0;
            var physBones = workingRoot.GetComponentsInChildren<Component>(true)
                .Where(IsPhysBone)
                .Where(CoreAvatarAnalyzer.IsEnabled)
                .ToList();

            foreach (var transformGroup in physBones.GroupBy(c => c.transform))
            {
                var root = transformGroup.Key;
                if (!root || transformGroup.Count() < 2) continue;
                if (animationIndex.AnimatedTransforms.Contains(root)) continue;

                var eligible = transformGroup
                    .Where(c => c)
                    .Where(c => !animationIndex.AnimatedPhysicsComponents.Contains(c))
                    .Where(c => !IsPhysBoneProtected(graph, c))
                    .Select(c => new
                    {
                        Component = c,
                        Signature = BuildSignature(c)
                    })
                    .ToList();
                if (eligible.Count < 2) continue;

                foreach (var signatureGroup in eligible
                             .GroupBy(e => HashSignature(e.Signature))
                             .SelectMany(hashGroup => hashGroup.GroupBy(e => e.Signature)))
                {
                    var group = signatureGroup.ToList();
                    if (group.Count < 2) continue;

                    int duplicates = 0;
                    int survivorId = group[0].Component.GetInstanceID();
                    for (int i = 1; i < group.Count; i++)
                    {
                        var duplicate = group[i].Component;
                        if (!duplicate) continue;
                        if (IsReferencedByExternalComponent(workingRoot, duplicate)) continue;
                        int duplicateId = duplicate.GetInstanceID();
                        result.RemovedPhysBoneIds.Add(duplicateId);
                        result.PhysBoneReplacements[duplicateId] = survivorId;
                        UnityEngine.Object.DestroyImmediate(duplicate);
                        duplicates++;
                    }

                    if (duplicates == 0) continue;
                    removed += duplicates;
                    report?.Add(OptimizationSeverity.Info, "PHYSBONE_DUPLICATE", root.name,
                        $"Removed {duplicates} duplicate PhysBone components on {root.name}.");
                }
            }
            return removed;
        }

        private static int MergeCompatiblePhysBones(GameObject workingRoot, AvatarReferenceGraph graph,
            PhysBoneAnimationIndex animationIndex, HashSet<Transform> externalProtected, OptimizationReport report,
            PhysBoneOptimizeResult result)
        {
            int mergedTotal = 0;
            var allPhysBones = workingRoot.GetComponentsInChildren<Component>(true)
                .Where(IsPhysBone)
                .ToList();
            var physBoneTransforms = new HashSet<Transform>(allPhysBones.Where(c => c).Select(c => c.transform));
            var candidates = new List<PhysBoneCandidate>();

            foreach (var physBone in allPhysBones.Where(CoreAvatarAnalyzer.IsEnabled))
            {
                if (!physBone) continue;
                if (animationIndex.AnimatedPhysicsComponents.Contains(physBone)) continue;
                if (animationIndex.AnimatedTransforms.Contains(physBone.transform)) continue;
                if (IsPhysBoneProtected(graph, physBone)) continue;
                if (ReadTransformProperty(physBone, "rootTransform") != null) continue;

                var parent = physBone.transform.parent;
                if (!IsEligibleMergeParent(parent, workingRoot, graph, animationIndex, externalProtected))
                    continue;
                if (HasPhysBoneAncestor(parent, physBoneTransforms)) continue;

                if (!TryBuildChainFingerprint(physBone, graph, animationIndex,
                        out string structure, out ulong structureHash, out var internalIgnores))
                    continue;

                string settings = BuildMergeSettingsSignature(physBone);
                candidates.Add(new PhysBoneCandidate
                {
                    Component = physBone,
                    Root = physBone.transform,
                    Parent = parent,
                    SettingsSignature = settings,
                    SettingsHash = HashSignature(settings),
                    StructureSignature = structure,
                    StructureHash = structureHash,
                    InternalIgnores = internalIgnores
                });
            }

            foreach (var parentGroup in candidates.GroupBy(c => c.Parent))
            {
                var parent = parentGroup.Key;
                if (!parent) continue;
                if (parentGroup.Select(c => c.Root).Distinct().Count() != parentGroup.Count()) continue;

                List<PhysBoneCandidate> bestGroup = null;
                foreach (var hashBucket in parentGroup.GroupBy(c => (c.SettingsHash, c.StructureHash)))
                {
                    foreach (var exactGroup in GroupByExactSignature(hashBucket))
                    {
                        if (exactGroup.Count < 2) continue;
                        if (bestGroup == null || exactGroup.Count > bestGroup.Count)
                            bestGroup = exactGroup;
                    }
                }
                if (bestGroup == null) continue;

                if (TryMergeSiblingChains(workingRoot, parent, bestGroup, report, result))
                    mergedTotal += bestGroup.Count - 1;
            }
            return mergedTotal;
        }

        private static List<List<PhysBoneCandidate>> GroupByExactSignature(
            IEnumerable<PhysBoneCandidate> candidates)
        {
            var groups = new List<List<PhysBoneCandidate>>();
            foreach (var candidate in candidates)
            {
                List<PhysBoneCandidate> match = null;
                foreach (var group in groups)
                {
                    if (group[0].SettingsSignature == candidate.SettingsSignature &&
                        group[0].StructureSignature == candidate.StructureSignature)
                    {
                        match = group;
                        break;
                    }
                }
                if (match == null)
                {
                    match = new List<PhysBoneCandidate>();
                    groups.Add(match);
                }
                match.Add(candidate);
            }
            return groups;
        }

        private static bool TryMergeSiblingChains(GameObject workingRoot, Transform parent,
            List<PhysBoneCandidate> group, OptimizationReport report, PhysBoneOptimizeResult result)
        {
            var survivor = group[0].Component;
            if (!survivor || !parent) return false;
            if (parent.GetComponents<Component>().Length != 1) return false;
            if (group.Any(c => IsReferencedByExternalComponent(workingRoot, c.Component))) return false;

            var mergedRoots = new HashSet<Transform>(group.Select(c => c.Root));
            var ignore = new HashSet<Transform>();
            foreach (var candidate in group)
                foreach (var ignored in candidate.InternalIgnores)
                    if (ignored) ignore.Add(ignored);
            foreach (Transform child in parent)
                if (child && !mergedRoots.Contains(child))
                    ignore.Add(child);

            Component merged = null;
            try
            {
                merged = parent.gameObject.AddComponent(survivor.GetType());
                if (!merged) throw new InvalidOperationException("AddComponent returned null.");

                EditorUtility.CopySerialized(survivor, merged);
                if (!TrySetPhysBoneMultiChildAverage(merged) ||
                    !TryWriteTransformList(merged, "ignoreTransforms", ignore) ||
                    !TryWriteTransformProperty(merged, "rootTransform", null))
                {
                    throw new InvalidOperationException("PhysBone serialized layout is not writable.");
                }
            }
            catch (Exception e)
            {
                if (merged) UnityEngine.Object.DestroyImmediate(merged);
                report?.Add(OptimizationSeverity.Warning, "PHYSBONE_MERGE_FAILED", parent.name,
                    $"Failed to create a merged PhysBone: {e.Message}");
                return false;
            }

            int mergedId = merged.GetInstanceID();
            foreach (var candidate in group)
                if (candidate.Component)
                {
                    int removedId = candidate.Component.GetInstanceID();
                    result.RemovedPhysBoneIds.Add(removedId);
                    result.PhysBoneReplacements[removedId] = mergedId;
                    UnityEngine.Object.DestroyImmediate(candidate.Component);
                }

            report?.Add(OptimizationSeverity.Info, "PHYSBONE_MERGED", parent.name,
                $"Merged {group.Count} equivalent PhysBones under {parent.name}.");
            return true;
        }

        private static bool IsEligibleMergeParent(Transform parent, GameObject workingRoot,
            AvatarReferenceGraph graph, PhysBoneAnimationIndex animationIndex,
            HashSet<Transform> externalProtected)
        {
            if (!parent || parent == workingRoot.transform) return false;
            if (parent.GetComponents<Component>().Length != 1) return false;
            if (externalProtected.Contains(parent)) return false;
            if (graph != null && graph.IsProtected(parent, ProtectionScope.BoneTransform)) return false;
            if (graph != null && (graph.CanBecomeInactive(parent) || graph.CanBecomeActive(parent)))
                return false;
            if (animationIndex.AnimatedTransforms.Contains(parent)) return false;
            return true;
        }

        private static bool TryBuildChainFingerprint(Component physBone, AvatarReferenceGraph graph,
            PhysBoneAnimationIndex animationIndex,
            out string signature, out ulong hash, out HashSet<Transform> internalIgnores)
        {
            signature = string.Empty;
            hash = 0UL;
            internalIgnores = new HashSet<Transform>();

            var root = physBone.transform;
            var endpoint = ReadVector3Property(physBone, "endpointPosition");
            if (endpoint.sqrMagnitude > EndpointTolerance * EndpointTolerance) return false;

            var multiChildType = ReadEnumName(physBone, "multiChildType");
            bool allowBranching = string.IsNullOrEmpty(multiChildType) || multiChildType == "Average";

            foreach (var ignored in ReadTransformList(physBone, "ignoreTransforms"))
            {
                if (!ignored) continue;
                if (!ignored.IsChildOf(root)) return false;
                internalIgnores.Add(ignored);
            }

            var builder = new StringBuilder();
            if (!AppendChainNode(builder, root, physBone, true, allowBranching,
                    internalIgnores, graph, animationIndex))
                return false;

            signature = builder.ToString();
            hash = HashSignature(signature);
            return true;
        }

        private static bool AppendChainNode(StringBuilder builder, Transform node, Component physBone,
            bool isRoot, bool allowBranching, HashSet<Transform> ignored, AvatarReferenceGraph graph,
            PhysBoneAnimationIndex animationIndex)
        {
            if (!node) return false;
            if (animationIndex.AnimatedTransforms.Contains(node)) return false;
            if (graph != null && (graph.CanBecomeInactive(node) || graph.CanBecomeActive(node)))
                return false;

            builder.Append("node{active=").Append(node.gameObject.activeSelf ? '1' : '0');
            builder.Append(";ignored=").Append(ignored.Contains(node) ? '1' : '0');
            builder.Append(";p=");
            AppendVector(builder, node.localPosition);
            builder.Append(";q=");
            AppendQuaternion(builder, node.localRotation);
            builder.Append(";s=");
            AppendVector(builder, node.localScale);

            var componentNames = new List<string>();
            bool foundCandidate = false;
            foreach (var component in node.GetComponents<Component>())
            {
                if (!component) continue;
                if (IsPhysBone(component))
                {
                    if (component != physBone) return false;
                    foundCandidate = true;
                }
                if (animationIndex.AnimatedPhysicsComponents.Contains(component)) return false;
                string componentName = component.GetType().FullName ?? component.GetType().Name;
                if (component is Behaviour behaviour)
                    componentName += behaviour.enabled ? "#1" : "#0";
                else if (component is Renderer renderer)
                    componentName += renderer.enabled ? "#1" : "#0";
                else if (component is Collider collider)
                    componentName += collider.enabled ? "#1" : "#0";
                componentNames.Add(componentName);
            }
            if (isRoot && !foundCandidate) return false;
            componentNames.Sort(StringComparer.Ordinal);
            builder.Append(";components=").Append(string.Join("|", componentNames));

            int childCount = node.childCount;
            if (!allowBranching && childCount > 1) return false;
            builder.Append(";children=").Append(childCount).Append('{');
            for (int i = 0; i < childCount; i++)
                if (!AppendChainNode(builder, node.GetChild(i), physBone, false, allowBranching,
                        ignored, graph, animationIndex))
                    return false;
            builder.Append('}');
            return true;
        }

        private static int ReplaceEndBones(GameObject workingRoot, AvatarReferenceGraph graph,
            PhysBoneAnimationIndex animationIndex, OptimizationReport report)
        {
            int removed = 0;
            var protectedByPhysics = new Dictionary<Transform, HashSet<Component>>();
            if (!PhysicsRetention.TryBuildPhysicsProtectionMap(workingRoot, protectedByPhysics, out string failure))
            {
                PhysicsRetention.ReportScanSkipped(report, failure);
                return 0;
            }
            var weightedBones = CollectWeightedBones(workingRoot);
            var referencedByIgnores = CollectIgnoreTransformReferences(workingRoot);
            CollectRootTransformReferences(workingRoot, referencedByIgnores);

            var physBones = workingRoot.GetComponentsInChildren<Component>(true)
                .Where(IsPhysBone)
                .Where(CoreAvatarAnalyzer.IsEnabled)
                .Where(c => !animationIndex.AnimatedPhysicsComponents.Contains(c))
                .Where(c => !animationIndex.AnimatedTransforms.Contains(c.transform))
                .ToList();

            foreach (var physBone in physBones)
            {
                if (!physBone) continue;
                if (ReadTransformProperty(physBone, "rootTransform") != null) continue;
                var endpoint = ReadVector3Property(physBone, "endpointPosition");
                if (endpoint.sqrMagnitude > EndpointTolerance * EndpointTolerance) continue;

                var ignored = new HashSet<Transform>(ReadTransformList(physBone, "ignoreTransforms"));
                var leaves = new List<Transform>();
                CollectLeaves(physBone.transform, ignored, leaves);
                if (leaves.Count != 1) continue;

                var leaf = leaves[0];
                if (!leaf || leaf == physBone.transform) continue;
                if (leaf.childCount != 0) continue;
                if (leaf.GetComponents<Component>().Length != 1) continue;
                if (weightedBones.Contains(leaf)) continue;
                if (referencedByIgnores.Contains(leaf)) continue;
                if (animationIndex.AnimatedTransforms.Contains(leaf)) continue;
                if (ProtectedByOtherPhysics(protectedByPhysics, leaf, physBone)) continue;
                if (HasExternalProtection(graph, leaf)) continue;

                Vector3 localOffset = leaf.localPosition;
                string leafName = leaf.name;
                if (!TryWriteVector3Property(physBone, "endpointPosition", localOffset)) continue;

                UnityEngine.Object.DestroyImmediate(leaf.gameObject);
                removed++;
                report?.Add(OptimizationSeverity.Info, "PHYSBONE_ENDPOINT", physBone.name,
                    $"Replaced end bone {leafName} with endpointPosition {localOffset}.");
            }
            return removed;
        }

        private static bool ProtectedByOtherPhysics(Dictionary<Transform, HashSet<Component>> protectedByPhysics,
            Transform leaf, Component current)
        {
            if (!leaf || protectedByPhysics == null) return false;
            if (!protectedByPhysics.TryGetValue(leaf, out var owners)) return false;
            foreach (var owner in owners)
                if (owner && owner != current) return true;
            return false;
        }

        private static int DeduplicateColliders(GameObject workingRoot,
            PhysBoneAnimationIndex animationIndex, OptimizationReport report, PhysBoneOptimizeResult result)
        {
            int removed = 0;
            var colliders = workingRoot.GetComponentsInChildren<Component>(true)
                .Where(IsPhysBoneCollider)
                .Where(CoreAvatarAnalyzer.IsEnabled)
                .Where(c => !animationIndex.AnimatedPhysicsComponents.Contains(c))
                .Where(c => !animationIndex.AnimatedTransforms.Contains(c.transform))
                .ToList();

            foreach (var transformGroup in colliders.GroupBy(c => c.transform))
            {
                var entries = transformGroup
                    .Select(c => new
                    {
                        Component = c,
                        Signature = BuildSignature(c)
                    })
                    .Select(e => new
                    {
                        e.Component,
                        e.Signature,
                        Hash = HashSignature(e.Signature)
                    })
                    .ToList();

                foreach (var signatureGroup in entries
                             .GroupBy(e => e.Hash)
                             .SelectMany(hashGroup => hashGroup.GroupBy(e => e.Signature)))
                {
                    var group = signatureGroup.ToList();
                    if (group.Count < 2) continue;
                    var survivor = group[0].Component;
                    for (int i = 1; i < group.Count; i++)
                    {
                        var duplicate = group[i].Component;
                        if (!duplicate) continue;
                        result.ColliderReplacements[duplicate.GetInstanceID()] = survivor.GetInstanceID();
                        RepointColliderReferences(workingRoot, duplicate, survivor);
                        UnityEngine.Object.DestroyImmediate(duplicate);
                        removed++;
                    }
                    report?.Add(OptimizationSeverity.Info, "PHYSBONE_COLLIDER_DEDUP",
                        transformGroup.Key.name,
                        $"Deduplicated {group.Count - 1} identical PhysBone colliders.");
                }
            }
            return removed;
        }

        private static void RepointColliderReferences(GameObject workingRoot, Component from, Component to)
        {
            foreach (var physBone in workingRoot.GetComponentsInChildren<Component>(true).Where(IsPhysBone))
            {
                try
                {
                    using var so = new SerializedObject(physBone);
                    var colliders = so.FindProperty("colliders");
                    if (colliders == null || !colliders.isArray) continue;
                    var unique = new List<UnityEngine.Object>();
                    bool changed = false;
                    for (int i = 0; i < colliders.arraySize; i++)
                    {
                        var element = colliders.GetArrayElementAtIndex(i);
                        if (element.propertyType != SerializedPropertyType.ObjectReference) continue;
                        var value = element.objectReferenceValue;
                        if (value == (UnityEngine.Object)from)
                        {
                            value = to;
                            changed = true;
                        }
                        if (value && !unique.Contains(value))
                            unique.Add(value);
                    }
                    if (!changed) continue;
                    colliders.arraySize = unique.Count;
                    for (int i = 0; i < unique.Count; i++)
                        colliders.GetArrayElementAtIndex(i).objectReferenceValue = unique[i];
                    so.ApplyModifiedPropertiesWithoutUndo();
                }
                catch
                {
                    // Ignore unserializable components
                }
            }
        }

        private static bool IsReferencedByExternalComponent(GameObject workingRoot, Component target)
        {
            if (!workingRoot || !target) return false;
            foreach (var component in workingRoot.GetComponentsInChildren<Component>(true))
            {
                if (!component || component == target || component is Transform || IsPhysBone(component))
                    continue;
                if (component is Animator || component is Renderer || component is MeshFilter ||
                    component is Collider)
                    continue;
                try
                {
                    using var so = new SerializedObject(component);
                    var property = so.GetIterator();
                    while (property.NextVisible(true))
                    {
                        if (property.propertyType != SerializedPropertyType.ObjectReference) continue;
                        if (property.objectReferenceValue == target) return true;
                    }
                }
                catch
                {
                    // Ignore unserializable components
                }
            }
            return false;
        }

        private static HashSet<Transform> BuildExternalProtectionIndex(AvatarReferenceGraph graph)
        {
            var protectedTransforms = new HashSet<Transform>();
            if (graph == null) return protectedTransforms;

            foreach (var entry in graph.AllProtections)
            {
                if (entry == null || !entry.Target) continue;
                if (entry.Source == CorePhysicsConstants.VrcPhysBoneSimpleName &&
                    (entry.Reason == "Physics root." || entry.Reason == "Physics chain." ||
                     entry.Reason.StartsWith(PhysBoneReferencePrefix, StringComparison.Ordinal)))
                    continue;
                if (entry.Source == CorePhysicsConstants.VrcPhysBoneColliderSimpleName &&
                    entry.Reason.StartsWith(PhysBoneColliderReferencePrefix, StringComparison.Ordinal))
                    continue;

                Transform target = entry.Target as Transform;
                if (!target && entry.Target is GameObject gameObject) target = gameObject.transform;
                if (!target && entry.Target is Component component) target = component.transform;
                if (target) protectedTransforms.Add(target);
            }
            return protectedTransforms;
        }

        private static bool TryCollectAnimationIndex(GameObject root, out PhysBoneAnimationIndex index)
        {
            index = new PhysBoneAnimationIndex();
            try
            {
                var sources = AnimatorSourceCollector.Collect(root);
                var clips = new List<CollectedClipEntry>();
                AnimatorGraphWalker.WalkAll(sources, clips, new List<UnresolvedReferenceEntry>());
                foreach (var entry in clips)
                {
                    if (entry == null || !entry.Clip) continue;
                    foreach (var binding in AnimationUtility.GetCurveBindings(entry.Clip))
                    {
                        var target = string.IsNullOrEmpty(binding.path)
                            ? root.transform
                            : root.transform.Find(binding.path);
                        if (!target) continue;

                        index.AnimatedTransforms.Add(target);
                        AddAnimatedPhysicsComponents(target, index.AnimatedPhysicsComponents);
                    }

                    foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(entry.Clip))
                    {
                        var target = string.IsNullOrEmpty(binding.path)
                            ? root.transform
                            : root.transform.Find(binding.path);
                        if (!target) continue;

                        index.AnimatedTransforms.Add(target);
                        AddAnimatedPhysicsComponents(target, index.AnimatedPhysicsComponents);
                    }
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void AddAnimatedPhysicsComponents(Transform target, HashSet<Component> components)
        {
            foreach (var component in target.GetComponents<Component>())
            {
                if (!component) continue;
                string typeName = component.GetType().Name;
                if (typeName.IndexOf("PhysBone", StringComparison.Ordinal) >= 0)
                    components.Add(component);
            }
        }

        private static bool IsPhysBoneProtected(AvatarReferenceGraph graph, Component physBone)
        {
            if (graph == null || !physBone) return false;
            if (graph.IsProtected(physBone.gameObject, ProtectionScope.GameObjectActive)) return true;
            if (graph.IsProtected(physBone.transform, ProtectionScope.RendererEnabled)) return true;
            if (graph.CanBecomeInactive(physBone.transform)) return true;
            if (graph.CanBecomeActive(physBone.transform)) return true;
            return false;
        }

        private static bool HasExternalProtection(AvatarReferenceGraph graph, Transform leaf)
        {
            if (graph == null) return false;
            foreach (var entry in graph.AllProtections)
            {
                if (entry == null) continue;
                if (entry.Target != leaf && entry.Target != leaf.gameObject) continue;
                // Per-setting physics protection is handled by the live physics protection map.
                if (PhysicsRetention.IsPhysicsSourceName(entry.Source)) continue;
                return true;
            }
            return false;
        }

        private static void CollectLeaves(Transform root, HashSet<Transform> ignored, List<Transform> leaves)
        {
            if (!root || ignored.Contains(root)) return;
            if (root.childCount == 0)
            {
                leaves.Add(root);
                return;
            }
            foreach (Transform child in root)
                CollectLeaves(child, ignored, leaves);
        }

        private static HashSet<Transform> CollectWeightedBones(GameObject root)
        {
            var weighted = new HashSet<Transform>();
            foreach (var skin in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (!skin || skin.sharedMesh == null) continue;
                var bones = skin.bones;
                var weights = skin.sharedMesh.boneWeights;
                if (bones == null || bones.Length == 0 || weights == null) continue;
                foreach (var weight in weights)
                {
                    AddWeightedBone(weighted, bones, weight.boneIndex0, weight.weight0);
                    AddWeightedBone(weighted, bones, weight.boneIndex1, weight.weight1);
                    AddWeightedBone(weighted, bones, weight.boneIndex2, weight.weight2);
                    AddWeightedBone(weighted, bones, weight.boneIndex3, weight.weight3);
                }
            }
            return weighted;
        }

        private static void AddWeightedBone(HashSet<Transform> weighted, Transform[] bones, int index, float weight)
        {
            if (weight <= 0f || index < 0 || index >= bones.Length) return;
            if (bones[index]) weighted.Add(bones[index]);
        }

        private static HashSet<Transform> CollectIgnoreTransformReferences(GameObject root)
        {
            var referenced = new HashSet<Transform>();
            foreach (var physBone in root.GetComponentsInChildren<Component>(true).Where(IsPhysBone))
                foreach (var transform in ReadTransformList(physBone, "ignoreTransforms"))
                    if (transform) referenced.Add(transform);
            return referenced;
        }

        private static void CollectRootTransformReferences(GameObject root, HashSet<Transform> referenced)
        {
            foreach (var physBone in root.GetComponentsInChildren<Component>(true).Where(IsPhysBone))
            {
                var rootTransform = ReadTransformProperty(physBone, "rootTransform");
                if (rootTransform) referenced.Add(rootTransform);
            }
        }

        private static bool HasPhysBoneAncestor(Transform transform, HashSet<Transform> physBoneTransforms)
        {
            for (var current = transform.parent; current; current = current.parent)
                if (physBoneTransforms.Contains(current))
                    return true;
            return false;
        }

        private static bool IsPhysBone(Component component) =>
            component && component.GetType().Name == CorePhysicsConstants.VrcPhysBoneSimpleName;

        private static bool IsPhysBoneCollider(Component component) =>
            component && component.GetType().Name == CorePhysicsConstants.VrcPhysBoneColliderSimpleName;

        private static bool TrySetPhysBoneMultiChildAverage(Component component)
        {
            try
            {
                using var so = new SerializedObject(component);
                var property = so.FindProperty("multiChildType");
                if (property == null || property.propertyType != SerializedPropertyType.Enum) return false;
                int index = Array.IndexOf(property.enumNames, "Average");
                if (index < 0) return false;
                property.enumValueIndex = index;
                so.ApplyModifiedPropertiesWithoutUndo();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void AppendPropertyValue(StringBuilder builder, SerializedProperty property)
        {
            if (property == null)
            {
                builder.Append("<missing>");
                return;
            }

            if (property.isArray)
            {
                builder.Append("array[").Append(property.arraySize).Append("]{");
                for (int i = 0; i < property.arraySize; i++)
                {
                    AppendPropertyValue(builder, property.GetArrayElementAtIndex(i));
                    builder.Append(',');
                }
                builder.Append('}');
                return;
            }

            switch (property.propertyType)
            {
                case SerializedPropertyType.Boolean:
                    builder.Append(property.boolValue ? '1' : '0');
                    break;
                case SerializedPropertyType.Integer:
                case SerializedPropertyType.Enum:
                case SerializedPropertyType.LayerMask:
                case SerializedPropertyType.Character:
                    builder.Append(property.intValue.ToString(CultureInfo.InvariantCulture));
                    break;
                case SerializedPropertyType.Float:
                    AppendFloat(builder, property.floatValue);
                    break;
                case SerializedPropertyType.String:
                    builder.Append(property.stringValue ?? string.Empty);
                    break;
                case SerializedPropertyType.ObjectReference:
                    builder.Append(property.objectReferenceInstanceIDValue
                        .ToString(CultureInfo.InvariantCulture));
                    break;
                case SerializedPropertyType.Color:
                    var color = property.colorValue;
                    AppendFloat(builder, color.r); AppendFloat(builder, color.g);
                    AppendFloat(builder, color.b); AppendFloat(builder, color.a);
                    break;
                case SerializedPropertyType.Vector2:
                    AppendVector(builder, property.vector2Value);
                    break;
                case SerializedPropertyType.Vector3:
                    AppendVector(builder, property.vector3Value);
                    break;
                case SerializedPropertyType.Vector4:
                    AppendVector(builder, property.vector4Value);
                    break;
                case SerializedPropertyType.Vector2Int:
                    var v2 = property.vector2IntValue;
                    builder.Append(v2.x.ToString(CultureInfo.InvariantCulture)).Append(',');
                    builder.Append(v2.y.ToString(CultureInfo.InvariantCulture)).Append(',');
                    break;
                case SerializedPropertyType.Vector3Int:
                    var v3 = property.vector3IntValue;
                    builder.Append(v3.x.ToString(CultureInfo.InvariantCulture)).Append(',');
                    builder.Append(v3.y.ToString(CultureInfo.InvariantCulture)).Append(',');
                    builder.Append(v3.z.ToString(CultureInfo.InvariantCulture)).Append(',');
                    break;
                case SerializedPropertyType.Quaternion:
                    AppendQuaternion(builder, property.quaternionValue);
                    break;
                case SerializedPropertyType.Rect:
                    var rect = property.rectValue;
                    AppendFloat(builder, rect.x); AppendFloat(builder, rect.y);
                    AppendFloat(builder, rect.width); AppendFloat(builder, rect.height);
                    break;
                case SerializedPropertyType.Bounds:
                    var bounds = property.boundsValue;
                    AppendVector(builder, bounds.center);
                    AppendVector(builder, bounds.size);
                    break;
                case SerializedPropertyType.AnimationCurve:
                    AppendCurve(builder, property.animationCurveValue);
                    break;
                case SerializedPropertyType.Generic:
                    AppendGeneric(builder, property);
                    break;
                default:
                    builder.Append('<').Append(property.propertyType).Append('>');
                    break;
            }
        }

        private static void AppendGeneric(StringBuilder builder, SerializedProperty property)
        {
            builder.Append("struct{");
            var child = property.Copy();
            int baseDepth = child.depth;
            if (child.NextVisible(true))
            {
                while (child.depth > baseDepth)
                {
                    if (child.depth == baseDepth + 1)
                    {
                        builder.Append(child.propertyPath).Append('=');
                        AppendPropertyValue(builder, child);
                        builder.Append(';');
                    }
                    if (!child.NextVisible(false)) break;
                }
            }
            builder.Append('}');
        }

        private static void AppendVector(StringBuilder builder, Vector2 value) =>
            AppendFloats(builder, value.x, value.y);

        private static void AppendVector(StringBuilder builder, Vector3 value) =>
            AppendFloats(builder, value.x, value.y, value.z);

        private static void AppendVector(StringBuilder builder, Vector4 value) =>
            AppendFloats(builder, value.x, value.y, value.z, value.w);

        private static void AppendQuaternion(StringBuilder builder, Quaternion value) =>
            AppendFloats(builder, value.x, value.y, value.z, value.w);

        private static void AppendFloats(StringBuilder builder, params float[] values)
        {
            for (int i = 0; i < values.Length; i++)
                AppendFloat(builder, values[i]);
        }

        private static void AppendFloat(StringBuilder builder, float value)
        {
            builder.Append(value.ToString("R", CultureInfo.InvariantCulture)).Append(',');
        }

        private static void AppendCurve(StringBuilder builder, AnimationCurve curve)
        {
            if (curve == null)
            {
                builder.Append("<null>");
                return;
            }
            builder.Append("curve[").Append((int)curve.preWrapMode).Append(',')
                .Append((int)curve.postWrapMode).Append("]{");
            var keys = curve.keys;
            for (int i = 0; i < keys.Length; i++)
            {
                var key = keys[i];
                AppendFloat(builder, key.time);
                AppendFloat(builder, key.value);
                AppendFloat(builder, key.inTangent);
                AppendFloat(builder, key.outTangent);
                AppendFloat(builder, key.inWeight);
                AppendFloat(builder, key.outWeight);
                builder.Append((int)key.weightedMode).Append(',');
            }
            builder.Append('}');
        }

        private static ulong HashSignature(string signature)
        {
            const ulong offset = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;
            ulong hash = offset;
            if (signature == null) return hash;
            for (int i = 0; i < signature.Length; i++)
            {
                hash ^= signature[i];
                hash *= prime;
            }
            return hash;
        }

        private static Transform ReadTransformProperty(Component component, string propertyName)
        {
            try
            {
                using var so = new SerializedObject(component);
                return so.FindProperty(propertyName)?.objectReferenceValue as Transform;
            }
            catch
            {
                return null;
            }
        }

        private static List<Transform> ReadTransformList(Component component, string propertyName)
        {
            var values = new List<Transform>();
            try
            {
                using var so = new SerializedObject(component);
                var property = so.FindProperty(propertyName);
                if (property == null || !property.isArray) return values;
                for (int i = 0; i < property.arraySize; i++)
                {
                    var element = property.GetArrayElementAtIndex(i);
                    if (element.objectReferenceValue is Transform transform && transform)
                        values.Add(transform);
                }
            }
            catch
            {
                // Ignore unserializable components
            }
            return values;
        }

        private static bool TryWriteTransformList(Component component, string propertyName,
            IEnumerable<Transform> transforms)
        {
            try
            {
                using var so = new SerializedObject(component);
                var property = so.FindProperty(propertyName);
                if (property == null || !property.isArray) return false;
                var list = transforms?.Where(t => t).Distinct().ToList() ?? new List<Transform>();
                property.arraySize = list.Count;
                for (int i = 0; i < list.Count; i++)
                    property.GetArrayElementAtIndex(i).objectReferenceValue = list[i];
                so.ApplyModifiedPropertiesWithoutUndo();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryWriteTransformProperty(Component component, string propertyName,
            Transform value)
        {
            try
            {
                using var so = new SerializedObject(component);
                var property = so.FindProperty(propertyName);
                if (property == null) return false;
                property.objectReferenceValue = value;
                so.ApplyModifiedPropertiesWithoutUndo();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static Vector3 ReadVector3Property(Component component, string propertyName)
        {
            try
            {
                using var so = new SerializedObject(component);
                return so.FindProperty(propertyName)?.vector3Value ?? Vector3.zero;
            }
            catch
            {
                return Vector3.zero;
            }
        }

        private static bool TryWriteVector3Property(Component component, string propertyName, Vector3 value)
        {
            try
            {
                using var so = new SerializedObject(component);
                var property = so.FindProperty(propertyName);
                if (property == null) return false;
                property.vector3Value = value;
                so.ApplyModifiedPropertiesWithoutUndo();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string ReadEnumName(Component component, string propertyName)
        {
            try
            {
                using var so = new SerializedObject(component);
                var property = so.FindProperty(propertyName);
                if (property == null || property.propertyType != SerializedPropertyType.Enum) return null;
                if (property.enumValueIndex < 0 || property.enumValueIndex >= property.enumNames.Length)
                    return null;
                return property.enumNames[property.enumValueIndex];
            }
            catch
            {
                return null;
            }
        }

        // ---------------------------------------------------------------- AllCompatibleGroups mode

        private static readonly HashSet<string> AllGroupsSpecialProperties =
            new HashSet<string>(StringComparer.Ordinal)
            {
                "rootTransform", "ignoreTransforms", "multiChildType", "colliders",
                "parameter", "allowGrabbing", "grabFilter", "allowPosing", "poseFilter",
                "pullCurve", "springCurve", "stiffnessCurve", "gravityCurve", "gravityFalloffCurve",
                "immobileCurve", "maxAngleXCurve", "maxAngleZCurve",
                "limitRotationXCurve", "limitRotationYCurve", "limitRotationZCurve",
                "radiusCurve", "stretchMotionCurve", "maxStretchCurve", "maxSquishCurve"
            };

        private static readonly (string curve, string scalar)[] CurveScalarPairs =
        {
            ("pullCurve", "pull"),
            ("springCurve", "spring"),
            ("stiffnessCurve", "stiffness"),
            ("gravityCurve", "gravity"),
            ("gravityFalloffCurve", "gravityFalloff"),
            ("immobileCurve", "immobile"),
            ("maxAngleXCurve", "maxAngleX"),
            ("maxAngleZCurve", "maxAngleZ"),
            ("limitRotationXCurve", "limitRotation.x"),
            ("limitRotationYCurve", "limitRotation.y"),
            ("limitRotationZCurve", "limitRotation.z"),
            ("radiusCurve", "radius"),
            ("stretchMotionCurve", "stretchMotion"),
            ("maxStretchCurve", "maxStretch"),
            ("maxSquishCurve", "maxSquish")
        };

        private sealed class AllGroupsCandidate
        {
            public Component Component;
            public Transform EffectiveRoot;
            public Transform EffectiveParent;
            public Transform ToggleRoot;
            public string SettingsSignature;
            public ulong SettingsHash;
            public int DepthKey;
            public int AffectedTransformCount;
            public HashSet<Transform> InternalIgnores;
        }

        private sealed class AllGroupsMergePlan
        {
            public Transform TargetRoot;
            public GameObject Host;
            public List<AllGroupsCandidate> Chains;
            public List<Transform> IgnoreTransforms;
            public bool IsCrossParent;
        }

        private static int MergeAllCompatiblePhysBones(GameObject workingRoot, AvatarReferenceGraph graph,
            PhysBoneAnimationIndex animationIndex, OptimizationReport report, PhysBoneOptimizeResult result,
            out int mergedGroups, out int preservedCount)
        {
            mergedGroups = 0;
            preservedCount = 0;
            int mergedTotal = 0;

            var allPhysBones = workingRoot.GetComponentsInChildren<Component>(true)
                .Where(IsPhysBone)
                .ToList();
            if (allPhysBones.Count < 2) return 0;

            var allEffectiveRoots = new Dictionary<Component, Transform>();
            var effectiveRootCounts = new Dictionary<Transform, int>();
            var allEffectiveRootSet = new HashSet<Transform>();
            var allComponentTransformSet = new HashSet<Transform>();

            foreach (var pb in allPhysBones)
            {
                if (!pb) continue;
                allComponentTransformSet.Add(pb.transform);
                var explicitRoot = ReadTransformProperty(pb, "rootTransform");
                var effRoot = explicitRoot ? explicitRoot : pb.transform;
                allEffectiveRoots[pb] = effRoot;
                allEffectiveRootSet.Add(effRoot);
                effectiveRootCounts[effRoot] = effectiveRootCounts.TryGetValue(effRoot, out int c) ? c + 1 : 1;
            }

            var candidates = new List<AllGroupsCandidate>();
            foreach (var pb in allPhysBones)
            {
                if (!pb || !CoreAvatarAnalyzer.IsEnabled(pb)) continue;
                var effRoot = allEffectiveRoots[pb];
                if (!effRoot || effRoot == workingRoot.transform || !effRoot.IsChildOf(workingRoot.transform))
                {
                    preservedCount++;
                    report?.Add(OptimizationSeverity.Info, "PHYSBONE_KEPT_OUTSIDE_ROOT", pb.name,
                        $"Preserved {pb.name}: effective root is missing or outside the avatar root.");
                    continue;
                }

                if (effectiveRootCounts.TryGetValue(effRoot, out int rootCount) && rootCount > 1)
                {
                    preservedCount++;
                    report?.Add(OptimizationSeverity.Info, "PHYSBONE_KEPT_SHARED_ROOT", pb.name,
                        $"Preserved {pb.name}: multiple PhysBone components already share effective root {effRoot.name}.");
                    continue;
                }

                if (animationIndex.AnimatedPhysicsComponents.Contains(pb))
                {
                    preservedCount++;
                    report?.Add(OptimizationSeverity.Info, "PHYSBONE_KEPT_ANIMATED", pb.name,
                        $"Preserved {pb.name}: component is animated by an Animator clip.");
                    continue;
                }

                if (IsTransformToggled(pb.transform, graph, animationIndex))
                {
                    preservedCount++;
                    report?.Add(OptimizationSeverity.Info, "PHYSBONE_KEPT_TOGGLED", pb.name,
                        $"Preserved {pb.name}: component GameObject can be toggled active/inactive.");
                    continue;
                }

                if (IsReferencedByExternalComponent(workingRoot, pb))
                {
                    preservedCount++;
                    report?.Add(OptimizationSeverity.Info, "PHYSBONE_KEPT_EXTERNAL_REF", pb.name,
                        $"Preserved {pb.name}: referenced by an external component.");
                    continue;
                }

                var effParent = effRoot.parent;
                if (!effParent)
                {
                    preservedCount++;
                    continue;
                }

                if (HasPhysBoneAncestor(effRoot, allEffectiveRootSet) ||
                    HasPhysBoneAncestor(effRoot, allComponentTransformSet))
                {
                    preservedCount++;
                    report?.Add(OptimizationSeverity.Info, "PHYSBONE_KEPT_NESTED", pb.name,
                        $"Preserved {pb.name}: nested under another PhysBone ancestor.");
                    continue;
                }

                string parameter = ReadStringProperty(pb, "parameter");
                if (!string.IsNullOrEmpty(parameter))
                {
                    preservedCount++;
                    report?.Add(OptimizationSeverity.Info, "PHYSBONE_KEPT_PARAMETER", pb.name,
                        $"Preserved {pb.name}: non-empty output parameter '{parameter}' cannot guarantee identical per-chain aggregation after merging.");
                    continue;
                }

                if (IsPermissionEnabled(pb, "allowGrabbing", "grabFilter") ||
                    IsPermissionEnabled(pb, "allowPosing", "poseFilter"))
                {
                    preservedCount++;
                    report?.Add(OptimizationSeverity.Info, "PHYSBONE_KEPT_GRAB", pb.name,
                        $"Preserved {pb.name}: grabbing or posing is enabled; per-component interaction semantics are kept intact.");
                    continue;
                }

                var internalIgnores = new HashSet<Transform>();
                bool invalidIgnore = false;
                foreach (var ignored in ReadTransformList(pb, "ignoreTransforms"))
                {
                    if (!ignored) continue;
                    if (!ignored.IsChildOf(effRoot))
                    {
                        invalidIgnore = true;
                        break;
                    }
                    internalIgnores.Add(ignored);
                }
                if (invalidIgnore)
                {
                    preservedCount++;
                    report?.Add(OptimizationSeverity.Info, "PHYSBONE_KEPT_UNSUPPORTED_IGNORE", pb.name,
                        $"Preserved {pb.name}: ignoreTransforms contains a transform outside its effective root.");
                    continue;
                }

                string multiChildType = ReadEnumName(pb, "multiChildType");
                if (!string.Equals(multiChildType, "Ignore", StringComparison.Ordinal) &&
                    HasInternalBranching(effRoot, internalIgnores))
                {
                    preservedCount++;
                    report?.Add(OptimizationSeverity.Info, "PHYSBONE_KEPT_BRANCHING", pb.name,
                        $"Preserved {pb.name}: chain has internal branching with multiChildType={multiChildType}, which would change under Ignore.");
                    continue;
                }

                if (ChainHasAnimatedTransform(effRoot, internalIgnores, animationIndex, graph))
                {
                    preservedCount++;
                    report?.Add(OptimizationSeverity.Info, "PHYSBONE_KEPT_ANIMATED", pb.name,
                        $"Preserved {pb.name}: chain contains an animated or toggleable transform.");
                    continue;
                }

                if (ChainHasConstraint(effRoot, internalIgnores))
                {
                    preservedCount++;
                    report?.Add(OptimizationSeverity.Info, "PHYSBONE_KEPT_CONSTRAINT", pb.name,
                        $"Preserved {pb.name}: chain contains a Constraint component whose execution order depends on PhysBone placement.");
                    continue;
                }

                int affectedCount = CountAffectedTransforms(effRoot, internalIgnores);
                if (affectedCount >= MaxAffectedTransformsPerMergedPhysBone)
                {
                    preservedCount++;
                    report?.Add(OptimizationSeverity.Info, "PHYSBONE_KEPT_TOO_LARGE", pb.name,
                        $"Preserved {pb.name}: chain already affects {affectedCount} transforms.");
                    continue;
                }

                var toggleRoot = FindToggleRoot(pb.transform, workingRoot.transform, graph, animationIndex);
                string settings = BuildAllGroupsSettingsSignature(pb, out bool hasDepthVaryingCurve);
                Vector3 endpoint = ReadVector3Property(pb, "endpointPosition");
                int depthKey = hasDepthVaryingCurve
                    ? ComputeChainMaxDepth(effRoot, internalIgnores, endpoint)
                    : -1;

                candidates.Add(new AllGroupsCandidate
                {
                    Component = pb,
                    EffectiveRoot = effRoot,
                    EffectiveParent = effParent,
                    ToggleRoot = toggleRoot,
                    SettingsSignature = settings,
                    SettingsHash = HashSignature(settings),
                    DepthKey = depthKey,
                    AffectedTransformCount = Math.Max(1, affectedCount),
                    InternalIgnores = internalIgnores
                });
            }

            // Step 1 & 2: Build complete merge plans BEFORE mutating any GameObject/Component.
            var plans = new List<AllGroupsMergePlan>();
            var compatBuckets = GroupAllGroupsCandidates(candidates);

            foreach (var bucket in compatBuckets)
            {
                if (bucket.Count < 2) continue;

                var byParent = bucket.GroupBy(c => c.EffectiveParent)
                    .Select(g => new { Parent = g.Key, Items = g.ToList() })
                    .ToList();

                var multiChildParentGroups = byParent.Where(g => g.Items.Count >= 2).ToList();
                var singleParentItems = byParent.Where(g => g.Items.Count == 1).Select(g => g.Items[0]).ToList();

                // Attempt safe cross-parent LCA combination when >= 2 parents each already have >= 2 chains.
                bool combinedCrossParent = false;
                if (multiChildParentGroups.Count >= 2)
                {
                    var allMultiItems = multiChildParentGroups.SelectMany(g => g.Items).ToList();
                    int totalAffected = allMultiItems.Sum(c => c.AffectedTransformCount);
                    if (totalAffected <= MaxAffectedTransformsPerMergedPhysBone &&
                        TryBuildCrossParentLcaPlan(allMultiItems, workingRoot, allEffectiveRootSet,
                            allComponentTransformSet, animationIndex, graph, out var lcaPlan))
                    {
                        plans.Add(lcaPlan);
                        combinedCrossParent = true;
                    }
                }

                if (!combinedCrossParent)
                {
                    foreach (var parentGroup in multiChildParentGroups)
                    {
                        foreach (var chunk in PartitionByAffectedCount(parentGroup.Items,
                                     MaxAffectedTransformsPerMergedPhysBone))
                        {
                            if (chunk.Count < 2) continue;
                            plans.Add(BuildSameParentPlan(parentGroup.Parent, chunk));
                        }
                    }
                }

                if (singleParentItems.Count > 0 && byParent.Count > 1)
                {
                    foreach (var single in singleParentItems)
                    {
                        preservedCount++;
                        report?.Add(OptimizationSeverity.Info, "PHYSBONE_KEPT_DIFFERENT_PARENT", single.Component.name,
                            $"Preserved {single.Component.name}: compatible settings exist under another parent, but parent '{single.EffectiveParent.name}' has only 1 chain here so merging without hierarchy changes would simulate the parent.");
                    }
                }
            }

            // Step 3: Execute every plan atomically (build -> verify -> destroy old).
            foreach (var plan in plans)
            {
                if (ExecuteAllGroupsPlan(plan, report, result))
                {
                    mergedGroups++;
                    mergedTotal += plan.Chains.Count - 1;
                }
            }

            return mergedTotal;
        }

        private static List<List<AllGroupsCandidate>> GroupAllGroupsCandidates(List<AllGroupsCandidate> candidates)
        {
            var buckets = new List<List<AllGroupsCandidate>>();
            foreach (var c in candidates)
            {
                List<AllGroupsCandidate> match = null;
                foreach (var b in buckets)
                {
                    var first = b[0];
                    if (first.ToggleRoot == c.ToggleRoot &&
                        first.DepthKey == c.DepthKey &&
                        first.SettingsHash == c.SettingsHash &&
                        first.SettingsSignature == c.SettingsSignature)
                    {
                        match = b;
                        break;
                    }
                }
                if (match == null)
                {
                    match = new List<AllGroupsCandidate>();
                    buckets.Add(match);
                }
                match.Add(c);
            }
            return buckets;
        }

        private static List<List<AllGroupsCandidate>> PartitionByAffectedCount(
            List<AllGroupsCandidate> items, int maxAffected)
        {
            var chunks = new List<List<AllGroupsCandidate>>();
            var current = new List<AllGroupsCandidate>();
            int sum = 0;
            foreach (var item in items)
            {
                if (current.Count > 0 && sum + item.AffectedTransformCount > maxAffected)
                {
                    chunks.Add(current);
                    current = new List<AllGroupsCandidate>();
                    sum = 0;
                }
                current.Add(item);
                sum += item.AffectedTransformCount;
            }
            if (current.Count > 0) chunks.Add(current);
            return chunks;
        }

        private static AllGroupsMergePlan BuildSameParentPlan(Transform parent, List<AllGroupsCandidate> chunk)
        {
            var mergedRoots = new HashSet<Transform>(chunk.Select(c => c.EffectiveRoot));
            var ignores = new HashSet<Transform>();
            foreach (var c in chunk)
                foreach (var ig in c.InternalIgnores)
                    if (ig) ignores.Add(ig);
            foreach (Transform child in parent)
                if (child && !mergedRoots.Contains(child))
                    ignores.Add(child);

            return new AllGroupsMergePlan
            {
                TargetRoot = parent,
                Host = chunk[0].Component.gameObject,
                Chains = chunk,
                IgnoreTransforms = ignores.ToList(),
                IsCrossParent = false
            };
        }

        private static bool TryBuildCrossParentLcaPlan(List<AllGroupsCandidate> items, GameObject workingRoot,
            HashSet<Transform> allEffectiveRootSet, HashSet<Transform> allComponentTransformSet,
            PhysBoneAnimationIndex animationIndex, AvatarReferenceGraph graph,
            out AllGroupsMergePlan plan)
        {
            plan = null;
            var parents = items.Select(c => c.EffectiveParent).Distinct().ToList();
            if (parents.Count < 2) return false;

            // Reject if any parent is an ancestor of another parent in this group.
            for (int i = 0; i < parents.Count; i++)
                for (int j = 0; j < parents.Count; j++)
                    if (i != j && parents[i].IsChildOf(parents[j]))
                        return false;

            Transform lca = FindLowestCommonAncestor(parents, workingRoot.transform);
            if (!lca || lca == workingRoot.transform) return false;

            var mergedRoots = new HashSet<Transform>(items.Select(c => c.EffectiveRoot));
            var intermediateNodes = new HashSet<Transform>();
            var activeChildNodes = new HashSet<Transform>(mergedRoots);

            foreach (var parent in parents)
            {
                var cur = parent;
                while (cur && cur != lca)
                {
                    intermediateNodes.Add(cur);
                    activeChildNodes.Add(cur);
                    cur = cur.parent;
                }
                if (cur != lca) return false;
            }
            intermediateNodes.Add(lca);

            // Verify every intermediate node (including LCA and each parent) is safe and has >= 2 active children
            // so VRCPhysBone with multiChildType=Ignore skips it without simulating it.
            var ignores = new HashSet<Transform>();
            foreach (var item in items)
                foreach (var ig in item.InternalIgnores)
                    if (ig) ignores.Add(ig);

            foreach (var node in intermediateNodes)
            {
                if (allEffectiveRootSet.Contains(node) || allComponentTransformSet.Contains(node))
                    return false;
                if (animationIndex.AnimatedTransforms.Contains(node)) return false;
                if (node != lca && IsTransformToggled(node, graph, animationIndex)) return false;

                int activeCount = 0;
                foreach (Transform child in node)
                {
                    if (!child) continue;
                    if (activeChildNodes.Contains(child)) activeCount++;
                    else ignores.Add(child);
                }
                if (activeCount < 2) return false;
            }

            plan = new AllGroupsMergePlan
            {
                TargetRoot = lca,
                Host = items[0].Component.gameObject,
                Chains = items,
                IgnoreTransforms = ignores.ToList(),
                IsCrossParent = true
            };
            return true;
        }

        private static Transform FindLowestCommonAncestor(List<Transform> nodes, Transform stopAt)
        {
            if (nodes == null || nodes.Count == 0) return null;
            var chain0 = new List<Transform>();
            for (var c = nodes[0]; c; c = c.parent)
            {
                chain0.Add(c);
                if (c == stopAt) break;
            }
            for (int i = 1; i < nodes.Count; i++)
            {
                var ancestors = new HashSet<Transform>();
                for (var c = nodes[i]; c; c = c.parent)
                {
                    ancestors.Add(c);
                    if (c == stopAt) break;
                }
                chain0 = chain0.Where(ancestors.Contains).ToList();
                if (chain0.Count == 0) return null;
            }
            return chain0[0];
        }

        private static bool ExecuteAllGroupsPlan(AllGroupsMergePlan plan, OptimizationReport report,
            PhysBoneOptimizeResult result)
        {
            if (plan == null || !plan.TargetRoot || !plan.Host || plan.Chains == null || plan.Chains.Count < 2)
                return false;
            var template = plan.Chains[0].Component;
            if (!template) return false;

            Component merged = null;
            try
            {
                merged = plan.Host.AddComponent(template.GetType());
                if (!merged) throw new InvalidOperationException("AddComponent returned null.");

                EditorUtility.CopySerialized(template, merged);
                if (!TrySetPhysBoneMultiChildType(merged, "Ignore") ||
                    !TryWriteTransformProperty(merged, "rootTransform", plan.TargetRoot) ||
                    !TryWriteTransformList(merged, "ignoreTransforms", plan.IgnoreTransforms))
                {
                    throw new InvalidOperationException("PhysBone serialized layout is not writable.");
                }

                if (TestBeforeVerifyHook != null && !TestBeforeVerifyHook(merged))
                    throw new InvalidOperationException("Verification hook rejected merged PhysBone.");

                // Verify written configuration before removing any original component.
                if (ReadTransformProperty(merged, "rootTransform") != plan.TargetRoot)
                    throw new InvalidOperationException("Verified rootTransform does not match target root.");
                if (!string.Equals(ReadEnumName(merged, "multiChildType"), "Ignore", StringComparison.Ordinal))
                    throw new InvalidOperationException("Verified multiChildType is not Ignore.");
                var writtenIgnores = new HashSet<Transform>(ReadTransformList(merged, "ignoreTransforms"));
                foreach (var expected in plan.IgnoreTransforms)
                    if (expected && !writtenIgnores.Contains(expected))
                        throw new InvalidOperationException($"Verified ignoreTransforms is missing '{expected.name}'.");
            }
            catch (Exception e)
            {
                if (merged) UnityEngine.Object.DestroyImmediate(merged);
                report?.Add(OptimizationSeverity.Warning, "PHYSBONE_MERGE_FAILED", plan.TargetRoot.name,
                    $"Failed to create/verify merged PhysBone under {plan.TargetRoot.name}; originals preserved: {e.Message}");
                return false;
            }

            int mergedId = merged.GetInstanceID();
            foreach (var c in plan.Chains)
                if (c.Component)
                {
                    int removedId = c.Component.GetInstanceID();
                    result.RemovedPhysBoneIds.Add(removedId);
                    result.PhysBoneReplacements[removedId] = mergedId;
                    UnityEngine.Object.DestroyImmediate(c.Component);
                }

            string scope = plan.IsCrossParent ? "cross-parent LCA" : "shared parent";
            report?.Add(OptimizationSeverity.Info, "PHYSBONE_MERGED", plan.TargetRoot.name,
                $"Merged {plan.Chains.Count} equivalent PhysBones into 1 component ({scope}: {plan.TargetRoot.name}, host: {plan.Host.name}).");
            return true;
        }

        private static string BuildAllGroupsSettingsSignature(Component component, out bool hasDepthVaryingCurve)
        {
            hasDepthVaryingCurve = false;
            var builder = new StringBuilder();
            try
            {
                using var so = new SerializedObject(component);
                var property = so.GetIterator();
                bool enterChildren = true;
                while (property.NextVisible(enterChildren))
                {
                    enterChildren = false;
                    if (property.depth != 0) continue;
                    if (SignatureExcludedProperties.Contains(property.name)) continue;
                    if (AllGroupsSpecialProperties.Contains(property.name)) continue;

                    builder.Append(property.propertyPath).Append('=');
                    AppendPropertyValue(builder, property);
                    builder.Append(';');
                }

                // Order-independent collider set signature.
                var colliders = so.FindProperty("colliders");
                builder.Append("colliders=");
                if (colliders != null && colliders.isArray)
                {
                    var ids = new List<int>();
                    for (int i = 0; i < colliders.arraySize; i++)
                    {
                        var el = colliders.GetArrayElementAtIndex(i);
                        if (el.propertyType == SerializedPropertyType.ObjectReference &&
                            el.objectReferenceValue != null)
                            ids.Add(el.objectReferenceInstanceIDValue);
                    }
                    ids.Sort();
                    for (int i = 0; i < ids.Count; i++)
                    {
                        if (i > 0 && ids[i] == ids[i - 1]) continue;
                        builder.Append(ids[i].ToString(CultureInfo.InvariantCulture)).Append(',');
                    }
                }
                builder.Append(';');

                // Normalized curves: if scalar is 0, the curve has no effect.
                foreach (var pair in CurveScalarPairs)
                {
                    float scalar = ReadScalarByPath(so, pair.scalar);
                    var curveProp = so.FindProperty(pair.curve);
                    AnimationCurve curve = curveProp != null &&
                        curveProp.propertyType == SerializedPropertyType.AnimationCurve
                        ? curveProp.animationCurveValue
                        : null;
                    builder.Append(pair.curve).Append('=');
                    if (Mathf.Approximately(scalar, 0f) || curve == null || curve.length == 0)
                    {
                        builder.Append("<unused>;");
                    }
                    else
                    {
                        AppendCurve(builder, curve);
                        builder.Append(';');
                        if (IsCurveVarying(curve)) hasDepthVaryingCurve = true;
                    }
                }
            }
            catch (Exception e)
            {
                builder.Append("<error>").Append(e.GetType().Name).Append(':').Append(e.Message);
            }
            return builder.ToString();
        }

        private static float ReadScalarByPath(SerializedObject so, string path)
        {
            var prop = so.FindProperty(path);
            if (prop == null) return 1f;
            return prop.propertyType == SerializedPropertyType.Float ? prop.floatValue : 1f;
        }

        private static bool IsCurveVarying(AnimationCurve curve)
        {
            if (curve == null || curve.length <= 1) return false;
            float first = curve.keys[0].value;
            for (int i = 1; i < curve.length; i++)
                if (Mathf.Abs(curve.keys[i].value - first) > 1e-5f)
                    return true;
            return false;
        }

        private static int ComputeChainMaxDepth(Transform root, HashSet<Transform> ignored, Vector3 endpoint)
        {
            int depth = ComputeSubtreeDepth(root, ignored);
            if (endpoint.sqrMagnitude > EndpointTolerance * EndpointTolerance) depth += 1;
            return depth;
        }

        private static int ComputeSubtreeDepth(Transform node, HashSet<Transform> ignored)
        {
            if (!node || ignored.Contains(node)) return 0;
            int maxChild = 0;
            foreach (Transform child in node)
            {
                if (!child || ignored.Contains(child)) continue;
                int d = ComputeSubtreeDepth(child, ignored);
                if (d > maxChild) maxChild = d;
            }
            return maxChild + 1;
        }

        private static int CountAffectedTransforms(Transform node, HashSet<Transform> ignored)
        {
            if (!node || ignored.Contains(node)) return 0;
            int count = 1;
            foreach (Transform child in node)
            {
                if (!child || ignored.Contains(child)) continue;
                count += CountAffectedTransforms(child, ignored);
            }
            return count;
        }

        private static bool HasInternalBranching(Transform node, HashSet<Transform> ignored)
        {
            if (!node || ignored.Contains(node)) return false;
            int activeChildren = 0;
            foreach (Transform child in node)
            {
                if (!child || ignored.Contains(child)) continue;
                activeChildren++;
                if (activeChildren > 1) return true;
                if (HasInternalBranching(child, ignored)) return true;
            }
            return false;
        }

        private static bool ChainHasAnimatedTransform(Transform node, HashSet<Transform> ignored,
            PhysBoneAnimationIndex animationIndex, AvatarReferenceGraph graph)
        {
            if (!node || ignored.Contains(node)) return false;
            if (animationIndex.AnimatedTransforms.Contains(node)) return true;
            if (graph != null && (graph.CanBecomeInactive(node) || graph.CanBecomeActive(node))) return true;
            foreach (Transform child in node)
            {
                if (!child || ignored.Contains(child)) continue;
                if (ChainHasAnimatedTransform(child, ignored, animationIndex, graph)) return true;
            }
            return false;
        }

        private static bool ChainHasConstraint(Transform node, HashSet<Transform> ignored)
        {
            if (!node || ignored.Contains(node)) return false;
            foreach (var comp in node.GetComponents<Component>())
            {
                if (!comp) continue;
                if (comp is IConstraint) return true;
                if (comp.GetType().Name.IndexOf("Constraint", StringComparison.Ordinal) >= 0) return true;
            }
            foreach (Transform child in node)
            {
                if (!child || ignored.Contains(child)) continue;
                if (ChainHasConstraint(child, ignored)) return true;
            }
            return false;
        }

        private static bool IsTransformToggled(Transform t, AvatarReferenceGraph graph,
            PhysBoneAnimationIndex animationIndex)
        {
            if (!t) return false;
            if (animationIndex.AnimatedTransforms.Contains(t)) return true;
            if (graph == null) return false;
            return graph.IsProtected(t.gameObject, ProtectionScope.GameObjectActive) ||
                   graph.CanBecomeInactive(t) || graph.CanBecomeActive(t);
        }

        private static Transform FindToggleRoot(Transform from, Transform avatarRoot,
            AvatarReferenceGraph graph, PhysBoneAnimationIndex animationIndex)
        {
            for (var cur = from ? from.parent : null; cur; cur = cur.parent)
            {
                if (graph != null && (graph.CanBecomeInactive(cur) || graph.CanBecomeActive(cur)))
                    return cur;
                if (cur == avatarRoot) break;
            }
            return null;
        }

        private static bool IsPermissionEnabled(Component component, string allowPropName, string filterPropName)
        {
            string mode = ReadEnumName(component, allowPropName);
            if (string.IsNullOrEmpty(mode) || string.Equals(mode, "False", StringComparison.Ordinal))
                return false;
            if (string.Equals(mode, "True", StringComparison.Ordinal))
                return true;
            try
            {
                using var so = new SerializedObject(component);
                var filter = so.FindProperty(filterPropName);
                if (filter == null) return true;
                var self = filter.FindPropertyRelative("allowSelf");
                var others = filter.FindPropertyRelative("allowOthers");
                return (self != null && self.boolValue) || (others != null && others.boolValue);
            }
            catch
            {
                return true;
            }
        }

        private static string ReadStringProperty(Component component, string propertyName)
        {
            try
            {
                using var so = new SerializedObject(component);
                return so.FindProperty(propertyName)?.stringValue ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool TrySetPhysBoneMultiChildType(Component component, string enumName)
        {
            try
            {
                using var so = new SerializedObject(component);
                var property = so.FindProperty("multiChildType");
                if (property == null || property.propertyType != SerializedPropertyType.Enum) return false;
                int index = Array.IndexOf(property.enumNames, enumName);
                if (index < 0) return false;
                property.enumValueIndex = index;
                so.ApplyModifiedPropertiesWithoutUndo();
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
