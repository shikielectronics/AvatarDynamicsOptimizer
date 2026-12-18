using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using SHIKI.AvatarOptimization.Safety;
using Unity.Collections;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Algorithms
{
    /// <summary>
    /// Configurable hard/rank limits for VRChat Android (Quest / Mobile) compliance.
    /// Zero or negative values disable enforcement for that specific metric.
    /// </summary>
    [Serializable]
    public sealed class AndroidComplianceLimits
    {
        public long maxTriangles = 15000;
        public int maxSkinnedMeshes = 2;
        public int maxBasicMeshes = 2;
        public int maxMaterialSlots = 2;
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
    }

    [Serializable]
    public sealed class AndroidComplianceReport
    {
        public bool allLimitsMet;
        public long triangles;
        public int skinnedMeshes;
        public int basicMeshes;
        public int materialSlots;
        public int bones;
        public int animators;
        public int physBones;
        public int affectedTransforms;
        public int physBoneColliders;
        public int collisionChecks;
        public int contacts;
        public int constraints;
        public int unsupportedComponentsRemoved;
        public int physBonesRemoved;
        public int collidersRemoved;
        public int contactsRemoved;
        public int constraintsRemoved;
        public int bonesMergedForLimit;
        public readonly List<string> violations = new List<string>();
    }

    /// <summary>
    /// Standalone Android (Quest / Mobile) strict-compliance optimizer. Uses reflection and
    /// component type-name matching so OptimizationCore stays free of direct VRCSDK references.
    /// </summary>
    public static class AndroidComplianceOptimizer
    {
        private static readonly HashSet<string> UnsupportedComponentTypeNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "DynamicBone",
            "DynamicBoneCollider",
            "DynamicBoneColliderBase",
            "DynamicBonePlaneCollider",
            "Cloth",
            "Camera",
            "Light",
            "AudioSource",
            "Rigidbody",
            "BoxCollider",
            "SphereCollider",
            "CapsuleCollider",
            "MeshCollider",
            "CharacterJoint",
            "ConfigurableJoint",
            "FixedJoint",
            "HingeJoint",
            "SpringJoint",
            "ParentConstraint",
            "PositionConstraint",
            "RotationConstraint",
            "ScaleConstraint",
            "AimConstraint",
            "LookAtConstraint"
        };

        public static int PruneUnsupportedAndroidComponents(GameObject root, OptimizationReport report)
        {
            if (!root) return 0;
            int removed = 0;
            var components = root.GetComponentsInChildren<Component>(true);
            for (int i = 0; i < components.Length; i++)
            {
                var comp = components[i];
                if (!comp || comp is Transform) continue;
                var type = comp.GetType();
                string typeName = type.Name;
                string fullName = type.FullName ?? typeName;

                bool unsupported = UnsupportedComponentTypeNames.Contains(typeName) ||
                    fullName.IndexOf("RootMotion.FinalIK", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!unsupported) continue;

                string objName = comp.gameObject ? comp.gameObject.name : "";
                UnityEngine.Object.DestroyImmediate(comp);
                removed++;
                report?.Add(OptimizationSeverity.Info, "ANDROID_PRUNED_COMPONENT", objName,
                    $"Removed Android-unsupported component {typeName}.");
            }
            return removed;
        }

        public static void EnforceAvatarDynamicsLimits(GameObject root, AndroidComplianceLimits limits,
            OptimizationReport report, AndroidComplianceReport compliance)
        {
            if (!root || limits == null) return;

            // 1. PhysBones & CollisionCheckCount & AffectedTransforms
            var physBones = FindComponentsByTypeName(root, "VRCPhysBone");
            var entries = new List<PhysBoneEntry>(physBones.Count);
            for (int i = 0; i < physBones.Count; i++)
            {
                var pb = physBones[i];
                if (!pb) continue;
                entries.Add(BuildPhysBoneEntry(pb));
            }

            // Step 1a: If CollisionCheckCount exceeds limit, prune collider references from lowest-priority PhysBones first
            if (limits.maxCollisionChecks >= 0)
            {
                int totalChecks = entries.Sum(e => e.CollisionChecks);
                if (totalChecks > limits.maxCollisionChecks)
                {
                    foreach (var entry in entries.OrderBy(e => e.Priority).ThenByDescending(e => e.CollisionChecks))
                    {
                        if (totalChecks <= limits.maxCollisionChecks) break;
                        if (entry.ColliderCount <= 0) continue;
                        int beforeChecks = entry.CollisionChecks;
                        ClearPhysBoneColliders(entry.Component);
                        entry.ColliderCount = 0;
                        entry.CollisionChecks = 0;
                        totalChecks -= beforeChecks;
                        report?.Add(OptimizationSeverity.Info, "ANDROID_TRIMMED_PB_COLLIDERS", entry.Name,
                            $"Cleared collider references (-{beforeChecks} checks) to meet Android collision check limit ({limits.maxCollisionChecks}).");
                    }
                }
            }

            // Step 1b: Remove lowest-priority PhysBones until count <= maxPhysBones and transforms <= maxAffectedTransforms
            if (limits.maxPhysBones >= 0 || limits.maxAffectedTransforms >= 0)
            {
                int maxPb = limits.maxPhysBones >= 0 ? limits.maxPhysBones : int.MaxValue;
                int maxTr = limits.maxAffectedTransforms >= 0 ? limits.maxAffectedTransforms : int.MaxValue;
                int maxChk = limits.maxCollisionChecks >= 0 ? limits.maxCollisionChecks : int.MaxValue;

                while (entries.Count > maxPb ||
                       entries.Sum(e => e.AffectedTransforms) > maxTr ||
                       entries.Sum(e => e.CollisionChecks) > maxChk)
                {
                    bool overTransforms = entries.Sum(e => e.AffectedTransforms) > maxTr;
                    var victim = overTransforms
                        ? entries.OrderBy(e => e.Priority / Math.Max(1f, e.AffectedTransforms * 0.25f))
                            .ThenByDescending(e => e.AffectedTransforms)
                            .FirstOrDefault()
                        : entries.OrderBy(e => e.Priority)
                            .ThenByDescending(e => e.AffectedTransforms)
                            .FirstOrDefault();
                    if (victim == null) break;
                    entries.Remove(victim);
                    if (victim.Component)
                    {
                        UnityEngine.Object.DestroyImmediate(victim.Component);
                        if (compliance != null) compliance.physBonesRemoved++;
                        report?.Add(OptimizationSeverity.Info, "ANDROID_REMOVED_PHYSBONE", victim.Name,
                            $"Removed lower-priority PhysBone ({victim.AffectedTransforms} transforms) to meet Android limits.");
                    }
                }
            }

            // 2. PhysBone Colliders
            if (limits.maxPhysBoneColliders >= 0)
            {
                var colliders = FindComponentsByTypeName(root, "VRCPhysBoneCollider");
                if (colliders.Count > limits.maxPhysBoneColliders)
                {
                    var survivingPbs = FindComponentsByTypeName(root, "VRCPhysBone");
                    var refCount = new Dictionary<Component, int>();
                    foreach (var c in colliders) refCount[c] = 0;
                    foreach (var pb in survivingPbs)
                    {
                        foreach (var col in GetPhysBoneColliders(pb))
                            if (col && refCount.ContainsKey(col)) refCount[col]++;
                    }

                    var ordered = colliders.OrderBy(c => refCount[c]).ThenBy(c => ScoreNamePriority(c.name)).ToList();
                    int toRemove = colliders.Count - limits.maxPhysBoneColliders;
                    var removedSet = new HashSet<Component>();
                    for (int i = 0; i < toRemove && i < ordered.Count; i++)
                    {
                        var col = ordered[i];
                        removedSet.Add(col);
                        string colName = col.gameObject ? col.gameObject.name : "";
                        UnityEngine.Object.DestroyImmediate(col);
                        if (compliance != null) compliance.collidersRemoved++;
                        report?.Add(OptimizationSeverity.Info, "ANDROID_REMOVED_PB_COLLIDER", colName,
                            $"Removed excess PhysBoneCollider to meet Android limit ({limits.maxPhysBoneColliders}).");
                    }
                    if (removedSet.Count > 0)
                    {
                        foreach (var pb in survivingPbs)
                            RemoveColliderRefs(pb, removedSet);
                    }
                }
            }

            // 3. Contacts (excluding localOnly receivers)
            if (limits.maxContacts >= 0)
            {
                var contacts = FindNonLocalContacts(root);
                if (contacts.Count > limits.maxContacts)
                {
                    var ordered = contacts.OrderBy(c => ScoreNamePriority(c.name)).ToList();
                    int toRemove = contacts.Count - limits.maxContacts;
                    for (int i = 0; i < toRemove && i < ordered.Count; i++)
                    {
                        var contact = ordered[i];
                        string cName = contact.gameObject ? contact.gameObject.name : "";
                        UnityEngine.Object.DestroyImmediate(contact);
                        if (compliance != null) compliance.contactsRemoved++;
                        report?.Add(OptimizationSeverity.Info, "ANDROID_REMOVED_CONTACT", cName,
                            $"Removed excess Contact to meet Android limit ({limits.maxContacts}).");
                    }
                }
            }

            // 4. VRC Constraints
            if (limits.maxConstraints >= 0)
            {
                var constraints = FindVrcConstraints(root);
                if (constraints.Count > limits.maxConstraints)
                {
                    var ordered = constraints.OrderBy(c => ScoreNamePriority(c.name)).ToList();
                    int toRemove = constraints.Count - limits.maxConstraints;
                    for (int i = 0; i < toRemove && i < ordered.Count; i++)
                    {
                        var constraint = ordered[i];
                        string cName = constraint.gameObject ? constraint.gameObject.name : "";
                        UnityEngine.Object.DestroyImmediate(constraint);
                        if (compliance != null) compliance.constraintsRemoved++;
                        report?.Add(OptimizationSeverity.Info, "ANDROID_REMOVED_CONSTRAINT", cName,
                            $"Removed excess VRC Constraint to meet Android limit ({limits.maxConstraints}).");
                    }
                }
            }
        }

        /// <summary>
        /// If unique skinned bone count still exceeds maxBones after Safe BoneMerge + OrphanPrune,
        /// iteratively merges non-humanoid, non-PhysBone leaf bones into their parent bone,
        /// remapping skin weights on cloned meshes (strictly Copy-on-Write).
        /// </summary>
        /// <summary>
        /// Consolidates active SkinnedMeshRenderers to at most maxSkinnedMeshes when required
        /// by VRChat Android rank limits (<= 1 or <= 2 SMRs). Normalizes non-essential renderer
        /// settings (probeAnchor, updateWhenOffscreen, shadows, quality) and runs SkinnedMeshMerger
        /// with an empty reference graph so animated/toggled SMRs can still merge safely.
        /// </summary>
        public static void EnforceSkinnedMeshLimit(GameObject root, int maxSkinnedMeshes,
            OptimizationReport report, AssetCloneRegistry clones)
        {
            if (!root || maxSkinnedMeshes <= 0) return;
            var activeSkins = root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
                .Where(s => s && s.enabled && s.gameObject.activeInHierarchy && s.sharedMesh && s.sharedMesh.isReadable)
                .ToArray();
            if (activeSkins.Length <= maxSkinnedMeshes) return;

            var primaryAnchor = activeSkins[0].probeAnchor;
            int primaryLayer = activeSkins[0].gameObject.layer;
            for (int i = 0; i < activeSkins.Length; i++)
            {
                var s = activeSkins[i];
                s.probeAnchor = primaryAnchor;
                s.gameObject.layer = primaryLayer;
                s.quality = SkinQuality.Auto;
                s.updateWhenOffscreen = false;
                s.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
                s.receiveShadows = true;
                s.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.BlendProbes;
                s.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.BlendProbes;
                s.motionVectorGenerationMode = MotionVectorGenerationMode.Object;
                s.allowOcclusionWhenDynamic = true;
                s.sortingLayerID = 0;
                s.sortingOrder = 0;
            }

            var mergeConfig = new OptimizationConfig
            {
                mergeSkinnedMeshes = true,
                smrMergeMaxBoundsVolumeRatio = 10000f,
                conservativeReferenceProtection = false
            };
            SkinnedMeshMerger.Merge(root, null, mergeConfig, report, clones ?? new AssetCloneRegistry(), null);
        }

        public static int EnforceBoneLimit(GameObject root, int maxBones, OptimizationReport report,
            AssetCloneRegistry clones)
        {
            if (!root || maxBones <= 0) return 0;

            var skins = root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
                .Where(s => s && s.sharedMesh && s.sharedMesh.isReadable && s.bones != null && s.bones.Length > 0)
                .ToArray();
            if (skins.Length == 0) return 0;

            var uniqueBones = CollectUniqueActiveBones(skins);
            if (uniqueBones.Count <= maxBones) return 0;

            var protectedBones = CollectProtectedBones(root);
            int mergedCount = 0;

            // Iteratively merge leaf bones (fewest children, non-humanoid, non-PhysBone) into their parent
            while (uniqueBones.Count > maxBones)
            {
                Transform candidate = null;
                foreach (var bone in uniqueBones)
                {
                    if (!bone || bone == root.transform || !bone.parent || bone.parent == root.transform) continue;
                    if (protectedBones.Contains(bone)) continue;
                    if (HasSkinnedChild(bone, uniqueBones)) continue;
                    candidate = bone;
                    break;
                }
                if (!candidate) break;

                Transform parent = candidate.parent;
                if (!MergeBoneIntoParent(skins, candidate, parent, clones))
                {
                    protectedBones.Add(candidate);
                    continue;
                }

                uniqueBones.Remove(candidate);
                if (parent) uniqueBones.Add(parent);
                if (candidate.childCount == 0 && candidate.GetComponents<Component>().Length <= 1)
                    UnityEngine.Object.DestroyImmediate(candidate.gameObject);
                mergedCount++;
            }

            if (mergedCount > 0)
            {
                report?.Add(OptimizationSeverity.Info, "ANDROID_BONE_LIMIT_MERGED", root.name,
                    $"Merged {mergedCount} non-humanoid leaf bone(s) into parent bones to meet Android bone limit ({maxBones}); remaining unique bones={uniqueBones.Count}.");
            }
            return mergedCount;
        }

        public static AndroidComplianceReport EvaluateCompliance(GameObject root, AndroidComplianceLimits limits)
        {
            var report = new AndroidComplianceReport();
            if (!root) return report;

            var snapshot = CoreAvatarAnalyzer.Analyze(root);
            report.triangles = snapshot.triangles;
            report.skinnedMeshes = snapshot.skinnedMeshRenderers;
            report.basicMeshes = root.GetComponentsInChildren<MeshRenderer>(true).Count(r => r && r.enabled);
            report.materialSlots = snapshot.materialSlots;
            report.bones = snapshot.bones;
            report.animators = root.GetComponentsInChildren<Animator>(true).Length;

            var pbs = FindComponentsByTypeName(root, "VRCPhysBone");
            report.physBones = pbs.Count;
            int totalTransforms = 0;
            int totalChecks = 0;
            for (int i = 0; i < pbs.Count; i++)
            {
                var entry = BuildPhysBoneEntry(pbs[i]);
                totalTransforms += entry.AffectedTransforms;
                totalChecks += entry.CollisionChecks;
            }
            report.affectedTransforms = totalTransforms;
            report.collisionChecks = totalChecks;
            report.physBoneColliders = FindComponentsByTypeName(root, "VRCPhysBoneCollider").Count;
            report.contacts = FindNonLocalContacts(root).Count;
            report.constraints = FindVrcConstraints(root).Count;

            if (limits != null)
            {
                CheckLimit(report.violations, "Triangles", report.triangles, limits.maxTriangles);
                CheckLimit(report.violations, "SkinnedMeshes", report.skinnedMeshes, limits.maxSkinnedMeshes);
                CheckLimit(report.violations, "BasicMeshes", report.basicMeshes, limits.maxBasicMeshes);
                CheckLimit(report.violations, "MaterialSlots", report.materialSlots, limits.maxMaterialSlots);
                CheckLimit(report.violations, "Bones", report.bones, limits.maxBones);
                CheckLimit(report.violations, "Animators", report.animators, limits.maxAnimators);
                CheckLimit(report.violations, "PhysBones", report.physBones, limits.maxPhysBones);
                CheckLimit(report.violations, "AffectedTransforms", report.affectedTransforms, limits.maxAffectedTransforms);
                CheckLimit(report.violations, "PhysBoneColliders", report.physBoneColliders, limits.maxPhysBoneColliders);
                CheckLimit(report.violations, "CollisionChecks", report.collisionChecks, limits.maxCollisionChecks);
                CheckLimit(report.violations, "Contacts", report.contacts, limits.maxContacts);
                CheckLimit(report.violations, "Constraints", report.constraints, limits.maxConstraints);
            }

            report.allLimitsMet = report.violations.Count == 0;
            return report;
        }

        private static void CheckLimit(List<string> violations, string label, long actual, long limit)
        {
            if (limit < 0) return;
            if (limit == 0 && actual == 0) return;
            if (actual > limit)
                violations.Add($"{label}: {actual} > {limit}");
        }

        private sealed class PhysBoneEntry
        {
            public Component Component;
            public string Name;
            public int AffectedTransforms;
            public int ColliderCount;
            public int CollisionChecks;
            public float Priority;
        }

        private static PhysBoneEntry BuildPhysBoneEntry(Component pb)
        {
            var rootTransform = GetFieldOrProperty<Transform>(pb, "rootTransform");
            if (!rootTransform) rootTransform = pb.transform;
            var ignores = GetIgnoreTransforms(pb);
            int affected = CountAffectedTransforms(rootTransform, ignores);
            var endpoint = GetFieldOrProperty<Vector3>(pb, "endpointPosition");
            if (endpoint.sqrMagnitude > 1e-6f && affected > 0) affected++;
            int colliderCount = GetPhysBoneColliders(pb).Count;
            string name = rootTransform ? rootTransform.name : pb.name;
            return new PhysBoneEntry
            {
                Component = pb,
                Name = name,
                AffectedTransforms = affected,
                ColliderCount = colliderCount,
                CollisionChecks = affected * colliderCount,
                Priority = ScoreNamePriority(name)
            };
        }

        private static int CountAffectedTransforms(Transform root, HashSet<Transform> ignores)
        {
            if (!root) return 0;
            int count = 0;
            var stack = new Stack<Transform>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (!cur || (ignores != null && ignores.Contains(cur))) continue;
                count++;
                for (int i = 0; i < cur.childCount; i++)
                    stack.Push(cur.GetChild(i));
            }
            return count;
        }

        private static float ScoreNamePriority(string name)
        {
            if (string.IsNullOrEmpty(name)) return 10f;
            string lower = name.ToLowerInvariant();
            if (lower.Contains("hair") || lower.Contains("bang") || lower.Contains("front") || lower.Contains("side"))
                return 80f;
            if (lower.Contains("ear") || lower.Contains("tail") || lower.Contains("kemono"))
                return 75f;
            if (lower.Contains("breast") || lower.Contains("chest") || lower.Contains("bust"))
                return 70f;
            if (lower.Contains("skirt") || lower.Contains("coat") || lower.Contains("cape") || lower.Contains("sleeve"))
                return 55f;
            if (lower.Contains("ribbon") || lower.Contains("tie") || lower.Contains("scarf") || lower.Contains("collar"))
                return 35f;
            return 20f;
        }

        private static List<Component> FindComponentsByTypeName(GameObject root, string typeName)
        {
            var result = new List<Component>();
            var comps = root.GetComponentsInChildren<Component>(true);
            for (int i = 0; i < comps.Length; i++)
            {
                var c = comps[i];
                if (!c) continue;
                var t = c.GetType();
                if (string.Equals(t.Name, typeName, StringComparison.Ordinal))
                    result.Add(c);
            }
            return result;
        }

        private static List<Component> FindNonLocalContacts(GameObject root)
        {
            var result = new List<Component>();
            var comps = root.GetComponentsInChildren<Component>(true);
            for (int i = 0; i < comps.Length; i++)
            {
                var c = comps[i];
                if (!c) continue;
                string name = c.GetType().Name;
                if (name != "VRCContactSender" && name != "VRCContactReceiver") continue;
                if (name == "VRCContactReceiver" && GetFieldOrProperty<bool>(c, "localOnly")) continue;
                result.Add(c);
            }
            return result;
        }

        private static List<Component> FindVrcConstraints(GameObject root)
        {
            var result = new List<Component>();
            var comps = root.GetComponentsInChildren<Component>(true);
            for (int i = 0; i < comps.Length; i++)
            {
                var c = comps[i];
                if (!c) continue;
                string name = c.GetType().Name;
                if (name.StartsWith("VRC", StringComparison.Ordinal) &&
                    name.EndsWith("Constraint", StringComparison.Ordinal))
                    result.Add(c);
            }
            return result;
        }

        private static HashSet<Transform> GetIgnoreTransforms(Component pb)
        {
            var set = new HashSet<Transform>();
            var list = GetFieldOrProperty<IList>(pb, "ignoreTransforms");
            if (list == null) return set;
            foreach (var item in list)
                if (item is Transform tr && tr) set.Add(tr);
            return set;
        }

        private static List<Component> GetPhysBoneColliders(Component pb)
        {
            var result = new List<Component>();
            var list = GetFieldOrProperty<IList>(pb, "colliders");
            if (list == null) return result;
            foreach (var item in list)
                if (item is Component c && c) result.Add(c);
            return result;
        }

        private static void ClearPhysBoneColliders(Component pb)
        {
            var list = GetFieldOrProperty<IList>(pb, "colliders");
            list?.Clear();
        }

        private static void RemoveColliderRefs(Component pb, HashSet<Component> removed)
        {
            var list = GetFieldOrProperty<IList>(pb, "colliders");
            if (list == null) return;
            for (int i = list.Count - 1; i >= 0; i--)
                if (list[i] is Component c && (!c || removed.Contains(c)))
                    list.RemoveAt(i);
        }

        private static T GetFieldOrProperty<T>(object target, string name)
        {
            if (target == null) return default;
            var type = target.GetType();
            var field = type.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (field != null && field.GetValue(target) is T fv) return fv;
            var prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (prop != null && prop.CanRead && prop.GetValue(target) is T pv) return pv;
            return default;
        }

        private static HashSet<Transform> CollectUniqueActiveBones(SkinnedMeshRenderer[] skins)
        {
            var set = new HashSet<Transform>();
            for (int i = 0; i < skins.Length; i++)
            {
                var bones = skins[i].bones;
                if (bones == null) continue;
                for (int b = 0; b < bones.Length; b++)
                    if (bones[b]) set.Add(bones[b]);
            }
            return set;
        }

        private static HashSet<Transform> CollectProtectedBones(GameObject root)
        {
            var set = new HashSet<Transform>();
            var animator = root.GetComponent<Animator>();
            if (animator && animator.isHuman)
            {
                foreach (HumanBodyBones hb in Enum.GetValues(typeof(HumanBodyBones)))
                {
                    if (hb == HumanBodyBones.LastBone) continue;
                    var tr = animator.GetBoneTransform(hb);
                    if (tr) set.Add(tr);
                }
            }
            foreach (var pb in FindComponentsByTypeName(root, "VRCPhysBone"))
            {
                var tr = GetFieldOrProperty<Transform>(pb, "rootTransform") ?? pb.transform;
                if (!tr) continue;
                var ignores = GetIgnoreTransforms(pb);
                var stack = new Stack<Transform>();
                stack.Push(tr);
                while (stack.Count > 0)
                {
                    var cur = stack.Pop();
                    if (!cur || ignores.Contains(cur)) continue;
                    set.Add(cur);
                    for (int i = 0; i < cur.childCount; i++) stack.Push(cur.GetChild(i));
                }
            }
            return set;
        }

        private static bool HasSkinnedChild(Transform bone, HashSet<Transform> uniqueBones)
        {
            for (int i = 0; i < bone.childCount; i++)
                if (uniqueBones.Contains(bone.GetChild(i))) return true;
            return false;
        }

        private static bool MergeBoneIntoParent(SkinnedMeshRenderer[] skins, Transform leaf, Transform parent,
            AssetCloneRegistry clones)
        {
            bool anyChanged = false;
            for (int s = 0; s < skins.Length; s++)
            {
                var skin = skins[s];
                var mesh = skin.sharedMesh;
                var bones = skin.bones;
                if (!mesh || !mesh.isReadable || bones == null) continue;

                int leafIdx = Array.IndexOf(bones, leaf);
                if (leafIdx < 0) continue;

                var bindposes = mesh.bindposes;
                if (bindposes == null || bindposes.Length != bones.Length) continue;

                int parentIdx = Array.IndexOf(bones, parent);
                var boneList = new List<Transform>(bones);
                var poseList = new List<Matrix4x4>(bindposes);
                if (parentIdx < 0)
                {
                    parentIdx = boneList.Count;
                    boneList.Add(parent);
                    poseList.Add(parent.worldToLocalMatrix * skin.transform.localToWorldMatrix);
                }

                byte[] counts;
                BoneWeight1[] weights;
                using (var nc = mesh.GetBonesPerVertex())
                using (var nw = mesh.GetAllBoneWeights())
                {
                    counts = nc.ToArray();
                    weights = nw.ToArray();
                }

                // Remap leafIdx -> parentIdx and combine duplicate bone indices per vertex
                var newCounts = new byte[counts.Length];
                var newWeights = new List<BoneWeight1>(weights.Length);
                int cursor = 0;
                for (int v = 0; v < counts.Length; v++)
                {
                    int c = counts[v];
                    float parentW = 0f;
                    int kept = 0;
                    var scratchIdx = new int[c];
                    var scratchW = new float[c];
                    for (int k = 0; k < c; k++)
                    {
                        var bw = weights[cursor + k];
                        int bi = bw.boneIndex == leafIdx ? parentIdx : bw.boneIndex;
                        if (bi == parentIdx)
                        {
                            parentW += bw.weight;
                        }
                        else
                        {
                            scratchIdx[kept] = bi;
                            scratchW[kept] = bw.weight;
                            kept++;
                        }
                    }
                    cursor += c;

                    var vList = new List<BoneWeight1>(kept + 1);
                    for (int k = 0; k < kept; k++)
                        if (scratchW[k] > 0f)
                            vList.Add(new BoneWeight1 { boneIndex = scratchIdx[k], weight = scratchW[k] });
                    if (parentW > 0f)
                        vList.Add(new BoneWeight1 { boneIndex = parentIdx, weight = parentW });
                    if (vList.Count == 0)
                        vList.Add(new BoneWeight1 { boneIndex = parentIdx, weight = 1f });

                    vList.Sort((a, b) => b.weight.CompareTo(a.weight));
                    float sum = 0f;
                    for (int k = 0; k < vList.Count; k++) sum += vList[k].weight;
                    if (sum > 1e-8f)
                    {
                        for (int k = 0; k < vList.Count; k++)
                        {
                            var bw = vList[k];
                            bw.weight /= sum;
                            vList[k] = bw;
                        }
                    }
                    newCounts[v] = (byte)vList.Count;
                    newWeights.AddRange(vList);
                }

                // Remove leafIdx from bone palette and shift higher indices down by 1
                boneList.RemoveAt(leafIdx);
                poseList.RemoveAt(leafIdx);
                for (int i = 0; i < newWeights.Count; i++)
                {
                    var bw = newWeights[i];
                    if (bw.boneIndex > leafIdx) bw.boneIndex--;
                    newWeights[i] = bw;
                }

                var clone = UnityEngine.Object.Instantiate(mesh);
                clone.name = mesh.name;
                using (var nc = new NativeArray<byte>(newCounts, Allocator.Temp))
                using (var nw = new NativeArray<BoneWeight1>(newWeights.ToArray(), Allocator.Temp))
                    clone.SetBoneWeights(nc, nw);
                clone.bindposes = poseList.ToArray();
                skin.bones = boneList.ToArray();
                clones?.RegisterClone(mesh, clone);
                CoreAvatarAnalyzer.SetMesh(skin, clone);
                anyChanged = true;
            }
            return anyChanged;
        }
    }
}
